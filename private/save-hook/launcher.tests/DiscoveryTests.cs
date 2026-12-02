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

/// <summary>설치 탐지·경로 선택·해시 조회 (원본 Program.cs 214-313에서 분리).</summary>
internal static class DiscoveryTests
{
    public static async Task RunAsync(TestHarness h)
    {
        // --- TryHashFile ---
        h.Check("hash: missing file -> null", SaveHookLauncher.TryHashFile(Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid().ToString("N"))) is null);

        // Use harmless copies of the test host as PE fixtures. They are inspected without execution.
        {
            string dir = h.NewTempDir();
            try
            {
                string generic = Path.Combine(dir, "Hwp.exe");
                string custom = Path.Combine(dir, "Custom install", "Office 2022", "HOffice120", "Bin", "Hwp.exe");
                Directory.CreateDirectory(Path.GetDirectoryName(custom)!);
                File.Copy(Environment.ProcessPath!, generic);
                File.Copy(Environment.ProcessPath!, custom);
                File.AppendAllText(generic, "different build");
                string customHash = SaveHookLauncher.TryHashFile(custom)!;
                var candidates = new List<string> { generic };
                HwpInstallations.AddInstallLocation(candidates, Path.Combine(dir, "Custom install"));
                h.Check("discovery: selects matching build in nested custom install", HwpInstallations.ChooseCandidate(candidates, customHash) == custom);
                h.Check("discovery: offers the first usable executable for normal launch", HwpInstallations.ChooseCandidate(candidates, "unknown") == generic);
                h.Check("discovery: explicitly selected custom path is accepted", HwpInstallations.FindPreferred(custom) == custom);

                string hancom = Path.Combine(dir, "Program Files (x86)", "HNC");
                string hwp2018 = Path.Combine(hancom, "Office 2018", "HOffice100", "Bin", "Hwp.exe");
                string hwp2020 = Path.Combine(hancom, "Office 2020", "HOffice110", "Bin", "Hwp.exe");
                string hwp2024 = Path.Combine(hancom, "Office 2024", "HOffice130", "Bin", "Hwp.exe");
                string desktop2024 = Path.Combine(hancom, "Office 2024", "WindowsDesktopOffice", "Bin", "Hwp.exe");
                foreach (string installed in new[] { hwp2018, hwp2020, hwp2024, desktop2024 })
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
                    File.Copy(Environment.ProcessPath!, installed);
                }
                var officeCandidates = new List<string>();
                HwpInstallations.AddInstallLocation(officeCandidates, hancom);
                h.Check("discovery: finds the 2018 layout", officeCandidates.Contains(hwp2018));
                h.Check("discovery: finds the 2020 layout", officeCandidates.Contains(hwp2020));
                h.Check("discovery: finds the 2024 layout", officeCandidates.Contains(hwp2024));
                h.Check("discovery: finds WindowsDesktopOffice layout when Hwp.exe exists",
                    officeCandidates.Contains(desktop2024) && HwpInstallations.FindPreferred(desktop2024) == desktop2024);

                string customRoot = Path.Combine(dir, "별도 설치");
                string nested = Path.Combine(customRoot, "Arbitrary package", "Editor", "Application", "Hwp.exe");
                Directory.CreateDirectory(Path.GetDirectoryName(nested)!);
                File.Copy(Environment.ProcessPath!, nested);
                h.Check("discovery: resolves a quoted folder with a version-independent layout",
                    HwpInstallations.ResolveInput($"\"{customRoot}\"").SequenceEqual(new[] { nested }));
                h.Check("discovery: resolves an explicit folder with one executable", HwpInstallations.FindPreferred(customRoot) == nested);
                h.Check("discovery: a folder with several installations returns all choices", HwpInstallations.ResolveInput(hancom).Count == 4);

                string link = Path.Combine(dir, "한글 바로가기.lnk");
                WindowsIntegration.CreateShortcut(link, nested);
                h.Check("discovery: resolves a shortcut target without launching it",
                    HwpInstallations.ResolveInput(link).SequenceEqual(new[] { nested }));

                SaveHookSettings.TryWriteDetectedPath(hwp2018, dir);
                SaveHookSettings.WriteSelectedPath(nested, dir);
                h.Check("discovery: transparent launch prefers the explicit selection over the cache",
                    HwpInstallations.ResolveLaunchPath(default, dir) is { Discovered: false } manual && manual.Path == nested);
                using (var lockedSelection = new FileStream(SaveHookSettings.GetSelectedPathFilePath(dir), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    bool blocked = false;
                    try { HwpInstallations.ResolveLaunchPath(default, dir, _ => [hwp2018, hwp2020]); }
                    catch (IOException) { blocked = true; }
                    h.Check("discovery: inaccessible manual settings prevent automatic fallback", blocked);
                }
                File.Delete(nested);
                bool staleSelectionRejected = false;
                try { HwpInstallations.ResolveLaunchPath(default, dir); }
                catch (InvalidOperationException) { staleSelectionRejected = true; }
                h.Check("discovery: transparent launch rejects a missing manual selection", staleSelectionRejected);
                h.Check("discovery: a broken shortcut is ignored", HwpInstallations.ResolveInput(link).Count == 0);
                SaveHookSettings.WriteSelectedPath(null, dir);
                LaunchPathResolution multiple = HwpInstallations.ResolveLaunchPath(default, dir, _ => [hwp2018, hwp2020]);
                h.Check("discovery: multiple installations require an explicit choice even with an old cache",
                    multiple.Path is null && multiple.Choices.SequenceEqual([hwp2018, hwp2020]));
                h.Check("discovery: one installation opens before a choice is saved",
                    HwpInstallations.ResolveLaunchPath(default, dir, _ => [hwp2020]).Path == hwp2020);
                SaveHookSettings.WriteAutomaticPath(dir);
                h.Check("discovery: automatic choice clears old cache and selects from current candidates",
                    HwpInstallations.ResolveLaunchPath(default, dir, _ => [hwp2020, hwp2024]) is { Discovered: true } automatic &&
                    automatic.Path == hwp2020 && automatic.Choices.Count == 0);
                SaveHookSettings.TryWriteDetectedPath(hwp2018, dir);
                h.Check("discovery: explicit automatic choice permits use of the detected path cache",
                    HwpInstallations.ResolveLaunchPath(default, dir, _ => throw new InvalidOperationException()) is { Discovered: false } cached &&
                    cached.Path == hwp2018);
                SaveHookSettings.WriteSelectedPath(hwp2024, dir);
                h.Check("discovery: manual choice replaces explicit automatic mode",
                    !SaveHookSettings.ReadAutomaticPathEnabled(dir) &&
                    HwpInstallations.ResolveLaunchPath(default, dir, _ => [hwp2018]).Path == hwp2024);
                File.WriteAllText(SaveHookSettings.GetSelectedPathFilePath(dir), "");
                h.Check("discovery: a damaged selection cannot enable automatic fallback",
                    !h.Try(() => HwpInstallations.ResolveLaunchPath(default, dir, _ => [hwp2018])));

                File.WriteAllText(custom, "not an executable");
                h.Check("discovery: rejects a non-executable Hwp.exe", HwpInstallations.FindPreferred(custom) is null);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

                await Task.CompletedTask;
    }
}
