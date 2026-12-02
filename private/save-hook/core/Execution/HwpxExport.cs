using System;
using System.IO;
using System.Diagnostics;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CSharp.RuntimeBinder;
using HwpSaveHook.Launcher.Inspection;
using HwpSaveHook.Launcher.Platform;
using HwpSaveHook.Launcher.Update;

namespace HwpSaveHook.Launcher.Execution;

public sealed record HwpxExportResult(string? Version, string? CleanupWarning);

public sealed class HwpxExportCanceledException(string message, CancellationToken token)
    : OperationCanceledException(message, token);

public static class HwpxExport
{
    internal const string CleanupNotice = "내보내기용 한글의 종료 여부를 확인하지 못했습니다. 한글이 남아 있으면 열린 문서를 확인하고 직접 닫아 주세요.";
    private const string LeaseName = "lease";
    private const string DestinationName = "destination";
    private const string PublishGateName = "publish-gate";
    private const string PublishUncertain = "출력 파일 이름을 확정하던 중 중단되었습니다. 다시 시도하기 전에 대상 파일을 확인하세요.";
    private static string WorkRoot => Path.Combine(SaveHookSettings.DefaultSettingsDirectory, "exports");

    public static Task<HwpxExportResult> ExportAsync(string sourcePath, string destinationPath, ProcessStartInfo worker,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Export(sourcePath, destinationPath, worker, cancellationToken), cancellationToken);

    // GUI와 CLI 모두 자신을 도우미로 실행한다. COM은 도우미의 STA에서만 사용한다.
    public static int RunWorker(string[] args)
    {
        try { return RunWorkerCore(args); }
        catch (Exception error) when (IsCleanupFailure(error)) { return 2; }
    }

    private static int RunWorkerCore(string[] args)
    {
        if (args.Length != 4) return 2;
        string response = Path.GetFullPath(args[2]);
        string? directory = Path.GetDirectoryName(response);
        if (Path.GetFileName(response) != "response" || directory is null ||
            !Guid.TryParseExact(Path.GetFileName(directory), "N", out Guid job) ||
            !string.Equals(Path.GetDirectoryName(directory), WorkRoot, StringComparison.OrdinalIgnoreCase) ||
            IsReparsePoint(WorkRoot) || IsReparsePoint(directory) || IsReparsePoint(Path.Combine(directory, LeaseName)))
            return 2;

        using var lease = OpenWorkLease(directory);
        // 부모가 강제 종료돼도 COM 호출이 이 도우미를 무기한 살려 두지 않는다.
        using var watchdog = new Timer(_ => Environment.Exit(1), null, TimeSpan.FromMinutes(2.1), Timeout.InfiniteTimeSpan);
        string? version = null;
        string? message = null;
        string status;
        bool automationMayRemain = false;
        try
        {
            string source = args[1];
            string destination = args[3];
            ValidatePaths(source, destination);
            var result = SaveHookLauncher.StartSingleInstance(SaveHookLauncher.IsHangulRunningInSession, () =>
            {
                automationMayRemain = true;
                return ReadHwpData(source);
            });
            automationMayRemain = false;
            version = result.Value.Version;
            message = result.CleanupWarning;
            string document = Path.Combine(directory, "document");
            using (var payload = new FileStream(document, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                DecodeHwp(result.Value.Data, payload);
            File.WriteAllText(Path.Combine(directory, DestinationName), Path.GetDirectoryName(destination)!);
            using (var payload = File.OpenRead(document))
                PublishHwp(payload, destination, job: job, beforeMove: () =>
                {
                    if (!TryClaimPublishGate(directory)) throw new OperationCanceledException();
                });
            status = "ok";
        }
        catch (HangulAlreadyRunningException error)
        {
            status = "busy";
            message = error.Message;
        }
        catch (OperationCanceledException)
        {
            // The parent already claimed cancellation. Leave its cancellation or timeout
            // result intact instead of replacing it with a worker error response.
            return 1;
        }
        catch (InvalidDataException error)
        {
            status = "invalid-data";
            message = message is null ? error.Message : $"{error.Message} {message}";
        }
        catch (Exception error)
        {
            status = "error";
            string? cleanup = automationMayRemain ? CleanupNotice : message;
            message = cleanup is null ? error.Message : $"{error.Message} {cleanup}";
        }

        string pending = response + ".tmp";
        using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new BinaryWriter(file))
        {
            writer.Write(status);
            writer.Write(version ?? "");
            writer.Write(message ?? "");
        }
        File.Move(pending, response);
        return 0;
    }

    internal static void WaitForWorker(Process process, CancellationToken cancellationToken, TimeSpan timeout,
        Action? beforeStop = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            while (!process.WaitForExit(100))
                deadline.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            beforeStop?.Invoke();
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
            process.WaitForExit(2000);
            if (cancellationToken.IsCancellationRequested)
                throw new HwpxExportCanceledException($"내보내기를 취소했습니다. {CleanupNotice}", cancellationToken);
            throw new IOException("한글 내보내기 제한 시간이 지났습니다. 한글의 파일 접근 승인 창에 응답했는지 확인하고 다시 시도하세요. " +
                                  CleanupNotice);
        }
    }

