using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security;
using System.Text;
namespace HwpSaveHook.Launcher.Inspection;

/// <summary>저장된 파일의 형식 판정 결과. 후보 수준이며 내용 fidelity는 검증하지 않는다.</summary>
public enum SavedFileKind
{
    /// <summary>HWP·HWPX로 보이지 않거나 읽지 못했다.</summary>
    Unknown,
    /// <summary>CFB의 FileHeader와 DocInfo에서 HWP 5.0 계열 구조를 확인했다.</summary>
    HwpCandidate,
    /// <summary>mimetype·핵심 항목으로 HWPX 후보로 보인다.</summary>
    HwpxCandidate,
}

/// <summary>저장 결과 확인. 후보 수준이며 문서 내용은 검증하지 않는다.</summary>
public sealed record SavedFileCheck(SavedFileKind Kind, string Note);

/// <summary>
/// 사용자가 저장한 파일이 HWP 후보인지 HWPX 후보인지 확인한다.
/// tools/inspect_format.py와 같은 후보 수준 판정이며, HWPX 강제 전환 여부와 같은
/// 흔한 착오를 가리는 용도다. 제품은 저장 이벤트를 볼 수 없으므로 사용자가 고른 파일만 검사한다.
/// </summary>
public static class SavedFileInspector
{
    private static readonly byte[] CfbMagic = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
    private const uint ShareDenyWrite = 0x20;
    internal const uint ShareExclusive = 0x10;

    public static SavedFileCheck Inspect(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return Unknown("파일을 찾을 수 없습니다.");
            if (info.Length < 8) return Unknown("파일이 너무 작아 형식을 알 수 없습니다.");

            byte[] head = new byte[8];
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                int read = 0;
                while (read < 8)
                {
                    int count = stream.Read(head, read, 8 - read);
                    if (count == 0) break;
                    read += count;
                }
                if (read < 8) return Unknown("파일을 끝까지 읽지 못했습니다.");
            }

            if (head.SequenceEqual(CfbMagic))
            {
                return InspectCompoundFile(path);
            }

            bool isZip = (head[2] == 0x03 && head[3] == 0x04) ||
                           (head[2] == 0x05 && head[3] == 0x06) ||
                           (head[2] == 0x07 && head[3] == 0x08);
            if (head[0] == (byte)'P' && head[1] == (byte)'K' && isZip)
            {
                return InspectZip(path);
            }

            return Unknown("HWP·HWPX 형식이 아닙니다.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException
                                      or ArgumentException or NotSupportedException)
        {
            return Unknown($"파일을 읽지 못했습니다. {error.Message}");
        }
    }

    private static SavedFileCheck InspectCompoundFile(string path)
    {
        const int shareViolation = unchecked((int)0x80030020);
        int result = StgOpenStorage(path, IntPtr.Zero, ShareDenyWrite, IntPtr.Zero, 0, out ICompoundStorage? storage);
        if (result == shareViolation)
            return Unknown("문서가 열려 있습니다. 한글에서 문서를 닫은 뒤 형식을 다시 확인하세요.");
        if (result < 0 || storage is null)
            return Unknown("복합 문서 컨테이너를 열 수 없습니다.");

        try
        {
            if (storage.OpenStream("FileHeader", IntPtr.Zero, ShareExclusive, 0, out IStream? header) < 0 ||
                header is null)
                return Unknown("HWP 파일 헤더가 없습니다.");
            try
            {
                var bytes = new byte[256];
                header.Stat(out var stat, 1); // STATFLAG_NONAME
                if (stat.cbSize != bytes.Length)
                    return Unknown("HWP 파일 헤더 길이가 올바르지 않습니다.");
                header.Read(bytes, bytes.Length, IntPtr.Zero);
                if (Encoding.ASCII.GetString(bytes, 0, 32).TrimEnd('\0') != "HWP Document File" || bytes[35] != 5)
                    return Unknown("HWP 5 형식의 서명 또는 버전이 아닙니다.");
            }
            finally
            {
                Marshal.ReleaseComObject(header);
            }

            if (storage.OpenStream("DocInfo", IntPtr.Zero, ShareExclusive, 0, out IStream? docInfo) < 0 ||
                docInfo is null)
                return Unknown("HWP 문서 정보 스트림이 없습니다.");
            try
            {
                docInfo.Stat(out var stat, 1);
                return stat.cbSize > 0
                    ? new SavedFileCheck(SavedFileKind.HwpCandidate,
                        "HWP 5 형식 구조를 확인했습니다. 문서 내용은 한글에서 직접 확인하세요.")
                    : Unknown("HWP 문서 정보 스트림이 비어 있습니다.");
            }
            finally
            {
                Marshal.ReleaseComObject(docInfo);
            }
        }
        catch (COMException error)
        {
            return Unknown($"HWP 파일 구조를 읽을 수 없습니다 (0x{error.HResult:X8}).");
        }
        finally
        {
            Marshal.ReleaseComObject(storage);
        }
    }

    private static SavedFileCheck InspectZip(string path)
    {
        try
        {
            using ZipArchive zip = ZipFile.OpenRead(path);
            List<string> names = zip.Entries.Select(entry => entry.FullName).ToList();
            if (names.Count != new HashSet<string>(names, StringComparer.Ordinal).Count)
            {
                return Unknown("ZIP 항목에 중복이 있어 형식을 확정할 수 없습니다.");
            }

            ZipArchiveEntry? mime = zip.GetEntry("mimetype");
            if (mime is null || mime.Length > 256) return Unknown("HWPX 문서가 아닙니다(서명 파일 없음).");

            string text;
            using (Stream content = mime.Open())
            {
                var buffer = new char[257];
                using var reader = new StreamReader(content, Encoding.ASCII, detectEncodingFromByteOrderMarks: false);
                int read = reader.ReadBlock(buffer, 0, buffer.Length);
                text = new string(buffer, 0, read).Trim();
            }

            bool hasHeader = zip.GetEntry("Contents/header.xml") is not null;
            bool hasSection = names.Any(name => name.StartsWith("Contents/section", StringComparison.Ordinal) &&
                                               name.EndsWith(".xml", StringComparison.Ordinal));
            if (string.Equals(text, "application/hwp+zip", StringComparison.Ordinal) && hasHeader && hasSection)
            {
                return new SavedFileCheck(SavedFileKind.HwpxCandidate,
                    "선택한 파일은 HWPX 후보 형식(ZIP)으로 저장됐습니다. HWP로 저장하려면 한글의 저장 형식을 확인하세요.");
            }
            return Unknown("HWPX 문서가 아닙니다(핵심 항목 없음).");
        }
        catch (InvalidDataException)
        {
            return Unknown("ZIP 형식이 아니거나 손상됐습니다.");
        }
    }

    private static SavedFileCheck Unknown(string note) => new(SavedFileKind.Unknown, note);

    [DllImport("ole32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int StgOpenStorage(string name, IntPtr priority, uint mode, IntPtr exclude, uint reserved,
        [MarshalAs(UnmanagedType.Interface)] out ICompoundStorage? storage);
}

// IStorage의 처음 두 메서드 순서대로 선언한다.
[ComImport, Guid("0000000B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICompoundStorage
{
    [PreserveSig]
    int CreateStream([MarshalAs(UnmanagedType.LPWStr)] string name, uint mode, uint reserved1, uint reserved2,
        [MarshalAs(UnmanagedType.Interface)] out IStream stream);

    [PreserveSig]
    int OpenStream([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr reserved1, uint mode, uint reserved2,
        [MarshalAs(UnmanagedType.Interface)] out IStream? stream);
}
