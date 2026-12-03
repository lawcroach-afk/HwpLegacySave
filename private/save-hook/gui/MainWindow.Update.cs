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

/// <summary>MainWindow 분할: 업데이트·연동 상태.</summary>
public partial class MainWindow
{
        private async void Update_Click(object sender, RoutedEventArgs e)
        {
            if (_pendingUpdate is null)
            {
                await CheckForUpdate(userInitiated: true);
                return;
            }
            await InstallUpdate(_pendingUpdate);
        }

        private async Task CheckForUpdate(bool userInitiated, bool keepStatus = false)
        {
            if (!UpdateInstaller.IsConfigured)
            {
                if (userInitiated) ActivityStatus.Text = "이 빌드에는 업데이트 서명 키가 없어 자동 업데이트를 사용할 수 없습니다.";
                return;
            }

            // 시작 시 자동 확인은 다른 버튼을 잠그지 않는다(오프라인이면 요청 시한까지 걸릴 수 있다).
            if (_checkingUpdate)
            {
                if (userInitiated) ActivityStatus.Text = "이미 새 버전을 확인하는 중입니다.";
                return;
            }
            async Task Check(CancellationToken token)
            {
                _checkingUpdate = true;
                if (userInitiated) ActivityStatus.Text = "새 버전을 확인하는 중입니다.";
                try
                {
                    UpdateManifest? manifest = await Task.Run(() => UpdateInstaller.Check(token));
                    token.ThrowIfCancellationRequested();
                    _pendingUpdate = manifest;
                    UpdateButton.Content = manifest is null ? "업데이트 확인" : $"{FormatVersion(manifest.Version)} 설치";
                    if (!userInitiated && (_busy || keepStatus)) return; // 진행 중인 작업이나 직전 결과의 안내 문구를 덮지 않는다.
                    if (manifest is not null)
                    {
                        ActivityStatus.Text = $"새 버전 {FormatVersion(manifest.Version)}이 있습니다. '{UpdateButton.Content}'를 눌러 설치하세요.";
                    }
                    else if (userInitiated)
                    {
                        ActivityStatus.Text = "현재 최신 버전입니다.";
                    }
                }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
                catch (ManifestExpiredException error) when (!userInitiated)
                {
                    // 만료는 설정 문제가 아니라 방치하면 구버전에 머무르므로 한 번만 알린다.
                    if (!_busy && !keepStatus) ActivityStatus.Text = $"업데이트 정보를 확인할 수 없습니다. {error.Message}";
                }
                catch (Exception error) when (!userInitiated && error is IOException or InvalidDataException or FormatException
                                              or System.Security.Cryptography.CryptographicException or InvalidOperationException
                                              or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    // 시작 시 자동 확인 실패는 조용히 넘긴다(오프라인 등).
                }
                catch (Exception error) when (error is InvalidDataException or FormatException
                                              or System.Security.Cryptography.CryptographicException)
                {
                    ActivityStatus.Text = $"업데이트 정보를 확인할 수 없습니다. {error.Message}";
                }
                finally { _checkingUpdate = false; }
            }

            if (userInitiated) await RunCancellableOperation(Check);
            else await Check(_shutdown.Token);
        }

        private async Task InstallUpdate(UpdateManifest manifest)
        {
            string launcher = WindowsIntegration.GetCurrentLauncherExecutablePath();
            string installDir = Path.GetDirectoryName(launcher)!;
            if (!UpdateInstaller.CanWrite(installDir))
            {
                ActivityStatus.Text = "설치 폴더에 쓸 수 없어 자동 업데이트를 할 수 없습니다. 릴리스 페이지에서 새 ZIP을 받아 직접 교체하세요.";
                OpenUrl(UpdateInstaller.ReleasesUrl);
                return;
            }
            if (UpdateInstaller.CountOtherLauncherProcesses(launcher) > 0)
            {
                // 실행 중인 다른 런처의 EXE는 교체할 수 없어 다운로드 뒤 매번 롤백된다.
                ActivityStatus.Text = "같은 위치에서 실행 중인 다른 런처 창(또는 문서 열기 확인 창)이 있습니다. 모두 닫은 뒤 다시 설치하세요.";
                return;
            }

            var answer = MessageBox.Show(this,
                $"버전 {FormatVersion(manifest.Version)}을 내려받아 설치합니다.\n설치 중 런처가 닫혔다가 다시 열립니다. 열려 있는 한글은 먼저 저장하고 닫아 주세요.",
                "한글 HWP 저장 런처 업데이트", MessageBoxButton.OKCancel, MessageBoxImage.Information);
            if (answer != MessageBoxResult.OK) return;

            bool launched = false;
            await RunCancellableOperation(async token =>
            {
                if (SaveHookLauncher.IsHangulRunningInSession())
                {
                    ActivityStatus.Text = "한글이 실행 중입니다. 문서를 저장하고 한글을 닫은 뒤 다시 시도하세요.";
                    return;
                }
                ActivityStatus.Text = "새 버전을 내려받는 중입니다.";
                string work = await Task.Run(() => UpdateInstaller.Stage(manifest, token));
                token.ThrowIfCancellationRequested();
                using Process helper = UpdateInstaller.LaunchHelper(work, installDir, launcher, relaunch: true);
                launched = true;
            });
            if (launched) Application.Current.Shutdown();
        }

