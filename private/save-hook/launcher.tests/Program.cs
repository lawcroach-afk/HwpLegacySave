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
using HwpSaveHook.Launcher.Tests;

// 외부 테스트 프레임워크 없이(오프라인) 런처 순수 로직을 검증하는 자체 테스트.
// 영역별 스위트는 같은 폴더의 *Tests.cs에 있고, 여기는 진입·요약만 남긴다.
// 통과 시 exit 0, 하나라도 실패하면 exit 1.

if (args is ["--self-interrupt-update", string payloadPath, string installPath])
{
    UpdateInstaller.ReplaceFiles(payloadPath, installPath, "9.0.0", _ =>
    {
        Environment.Exit(77);
        return false;
    });
    return 1;
}
if (args is ["--self-sleep"])
{
    Thread.Sleep(TimeSpan.FromMinutes(1));
    return 0;
}

if (args.Length > 0 && args is not ["--cli", _, _])
{
    if (args is ["--help"] or ["-h"])
    {
        Console.WriteLine("Usage: hwp-save-hook-tests [--cli DOTNET CLI_DLL]");
        return 0;
    }

    Console.Error.WriteLine($"Unsupported arguments: {string.Join(' ', args)}");
    return 2;
}

var h = new TestHarness();

Console.WriteLine("SaveHookLauncher self-test");

await GatePlanTests.RunAsync(h);
await DiscoveryTests.RunAsync(h);
await ConcurrencyTests.RunLaunchGuardAsync(h);
await RejitInspectionTests.RunAsync(h);
if (args is ["--cli", string dotnet, string cli])
    await CliTests.RunAsync(h, dotnet, cli);
await SettingsArgsTests.RunAsync(h);
await TransparentCoreTests.RunAsync(h);
await TransparentRunnerTests.RunAsync(h);
await IntegrationTests.RunAsync(h);
await MaintenanceTests.RunAsync(h);
await FileInspectionTests.RunAsync(h);
await ConcurrencyTests.RunSerializationAsync(h);
await BuildInspectionTests.RunAsync(h);
await UpdateManifestTests.RunAsync(h);
await UpdateTransactionTests.RunAsync(h);
await RegressionTests.RunAsync(h);

Console.WriteLine();
Console.WriteLine($"{h.Total - h.Failures}/{h.Total} passed, {h.Failures} failed.");
return h.Failures == 0 ? 0 : 1;
