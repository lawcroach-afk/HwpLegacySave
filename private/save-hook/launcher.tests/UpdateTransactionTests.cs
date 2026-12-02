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

/// <summary>업데이터 패키지 검사·파일 교체와 롤백 (원본 Program.cs 1562-2041에서 분리).</summary>
internal static class UpdateTransactionTests
{
    public static async Task RunAsync(TestHarness h)
    {
        // --- 업데이터: 패키지 검사와 파일 교체·롤백 ---
        {
            string dir = h.NewTempDir();
            try
            {
                string MakeZip(string name, params (string Path, string Text)[] entries)
                {
                    string path = Path.Combine(dir, name);
                    using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
                    foreach (var (entryPath, text) in entries)
                    {
                        using var writer = new StreamWriter(zip.CreateEntry(entryPath).Open());
                        writer.Write(text);
                    }
                    return path;
                }

                var complete = new[] { ("HwpSaveHook.exe", "new-exe"), ("HwpSaveHook.exe.config", "new-config"),
                    ("profiler/HwpSaveHookProfiler.dll", "new-dll"), ("LICENSE", "new-license") };
                string good = MakeZip("good.zip", complete);
                string payload = Path.Combine(dir, "payload");
                UpdateInstaller.ExtractPackage(good, payload);
                h.Check("package: valid ZIP extracts all files", File.ReadAllText(Path.Combine(payload, "profiler", "HwpSaveHookProfiler.dll")) == "new-dll");

                bool ExtractFails(string zip)
                {
                    try { UpdateInstaller.ExtractPackage(zip, Path.Combine(dir, "x-" + Guid.NewGuid().ToString("N"))); return false; }
                    catch (InvalidDataException) { return true; }
                }
                h.Check("package: path traversal is rejected",
                    ExtractFails(MakeZip("evil.zip", [.. complete, ("../escape.txt", "x")])));
                h.Check("package: missing profiler DLL is rejected",
                    ExtractFails(MakeZip("partial.zip", ("HwpSaveHook.exe", "a"), ("HwpSaveHook.exe.config", "b"))));

                string signedWork = Path.Combine(dir, "signed");
                Directory.CreateDirectory(signedWork);
                string signedZip = Path.Combine(signedWork, "package.zip");
                File.Copy(good, signedZip);
                using (ECDsa signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256))
                {
                    ECParameters publicParameters = signingKey.ExportParameters(false);
                    string publicKey = Convert.ToBase64String(publicParameters.Q.X!.Concat(publicParameters.Q.Y!).ToArray());
                    const string version = "9.0.0";
                    const string url = "https://example.invalid/package.zip";
                    string expiry = DateTimeOffset.UtcNow.AddDays(1).ToString("O");
                    string sha = SaveHookLauncher.TryHashFile(signedZip)!;
                    long size = new FileInfo(signedZip).Length;
                    byte[] message = UpdateManifestVerifier.CanonicalPayload(version, url, sha, size, expiry);
                    string signature = Convert.ToBase64String(signingKey.SignData(message, HashAlgorithmName.SHA256));
                    string manifest = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        version, artifact_url = url, sha256 = sha, size, expires_at = expiry, signature
                    });
                    string signedManifest = Path.Combine(signedWork, "manifest.json");
                    File.WriteAllText(signedManifest, manifest);
                    string verified = Path.Combine(dir, "verified");
                    h.Check("apply trust: validates signed manifest and original ZIP",
                        UpdateInstaller.ExtractVerified(signedWork, verified, publicKey, new Version(1, 0)).Version == new Version(9, 0, 0));
                    File.WriteAllText(signedManifest, manifest.Replace("9.0.0", "9.0.1"));
                    bool rejected = false;
                    try { UpdateInstaller.ExtractVerified(signedWork, Path.Combine(dir, "unsigned"), publicKey, new Version(1, 0)); }
                    catch (CryptographicException) { rejected = true; }
                    h.Check("apply trust: altered signature inputs never extract files", rejected && !Directory.Exists(Path.Combine(dir, "unsigned")));
                    File.WriteAllText(signedManifest, manifest);
                    using (var altered = new FileStream(signedZip, FileMode.Open, FileAccess.Write))
                        altered.WriteByte(0);
                    h.Check("apply trust: changed ZIP is rejected before extraction",
                        !h.Try(() => UpdateInstaller.ExtractVerified(signedWork, Path.Combine(dir, "changed"), publicKey, new Version(1, 0))) &&
                        !Directory.Exists(Path.Combine(dir, "changed")));
                }