        private void OpenUrl(string url)
        {
            try
            {
                using Process? process = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException)
            {
                ActivityStatus.Text += $" ({url})";
            }
        }

        private void RefreshIntegrationStatus()
        {
            // 파일 연결 복구는 전역 뮤텍스를 잡을 수 있어 UI 스레드에서 최대 5초 멈출 수 있다.
            // 복구는 백그라운드에서 하고 컨트롤 갱신만 UI 스레드에서 한다. 읽기·쓰기·문구는 그대로 둔다.
            string launcherExe = WindowsIntegration.GetCurrentLauncherExecutablePath();
            _ = Task.Run(() =>
            {
                bool repaired = false;
                try
                {
                    // 연동을 켜 둔 사용자에게서 한컴 업데이트·기본 앱 변경으로 풀린 한글 문서 연결을 다시 감싼다.
                    repaired = WindowsIntegration.RepairFileAssociation(launcherExe);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException) { }
                Dispatcher.BeginInvoke(new Action(() => RefreshIntegrationControls(launcherExe, repaired)));
            });
        }

        private void RefreshIntegrationControls(string launcherExe, bool repaired)
        {
            if (repaired && !_busy) ActivityStatus.Text = "풀려 있던 한글 문서 더블클릭 연동을 다시 연결했습니다.";

            _shortcutState = WindowsIntegration.GetShortcutStatus(WindowsIntegration.GetDesktopShortcutPath(), launcherExe);
            _assocState = WindowsIntegration.GetFileAssociationStatus(launcherExe);
            bool optedIn = WindowsIntegration.IsFileAssociationOptedIn();

            ShortcutButton.Content = _shortcutState switch
            {
                IntegrationStatus.Enabled => "삭제",
                IntegrationStatus.PointsElsewhere => "다시 만들기",
                _ => "만들기"
            };
            ShortcutStatus.Text = _shortcutState switch
            {
                IntegrationStatus.Enabled => $"바탕화면에 '{WindowsIntegration.DefaultShortcutName}' 바로가기가 있습니다.",
                IntegrationStatus.PointsElsewhere => "다른 위치의 런처를 가리키고 있습니다. 다시 만들기로 갱신하세요.",
                _ => "바탕화면에 한글(HWP 저장) 실행 바로가기를 만듭니다."
            };

            _isUpdatingUi = true;
            try
            {
                AssocSwitch.IsChecked = _assocState == IntegrationStatus.Enabled ||
                                        (_assocState == IntegrationStatus.OtherDefaultApp && optedIn);
            }
            finally
            {
                _isUpdatingUi = false;
            }

            AssocStatus.Text = _assocState switch
            {
                IntegrationStatus.Enabled => "탐색기에서 한글 문서(.hwp·.hwpx 등)를 열 때 자동으로 HWP 저장 모드로 실행됩니다.",
                IntegrationStatus.PointsElsewhere => "다른 위치의 런처와 연결되어 있습니다. ON으로 바꾸면 현재 위치로 갱신됩니다.",
                IntegrationStatus.OtherDefaultApp =>
                    $"지금 .hwp 기본 앱이 한글이 아닌 '{WindowsIntegration.DescribeDefaultHwpApp() ?? "다른 앱"}'입니다. " +
                    "Windows 설정 > 앱 > 기본 앱에서 .hwp를 한글로 지정해야 더블클릭에 적용됩니다.",
                _ => "탐색기에서 한글 문서(.hwp·.hwpx 등)를 더블클릭할 때 자동으로 적용합니다."
            };
        }

        private void Shortcut_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            string shortcutPath = WindowsIntegration.GetDesktopShortcutPath();
            string launcherExe = WindowsIntegration.GetCurrentLauncherExecutablePath();

            try
            {
                if (_shortcutState == IntegrationStatus.Enabled)
                {
                    WindowsIntegration.RemoveShortcut(shortcutPath);
                    ActivityStatus.Text = "바탕화면 바로가기를 삭제했습니다.";
                }
                else
                {
                    WindowsIntegration.CreateShortcut(shortcutPath, launcherExe, _plan?.HwpPath);
                    ActivityStatus.Text = $"바탕화면에 '{WindowsIntegration.DefaultShortcutName}' 바로가기를 만들었습니다.";
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or System.Runtime.InteropServices.COMException)
            {
                ActivityStatus.Text = $"바탕화면 바로가기를 처리하지 못했습니다. {error.Message}";
            }

            RefreshIntegrationStatus();
        }

        private void AssocChanged(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingUi || _busy) return;
            bool enable = AssocSwitch.IsChecked == true;
            string launcherExe = WindowsIntegration.GetCurrentLauncherExecutablePath();

            try
            {
                if (enable)
                {
                    WindowsIntegration.EnableFileAssociation(launcherExe);
                    ActivityStatus.Text = "이제 탐색기에서 한글 문서를 더블클릭하면 자동으로 HWP 저장 모드가 적용됩니다.";
                }
                else
                {
                    WindowsIntegration.DisableFileAssociation();
                    ActivityStatus.Text = ".hwp 파일 더블클릭 연동을 해제하고 원래 한글 설정으로 복구했습니다.";
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException)
            {
                ActivityStatus.Text = $".hwp 파일 연결을 변경하지 못했습니다. {error.Message}";
            }

            RefreshIntegrationStatus();
        }
}
