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

internal sealed class ObservedPayload(byte[] bytes, Action firstRead) : MemoryStream(bytes)
{
    public override int Read(byte[] buffer, int offset, int count)
    {
        if (Position == 0) firstRead();
        return base.Read(buffer, offset, count);
    }
}

internal static class CompoundFileFixture
{
    internal static void Create(string path, byte[] header, byte[]? docInfo)
    {
        const uint createReadWrite = 0x1002;
        Marshal.ThrowExceptionForHR(StgCreateDocfile(path, createReadWrite | SavedFileInspector.ShareExclusive,
            0, out ICompoundStorage storage));
        try
        {
            Write("FileHeader", header);
            if (docInfo is not null) Write("DocInfo", docInfo);
        }
        finally { Marshal.ReleaseComObject(storage); }

        void Write(string name, byte[] bytes)
        {
            Marshal.ThrowExceptionForHR(storage.CreateStream(name, createReadWrite | SavedFileInspector.ShareExclusive,
                0, 0, out IStream stream));
            try { stream.Write(bytes, bytes.Length, IntPtr.Zero); }
            finally { Marshal.ReleaseComObject(stream); }
        }
    }

    [DllImport("ole32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int StgCreateDocfile(string name, uint mode, uint reserved,
        [MarshalAs(UnmanagedType.Interface)] out ICompoundStorage storage);
}
