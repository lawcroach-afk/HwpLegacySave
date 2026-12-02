using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
#if !NETFRAMEWORK
using System.Runtime.Versioning;
#endif
using System.Security;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using HwpSaveHook.Launcher.Execution;
using HwpSaveHook.Launcher.Inspection;
using HwpSaveHook.Launcher.Platform;

namespace HwpSaveHook.Launcher.Discovery;

internal sealed record LaunchPathResolution(string? Path, bool Discovered, IReadOnlyList<string> Choices);

#if !NETFRAMEWORK
[SupportedOSPlatform("windows")]
#endif
public static class HwpInstallations
{
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly Regex Executable = new(
        @"^(?:""(?<path>[^""]+)""|(?<path>.+?\.exe))(?=\s|,|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly string[] ProductNames = ["Hancom", "HNC", "한컴", "한글"];
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";

    public static async Task<T> InspectWithTimeoutAsync<T>(Func<CancellationToken, T> inspect, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken token = cancellation.Token;
        Task<T> work = Task.Run(() => inspect(token), token);
        Task delay = Task.Delay(timeout ?? TimeSpan.FromSeconds(8), token);
        try
        {
            Task completed = await Task.WhenAny(work, delay).ConfigureAwait(false);
            if (completed == work)
            {
                if (work.IsCanceled) cancellationToken.ThrowIfCancellationRequested();
                T result = await work.ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return result;
            }

            // A Windows file operation already in progress may finish later.
            _ = work.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("Timed out while checking the Hangul installation.");
        }
        finally
        {
            cancellation.Cancel();
        }
    }

    public static string? FindPreferred(string? explicitPath = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (explicitPath is not null)
        {
            IReadOnlyList<string> matches = ResolveInput(explicitPath, cancellationToken);
            if (matches.Count > 1)
                throw new ArgumentException("이 폴더에 한글 실행 파일이 여러 개 있습니다. 사용할 Hwp.exe의 전체 경로를 지정하세요.");
            return matches.FirstOrDefault();
        }

        return ChoosePreferred(Discover(cancellationToken), cancellationToken);
    }

    public static string? ChoosePreferred(IEnumerable<string> candidates, CancellationToken cancellationToken = default) =>
        ChooseCandidate(candidates, SaveHookLauncher.DefaultExpectedSha256, cancellationToken);

    /// <summary>붙여넣은 실행 파일, 바로가기 또는 폴더를 실행 가능한 한글 경로로 변환한다.</summary>
    public static IReadOnlyList<string> ResolveInput(string input, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string value = Environment.ExpandEnvironmentVariables(input.Trim().Trim('"'));
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Hwp.exe, 한글 바로가기 또는 설치 폴더 경로를 입력하세요.");

        string path = Path.GetFullPath(value);
        if (Directory.Exists(path))
        {
            var candidates = new List<string>();
            AddInstallLocation(candidates, path, cancellationToken);
            AddNestedExecutables(candidates, path, maxDirectories: 768, cancellationToken);
            return ExecutablePaths(candidates, cancellationToken).ToList();
        }

        if (PathComparer.Equals(Path.GetExtension(path), ".lnk"))
            return ReadShortcutTarget(path) is string target && IsExecutable(target) ? [target] : [];
        if (!PathComparer.Equals(Path.GetFileName(path), "Hwp.exe"))
            throw new ArgumentException("Hwp.exe, 한글 바로가기 또는 설치 폴더를 지정하세요.");
        return IsExecutable(path) ? [path] : [];
    }

    public static string? TryValidateSavedPath(string stored, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            string path = Path.GetFullPath(stored);
            return PathComparer.Equals(Path.GetFileName(path), "Hwp.exe") && IsExecutable(path) ? path : null;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException or
                                      UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    internal static LaunchPathResolution ResolveLaunchPath(CancellationToken cancellationToken,
        string? settingsDirectory = null, Func<CancellationToken, IReadOnlyList<string>>? discover = null)
    {
        string? selected = SaveHookSettings.ReadSelectedPathRaw(settingsDirectory);
        if (selected is not null)
        {
            string path = TryValidateSavedPath(selected, cancellationToken) ??
                throw new InvalidOperationException("지정한 한글 실행 파일을 찾을 수 없습니다. 런처에서 경로를 다시 지정하거나 [자동 선택]을 누르세요.");
            return new(path, false, []);
        }

        bool automatic = SaveHookSettings.ReadAutomaticPathEnabled(settingsDirectory);
        if (automatic)
        {
            string? cached = SaveHookSettings.ReadDetectedPathRaw(settingsDirectory);
            if (cached is not null && TryValidateSavedPath(cached, cancellationToken) is string valid)
                return new(valid, false, []);
        }

        IReadOnlyList<string> paths = (discover ?? FindAll)(cancellationToken);
        return RequiresPathChoice(paths, automatic)
            ? new(null, false, paths)
            : new(ChoosePreferred(paths, cancellationToken), true, []);
    }

    internal static bool RequiresPathChoice(IReadOnlyList<string> paths, bool automatic)
    {
        return paths.Count > 1 && !automatic;
    }

    /// <summary>이 PC에서 찾은 실행 가능한 Hwp.exe 전체(중복 제거, 탐지 순서).</summary>
    public static IReadOnlyList<string> FindAll(CancellationToken cancellationToken = default) =>
        ExecutablePaths(Discover(cancellationToken), cancellationToken).ToList();

    private static IEnumerable<string> ExecutablePaths(IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        var identities = new HashSet<(uint Volume, ulong Index)>();
        foreach (string path in paths.Distinct(PathComparer))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsExecutable(path) && (FileIdentity.Identify(path) is not { } identity || identities.Add(identity)))
                yield return path;
        }
    }

