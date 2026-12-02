using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HwpSaveHook.Launcher;
using HwpSaveHook.Launcher.Discovery;
using HwpSaveHook.Launcher.Execution;
using HwpSaveHook.Launcher.Inspection;
using HwpSaveHook.Launcher.Platform;
using HwpSaveHook.Launcher.Update;

namespace HwpSaveHook.Launcher.Tests;

/// <summary>투명 실행 코어 판정과 오케스트레이션 (TransparentRunner에서 분리된 로직).</summary>
internal static class TransparentRunnerTests
{
    private static LaunchPlan UnhookedPlan() => new(
        @"C:\Hnc\Hwp.exe", false, "forced-no-hook", null, SaveHookLauncher.ProfilerClsid,
        null, SaveHookLauncher.DefaultExpectedSha256,
        new Dictionary<string, string>(StringComparer.Ordinal));

    private static LaunchPlan HookedPlan() => new(
        @"C:\Hnc\Hwp.exe", true, "build-hash-match", @"C:\profiler\HwpSaveHookProfiler.dll",
        SaveHookLauncher.ProfilerClsid, new string('a', 64), SaveHookLauncher.DefaultExpectedSha256,
        new Dictionary<string, string>(StringComparer.Ordinal));

    private sealed class StubInteraction : ITransparentInteraction
    {
        public Func<IReadOnlyList<string>, (bool, string?)> Choose = _ => (false, null);
        public Func<string, bool> NormalMode = _ => false;
        public Func<string, bool> Unverified = _ => false;

        public (bool Confirmed, string? SelectedPath) ChooseInstallation(IReadOnlyList<string> choices) =>
            Choose(choices);

        public bool ConfirmNormalMode(string detail) => NormalMode(detail);

        public bool ConfirmUnverifiedRunning(string reason) => Unverified(reason);
    }

    private static TransparentOperations Ops(
        Func<CancellationToken, Task<TransparentLaunchResolution>>? resolve = null,
        Func<LaunchPlan, CancellationToken, Task<RunningHangulState>>? settled = null) =>
        new(
            ResolveLaunchAsync: resolve ?? (_ => Task.FromResult(new TransparentLaunchResolution(null, false, false, []))),
            ReadSettledStateAsync: settled ?? ((_, _) => Task.FromResult(RunningHangulState.None)),
            ReadFinalStateAsync: (_, _) => Task.FromResult(RunningHangulState.None),
            WaitRejitAsync: (_, _, _, _) => Task.FromResult(RejitStatus.NotObserved),
            RepairAssociation: () => { },
            NewRejitLogPath: () => Path.Combine(Path.GetTempPath(), "hwp-test.log"),
            DeleteRejitLog: _ => { },
            WriteSelectedPath: _ => { },
            WriteAutomaticPath: () => { },
            ReadAutomaticPathEnabled: () => false,
            TryWriteDetectedPath: _ => { });