    private static void ValidatePaths(string source, string destination)
    {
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
    }

    private static HwpxExportResult Export(string sourcePath, string destinationPath, ProcessStartInfo start,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string source = Path.GetFullPath(sourcePath);
        string destination = Path.GetFullPath(destinationPath);
        if (!string.Equals(Path.GetExtension(destination), ".hwp", StringComparison.OrdinalIgnoreCase) ||
            Path.GetDirectoryName(destination) is null)
            throw new ArgumentException("내보낼 파일의 확장자는 .hwp여야 합니다.");

        Guid job = Guid.NewGuid();
        string work = Path.Combine(WorkRoot, job.ToString("N"));
        Directory.CreateDirectory(work);
        bool cleanLocalWork = true;
        try
        {
            using (File.Create(Path.Combine(work, LeaseName))) { }
            using var lease = OpenWorkLease(work);
            string response = Path.Combine(work, "response");
#if NETFRAMEWORK
            start.Arguments = "--export-worker " + UpdateInstaller.QuoteArgument(source) + " " +
                UpdateInstaller.QuoteArgument(response) + " " + UpdateInstaller.QuoteArgument(destination);
#else
            start.ArgumentList.Add("--export-worker");
            start.ArgumentList.Add(source);
            start.ArgumentList.Add(response);
            start.ArgumentList.Add(destination);
#endif
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            cancellationToken.ThrowIfCancellationRequested();
            using Process process = Process.Start(start)
                ?? throw new InvalidOperationException("한글 내보내기 도우미를 시작하지 못했습니다.");
            cleanLocalWork = false;
            bool mayHavePublished = false;
            try
            {
                WaitForWorker(process, cancellationToken, TimeSpan.FromMinutes(2), () =>
                {
                    try { mayHavePublished = !TryClaimPublishGate(work); }
                    catch (Exception error) when (IsCleanupFailure(error)) { mayHavePublished = true; }
                });
            }
            catch (Exception error) when (error is HwpxExportCanceledException or IOException)
            {
                if (!File.Exists(response))
                {
                    if (!mayHavePublished) throw;
                    if (error is HwpxExportCanceledException)
                        throw new HwpxExportCanceledException($"{PublishUncertain} {CleanupNotice}", cancellationToken);
                    throw new IOException($"{error.Message} {PublishUncertain}", error);
                }
                // The complete local response wins if it was committed before the worker stopped.
            }
            if (!File.Exists(response))
            {
                string notice = File.Exists(Path.Combine(work, PublishGateName)) ? $" {PublishUncertain}" : "";
                throw new InvalidOperationException($"한글 내보내기 도우미가 결과 없이 종료됐습니다. {CleanupNotice}{notice}");
            }

            using var reader = new BinaryReader(File.OpenRead(response));
            string status = reader.ReadString();
            string version = reader.ReadString();
            string message = reader.ReadString();
            cleanLocalWork = status == "ok" || !File.Exists(Path.Combine(work, DestinationName));
            if (status == "busy") throw new HangulAlreadyRunningException(message);
            if (status == "invalid-data") throw new InvalidDataException(message);
            if (status != "ok") throw new InvalidOperationException(message);
            return new HwpxExportResult(string.IsNullOrWhiteSpace(version) ? null : version,
                string.IsNullOrEmpty(message) ? null : message);
        }
        finally
        {
            // On cancellation the worker may have left temporary output on a blocked share.
            // The abandoned-job sweep retries it outside this request.
            if (cleanLocalWork)
            {
                try { CleanupWork(work, job, cleanupOutput: false); }
                catch (Exception error) when (IsCleanupFailure(error)) { }
            }
        }
    }

    internal static bool TryClaimPublishGate(string work)
    {
        try
        {
            using var gate = new FileStream(Path.Combine(work, PublishGateName), FileMode.CreateNew, FileAccess.Write);
            return true;
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 80 or 183)
        {
            return false;
        }
    }

    private static FileStream OpenWorkLease(string work) =>
        new FileStream(Path.Combine(work, LeaseName), FileMode.Open, FileAccess.Read, FileShare.Read);

    private static string TemporaryOutput(string directory, Guid job) =>
        Path.Combine(directory, $".hwp-export-{job:N}.tmp");

    public static void CleanupAbandonedExports() => CleanupAbandonedExports(WorkRoot, DateTime.UtcNow);

    internal static void CleanupAbandonedExports(string root, DateTime utcNow)
    {
        try
        {
            if (!Directory.Exists(root) || IsReparsePoint(root)) return;
            foreach (string work in Directory.EnumerateDirectories(root))
            {
                if (!Guid.TryParseExact(Path.GetFileName(work), "N", out Guid job)) continue;
                try
                {
                    if (IsReparsePoint(work) || Directory.GetCreationTimeUtc(work) > utcNow.AddDays(-1)) continue;
                    CleanupWork(work, job);
                }
                catch (Exception error) when (IsCleanupFailure(error)) { }
            }
        }
        catch (Exception error) when (IsCleanupFailure(error)) { }
    }

