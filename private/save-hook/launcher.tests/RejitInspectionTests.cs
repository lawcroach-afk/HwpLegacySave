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

/// <summary>ReJIT 상태 판독·검사 시간 제한과 취소 (원본 Program.cs 336-430에서 분리).</summary>
internal static class RejitInspectionTests
{
    public static async Task RunAsync(TestHarness h)
    {
        {
            const int pid = 52;
            static string Event(string state, int processId = 52, string token = "0x06000244") =>
                $"2026-11-26 12:00:00.000 [pid {processId}] ReJITState: token={token} state={state}";

            h.Check("ReJIT: request acceptance is not application",
                RejitLog.ReadStatus([Event("request-accepted")], pid) == RejitStatus.RequestAccepted);
            h.Check("ReJIT: known PID and token require successful IL and compilation",
                RejitLog.ReadStatus([Event("il-installed"), Event("compiled"), Event("request-accepted")], pid)
                == RejitStatus.Applied);
            h.Check("ReJIT: compilation without recorded IL does not confirm application",
                RejitLog.ReadStatus([Event("compiled")], pid) == RejitStatus.NotObserved);
            h.Check("ReJIT: failures from the target override acceptance",
                RejitLog.ReadStatus([Event("request-accepted"), Event("failed"), Event("compiled")], pid)
                == RejitStatus.Failed);
            h.Check("ReJIT: unrelated PID and token do not change state",
                RejitLog.ReadStatus([Event("failed", 53), Event("request-accepted", token: "0x06000245")], pid)
                == RejitStatus.NotObserved);

            string dir = h.NewTempDir();
            using Process child = h.StartSelf("--self-sleep");
            string log = Path.Combine(dir, "rejit.log");
            try
            {
                File.WriteAllLines(log, [Event("il-installed", child.Id), Event("compiled", child.Id)]);
                h.Check("ReJIT observation: a live child can report application",
                    await RejitLog.WaitAsync(child, log, waitForCompilation: true, timeout: TimeSpan.FromSeconds(2)) ==
                    RejitStatus.Applied);
                child.Kill();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                h.Check("ReJIT observation: an exited child with applied logs reports process exit",
                    await RejitLog.WaitAsync(child, log, waitForCompilation: true, timeout: TimeSpan.FromSeconds(2)) ==
                    RejitStatus.ProcessExited);
                File.Delete(log);
                h.Check("ReJIT observation: an exited child without logs reports process exit",
                    await RejitLog.WaitAsync(child, log, waitForCompilation: false, timeout: TimeSpan.FromSeconds(2)) ==
                    RejitStatus.ProcessExited);
            }
            finally
            {
                if (!child.HasExited) child.Kill();
                Directory.Delete(dir, recursive: true);
            }
        }

        {
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var released = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<int> delayed = HwpInstallations.InspectWithTimeoutAsync(token =>
            {
                started.SetResult(true);
                released.Task.GetAwaiter().GetResult();
                token.ThrowIfCancellationRequested();
                return 0;
            }, TimeSpan.FromSeconds(1));
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await delayed;
                h.Check("discovery: an unresponsive inspection returns control", false);
            }
            catch (TimeoutException)
            {
                h.Check("discovery: an unresponsive inspection returns control", true);
            }
            finally
            {
                released.SetResult(true);
            }
            h.Check("discovery: subsequent inspection can complete",
                await HwpInstallations.InspectWithTimeoutAsync(_ => 42) == 42);
        }

        {
            using var cancellation = new CancellationTokenSource();
            var reading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<int> inspection = HwpInstallations.InspectWithTimeoutAsync(_ =>
            {
                reading.SetResult(true);
                releaseRead.Task.GetAwaiter().GetResult();
                return 42;
            }, TimeSpan.FromMinutes(1), cancellation.Token);
            bool cancelled = false;
            try
            {
                await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
                cancellation.Cancel();
                await inspection.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException error) { cancelled = error.CancellationToken == cancellation.Token; }
            finally { releaseRead.TrySetResult(true); }
            h.Check("inspection: caller cancels a blocked read without accepting its late result",
                cancelled && inspection.IsCanceled);
        }
    }
}