    internal static string? ChooseCandidate(IEnumerable<string> candidates, string expectedSha256,
        CancellationToken cancellationToken = default)
    {
        // 검증된 빌드 → 대상 메서드 구조가 같은 빌드(2018·2020·2024 등) → 첫 실행 파일 순으로 고른다.
        string? first = null, compatible = null;
        foreach (string path in candidates.Distinct(PathComparer))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsExecutable(path)) continue;
            first ??= path;
            string? hash = SaveHookLauncher.TryHashFile(path);
            if (PathComparer.Equals(hash, expectedSha256) || HwpBuildCatalog.Find(hash) is not null)
            {
                return path;
            }
            if (compatible is null && HwpBuildInspector.Inspect(path).HasCompatibleTarget)
            {
                compatible = path;
            }
        }
        return compatible ?? first;
    }

    private static List<string> Discover(CancellationToken cancellationToken)
    {
        var candidates = new List<string>();
        var scannedFolders = new HashSet<string>(PathComparer);
        RegistryView[] views = GetRegistryViews();
        foreach (RegistryView view in views)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            {
                AddCandidate(candidates, ReadRegistry(hive, view,
                    @"Software\Microsoft\Windows\CurrentVersion\App Paths\Hwp.exe"));
            }

            if (ReadAutomationServer(view) is string server) candidates.Add(server);

            AddCandidate(candidates, ReadRegistry(RegistryHive.ClassesRoot, view,
                @"Applications\Hwp.exe\shell\open\command"));
            foreach (string extension in new[] { ".hwp", ".hwpx" })
            {
                string? documentType = ReadRegistry(RegistryHive.ClassesRoot, view, extension);
                if (!string.IsNullOrWhiteSpace(documentType))
                    AddCandidate(candidates, ReadRegistry(RegistryHive.ClassesRoot, view, $@"{documentType}\shell\open\command"));

                string? userChoice =
                    ReadRegistry(RegistryHive.CurrentUser, view,
                        $@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{extension}\UserChoiceLatest\ProgId", "ProgId")
                    ?? ReadRegistry(RegistryHive.CurrentUser, view,
                        $@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{extension}\UserChoice", "ProgId");
                if (!string.IsNullOrWhiteSpace(userChoice) && !PathComparer.Equals(userChoice, documentType))
                    AddCandidate(candidates, ReadRegistry(RegistryHive.ClassesRoot, view, $@"{userChoice}\shell\open\command"));
            }
        }

        foreach (RegistryView view in views)
        {
            AddHancomRegistry(candidates, ScanFolder, RegistryHive.LocalMachine, view, cancellationToken);
            AddHancomRegistry(candidates, ScanFolder, RegistryHive.CurrentUser, view, cancellationToken);
        }

        foreach (RegistryView view in views)
        {
            AddInstalledProducts(candidates, ScanFolder, RegistryHive.CurrentUser, view, cancellationToken);
            AddInstalledProducts(candidates, ScanFolder, RegistryHive.LocalMachine, view, cancellationToken);
        }

        AddRunningHangul(candidates);
        AddStartMenuShortcuts(candidates, cancellationToken);

        var roots = new[] { "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432" }
            .Select(Environment.GetEnvironmentVariable).OfType<string>().ToList();
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local)) roots.Add(Path.Combine(local, "Programs"));
        // 시스템 드라이브가 아닌 고정 디스크에 설치한 경우(D:\Program Files (x86)\HNC 등). 네트워크·이동식 드라이브는 지연될 수 있어 제외한다.
        foreach (string drive in FixedDriveRoots())
        {
            roots.Add(drive);
            roots.Add(Path.Combine(drive, "Program Files"));
            roots.Add(Path.Combine(drive, "Program Files (x86)"));
        }
        foreach (string root in roots.Distinct(PathComparer))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (string vendor in new[] { "HNC", "Hancom" })
                ScanFolder(Path.Combine(root, vendor));
        }

        return candidates;

        void ScanFolder(string folder)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!scannedFolders.Add(folder) || !Directory.Exists(folder)) return;
            AddInstallLocation(candidates, folder, cancellationToken);
            AddNestedExecutables(candidates, folder, maxDirectories: 256, cancellationToken);
        }
    }

    private static void AddStartMenuShortcuts(ICollection<string> candidates, CancellationToken cancellationToken)
    {
        string[] folders = [Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms)];
        foreach (string root in folders.Distinct(PathComparer))
        {
            if (string.IsNullOrEmpty(root)) continue;
            foreach (string folder in WalkDirectories(root, maxDepth: 3, maxDirectories: 256, cancellationToken))
            {
                string[] shortcuts;
                try { shortcuts = Directory.GetFiles(folder, "*.lnk"); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { continue; }
                foreach (string shortcut in shortcuts)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string name = shortcut.Substring(root.Length);
                    if (ProductNames.Any(term => name.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0) &&
                        ReadShortcutTarget(shortcut) is string path)
                        candidates.Add(path);
                }
            }
        }
    }

    private static string? ReadShortcutTarget(string shortcut)
    {
        string? target = WindowsIntegration.ReadShortcut(shortcut)?.TargetPath;
        if (string.IsNullOrWhiteSpace(target)) return null;
        string? path = NormalizeAbsolutePath(Environment.ExpandEnvironmentVariables(target!));
        return path is not null && PathComparer.Equals(Path.GetFileName(path), "Hwp.exe") ? path : null;
    }

    private static void AddNestedExecutables(ICollection<string> candidates, string root, int maxDirectories,
        CancellationToken cancellationToken)
    {
        foreach (string folder in WalkDirectories(root, maxDepth: 5, maxDirectories, cancellationToken))
        {
            string path = Path.Combine(folder, "Hwp.exe");
            if (File.Exists(path)) candidates.Add(path);
        }
    }

    private static IEnumerable<string> WalkDirectories(string root, int maxDepth, int maxDirectories,
        CancellationToken cancellationToken)
    {
        var pending = new Queue<(string Path, int Depth)>();
        pending.Enqueue((root, 0));
        int visited = 0;
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (path, depth) = pending.Dequeue();
            visited++;
            yield return path;

            if (depth >= maxDepth || visited + pending.Count >= maxDirectories) continue;
            foreach (string child in Directories(path, "*"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsReparsePoint(child)) continue;
                pending.Enqueue((child, depth + 1));
                if (visited + pending.Count >= maxDirectories) break;
            }
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { return true; }
    }

    /// <summary>Windows에 등록된 한글 오토메이션 서버 경로. 한글을 시작하지 않는다.</summary>
    public static IReadOnlyDictionary<RegistryView, string> GetAutomationServers()
    {
        var servers = new Dictionary<RegistryView, string>();
        foreach (RegistryView view in GetRegistryViews())
        {
            if (ReadAutomationServer(view) is string path) servers.Add(view, path);
        }
        return servers;
    }

    private static RegistryView[] GetRegistryViews() => Environment.Is64BitOperatingSystem
        ? [RegistryView.Registry32, RegistryView.Registry64] : [RegistryView.Registry32];

    private static string? ReadAutomationServer(RegistryView view)
    {
        string? classId = ReadRegistry(RegistryHive.ClassesRoot, view, @"HWPFrame.HwpObject\CLSID")
            ?? ReadRegistry(RegistryHive.ClassesRoot, view, @"HWPFrame.HwpObject.2\CLSID");
        if (!Guid.TryParse(classId, out Guid clsid)) return null;

        string key = $@"CLSID\{clsid:B}\LocalServer32";
        return ParseExecutable(ReadRegistry(RegistryHive.ClassesRoot, view, key, "ServerExecutable"))
            ?? ParseExecutable(ReadRegistry(RegistryHive.ClassesRoot, view, key));
    }

    /// <summary>
    /// 한컴오피스 설치 프로그램이 남기는 자체 레지스트리(HNC 키). 버전 번호(100·110·120·130 …)와 관계없이 열거한다.
    /// - HNC\Hwp\{버전}\Capabilities: ApplicationIcon = "...\Bin\hwp.exe",0
    /// - HNC\Shared: "Hnc Path{번호}" = 설치 루트
    /// - HNC\Shared\Install Information\Hwp{번호}: Path = 설치 루트
    /// - HNC\Shared\Common{버전}: "Common Path" = ...\Bin\
    /// - HNC\Shared\HncUpdate\HOffice_*: Path = 설치 루트
    /// </summary>
    private static void AddHancomRegistry(ICollection<string> candidates, Action<string> scanFolder, RegistryHive hive, RegistryView view,
        CancellationToken cancellationToken)
    {
        try
        {
            using RegistryKey root = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? hnc = root.OpenSubKey(@"Software\HNC");
            if (hnc is null) return;

            using (RegistryKey? hwp = hnc.OpenSubKey("Hwp"))
            {
                foreach (string version in hwp?.GetSubKeyNames() ?? [])
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using RegistryKey? capabilities = hwp!.OpenSubKey($@"{version}\Capabilities");
                    AddCandidate(candidates, capabilities?.GetValue("ApplicationIcon") as string);
                }
            }

            using RegistryKey? shared = hnc.OpenSubKey("Shared");
            if (shared is null) return;
            foreach (string name in shared.GetValueNames())
            {
                if (name.StartsWith("Hnc Path", StringComparison.OrdinalIgnoreCase)) AddRoot(shared.GetValue(name) as string);
            }
            foreach (string name in shared.GetSubKeyNames())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (name.StartsWith("Common", StringComparison.OrdinalIgnoreCase))
                {
                    using RegistryKey? common = shared.OpenSubKey(name);
                    if (common?.GetValue("Common Path") is string bin && NormalizeAbsolutePath(Clean(bin)) is string binPath)
                    {
                        candidates.Add(Path.Combine(binPath, "Hwp.exe"));
                    }
                }
            }
            AddRootsFrom(shared, "Install Information", key => key.StartsWith("Hwp", StringComparison.OrdinalIgnoreCase) ||
                                                              key.StartsWith("HOffice", StringComparison.OrdinalIgnoreCase));
            AddRootsFrom(shared, "HncUpdate", key => key.StartsWith("HOffice", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { }

        void AddRootsFrom(RegistryKey shared, string subKey, Func<string, bool> include)
        {
            using RegistryKey? parent = shared.OpenSubKey(subKey);
            foreach (string name in parent?.GetSubKeyNames() ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!include(name)) continue;
                using RegistryKey? entry = parent!.OpenSubKey(name);
                AddRoot(entry?.GetValue("Path") as string);
            }
        }

        void AddRoot(string? value)
        {
            if (value is not null && NormalizeAbsolutePath(Clean(value)) is string path)
            {
                scanFolder(path);
            }
        }

        static string Clean(string value) => Environment.ExpandEnvironmentVariables(value).Trim().Trim('"');
    }

    /// <summary>실행 중인 한글의 실제 경로. 휴대용·비표준 설치도 한글을 한 번 열어 두면 찾을 수 있다.</summary>
    private static void AddRunningHangul(ICollection<string> candidates)
    {
        System.Diagnostics.Process[] processes;
        try { processes = System.Diagnostics.Process.GetProcessesByName("Hwp"); }
        catch (InvalidOperationException) { return; }
        foreach (System.Diagnostics.Process process in processes)
        {
            using (process)
            {
                if (TryGetProcessPath(process.Id) is string path) candidates.Add(path);
            }
        }
    }

    internal static string? TryGetProcessPath(int processId)
    {
        const uint queryLimitedInformation = 0x1000;
        IntPtr handle = OpenProcess(queryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var buffer = new System.Text.StringBuilder(1024);
            int size = buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? NormalizeAbsolutePath(buffer.ToString()) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static IEnumerable<string> FixedDriveRoots()
    {
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { yield break; }
        foreach (DriveInfo drive in drives)
        {
            bool ready;
            try { ready = drive.DriveType == DriveType.Fixed && drive.IsReady; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ready = false; }
            if (ready) yield return drive.RootDirectory.FullName;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, System.Text.StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    private static string? ReadRegistry(RegistryHive hive, RegistryView view, string subKey, string? valueName = null)
    {
        try
        {
            using RegistryKey root = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? entry = root.OpenSubKey(subKey);
            return entry?.GetValue(valueName) as string;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    private static void AddCandidate(ICollection<string> candidates, string? command)
    {
        if (ParseExecutable(command) is string executable) candidates.Add(executable);
    }

    private static string? ParseExecutable(string? command)
    {
        if (command is null) return null;
        string path = Executable.Match(Environment.ExpandEnvironmentVariables(command).TrimStart()).Groups["path"].Value;
        return NormalizeAbsolutePath(path) is string executable &&
            PathComparer.Equals(Path.GetFileName(executable), "Hwp.exe") ? executable : null;
    }

    private static void AddInstalledProducts(ICollection<string> candidates, Action<string> scanFolder, RegistryHive hive, RegistryView view,
        CancellationToken cancellationToken)
    {
        try
        {
            using RegistryKey root = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? uninstall = root.OpenSubKey(UninstallKey);
            if (uninstall is null) return;

            foreach (string subKey in uninstall.GetSubKeyNames())
            {
                cancellationToken.ThrowIfCancellationRequested();
                using RegistryKey? product = uninstall.OpenSubKey(subKey);
                if (product is null) continue;
                string identity = $"{product.GetValue("DisplayName")} {product.GetValue("Publisher")}";
                if (!ProductNames.Any(name => identity.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    continue;
                }

                AddCandidate(candidates, product.GetValue("DisplayIcon") as string);
                if (product.GetValue("InstallLocation") is string location &&
                    NormalizeAbsolutePath(Environment.ExpandEnvironmentVariables(location).Trim().Trim('"')) is string path)
                {
                    scanFolder(path);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { }
    }

    internal static void AddInstallLocation(ICollection<string> candidates, string path,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        candidates.Add(Path.Combine(path, "Hwp.exe"));
        AddOfficeLocation(path);
        foreach (string office in Directories(path, "Office*"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddOfficeLocation(office);
        }

        void AddOfficeLocation(string office)
        {
            candidates.Add(Path.Combine(office, "Bin", "Hwp.exe"));
            foreach (string version in Directories(office, "HOffice*"))
            {
                candidates.Add(Path.Combine(version, "Bin", "Hwp.exe"));
            }
            candidates.Add(Path.Combine(office, "WindowsDesktopOffice", "Bin", "Hwp.exe"));
        }
    }

    private static string? NormalizeAbsolutePath(string path)
    {
        bool drivePath = path.Length >= 3 && path[1] == ':' && (path[2] == '\\' || path[2] == '/');
        if (!drivePath && !path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        try { return Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    private static string[] Directories(string root, string pattern)
    {
        try { return Directory.GetDirectories(root, pattern); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { return []; }
    }

    private static bool IsExecutable(string path)
    {
        const uint binary32Bit = 0;
        const uint binary64Bit = 6;
        return GetBinaryType(path, out uint type) && type is binary32Bit or binary64Bit;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetBinaryTypeW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBinaryType(string applicationName, out uint binaryType);
}
