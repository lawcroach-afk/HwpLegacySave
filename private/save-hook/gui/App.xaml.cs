using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using HwpSaveHook.Launcher;
using HwpSaveHook.Launcher.Discovery;
using HwpSaveHook.Launcher.Execution;
using HwpSaveHook.Launcher.Inspection;
using HwpSaveHook.Launcher.Platform;
using HwpSaveHook.Launcher.Update;

namespace HwpSaveHook.Gui;

public partial class App : Application
{
    private async void App_Startup(object sender, StartupEventArgs e)
    {
        if (e.Args.Length > 0 && e.Args[0] == "--export-worker")
        {
            Shutdown(HwpxExport.RunWorker(e.Args));
            return;
        }

        if (e.Args.Length > 0 && e.Args[0] == "--smoke")
        {
            try
            {
                string directory = AppDomain.CurrentDomain.BaseDirectory;
                if (!UpdateInstaller.CheckRuntimeFiles(directory))
                {
                    Shutdown(1);
                    return;
                }
                _ = new MainWindow(smoke: true);
                _ = new InstallationChoiceWindow(["Hwp 2022", "Hwp 2024"]);
                Shutdown(0);
            }
            catch (Exception)
            {
                Shutdown(1);
            }
            return;
        }

        if (e.Args.Length > 0 && e.Args[0] is "--apply-update" or "--recover-update")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Task.Run(() => ApplyUpdate(e.Args)));
            return;
        }

        string launcher = WindowsIntegration.GetCurrentLauncherExecutablePath();
        if (!UpdateInstaller.CanRelaunch(Path.GetDirectoryName(launcher)!))
        {
            try
            {
                using Process helper = UpdateInstaller.LaunchRecoveryHelper(launcher, e.Args);
                Shutdown(0);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                          System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                MessageBox.Show($"중단된 업데이트를 복구하지 못했습니다.\n{error.Message}", Title,
                    MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
            return;
        }

        var (isOpenMode, forwardedArgs) = SaveHookSettings.ParseOpenArgs(e.Args);
        if (!isOpenMode)
        {
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
            return;
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        int exitCode = await RunTransparentAsync(forwardedArgs);
        Shutdown(exitCode);
    }

    /// <summary>임시 폴더에 복사된 헬퍼로 실행될 때 설치 폴더를 교체한다.</summary>
    private static int ApplyUpdate(string[] args)
    {
        string? Value(string name)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }

        string? installDir = Value("--install-dir");
        if (installDir is null ||
            !int.TryParse(Value("--parent-pid"), NumberStyles.None, CultureInfo.InvariantCulture, out int parent) ||
            !long.TryParse(Value("--parent-start"), NumberStyles.None, CultureInfo.InvariantCulture, out long parentStart))
        {
            return 2;
        }

        string helper = WindowsIntegration.GetCurrentLauncherExecutablePath();
        bool recovering = args[0] == "--recover-update";
        int forwardIndex = Array.IndexOf(args, "--forward");
        string[] forwardedArgs = forwardIndex < 0 ? [] : args.Skip(forwardIndex + 1).ToArray();
        UpdateResult result;
        while (true)
        {
            result = recovering
                ? UpdateInstaller.RecoverAfterParentExit(helper, installDir, parent, parentStart)
                : UpdateInstaller.Apply(helper, installDir, parent, parentStart, SaveHookLauncher.IsHangulRunningInSession);
            if (result.Status is not ("failed" or "recovery-required")) break;

            if (!recovering)
            {
                MessageBox.Show(result.Message ?? "업데이트를 완료하지 못했습니다.", Title,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                break;
            }

            // 복구가 끝나야 문서를 열 수 있다. 한글을 닫고 다시 시도할 기회를 주고, 열려던 문서를 알려 준다.
            var (isOpenMode, documents) = SaveHookSettings.ParseOpenArgs(forwardedArgs);
            string pending = isOpenMode && documents.Length > 0
                ? $"\n\n열려던 문서: {string.Join(", ", documents)}\n복구가 끝나면 이 문서를 엽니다."
                : "";
            MessageBoxResult answer = MessageBox.Show(
                $"{result.Message ?? "중단된 업데이트를 복구하지 못했습니다."}{pending}\n\n한글을 닫은 뒤 [확인]을 누르면 다시 시도합니다.",
                Title, MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.OK) break;
        }
        // "failed"는 설치 파일을 바꾸기 전에 멈춘 경우다(한글 실행 중, 검증 실패 등). 이전 런처가 이미 종료됐으면
        // 그대로 다시 열어 사용자가 닫힌 런처를 직접 찾지 않게 한다. 이전 런처가 아직 살아 있으면(대기 시간 초과) 열지 않는다.
        bool unchangedAfterFailure = !recovering && result.Status == "failed" &&
                                     !UpdateInstaller.IsProcessRunning(parent, parentStart);
        if (args.Contains("--relaunch") &&
            (result.Status is ("applied" or "rolled-back" or "recovered") || unchangedAfterFailure) &&
            UpdateInstaller.CanRelaunch(installDir))
        {
            string launcher = Path.Combine(installDir, "HwpSaveHook.exe");
            try
            {
                string arguments = string.Join(" ", forwardedArgs.Select(UpdateInstaller.QuoteArgument));
                using Process? restarted = Process.Start(new ProcessStartInfo(launcher, arguments)
                    { UseShellExecute = false, WorkingDirectory = installDir });
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                MessageBox.Show($"업데이트 후 런처를 다시 열지 못했습니다.\n{launcher}\n{error.Message}",
                    "한글 HWP 저장 런처", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        return result.Status is "applied" or "recovered" || (recovering && result.Status == "rolled-back") ? 0 : 1;
    }

    private const string Title = "한글 HWP 저장 런처";

    private static async Task<int> RunTransparentAsync(string[] forwardedArgs)
    {
        try
        {
            // 한컴 업데이트나 기본 앱 변경으로 풀린 한글 문서 연결을 다시 감싼다(연동을 켠 사용자만).
            await Task.Run(TryRepairAssociation);

            LaunchPlan? plan;
            bool useHook;
            while (true)
            {
                var launch = await HwpInstallations.InspectWithTimeoutAsync(token =>
                {
                    LaunchPathResolution path = HwpInstallations.ResolveLaunchPath(token);
                    token.ThrowIfCancellationRequested();
                    if (path.Path is null) return (Plan: (LaunchPlan?)null, UseHook: false, Path: path);

                    bool enabled = SaveHookSettings.ReadHookEnabled();
                    LaunchPlan resolved = SaveHookLauncher.CreatePlan(path.Path, SaveHookLauncher.DefaultProfilerPath,
                        SaveHookLauncher.ProfilerClsid, ClrKind.NetFramework, SaveHookLauncher.DefaultExpectedSha256,
                        forceRunWithoutHook: !enabled, allowCompatible: SaveHookSettings.ReadCompatibleEnabled());
                    return (Plan: (LaunchPlan?)resolved, UseHook: enabled, Path: path);
                }, TimeSpan.FromSeconds(15));

                if (launch.Path.Choices.Count > 0)
                {
                    var choice = new InstallationChoiceWindow(launch.Path.Choices);
                    if (choice.ShowDialog() != true) return 0;
                    if (choice.SelectedPath is string selected) SaveHookSettings.WriteSelectedPath(selected);
                    else SaveHookSettings.WriteAutomaticPath();
                    continue;
                }

                plan = launch.Plan;
                useHook = launch.UseHook;
                if (launch.Path.Discovered && SaveHookSettings.ReadAutomaticPathEnabled())
                    await Task.Run(() => SaveHookSettings.TryWriteDetectedPath(plan?.HwpPath));
                break;
            }

            if (plan is null)
            {
                MessageBox.Show(
                    "한글 실행 파일(Hwp.exe)을 찾을 수 없습니다.\n한글 HWP 저장 런처(HwpSaveHook.exe)를 먼저 실행해 한글 경로를 지정해 주세요.",
                    "한글 HWP 저장 런처",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return 3;
            }

            RunningHangulState running = await Task.Run(() => HangulProcesses.GetStateForPath(plan.HwpPath,
                plan.Hooked ? plan.TargetToken : null));
            RunningHangulState? approvedUnverifiedState = null;
            if (running == RunningHangulState.OtherInstallation)
            {
                MessageBox.Show(
                    "선택한 경로와 다른 한글이 실행 중입니다.\n열린 문서를 저장하고 한글을 모두 닫은 뒤 다시 여세요.",
                    Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return 0;
            }

            if (useHook && !plan.Hooked)
            {
                // 예: 한컴 자동 업데이트로 Hwp.exe 빌드가 바뀐 경우. 조용히 일반 모드로 열면 HWPX로 저장된다.
                MessageBoxResult answer = MessageBox.Show(
                    "HWP 저장 모드를 적용할 수 없어 한글을 일반 모드로 엽니다.\n" +
                    "이 상태로 저장하면 HWPX(.hwpx)로 바뀔 수 있습니다.\n\n" +
                    $"사유: {SaveHookLauncher.DescribePlan(plan)}\n\n" +
                    "일반 모드로 열까요? 한글 HWP 저장 런처(HwpSaveHook.exe)를 열면 자세한 상태를 볼 수 있습니다.",
                    Title, MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
                if (answer != MessageBoxResult.OK) return 0;
            }
            else if (plan.Hooked && running is RunningHangulState.SomeUnhooked or RunningHangulState.Unknown)
            {
                string reason = running == RunningHangulState.SomeUnhooked
                    ? "이미 실행 중인 한글에 HWP 저장 모드를 적용하지 못했습니다."
                    : "이미 실행 중인 한글에 HWP 저장 모드가 적용됐는지 확인할 수 없습니다.";
                MessageBoxResult answer = MessageBox.Show(
                    $"{reason}\n그 한글 창에서 문서를 저장하면 HWPX(.hwpx)로 바뀔 수 있습니다. 그래도 문서를 열까요?",
                    Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes) return 0;
                approvedUnverifiedState = running;
            }

            string? log = plan.Hooked ? RejitLog.NewPath() : null;
            TransparentLaunchResult result = await Task.Run(() =>
                UpdateTransaction.UseRuntimeFiles(AppDomain.CurrentDomain.BaseDirectory,
                    () => SaveHookLauncher.LaunchTransparent(plan, forwardedArgs, log, approvedUnverifiedState)));
            using Process child = result.Process;
            if (log is not null)
            {
                RejitStatus status = await RejitLog.WaitAsync(child, log, waitForCompilation: false,
                    TimeSpan.FromSeconds(12), targetToken: plan.TargetToken);
                if (status is RejitStatus.NotObserved or RejitStatus.ProcessExited or RejitStatus.Failed)
                {
                    RunningHangulState final = await Task.Run(() => HangulProcesses.GetStateForPath(plan.HwpPath, plan.TargetToken));
                    bool forwarded = status == RejitStatus.ProcessExited &&
                        (final is RunningHangulState.AllHooked or RunningHangulState.Pending || final == approvedUnverifiedState);
                    if (!forwarded)
                    {
                        MessageBox.Show("열린 한글에 HWP 저장 모드를 적용했는지 확인할 수 없습니다. 저장한 파일의 확장자와 형식을 확인해 주세요.",
                            Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                        return 5;
                    }
                    // 문서를 기존 창으로 넘기고 끝난 실행의 로그는 다시 쓰이지 않는다. 쌓이면 실행 중인 한글의 로그 보존 한도를 잠식한다.
                    RejitLog.TryDelete(log);
                }
            }
            return 0;
        }
        catch (TimeoutException)
        {
            MessageBox.Show(
                "한글 설치 경로 확인 시간이 초과되었습니다.\n한글 HWP 저장 런처를 실행해 Hwp.exe 경로를 직접 지정해 주세요.",
                "한글 HWP 저장 런처",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return 4;
        }
        catch (Exception error)
        {
            MessageBox.Show(
                $"한글을 실행하지 못했습니다.\n{error.Message}",
                "한글 HWP 저장 런처",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return 1;
        }
    }

    private static void TryRepairAssociation()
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
