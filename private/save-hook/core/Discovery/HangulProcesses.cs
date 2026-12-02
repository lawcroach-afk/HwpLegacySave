using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using HwpSaveHook.Launcher.Execution;
using HwpSaveHook.Launcher.Inspection;

namespace HwpSaveHook.Launcher.Discovery;

/// <summary>같은 Windows 세션에서 실행 중인 한글 프로세스의 HWP 저장 모드 적용 상태.</summary>
public enum RunningHangulState
{
    /// <summary>실행 중인 한글이 없다.</summary>
    None,
    /// <summary>실행 중인 한글 모두에서 ReJIT 적용을 확인했다.</summary>
    AllHooked,
    /// <summary>프로파일러 없이 시작된 한글이 하나 이상 있다. 이 창으로 넘긴 문서는 HWPX로 저장될 수 있다.</summary>
    SomeUnhooked,
    /// <summary>모듈 또는 ReJIT 적용 상태를 확인할 수 없다.</summary>
    Unknown,
    /// <summary>지정한 경로와 다른 한글 실행 파일이 같은 Windows 세션에서 실행 중이다.</summary>
    OtherInstallation,
    /// <summary>프로파일러가 요청을 수락했고 첫 대상 메서드 컴파일을 기다리는 중이다.</summary>
    Pending,
}

/// <summary>
/// 실행 중인 Hwp.exe에 프로파일러 DLL이 로드됐는지 모듈 목록으로 확인한다.
/// 시작 메뉴·작업 표시줄·다른 형식 문서로 먼저 연 한글은 프로파일러 없이 실행되고,
/// 이후 .hwp 문서도 그 창으로 전달되므로 저장 형식이 HWPX로 바뀐다.
/// </summary>
public static class HangulProcesses
{
    public const string ProfilerModuleName = "HwpSaveHookProfiler.dll";

    /// <summary>
    /// 한글 실행 파일로 보이는지 버전 정보로 확인한다. 같은 이름의 다른 프로그램이
    /// 실행 중 검사를 오작동시키는 것을 막는다. 알 수 없으면 한글로 간주한다(fail-safe).
    /// </summary>
    internal static bool LooksLikeHangulExecutable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        try
        {
            FileVersionInfo version = FileVersionInfo.GetVersionInfo(path);
            string identity = $"{version.CompanyName} {version.ProductName} {version.FileDescription}";
            if (string.IsNullOrWhiteSpace(identity)) return true;
            return HangulIdentityKeywords.Any(keyword =>
                identity.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException
                                      or ArgumentException or FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
    }

    private static readonly string[] HangulIdentityKeywords =
        ["Hancom", "HNC", "Haansoft", "한컴", "한글", "Hwp"];

    /// <summary>실행 중인 프로세스가 한글로 보이면 true. 알 수 없으면 true(fail-safe).</summary>
    internal static bool LooksLikeHangulInstance(Process instance) =>
        LooksLikeHangulExecutable(HwpInstallations.TryGetProcessPath(instance.Id));

    public static RunningHangulState GetState() =>
        GetState(ProfilerModuleName, requireCompilation: true, expectedProfilerPath: SaveHookLauncher.DefaultProfilerPath);

    internal static RunningHangulState GetStateForPath(string path, int? targetToken = null) =>
        GetState(ProfilerModuleName, path, targetToken, requireCompilation: targetToken is not null,
            expectedProfilerPath: SaveHookLauncher.DefaultProfilerPath);

    /// <param name="expectedProfilerPath">
    /// 지정하면 로드된 프로파일러가 이 런처의 DLL(같은 파일 또는 같은 내용)인지도 확인한다.
    /// 다른 위치의 오래된 런처 사본이 띄운 한글을 "적용됨"으로 단정하지 않는다.
    /// </param>
    internal static RunningHangulState GetState(string profilerModuleName, string? selectedPath = null,
        int? targetToken = null, bool requireCompilation = false, string? expectedProfilerPath = null)
    {
        int session;
        using (Process current = Process.GetCurrentProcess()) session = current.SessionId;

        Process[] instances = Process.GetProcessesByName("Hwp");
        try
        {
            bool any = false, unknown = false, unhooked = false, pending = false;
            foreach (Process instance in instances)
            {
                string? path = null;
                try
                {
                    if (instance.SessionId != session || instance.HasExited) continue;
                    // 같은 이름의 다른 프로그램은 한글 상태 판정에서 뺀다.
                    path = HwpInstallations.TryGetProcessPath(instance.Id);
                    if (!LooksLikeHangulExecutable(path)) continue;
                    // 문자열이 달라도 8.3 이름·SUBST·정션으로 같은 파일을 가리킬 수 있다.
                    if (selectedPath is not null && path is not null && !FileIdentity.SameFile(path, selectedPath))
                        return RunningHangulState.OtherInstallation;
                }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception)
                {
                    // 종료됐거나 핸들 조회가 거부된 프로세스는 아래 모듈 조회에서 다시 판정한다.
                }

                any = true;
                bool? hooked = HasModule(instance.Id, profilerModuleName, out string? modulePath);
                if (hooked == false) unhooked = true;
                if (hooked is null || (selectedPath is not null && path is null)) unknown = true;
                if (hooked == true && expectedProfilerPath is not null &&
                    !FileIdentity.SameFileOrContents(modulePath, expectedProfilerPath)) unknown = true;
                if (hooked == true && requireCompilation)
                {
                    int token = targetToken ?? (path is null ? null : TargetTokenFor(path))
                        ?? SaveHookLauncher.DefaultTargetToken;
                    RejitStatus status = RejitLog.ReadRunning(instance, token);
                    if (status == RejitStatus.Failed) unhooked = true;
                    else if (status == RejitStatus.RequestAccepted) pending = true;
                    else if (status != RejitStatus.Applied) unknown = true;
                }
            }

            if (!any) return RunningHangulState.None;
            if (unhooked) return RunningHangulState.SomeUnhooked;
            if (unknown) return RunningHangulState.Unknown;
            return pending ? RunningHangulState.Pending : RunningHangulState.AllHooked;
        }
        finally
        {
            foreach (Process instance in instances) instance.Dispose();
        }
    }