                string artifact = Path.Combine(dir, "artifact.bin");
                File.WriteAllText(artifact, "artifact");
                string artifactHash = SaveHookLauncher.TryHashFile(artifact)!;
                h.Check("package: matching hash and size pass", h.Try(() => UpdateInstaller.VerifyArtifact(artifact, artifactHash, 8)));
                h.Check("package: wrong hash fails", !h.Try(() => UpdateInstaller.VerifyArtifact(artifact, new string('0', 64), 8)));

                string install = Path.Combine(dir, "install");
                Directory.CreateDirectory(Path.Combine(install, "profiler"));
                void SeedInstall()
                {
                    File.WriteAllText(Path.Combine(install, "HwpSaveHook.exe"), "old-exe");
                    File.WriteAllText(Path.Combine(install, "HwpSaveHook.exe.config"), "old-config");
                    File.WriteAllText(Path.Combine(install, "profiler", "HwpSaveHookProfiler.dll"), "old-dll");
                    File.WriteAllText(Path.Combine(install, "user-note.txt"), "keep");
                    if (File.Exists(Path.Combine(install, "LICENSE"))) File.Delete(Path.Combine(install, "LICENSE"));
                }

                string unrelated = Path.Combine(install, "notes.update-archive");
                SeedInstall();
                File.WriteAllText(unrelated, "keep this");
                using (Process interrupted = h.StartSelf("--self-interrupt-update", payload, install))
                {
                    bool exited = interrupted.WaitForExit(10_000);
                    if (!exited) interrupted.Kill();
                    h.Check("apply recovery: process interruption leaves a recoverable journal and an executable",
                        exited && interrupted.ExitCode == 77 && UpdateTransaction.HasPendingRecovery(install) &&
                        File.ReadAllText(Path.Combine(install, "HwpSaveHook.exe")) == "new-exe");
                }
                bool started = false;
                bool blocked = false;
                try { UpdateTransaction.UseRuntimeFiles(install, () => started = true); }
                catch (InvalidOperationException) { blocked = true; }
                h.Check("apply recovery: an already-open caller cannot launch against pending recovery", blocked && !started);
                using (UpdateTransaction.Acquire(install))
                {
                    h.Check("apply recovery: interrupted transaction restores originals and removes only new files",
                        UpdateTransaction.Recover(install) && !UpdateTransaction.Recover(install) &&
                        File.ReadAllText(Path.Combine(install, "HwpSaveHook.exe")) == "old-exe" &&
                        !File.Exists(Path.Combine(install, "LICENSE")) && File.ReadAllText(unrelated) == "keep this");
                }
                SeedInstall();
                using (Process interrupted = h.StartSelf("--self-interrupt-update", payload, install))
                {
                    if (!interrupted.WaitForExit(10_000))
                    {
                        interrupted.Kill();
                        interrupted.WaitForExit();
                    }
                    h.Check("apply recovery retry: interrupted fixture has a pending journal", interrupted.ExitCode == 77 &&
                        UpdateTransaction.HasPendingRecovery(install));
                }
                string helperCopy = Path.Combine(dir, "recovery-helper.exe");
                string installedExe = Path.Combine(install, "HwpSaveHook.exe");
                string installedConfig = Path.Combine(install, "HwpSaveHook.exe.config");
                File.Copy(installedExe, helperCopy);
                using (UpdateTransaction.Acquire(install))
                {
                    bool firstFailed = false;
                    using (var lockConfig = new FileStream(installedConfig, FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                        try { UpdateInstaller.RecoverPendingUpdate(install, helperCopy, () => false); }
                        catch (System.ComponentModel.Win32Exception) { firstFailed = true; }
                    }
                    h.Check("apply recovery retry: a locked dependency leaves the launcher untouched",
                        firstFailed && File.ReadAllText(installedExe) == "new-exe");

                    // Model a crash after restoring the old EXE and before retiring the journal.
                    File.Copy(Path.Combine(UpdateTransaction.WorkPath(install), "backup", "HwpSaveHook.exe"), installedExe, overwrite: true);
                    h.Check("apply recovery retry: unrelated launcher contents are rejected",
                        !UpdateTransaction.MatchesRecoveryLauncher(install, artifact));
                    using (var rollbackScanner = new FileStream(Path.Combine(UpdateTransaction.WorkPath(install), "backup", "HwpSaveHook.exe"),
                               FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        h.Check("apply recovery retry: original helper finishes after the launcher has already been restored",
                            UpdateInstaller.RecoverPendingUpdate(install, helperCopy, () => false).Status == "rolled-back" &&
                            File.ReadAllText(installedConfig) == "old-config" && !UpdateTransaction.HasPendingRecovery(install));
                    }
                }
                UpdateTransaction.CleanupCommitted(install);
                h.Check("apply recovery retry: startup cleans leftover completed rollback files",
                    !Directory.Exists(UpdateTransaction.WorkPath(install)));

                SeedInstall();
                string coreName = "HwpSaveHook.Core.dll";
                string legacyCore = Path.Combine(install, coreName);
                File.WriteAllText(Path.Combine(payload, coreName), "split dependency");
                using (Process interrupted = h.StartSelf("--self-interrupt-update", payload, install))
                {
                    if (!interrupted.WaitForExit(10_000))
                    {
                        interrupted.Kill();
                        interrupted.WaitForExit();
                    }
                    h.Check("apply recovery: split update published its dependency before interruption",
                        interrupted.ExitCode == 77 && File.Exists(legacyCore) && UpdateTransaction.HasPendingRecovery(install));
                }
                using (UpdateTransaction.Acquire(install))
                {
                    bool rollbackInterrupted = false;
                    using (var exeLock = new FileStream(installedExe, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        try { UpdateTransaction.Recover(install); }
                        catch (System.ComponentModel.Win32Exception) { rollbackInterrupted = true; }
                    }
                    h.Check("apply recovery: failed EXE rollback leaves the split dependency available",
                        rollbackInterrupted && File.Exists(legacyCore) && File.ReadAllText(installedExe) == "new-exe");
                    h.Check("apply recovery: completed rollback removes the split dependency after restoring EXE",
                        UpdateTransaction.Recover(install) && !File.Exists(legacyCore) &&
                        File.ReadAllText(installedExe) == "old-exe" && !UpdateTransaction.HasPendingRecovery(install));
                }
                File.Delete(Path.Combine(payload, coreName));
                h.Check("apply recovery: the runtime guard permits launch after recovery",
                    UpdateTransaction.UseRuntimeFiles(install, () => started = true) && started);
                h.Check("apply: launching holds the same installation lock used by replacement",
                    UpdateTransaction.UseRuntimeFiles(install, () =>
                    {
                        try
                        {
                            using var competing = UpdateTransaction.OpenExclusive(
                                Path.Combine(install, ".hwpsavehook-update.lock"), TimeSpan.FromMilliseconds(100));
                            return false;
                        }
                        catch (IOException) { return true; }
                    }));

                using (var barrier = new Barrier(5))
                {
                    Task<bool>[] concurrentReads = Enumerable.Range(0, 5).Select(_ => Task.Run(() =>
                        UpdateTransaction.UseRuntimeFiles(install, () => barrier.SignalAndWait(TimeSpan.FromSeconds(3))))).ToArray();
                    h.Check("apply: concurrent runtime launches share the installation read lock",
                        Task.WhenAll(concurrentReads).GetAwaiter().GetResult().All(ok => ok));
                }

                using (UpdateTransaction.Acquire(install))
                {
                    bool contentionRejected = false;
                    try
                    {
                        using var competing = UpdateTransaction.OpenExclusive(
                            Path.Combine(install, ".hwpsavehook-update.lock"), TimeSpan.FromMilliseconds(100));
                    }
                    catch (IOException) { contentionRejected = true; }
                    using var otherInstall = UpdateTransaction.Acquire(dir);
                    h.Check("apply: same installation is serialized while another installation can proceed", contentionRejected);
                }

                SeedInstall();
                UpdateResult failed = UpdateInstaller.ReplaceFiles(payload, install, "9.0.0", _ => false);
                h.Check("apply: failed smoke check rolls back every file",
                    failed.Status == "rolled-back" &&
                    File.ReadAllText(Path.Combine(install, "HwpSaveHook.exe")) == "old-exe" &&
                    File.ReadAllText(Path.Combine(install, "profiler", "HwpSaveHookProfiler.dll")) == "old-dll" &&
                    !File.Exists(Path.Combine(install, "LICENSE")) &&
                    Directory.GetDirectories(install, ".update-backup-*").Length == 0 &&
                    Directory.GetFiles(install, "*.update-*", SearchOption.AllDirectories).SequenceEqual([unrelated]));

                string? smoked = null;
                UpdateResult applied = UpdateInstaller.ReplaceFiles(payload, install, "9.0.0", exe => { smoked = exe; return true; });
                h.Check("apply: successful update replaces files and keeps unrelated ones",
                    applied.Status == "applied" &&
                    File.ReadAllText(Path.Combine(install, "HwpSaveHook.exe")) == "new-exe" &&
                    File.ReadAllText(Path.Combine(install, "profiler", "HwpSaveHookProfiler.dll")) == "new-dll" &&
                    File.ReadAllText(Path.Combine(install, "user-note.txt")) == "keep" &&
                    Directory.GetDirectories(install, ".update-backup-*").Length == 0);
                h.Check("apply: smoke check runs the installed launcher", smoked == Path.Combine(install, "HwpSaveHook.exe"));

                // 커밋 뒤 작업 폴더 정리가 막혀도(백신 등이 파일을 잡음) 결과는 applied여야 한다.
                string updateWork = UpdateTransaction.WorkPath(install);
                FileStream? scanner = null;
                UpdateResult lockedCleanup;
                try
                {
                    lockedCleanup = UpdateInstaller.ReplaceFiles(payload, install, "9.0.0", exe =>
                    {
                        scanner = new FileStream(Path.Combine(updateWork, "backup", "HwpSaveHook.exe"), FileMode.Open,
                            FileAccess.Read, FileShare.Read);
                        return true;
                    });
                    h.Check("apply: blocked cleanup after commit still reports applied",
                        lockedCleanup.Status == "applied" && Directory.Exists(updateWork) &&
                        !UpdateTransaction.HasPendingRecovery(install) &&
                        File.ReadAllText(Path.Combine(install, "HwpSaveHook.exe")) == "new-exe");
                }
                finally { scanner?.Dispose(); }
                UpdateTransaction.CleanupCommitted(install);
                h.Check("apply: startup cleanup removes a committed leftover work folder",
                    !Directory.Exists(updateWork) && File.ReadAllText(Path.Combine(install, "HwpSaveHook.exe")) == "new-exe");
                string retired = updateWork + "-retired-" + Guid.NewGuid().ToString("N");
                string nonTransactionFolder = updateWork + "-retired-not-a-transaction";
                Directory.CreateDirectory(retired);
                Directory.CreateDirectory(nonTransactionFolder);
                File.WriteAllText(Path.Combine(retired, "backup"), "left over");
                UpdateTransaction.CleanupCommitted(install);
                h.Check("apply: startup retries retired cleanup and keeps unrelated directories",
                    !Directory.Exists(retired) && Directory.Exists(nonTransactionFolder));

                // ISSUE-003: 예전 실패분의 백업은 다음 업데이트가 지우면 안 된다.
                string staleBackup = Path.Combine(install, ".update-backup-old");
                Directory.CreateDirectory(staleBackup);
                File.WriteAllText(Path.Combine(staleBackup, "HwpSaveHook.exe"), "older");
                UpdateResult preserved = UpdateInstaller.ReplaceFiles(payload, install, "9.0.1", _ => true);
                h.Check("apply: stale backups from failed restores are preserved",
                    preserved.Status == "applied" && Directory.Exists(staleBackup) &&
                    File.ReadAllText(Path.Combine(install, "HwpSaveHook.exe")) == "new-exe");

                string staging = Path.Combine(dir, "updates");
                string old = Path.Combine(staging, "update-9.0.0-" + Guid.NewGuid().ToString("N"));
                string active = Path.Combine(staging, "update-9.0.0-" + Guid.NewGuid().ToString("N"));
                foreach (string work in new[] { old, active })
                {
                    Directory.CreateDirectory(Path.Combine(work, "helper"));
                    File.WriteAllText(Path.Combine(work, "lease"), "");
                    File.WriteAllText(Path.Combine(work, "helper", "HwpSaveHook.exe"), "copy");
                    Directory.SetLastWriteTimeUtc(work, DateTime.UtcNow.AddDays(-10));
                }
                using (var activeLease = new FileStream(Path.Combine(active, "lease"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    UpdateInstaller.PruneStaging(staging, DateTime.UtcNow);
                    h.Check("apply: staging cleanup keeps an active job and removes an expired idle one",
                        Directory.Exists(active) && !Directory.Exists(old));
                }
                h.Check("apply: helper resolves only a Stage work folder",
                    UpdateInstaller.IsWorkspace(active, staging, "update-") &&
                    !UpdateInstaller.IsWorkspace(payload, staging, "update-"));

                h.Check("apply: helper arguments survive spaces and trailing backslashes",
                    UpdateInstaller.QuoteArgument(@"C:\Program Files\Hwp\") == "\"C:\\Program Files\\Hwp\\\\\"");
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

        using (var blocked = new ManualResetEventSlim())
        {
            bool timedOut = false;
            try
            {
                UpdateInstaller.WithDownloadDeadline<int>(TimeSpan.FromMilliseconds(100), blocked.Set, CancellationToken.None, _ =>
                {
                    if (!blocked.Wait(TimeSpan.FromSeconds(5))) throw new InvalidOperationException("abort was never called");
                    throw new IOException("simulated interrupted response");
                });
            }
            catch (IOException error) when (error.InnerException is IOException) { timedOut = true; }
            h.Check("download: whole-transfer deadline aborts a blocked read and preserves its error", timedOut && blocked.IsSet);
        }
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            bool aborted = false;
            bool stopped = false;
            try
            {
                UpdateInstaller.WithDownloadDeadline<int>(TimeSpan.FromMinutes(1), () => aborted = true,
                    cancelled.Token, _ => throw new InvalidOperationException("cancelled request must not start"));
            }
            catch (OperationCanceledException error) { stopped = error.CancellationToken == cancelled.Token; }
            h.Check("download: caller cancellation is distinct from a deadline", aborted && stopped);
        }

        {
            int attempts = 0;
            int value = UpdateInstaller.RetryDownload(() =>
            {
                if (++attempts == 1) throw new WebException("transient", WebExceptionStatus.ConnectFailure);
                return 42;
            }, CancellationToken.None);
            h.Check("download retry: a transient failure can recover in one retry", attempts == 2 && value == 42);

            attempts = 0;
            bool validationFailed = false;
            try
            {
                UpdateInstaller.RetryDownload<int>(() =>
                {
                    attempts++;
                    throw new InvalidDataException("size validation");
                }, CancellationToken.None);
            }
            catch (InvalidDataException) { validationFailed = true; }
            h.Check("download retry: a validation failure is not retried", attempts == 1 && validationFailed);

            using var cancelled = new CancellationTokenSource();
            attempts = 0;
            bool stopped = false;
            try
            {
                UpdateInstaller.RetryDownload<int>(() =>
                {
                    attempts++;
                    cancelled.Cancel();
                    throw new WebException("transient", WebExceptionStatus.ConnectFailure);
                }, cancelled.Token);
            }
            catch (OperationCanceledException error) { stopped = error.CancellationToken == cancelled.Token; }
            h.Check("download retry: cancellation stops before the second request", stopped && attempts == 1);
        }

        using (Process worker = h.StartSelf("--self-sleep"))
        using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
        {
            bool canceled = false;
            try { HwpxExport.WaitForWorker(worker, cancel.Token, TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) { canceled = true; }
            h.Check("export: cancellation terminates the isolated worker", canceled && worker.HasExited);
        }
        using (Process worker = h.StartSelf("--self-sleep"))
        {
            bool timedOut = false;
            try { HwpxExport.WaitForWorker(worker, CancellationToken.None, TimeSpan.FromMilliseconds(100)); }
            catch (IOException) { timedOut = true; }
            h.Check("export: deadline terminates an unresponsive worker", timedOut && worker.HasExited);
        }

        {
            using Process unrelated = h.StartSelf("--self-sleep");
            using Process worker = h.StartSelf("--self-sleep");
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            bool cancellationReported = false;
            try { HwpxExport.WaitForWorker(worker, cancel.Token, TimeSpan.FromSeconds(5)); }
            catch (HwpxExportCanceledException error) { cancellationReported = error.Message.Contains(HwpxExport.CleanupNotice); }
            try
            {
                h.Check("export: cancellation reports uncertain cleanup and leaves independent processes alive",
                    cancellationReported && worker.HasExited && !unrelated.HasExited);
            }
            finally
            {
                if (!unrelated.HasExited) unrelated.Kill();
                if (!worker.HasExited) worker.Kill();
            }

            bool released = false;
            var result = HwpxExport.WithAutomationCleanup(() => "converted",
                () => throw new COMException("quit"), () => released = true);
            h.Check("export: COM Quit failure preserves the conversion and reports unresolved cleanup",
                result.Value == "converted" && released && result.CleanupWarning == HwpxExport.CleanupNotice);

            bool quit = false;
            released = false;
            var originalError = new InvalidOperationException("conversion");
            bool failurePreserved = false;
            try
            {
                HwpxExport.WithAutomationCleanup<string>(() => throw originalError, () => quit = true, () => released = true);
            }
            catch (InvalidOperationException error) { failurePreserved = ReferenceEquals(error, originalError); }
            h.Check("export: conversion error still calls COM Quit and release", failurePreserved && quit && released);
        }

        {
            string identityDir = h.NewTempDir();
            try
            {
                string first = Path.Combine(identityDir, "a.dll");
                string copy = Path.Combine(identityDir, "b.dll");
                string different = Path.Combine(identityDir, "c.dll");
                File.WriteAllText(first, "profiler");
                File.WriteAllText(copy, "profiler");
                File.WriteAllText(different, "other");
                string dotted = Path.Combine(identityDir, ".", "A.DLL");
                string viaParent = Path.Combine(identityDir, "sub", "..", "a.dll");
                h.Check("identity: different spellings of one file are the same file",
                    FileIdentity.SameFile(first, dotted) && FileIdentity.SameFile(first, viaParent));
                h.Check("identity: separate files are not the same file", !FileIdentity.SameFile(first, copy));
                h.Check("identity: identical copies match by contents",
                    FileIdentity.SameFileOrContents(first, copy) && !FileIdentity.SameFileOrContents(first, different));
                h.Check("identity: missing paths never match",
                    !FileIdentity.SameFile(first, Path.Combine(identityDir, "missing.dll")) && !FileIdentity.SameFileOrContents(null, first));
            }
            finally { Directory.Delete(identityDir, recursive: true); }
        }

        {
            string? busyMessage = null, runningMessage = null;
            try { SaveHookLauncher.StartSingleInstance(() => true, () => 0, @"Local\HwpSaveHook.Test." + Guid.NewGuid().ToString("N")); }
            catch (HangulAlreadyRunningException error) { runningMessage = error.Message; }
            string busyName = @"Local\HwpSaveHook.Test." + Guid.NewGuid().ToString("N");
            using (var held = new Mutex(true, busyName))
            {
                var other = new Thread(() =>
                {
                    try { SaveHookLauncher.StartSingleInstance(() => false, () => 0, busyName); }
                    catch (HangulAlreadyRunningException error) { busyMessage = error.Message; }
                });
                other.Start();
                other.Join();
                held.ReleaseMutex();
            }
            h.Check("messages: single-instance refusals are shown in Korean",
                runningMessage is not null && busyMessage is not null &&
                !runningMessage.Any(c => c is >= 'A' and <= 'z') && runningMessage.Contains("한글") && busyMessage.Contains("진행 중"));
        }

        {
            string ownLauncher = @"C:\Tools\HwpSaveHook\HwpSaveHook.exe";
            h.Check("association repair: unwrapped or missing commands need repair",
                WindowsIntegration.CommandNeedsRepair(null, ownLauncher) &&
                WindowsIntegration.CommandNeedsRepair(@"""C:\Hnc\Hwp.exe"" ""%1""", ownLauncher));
            h.Check("association repair: an older wrapper with unquoted %1 is rewritten",
                WindowsIntegration.CommandNeedsRepair($"\"{ownLauncher}\" --open %1 /n", ownLauncher));
            h.Check("association repair: a current wrapper and another launcher's wrapper are left alone",
                !WindowsIntegration.CommandNeedsRepair($"\"{ownLauncher}\" --open \"%1\" /n", ownLauncher) &&
                !WindowsIntegration.CommandNeedsRepair(@"""D:\Other\HwpSaveHook.exe"" --open %1", ownLauncher));
            h.Check("association repair: a rebuilt wrapper no longer needs repair",
                !WindowsIntegration.CommandNeedsRepair(
                    WindowsIntegration.BuildWrapperCommand(ownLauncher, @"""C:\Hnc\Hwp.exe"" %1 /n"), ownLauncher));

            using Process self = Process.GetCurrentProcess();
            long selfStart = self.StartTime.ToUniversalTime().Ticks;
            using Process finished = h.StartSelf("--help");
            finished.WaitForExit(10_000);
            h.Check("update relaunch: a live parent is detected and a reused PID is not",
                UpdateInstaller.IsProcessRunning(self.Id, selfStart) && !UpdateInstaller.IsProcessRunning(self.Id, selfStart + 1));
            h.Check("update relaunch: an exited parent is not running", !UpdateInstaller.IsProcessRunning(finished.Id, 0));
        }

                await Task.CompletedTask;
    }
}
