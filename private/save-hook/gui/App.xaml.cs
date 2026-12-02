using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using HwpSaveHook.Launcher;
using HwpSaveHook.Launcher.Discovery;
using HwpSaveHook.Launcher.Execution;
using HwpSaveHook.Launcher.Inspection;
using HwpSaveHook.Launcher.Platform;
using HwpSaveHook.Launcher.Update;

namespace HwpSaveHook.Gui;

public partial class App : Application
{
    private async void App_Startup(object sender, StartupEventArgs e)
    {
        if (e.Args.Length > 0 && e.Args[0] == "--export-worker")
        {
            Shutdown(HwpxExport.RunWorker(e.Args));
            return;
        }

        if (e.Args.Length > 0 && e.Args[0] == "--smoke")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                string directory = AppDomain.CurrentDomain.BaseDirectory;
                if (!UpdateInstaller.CheckRuntimeFiles(directory))
                {
                    Shutdown(1);
                    return;
                }
                _ = new MainWindow(smoke: true);
                // TransparentRunner.RunAsync의 ConfigureAwait(false) 이후 스레드풀(MTA)에서
                // UI 스레드(STA)로 마샬링해 InstallationChoiceWindow를 생성할 수 있는지 검증한다.
                var interaction = new WpfTransparentInteraction(Dispatcher);
                await Task.Run(() => interaction.InvokeOnUi(() =>
                {
                    _ = new InstallationChoiceWindow(["Hwp 2022", "Hwp 2024"]);
                    return true;
                }));
                Shutdown(0);
            }
            catch (Exception)
            {
                Shutdown(1);
            }
            return;
        }

        if (e.Args.Length > 0 && e.Args[0] is "--apply-update" or "--recover-update")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Task.Run(() => ApplyUpdate(e.Args)));
            return;
        }

        string launcher = WindowsIntegration.GetCurrentLauncherExecutablePath();
        if (!UpdateInstaller.CanRelaunch(Path.GetDirectoryName(launcher)!))
        {
            try
            {
                using Process helper = UpdateInstaller.LaunchRecoveryHelper(launcher, e.Args);
                Shutdown(0);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                          System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                MessageBox.Show($"중단된 업데이트를 복구하지 못했습니다.\n{error.Message}", Title,
                    MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
            return;
        }

        var (isOpenMode, forwardedArgs) = SaveHookSettings.ParseOpenArgs(e.Args);
        if (!isOpenMode)
        {
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
            return;
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        int exitCode = await RunTransparentAsync(forwardedArgs);
        Shutdown(exitCode);
    }

    /// <summary>임시 폴더에 복사된 헬퍼로 실행될 때 설치 폴더를 교체한다.</summary>
    private static int ApplyUpdate(string[] args)
    {
        string? Value(string name)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }

        string? installDir = Value("--install-dir");
        if (installDir is null ||
            !int.TryParse(Value("--parent-pid"), NumberStyles.None, CultureInfo.InvariantCulture, out int parent) ||
            !long.TryParse(Value("--parent-start"), NumberStyles.None, CultureInfo.InvariantCulture, out long parentStart))
        {
            return 2;
        }

        string helper = WindowsIntegration.GetCurrentLauncherExecutablePath();
        bool recovering = args[0] == "--recover-update";
        int forwardIndex = Array.IndexOf(args, "--forward");
        string[] forwardedArgs = forwardIndex < 0 ? [] : args.Skip(forwardIndex + 1).ToArray();
        UpdateResult result;
        while (true)
        {
            result = recovering
                ? UpdateInstaller.RecoverAfterParentExit(helper, installDir, parent, parentStart)
                : UpdateInstaller.Apply(helper, installDir, parent, parentStart, SaveHookLauncher.IsHangulRunningInSession);
            if (result.Status is not ("failed" or "recovery-required")) break;

            if (!recovering)
            {
                MessageBox.Show(result.Message ?? "업데이트를 완료하지 못했습니다.", Title,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                break;
            }

            // 복구가 끝나야 문서를 열 수 있다. 한글을 닫고 다시 시도할 기회를 주고, 열려던 문서를 알려 준다.
            var (isOpenMode, documents) = SaveHookSettings.ParseOpenArgs(forwardedArgs);
            string pending = isOpenMode && documents.Length > 0
                ? $"\n\n열려던 문서: {string.Join(", ", documents)}\n복구가 끝나면 이 문서를 엽니다."
                : "";
            MessageBoxResult answer = MessageBox.Show(
                $"{result.Message ?? "중단된 업데이트를 복구하지 못했습니다."}{pending}\n\n한글을 닫은 뒤 [확인]을 누르면 다시 시도합니다.",
                Title, MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.OK) break;
        }
        // "failed"는 설치 파일을 바꾸기 전에 멈춘 경우다(한글 실행 중, 검증 실패 등). 이전 런처가 이미 종료됐으면
        // 그대로 다시 열어 사용자가 닫힌 런처를 직접 찾지 않게 한다. 이전 런처가 아직 살아 있으면(대기 시간 초과) 열지 않는다.
        bool unchangedAfterFailure = !recovering && result.Status == "failed" &&
                                     !UpdateInstaller.IsProcessRunning(parent, parentStart);
        if (args.Contains("--relaunch") &&
            (result.Status is ("applied" or "rolled-back" or "recovered") || unchangedAfterFailure) &&
            UpdateInstaller.CanRelaunch(installDir))
        {
            string launcher = Path.Combine(installDir, "HwpSaveHook.exe");
            try
            {
                string arguments = string.Join(" ", forwardedArgs.Select(UpdateInstaller.QuoteArgument));
                using Process? restarted = Process.Start(new ProcessStartInfo(launcher, arguments)
                    { UseShellExecute = false, WorkingDirectory = installDir });
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                MessageBox.Show($"업데이트 후 런처를 다시 열지 못했습니다.\n{launcher}\n{error.Message}",
                    "한글 HWP 저장 런처", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        return result.Status is "applied" or "recovered" || (recovering && result.Status == "rolled-back") ? 0 : 1;
    }

    private const string Title = "한글 HWP 저장 런처";

    /// <summary>투명 실행의 WPF 상호작용. 판정과 대기는 <see cref="TransparentRunner"/>가 맡는다.</summary>
    private sealed class WpfTransparentInteraction(Dispatcher dispatcher) : ITransparentInteraction
    {
        internal T InvokeOnUi<T>(Func<T> action) =>
            dispatcher.CheckAccess() ? action() : dispatcher.Invoke(action);

        public (bool Confirmed, string? SelectedPath) ChooseInstallation(IReadOnlyList<string> choices) =>
            InvokeOnUi(() =>
            {
                var choice = new InstallationChoiceWindow(choices);
                if (choice.ShowDialog() != true) return (false, (string?)null);
                return (true, choice.SelectedPath);
            });

        public bool ConfirmNormalMode(string detail) =>
            InvokeOnUi(() =>
                // 예: 한컴 자동 업데이트로 Hwp.exe 빌드가 바뀐 경우. 조용히 일반 모드로 열면 HWPX로 저장된다.
                MessageBox.Show(
                    "HWP 저장 모드를 적용할 수 없어 한글을 일반 모드로 엽니다.\n" +
                    "이 상태로 저장하면 HWPX(.hwpx)로 바뀔 수 있습니다.\n\n" +
                    $"사유: {detail}\n\n" +
                    "일반 모드로 열까요? 한글 HWP 저장 런처(HwpSaveHook.exe)를 열면 자세한 상태를 볼 수 있습니다.",
                    Title, MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK);

        public bool ConfirmUnverifiedRunning(string reason) =>
            InvokeOnUi(() =>
                MessageBox.Show(
                    $"{reason}\n그 한글 창에서 문서를 저장하면 HWPX(.hwpx)로 바뀔 수 있습니다. 그래도 문서를 열까요?",
                    Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
    }

    private async Task<int> RunTransparentAsync(string[] forwardedArgs)
    {
        TransparentResult result = await TransparentRunner.RunAsync(
            forwardedArgs, AppDomain.CurrentDomain.BaseDirectory, new WpfTransparentInteraction(Dispatcher));
        if (result.NoticeMessage is not null)
        {
            MessageBox.Show(result.NoticeMessage, result.NoticeTitle ?? Title,
                MessageBoxButton.OK, result.ExitCode == 1 ? MessageBoxImage.Error : MessageBoxImage.Warning);
        }
        return result.ExitCode;
    }
}
