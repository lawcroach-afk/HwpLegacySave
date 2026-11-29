using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CSharp.RuntimeBinder;

namespace HwpSaveHook.Launcher;

public static class HwpxExport
{
    public static Task<string?> ExportAsync(string sourcePath, string destinationPath, ProcessStartInfo worker,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Export(sourcePath, destinationPath, worker, cancellationToken), cancellationToken);

    // GUI와 CLI 모두 자신을 도우미로 실행한다. COM은 도우미의 STA에서만 사용한다.
    public static int RunWorker(string[] args)
    {
        if (args.Length != 3) return 2;
        string response = Path.GetFullPath(args[2]);
        string? directory = Path.GetDirectoryName(response);
        if (Path.GetFileName(response) != "response" || directory is null ||
            !Path.GetFileName(directory).StartsWith("hwpsavehook-export-", StringComparison.Ordinal) ||
            !string.Equals(Path.GetDirectoryName(directory), Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
            return 2;

        string serverRecord = Path.Combine(directory, ServerRecordName);
        // 부모가 강제 종료돼도 COM 호출이 이 도우미를 무기한 살려 두지 않는다.
        // Environment.Exit는 finally의 Quit()을 건너뛰므로 기록한 오토메이션 한글을 먼저 정리한다.
        using var watchdog = new Timer(_ =>
        {
            TerminateRecordedServer(serverRecord);
            Environment.Exit(1);
        }, null, TimeSpan.FromMinutes(2.1), Timeout.InfiniteTimeSpan);
        (string? Version, string Data) result;
        string status;
        try
        {
            result = SaveHookLauncher.StartSingleInstance(SaveHookLauncher.IsHangulRunningInSession,
                () => ReadHwpData(args[1], serverRecord));
            status = "ok";
        }
        catch (HangulAlreadyRunningException error)
        {
            status = "busy";
            result = (null, error.Message);
        }
        catch (Exception error)
        {
            status = "error";
            result = (null, error.Message);
        }

        using var file = new FileStream(response, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(file);
        writer.Write(status);
        writer.Write(result.Version ?? "");
        writer.Write(result.Data);
        return 0;
    }

    internal static void WaitForWorker(Process process, CancellationToken cancellationToken, TimeSpan timeout)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            while (!process.WaitForExit(100))
                deadline.Token.ThrowIfCancellationRequested();
            deadline.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
            process.WaitForExit(2000);
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("한글 내보내기 제한 시간이 지났습니다. 한글의 파일 접근 승인 창에 응답했는지 확인하고 다시 시도하세요. " +
                                  "Hwp.exe가 계속 남아 있으면 작업 관리자에서 종료하세요.");
        }
    }

    internal const string ServerRecordName = "server";

    /// <summary>
    /// 같은 Windows 세션의 Hwp.exe PID와 시작 시각(UTC ticks). 오토메이션 서버는 DCOM이 띄우므로
    /// 도우미의 자식 프로세스가 아니다. COM 생성 전후 목록의 차이로 서버를 식별한다.
    /// </summary>
    internal static Dictionary<int, long> SessionHangulProcesses()
    {
        var result = new Dictionary<int, long>();
        int session;
        using (Process current = Process.GetCurrentProcess()) session = current.SessionId;
        foreach (Process instance in Process.GetProcessesByName("Hwp"))
        {
            using (instance)
            {
                try
                {
                    if (instance.SessionId == session && !instance.HasExited)
                        result[instance.Id] = instance.StartTime.ToUniversalTime().Ticks;
                }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
            }
        }
        return result;
    }

    /// <summary>새로 생긴 프로세스가 정확히 하나일 때만 기록한다. 애매하면 남의 한글을 종료하지 않도록 기록하지 않는다.</summary>
    internal static void RecordServer(string record, IReadOnlyDictionary<int, long> before, IReadOnlyDictionary<int, long> after)
    {
        var created = after.Where(entry => !before.TryGetValue(entry.Key, out long ticks) || ticks != entry.Value).ToList();
        if (created.Count != 1) return;
        try
        {
            File.WriteAllText(record, string.Join("\n",
                created[0].Key.ToString(CultureInfo.InvariantCulture), created[0].Value.ToString(CultureInfo.InvariantCulture)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>기록한 오토메이션 한글이 아직 같은 프로세스(PID·시작 시각 일치)면 종료한다.</summary>
    internal static bool TerminateRecordedServer(string record)
    {
        try
        {
            if (!File.Exists(record)) return false;
            string[] lines = File.ReadAllText(record).Split('\n');
            if (lines.Length < 2 ||
                !int.TryParse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) ||
                !long.TryParse(lines[1], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks))
                return false;
            using Process server = Process.GetProcessById(pid);
            if (server.HasExited || server.StartTime.ToUniversalTime().Ticks != ticks) return false;
            server.Kill();
            server.WaitForExit(5000);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                      or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private static string? Export(string sourcePath, string destinationPath, ProcessStartInfo start,
        CancellationToken cancellationToken)
    {
        string source = Path.GetFullPath(sourcePath);
        string destination = Path.GetFullPath(destinationPath);
        SavedFileCheck input = SavedFileInspector.Inspect(source);
        if (input.Kind != SavedFileKind.HwpxCandidate)
            throw new InvalidDataException(input.Note);
        if (!string.Equals(Path.GetExtension(destination), ".hwp", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("내보낼 파일의 확장자는 .hwp여야 합니다.");
        if (File.Exists(destination))
            throw new IOException("같은 이름의 HWP 파일이 있습니다. 다른 파일 이름을 지정하세요.");

        string directory = Path.GetDirectoryName(destination)!;
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException("내보낼 폴더를 찾을 수 없습니다.");

        string work = Path.Combine(Path.GetTempPath(), $"hwpsavehook-export-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        bool serverClosed = false;
        try
        {
            string response = Path.Combine(work, "response");
#if NETFRAMEWORK
            start.Arguments = "--export-worker " + UpdateInstaller.QuoteArgument(source) + " " + UpdateInstaller.QuoteArgument(response);
#else
            start.ArgumentList.Add("--export-worker");
            start.ArgumentList.Add(source);
            start.ArgumentList.Add(response);
#endif
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            cancellationToken.ThrowIfCancellationRequested();
            using Process process = Process.Start(start)
                ?? throw new InvalidOperationException("한글 내보내기 도우미를 시작하지 못했습니다.");
            WaitForWorker(process, cancellationToken, TimeSpan.FromMinutes(2));
            if (process.ExitCode != 0 || !File.Exists(response))
                throw new InvalidOperationException("한글 내보내기 도우미가 결과 없이 종료됐습니다.");

            using var reader = new BinaryReader(File.OpenRead(response));
            string status = reader.ReadString();
            string version = reader.ReadString();
            string data = reader.ReadString();
            if (status == "busy") throw new HangulAlreadyRunningException(data);
            if (status != "ok") throw new InvalidOperationException(data);
            serverClosed = true; // 도우미가 Quit()으로 정상 종료했다.
            PublishHwp(data, destination, cancellationToken);
            return string.IsNullOrWhiteSpace(version) ? null : version;
        }
        finally
        {
            // 취소·시간 초과·도우미 비정상 종료 뒤에는 화면 없는 오토메이션 한글이 남아 이후 실행을 막을 수 있다.
            if (!serverClosed) TerminateRecordedServer(Path.Combine(work, ServerRecordName));
            try { Directory.Delete(work, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static void PublishHwp(string encoded, string destination, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] data;
        try
        {
            // 일부 한글 빌드는 BSTR 끝에 NUL 문자를 포함한다.
            data = Convert.FromBase64String(encoded.TrimEnd('\0'));
        }
        catch (FormatException error)
        {
            throw new InvalidDataException("한글이 읽을 수 있는 HWP 데이터를 반환하지 않았습니다.", error);
        }

        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".hwp-export-{Guid.NewGuid():N}.tmp");
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
                output.Write(data, 0, data.Length);
            SavedFileCheck result = SavedFileInspector.Inspect(temporary);
            if (result.Kind != SavedFileKind.HwpCandidate)
                throw new InvalidDataException($"한글이 반환한 데이터에서 HWP 5 구조를 확인할 수 없습니다. {result.Note}");

            // 같은 폴더에서 이름을 바꾼다. 변환 도중 같은 이름이 생겨도 덮어쓰지 않는다.
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static (string? Version, string Data) ReadHwpData(string source, string serverRecord)
    {
        object? instance = null;
        string stage = "오토메이션 시작";
        try
        {
            Type? type = Type.GetTypeFromProgID("HWPFrame.HwpObject") ?? Type.GetTypeFromProgID("HWPFrame.HwpObject.2");
            if (type is null)
                throw new InvalidOperationException("Windows에 한글 오토메이션이 등록되어 있는지 확인하세요.");
            Dictionary<int, long> before = SessionHangulProcesses();
            instance = Activator.CreateInstance(type);
            // Open이 승인 창에서 멈출 수 있으므로 서버를 Open 전에 기록한다.
            RecordServer(serverRecord, before, SessionHangulProcesses());
            if (instance is null)
                throw new InvalidOperationException("Windows에 한글 오토메이션이 등록되어 있는지 확인하세요.");

            dynamic hwp = instance;
            string? version = null;
            try
            {
                object? currentVersion = hwp.Version;
                version = Convert.ToString(currentVersion, CultureInfo.InvariantCulture);
                string? normalized = version?.Replace(" ", "").Replace(',', '.');
                if (Version.TryParse(normalized, out Version? parsed)) version = parsed.ToString();
            }
            catch (Exception error) when (error is COMException or RuntimeBinderException) { }

            stage = "HWPX 열기";
            if (hwp.Open(source, "HWPX", "lock:false") is not true)
                throw new InvalidOperationException("한글에서 HWPX 파일을 열지 못했습니다. 파일 접근 승인과 설치된 한글의 HWPX 지원을 확인하세요.");
            stage = "HWP 데이터 가져오기";
            if (hwp.GetTextFile("HWP", "") is not string data || string.IsNullOrWhiteSpace(data))
                throw new InvalidOperationException("설치된 한글에서 HWP 내보내기 데이터를 받지 못했습니다.");

            stage = "문서 닫기";
            hwp.Clear(1); // hwpDiscard
            return (version, data);
        }
        catch (COMException error)
        {
            throw new InvalidOperationException($"{stage} 실패 (0x{error.HResult:X8}). {error.Message}", error);
        }
        catch (RuntimeBinderException error)
        {
            throw new InvalidOperationException($"{stage} 실패. {error.Message}", error);
        }
        finally
        {
            if (instance is not null)
            {
                try { ((dynamic)instance).Quit(); }
                catch (Exception error) when (error is COMException or RuntimeBinderException) { }
                finally { Marshal.FinalReleaseComObject(instance); }
            }
        }
    }
}
