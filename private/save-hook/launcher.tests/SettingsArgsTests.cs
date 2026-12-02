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

/// <summary>설정 저장·실행 인자 파싱 (원본 Program.cs 596-624에서 분리).</summary>
internal static class SettingsArgsTests
{
    public static async Task RunAsync(TestHarness h)
    {
        // --- SaveHookSettings & ParseOpenArgs ---
        {
            string dir = h.NewTempDir();
            try
            {
                h.Check("settings: defaults to hook enabled", SaveHookSettings.ReadHookEnabled(dir));
                SaveHookSettings.WriteHookEnabled(false, dir);
                h.Check("settings: persists disabled mode", !SaveHookSettings.ReadHookEnabled(dir));
                SaveHookSettings.WriteHookEnabled(true, dir);
                h.Check("settings: persists enabled mode", SaveHookSettings.ReadHookEnabled(dir));

                SaveHookSettings.WriteSelectedPath(@"C:\Hnc\Hwp.exe", dir);
                h.Check("settings: persists selected path", SaveHookSettings.ReadSelectedPathRaw(dir) == @"C:\Hnc\Hwp.exe");
                SaveHookSettings.WriteSelectedPath(null, dir);
                h.Check("settings: clears selected path", SaveHookSettings.ReadSelectedPathRaw(dir) is null);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }

            var emptyArgs = SaveHookSettings.ParseOpenArgs([]);
            h.Check("args: empty -> GUI mode", !emptyArgs.IsOpenMode && emptyArgs.ForwardedArgs.Length == 0);
            var openOnly = SaveHookSettings.ParseOpenArgs(["--open"]);
            h.Check("args: --open -> wrapper mode without args", openOnly.IsOpenMode && openOnly.ForwardedArgs.Length == 0);
            var openDoc = SaveHookSettings.ParseOpenArgs(["--OPEN", @"C:\docs\sample.hwp", "/n"]);
            h.Check("args: --open forwards arguments",
                openDoc.IsOpenMode && openDoc.ForwardedArgs.SequenceEqual([@"C:\docs\sample.hwp", "/n"]));
        }

                await Task.CompletedTask;
    }
}
