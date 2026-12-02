using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;

using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using HwpSaveHook.Launcher.Discovery;
using HwpSaveHook.Launcher.Execution;
using HwpSaveHook.Launcher.Inspection;
using HwpSaveHook.Launcher.Platform;

namespace HwpSaveHook.Launcher.Update;

/// <summary>헬퍼가 남기는 업데이트 결과. GUI가 다음 시작에서 한 번 읽고 지운다.</summary>
public sealed record UpdateResult(string Status, string? Version, string? Message);

/// <summary>
/// 서명된 매니페스트로 새 ZIP 배포본을 받아 설치 폴더 전체를 교체한다.
/// 실행 중인 HwpSaveHook.exe와 한글에 로드된 프로파일러 DLL은 덮어쓸 수 없으므로,
/// 런처를 종료한 뒤 임시 폴더로 복사한 헬퍼가 파일을 교체하고 스모크 검사에 실패하면 되돌린다.
/// </summary>
public static class UpdateInstaller
{
    /// <summary>업데이트 매니페스트 서명 공개키(P-256, X||Y base64). 개인키는 저장소에 두지 않는다.</summary>
    public const string PublicKeyBase64 = "Z5SS5CCrMI3dgiRXhkvklUf1YByUaBg3hgjoqf5Gy6V+QdX+b3pRj+h3BYbjLf/yYznNW/MXaQjlSEw4wGVFOw==";

    public const string DefaultManifestUrl = "https://raw.githubusercontent.com/twbeatles/HwpLegacySave/main/updates/latest.json";
    public const string ReleasesUrl = "https://github.com/twbeatles/HwpLegacySave/releases/latest";
    public const string ManifestUrlVariable = "HWPSAVEHOOK_UPDATE_MANIFEST_URL";

    /// <summary>배포 ZIP에 반드시 있어야 하는 파일. 하나라도 없으면 설치하지 않는다.</summary>
    public static readonly string[] RequiredFiles = ["HwpSaveHook.exe", "HwpSaveHook.exe.config", @"profiler\HwpSaveHookProfiler.dll"];

    private const int MaxEntries = 64;
    private const string UserAgent = "HwpSaveHook-Updater";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    public static Version CurrentVersion =>
        typeof(UpdateInstaller).Assembly.GetName().Version ?? new Version(0, 0);

    public static string ManifestUrl =>
        Environment.GetEnvironmentVariable(ManifestUrlVariable) is string custom && !string.IsNullOrWhiteSpace(custom)
            ? custom.Trim() : DefaultManifestUrl;

    public static bool IsConfigured => PublicKeyBase64.Length == 88 && !PublicKeyBase64.StartsWith("__", StringComparison.Ordinal);

    public static string StagingRoot => Path.Combine(SaveHookSettings.DefaultSettingsDirectory, "updates");

