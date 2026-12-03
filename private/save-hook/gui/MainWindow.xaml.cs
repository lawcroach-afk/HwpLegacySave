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

/// <summary>MainWindow 분할: 셸(필드·생성·공통 표시·수명주기·작업 실행 기반).</summary>
public partial class MainWindow
{
        private LaunchPlan? _plan;
        private bool _isManualPath;
        private string? _logPath;
        private bool _useHook;
        private bool _allowCompatible;
        private UpdateManifest? _pendingUpdate;
        private bool _busy;
        private bool _isUpdatingUi;
        private IntegrationStatus _shortcutState;
        private IntegrationStatus _assocState;
        private CancellationTokenSource? _observation;

        private readonly CancellationTokenSource _shutdown = new();
        private bool _checkingUpdate;
        private bool _modeAvailable;
        private CancellationTokenSource? _cancellableOperation;
        private bool _closeAfterOperation;

        public MainWindow() : this(smoke: false) { }

        internal MainWindow(bool smoke)
        {
            InitializeComponent();
            if (smoke) return;
            HwpPath.TextChanged += (_, _) => UpdateButtons();
            RefreshMode();
            RefreshIntegrationStatus();
            ModeSwitch.Checked += ModeChanged;
            ModeSwitch.Unchecked += ModeChanged;
            AssocSwitch.Checked += AssocChanged;
            AssocSwitch.Unchecked += AssocChanged;
            CompatSwitch.Checked += CompatChanged;
            CompatSwitch.Unchecked += CompatChanged;
            VersionText.Text = $"버전 {FormatVersion(UpdateInstaller.CurrentVersion)}";
            Activated += async (_, _) =>
            {
                if (_busy) return;
                bool compatibleChanged = RefreshMode();
                RefreshIntegrationStatus();
                if (compatibleChanged && _plan is LaunchPlan current)
                {
                    await RefreshPlanAsync(current.HwpPath);
                }
            };
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            string installDirectory = AppDomain.CurrentDomain.BaseDirectory;
            _ = Task.Run(() => UpdateInstaller.CleanupAfterStart(installDirectory));
            _ = Task.Run(HwpxExport.CleanupAbandonedExports);
            _ = Task.Run(() => SaveHookSettings.PruneTempFiles());
            await Scan();
            UpdateResult? previous = UpdateInstaller.ConsumeResult(installDirectory);
            if (previous is not null)
            {
                ActivityStatus.Text = previous.Status == "applied"
                    ? $"{previous.Version} 버전으로 업데이트했습니다."
                    : $"업데이트를 완료하지 못했습니다. {previous.Message}";
            }
            // 직전 업데이트 결과를 보여 준 경우에도 새 버전 확인은 한다. 버튼만 바꾸고 결과 문구는 덮지 않는다.
            await CheckForUpdate(userInitiated: false, keepStatus: previous is not null);
        }

        private static string DescribeBuild(LaunchPlan? plan) => SaveHookLauncher.DescribePlan(plan);

        /// <summary>실행 중인 한글의 HWP 저장 모드 적용 여부 안내. 실행 중인 한글이 없으면 null.</summary>
        private static string? DescribeRunningHangul(RunningHangulState state) => state switch
        {
            RunningHangulState.AllHooked =>
                "HWP 저장 모드로 실행 중인 한글이 있습니다. 그 창에서 문서를 열고 저장하면 됩니다.",
            RunningHangulState.SomeUnhooked =>
                "HWP 저장 모드 없이 실행된 한글이 있습니다(시작 메뉴·작업 표시줄 등으로 연 경우). " +
                "그 창에서 저장하면 HWPX로 바뀔 수 있으니 문서를 저장하고 한글을 모두 닫은 뒤 이 창에서 다시 여세요.",
            RunningHangulState.Pending =>
                "실행 중인 한글에서 HWP 저장 모드를 요청했습니다. 첫 저장 후 적용 여부를 확인할 수 있습니다.",
            RunningHangulState.Unknown =>
                "실행 중인 한글의 HWP 저장 모드를 확인할 수 없습니다. 문서를 저장하고 종료한 뒤 이 창에서 열어 주세요.",
            _ => null,
        };

        private static string FormatVersion(Version version) =>
            version.Build > 0 || version.Revision <= 0 ? version.ToString(3) : version.ToString();

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (_cancellableOperation is null) return;
            e.Cancel = true;
            _closeAfterOperation = true;
            _cancellableOperation.Cancel();
        }

        protected override void OnClosed(EventArgs e)
        {
            _observation?.Cancel();
            _shutdown.Cancel();
            base.OnClosed(e);
        }

        private void CancelOperation_Click(object sender, RoutedEventArgs e) => _cancellableOperation?.Cancel();

        private async Task RunCancellableOperation(Func<CancellationToken, Task> action)
        {
            await RunOperation(async () =>
            {
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                _cancellableOperation = cancellation;
                CancelOperationButton.Visibility = Visibility.Visible;
                try { await action(cancellation.Token); }
                catch (OperationCanceledException error) when (cancellation.IsCancellationRequested)
                {
                    if (!_shutdown.IsCancellationRequested)
                        ActivityStatus.Text = error is HwpxExportCanceledException ? error.Message : "작업을 취소했습니다.";
                }
                finally
                {
                    _cancellableOperation = null;
                    CancelOperationButton.Visibility = Visibility.Collapsed;
                    if (_closeAfterOperation) _ = Dispatcher.BeginInvoke(new Action(Close));
                }
            });
        }

        private async Task RunOperation(Func<Task> action)
        {
            if (_busy) return;
            _busy = true;
            UpdateButtons();
            try { await action(); }
            catch (HangulAlreadyRunningException)
            {
                ActivityStatus.Text = DescribeRunningHangul(await Task.Run(HangulProcesses.GetState))
                                      ?? "실행 중인 한글을 종료한 뒤 다시 시도하세요.";
            }
            catch (TimeoutException)
            {
                ActivityStatus.Text = "한글 설치 경로 확인이 지연됐습니다. [파일 선택…]으로 Hwp.exe를 직접 지정하거나 [다시 찾기]를 누르세요.";
            }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException
                                          or Win32Exception or InvalidOperationException or InvalidDataException or NotSupportedException or SecurityException)
            {
                ActivityStatus.Text = error.Message;
            }
            finally
            {
                _busy = false;
                UpdateButtons();
            }
        }

        private void UpdateButtons()
        {
            VerifyButton.IsEnabled = !_busy;
            LaunchButton.IsEnabled = !_busy && _modeAvailable && _plan is not null &&
                string.Equals(HwpPath.Text, _plan.HwpPath, StringComparison.OrdinalIgnoreCase);
            LaunchButton.Content = !_useHook || _plan?.Hooked == false ? "일반 모드로 열기" : "한글 열기";
            ModeSwitch.IsEnabled = !_busy;
            ScanButton.IsEnabled = !_busy;
            BrowseButton.IsEnabled = !_busy;
            FolderButton.IsEnabled = !_busy;
            AutoPathButton.IsEnabled = !_busy;
            ApplyPathButton.IsEnabled = !_busy;
            HwpPath.IsEnabled = !_busy;
            InstallationChoices.IsEnabled = !_busy;
            ShortcutButton.IsEnabled = !_busy;
            AssocSwitch.IsEnabled = !_busy;
            CompatSwitch.IsEnabled = !_busy;
            UpdateButton.IsEnabled = !_busy;
            ExportButton.IsEnabled = !_busy;
        }
}
