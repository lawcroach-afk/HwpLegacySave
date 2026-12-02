using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HwpSaveHook.Launcher;
using HwpSaveHook.Launcher.Discovery;
using HwpSaveHook.Launcher.Execution;
using HwpSaveHook.Launcher.Inspection;
using HwpSaveHook.Launcher.Platform;
using HwpSaveHook.Launcher.Update;
using Microsoft.Win32;

namespace HwpSaveHook.Gui;

/// <summary>MainWindow 분할: 내보내기·형식 확인·로그.</summary>
public partial class MainWindow
{
        private async void Export_Click(object sender, RoutedEventArgs e)
        {
            var source = new OpenFileDialog
            {
                Title = "내보낼 HWPX 문서 선택",
                Filter = "한글 표준 문서|*.hwpx",
                CheckFileExists = true,
            };
            if (source.ShowDialog(this) != true) return;

            var destination = new SaveFileDialog
            {
                Title = "새 HWP 파일로 내보내기",
                Filter = "한글 문서|*.hwp",
                DefaultExt = ".hwp",
                FileName = Path.GetFileNameWithoutExtension(source.FileName),
                InitialDirectory = Path.GetDirectoryName(source.FileName),
                OverwritePrompt = false,
            };
            if (destination.ShowDialog(this) != true) return;

            await RunCancellableOperation(async token =>
            {
                ActivityStatus.Text = "HWP로 내보내는 중입니다. 한글에서 파일 접근을 물으면 허용하세요.";
                HwpxExportResult result;
                try
                {
                    var worker = new ProcessStartInfo(WindowsIntegration.GetCurrentLauncherExecutablePath());
                    result = await HwpxExport.ExportAsync(source.FileName, destination.FileName, worker, token);
                }
                catch (HangulAlreadyRunningException)
                {
                    ActivityStatus.Text = "열려 있는 문서를 저장하고 한글을 모두 닫은 뒤 내보내기를 다시 시도하세요.";
                    return;
                }
                catch (InvalidDataException error)
                {
                    ActivityStatus.Text = error.Message;
                    return;
                }
                string engine = result.Version is null ? "한글 오토메이션 버전을 확인할 수 없습니다." : $"한글 오토메이션 {result.Version}";
                ActivityStatus.Text = $"HWP 파일을 저장했습니다. {destination.FileName}\n{engine}";
                if (result.CleanupWarning is not null) ActivityStatus.Text += $"\n{result.CleanupWarning}";
            });
        }

        private async void Verify_Click(object sender, RoutedEventArgs e)
        {
            var picker = new OpenFileDialog
            {
                Title = "저장한 파일 형식 확인",
                Filter = "한글 문서|*.hwp;*.hwpx|모든 파일|*.*",
                CheckFileExists = true
            };
            if (picker.ShowDialog(this) != true) return;
            await RunCancellableOperation(async token =>
            {
                ActivityStatus.Text = "저장한 파일의 형식을 확인하는 중입니다.";
                try
                {
                    SavedFileCheck result = await HwpInstallations.InspectWithTimeoutAsync(
                        _ => SavedFileInspector.Inspect(picker.FileName), cancellationToken: token);
                    token.ThrowIfCancellationRequested();
                    ActivityStatus.Text = result.Note;
                }
                catch (TimeoutException)
                {
                    ActivityStatus.Text = "파일 형식 확인이 지연됐습니다. 파일에 접근할 수 있는지 확인한 뒤 다시 시도하세요.";
                }
            });
        }

        private void Log_Click(object sender, RoutedEventArgs e)
        {
            if (_logPath is null) return;
            try
            {
                using Process? process = Process.Start(new ProcessStartInfo(_logPath) { UseShellExecute = true });
            }
            catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException)
            {
                ActivityStatus.Text = $"실행 로그를 열지 못했습니다. {error.Message}";
            }
        }
}
