using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HwpSaveHook.Launcher.Discovery;
using HwpSaveHook.Launcher.Platform;
using HwpSaveHook.Launcher.Update;

namespace HwpSaveHook.Launcher.Execution;

/// <summary>
/// 투명 실행(--open)의 사용자 응답. GUI는 WPF 대화상자로 구현하고 테스트는 가짜로 주입한다.
/// </summary>
public interface ITransparentInteraction
{
    /// <summary>
    /// 여러 한글 설치가 발견됐을 때 선택을 요청한다. null이면 자동 선택 모드로 전환한다.
    /// 취소되면 (Confirmed: false)를 돌려준다.
    /// </summary>
    (bool Confirmed, string? SelectedPath) ChooseInstallation(IReadOnlyList<string> choices);

    /// <summary>HWP 저장 모드를 적용할 수 없어 일반 모드로 열지 묻는다. true면 일반 모드로 진행.</summary>
    bool ConfirmNormalMode(string detail);

    /// <summary>이미 실행 중인 한글에 저장 모드 적용이 불확실해도 문서를 열지 묻는다. true면 진행.</summary>
    bool ConfirmUnverifiedRunning(string reason);
}

/// <summary>투명 실행의 최종 결과. GUI는 Notice가 있으면 MessageBox로 보여준다.</summary>
public sealed record TransparentResult(int ExitCode, string? NoticeTitle, string? NoticeMessage);

/// <summary>
/// App.xaml.cs의 RunTransparentAsync 전체를 코어로 옮긴 오케스트레이터.
/// GUI에는 ITransparentInteraction 구현과 결과 표시만 남긴다.
/// 판정(대기·재시도·전달 확인)은 모두 여기서 수행해 단위 테스트가 가능하다.
/// </summary>
public static class TransparentRunner
{
    internal static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan RejitTimeout = TimeSpan.FromSeconds(12);
    internal const int MaxStartingRetries = 2;

    private const string Title = "한글 HWP 저장 런처";

    public static Task<TransparentResult> RunAsync(string[] forwardedArgs, string baseDirectory,
        ITransparentInteraction interaction, CancellationToken cancellationToken = default) =>
        RunAsync(forwardedArgs, baseDirectory, interaction, operations: null, cancellationToken);

