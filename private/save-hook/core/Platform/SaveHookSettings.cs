using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
namespace HwpSaveHook.Launcher.Platform;

/// <summary>
/// 런처 GUI와 투명 실행(--open) 모드가 공유하는 사용자별 설정 및 인자 파서.
/// </summary>
public static class SaveHookSettings
{
    public static string DefaultSettingsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HwpSaveHook");

    public static string GetModeFilePath(string? settingsDirectory = null) =>
        Path.Combine(settingsDirectory ?? DefaultSettingsDirectory, "save-mode.txt");

    public static string GetSelectedPathFilePath(string? settingsDirectory = null) =>
        Path.Combine(settingsDirectory ?? DefaultSettingsDirectory, "hwp-path.txt");

    public static string GetAssociationBackupFilePath(string? settingsDirectory = null) =>
        Path.Combine(settingsDirectory ?? DefaultSettingsDirectory, "assoc-backup.txt");

    public static bool ReadHookEnabled(string? settingsDirectory = null)
    {
        string modeFile = GetModeFilePath(settingsDirectory);
        try
        {
            return ReadSettingText(modeFile).Trim() switch
            {
                "on" => true,
                "off" => false,
                _ => throw new InvalidDataException("HWP 저장 모드 설정이 올바르지 않습니다. 런처에서 스위치를 다시 설정하세요.")
            };
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new IOException("HWP 저장 모드 설정을 읽지 못했습니다. 잠시 후 다시 시도하거나 런처에서 스위치를 다시 설정하세요.", error);
        }
    }