    public static async Task RunAsync(TestHarness h)
    {
        h.Check("transparent decision: unhooked plan with hook enabled asks normal mode",
            TransparentRunner.ShouldAskNormalMode(true, UnhookedPlan()));
        h.Check("transparent decision: hooked plan never asks normal mode",
            !TransparentRunner.ShouldAskNormalMode(true, HookedPlan()));
        h.Check("transparent decision: hook disabled never asks normal mode",
            !TransparentRunner.ShouldAskNormalMode(false, UnhookedPlan()));

        h.Check("transparent decision: running unhooked instance asks for confirmation",
            TransparentRunner.ShouldAskUnverified(HookedPlan(), RunningHangulState.SomeUnhooked, null));
        h.Check("transparent decision: an approved state is not asked again",
            !TransparentRunner.ShouldAskUnverified(HookedPlan(), RunningHangulState.SomeUnhooked, RunningHangulState.SomeUnhooked));
        h.Check("transparent decision: unhooked plan never asks unverified confirmation",
            !TransparentRunner.ShouldAskUnverified(UnhookedPlan(), RunningHangulState.SomeUnhooked, null));
        h.Check("transparent decision: quiet state needs no confirmation",
            !TransparentRunner.ShouldAskUnverified(HookedPlan(), RunningHangulState.None, null));
        h.Check("transparent decision: unverified reason names the failure",
            TransparentRunner.UnverifiedReason(RunningHangulState.SomeUnhooked).Contains("적용하지 못했습니다") &&
            TransparentRunner.UnverifiedReason(RunningHangulState.Unknown).Contains("확인할 수 없습니다"));

        h.Check("transparent decision: an exited child forwarded to a hooked window succeeds",
            TransparentRunner.IsForwarded(RejitStatus.ProcessExited, RunningHangulState.AllHooked, null));
        h.Check("transparent decision: an exited child forwarded to a pending window succeeds",
            TransparentRunner.IsForwarded(RejitStatus.ProcessExited, RunningHangulState.Pending, null));
        h.Check("transparent decision: an exited child matches an approved unverified state",
            TransparentRunner.IsForwarded(RejitStatus.ProcessExited, RunningHangulState.SomeUnhooked, RunningHangulState.SomeUnhooked));
        h.Check("transparent decision: an exited child without a receiving window is reported",
            !TransparentRunner.IsForwarded(RejitStatus.ProcessExited, RunningHangulState.None, null));
        h.Check("transparent decision: a live observation is never treated as forwarded",
            !TransparentRunner.IsForwarded(RejitStatus.Applied, RunningHangulState.AllHooked, null));

        h.Check("transparent decision: starting retries twice",
            TransparentRunner.ShouldRetryOnStarting(0) && TransparentRunner.ShouldRetryOnStarting(1) &&
            !TransparentRunner.ShouldRetryOnStarting(2));

        var stub = new StubInteraction();
        TransparentResult cancelled = await TransparentRunner.RunAsync([], Path.GetTempPath(), stub,
            Ops(resolve: _ => Task.FromResult(new TransparentLaunchResolution(
                null, false, false, [@"C:\a\Hwp.exe", @"C:\b\Hwp.exe"]))));
        h.Check("transparent run: cancelling the installation choice exits quietly",
            cancelled.ExitCode == 0 && cancelled.NoticeMessage is null);

        TransparentResult missing = await TransparentRunner.RunAsync([], Path.GetTempPath(), stub, Ops());
        h.Check("transparent run: a missing installation reports exit 3",
            missing.ExitCode == 3 && missing.NoticeMessage is not null && missing.NoticeMessage.Contains("Hwp.exe"));

        TransparentResult timeout = await TransparentRunner.RunAsync([], Path.GetTempPath(), stub,
            Ops(resolve: _ => throw new TimeoutException("slow")));
        h.Check("transparent run: a slow installation check reports exit 4", timeout.ExitCode == 4);

        TransparentResult other = await TransparentRunner.RunAsync([], Path.GetTempPath(), stub,
            Ops(resolve: _ => Task.FromResult(new TransparentLaunchResolution(
                    HookedPlan(), true, false, [])),
                settled: (_, _) => Task.FromResult(RunningHangulState.OtherInstallation)));
        h.Check("transparent run: another installation exits quietly with a notice",
            other.ExitCode == 0 && other.NoticeMessage is not null && other.NoticeMessage.Contains("다른 한글"));

        var refuseNormal = new StubInteraction { NormalMode = _ => false };
        TransparentResult declined = await TransparentRunner.RunAsync([], Path.GetTempPath(), refuseNormal,
            Ops(resolve: _ => Task.FromResult(new TransparentLaunchResolution(
                    UnhookedPlan(), true, false, []))));
        h.Check("transparent run: declining normal mode exits quietly without launching",
            declined.ExitCode == 0 && declined.NoticeMessage is null);

        await Task.CompletedTask;
    }
}