    /// <summary>
    /// 다른 런처가 방금 띄운 한글로 볼 시간. 시작 직후에는 프로파일러 DLL이 아직 로드되지 않았거나
    /// ReJIT 요청 기록이 없어 시작 메뉴로 연 한글과 구분되지 않는다.
    /// </summary>
    public static readonly TimeSpan StartupWindow = TimeSpan.FromSeconds(10);

    /// <summary>시작 중인 한글의 상태가 정해지기를 기다리는 최대 시간.</summary>
    internal static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(8);

    private static readonly TimeSpan SettlePoll = TimeSpan.FromMilliseconds(200);

    /// <summary>같은 세션에서 <paramref name="window"/> 안에 시작된 한글이 있으면 true.</summary>
    internal static bool HasStartingInstance(TimeSpan window) =>
        HasStartingInstance(window, "Hwp", LooksLikeHangulExecutable);

    internal static bool HasStartingInstance(TimeSpan window, string processName, Func<string?, bool> looksLikeHangul)
    {
        if (window <= TimeSpan.Zero) return false;
        int session;
        using (Process current = Process.GetCurrentProcess()) session = current.SessionId;
        DateTime since = DateTime.Now - window;
        Process[] instances;
        try { instances = Process.GetProcessesByName(processName); }
        catch (InvalidOperationException) { return false; }
        try
        {
            foreach (Process instance in instances)
            {
                try
                {
                    if (instance.SessionId != session || instance.HasExited) continue;
                    // 시작 시각을 읽지 못하는 프로세스는 시작 중으로 보지 않는다(기존의 보수적 판정 유지).
                    if (instance.StartTime > since && looksLikeHangul(HwpInstallations.TryGetProcessPath(instance.Id)))
                        return true;
                }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
            }
            return false;
        }
        finally
        {
            foreach (Process instance in instances) instance.Dispose();
        }
    }