    private static void CleanupWork(string work, Guid job, bool cleanupOutput = true)
    {
        if (IsReparsePoint(work)) return;
        string leasePath = Path.Combine(work, LeaseName);
        if (File.Exists(leasePath))
        {
            if (IsReparsePoint(leasePath)) return;
            using var lease = new FileStream(leasePath, FileMode.Open, FileAccess.Read, FileShare.Delete);
            string marker = Path.Combine(work, DestinationName);
            if (cleanupOutput && File.Exists(marker) && !IsReparsePoint(marker))
            {
                string directory = File.ReadAllText(marker);
                if (IsCanonicalDirectory(directory))
                    DeleteTemporaryOutput(TemporaryOutput(directory, job));
            }
            File.Delete(Path.Combine(work, "document"));
            File.Delete(Path.Combine(work, "response"));
            File.Delete(Path.Combine(work, "response.tmp"));
            File.Delete(Path.Combine(work, PublishGateName));
            File.Delete(marker);
            File.Delete(leasePath);
        }
        // The parent can stop after creating the directory, before opening its lease.
        Directory.Delete(work);
    }

    private static bool IsCanonicalDirectory(string path) =>
        !string.IsNullOrEmpty(path) && string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase);

    private static void DeleteTemporaryOutput(string path)
    {
        try { if (!IsReparsePoint(path)) File.Delete(path); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
    }

    private static bool IsReparsePoint(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool IsCleanupFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;

    internal static void DecodeHwp(string encoded, Stream output)
    {
        try
        {
            // 일부 한글 빌드는 BSTR 끝에 NUL 문자를 포함한다.
            int length = encoded.Length;
            while (length > 0 && encoded[length - 1] == '\0') length--;
            var buffer = new char[16 * 1024];
            int count = 0;
            bool padded = false;
            for (int offset = 0; offset < length; offset++)
            {
                char character = encoded[offset];
                if (character is ' ' or '\t' or '\r' or '\n') continue;
                if (padded && character != '=') throw new FormatException();
                padded |= character == '=';
                buffer[count++] = character;
                if (count == buffer.Length)
                {
                    byte[] block = Convert.FromBase64CharArray(buffer, 0, count);
                    output.Write(block, 0, block.Length);
                    count = 0;
                }
            }
            byte[] tail = Convert.FromBase64CharArray(buffer, 0, count);
            output.Write(tail, 0, tail.Length);
        }
        catch (FormatException error)
        {
            throw new InvalidDataException("한글이 읽을 수 있는 HWP 데이터를 반환하지 않았습니다.", error);
        }
    }

    internal static void PublishHwp(Stream payload, string destination, CancellationToken cancellationToken = default,
        Guid? job = null, Action? beforeMove = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string temporary = TemporaryOutput(Path.GetDirectoryName(destination)!, job ?? Guid.NewGuid());
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        bool moved = false;
        try
        {
            using (output)
            {
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = payload.Read(buffer, 0, buffer.Length)) != 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            SavedFileCheck result = SavedFileInspector.Inspect(temporary);
            if (result.Kind != SavedFileKind.HwpCandidate)
                throw new InvalidDataException($"한글이 반환한 데이터에서 HWP 5 구조를 확인할 수 없습니다. {result.Note}");

            // 같은 폴더에서 이름을 바꾼다. 변환 도중 같은 이름이 생겨도 덮어쓰지 않는다.
            cancellationToken.ThrowIfCancellationRequested();
            beforeMove?.Invoke();
            File.Move(temporary, destination);
            moved = true;
        }
        finally
        {
            if (!moved)
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    internal static (T Value, string? CleanupWarning) WithAutomationCleanup<T>(
        Func<T> convert, Action quit, Action release)
    {
        T result;
        string? warning = null;
        try { result = convert(); }
        finally
        {
            try { quit(); }
            catch (Exception error) when (error is COMException or RuntimeBinderException)
            {
                warning = CleanupNotice;
            }
            finally { release(); }
        }
        return (result, warning);
    }

    private static ((string? Version, string Data) Value, string? CleanupWarning) ReadHwpData(string source)
    {
        Type? type = Type.GetTypeFromProgID("HWPFrame.HwpObject") ?? Type.GetTypeFromProgID("HWPFrame.HwpObject.2");
        object instance = (type is null ? null : Activator.CreateInstance(type))
            ?? throw new InvalidOperationException("Windows에 한글 오토메이션이 등록되어 있는지 확인하세요.");
        return WithAutomationCleanup(
            () => ReadDocument(instance, source),
            () => { ((dynamic)instance).Quit(); },
            () => Marshal.FinalReleaseComObject(instance));
    }

    private static (string? Version, string Data) ReadDocument(object instance, string source)
    {
        string stage = "오토메이션 시작";
        try
        {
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
    }
}