    private static string ResultPath(string directory)
    {
        using SHA256 hash = SHA256.Create();
        string path = NormalizeDirectory(directory).ToUpperInvariant();
        string key = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(path))).Replace("-", "");
        return Path.Combine(StagingRoot, $"result-{key}.txt");
    }

    internal static string NormalizeDirectory(string directory)
    {
        string full = new DirectoryInfo(directory).FullName;
        return full.Length == Path.GetPathRoot(full)!.Length ? full :
            full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>새 버전이 있으면 매니페스트를, 최신이면 null을 돌려준다.</summary>
    public static UpdateManifest? Check(CancellationToken cancellationToken = default)
    {
        if (!IsConfigured) throw new InvalidOperationException("이 빌드에는 업데이트 서명 키가 설정되지 않았습니다.");
        byte[] body = Download(ManifestUrl, UpdateManifestVerifier.MaxManifestBytes, destination: null, cancellationToken);
        try
        {
            return UpdateManifestVerifier.Verify(Encoding.UTF8.GetString(body), PublicKeyBase64, CurrentVersion);
        }
        catch (NoUpdateAvailableException)
        {
            return null;
        }
    }

    /// <summary>
    /// ZIP을 받아 해시·크기를 확인하고 임시 폴더에 풀어 둔다. 설치 폴더는 아직 건드리지 않는다.
    /// </summary>
    public static string Stage(UpdateManifest manifest, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(StagingRoot);
        PruneStaging(StagingRoot, DateTime.UtcNow);
        string work = Path.Combine(StagingRoot, $"update-{manifest.Version}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        string archive = Path.Combine(work, "package.zip");
        try
        {
            using var lease = OpenStageLease(work);
            using (var file = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                Download(manifest.ArtifactUrl, manifest.Size, file, cancellationToken);
            }
            VerifyArtifact(archive, manifest.Sha256, manifest.Size);
            cancellationToken.ThrowIfCancellationRequested();
            File.WriteAllText(Path.Combine(work, "manifest.json"), manifest.SignedJson);
            return work;
        }
        catch
        {
            TryDeleteDirectory(work);
            throw;
        }
    }

    internal static void VerifyArtifact(string path, string sha256, long size)
    {
        using FileStream stream = File.OpenRead(path);
        VerifyArtifact(stream, sha256, size);
    }

    private static void VerifyArtifact(Stream stream, string sha256, long size)
    {
        if (stream.Length != size) throw new InvalidDataException("받은 업데이트 파일의 크기가 올바르지 않습니다.");
        using SHA256 hash = SHA256.Create();
        string actual = BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "");
        if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("받은 업데이트 파일의 해시가 다릅니다.");
        }
    }

    /// <summary>경로 탈출·과도한 항목·필수 파일 누락을 거부하며 ZIP을 푼다.</summary>
    internal static void ExtractPackage(string archive, string destination)
    {
        using FileStream stream = File.OpenRead(archive);
        ExtractPackage(stream, destination);
    }

    private static void ExtractPackage(Stream archive, string destination)
    {
        string root = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > MaxEntries) throw new InvalidDataException("업데이트 파일의 항목이 너무 많습니다.");
        long total = 0;
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            string entryPath = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            bool isDirectory = entryPath.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal);
            string[] parts = entryPath.TrimEnd(Path.DirectorySeparatorChar).Split(Path.DirectorySeparatorChar);
            if (parts.Any(part => part.Length == 0 || part is "." or ".." ||
                                  part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal) ||
                                  part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new InvalidDataException("업데이트 ZIP에 올바르지 않은 파일 이름이 있습니다.");
            string target = Path.GetFullPath(Path.Combine(root, entryPath));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("업데이트 파일에 허용되지 않은 경로가 있습니다.");
            }
            if (isDirectory)
            {
                Directory.CreateDirectory(target);
                continue;
            }
            total += entry.Length;
            if (total > UpdateManifestVerifier.MaxArtifactBytes * 4) throw new InvalidDataException("업데이트 파일이 너무 큽니다.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using Stream input = entry.Open();
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            long remaining = entry.Length;
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                if ((remaining -= read) < 0) throw new InvalidDataException("ZIP 항목의 크기가 일치하지 않습니다.");
                output.Write(buffer, 0, read);
            }
            if (remaining != 0) throw new InvalidDataException("ZIP 항목의 크기가 일치하지 않습니다.");
            output.Flush(flushToDisk: true);
        }

        foreach (string required in RequiredFiles)
        {
            if (!File.Exists(Path.Combine(root, required)))
            {
                throw new InvalidDataException($"업데이트 파일에 {required}이(가) 없습니다.");
            }
        }
    }

    /// <summary>설치 폴더에 쓸 수 있는지 확인한다. Program Files 등에서는 수동 업데이트를 안내한다.</summary>
    public static bool CanWrite(string directory)
    {
        string probe = Path.Combine(directory, $".update-probe-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    /// <summary>
    /// 현재 런처를 임시 폴더로 복사해 헬퍼로 실행한다. 호출자는 바로 종료해야 한다.
    /// </summary>
    public static Process LaunchHelper(string work, string installDirectory, string launcherExecutable, bool relaunch)
    {
        if (!IsWorkspace(work, StagingRoot, "update-"))
            throw new InvalidDataException("업데이트 작업 경로가 올바르지 않습니다.");
        if (!string.Equals(NormalizeDirectory(installDirectory), NormalizeDirectory(Path.GetDirectoryName(launcherExecutable)!),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("실행 중인 런처의 설치 폴더가 일치하지 않습니다.");
        using var lease = OpenStageLease(work);
        File.WriteAllText(Path.Combine(work, "installation"), NormalizeDirectory(installDirectory));
        string helperDir = Path.Combine(work, "helper");
        Directory.CreateDirectory(helperDir);
        string helper = Path.Combine(helperDir, Path.GetFileName(launcherExecutable));
        File.Copy(launcherExecutable, helper);
        string config = launcherExecutable + ".config";
        if (File.Exists(config)) File.Copy(config, helper + ".config");

        using Process current = Process.GetCurrentProcess();
        var arguments = new List<string>
        {
            "--apply-update",
            "--install-dir", installDirectory,
            "--parent-pid", current.Id.ToString(CultureInfo.InvariantCulture),
            "--parent-start", current.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture),
        };
        if (relaunch) arguments.Add("--relaunch");
        var start = new ProcessStartInfo(helper, string.Join(" ", arguments.Select(QuoteArgument)))
        {
            UseShellExecute = false,
            WorkingDirectory = helperDir,
        };
        return Process.Start(start) ?? throw new InvalidOperationException("업데이트 도우미를 시작하지 못했습니다.");
    }

    /// <summary>헬퍼 프로세스의 본 작업. 파일을 교체하고 실패하면 원래 상태로 되돌린다.</summary>
    public static UpdateResult Apply(string helperExecutable, string installDirectory, int parentProcessId,
        long parentStartTicks, Func<bool> isHangulRunning)
    {
        string? version = null;
        string? completedWork = null;
        try
        {
            string target = NormalizeDirectory(installDirectory);
            string helper = Path.GetFullPath(helperExecutable);
            string helperDirectory = Path.GetDirectoryName(helper)!;
            string work = Path.GetDirectoryName(helperDirectory)!;
            if (!IsWorkspace(work, StagingRoot, "update-"))
                throw new InvalidDataException("업데이트 작업 경로가 올바르지 않습니다.");
            if (Path.GetFileName(helperDirectory) != "helper" || Path.GetFileName(helper) != RequiredFiles[0])
                throw new InvalidDataException("업데이트 도우미 실행 경로가 올바르지 않습니다.");

            // 부모 PID가 재사용되면 기다리지 않는다. 설치본이 도우미와 같은지 잠금 안에서 확인한다.
            // LaunchHelper releases the lease after starting us. The ZIP remains under this lease through apply.
            using var lease = UpdateTransaction.OpenExclusive(Path.Combine(work, "lease"), TimeSpan.FromSeconds(5));
            if (!string.Equals(File.ReadAllText(Path.Combine(work, "installation")), target, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("다운로드 작업의 설치 폴더가 일치하지 않습니다.");
            completedWork = work;
            WaitForParent(parentProcessId, parentStartTicks, TimeSpan.FromSeconds(60));
            using var installLock = UpdateTransaction.Acquire(target);
            string installedExe = Path.Combine(target, RequiredFiles[0]);
            if (!SameFileContents(helper, installedExe))
                throw new InvalidDataException("설치된 런처가 변경되었습니다. 새로 열린 런처에서 다시 시도하세요.");
            // 실행 중인 EXE는 교체할 수 없어 교체 도중 롤백된다. 파일을 바꾸기 전에 멈춘다.
            EnsureNoOtherLauncher(installedExe);

            UpdateManifest manifest = ReadSignedManifest(work, PublicKeyBase64, CurrentVersion);
            version = manifest.Version.ToString();
            using FileStream archive = OpenVerifiedArchive(work, manifest);
            UpdateResult result = SaveHookLauncher.StartSingleInstance(isHangulRunning, () =>
            {
                UpdateTransaction.Recover(target);
                return UpdateTransaction.Replace(target, version, RunSmoke, incoming =>
                {
                    ExtractPackage(archive, incoming);
                    string? fileVersion = FileVersionInfo.GetVersionInfo(Path.Combine(incoming, RequiredFiles[0])).FileVersion;
                    if (!Version.TryParse(fileVersion, out Version? executableVersion) ||
                        UpdateManifestVerifier.Normalize(executableVersion) != UpdateManifestVerifier.Normalize(manifest.Version))
                        throw new InvalidDataException("ZIP 안 런처 버전과 서명된 버전이 일치하지 않습니다.");
                    if (!RunSmoke(Path.Combine(incoming, RequiredFiles[0])))
                        throw new InvalidDataException("업데이트 파일이 설치 전 시작 검사를 통과하지 못했습니다.");
                });
            });
            WriteResult(target, result);
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException
                                      or InvalidDataException or TimeoutException or Win32Exception or InvalidOperationException
                                      or FormatException or CryptographicException or ArgumentException or NoUpdateAvailableException)
        {
            return new("failed", version, error.Message);
        }
        finally
        {
            if (completedWork is not null)
            {
                TryDeleteFile(Path.Combine(completedWork, "package.zip"));
                TryDeleteFile(Path.Combine(completedWork, "manifest.json"));
            }
        }
    }

    internal static UpdateManifest ExtractVerified(string work, string destination, string publicKey, Version currentVersion)
    {
        UpdateManifest manifest = ReadSignedManifest(work, publicKey, currentVersion);
        using FileStream archive = OpenVerifiedArchive(work, manifest);
        ExtractPackage(archive, destination);
        return manifest;
    }

    private static UpdateManifest ReadSignedManifest(string work, string publicKey, Version currentVersion) =>
        UpdateManifestVerifier.Verify(ReadManifestJson(Path.Combine(work, "manifest.json")), publicKey, currentVersion);

    public static void VerifyRelease(string manifestPath, string archivePath, Version expectedVersion) =>
        VerifyRelease(manifestPath, archivePath, expectedVersion, PublicKeyBase64);

    internal static void VerifyRelease(string manifestPath, string archivePath, Version expectedVersion, string publicKey)
    {
        UpdateManifest manifest = UpdateManifestVerifier.VerifySigned(ReadManifestJson(manifestPath), publicKey);
        if (UpdateManifestVerifier.Normalize(manifest.Version) != UpdateManifestVerifier.Normalize(expectedVersion))
            throw new InvalidDataException("서명된 매니페스트와 게시 대상 버전이 일치하지 않습니다.");
        VerifyArtifact(archivePath, manifest.Sha256, manifest.Size);
    }

    private static string ReadManifestJson(string path)
    {
        using FileStream signed = File.OpenRead(path);
        if (signed.Length > UpdateManifestVerifier.MaxManifestBytes)
            throw new InvalidDataException("업데이트 서명 파일이 너무 큽니다.");
        using var reader = new StreamReader(signed, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static FileStream OpenVerifiedArchive(string work, UpdateManifest manifest)
    {
        FileStream archive = File.OpenRead(Path.Combine(work, "package.zip"));
        try
        {
            VerifyArtifact(archive, manifest.Sha256, manifest.Size);
            archive.Position = 0;
            return archive;
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    private static bool SameFileContents(string first, string second)
    {
        using FileStream a = File.OpenRead(first);
        using FileStream b = File.OpenRead(second);
        using SHA256 hash = SHA256.Create();
        return a.Length == b.Length && hash.ComputeHash(a).SequenceEqual(hash.ComputeHash(b));
    }

    internal static bool IsWorkspace(string path, string root, string prefix)
    {
        string full = NormalizeDirectory(path);
        string name = Path.GetFileName(full);
        return string.Equals(Path.GetDirectoryName(full), NormalizeDirectory(root), StringComparison.OrdinalIgnoreCase) &&
            name.StartsWith(prefix, StringComparison.Ordinal) && name.Length >= prefix.Length + 32 &&
            Guid.TryParseExact(name.Substring(name.Length - 32), "N", out _);
    }

    internal static UpdateResult ReplaceFiles(string payload, string installDirectory, string version, Func<string, bool> smoke)
    {
        using var installLock = UpdateTransaction.Acquire(installDirectory);
        UpdateTransaction.Recover(installDirectory);
        return UpdateTransaction.Replace(installDirectory, version, smoke,
            incoming => UpdateTransaction.CopyPayload(payload, incoming));
    }

    public static bool CanRelaunch(string directory) => !UpdateTransaction.HasPendingRecovery(directory);

    /// <summary>
    /// 시작할 때 부담 없는 정리를 한다. 커밋 후 남은 설치 폴더의 작업 폴더와 7일이 지난 업데이트·복구 도우미 폴더.
    /// 실패해도 실행에는 영향이 없다.
    /// </summary>
    public static void CleanupAfterStart(string installDirectory)
    {
        UpdateTransaction.CleanupCommitted(installDirectory);
        if (Directory.Exists(StagingRoot)) PruneStaging(StagingRoot, DateTime.UtcNow);
    }

    public static Process LaunchRecoveryHelper(string launcher, string[] forwardedArgs) =>
        LaunchRecoveryHelper(launcher, forwardedArgs, StagingRoot);

    internal static Process LaunchRecoveryHelper(string launcher, string[] forwardedArgs, string stagingRoot)
    {
        string work = Path.Combine(stagingRoot, "recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            // 정리(PruneStaging)는 lease가 있는 작업만 대상으로 한다. 도우미가 시작되지 못해도 나중에 지워지게 먼저 만든다.
            using (File.Create(Path.Combine(work, "lease"))) { }
            string helper = Path.Combine(work, RequiredFiles[0]);
            File.Copy(launcher, helper);
            string config = launcher + ".config";
            if (File.Exists(config)) File.Copy(config, helper + ".config");
            using Process current = Process.GetCurrentProcess();
            string arguments = string.Join(" ", new[]
            {
                "--recover-update", "--install-dir", Path.GetDirectoryName(launcher)!,
                "--parent-pid", current.Id.ToString(CultureInfo.InvariantCulture),
                "--parent-start", current.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture),
                "--relaunch"
            }.Concat(new[] { "--forward" }).Concat(forwardedArgs).Select(QuoteArgument));
            return Process.Start(new ProcessStartInfo(helper, arguments) { UseShellExecute = false })
                ?? throw new InvalidOperationException("업데이트 복구 도우미를 시작하지 못했습니다.");
        }
        catch
        {
            TryDeleteDirectory(work);
            throw;
        }
    }

    /// <summary>
    /// 같은 실행 파일로 떠 있는 다른 런처 프로세스 수(현재 프로세스 제외). 다른 창이나 문서 열기 확인 창이 남아 있으면
    /// 실행 중인 EXE를 교체할 수 없어 업데이트가 롤백된다.
    /// </summary>
    public static int CountOtherLauncherProcesses(string executable) =>
        CountOtherLauncherProcesses(executable, Path.GetFileNameWithoutExtension(executable));

    internal static int CountOtherLauncherProcesses(string executable, string processName)
    {
        int self;
        using (Process current = Process.GetCurrentProcess()) self = current.Id;
        Process[] processes;
        try { processes = Process.GetProcessesByName(processName); }
        catch (InvalidOperationException) { return 0; }
        int count = 0;
        foreach (Process process in processes)
        {
            using (process)
            {
                try
                {
                    if (process.Id == self || process.HasExited) continue;
                    string? path = HwpInstallations.TryGetProcessPath(process.Id);
                    if (path is not null && FileIdentity.SameFile(path, executable)) count++;
                }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
            }
        }
        return count;
    }

    internal const string OtherLauncherMessage =
        "같은 위치에서 실행 중인 다른 런처 창(또는 문서 열기 확인 창)이 있어 업데이트하지 않았습니다. 다른 런처 창을 모두 닫은 뒤 다시 시도하세요.";

    private static void EnsureNoOtherLauncher(string executable)
    {
        if (CountOtherLauncherProcesses(executable) > 0) throw new InvalidOperationException(OtherLauncherMessage);
    }

    public static UpdateResult RecoverAfterParentExit(string helper, string directory, int parent, long start)
    {
        string work = Path.GetDirectoryName(helper)!;
        try
        {
            if (!IsWorkspace(work, StagingRoot, "recovery-"))
                throw new InvalidDataException("업데이트 복구 도우미 경로가 올바르지 않습니다.");
            using var lease = OpenStageLease(work);
            WaitForParent(parent, start, TimeSpan.FromSeconds(60));
            using var installLock = UpdateTransaction.Acquire(directory);
            var result = RecoverPendingUpdate(directory, helper, SaveHookLauncher.IsHangulRunningInSession);
            if (result.Status == "recovered") return result;
            WriteResult(directory, result);
            return result;
        }
        catch (HangulAlreadyRunningException error)
        {
            return new UpdateResult("recovery-required", null,
                $"중단된 업데이트를 복구하려면 한글을 모두 닫아야 합니다. {error.Message}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or
                                      InvalidOperationException or InvalidDataException or TimeoutException or Win32Exception)
        {
            return new UpdateResult("recovery-required", null,
                $"{error.Message}\n복구 작업 폴더 {UpdateTransaction.WorkPath(directory)}");
        }
    }

    // Caller keeps the installation locked across the identity check and rollback.
    internal static UpdateResult RecoverPendingUpdate(string directory, string helper, Func<bool> isHangulRunning)
    {
        if (!UpdateTransaction.HasPendingRecovery(directory))
            return new UpdateResult("recovered", null, null);
        if (!UpdateTransaction.MatchesRecoveryLauncher(directory, helper))
            throw new InvalidDataException("복구를 시작한 런처와 설치된 런처가 일치하지 않습니다.");
        EnsureNoOtherLauncher(Path.Combine(directory, RequiredFiles[0]));
        return SaveHookLauncher.StartSingleInstance(isHangulRunning, () =>
        {
            UpdateTransaction.Recover(directory);
            return new UpdateResult("rolled-back", null, "중단된 업데이트에서 이전 설치를 복구했습니다.");
        });
    }

    public static bool CheckRuntimeFiles(string directory)
    {
        string executable = Path.Combine(directory, RequiredFiles[0]);
        HwpBuildInfo profiler = HwpBuildInspector.Inspect(Path.Combine(directory, RequiredFiles[2]));
        if (HwpBuildInspector.Inspect(executable).Kind != HwpBuildKind.Managed ||
            profiler.Kind != HwpBuildKind.Native || !profiler.IsX86) return false;
        var config = new System.Xml.XmlDocument { XmlResolver = null };
        using var reader = System.Xml.XmlReader.Create(Path.Combine(directory, RequiredFiles[1]),
            new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit });
        config.Load(reader);
        return config.DocumentElement?.Name == "configuration";
    }

    private static bool RunSmoke(string executable)
    {
        if (!CheckRuntimeFiles(Path.GetDirectoryName(executable)!)) return false;

        using Process? process = Process.Start(new ProcessStartInfo(executable, "--smoke") { UseShellExecute = false });
        if (process is null) return false;
        if (!process.WaitForExit(30_000))
        {
            try
            {
                process.Kill();
                process.WaitForExit(5000);
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            return false;
        }
        return process.ExitCode == 0;
    }

    /// <summary>PID와 시작 시각(UTC ticks)이 같은 프로세스가 아직 실행 중인지. 확인할 수 없으면 실행 중으로 본다.</summary>
    public static bool IsProcessRunning(int processId, long startTicks)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == startTicks;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (Win32Exception) { return true; }
    }

    private static void WaitForParent(int processId, long startTicks, TimeSpan timeout)
    {
        Process parent;
        try { parent = Process.GetProcessById(processId); }
        catch (ArgumentException) { return; }
        using (parent)
        {
            try
            {
                if (parent.HasExited || parent.StartTime.ToUniversalTime().Ticks != startTicks) return;
            }
            catch (InvalidOperationException) when (parent.HasExited) { return; }

            if (!parent.WaitForExit((int)timeout.TotalMilliseconds))
            {
                throw new TimeoutException("이전 런처가 종료되지 않아 업데이트하지 않았습니다.");
            }
        }
    }

    private static void WriteResult(string directory, UpdateResult result)
    {
        try
        {
            Directory.CreateDirectory(StagingRoot);
            string message = (result.Message ?? "").Replace("\r", " ").Replace("\n", " ");
            string text = string.Join("\n", result.Status, result.Version ?? "", message);
            SaveHookSettings.WriteSettingAtomic(ResultPath(directory), text, StagingRoot);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { }
    }

    public static UpdateResult? ConsumeResult(string directory)
    {
        string path = ResultPath(directory);
        string claimed = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.Move(path, claimed);
            string[] lines = File.ReadAllText(claimed).Split('\n');
            if (lines[0] is not ("applied" or "rolled-back" or "failed" or "recovery-required")) return null;
            return new UpdateResult(lines[0], lines.Length > 1 && lines[1].Length > 0 ? lines[1] : null,
                lines.Length > 2 && lines[2].Length > 0 ? lines[2] : null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
        finally
        {
            try { File.Delete(claimed); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { }
        }
    }

    private static FileStream OpenStageLease(string work) =>
        new FileStream(Path.Combine(work, "lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Delete);

    internal static void PruneStaging(string root, DateTime utcNow)
    {
        try
        {
            foreach (DirectoryInfo directory in new DirectoryInfo(root).EnumerateDirectories())
            {
                string leasePath = Path.Combine(directory.FullName, "lease");
                if (!(IsWorkspace(directory.FullName, root, "update-") || IsWorkspace(directory.FullName, root, "recovery-")) ||
                    (directory.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    utcNow - directory.LastWriteTimeUtc < TimeSpan.FromDays(7) ||
                    !File.Exists(leasePath)) continue;
                try
                {
                    using (OpenStageLease(directory.FullName))
                    {
                        foreach (FileSystemInfo entry in directory.EnumerateFileSystemInfos())
                        {
                            if (string.Equals(entry.FullName, leasePath, StringComparison.OrdinalIgnoreCase)) continue;
                            if (entry is DirectoryInfo sub) sub.Delete(recursive: true);
                            else entry.Delete();
                        }
                        File.Delete(leasePath);
                    }
                    // lease 핸들을 닫은 뒤에 폴더를 삭제해 비-POSIX 삭제 환경에서도 ERROR_DIR_NOT_EMPTY를 피한다.
                    TryDeleteDirectory(directory.FullName);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { }
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static byte[] Download(string url, long limit, Stream? destination, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("업데이트 주소는 HTTPS여야 합니다.");
        }

#if NETFRAMEWORK
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
#endif
        TimeSpan timeout = destination is null ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(2);
        return WithDownloadDeadline(timeout, null, cancellationToken, token =>
            RetryDownload(() => DownloadAttempt(uri, limit, destination, token), token));
    }

    private static byte[] DownloadAttempt(Uri uri, long limit, Stream? destination, CancellationToken token)
    {
        if (destination is not null)
        {
            destination.SetLength(0);
            destination.Position = 0;
        }
#pragma warning disable SYSLIB0014 // .NET Framework 4.8 GUI와 같은 API를 쓴다.
        var request = (HttpWebRequest)WebRequest.Create(uri);
#pragma warning restore SYSLIB0014
        request.UserAgent = UserAgent;
        request.Timeout = (int)RequestTimeout.TotalMilliseconds;
        request.ReadWriteTimeout = (int)RequestTimeout.TotalMilliseconds;
        request.AllowAutoRedirect = true;
        request.MaximumAutomaticRedirections = 5;
        request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        using CancellationTokenRegistration registration = token.Register(request.Abort);
        using var response = (HttpWebResponse)request.GetResponse();
        if (response.ResponseUri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("업데이트 주소가 HTTPS가 아닌 곳으로 이동했습니다.");
        using Stream body = response.GetResponseStream() ?? throw new IOException("응답 본문이 없습니다.");
        using var memory = destination is null ? new MemoryStream() : null;
        Stream sink = destination ?? memory!;
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = ReadResponseChunk(body, buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            total += read;
            if (total > limit) throw new InvalidDataException("받은 데이터가 허용 크기를 넘었습니다.");
            sink.Write(buffer, 0, read);
        }
        token.ThrowIfCancellationRequested();
        sink.Flush();
        return memory?.ToArray() ?? [];
    }

    private static int ReadResponseChunk(Stream body, byte[] buffer)
    {
        try { return body.Read(buffer, 0, buffer.Length); }
        catch (IOException error)
        {
            throw new WebException(error.Message, error, WebExceptionStatus.ReceiveFailure, null);
        }
    }

    internal static T RetryDownload<T>(Func<T> attempt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { return attempt(); }
        catch (WebException error) when (IsTransientDownloadError(error))
        {
            error.Response?.Dispose();
            if (token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(400))) token.ThrowIfCancellationRequested();
            return attempt();
        }
    }

    private static bool IsTransientDownloadError(WebException error) =>
        error.Status is WebExceptionStatus.Timeout or WebExceptionStatus.ConnectFailure or WebExceptionStatus.ConnectionClosed or
            WebExceptionStatus.ReceiveFailure or WebExceptionStatus.SendFailure or WebExceptionStatus.KeepAliveFailure or
            WebExceptionStatus.NameResolutionFailure ||
        error.Response is HttpWebResponse response && (int)response.StatusCode is 408 or 500 or 502 or 503 or 504;

    internal static T WithDownloadDeadline<T>(TimeSpan timeout, Action? abort, CancellationToken cancellationToken,
        Func<CancellationToken, T> transfer)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using CancellationTokenRegistration registration = abort is null ? default : deadline.Token.Register(abort);
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            return transfer(deadline.Token);
        }
        catch (Exception error) when (deadline.IsCancellationRequested &&
                                      error is WebException or IOException or OperationCanceledException)
        {
            if (error is WebException webError) webError.Response?.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("업데이트 다운로드의 전체 제한 시간을 초과했습니다.", error);
        }
        catch (WebException error)
        {
            error.Response?.Dispose();
            throw new IOException($"업데이트 서버에 연결하지 못했습니다. {error.Message}", error);
        }
    }

    // Windows CommandLineToArgvW 규칙에 맞춘 인용.
    internal static string QuoteArgument(string argument)
    {
        var quoted = new StringBuilder().Append('"');
        int backslashes = 0;
        foreach (char character in argument)
        {
            if (character == '\\') { backslashes++; continue; }
            quoted.Append('\\', character == '"' ? (backslashes * 2) + 1 : backslashes).Append(character);
            backslashes = 0;
        }
        return quoted.Append('\\', backslashes * 2).Append('"').ToString();
    }
}
