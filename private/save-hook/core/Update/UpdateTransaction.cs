using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using HwpSaveHook.Launcher.Execution;

namespace HwpSaveHook.Launcher.Update;

internal static class UpdateTransaction
{
    private const string WorkName = ".hwpsavehook-update";
    private const string OwnerName = "HwpSaveHook.update";
    private const string JournalName = "journal";
    private const string CommitName = "committed";
    private const string RollbackName = "restored";
    private const string IncomingLauncherHashName = "incoming-launcher.sha256";
    private const string RetiredPrefix = WorkName + "-retired-";

    internal static FileStream Acquire(string directory) =>
        OpenExclusive(Path.Combine(directory, WorkName + ".lock"), TimeSpan.FromSeconds(10));

    internal static FileStream OpenExclusive(string path, TimeSpan timeout)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when ((error.HResult & 0xffff) == 32 && elapsed.Elapsed < timeout)
            {
                Thread.Sleep(100);
            }
        }
    }

    internal static bool HasPendingRecovery(string directory)
    {
        string work = Path.Combine(directory, WorkName);
        return File.Exists(Path.Combine(work, JournalName)) && !HasFinished(work);
    }

    private static bool HasFinished(string work) =>
        File.Exists(Path.Combine(work, CommitName)) || File.Exists(Path.Combine(work, RollbackName));

    internal static T UseRuntimeFiles<T>(string directory, Func<T> action)
    {
        // Both runtime and update paths take the installation lock before the session mutex.
        using FileStream? installLock = AcquireRuntimeLock(directory);
        if (HasPendingRecovery(directory))
            throw new InvalidOperationException("중단된 업데이트를 복구해야 합니다. 이 런처를 닫고 다시 실행한 뒤 문서를 여세요.");
        return action();
    }

    private static FileStream? AcquireRuntimeLock(string directory)
    {
        // 런타임 실행끼리는 공유 읽기 잠금(FileShare.Read)을 함께 잡아 다중 문서 동시 열기 시
        // 서로 막지 않으면서, 업데이트·복구의 배타 잠금(FileShare.None)과는 상호 배제를 유지한다.
        string path = Path.Combine(directory, WorkName + ".lock");
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan timeout = TimeSpan.FromSeconds(5);
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (FileNotFoundException)
            {
                try
                {
                    using (new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite)) { }
                }
                catch (UnauthorizedAccessException)
                {
                    // 읽기 전용 설치 폴더(Program Files 등)에서 잠금 파일이 아직 없으면 그대로 실행한다.
                    return null;
                }
                catch (IOException error) when ((error.HResult & 0xffff) == 32 && elapsed.Elapsed < timeout)
                {
                    Thread.Sleep(100);
                }
            }
            catch (IOException error) when ((error.HResult & 0xffff) == 32)
            {
                if (elapsed.Elapsed >= timeout)
                    throw new IOException("업데이트가 진행 중이어서 지금 한글을 시작할 수 없습니다. 잠시 후 다시 시도하세요.", error);
                Thread.Sleep(100);
            }
        }
    }

    internal static UpdateResult Replace(string target, string version, Func<string, bool> smoke, Action<string> prepare)
    {
        string work = Path.Combine(target, WorkName);
        try
        {
            if (Directory.Exists(work)) throw new IOException("이전 업데이트 작업 폴더를 확인하세요.");
            Directory.CreateDirectory(work);
            WriteDurable(Path.Combine(work, OwnerName), "1");
            string incoming = Path.Combine(work, "incoming");
            prepare(incoming);
            string[] entries = Directory.GetFiles(incoming, "*", SearchOption.AllDirectories)
                .Select(file => file.Substring(incoming.Length + 1))
                .OrderBy(file => string.Equals(file, UpdateInstaller.RequiredFiles[0], StringComparison.OrdinalIgnoreCase))
                .ToArray();
            foreach (string relative in entries)
            {
                string destination = Resolve(target, relative);
                if (File.Exists(destination))
                    CopyDurable(destination, Path.Combine(work, "backup", relative));
            }

            string launcher = Path.Combine(incoming, UpdateInstaller.RequiredFiles[0]);
            if (File.Exists(launcher))
            {
                string hash = SaveHookLauncher.TryHashFile(launcher) ??
                    throw new IOException("업데이트 런처 파일을 읽을 수 없습니다.");
                WriteDurable(Path.Combine(work, IncomingLauncherHashName), hash);
            }
            WriteDurable(Path.Combine(work, JournalName + ".tmp"), string.Join("\n", entries));
            Move(Path.Combine(work, JournalName + ".tmp"), Path.Combine(work, JournalName), replace: false);
            foreach (string relative in entries)
            {
                string destination = Resolve(target, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                Move(Path.Combine(incoming, relative), destination,
                    replace: File.Exists(Path.Combine(work, "backup", relative)));
            }

            if (!smoke(Path.Combine(target, UpdateInstaller.RequiredFiles[0])))
                throw new InvalidOperationException("새 버전의 시작 검사에 실패했습니다.");

            WriteDurable(Path.Combine(work, CommitName + ".tmp"), "1");
            Move(Path.Combine(work, CommitName + ".tmp"), Path.Combine(work, CommitName), replace: false);
            // 커밋 뒤에는 새 버전이 확정됐다. 백신 등이 작업 폴더를 잠시 잡아 정리가 실패해도 결과를 바꾸지 않는다.
            // 남은 폴더는 커밋 표식이 있어 롤백되지 않고, 다음 Recover(시작·다음 업데이트)가 정리한다.
            try { Retire(work); }
            catch (Exception error) when (IsFileFailure(error)) { }
            return new UpdateResult("applied", version, null);
        }
        catch (Exception error) when (IsFileFailure(error) || error is InvalidOperationException or System.Xml.XmlException)
        {
            try
            {
                Recover(target);
                return new UpdateResult("rolled-back", version, $"이전 설치를 유지했습니다. {error.Message}");
            }
            catch (Exception recovery) when (IsFileFailure(recovery))
            {
                return new UpdateResult("recovery-required", version,
                    $"업데이트 실패. {error.Message}\n자동 복구 실패. {recovery.Message}\n복구 작업 폴더 {work}");
            }
        }
    }

    // 호출자가 설치 폴더 잠금을 보유한다. 백업은 롤백 도중 중단돼도 다음 시도에 그대로 남긴다.
    internal static bool Recover(string target)
    {
        string work = Path.Combine(target, WorkName);
        if (!Directory.Exists(work)) return false;
        RejectReparsePoint(work);
        if (!File.Exists(Path.Combine(work, OwnerName)))
        {
            if (Directory.EnumerateFileSystemEntries(work).Any())
                throw new IOException($"업데이트 작업 폴더의 소유 표식을 찾을 수 없습니다. {work}");
            Directory.Delete(work);
            return false;
        }

        string journal = Path.Combine(work, JournalName);
        bool rollback = File.Exists(journal) && !HasFinished(work);
        if (rollback)
        {
            // A legacy split launcher still needs a newly installed Core DLL until its EXE
            // has been restored. Keep the DLL available if restoring the EXE fails or stops.
            foreach (string relative in File.ReadAllLines(journal).Reverse().OrderBy(file =>
                string.Equals(file, UpdateInstaller.RequiredFiles[0], StringComparison.OrdinalIgnoreCase) ? 1 :
                string.Equals(file, "HwpSaveHook.Core.dll", StringComparison.OrdinalIgnoreCase) &&
                !File.Exists(Path.Combine(work, "backup", "HwpSaveHook.Core.dll")) ? 2 : 0))
            {
                string destination = Resolve(target, relative);
                if (File.Exists(Path.Combine(work, "incoming", relative))) continue;
                string backup = Path.Combine(work, "backup", relative);
                if (File.Exists(backup))
                {
                    string restore = Path.Combine(work, "restore.tmp");
                    File.Delete(restore);
                    CopyDurable(backup, restore);
                    Move(restore, destination, replace: true);
                }
                else
                {
                    File.Delete(destination);
                }
            }
            string marker = Path.Combine(work, RollbackName);
            string temporary = marker + ".tmp";
            File.Delete(temporary);
            WriteDurable(temporary, "1");
            Move(temporary, marker, replace: false);
            try { Retire(work); }
            catch (Exception error) when (IsFileFailure(error)) { }
            return true;
        }
        Retire(work);
        return false;
    }

    private static string Resolve(string target, string relative)
    {
        string[] parts = relative.Split(Path.DirectorySeparatorChar);
        if (parts.Any(part => part.Length == 0 || part is "." or ".." ||
                              part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal) ||
                              part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
            parts[0].StartsWith(WorkName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("업데이트 파일 경로가 올바르지 않습니다.");

        string path = target;
        foreach (string part in parts)
        {
            path = Path.Combine(path, part);
            RejectReparsePoint(path);
        }
        return path;
    }

    private static void RejectReparsePoint(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"업데이트 경로에 링크가 포함되어 있습니다. {path}");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static void Retire(string work)
    {
        // 커밋/롤백 기록을 유지한 채 먼저 이름을 바꾼다. 부분 삭제가 작업의 상태를 바꾸지 않는다.
        string retired = Path.Combine(Path.GetDirectoryName(work)!, RetiredPrefix + Guid.NewGuid().ToString("N"));
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(work, retired);
                break;
            }
            catch (Exception error) when (attempt < 4 && error is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100 * (attempt + 1));
            }
        }
        try { Directory.Delete(retired, recursive: true); }
        catch (Exception error) when (IsFileFailure(error)) { }
    }

    /// <summary>커밋을 마쳤지만 정리되지 못한 작업 폴더가 있으면 지운다. 롤백이 필요한 작업은 건드리지 않는다.</summary>
    internal static void CleanupCommitted(string directory)
    {
        string work = Path.Combine(directory, WorkName);
        try
        {
            string[] retired = Directory.GetDirectories(directory, RetiredPrefix + "*", SearchOption.TopDirectoryOnly);
            if (retired.Length == 0 && !HasFinished(work)) return;
            // 시작을 늦추지 않도록 잠금은 잠깐만 기다린다. 업데이트가 진행 중이면 다음 기회에 정리한다.
            using FileStream installLock = OpenExclusive(Path.Combine(directory, WorkName + ".lock"), TimeSpan.FromMilliseconds(300));
            if (HasFinished(work)) Recover(directory);
            foreach (string folder in retired)
            {
                string suffix = Path.GetFileName(folder).Substring(RetiredPrefix.Length);
                if (!Guid.TryParseExact(suffix, "N", out _)) continue;
                try
                {
                    RejectReparsePoint(folder);
                    Directory.Delete(folder, recursive: true);
                }
                catch (Exception error) when (IsFileFailure(error)) { }
            }
        }
        catch (Exception error) when (IsFileFailure(error)) { }
    }

    internal static string WorkPath(string directory) => Path.Combine(directory, WorkName);

    // Called under the install lock. The journal can still be pending after its EXE was restored.
    internal static bool MatchesRecoveryLauncher(string directory, string helper)
    {
        string name = UpdateInstaller.RequiredFiles[0];
        string? helperHash = SaveHookLauncher.TryHashFile(helper);
        string? installedHash = SaveHookLauncher.TryHashFile(Path.Combine(directory, name));
        if (helperHash is null || installedHash is null) return false;
        if (helperHash == installedHash) return true;

        string work = WorkPath(directory);
        RejectReparsePoint(work);
        string recorded = Resolve(work, IncomingLauncherHashName);
        return File.Exists(recorded) && helperHash == File.ReadAllText(recorded) &&
            installedHash == SaveHookLauncher.TryHashFile(Resolve(work, Path.Combine("backup", name)));
    }

    internal static void CopyPayload(string source, string destination)
    {
        source = UpdateInstaller.NormalizeDirectory(source);
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            CopyDurable(file, Path.Combine(destination, file.Substring(source.Length + 1)));
    }

    private static void CopyDurable(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var input = File.OpenRead(source);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
        output.Flush(flushToDisk: true);
    }

    private static void WriteDurable(string path, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(bytes, 0, bytes.Length);
        output.Flush(flushToDisk: true);
    }

    private static void Move(string source, string destination, bool replace)
    {
        const int WriteThrough = 0x08;
        const int ReplaceExisting = 0x01;
        if (!MoveFileEx(source, destination, WriteThrough | (replace ? ReplaceExisting : 0)))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static bool IsFileFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or Win32Exception or SecurityException or InvalidDataException;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existingFile, string newFile, int flags);
}
