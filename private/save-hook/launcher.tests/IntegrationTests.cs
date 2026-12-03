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

/// <summary>바로가기·파일 연결 통합 (원본 Program.cs 770-976에서 분리).</summary>
internal static class IntegrationTests
{
    public static async Task RunAsync(TestHarness h)
    {
        // --- WindowsIntegration: Shortcut & File Association ---
        {
            string dir = h.NewTempDir();
            string testRegistryRoot = $@"Software\HwpSaveHookTest-{Guid.NewGuid():N}";
            try
            {
                string shortcutPath = Path.Combine(dir, "한글 2022 (HWP 저장).lnk");
                string launcherExe = Path.Combine(dir, "HwpSaveHook.exe");
                string otherLauncherExe = Path.Combine(dir, "other", "HwpSaveHook.exe");
                string hwpExe = Path.Combine(dir, "Hwp.exe");
                File.WriteAllText(launcherExe, "launcher");
                File.WriteAllText(hwpExe, "hwp");

                WindowsIntegration.CreateShortcut(shortcutPath, launcherExe, hwpExe);
                ShortcutInfo? shortcut = WindowsIntegration.ReadShortcut(shortcutPath);
                h.Check("shortcut: creates .lnk with --open and Hwp.exe icon",
                    shortcut is not null &&
                    string.Equals(shortcut.TargetPath, launcherExe, StringComparison.OrdinalIgnoreCase) &&
                    shortcut.Arguments == "--open" &&
                    string.Equals(shortcut.IconLocation, hwpExe, StringComparison.OrdinalIgnoreCase));
                h.Check("shortcut: status is Enabled for matching launcher",
                    WindowsIntegration.GetShortcutStatus(shortcutPath, launcherExe) == IntegrationStatus.Enabled);
                h.Check("shortcut: status is PointsElsewhere for moved launcher",
                    WindowsIntegration.GetShortcutStatus(shortcutPath, otherLauncherExe) == IntegrationStatus.PointsElsewhere);
                WindowsIntegration.RemoveShortcut(shortcutPath);
                h.Check("shortcut: removed cleanly",
                    WindowsIntegration.GetShortcutStatus(shortcutPath, launcherExe) == IntegrationStatus.Disabled);

                string settingsDir = Path.Combine(dir, "settings");
                const string testProgId = "Hwp.Document.120";
                h.Check("assoc: initially disabled",
                    WindowsIntegration.GetFileAssociationStatus(launcherExe, testRegistryRoot, testProgId) == IntegrationStatus.Disabled);

                WindowsIntegration.EnableFileAssociation(launcherExe, settingsDir, testRegistryRoot, testProgId, hasExistingSystemMapping: true);
                h.Check("assoc: enabled after registration",
                    WindowsIntegration.GetFileAssociationStatus(launcherExe, testRegistryRoot, testProgId) == IntegrationStatus.Enabled);
                h.Check("assoc: detects moved launcher as PointsElsewhere",
                    WindowsIntegration.GetFileAssociationStatus(otherLauncherExe, testRegistryRoot, testProgId) == IntegrationStatus.PointsElsewhere);

                WindowsIntegration.EnableFileAssociation(otherLauncherExe, settingsDir, testRegistryRoot, testProgId, hasExistingSystemMapping: true);
                h.Check("assoc: updates path cleanly",
                    WindowsIntegration.GetFileAssociationStatus(otherLauncherExe, testRegistryRoot, testProgId) == IntegrationStatus.Enabled);

                WindowsIntegration.DisableFileAssociation(settingsDir, testRegistryRoot, testProgId);
                h.Check("assoc: disabled and cleaned up",
                    WindowsIntegration.GetFileAssociationStatus(otherLauncherExe, testRegistryRoot, testProgId) == IntegrationStatus.Disabled &&
                    Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegistryRoot}\{testProgId}") is null);

                // Existing custom command backup & restore
                using (var customKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{testRegistryRoot}\{testProgId}\shell\open\command")!)
                {
                    customKey.SetValue(null, "\"C:\\Custom\\Hwp.exe\" \"%1\"");
                }
                WindowsIntegration.EnableFileAssociation(launcherExe, settingsDir, testRegistryRoot, testProgId, hasExistingSystemMapping: true);
                h.Check("assoc: overrides existing user command",
                    WindowsIntegration.GetFileAssociationStatus(launcherExe, testRegistryRoot, testProgId) == IntegrationStatus.Enabled);
                WindowsIntegration.DisableFileAssociation(settingsDir, testRegistryRoot, testProgId);
                using (var restoredKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegistryRoot}\{testProgId}\shell\open\command"))
                {
                    h.Check("assoc: restores previous user command on disable",
                        restoredKey?.GetValue(null) as string == "\"C:\\Custom\\Hwp.exe\" \"%1\"");
                }
                h.Check("assoc: does not treat --open-like substring as wrapper flag",
                    WindowsIntegration.ClassifyWrapperCommand($"\"{launcherExe}\" --open-other \"%1\"", launcherExe) == IntegrationStatus.Disabled);

                string envVarName = "HWP_AUDIT_TEST_EXE_" + Guid.NewGuid().ToString("N");
                Environment.SetEnvironmentVariable(envVarName, @"C:\Custom\Hwp.exe");
                try
                {
                    string wrappedEnv = WindowsIntegration.BuildWrapperCommand(launcherExe, $"%{envVarName}% %1 /n");
                    h.Check("assoc: expands unquoted env var executable without corrupting arguments",
                        wrappedEnv == $"\"{Path.GetFullPath(launcherExe)}\" --open \"%1\" /n");
                }
                finally
                {
                    Environment.SetEnvironmentVariable(envVarName, null);
                }

                string absentSettingsDir = Path.Combine(dir, "never-created-settings");
                h.Check("assoc: disabling with an absent settings directory succeeds cleanly",
                    h.Try(() => WindowsIntegration.DisableFileAssociation(absentSettingsDir, testRegistryRoot, testProgId)));

                // 여러 ProgId 되돌리기 정보: 형식 2 왕복과 이전 형식(단일 ProgId) 읽기
                string backupFile = SaveHookSettings.GetAssociationBackupFilePath(settingsDir);
                const string hncCommand = @"""C:\Hnc\Hwp.exe"" ""%1""";
                WindowsIntegration.WriteAssociationBackup(backupFile,
                [
                    new("Hwp.Document.120", hncCommand, false),
                    new("Hwp.Document.hwpx.120", null, false),
                    new("Hwp.Document.hwt.120", "", true),
                ]);
                var roundTrip = WindowsIntegration.ReadAssociationBackup(backupFile);
                h.Check("assoc backup: format 2 round-trips every ProgId",
                    roundTrip.Count == 3 &&
                    roundTrip[0] is { ProgId: "Hwp.Document.120", PreviousCommand: hncCommand, CreatedExtensionMapping: false } &&
                    roundTrip[1] is { ProgId: "Hwp.Document.hwpx.120", PreviousCommand: null } &&
                    roundTrip[2] is { PreviousCommand: "", CreatedExtensionMapping: true });
                const string oldCommand = @"""C:\Old\Hwp.exe"" ""%1""";
                File.WriteAllText(backupFile, "progId=Hwp.Document.120\r\ncreatedExt=0\r\npreviousCommand=" + oldCommand);
                var legacy = WindowsIntegration.ReadAssociationBackup(backupFile);
                h.Check("assoc backup: reads the single-ProgId format of earlier versions",
                    legacy.Count == 1 && legacy[0] is { ProgId: "Hwp.Document.120", PreviousCommand: oldCommand, CreatedExtensionMapping: false });
                File.Delete(backupFile);

                // 여러 ProgId를 감싼 뒤 끄면 모두 되돌린다(테스트 레지스트리 루트, ProgId마다 호출).
                string[] extraProgIds = ["Hwp.Document.hwpx.120", "Hwp.Document.hwt.120"];
                foreach (string progId in extraProgIds)
                {
                    WindowsIntegration.EnableFileAssociation(launcherExe, settingsDir, testRegistryRoot, progId, hasExistingSystemMapping: true);
                }
                h.Check("assoc: records one backup entry per wrapped ProgId",
                    WindowsIntegration.ReadAssociationBackup(backupFile).Select(entry => entry.ProgId).SequenceEqual(extraProgIds));
                h.Check("assoc: opted-in marker exists while enabled", WindowsIntegration.IsFileAssociationOptedIn(settingsDir));
                foreach (string progId in extraProgIds)
                {
                    WindowsIntegration.DisableFileAssociation(settingsDir, testRegistryRoot, progId);
                }
                h.Check("assoc: every wrapped ProgId is cleaned up",
                    extraProgIds.All(progId => Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegistryRoot}\{progId}") is null));

                string[] repairProgIds = [testProgId, .. extraProgIds];
                string[] beforeRepair =
                [
                    WindowsIntegration.BuildWrapperCommand(launcherExe),
                    WindowsIntegration.BuildWrapperCommand(otherLauncherExe),
                    hncCommand,
                ];
                string RepairKey(string progId) => $@"{testRegistryRoot}\{progId}\shell\open\command";
                for (int i = 0; i < repairProgIds.Length; i++)
                {
                    using var command = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RepairKey(repairProgIds[i]))!;
                    command.SetValue(null, beforeRepair[i]);
                }
                string? ReadRepairCommand(string progId)
                {
                    using var command = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RepairKey(progId));
                    return command?.GetValue(null) as string;
                }
                h.Check("assoc repair: writes only the ProgId that needs repair",
                    WindowsIntegration.RepairAssociationCommands(launcherExe, settingsDir, testRegistryRoot, repairProgIds) &&
                    ReadRepairCommand(repairProgIds[0]) == beforeRepair[0] &&
                    ReadRepairCommand(repairProgIds[1]) == beforeRepair[1] &&
                    ReadRepairCommand(repairProgIds[2]) == WindowsIntegration.BuildWrapperCommand(launcherExe, hncCommand) &&
                    !WindowsIntegration.RepairAssociationCommands(launcherExe, settingsDir, testRegistryRoot, repairProgIds));
                foreach (string progId in repairProgIds)
                    Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree($@"{testRegistryRoot}\{progId}", false);
                File.Delete(backupFile);

                const string upgradedCommand = @"""C:\New Office\Hwp.exe"" /updated ""%1""";
                using (var command = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RepairKey(testProgId))!)
                    command.SetValue(null, hncCommand);
                WindowsIntegration.EnableFileAssociation(launcherExe, settingsDir, testRegistryRoot, testProgId, true);
                using (var command = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RepairKey(testProgId), writable: true)!)
                    command.SetValue(null, upgradedCommand);
                bool repaired = WindowsIntegration.RepairAssociationCommands(launcherExe, settingsDir, testRegistryRoot, [testProgId]);
                WindowsIntegration.DisableFileAssociation(settingsDir, testRegistryRoot, testProgId);
                h.Check("assoc repair: disabling restores the latest unwrapped command", repaired &&
                    ReadRepairCommand(testProgId) == upgradedCommand);

                // 다른 앱이 그 사이 명령을 바꿨으면 끌 때 덮어쓰지 않는다.
                const string foreignCommand = @"""C:\Other\Viewer.exe"" ""%1""";
                WindowsIntegration.EnableFileAssociation(launcherExe, settingsDir, testRegistryRoot, testProgId, hasExistingSystemMapping: true);
                using (var foreign = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{testRegistryRoot}\{testProgId}\shell\open\command")!)
                {
                    foreign.SetValue(null, foreignCommand);
                }
                WindowsIntegration.DisableFileAssociation(settingsDir, testRegistryRoot, testProgId);
                using (var kept = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegistryRoot}\{testProgId}\shell\open\command"))
                {
                    h.Check("assoc: leaves a command another app changed meanwhile", kept?.GetValue(null) as string == foreignCommand);
                }

                string extensionPath = $@"{testRegistryRoot}\.hwp";
                string commandPath = $@"{testRegistryRoot}\{testProgId}\shell\open\command";
                WindowsIntegration.EnableFileAssociation(launcherExe, settingsDir, testRegistryRoot, testProgId, hasExistingSystemMapping: false);
                using (var extension = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(extensionPath)!)
                    extension.SetValue(null, "Foreign.Editor");
                WindowsIntegration.DisableFileAssociation(settingsDir, testRegistryRoot, testProgId);
                using (var extension = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(extensionPath))
                    h.Check("assoc: disable preserves a newer extension default", extension?.GetValue(null) as string == "Foreign.Editor");

                using (var extension = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(extensionPath, writable: true)!)
                    extension.DeleteValue("");
                using (var command = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(commandPath, writable: true))
                    command?.DeleteValue("", throwOnMissingValue: false);
                WindowsIntegration.EnableFileAssociation(launcherExe, settingsDir, testRegistryRoot, testProgId, hasExistingSystemMapping: false);
                using (var extension = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(extensionPath))
                {
                    h.Check("assoc: records ownership before creating the extension default",
                        extension?.GetValue(null) as string == testProgId &&
                        WindowsIntegration.ReadAssociationBackup(backupFile).Any(entry => entry is { CreatedExtensionMapping: true }));
                }
                using (var command = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(commandPath)!)
                    command.SetValue("Unrelated", "keep");
                WindowsIntegration.DisableFileAssociation(settingsDir, testRegistryRoot, testProgId);
                using (var extension = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(extensionPath))
                    h.Check("assoc: disable removes only the extension default it created", extension?.GetValue(null) is null);
                using (var command = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(commandPath))
                    h.Check("assoc: disable preserves independent command metadata", command?.GetValue("Unrelated") as string == "keep");

                // 감사 갭: 감싸진 상태에서 백업 파일만 유실되면, 다시 켤 때 되돌리기 정보를 재생성한다.
                WindowsIntegration.EnableFileAssociation(launcherExe, settingsDir, testRegistryRoot, testProgId, hasExistingSystemMapping: true);
                File.Delete(backupFile);
                WindowsIntegration.EnableFileAssociation(launcherExe, settingsDir, testRegistryRoot, testProgId, hasExistingSystemMapping: true);
                h.Check("assoc: re-enabling without a backup re-records the entry",
                    WindowsIntegration.ReadAssociationBackup(backupFile).Count == 1 &&
                    WindowsIntegration.GetFileAssociationStatus(launcherExe, testRegistryRoot, testProgId) == IntegrationStatus.Enabled);
                WindowsIntegration.DisableFileAssociation(settingsDir, testRegistryRoot, testProgId);
                h.Check("assoc: disabling after backup loss cleans up without crashing",
                    WindowsIntegration.GetFileAssociationStatus(launcherExe, testRegistryRoot, testProgId) == IntegrationStatus.Disabled);

                // 명령 판별
                h.Check("assoc: recognizes Hangul open commands",
                    WindowsIntegration.IsHangulCommand(@"""C:\Program Files (x86)\HNC\Office 2022\HOffice120\bin\Hwp.exe"" ""%1""") &&
                    WindowsIntegration.IsHangulCommand(@"C:\Hnc\Bin\hwp.exe ""%1""") &&
                    !WindowsIntegration.IsHangulCommand(@"C:\Users\me\AppData\Local\HOP\hop-desktop.exe ""%1""") &&
                    !WindowsIntegration.IsHangulCommand(null));
                h.Check("assoc: recognizes wrapper commands from any location",
                    WindowsIntegration.IsWrapperCommand(WindowsIntegration.BuildWrapperCommand(otherLauncherExe)) &&
                    !WindowsIntegration.IsWrapperCommand($"\"{launcherExe}\" \"%1\""));
                h.Check("assoc: wrapper keeps the original Hangul arguments",
                    WindowsIntegration.BuildWrapperCommand(launcherExe, @"""C:\Hnc\Hwp.exe"" ""%1"" /n") == $"\"{launcherExe}\" --open \"%1\" /n" &&
                    WindowsIntegration.BuildWrapperCommand(launcherExe, @"""C:\Hnc\Hwp.exe"" %1 /n") == $"\"{launcherExe}\" --open \"%1\" /n" &&
                    WindowsIntegration.BuildWrapperCommand(launcherExe, @"C:\Hnc\Hwp.exe %L") == $"\"{launcherExe}\" --open \"%L\"" &&
                    WindowsIntegration.QuoteDocumentPlaceholders(@"/p ""%1"" %10 %1x") == @"/p ""%1"" %10 %1x" &&
                    WindowsIntegration.BuildWrapperCommand(launcherExe, @"""C:\Hnc\Hwp.exe"" ""%1""") == WindowsIntegration.BuildWrapperCommand(launcherExe) &&
                    WindowsIntegration.BuildWrapperCommand(launcherExe, @"C:\Hnc\Hwp.exe") == WindowsIntegration.BuildWrapperCommand(launcherExe) &&
                    WindowsIntegration.BuildWrapperCommand(launcherExe, @"""C:\Other\Viewer.exe"" ""%1"" /x") == WindowsIntegration.BuildWrapperCommand(launcherExe));
            }
            finally
            {
                try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testRegistryRoot, throwOnMissingSubKey: false); } catch { /* best effort */ }
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

                await Task.CompletedTask;
    }
}
