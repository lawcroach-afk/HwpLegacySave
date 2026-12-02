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
[SupportedOSPlatform("windows")]
internal static class LauncherCli
{
    private const string Usage =
        "Usage: hwp-save-hook plan|launch [--hwp PATH] [--profiler DLL] [--expected-sha256 HEX] [--clr auto|netfx|core] [--force-no-hook] [--allow-compatible] [-- HWP_ARGS...]\n" +
        "       hwp-save-hook inspect [--hwp EXE_OR_SHORTCUT_OR_FOLDER]\n" +
        "       hwp-save-hook list\n" +
        "       hwp-save-hook export-hwp INPUT.hwpx OUTPUT.hwp\n" +
        "       hwp-save-hook update-keygen --private-key-out FILE\n" +
        "       hwp-save-hook update-sign --version V --artifact ZIP --url URL --out FILE [--private-key-env NAME] [--expires-in-days N]\n" +
        "       hwp-save-hook update-verify --version V --artifact ZIP --manifest FILE";

    public static int Run(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 2 : 0;
        }

        string command = args[0];
        if (command is "update-keygen" or "update-sign" or "update-verify") return UpdateCommands.Run(command, args[1..]);
        if (command == "list") return InstallDiagnostics.ListInstallations();
        if (command == "export-hwp") return ExportCommand.ExportHwp(args);
        if (command is not ("plan" or "launch" or "inspect"))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        // "--" 이후는 Hwp.exe 전달 인자.
        string[] rest = args[1..];
        List<string> hwpArgs = new();
        int separator = Array.IndexOf(rest, "--");
        if (separator >= 0)
        {
            hwpArgs = rest[(separator + 1)..].ToList();
            rest = rest[..separator];
        }

        string? hwp = null, profiler = null, expected = SaveHookLauncher.DefaultExpectedSha256, clrText = "auto";
        bool forceNoHook = false, allowCompatible = false;
        for (int i = 0; i < rest.Length; i++)
        {
            if (rest[i] is "--hwp" or "--profiler" or "--expected-sha256" or "--clr")
            {
                if (i + 1 == rest.Length || string.IsNullOrWhiteSpace(rest[i + 1]) ||
                    rest[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    Console.Error.WriteLine($"Missing value for {rest[i]}.");
                    return 2;
                }
            }

            switch (rest[i])
            {
                case "--hwp" when i + 1 < rest.Length: hwp = rest[++i]; break;
                case "--profiler" when i + 1 < rest.Length: profiler = rest[++i]; break;
                case "--expected-sha256" when i + 1 < rest.Length: expected = rest[++i]; break;
                case "--clr" when i + 1 < rest.Length: clrText = rest[++i]; break;
                case "--force-no-hook": forceNoHook = true; break;
                case "--allow-compatible": allowCompatible = true; break;
                default:
                    Console.Error.WriteLine($"Unknown or incomplete option: {rest[i]}");
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
        }

        ClrKind clr = clrText switch
        {
            "auto" => ClrKind.Auto,
            "netfx" => ClrKind.NetFramework,
            "core" => ClrKind.NetCore,
            _ => (ClrKind)(-1),
        };
        if ((int)clr < 0)
        {
            Console.Error.WriteLine("--clr must be auto, netfx, or core.");
            return 2;
        }

        if (expected is null || expected.Length != 64 || !expected.All(Uri.IsHexDigit))
        {
            Console.Error.WriteLine("--expected-sha256 requires 64 hexadecimal digits.");
            return 2;
        }

        // 프로파일러 기본 경로: 런처 실행 파일 옆 profiler/HwpSaveHookProfiler.dll
        profiler ??= SaveHookLauncher.DefaultProfilerPath;

        if (command == "inspect") return InstallDiagnostics.Inspect(hwp);

        LaunchPlan? plan;
        try
        {
            plan = HwpInstallations.InspectWithTimeoutAsync<LaunchPlan?>(token =>
            {
                string? path = HwpInstallations.FindPreferred(hwp, token);
                token.ThrowIfCancellationRequested();
                return path is null ? null : SaveHookLauncher.CreatePlan(path, profiler,
                    SaveHookLauncher.ProfilerClsid, clr, expected, forceNoHook, allowCompatible);
            }).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine(error.Message);
            return 2;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or TimeoutException)
        {
            InstallDiagnostics.WriteJson(new JsonObject { ["status"] = "inspection-failed", ["error"] = error.Message });
            return 5;
        }
        if (plan is null)
        {
            InstallDiagnostics.WriteJson(new JsonObject { ["status"] = "hwp-not-found", ["note"] = "No readable Hwp.exe found. Pass --hwp PATH." });
            return 3;
        }

        var output = new JsonObject
        {
            ["command"] = command,
            ["hwp"] = plan.HwpPath,
            ["hooked"] = plan.Hooked,
            ["reason"] = plan.Reason,
            ["profiler"] = plan.ProfilerPath,
            ["profilerExists"] = plan.ProfilerPath is not null,
            ["clsid"] = plan.Clsid,
            ["expectedSha256"] = plan.ExpectedSha256,
            ["actualSha256"] = plan.ActualSha256,
            ["build"] = plan.BuildLabel,
            ["targetMode"] = plan.TargetMode == TargetMode.Compatible ? "compatible" : "verified",
            ["targetToken"] = $"0x{plan.TargetToken:X8}",
            ["environment"] = InstallDiagnostics.ToJson(plan.ProfilerEnvironment),
        };

        if (command == "plan")
        {
            InstallDiagnostics.WriteJson(output);
            return 0;
        }

        try
        {
            string? log = plan.Hooked ? RejitLog.NewPath() : null;
            // PowerShell can pass inheritable pipe handles for this CLI's standard streams.
            // Prevent the editor from keeping those outer pipes open after the CLI exits.
            const uint inheritFlag = 1;
            foreach (int stream in new[] { -10, -11, -12 })
                SetHandleInformation(GetStdHandle(stream), inheritFlag, 0);
            using var process = SaveHookLauncher.Launch(plan, hwpArgs, log);
            output["pid"] = process.Id;
            output["status"] = "launched";
            if (log is not null)
            {
                output["log"] = log;
                RejitStatus state = RejitLog.WaitAsync(process, log, waitForCompilation: false,
                    timeout: TimeSpan.FromSeconds(6), targetToken: plan.TargetToken).GetAwaiter().GetResult();
                output["profilingStatus"] = state switch
                {
                    RejitStatus.RequestAccepted => "request-accepted",
                    RejitStatus.Applied => "applied",
                    RejitStatus.Failed => "failed",
                    RejitStatus.ProcessExited => "process-exited",
                    _ => "not-observed"
                };
                if (state is RejitStatus.Failed or RejitStatus.ProcessExited or RejitStatus.NotObserved)
                {
                    output["status"] = state == RejitStatus.ProcessExited ? "process-exited" : "profiling-unconfirmed";
                    InstallDiagnostics.WriteJson(output);
                    return 5;
                }
            }
            else
            {
                output["profilingStatus"] = "disabled";
                if (process.WaitForExit(300))
                {
                    output["status"] = "process-exited";
                    InstallDiagnostics.WriteJson(output);
                    return 5;
                }
            }
            InstallDiagnostics.WriteJson(output);
            return 0;
        }
        catch (HangulAlreadyRunningException error)
        {
            output["status"] = "already-running";
            output["error"] = error.Message;
            InstallDiagnostics.WriteJson(output);
            return 5;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException
                                      or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            output["status"] = "launch-failed";
            output["error"] = error.Message;
            InstallDiagnostics.WriteJson(output);
            return 5;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int standardHandle);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
}
