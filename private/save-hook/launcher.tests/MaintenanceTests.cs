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

/// <summary>장기 운용: 로그 정리·경로 캐시·실행 중 한글 판별 (원본 Program.cs 978-1152에서 분리).</summary>
internal static class MaintenanceTests
{
    public static async Task RunAsync(TestHarness h)
    {
        // --- 장기 운용: 로그 정리, 자동 탐지 경로 캐시, 설정 읽기 재시도, 실행 중 한글 판별 ---
        {
            string dir = h.NewTempDir();
            try
            {
                DateTime now = DateTime.UtcNow;
                for (int i = 0; i < 5; i++)
                {
                    string file = Path.Combine(dir, $"hwp-{i}.log");
                    File.WriteAllText(file, "log");
                    File.SetLastWriteTimeUtc(file, now.AddMinutes(-i));
                }
                string expired = Path.Combine(dir, "hwp-old.log");
                File.WriteAllText(expired, "log");
                File.SetLastWriteTimeUtc(expired, now.AddDays(-30));
                string unrelated = Path.Combine(dir, "keep.txt");
                File.WriteAllText(unrelated, "keep");

                int deleted = RejitLog.Prune(dir, TimeSpan.FromDays(14), maxFiles: 3, now);
                h.Check("logs: prune removes expired and surplus logs only",
                    deleted == 3 && !File.Exists(expired) && File.Exists(unrelated) &&
                    File.Exists(Path.Combine(dir, "hwp-0.log")) && File.Exists(Path.Combine(dir, "hwp-2.log")) &&
                    !File.Exists(Path.Combine(dir, "hwp-3.log")));

                // 실행 중인 한글의 로그는 개수·기간 한도를 넘어도 보존한다(PID와 시작 시각 일치).
                string liveDir = Path.Combine(dir, "live-logs");
                Directory.CreateDirectory(liveDir);
                DateTime liveStart = DateTime.Now.AddMinutes(-5);
                string Line(DateTime at, int pid, string state) =>
                    $"{at:yyyy-MM-dd HH:mm:ss.fff} [pid {pid}] ReJITState: token=0x06000244 state={state}";
                string liveLog = Path.Combine(liveDir, "hwp-live.log");
                File.WriteAllLines(liveLog, [Line(liveStart.AddSeconds(2), 4242, "request-accepted"),
                    Line(liveStart.AddSeconds(3), 4242, "il-installed"), Line(liveStart.AddSeconds(4), 4242, "compiled")]);
                string reusedPid = Path.Combine(liveDir, "hwp-reused.log");
                File.WriteAllLines(reusedPid, [Line(liveStart.AddDays(-1), 4242, "compiled")]);
                string other = Path.Combine(liveDir, "hwp-other.log");
                File.WriteAllLines(other, [Line(liveStart.AddSeconds(2), 777, "compiled")]);
                for (int i = 0; i < 3; i++) File.WriteAllText(Path.Combine(liveDir, $"hwp-new-{i}.log"), "log");
                foreach (string old in new[] { liveLog, reusedPid, other }) File.SetLastWriteTimeUtc(old, now.AddDays(-30));
                RejitLog.Prune(liveDir, TimeSpan.FromDays(14), maxFiles: 2, now,
                    new Dictionary<int, DateTime> { [4242] = liveStart });
                h.Check("logs: prune keeps the log of a running Hangul past the retention limits",
                    File.Exists(liveLog) && !File.Exists(reusedPid) && !File.Exists(other));
                h.Check("logs: a running Hangul's kept log still reports its applied state",
                    RejitLog.ReadStatusForStart(RejitLog.ReadLines(liveLog), 4242, 0x06000244, liveStart) == RejitStatus.Applied);
                File.SetLastWriteTime(liveLog, liveStart.AddSeconds(4));
                for (int i = 0; i < RejitLog.MaxFiles; i++)
                {
                    string newer = Path.Combine(liveDir, $"hwp-unrelated-{i}.log");
                    File.WriteAllText(newer, Line(liveStart.AddSeconds(5), 777, "failed"));
                    File.SetLastWriteTime(newer, liveStart.AddSeconds(5));
                }
                h.Check("logs: status lookup includes a retained log beyond the newest 200",
                    RejitLog.ReadRunning(liveDir, 4242, 0x06000244, liveStart) == RejitStatus.Applied);
                h.Check("logs: unreadable start time keeps every log of that PID",
                    RejitLog.BelongsToRunningProcess(reusedPid, new Dictionary<int, DateTime> { [4242] = DateTime.MinValue }));

                // 런처가 로그를 읽는 동안에도 프로파일러(_SH_DENYNO)가 줄을 추가할 수 있어야 한다.
                using (var reading = new FileStream(liveLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    bool appended;
                    try
                    {
                        using var writer = new FileStream(liveLog, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                        writer.WriteByte((byte)'\n');
                        appended = true;
                    }
                    catch (IOException) { appended = false; }
                    h.Check("logs: an open status reader leaves the log appendable for the profiler", appended);
                }
                using (var writing = new FileStream(liveLog, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                {
                    h.Check("logs: the status reader can read while the profiler holds the log open",
                        RejitLog.ReadLines(liveLog).Count >= 3);
                }
                string forwarded = Path.Combine(liveDir, "hwp-forwarded.log");
                File.WriteAllText(forwarded, "log");
                RejitLog.TryDelete(forwarded);
                RejitLog.TryDelete(null);
                h.Check("logs: a forwarding launch's log is removed", !File.Exists(forwarded));

                string settingsDir = Path.Combine(dir, "settings");
                h.Check("detected path: empty by default", SaveHookSettings.ReadDetectedPathRaw(settingsDir) is null);
                SaveHookSettings.TryWriteDetectedPath(@"C:\Hnc\Hwp.exe", settingsDir);
                h.Check("detected path: round-trips and stays separate from manual selection",
                    SaveHookSettings.ReadDetectedPathRaw(settingsDir) == @"C:\Hnc\Hwp.exe" &&
                    SaveHookSettings.ReadSelectedPathRaw(settingsDir) is null);
                SaveHookSettings.TryWriteDetectedPath(null, settingsDir);
                h.Check("detected path: cleared", SaveHookSettings.ReadDetectedPathRaw(settingsDir) is null);

                // 다른 창이 설정을 쓰는 중(공유 위반)에도 OFF로 잘못 읽지 않는다.
                SaveHookSettings.WriteHookEnabled(true, settingsDir);
                var locked = new FileStream(SaveHookSettings.GetModeFilePath(settingsDir), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                _ = Task.Run(async () => { await Task.Delay(60); locked.Dispose(); });
                h.Check("settings: retries while another writer holds the file", SaveHookSettings.ReadHookEnabled(settingsDir));
                using (var lockedMode = new FileStream(SaveHookSettings.GetModeFilePath(settingsDir), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    bool reported = false;
                    try { SaveHookSettings.ReadHookEnabled(settingsDir); }
                    catch (IOException) { reported = true; }
                    h.Check("settings: sustained sharing violation does not turn off HWP mode", reported);
                }
                File.WriteAllText(SaveHookSettings.GetModeFilePath(settingsDir), "corrupt");
                h.Check("settings: corrupted mode is reported", !h.Try(() => SaveHookSettings.ReadHookEnabled(settingsDir)));

                // 감사 갭: 비정상 종료로 남은 설정 임시 파일은 다음 시작에서 정리된다. 최근 파일은 건드리지 않는다.
                string tempSettings = Path.Combine(dir, "temp-settings");
                Directory.CreateDirectory(tempSettings);
                string oldTemp = Path.Combine(tempSettings, "setting-abcdef1234567890abcdef1234567890.tmp");
                string freshTemp = Path.Combine(tempSettings, "setting-1234567890abcdef1234567890abcdef.tmp");
                string modeFile = Path.Combine(tempSettings, "save-mode.txt");
                File.WriteAllText(oldTemp, "stale");
                File.WriteAllText(freshTemp, "active");
                File.WriteAllText(modeFile, "on");
                DateTime reference = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);
                File.SetCreationTimeUtc(oldTemp, reference.AddDays(-2));
                File.SetCreationTimeUtc(freshTemp, reference.AddHours(-1));
                h.Check("settings: stale atomic-write leftovers are pruned",
                    SaveHookSettings.PruneTempFiles(tempSettings, TimeSpan.FromDays(1), reference) == 1 &&
                    !File.Exists(oldTemp) && File.Exists(freshTemp) && File.Exists(modeFile));
                h.Check("settings: prune on a missing directory succeeds quietly",
                    SaveHookSettings.PruneTempFiles(Path.Combine(dir, "never-created-settings")) == 0);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }

            int self = Environment.ProcessId;
            h.Check("processes: module probe finds a loaded module", HangulProcesses.HasModule(self, "kernel32.dll") == true);
            h.Check("processes: module probe reports a missing module", HangulProcesses.HasModule(self, "HwpSaveHookProfiler.dll") == false);
            if (Process.GetProcessesByName("Hwp").Length == 0)
            {
                h.Check("processes: no running Hangul -> None", HangulProcesses.GetState() == RunningHangulState.None);
            }
            // ISSUE-002: 동명 비한글 프로세스는 한글로 판정하지 않는다. 알 수 없으면 보수적으로 한글로 본다.
            h.Check("processes: unrelated executable is not Hangul",
                !HangulProcesses.LooksLikeHangulExecutable(Path.Combine(Environment.SystemDirectory, "notepad.exe")));
            h.Check("processes: unknown or missing path stays conservative",
                HangulProcesses.LooksLikeHangulExecutable(null) &&
                HangulProcesses.LooksLikeHangulExecutable(Path.Combine(Path.GetTempPath(), "hwp-save-hook-no-such-file.exe")));

            // ISSUE-002 게이트 수준 확인: 동명 비한글 프로세스가 떠 있어도 실행 검사가 통과한다.
            // 실제 한글이 떠 있으면 판정이 섞이므로 그때는 건너뛴다.
            bool genuineRunning = false;
            foreach (Process running in Process.GetProcessesByName("Hwp"))
            {
                using (running)
                {
                    if (HangulProcesses.LooksLikeHangulInstance(running)) { genuineRunning = true; break; }
                }
            }
            if (genuineRunning)
            {
                Console.WriteLine("  SKIP  processes: fake Hwp gate test (genuine Hangul running)");
            }
            else
            {
                string fakeDir = h.NewTempDir();
                Process? fake = null;
                bool gateOpen = false;
                try
                {
                    string fakePath = Path.Combine(fakeDir, "Hwp.exe");
                    File.Copy(Path.Combine(Environment.SystemDirectory, "timeout.exe"), fakePath);
                    fake = Process.Start(new ProcessStartInfo(fakePath, "/t 60 /nobreak")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    });
                    gateOpen = fake is not null && !SaveHookLauncher.IsHangulRunningInSession() &&
                        HangulProcesses.GetState() == RunningHangulState.None;
                }
                catch { gateOpen = false; }
                finally
                {
                    try
                    {
                        if (fake is not null)
                        {
                            if (!fake.HasExited) fake.Kill();
                            fake.WaitForExit(5000);
                            fake.Dispose();
                        }
                    }
                    catch { /* best effort */ }
                    try { Directory.Delete(fakeDir, recursive: true); } catch { /* best effort */ }
                }
                h.Check("processes: unrelated Hwp process does not block the gate", gateOpen);
            }
        }
    }
}