    /// <summary>
    /// 설정 파일을 읽는다. 다른 런처 창이 같은 파일을 원자적으로 교체하는 순간에는 공유 위반이 날 수 있어
    /// 잠시 기다렸다 다시 읽는다. 공유 위반 때문에 HWP 저장 모드가 꺼진 것으로 잘못 판정되지 않게 한다.
    /// </summary>
    internal static string ReadSettingText(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (IOException error) when (attempt < 4 && error is not FileNotFoundException and not DirectoryNotFoundException)
            {
                System.Threading.Thread.Sleep(40 * (attempt + 1));
            }
        }
    }

    public static void WriteHookEnabled(bool enabled, string? settingsDirectory = null) =>
        WriteSettingAtomic(GetModeFilePath(settingsDirectory), enabled ? "on" : "off", settingsDirectory);

    public static string GetCompatibleModeFilePath(string? settingsDirectory = null) =>
        Path.Combine(settingsDirectory ?? DefaultSettingsDirectory, "compatible-mode.txt");

    /// <summary>
    /// 검증되지 않았지만 대상 메서드 구조가 같은 한글 빌드에도 적용할지 여부. 기본값은 OFF다.
    /// 파일을 읽지 못하면 안전하게 OFF로 본다.
    /// </summary>
    public static bool ReadCompatibleEnabled(string? settingsDirectory = null)
    {
        try
        {
            return string.Equals(ReadSettingText(GetCompatibleModeFilePath(settingsDirectory)).Trim(), "on", StringComparison.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    public static void WriteCompatibleEnabled(bool enabled, string? settingsDirectory = null) =>
        WriteSettingAtomic(GetCompatibleModeFilePath(settingsDirectory), enabled ? "on" : "off", settingsDirectory);

    public static string? ReadSelectedPathRaw(string? settingsDirectory = null)
    {
        try
        {
            string path = ReadSettingText(GetSelectedPathFilePath(settingsDirectory)).Trim();
            if (path.Length == 0)
                throw new InvalidDataException("저장한 한글 경로가 비어 있습니다. 사용할 경로를 다시 지정하세요.");
            return path;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new IOException("저장한 한글 경로를 읽지 못했습니다. 잠시 후 다시 시도하거나 경로를 다시 지정하세요.", error);
        }
    }

    private static string GetAutomaticPathFilePath(string? settingsDirectory) =>
        Path.Combine(settingsDirectory ?? DefaultSettingsDirectory, "hwp-path-auto.txt");

    public static bool ReadAutomaticPathEnabled(string? settingsDirectory = null) =>
        string.Equals(ReadPathFile(GetAutomaticPathFilePath(settingsDirectory)), "on", StringComparison.Ordinal);

    public static void WriteAutomaticPath(string? settingsDirectory = null)
    {
        WriteSettingAtomic(GetAutomaticPathFilePath(settingsDirectory), "on", settingsDirectory);
        WriteSelectedPath(null, settingsDirectory);
        TryWriteDetectedPath(null, settingsDirectory);
    }

    /// <summary>
    /// 마지막으로 자동 탐지한 Hwp.exe 경로. 직접 지정(hwp-path.txt)과 구분한다.
    /// 더블클릭·바로가기 실행이 매번 전체 탐지를 하다가 느린 드라이브 때문에 시간 초과되는 일을 막는다.
    /// </summary>
    public static string GetDetectedPathFilePath(string? settingsDirectory = null) =>
        Path.Combine(settingsDirectory ?? DefaultSettingsDirectory, "hwp-path-detected.txt");

    public static string? ReadDetectedPathRaw(string? settingsDirectory = null) =>
        ReadPathFile(GetDetectedPathFilePath(settingsDirectory));

    /// <summary>자동 탐지 결과를 기록한다. 실패해도 실행에는 영향이 없다.</summary>
    public static void TryWriteDetectedPath(string? hwpPath, string? settingsDirectory = null)
    {
        try
        {
            string file = GetDetectedPathFilePath(settingsDirectory);
            if (string.IsNullOrWhiteSpace(hwpPath))
            {
                if (File.Exists(file)) File.Delete(file);
                return;
            }
            if (string.Equals(ReadPathFile(file), hwpPath, StringComparison.OrdinalIgnoreCase)) return;
            WriteSettingAtomic(file, hwpPath!, settingsDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or ArgumentException) { }
    }

    private static string? ReadPathFile(string file)
    {
        try
        {
            string stored = ReadSettingText(file).Trim();
            return string.IsNullOrWhiteSpace(stored) ? null : stored;
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    public static void WriteSelectedPath(string? hwpPath, string? settingsDirectory = null)
    {
        string selectedPathFile = GetSelectedPathFilePath(settingsDirectory);
        if (string.IsNullOrWhiteSpace(hwpPath))
        {
            try { File.Delete(selectedPathFile); }
            catch (DirectoryNotFoundException) { }
            return;
        }
        WriteSettingAtomic(selectedPathFile, hwpPath!, settingsDirectory);
        TryDeleteAutomaticPreference(settingsDirectory);
    }

    private static void TryDeleteAutomaticPreference(string? settingsDirectory)
    {
        try { File.Delete(GetAutomaticPathFilePath(settingsDirectory)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { }
    }

    /// <summary>
    /// 첫 번째 인자가 "--open"이면 투명 래퍼 모드로 판정하고 이후 인자들을 한글로 전달한다.
    /// </summary>
    public static (bool IsOpenMode, string[] ForwardedArgs) ParseOpenArgs(IReadOnlyList<string> args)
    {
        if (args.Count > 0 && string.Equals(args[0], "--open", StringComparison.OrdinalIgnoreCase))
        {
            return (true, args.Skip(1).ToArray());
        }
        return (false, []);
    }

    /// <summary>
    /// 비정상 종료로 남은 설정 임시 파일(setting-*.tmp)을 정리한다. 원자적 교체가 끝나면
    /// 임시 파일은 그 자리에서 사라지므로, 남아 있는 것은 쓰기 도중 중단된 잔재다.
    /// 다른 프로세스가 지금 쓰고 있을 수 있어 <paramref name="maxAge"/>보다 오래된 것만 지운다.
    /// </summary>
    internal static int PruneTempFiles(string? settingsDirectory = null, TimeSpan? maxAge = null, DateTime? utcNow = null)
    {
        try
        {
            string dir = settingsDirectory ?? DefaultSettingsDirectory;
            if (!Directory.Exists(dir)) return 0;
            DateTime now = utcNow ?? DateTime.UtcNow;
            TimeSpan age = maxAge ?? TimeSpan.FromDays(1);
            int deleted = 0;
            foreach (string file in Directory.GetFiles(dir, "setting-*.tmp"))
            {
                try
                {
                    if (now - File.GetCreationTimeUtc(file) < age) continue;
                    File.Delete(file);
                    deleted++;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { }
            }
            return deleted;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { return 0; }
    }

    internal static void WriteSettingAtomic(string path, string value, string? settingsDirectory = null)
    {
        string dir = settingsDirectory ?? Path.GetDirectoryName(path) ?? DefaultSettingsDirectory;
        Directory.CreateDirectory(dir);
        string temporaryFile = Path.Combine(dir, $"setting-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryFile, value);
            if (File.Exists(path))
            {
                File.Replace(temporaryFile, path, destinationBackupFileName: null);
            }
            else
            {
                File.Move(temporaryFile, path);
            }
        }
        finally
        {
            if (File.Exists(temporaryFile))
            {
                try { File.Delete(temporaryFile); } catch { /* best effort */ }
            }
        }
    }
}
