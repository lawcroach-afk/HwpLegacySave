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

/// <summary>동시 실행 직렬화·시작 경계 보호 (원본 Program.cs 315-334, 1330-1349에서 분리).</summary>
internal static class ConcurrencyTests
{
    public static async Task RunLaunchGuardAsync(TestHarness h)
    {
        // Shared launch protection serializes both callers and leaves the mutex usable after rejection.
        {
            string mutex = @"Local\HwpSaveHook.Test." + Guid.NewGuid().ToString("N");
            int starts = 0;
            int rejected = 0;
            Parallel.For(0, 2, _ =>
            {
                try
                {
                    SaveHookLauncher.StartSingleInstance(() => starts > 0, () => ++starts, mutex);
                }
                catch (HangulAlreadyRunningException)
                {
                    Interlocked.Increment(ref rejected);
                }
            });
            h.Check("launch: simultaneous requests start one child", starts == 1 && rejected == 1);
            h.Check("launch: guard can be reused after rejection",
                SaveHookLauncher.StartSingleInstance(() => false, () => 1, mutex) == 1);
        }

                await Task.CompletedTask;
    }

    public static async Task RunSerializationAsync(TestHarness h)
    {
        // --- 동시 실행: 시작 경계 직렬화 ---
        {
            string mutex = @"Local\HwpSaveHook.Test." + Guid.NewGuid().ToString("N");
            int inside = 0;
            bool overlapped = false;
            int completed = 0;
            Func<int> guarded = () => SaveHookLauncher.StartSingleInstance(() => false, () =>
            {
                if (Interlocked.CompareExchange(ref inside, 1, 0) != 0) overlapped = true;
                Thread.Sleep(150);
                Volatile.Write(ref inside, 0);
                Interlocked.Increment(ref completed);
                return 1;
            }, mutex);
            var first = Task.Run(guarded);
            var second = Task.Run(guarded);
            Task.WaitAll(first, second);
            h.Check("concurrency: concurrent launches are serialized",
                !overlapped && completed == 2 && first.Result == 1 && second.Result == 1);
        }

                await Task.CompletedTask;
    }
}
