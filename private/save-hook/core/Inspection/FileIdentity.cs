using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
namespace HwpSaveHook.Launcher.Inspection;

/// <summary>
/// 경로 문자열이 달라도(8.3 짧은 이름, SUBST 드라이브, 정션) 같은 파일인지 확인한다.
/// 읽을 수 없으면 false(같다고 단정하지 않는다).
/// </summary>
internal static class FileIdentity
{
    public static bool SameFile(string? left, string? right)
    {
        if (left is null || right is null) return false;
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase)) return true;
        (uint Volume, ulong Index)? a = Identify(left), b = Identify(right);
        return a is not null && a == b;
    }

    /// <summary>같은 파일이거나 내용(SHA-256)이 같으면 true. 같은 빌드의 다른 런처 사본을 같은 것으로 본다.</summary>
    public static bool SameFileOrContents(string? left, string? right)
    {
        if (SameFile(left, right)) return true;
        if (left is null || right is null) return false;
        try
        {
            using FileStream a = new(left, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using FileStream b = new(right, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (a.Length != b.Length) return false;
            using SHA256 hash = SHA256.Create();
            return hash.ComputeHash(a).SequenceEqual(hash.ComputeHash(b));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException
                                      or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static (uint Volume, ulong Index)? Identify(string path)
    {
        try
        {
            // 0: 접근 권한 없이 속성만 읽는다. 다른 프로세스가 실행 중인 파일도 열 수 있다.
            using SafeFileHandle handle = CreateFile(path, 0, 0x7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out FileInformation info)) return null;
            return (info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow);
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
}