    /// <summary>
    /// 상태가 미적용·확인 불가로 보이는데 막 시작된 한글이 있으면, 요청 접수 등 결정적인 상태가 될 때까지 기다린다.
    /// 시작 시간 창을 벗어났거나 시한이 지나면 마지막으로 읽은 상태를 그대로 돌려준다.
    /// </summary>
    internal static RunningHangulState WaitForSettledState(Func<RunningHangulState> read, Func<bool> starting,
        TimeSpan timeout, TimeSpan poll, CancellationToken cancellationToken = default)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RunningHangulState state = read();
            if (state is not (RunningHangulState.SomeUnhooked or RunningHangulState.Unknown) ||
                elapsed.Elapsed >= timeout || !starting())
                return state;
            if (cancellationToken.WaitHandle.WaitOne(poll)) cancellationToken.ThrowIfCancellationRequested();
        }
    }

    internal static RunningHangulState WaitForSettledStateForPath(string path, int? targetToken,
        CancellationToken cancellationToken = default) =>
        WaitForSettledState(() => GetStateForPath(path, targetToken), () => HasStartingInstance(StartupWindow),
            SettleTimeout, SettlePoll, cancellationToken);

    private static readonly ConcurrentDictionary<string, (long Length, DateTime Written, int? Token)> TokenCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>실행 중 한글의 대상 토큰. 실행 파일 전체를 읽으므로 크기·수정 시각이 같으면 이전 결과를 쓴다.</summary>
    internal static int? TargetTokenFor(string path) =>
        TargetTokenFor(path, file => HwpBuildInspector.Inspect(file).TargetToken);

    internal static int? TargetTokenFor(string path, Func<string, int?> inspect)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(path);
            if (!info.Exists) return inspect(path);
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException
                                      or NotSupportedException or SecurityException)
        {
            return inspect(path);
        }

        if (TokenCache.TryGetValue(info.FullName, out var cached) &&
            cached.Length == info.Length && cached.Written == info.LastWriteTimeUtc)
            return cached.Token;
        int? token = inspect(path);
        TokenCache[info.FullName] = (info.Length, info.LastWriteTimeUtc, token);
        return token;
    }

    /// <summary>프로세스에 이름이 같은 모듈이 있으면 true, 없으면 false, 읽지 못하면 null.</summary>
    internal static bool? HasModule(int processId, string moduleName) => HasModule(processId, moduleName, out _);

    /// <summary>모듈을 찾으면 그 전체 경로도 돌려준다.</summary>
    internal static bool? HasModule(int processId, string moduleName, out string? modulePath)
    {
        modulePath = null;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            IntPtr snapshot = CreateToolhelp32Snapshot(SnapModule | SnapModule32, (uint)processId);
            if (snapshot == InvalidHandle)
            {
                int error = Marshal.GetLastWin32Error();
                // 시작 직후나 모듈 로드 중이면 ERROR_BAD_LENGTH·ERROR_PARTIAL_COPY가 날 수 있어 잠시 뒤 다시 읽는다.
                if (error is ErrorBadLength or ErrorPartialCopy)
                {
                    System.Threading.Thread.Sleep(50);
                    continue;
                }
                return null;
            }

            try
            {
                var entry = new ModuleEntry32 { Size = (uint)Marshal.SizeOf<ModuleEntry32>() };
                if (!Module32First(snapshot, ref entry)) return null;
                do
                {
                    if (string.Equals(entry.Module, moduleName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(Path.GetFileName(entry.ExePath), moduleName, StringComparison.OrdinalIgnoreCase))
                    {
                        modulePath = string.IsNullOrWhiteSpace(entry.ExePath) ? null : entry.ExePath;
                        return true;
                    }
                    entry.Size = (uint)Marshal.SizeOf<ModuleEntry32>();
                } while (Module32Next(snapshot, ref entry));
                return false;
            }
            finally
            {
                CloseHandle(snapshot);
            }
        }
        return null;
    }

    /// <summary>테스트용: 현재 프로세스에서 모듈 판별이 동작하는지 확인한다.</summary>
    internal static IReadOnlyList<string> ListModules(int processId)
    {
        var names = new List<string>();
        IntPtr snapshot = CreateToolhelp32Snapshot(SnapModule | SnapModule32, (uint)processId);
        if (snapshot == InvalidHandle) return names;
        try
        {
            var entry = new ModuleEntry32 { Size = (uint)Marshal.SizeOf<ModuleEntry32>() };
            if (!Module32First(snapshot, ref entry)) return names;
            do
            {
                names.Add(entry.Module);
                entry.Size = (uint)Marshal.SizeOf<ModuleEntry32>();
            } while (Module32Next(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return names;
    }

    private const uint SnapModule = 0x00000008;
    private const uint SnapModule32 = 0x00000010;
    private const int ErrorBadLength = 24;
    private const int ErrorPartialCopy = 299;
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ModuleEntry32
    {
        public uint Size;
        public uint ModuleId;
        public uint ProcessId;
        public uint GlobalUsage;
        public uint ProcessUsage;
        public IntPtr BaseAddress;
        public uint BaseSize;
        public IntPtr Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Module;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExePath;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "Module32FirstW")]
    private static extern bool Module32First(IntPtr snapshot, ref ModuleEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "Module32NextW")]
    private static extern bool Module32Next(IntPtr snapshot, ref ModuleEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
