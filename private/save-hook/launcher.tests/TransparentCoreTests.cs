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

/// <summary>투명 실행 코어 (원본 Program.cs 626-768에서 분리).</summary>
internal static class TransparentCoreTests
{
    public static async Task RunAsync(TestHarness h)
    {
        // --- LaunchTransparentCore ---
        {
            string dir = h.NewTempDir();
            try
            {
                string fakeHwp = Path.Combine(dir, "Hwp.exe");
                string fakeProfiler = Path.Combine(dir, "HwpSaveHookProfiler.dll");
                File.WriteAllText(fakeHwp, "hwp");
                File.WriteAllText(fakeProfiler, "dll");
                string realHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fakeHwp)));
                LaunchPlan plan = SaveHookLauncher.CreatePlan(fakeHwp, fakeProfiler, SaveHookLauncher.ProfilerClsid, ClrKind.NetFramework, realHash);

                string mutex = @"Local\HwpSaveHook.TransparentTest." + Guid.NewGuid().ToString("N");
                static Process StartNoopProcess() => Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
                {
                    ArgumentList = { "/d", "/c", "exit", "0" },
                    UseShellExecute = false,
                    CreateNoWindow = true,
                })!;

                ProcessStartInfo? capturedFresh = null;
                TransparentLaunchResult freshResult = SaveHookLauncher.LaunchTransparentCore(
                    plan, [@"C:\test\doc.hwp"], Path.Combine(dir, "test.log"),
                    info => { capturedFresh = info; return StartNoopProcess(); },
                    mutex);
                try
                {
                    if (!freshResult.Process.WaitForExit(5000)) freshResult.Process.Kill(entireProcessTree: true);
                }
                finally
                {
                    freshResult.Process.Dispose();
                }
                h.Check("transparent: fresh session attaches profiler and forwards args",
                    freshResult.AttachedProfiler &&
                    capturedFresh is not null &&
                    capturedFresh.Environment.ContainsKey("COR_ENABLE_PROFILING") &&
                    capturedFresh.Environment.ContainsKey("HWP_SAVEHOOK_LOG") &&
                    capturedFresh.ArgumentList.SequenceEqual([@"C:\test\doc.hwp"]));

                ProcessStartInfo? capturedExisting = null;
                TransparentLaunchResult existingResult = SaveHookLauncher.LaunchTransparentCore(
                    plan, [@"C:\test\doc2.hwp"], Path.Combine(dir, "test2.log"),
                    info => { capturedExisting = info; return StartNoopProcess(); },
                    mutex);
                try
                {
                    if (!existingResult.Process.WaitForExit(5000)) existingResult.Process.Kill(entireProcessTree: true);
                }
                finally
                {
                    existingResult.Process.Dispose();
                }
                // 한글이 이미 실행 중이어도 프로파일러를 붙인다. 새 프로세스가 기존 창으로 문서를 넘기지 못하고
                // 독립 인스턴스로 남더라도(동시 더블클릭 등) 훅 없는 한글이 생기지 않아야 한다.
                h.Check("transparent: second launch still attaches profiler and forwards args",
                    existingResult.AttachedProfiler &&
                    capturedExisting is not null &&
                    capturedExisting.Environment.ContainsKey("COR_ENABLE_PROFILING") &&
                    capturedExisting.Environment.ContainsKey("HWP_SAVEHOOK_LOG") &&
                    capturedExisting.ArgumentList.SequenceEqual([@"C:\test\doc2.hwp"]));

                LaunchPlan normalPlan = SaveHookLauncher.CreatePlan(fakeHwp, fakeProfiler, SaveHookLauncher.ProfilerClsid,
                    ClrKind.NetFramework, realHash, forceRunWithoutHook: true);
                ProcessStartInfo? capturedNormal = null;
                TransparentLaunchResult normalResult = SaveHookLauncher.LaunchTransparentCore(
                    normalPlan, [@"C:\test\doc3.hwp"], Path.Combine(dir, "test3.log"),
                    info => { capturedNormal = info; return StartNoopProcess(); },
                    mutex);
                try
                {
                    if (!normalResult.Process.WaitForExit(5000)) normalResult.Process.Kill(entireProcessTree: true);
                }
                finally
                {
                    normalResult.Process.Dispose();
                }
                h.Check("transparent: OFF mode never attaches profiler",
                    !normalResult.AttachedProfiler &&
                    capturedNormal is not null &&
                    !capturedNormal.Environment.ContainsKey("COR_ENABLE_PROFILING") &&
                    !capturedNormal.Environment.ContainsKey("HWP_SAVEHOOK_LOG"));

                bool launchedDuringExport = false;
                bool timedOut;
                using (var occupied = new Mutex(true, mutex))
                {
                    try
                    {
                        timedOut = Task.Factory.StartNew(() =>
                        {
                            try
                            {
                                using var child = SaveHookLauncher.LaunchTransparentCore(plan, null, null,
                                    _ => { launchedDuringExport = true; return StartNoopProcess(); }, mutex,
                                    mutexTimeout: TimeSpan.FromMilliseconds(30)).Process;
                                return false;
                            }
                            catch (HangulAlreadyRunningException) { return true; }
                        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).GetAwaiter().GetResult();
                    }
                    finally { occupied.ReleaseMutex(); }
                }
                h.Check("transparent: an export holding the mutex prevents another editor start", timedOut && !launchedDuringExport);

                bool checkedLaunch = false, crossedInstallations = false;
                try
                {
                    using var child = SaveHookLauncher.LaunchTransparentCore(plan, null, null,
                        _ => { crossedInstallations = true; return StartNoopProcess(); }, mutex,
                        beforeStart: () => throw new HangulAlreadyRunningException("Another installation started.")).Process;
                }
                catch (HangulAlreadyRunningException) { checkedLaunch = true; }
                h.Check("transparent: a conflicting installation found at launch prevents forwarding",
                    checkedLaunch && !crossedInstallations);
                using (Process retry = Task.Factory.StartNew(() => SaveHookLauncher.LaunchTransparentCore(plan, null, null,
                    _ => StartNoopProcess(), mutex, mutexTimeout: TimeSpan.FromSeconds(1)).Process,
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).GetAwaiter().GetResult())
                    h.Check("transparent: a rejected forward leaves the mutex reusable", retry.WaitForExit(5000));

                // Regression check: invoking this test host with unknown args (e.g. --version) must exit immediately, never recurse.
                if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath),
                    "hwp-save-hook-tests", StringComparison.OrdinalIgnoreCase))
                {
                    using Process guardProbe = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
                    {
                        ArgumentList = { "--version" },
                        UseShellExecute = false,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                    })!;
                    Task<string> guardErr = guardProbe.StandardError.ReadToEndAsync();
                    bool exited = guardProbe.WaitForExit(5000);
                    if (!exited) guardProbe.Kill(entireProcessTree: true);
                    h.Check("self-test: rejects unknown args without recursing",
                        exited && guardProbe.ExitCode == 2 && guardErr.GetAwaiter().GetResult().Contains("Unsupported arguments"));
                }
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

                await Task.CompletedTask;
    }
}
