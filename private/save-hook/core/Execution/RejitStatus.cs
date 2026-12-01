using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
namespace HwpSaveHook.Launcher.Execution;

public enum RejitStatus
{
    NotObserved,
    RequestAccepted,
    Applied,
    Failed,
    ProcessExited
}

public static class RejitLog
{
    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HwpSaveHook", "logs");

    /// <summary>보관 기간. 이보다 오래된 실행 로그는 새 로그를 만들 때 지운다.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(14);

    /// <summary>보관 개수 상한. 더블클릭할 때마다 로그가 생기므로 오래 쓰면 폴더가 계속 커진다.</summary>
    public const int MaxFiles = 200;

    public static string NewPath()
    {
        string folder = Folder;
        Directory.CreateDirectory(folder);
        Prune(folder, Retention, MaxFiles, DateTime.UtcNow, RunningHangulStarts());
        return Path.Combine(folder, $"hwp-{Guid.NewGuid():N}.log");
    }

    /// <summary>
    /// 오래된 실행 로그를 지운다. 아직 실행 중인 한글(PID와 시작 시각이 일치)이 쓴 로그는 보존한다.
    /// 프로파일러는 줄마다 파일을 열고 닫으므로 삭제 실패로는 실행 중인 로그를 가릴 수 없다.
    /// </summary>
    internal static int Prune(string folder, TimeSpan retention, int maxFiles, DateTime utcNow,
        IReadOnlyDictionary<int, DateTime>? running = null)
    {
        int deleted = 0;
        try
        {
            var files = new List<FileInfo>(new DirectoryInfo(folder).GetFiles("hwp-*.log"));
            files.Sort((left, right) => right.LastWriteTimeUtc.CompareTo(left.LastWriteTimeUtc));
            for (int index = 0; index < files.Count; index++)
            {
                FileInfo file = files[index];
                if (index < maxFiles && utcNow - file.LastWriteTimeUtc < retention) continue;
                if (running is { Count: > 0 } && BelongsToRunningProcess(file.FullName, running)) continue;
                try
                {
                    file.Delete();
                    deleted++;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return deleted;
    }

    /// <summary>문서를 기존 창으로 넘기고 끝난 실행의 로그. 상태 판정에 다시 쓰이지 않으므로 바로 지운다.</summary>
    public static void TryDelete(string? log)
    {
        if (log is null) return;
        try { File.Delete(log); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    /// <summary>같은 Windows 세션에서 실행 중인 Hwp.exe의 PID와 시작 시각(현지 시각).</summary>
    internal static IReadOnlyDictionary<int, DateTime> RunningHangulStarts()
    {
        var result = new Dictionary<int, DateTime>();
        int session;
        using (Process current = Process.GetCurrentProcess()) session = current.SessionId;
        Process[] instances;
        try { instances = Process.GetProcessesByName("Hwp"); }
        catch (InvalidOperationException) { return result; }
        foreach (Process instance in instances)
        {
            using (instance)
            {
                try
                {
                    if (instance.SessionId != session || instance.HasExited) continue;
                    result[instance.Id] = instance.StartTime;
                }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception)
                {
                    // 시작 시각을 읽을 수 없으면 그 PID의 로그는 모두 보존한다.
                    result[instance.Id] = DateTime.MinValue;
                }
            }
        }
        return result;
    }

    internal static bool BelongsToRunningProcess(string path, IReadOnlyDictionary<int, DateTime> running)
    {
        try
        {
            foreach (string line in ReadLines(path))
            {
                int open = line.IndexOf(" [pid ", StringComparison.Ordinal);
                if (open < 0) continue;
                int close = line.IndexOf(']', open);
                if (close < 0 ||
                    !int.TryParse(line.Substring(open + 6, close - open - 6), NumberStyles.None, CultureInfo.InvariantCulture, out int pid) ||
                    !running.TryGetValue(pid, out DateTime start)) continue;
                if (start == DateTime.MinValue) return true;
                if (line.Length > 23 && DateTime.TryParseExact(line.Substring(0, 23), "yyyy-MM-dd HH:mm:ss.fff",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime written) &&
                    written >= start.AddMilliseconds(-1))
                    return true;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
        return false;
    }

    /// <summary>
    /// 프로파일러가 쓰는 중에도 읽을 수 있게 쓰기 공유를 허용해 연다.
    /// FileShare.Read만 허용하면 그 순간 프로파일러의 추가 쓰기가 실패해 로그 줄이 사라진다.
    /// </summary>
    internal static List<string> ReadLines(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var lines = new List<string>();
        string? line;
        while ((line = reader.ReadLine()) is not null) lines.Add(line);
        return lines;
    }

    internal static RejitStatus ReadStatus(IEnumerable<string> lines, int processId,
        int targetToken = SaveHookLauncher.DefaultTargetToken)
    {
        string token = targetToken.ToString("X8", CultureInfo.InvariantCulture);
        string marker = $" [pid {processId.ToString(CultureInfo.InvariantCulture)}] ReJITState: token=0x{token} state=";
        var status = RejitStatus.NotObserved;
        bool installed = false;
        foreach (string line in lines)
        {
            int offset = line.IndexOf(marker, StringComparison.Ordinal);
            if (offset < 0) continue;

            switch (line.Substring(offset + marker.Length))
            {
                case "failed":
                    return RejitStatus.Failed;
                case "request-accepted" when status == RejitStatus.NotObserved:
                    status = RejitStatus.RequestAccepted;
                    break;
                case "il-installed":
                    installed = true;
                    break;
                case "compiled" when installed:
                    status = RejitStatus.Applied;
                    break;
            }
        }
        return status;
    }

    internal static RejitStatus ReadRunning(Process process, int token)
    {
        try
        {
            DateTime start = process.StartTime;
            return ReadRunning(Folder, process.Id, token, start);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                      InvalidOperationException or Win32Exception or System.Security.SecurityException) { }
        return RejitStatus.NotObserved;
    }

    internal static RejitStatus ReadRunning(string folder, int pid, int token, DateTime start)
    {
        var files = new DirectoryInfo(folder).EnumerateFiles("hwp-*.log")
            .Where(file => file.LastWriteTime >= start.AddSeconds(-1))
            .OrderByDescending(file => file.LastWriteTime);
        foreach (FileInfo file in files)
        {
            try
            {
                RejitStatus status = ReadStatusForStart(ReadLines(file.FullName), pid, token, start);
                if (status != RejitStatus.NotObserved) return status;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return RejitStatus.NotObserved;
    }

    internal static RejitStatus ReadStatusForStart(IEnumerable<string> lines, int pid, int token, DateTime start) =>
        ReadStatus(lines.Where(line => line.Length > 23 &&
            DateTime.TryParseExact(line.Substring(0, 23), "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out DateTime written) && written >= start.AddMilliseconds(-1)), pid, token);

    public static async Task<RejitStatus> WaitAsync(Process process, string log, bool waitForCompilation,
        TimeSpan? timeout, CancellationToken cancellationToken = default,
        int targetToken = SaveHookLauncher.DefaultTargetToken)
    {
        var elapsed = Stopwatch.StartNew();
        int processId = process.Id;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited) return RejitStatus.ProcessExited;
            RejitStatus status = await Task.Run(() =>
            {
                try { return ReadStatus(ReadLines(log), processId, targetToken); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return RejitStatus.NotObserved; }
            }, cancellationToken).ConfigureAwait(false);

            if (process.HasExited) return RejitStatus.ProcessExited;
            if (status is RejitStatus.Applied or RejitStatus.Failed) return status;
            if (!waitForCompilation && status == RejitStatus.RequestAccepted) return status;
            if (timeout is TimeSpan limit && elapsed.Elapsed >= limit) return status;
            await Task.Delay(waitForCompilation ? 500 : 150, cancellationToken).ConfigureAwait(false);
        }
    }
}