    internal static async Task<TransparentResult> RunAsync(string[] forwardedArgs, string baseDirectory,
        ITransparentInteraction interaction, TransparentOperations? operations, CancellationToken cancellationToken = default)
    {
        TransparentOperations ops = operations ?? TransparentOperations.Default;
        try
        {
            await Task.Run(ops.RepairAssociation, cancellationToken).ConfigureAwait(false);

            LaunchPlan? plan;
            bool useHook;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var launch = await ops.ResolveLaunchAsync(cancellationToken).ConfigureAwait(false);

                if (launch.Choices.Count > 0)
                {
                    (bool confirmed, string? selected) = interaction.ChooseInstallation(launch.Choices);
                    if (!confirmed) return Ok();
                    if (selected is string chosen) ops.WriteSelectedPath(chosen);
                    else ops.WriteAutomaticPath();
                    continue;
                }

                plan = launch.Plan;
                useHook = launch.UseHook;
                if (launch.Discovered && ops.ReadAutomaticPathEnabled())
                    await Task.Run(() => ops.TryWriteDetectedPath(plan?.HwpPath), cancellationToken).ConfigureAwait(false);
                break;
            }

            if (plan is null)
            {
                return new TransparentResult(3, Title,
                    "한글 실행 파일(Hwp.exe)을 찾을 수 없습니다.\n한글 HWP 저장 런처(HwpSaveHook.exe)를 먼저 실행해 한글 경로를 지정해 주세요.");
            }

            // 여러 문서를 함께 열면 다른 런처가 방금 띄운 한글이 아직 프로파일러·ReJIT 기록 전이라 미적용처럼 보인다.
            // 상태 확인은 잠금 밖에서 그 시작 과정이 끝나기를 기다리고, 잠금 안의 재검증이 시작 중을 알리면 다시 확인한다.
            RunningHangulState? approvedUnverifiedState = null;
            string? log = plan.Hooked ? ops.NewRejitLogPath() : null;
            bool askedNormalMode = false;
            TransparentLaunchResult result;
            for (int attempt = 0; ; attempt++)
            {
                RunningHangulState running = await ops.ReadSettledStateAsync(plan, cancellationToken).ConfigureAwait(false);
                if (running == RunningHangulState.OtherInstallation)
                {
                    return new TransparentResult(0, Title,
                        "선택한 경로와 다른 한글이 실행 중입니다.\n열린 문서를 저장하고 한글을 모두 닫은 뒤 다시 여세요.");
                }

                if (ShouldAskNormalMode(useHook, plan))
                {
                    if (!askedNormalMode)
                    {
                        // 예: 한컴 자동 업데이트로 Hwp.exe 빌드가 바뀐 경우. 조용히 일반 모드로 열면 HWPX로 저장된다.
                        bool proceed = interaction.ConfirmNormalMode(SaveHookLauncher.DescribePlan(plan));
                        if (!proceed) return Ok();
                        askedNormalMode = true;
                    }
                }
                else if (ShouldAskUnverified(plan, running, approvedUnverifiedState))
                {
                    bool proceed = interaction.ConfirmUnverifiedRunning(UnverifiedReason(running));
                    if (!proceed) return Ok();
                    approvedUnverifiedState = running;
                }

                RunningHangulState? approved = approvedUnverifiedState;
                try
                {
                    result = await Task.Run(() =>
                        UpdateTransaction.UseRuntimeFiles(baseDirectory,
                            () => SaveHookLauncher.LaunchTransparent(plan, forwardedArgs, log, approved)),
                        cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (HangulStartingException) when (ShouldRetryOnStarting(attempt))
                {
                    // 잠금을 놓은 상태에서 다음 반복이 시작 과정이 끝나기를 기다린다.
                }
            }

            using (result.Process)
            {
                if (log is not null)
                {
                    RejitStatus status = await ops.WaitRejitAsync(result.Process, log, plan.TargetToken, cancellationToken).ConfigureAwait(false);
                    if (status is RejitStatus.NotObserved or RejitStatus.ProcessExited or RejitStatus.Failed)
                    {
                        // 문서를 넘겨받은 기존 창이 아직 시작 중일 수 있다.
                        RunningHangulState final = await ops.ReadFinalStateAsync(plan, cancellationToken).ConfigureAwait(false);
                        if (!IsForwarded(status, final, approvedUnverifiedState))
                        {
                            return new TransparentResult(5, Title,
                                "열린 한글에 HWP 저장 모드를 적용했는지 확인할 수 없습니다. 저장한 파일의 확장자와 형식을 확인해 주세요.");
                        }
                        ops.DeleteRejitLog(log);
                    }
                }
            }

            return Ok();
        }
        catch (TimeoutException)
        {
            return new TransparentResult(4, Title,
                "한글 설치 경로 확인 시간이 초과되었습니다.\n한글 HWP 저장 런처를 실행해 Hwp.exe 경로를 직접 지정해 주세요.");
        }
        catch (Exception error)
        {
            return new TransparentResult(1, Title, $"한글을 실행하지 못했습니다.\n{error.Message}");
        }
    }

    /// <summary>HWP 저장 모드를 적용할 수 없어 일반 모드 확인이 필요하면 true.</summary>
    public static bool ShouldAskNormalMode(bool useHook, LaunchPlan plan) => useHook && !plan.Hooked;

    /// <summary>이미 실행 중인 한글의 상태가 불확실해 확인이 필요하면 true.</summary>
    public static bool ShouldAskUnverified(LaunchPlan plan, RunningHangulState running,
        RunningHangulState? approvedUnverifiedState) =>
        plan.Hooked && running is RunningHangulState.SomeUnhooked or RunningHangulState.Unknown &&
        running != approvedUnverifiedState;

    /// <summary>확인 대화상자에 쓰는 사유 문장.</summary>
    public static string UnverifiedReason(RunningHangulState running) => running == RunningHangulState.SomeUnhooked
        ? "이미 실행 중인 한글에 HWP 저장 모드를 적용하지 못했습니다."
        : "이미 실행 중인 한글에 HWP 저장 모드가 적용됐는지 확인할 수 없습니다.";

    /// <summary>종료된 실행이 기존 창으로 문서를 넘긴 경우(true)이면 경고 없이 성공한다.</summary>
    public static bool IsForwarded(RejitStatus status, RunningHangulState final,
        RunningHangulState? approvedUnverifiedState) =>
        status == RejitStatus.ProcessExited &&
        (final is RunningHangulState.AllHooked or RunningHangulState.Pending || final == approvedUnverifiedState);

    /// <summary>시작 중인 한글 때문에 LaunchTransparent가 HangulStartingException을 던지면 재시도한다.</summary>
    public static bool ShouldRetryOnStarting(int attempt) => attempt < MaxStartingRetries;

    internal static bool ShouldRetryOnStarting(Exception error, int attempt) =>
        error is HangulStartingException && ShouldRetryOnStarting(attempt);

    private static TransparentResult Ok() => new(0, null, null);

    internal static void RepairAssociation()
    {
        try
        {
            WindowsIntegration.RepairFileAssociation(WindowsIntegration.GetCurrentLauncherExecutablePath());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                      or System.Security.SecurityException or InvalidOperationException)
        {
            // 연결 복구는 부가 기능이다. 실패해도 문서는 연다.
        }
    }
}

/// <summary>투명 실행이 코어 서비스에 접근하는 접점. 기본값은 운영 구현, 테스트는 가짜를 주입한다.</summary>
internal sealed record TransparentOperations(
    Func<CancellationToken, Task<TransparentLaunchResolution>> ResolveLaunchAsync,
    Func<LaunchPlan, CancellationToken, Task<RunningHangulState>> ReadSettledStateAsync,
    Func<LaunchPlan, CancellationToken, Task<RunningHangulState>> ReadFinalStateAsync,
    Func<Process, string, int, CancellationToken, Task<RejitStatus>> WaitRejitAsync,
    Action RepairAssociation,
    Func<string> NewRejitLogPath,
    Action<string?> DeleteRejitLog,
    Action<string> WriteSelectedPath,
    Action WriteAutomaticPath,
    Func<bool> ReadAutomaticPathEnabled,
    Action<string?> TryWriteDetectedPath)
{
    internal static TransparentOperations Default { get; } = new(
        ResolveLaunchAsync: outer => HwpInstallations.InspectWithTimeoutAsync(inspect =>
        {
            LaunchPathResolution path = HwpInstallations.ResolveLaunchPath(inspect);
            inspect.ThrowIfCancellationRequested();
            if (path.Path is null) return new TransparentLaunchResolution(null, false, path.Discovered, path.Choices);
            bool enabled = SaveHookSettings.ReadHookEnabled();
            LaunchPlan resolved = SaveHookLauncher.CreatePlan(path.Path, SaveHookLauncher.DefaultProfilerPath,
                SaveHookLauncher.ProfilerClsid, ClrKind.NetFramework, SaveHookLauncher.DefaultExpectedSha256,
                forceRunWithoutHook: !enabled, allowCompatible: SaveHookSettings.ReadCompatibleEnabled());
            return new TransparentLaunchResolution(resolved, enabled, path.Discovered, path.Choices);
        }, TransparentRunner.ResolveTimeout, outer),
        ReadSettledStateAsync: (plan, token) => Task.Run(() => plan.Hooked
            ? HangulProcesses.WaitForSettledStateForPath(plan.HwpPath, plan.TargetToken, token)
            : HangulProcesses.GetStateForPath(plan.HwpPath), token),
        ReadFinalStateAsync: (plan, token) => Task.Run(() =>
            HangulProcesses.WaitForSettledStateForPath(plan.HwpPath, plan.TargetToken, token), token),
        WaitRejitAsync: (process, log, targetToken, token) => RejitLog.WaitAsync(process, log,
            waitForCompilation: false, TransparentRunner.RejitTimeout, token, targetToken: targetToken),
        RepairAssociation: TransparentRunner.RepairAssociation,
        NewRejitLogPath: RejitLog.NewPath,
        DeleteRejitLog: RejitLog.TryDelete,
        WriteSelectedPath: path => SaveHookSettings.WriteSelectedPath(path),
        WriteAutomaticPath: () => SaveHookSettings.WriteAutomaticPath(),
        ReadAutomaticPathEnabled: () => SaveHookSettings.ReadAutomaticPathEnabled(),
        TryWriteDetectedPath: path => SaveHookSettings.TryWriteDetectedPath(path));
}

/// <summary>설치 경로 확인 결과. Choices가 비어 있지 않으면 사용자가 직접 고른다.</summary>
internal sealed record TransparentLaunchResolution(
    LaunchPlan? Plan, bool UseHook, bool Discovered, IReadOnlyList<string> Choices);
