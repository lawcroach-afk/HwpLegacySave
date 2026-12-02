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

/// <summary>MainWindow 분할: 설치 탐색·경로 지정.</summary>
public partial class MainWindow
{
        private async void Scan_Click(object sender, RoutedEventArgs e) => await Scan();

        private async void AutoPath_Click(object sender, RoutedEventArgs e) => await Scan(useAutomatic: true);

        private async void ApplyPath_Click(object sender, RoutedEventArgs e) => await SelectPath(HwpPath.Text);

        private async void HwpPath_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || _busy) return;
            e.Handled = true;
            await SelectPath(HwpPath.Text);
        }

        private void InstallationChoices_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_busy || InstallationChoices.SelectedItem is not string path) return;
            HwpPath.Text = path;
            ActivityStatus.Text = "[적용]을 누르면 이 경로를 저장합니다.";
        }

        private async void Browse_Click(object sender, RoutedEventArgs e)
        {
            var picker = new OpenFileDialog
            {
                Title = "한글 실행 파일 또는 바로가기 선택",
                Filter = "한글 실행 파일|Hwp.exe|바로가기|*.lnk",
                DereferenceLinks = false,
                CheckFileExists = true,
                InitialDirectory = Path.GetDirectoryName(_plan?.HwpPath),
            };
            if (picker.ShowDialog(this) == true)
                await SelectPath(picker.FileName);
        }

        private async void Folder_Click(object sender, RoutedEventArgs e)
        {
            using var picker = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "한글 설치 폴더를 선택하세요.",
                SelectedPath = Path.GetDirectoryName(_plan?.HwpPath) ?? "",
                ShowNewFolderButton = false,
            };
            if (picker.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                await SelectPath(picker.SelectedPath);
        }

        private async Task SelectPath(string input)
        {
            await RunOperation(async () =>
            {
                ActivityStatus.Text = "지정한 경로를 확인하는 중입니다.";
                var (matches, plan) = await HwpInstallations.InspectWithTimeoutAsync(token =>
                {
                    var paths = HwpInstallations.ResolveInput(input, token);
                    return (paths, paths.Count == 1 ? CreatePlan(paths[0]) : null);
                });
                if (plan is null)
                {
                    if (matches.Count > 1)
                        ShowPaths(matches, selectedPath: null);
                    HwpPath.Text = matches.Count > 1 ? input : _plan?.HwpPath ?? input;
                    ActivityStatus.Text = matches.Count == 0
                        ? "지정한 위치에서 실행 가능한 Hwp.exe를 찾지 못했습니다."
                        : "이 위치에 한글이 여러 개 있습니다. 목록에서 사용할 경로를 고르고 [적용]을 누르세요.";
                    return;
                }

                SaveHookSettings.WriteSelectedPath(plan.HwpPath);
                var previous = InstallationChoices.ItemsSource as string[] ?? [];
                ShowPaths(previous, plan.HwpPath);
                ShowPlan(plan, manual: true);
                ActivityStatus.Text = "이 경로를 저장했습니다. 바로가기와 문서 더블클릭에도 사용합니다.";
            });
        }

        private async Task Scan(bool useAutomatic = false)
        {
            await RunOperation(async () =>
            {
                ActivityStatus.Text = "설치된 한글을 탐색하는 중입니다.";
                string? stored;
                try { stored = useAutomatic ? null : SaveHookSettings.ReadSelectedPathRaw(); }
                catch (Exception error) when (error is IOException or InvalidDataException)
                {
                    ShowPlan(null, manual: false);
                    BuildStatus.Text = error.Message;
                    throw;
                }
                bool automatic = useAutomatic || SaveHookSettings.ReadAutomaticPathEnabled();
                LaunchPlan? manual = null;
                try
                {
                    if (stored is not null)
                        manual = await HwpInstallations.InspectWithTimeoutAsync(token =>
                        {
                            string? path = HwpInstallations.TryValidateSavedPath(stored, token);
                            return path is null ? null : CreatePlan(path);
                        });
                }
                finally
                {
                    if (stored is not null && manual is null)
                    {
                        ShowPlan(null, manual: false);
                        HwpPath.Text = stored;
                    }
                }
                if (manual is not null) ShowPlan(manual, manual: true);
                bool missingManual = stored is not null && manual is null;

                var (paths, plan, needsChoice) = await HwpInstallations.InspectWithTimeoutAsync(token =>
                {
                    var found = HwpInstallations.FindAll(token);
                    bool needsChoice = stored is null && HwpInstallations.RequiresPathChoice(found, automatic);
                    string? preferred = stored is null && !needsChoice ? HwpInstallations.ChoosePreferred(found, token) : null;
                    return (found, manual ?? (preferred is null ? null : CreatePlan(preferred)), needsChoice);
                });
                if (useAutomatic) SaveHookSettings.WriteAutomaticPath();
                ShowPaths(paths, plan?.HwpPath, showSingleCandidate: missingManual);
                if (missingManual)
                {
                    ActivityStatus.Text = "저장한 경로를 찾지 못했습니다. 목록에서 다시 지정하거나 [자동 선택]을 누르세요.";
                    return;
                }

                ShowPlan(plan, manual is not null);
                if (needsChoice)
                {
                    BuildStatus.Text = "한글이 여러 개 설치되어 있습니다. 목록에서 경로를 고른 뒤 [적용]을 누르거나 [자동 선택]을 누르세요.";
                    ActivityStatus.Text = "선택한 경로는 바로가기와 문서 더블클릭에도 사용합니다.";
                    return;
                }
                if (manual is null && automatic) SaveHookSettings.TryWriteDetectedPath(plan?.HwpPath);
                ActivityStatus.Text = plan is null
                    ? "한글 설치 폴더나 실행 파일을 직접 지정할 수 있습니다."
                    : DescribeRunningHangul(await Task.Run(HangulProcesses.GetState)) ?? "한글을 열 수 있습니다.";
            });
        }

        private void ShowPaths(IEnumerable<string> paths, string? selectedPath, bool showSingleCandidate = false)
        {
            string[] choices = selectedPath is null
                ? paths.ToArray()
                : paths.Concat(new[] { selectedPath }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            InstallationChoices.ItemsSource = choices;
            InstallationChoices.SelectedItem = choices.FirstOrDefault(path =>
                string.Equals(path, selectedPath, StringComparison.OrdinalIgnoreCase));
            InstallationChoices.Visibility = choices.Length > (showSingleCandidate ? 0 : 1) ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ShowPlan(LaunchPlan? plan, bool manual)
        {
            if (!string.Equals(_plan?.HwpPath, plan?.HwpPath, StringComparison.OrdinalIgnoreCase))
            {
                _observation?.Cancel();
                _observation = null;
                _logPath = null;
                LogButton.Visibility = Visibility.Collapsed;
                VerifyButton.Visibility = Visibility.Collapsed;
            }
            _plan = plan;
            _isManualPath = manual;
            HwpPath.Text = plan?.HwpPath ?? "";
            string status = DescribeBuild(plan);
            BuildStatus.Text = plan is null ? status : $"{(manual ? "직접 지정" : "자동 선택")} · {status}";
        }
}
