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

/// <summary>회귀: 시작 감지·런처 중복·복구·토큰 캐시 (원본 Program.cs 2043-2126에서 분리).</summary>
internal static class RegressionTests
{
    public static async Task RunAsync(TestHarness h)
    {
        // --- ISSUE-001: 막 시작된 한글 감지 ---
        {
            string selfName = Process.GetCurrentProcess().ProcessName;
            using Process young = h.StartSelf("--self-sleep");
            try
            {
                h.Check("starting: a process started moments ago is detected",
                    HangulProcesses.HasStartingInstance(TimeSpan.FromSeconds(30), selfName, _ => true));
                h.Check("starting: a zero-length window detects nothing",
                    !HangulProcesses.HasStartingInstance(TimeSpan.Zero, selfName, _ => true));
                h.Check("starting: processes that do not look like Hangul are ignored",
                    !HangulProcesses.HasStartingInstance(TimeSpan.FromSeconds(30), selfName, _ => false));
            }
            finally
            {
                if (!young.HasExited) young.Kill();
            }
        }

        // --- ISSUE-002: 같은 설치 폴더의 다른 런처 프로세스 ---
        {
            string selfPath = Environment.ProcessPath!;
            string selfName = Process.GetCurrentProcess().ProcessName;
            int baseline = UpdateInstaller.CountOtherLauncherProcesses(selfPath, selfName);
            using Process other = h.StartSelf("--self-sleep");
            try
            {
                h.Check("update: another launcher process from the same executable is found",
                    UpdateInstaller.CountOtherLauncherProcesses(selfPath, selfName) >= baseline + 1);
                string elsewhere = Path.Combine(Path.GetTempPath(), "not-installed-" + Guid.NewGuid().ToString("N"), "HwpSaveHook.exe");
                h.Check("update: launchers from other folders are not counted",
                    UpdateInstaller.CountOtherLauncherProcesses(elsewhere, selfName) == 0);
            }
            finally
            {
                if (!other.HasExited) other.Kill();
                other.WaitForExit(5000);
            }
            h.Check("update: the current process alone is not counted as another launcher",
                UpdateInstaller.CountOtherLauncherProcesses(selfPath, selfName) <= baseline);
        }

        // --- 복구 도우미: .config 누락 허용 및 시작 실패 시 작업 폴더 정리 ---
        {
            string dir = h.NewTempDir();
            try
            {
                string root = Path.Combine(dir, "updates");
                string missingLauncher = Path.Combine(dir, "missing", "HwpSaveHook.exe");
                bool failed = false;
                try { using Process? _ = UpdateInstaller.LaunchRecoveryHelper(missingLauncher, [], root); }
                catch (IOException) { failed = true; }
                h.Check("recovery helper: a failed start leaves no recovery folder behind",
                    failed && (!Directory.Exists(root) || Directory.GetDirectories(root, "recovery-*").Length == 0));

                string launcher = Path.Combine(dir, "install", "HwpSaveHook.exe");
                Directory.CreateDirectory(Path.GetDirectoryName(launcher)!);
                File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), launcher);
                bool startedWithoutConfig = false;
                using (Process helper = UpdateInstaller.LaunchRecoveryHelper(launcher, [], root))
                {
                    helper.WaitForExit(5000);
                    startedWithoutConfig = true;
                }
                string[] folders = Directory.GetDirectories(root, "recovery-*");
                h.Check("recovery helper: starts even when .config is missing from an interrupted update",
                    startedWithoutConfig && folders.Length == 1 &&
                    File.Exists(Path.Combine(folders[0], "HwpSaveHook.exe")) &&
                    !File.Exists(Path.Combine(folders[0], "HwpSaveHook.exe.config")));
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

        // --- 실행 중 한글 상태 조회: 대상 토큰은 파일이 바뀔 때만 다시 분석한다 ---
        {
            string dir = h.NewTempDir();
            try
            {
                string hwp = Path.Combine(dir, "Hwp.exe");
                File.WriteAllText(hwp, "v1");
                int inspections = 0;
                int? Inspect(string _) { inspections++; return 0x06000123; }
                int? first = HangulProcesses.TargetTokenFor(hwp, Inspect);
                int? second = HangulProcesses.TargetTokenFor(hwp, Inspect);
                h.Check("token cache: repeated state checks reuse the analysed token",
                    first == 0x06000123 && second == first && inspections == 1);
                File.WriteAllText(hwp, "version two");
                HangulProcesses.TargetTokenFor(hwp, Inspect);
                h.Check("token cache: a changed executable is analysed again", inspections == 2);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

                await Task.CompletedTask;
    }
}
