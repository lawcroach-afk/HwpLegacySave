using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using HwpSaveHook.Launcher;
using HwpSaveHook.Launcher.Discovery;
using HwpSaveHook.Launcher.Execution;
using HwpSaveHook.Launcher.Inspection;
using HwpSaveHook.Launcher.Platform;
using HwpSaveHook.Launcher.Update;

/// <summary>HWPX-HWP 변환 명령. LauncherCli에서 분리.</summary>
internal static class ExportCommand
{
        internal static int ExportHwp(string[] args)
        {
            if (args.Length != 3)
            {
                Console.Error.WriteLine("Usage: hwp-save-hook export-hwp INPUT.hwpx OUTPUT.hwp");
                return 2;
            }

            try
            {
                using var cancellation = new CancellationTokenSource();
                _ = Task.Run(HwpxExport.CleanupAbandonedExports);
                ConsoleCancelEventHandler cancel = (_, e) =>
                {
                    e.Cancel = true;
                    cancellation.Cancel();
                };
                Console.CancelKeyPress += cancel;
                try
                {
                    string host = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot find CLI executable.");
                    var worker = new ProcessStartInfo(host);
                    if (string.Equals(Path.GetFileNameWithoutExtension(host), "dotnet", StringComparison.OrdinalIgnoreCase))
                        worker.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
                    HwpxExportResult result = HwpxExport.ExportAsync(args[1], args[2], worker, cancellation.Token).GetAwaiter().GetResult();
                    Console.Error.WriteLine(result.Version is null ? "Hancom automation version unavailable." : $"Hancom automation {result.Version}");
                    if (result.CleanupWarning is not null) Console.Error.WriteLine(result.CleanupWarning);
                }
                finally { Console.CancelKeyPress -= cancel; }
                Console.WriteLine(Path.GetFullPath(args[2]));
                return 0;
            }
            catch (OperationCanceledException error)
            {
                Console.Error.WriteLine(error is HwpxExportCanceledException ? error.Message : "Export cancelled.");
                return 130;
            }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException
                                          or InvalidDataException or InvalidOperationException or NotSupportedException
                                          or SecurityException or Win32Exception)
            {
                Console.Error.WriteLine(error.Message);
                return 1;
            }
        }
}
