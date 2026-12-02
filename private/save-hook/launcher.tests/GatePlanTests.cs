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

/// <summary>실행 계획 게이트·프로파일러 환경·명시적 해시 핀 (원본 Program.cs 87-212에서 분리).</summary>
internal static class GatePlanTests
{
    public static async Task RunAsync(TestHarness h)
    {
        // --- CreatePlan 게이트: 운영 경로가 쓰는 판정 ---
        {
            string dir = h.NewTempDir();
            try
            {
                string fakeHwp = Path.Combine(dir, "Hwp.exe");
                string profilerDll = Path.Combine(dir, "HwpSaveHookProfiler.dll");
                File.WriteAllText(fakeHwp, "gate");
                File.WriteAllText(profilerDll, "dll");
                string pin = SaveHookLauncher.TryHashFile(fakeHwp)!;

                var unreadable = SaveHookLauncher.CreatePlan(Path.Combine(dir, "missing", "Hwp.exe"), profilerDll,
                    SaveHookLauncher.ProfilerClsid, ClrKind.Auto, pin);
                h.Check("gate: hwp unreadable -> RunWithoutHook(hwp-unreadable)",
                    !unreadable.Hooked && unreadable.Reason == "hwp-unreadable" && unreadable.ActualSha256 is null);

                var lowerPin = SaveHookLauncher.CreatePlan(fakeHwp, profilerDll, SaveHookLauncher.ProfilerClsid,
                    ClrKind.Auto, pin.ToLowerInvariant());
                h.Check("gate: hash pin match is case-insensitive", lowerPin.Hooked && lowerPin.Reason == "explicit-hash-match");
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

        // --- BuildProfilerEnvironment ---
        var netfx = SaveHookLauncher.BuildProfilerEnvironment("x.dll", SaveHookLauncher.ProfilerClsid, ClrKind.NetFramework);
        h.Check("env netfx: COR_ENABLE_PROFILING=1", netfx.TryGetValue("COR_ENABLE_PROFILING", out var e1) && e1 == "1");
        h.Check("env netfx: COR_PROFILER=CLSID", netfx.TryGetValue("COR_PROFILER", out var e2) && e2 == SaveHookLauncher.ProfilerClsid);
        h.Check("env netfx: COR_PROFILER_PATH is absolute", netfx.TryGetValue("COR_PROFILER_PATH", out var e3) && Path.IsPathFullyQualified(e3));
        h.Check("env netfx: sets _PATH_32 for x86 child", netfx.ContainsKey("COR_PROFILER_PATH_32"));
        h.Check("env netfx: does NOT set CORECLR_*", !netfx.ContainsKey("CORECLR_ENABLE_PROFILING"));

        var core = SaveHookLauncher.BuildProfilerEnvironment("x.dll", SaveHookLauncher.ProfilerClsid, ClrKind.NetCore);
        h.Check("env core: CORECLR_ENABLE_PROFILING=1", core.TryGetValue("CORECLR_ENABLE_PROFILING", out var c1) && c1 == "1");
        h.Check("env core: does NOT set COR_*", !core.ContainsKey("COR_ENABLE_PROFILING"));

        var auto = SaveHookLauncher.BuildProfilerEnvironment("x.dll", SaveHookLauncher.ProfilerClsid, ClrKind.Auto);
        h.Check("env auto: sets BOTH families", auto.ContainsKey("COR_ENABLE_PROFILING") && auto.ContainsKey("CORECLR_ENABLE_PROFILING"));

        // env must never carry an inlining/ReJIT flag (profiler-side concern, 설계 §4/§6-3)
        h.Check("env: no inlining env var leaks in", !auto.ContainsKey("COR_PRF_DISABLE_INLINING"));

        // --- CreatePlan: fail-safe when profiler missing (현재 상태: 프로파일러 미빌드) ---
        {
            string dir = h.NewTempDir();
            try
            {
                // 기대 해시와 "일치하는" 가짜 Hwp.exe를 만들 수는 없으니(내용→해시 역산 불가),
                // 임의 내용 파일로 해시를 실제 계산해 그 값을 기대값으로 넘겨 match 경로를 검증한다.
                string fakeHwp = Path.Combine(dir, "Hwp.exe");
                File.WriteAllText(fakeHwp, "not really hwp");
                string realHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fakeHwp)));

                string missingProfiler = Path.Combine(dir, "nope", "HwpSaveHookProfiler.dll");
                var planNoProfiler = SaveHookLauncher.CreatePlan(fakeHwp, missingProfiler, SaveHookLauncher.ProfilerClsid, ClrKind.Auto, realHash);
                h.Check("plan: profiler missing -> not hooked, empty env",
                    !planNoProfiler.Hooked && planNoProfiler.Reason == "profiler-missing" && planNoProfiler.ProfilerEnvironment.Count == 0);
                h.Check("plan: records actual hash even when not hooked", planNoProfiler.ActualSha256 == realHash);

                // 프로파일러가 존재하고 해시가 맞으면 후킹 계획이 서는지(환경변수 채워짐).
                string presentProfiler = Path.Combine(dir, "HwpSaveHookProfiler.dll");
                File.WriteAllText(presentProfiler, "stub");
                var planHook = SaveHookLauncher.CreatePlan(fakeHwp, presentProfiler, SaveHookLauncher.ProfilerClsid, ClrKind.Auto, realHash);
                h.Check("plan: profiler present + hash match -> hooked, env populated",
                    planHook.Hooked && planHook.Reason == "explicit-hash-match" && planHook.ProfilerEnvironment.Count > 0);

                // 해시 불일치면 프로파일러가 있어도 후킹 안 함.
                var planMismatch = SaveHookLauncher.CreatePlan(fakeHwp, presentProfiler, SaveHookLauncher.ProfilerClsid, ClrKind.Auto, SaveHookLauncher.DefaultExpectedSha256);
                h.Check("plan: hash mismatch -> not hooked even with profiler present",
                    !planMismatch.Hooked && planMismatch.Reason == "build-hash-mismatch");

                // 강제 no-hook.
                var planForced = SaveHookLauncher.CreatePlan(fakeHwp, presentProfiler, SaveHookLauncher.ProfilerClsid, ClrKind.Auto, realHash, forceRunWithoutHook: true);
                h.Check("plan: --force-no-hook overrides a valid match",
                    !planForced.Hooked && planForced.Reason == "forced-no-hook");
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

        // --- CreatePlan: 명시적 핀은 구조 판정보다 우선한다 (ISSUE-001) ---
        {
            string dir = h.NewTempDir();
            try
            {
                string fakeHwp = Path.Combine(dir, "Hwp.exe");
                File.WriteAllText(fakeHwp, "not really hwp");
                string realHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fakeHwp)));
                string presentProfiler = Path.Combine(dir, "HwpSaveHookProfiler.dll");
                File.WriteAllText(presentProfiler, "stub");
                string wrongPin = new string('0', 64);

                var pinMismatchOptIn = SaveHookLauncher.CreatePlan(fakeHwp, presentProfiler, SaveHookLauncher.ProfilerClsid,
                    ClrKind.Auto, wrongPin, allowCompatible: true);
                h.Check("plan: explicit mismatched pin is refused even with --allow-compatible",
                    !pinMismatchOptIn.Hooked && pinMismatchOptIn.Reason == "expected-hash-mismatch");

                var pinMismatch = SaveHookLauncher.CreatePlan(fakeHwp, presentProfiler, SaveHookLauncher.ProfilerClsid,
                    ClrKind.Auto, wrongPin);
                h.Check("plan: explicit mismatched pin is refused without opt-in",
                    !pinMismatch.Hooked && pinMismatch.Reason == "expected-hash-mismatch");

                var pinMatch = SaveHookLauncher.CreatePlan(fakeHwp, presentProfiler, SaveHookLauncher.ProfilerClsid,
                    ClrKind.Auto, realHash);
                h.Check("plan: matching explicit pin still hooks (developer confirmation)",
                    pinMatch.Hooked && pinMatch.Reason == "explicit-hash-match");

                h.Check("plan: refused pin still parses the build for diagnostics",
                    pinMismatchOptIn.Build is not null && pinMismatchOptIn.Build.Kind == HwpBuildKind.Unreadable);

                h.Check("plan: expected-hash-mismatch has a user-facing message",
                    SaveHookLauncher.DescribePlan(pinMismatchOptIn).Contains("해시"));

                string directHash = SaveHookLauncher.TryHashFile(fakeHwp)!;
                h.Check("plan: single read shares the hash with TryHashFile",
                    pinMismatchOptIn.ActualSha256 == directHash && directHash == realHash);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

                await Task.CompletedTask;
    }
}
