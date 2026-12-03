using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HwpSaveHook.Launcher;
using HwpSaveHook.Launcher.Discovery;
using HwpSaveHook.Launcher.Execution;
using HwpSaveHook.Launcher.Inspection;
using HwpSaveHook.Launcher.Platform;
using HwpSaveHook.Launcher.Update;

namespace HwpSaveHook.Launcher.Tests;

/// <summary>버전 호환: 실행 파일 구조 판정 (원본 Program.cs 1351-1516에서 분리).</summary>
internal static class BuildInspectionTests
{
    public static async Task RunAsync(TestHarness h)
    {
        // --- 버전 호환: 실행 파일 구조 판정 ---
        {
            HwpBuildInfo native = HwpBuildInspector.Inspect(Environment.ProcessPath!);
            h.Check("inspect: native apphost is classified as native", native.Kind == HwpBuildKind.Native && !native.HasCompatibleTarget);

            HwpBuildInfo anyCpu = HwpBuildInspector.Inspect(typeof(SaveHookLauncher).Assembly.Location);
            h.Check("inspect: managed AnyCPU library has no target and is not x86-only",
                anyCpu.Kind == HwpBuildKind.Managed && anyCpu.TargetToken is null && !anyCpu.IsX86 && anyCpu.Mvid is not null);

            h.Check("inspect: garbage bytes are unreadable",
                HwpBuildInspector.InspectImage([0x4D, 0x5A, 0x00]).Kind == HwpBuildKind.Unreadable);

            // ISSUE-001: 변조된 바이너리가 파서 예외를 밖으로 흘리면 안 된다.
            byte[] coreImage = File.ReadAllBytes(typeof(SaveHookLauncher).Assembly.Location);
            bool parserSurvives = true;
            for (int mutation = 0; mutation < 64 && parserSurvives; mutation++)
            {
                byte[] mutated = (byte[])coreImage.Clone();
                mutated[(mutation * 997) % mutated.Length] ^= 0xFF;
                try { HwpBuildInspector.InspectImage(mutated); }
                catch { parserSurvives = false; }
            }
            h.Check("inspect: single-byte mutations never escape the parser", parserSurvives);
            bool truncatedSurvives = true;
            try { HwpBuildInspector.InspectImage(coreImage[..1024]); }
            catch { truncatedSurvives = false; }
            h.Check("inspect: truncated image is unreadable, not fatal",
                truncatedSurvives && HwpBuildInspector.InspectImage(coreImage[..1024]).Kind == HwpBuildKind.Unreadable);

            h.Check("inspect: product names follow the HOffice major version",
                HwpBuildInspector.DescribeProduct("10.0.0.1") == "한글 2018" &&
                HwpBuildInspector.DescribeProduct("11.0.0.2") == "한글 2020" &&
                HwpBuildInspector.DescribeProduct("12.0.0.4645") == "한글 2022" &&
                HwpBuildInspector.DescribeProduct("13.0.0.100") == "한글 2024");

            // 실제 한글 2022가 설치된 PC에서는 실기 빌드로 카탈로그 값을 교차 확인한다.
            string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "HNC", "Office 2022", "HOffice120", "Bin", "Hwp.exe");
            KnownHwpBuild verified = HwpBuildCatalog.Verified[0];
            if (File.Exists(installed) && string.Equals(SaveHookLauncher.TryHashFile(installed), verified.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                HwpBuildInfo real = HwpBuildInspector.Inspect(installed);
                h.Check("inspect: installed Hangul 2022 matches the catalog MVID and token",
                    real.HasCompatibleTarget && real.Mvid == verified.Mvid && real.TargetToken == verified.TargetToken);
                h.Check("inspect: installed Hangul 2022 target body matches the IL fingerprint",
                    real.TargetSemanticsMatch && real.TargetCalls.Contains("IsGovernmentProduct") &&
                    real.TargetCalls.Contains("IsEducationProduct") && real.TargetCalls.Contains("GetUniqueHwpxPath"));
                LaunchPlan realPlan = SaveHookLauncher.CreatePlan(installed, Environment.ProcessPath!, SaveHookLauncher.ProfilerClsid,
                    ClrKind.NetFramework, SaveHookLauncher.DefaultExpectedSha256);
                h.Check("plan: verified build uses verified mode and catalog token",
                    realPlan.Hooked && realPlan.TargetMode == TargetMode.Verified &&
                    realPlan.ProfilerEnvironment[SaveHookLauncher.TargetModeVariable] == "verified" &&
                    realPlan.ProfilerEnvironment[SaveHookLauncher.TargetTokenVariable] == "0x06000244");
                LaunchPlan realPinMismatch = SaveHookLauncher.CreatePlan(installed, Environment.ProcessPath!, SaveHookLauncher.ProfilerClsid,
                    ClrKind.NetFramework, new string('0', 64), allowCompatible: true);
                h.Check("plan: installed build with a wrong explicit pin is refused even with --allow-compatible",
                    !realPinMismatch.Hooked && realPinMismatch.Reason == "expected-hash-mismatch");
            }
            else
            {
                Console.WriteLine("  SKIP  inspect: Hangul 2022 12.0.0.4645 is not installed");
            }

            string installed2024 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "HNC", "Office 2024", "HOffice130", "Bin", "Hwp.exe");
            if (File.Exists(installed2024) && HwpBuildInspector.TryGetFileVersion(installed2024) == "13.0.0.4288")
            {
                HwpBuildInfo real = HwpBuildInspector.Inspect(installed2024);
                h.Check("inspect: Hangul 2024 finds the moved conversion method and its fingerprint",
                    real.HasCompatibleTarget && real.TargetCalls.Contains("GetUniqueHwpxPath"));

                LaunchPlan beforeOptIn = SaveHookLauncher.CreatePlan(installed2024, Environment.ProcessPath!,
                    SaveHookLauncher.ProfilerClsid, ClrKind.NetFramework, SaveHookLauncher.DefaultExpectedSha256);
                h.Check("plan: Hangul 2024 still requires the compatibility opt-in",
                    !beforeOptIn.Hooked && beforeOptIn.Reason == "compatible-needs-opt-in");

                LaunchPlan plan = SaveHookLauncher.CreatePlan(installed2024, Environment.ProcessPath!,
                    SaveHookLauncher.ProfilerClsid, ClrKind.NetFramework, SaveHookLauncher.DefaultExpectedSha256,
                    allowCompatible: true);
                h.Check("plan: Hangul 2024 uses the token found in the installed executable",
                    real.TargetToken is int token && plan.Hooked && plan.TargetToken == token &&
                    plan.TargetMode == TargetMode.Compatible &&
                    plan.ProfilerEnvironment[SaveHookLauncher.TargetTokenVariable] == $"0x{token:X8}");
            }
            else
            {
                Console.WriteLine("  SKIP  inspect: Hangul 2024 13.0.0.4288 is not installed");
            }

            var compatible = new HwpBuildInfo(HwpBuildKind.Managed, "13.0.0.1", "한글 2024", true, Guid.NewGuid(), "v4.0.30319", 0x06000250, null)
            {
                TargetCalls = ["IsNullOrEmpty", "IsEducationProduct", "GetUniqueHwpxPath"],
            };
            h.Check("structure: compatible build needs opt-in",
                SaveHookLauncher.EvaluateStructure(compatible, "AA", allowCompatible: false) is
                    { Decision: HookDecision.RunWithoutHook, Reason: "compatible-needs-opt-in" });
            h.Check("structure: compatible build hooks after opt-in",
                SaveHookLauncher.EvaluateStructure(compatible, "AA", allowCompatible: true) is
                    { Decision: HookDecision.Hook, Reason: "compatible-signature" });
            h.Check("structure: native build is never hooked",
                SaveHookLauncher.EvaluateStructure(compatible with { Kind = HwpBuildKind.Native, TargetToken = null }, "AA", true) is
                    { Decision: HookDecision.RunWithoutHook, Reason: "native-build-unsupported" });
            h.Check("structure: managed build without the method is not hooked",
                SaveHookLauncher.EvaluateStructure(compatible with { TargetToken = null }, "AA", true) is
                    { Reason: "target-not-found" });
            h.Check("structure: same signature without edition check and HWPX path is not hooked",
                SaveHookLauncher.EvaluateStructure(compatible with { TargetCalls = ["IsNullOrEmpty", "EndsWith"] }, "AA", true) is
                    { Decision: HookDecision.RunWithoutHook, Reason: "target-semantics-differ" });
            h.Check("structure: government edition check also satisfies the fingerprint",
                SaveHookLauncher.EvaluateStructure(compatible with { TargetCalls = ["IsGovernmentProduct", "GetUniqueHwpxPath"] }, "AA", true) is
                    { Reason: "compatible-signature" });
            // ISSUE-001: 호출은 같아도 순서가 뒤바뀌면(검증 전 경로 생성 등) 의미가 다를 수 있어 거부한다.
            h.Check("structure: edition check after the unique path is not hooked",
                SaveHookLauncher.EvaluateStructure(compatible with { TargetCalls = ["GetUniqueHwpxPath", "IsEducationProduct"] }, "AA", true) is
                    { Decision: HookDecision.RunWithoutHook, Reason: "target-semantics-differ" });
            h.Check("structure: unique path without any edition check is not hooked",
                SaveHookLauncher.EvaluateStructure(compatible with { TargetCalls = ["IsNullOrEmpty", "GetUniqueHwpxPath"] }, "AA", true) is
                    { Decision: HookDecision.RunWithoutHook, Reason: "target-semantics-differ" });
            h.Check("structure: ordered fingerprint still accepts the verified shape",
                HwpBuildInspector.MatchesSemantics(["IsNullOrEmpty", "IsEducationProduct", "GetUniqueHwpxPath"]) &&
                HwpBuildInspector.MatchesSemantics(["IsGovernmentProduct", "GetUniqueHwpxPath"]) &&
                !HwpBuildInspector.MatchesSemantics(["GetUniqueHwpxPath", "IsGovernmentProduct"]));
            h.Check("structure: AnyCPU build is not hooked by the x86 profiler",
                SaveHookLauncher.EvaluateStructure(compatible with { IsX86 = false }, "AA", true) is
                    { Decision: HookDecision.RunWithoutHook, Reason: "unsupported-architecture" });
            // 감사 갭: 대상 메서드가 있어도 64비트면 사유가 target-not-found가 아니라 아키텍처여야 한다.
            h.Check("structure: 64-bit build with the target method reports architecture, not a missing method",
                SaveHookLauncher.EvaluateStructure(
                    compatible with { IsX86 = false, TargetCalls = ["IsEducationProduct", "GetUniqueHwpxPath"] },
                    "AA", true) is { Decision: HookDecision.RunWithoutHook, Reason: "unsupported-architecture" } &&
                SaveHookLauncher.DescribePlan(new LaunchPlan("hwp", false, "unsupported-architecture", null,
                    SaveHookLauncher.ProfilerClsid, null, SaveHookLauncher.DefaultExpectedSha256,
                    new Dictionary<string, string>())).Contains("64비트"));

            const int pid = 77;
            string line = $"2026-11-27 10:00:00.000 [pid {pid}] ReJITState: token=0x06000250 state=";
            h.Check("ReJIT: custom target token is tracked",
                RejitLog.ReadStatus([line + "il-installed", line + "compiled"], pid, 0x06000250) == RejitStatus.Applied &&
                RejitLog.ReadStatus([line + "il-installed", line + "compiled"], pid) == RejitStatus.NotObserved);

            h.Check("ReJIT: reused PID does not inherit an older failed record",
                RejitLog.ReadStatusForStart([line + "failed"], pid, 0x06000250, new DateTime(2026, 11, 27, 10, 1, 0))
                    == RejitStatus.NotObserved);
            bool denied = false;
            try { SaveHookLauncher.ValidateTransparentState(true, RunningHangulState.Unknown, null); }
            catch (HangulAlreadyRunningException) { denied = true; }
            h.Check("transparent: unreadable state requires explicit approval", denied);
            SaveHookLauncher.ValidateTransparentState(true, RunningHangulState.Unknown, RunningHangulState.Unknown);
            h.Check("transparent: approval for unreadable state does not cover a newly failed instance",
                RejectsLaunch(() => SaveHookLauncher.ValidateTransparentState(true, RunningHangulState.SomeUnhooked, RunningHangulState.Unknown)));

            // ISSUE-001: 다른 런처가 막 띄운 한글은 프로파일러·ReJIT 기록 전이라 미적용처럼 보인다.
            bool startingSignalled = false;
            try { SaveHookLauncher.ValidateTransparentState(true, RunningHangulState.SomeUnhooked, null, hangulStarting: true); }
            catch (HangulStartingException) { startingSignalled = true; }
            catch (HangulAlreadyRunningException) { }
            h.Check("transparent: a just-started Hangul asks the caller to wait instead of refusing", startingSignalled);
            h.Check("transparent: an older unhooked Hangul is still refused",
                RejectsLaunch(() => SaveHookLauncher.ValidateTransparentState(true, RunningHangulState.SomeUnhooked, null, hangulStarting: false)));
            bool otherInstallationRefused = false;
            try { SaveHookLauncher.ValidateTransparentState(true, RunningHangulState.OtherInstallation, null, hangulStarting: true); }
            catch (HangulStartingException) { }
            catch (HangulAlreadyRunningException) { otherInstallationRefused = true; }
            h.Check("transparent: another installation is refused even while it starts", otherInstallationRefused);

            {
                var states = new Queue<RunningHangulState>([RunningHangulState.SomeUnhooked, RunningHangulState.Unknown, RunningHangulState.Pending]);
                int reads = 0;
                RunningHangulState settled = HangulProcesses.WaitForSettledState(() => { reads++; return states.Dequeue(); },
                    () => true, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(1));
                h.Check("settle: waits through the start-up window until the request is accepted",
                    settled == RunningHangulState.Pending && reads == 3);

                int oldReads = 0;
                RunningHangulState old = HangulProcesses.WaitForSettledState(() => { oldReads++; return RunningHangulState.SomeUnhooked; },
                    () => false, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(1));
                h.Check("settle: an instance outside the start-up window is reported at once",
                    old == RunningHangulState.SomeUnhooked && oldReads == 1);

                var watch = Stopwatch.StartNew();
                RunningHangulState stuck = HangulProcesses.WaitForSettledState(() => RunningHangulState.Unknown,
                    () => true, TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(10));
                h.Check("settle: the wait is bounded and returns the last observed state",
                    stuck == RunningHangulState.Unknown && watch.Elapsed < TimeSpan.FromSeconds(3));

                bool settleCanceled = false;
                using var settleCancel = new CancellationTokenSource();
                settleCancel.Cancel();
                try { HangulProcesses.WaitForSettledState(() => RunningHangulState.Unknown, () => true,
                    TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(1), settleCancel.Token); }
                catch (OperationCanceledException) { settleCanceled = true; }
                h.Check("settle: cancellation stops the wait", settleCanceled);
            }

            bool RejectsLaunch(Action launch)
            {
                try { launch(); return false; }
                catch (HangulAlreadyRunningException) { return true; }
            }
            string settings = h.NewTempDir();
            try
            {
                h.Check("settings: compatible mode defaults to off", !SaveHookSettings.ReadCompatibleEnabled(settings));
                SaveHookSettings.WriteCompatibleEnabled(true, settings);
                h.Check("settings: compatible mode persists", SaveHookSettings.ReadCompatibleEnabled(settings));
            }
            finally
            {
                try { Directory.Delete(settings, recursive: true); } catch { /* best effort */ }
            }
        }

                await Task.CompletedTask;
    }
}
