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

public partial class MainWindow : Window
{
    private LaunchPlan? _plan;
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
        Activated += (_, _) =>
        {
            if (!_busy)
            {
                RefreshMode();
                RefreshIntegrationStatus();
            }
        };
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        string installDirectory = AppDomain.CurrentDomain.BaseDirectory;
        _ = Task.Run(() => UpdateInstaller.CleanupAfterStart(installDirectory));
        _ = Task.Run(HwpxExport.CleanupAbandonedExports);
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
        HwpPath.Text = plan?.HwpPath ?? "";
        string status = DescribeBuild(plan);
        BuildStatus.Text = plan is null ? status : $"{(manual ? "직접 지정" : "자동 선택")} · {status}";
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

    private async void Launch_Click(object sender, RoutedEventArgs e)
    {
        await Start(_useHook && _plan?.Hooked == true);
    }

    private void RefreshMode()
    {
        _isUpdatingUi = true;
        try
        {
            try
            {
                _useHook = SaveHookSettings.ReadHookEnabled();
                _modeAvailable = true;
                ModeSwitch.IsChecked = _useHook;
                ModeSettingStatus.Text = "바로가기나 문서 더블클릭 실행에도 이 설정이 적용됩니다.";
            }
            catch (Exception error) when (error is IOException or InvalidDataException)
            {
                _modeAvailable = false;
                ModeSettingStatus.Text = error.Message;
            }
            _allowCompatible = SaveHookSettings.ReadCompatibleEnabled();
            CompatSwitch.IsChecked = _allowCompatible;
        }
        finally
        {
            _isUpdatingUi = false;
        }
        UpdateButtons();
    }

    private void ModeChanged(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;
        bool selected = ModeSwitch.IsChecked == true;
        if (_modeAvailable && selected == _useHook) return;

        try
        {
            SaveHookSettings.WriteHookEnabled(selected);
            _useHook = selected;
            _modeAvailable = true;
            ModeSettingStatus.Text = "바로가기나 문서 더블클릭 실행에도 이 설정이 적용됩니다.";
            ActivityStatus.Text = selected
                ? "다음 실행부터 HWP 저장 모드를 사용합니다."
                : "다음 실행부터 일반 모드를 사용합니다.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            _isUpdatingUi = true;
            try { ModeSwitch.IsChecked = _useHook; }
            finally { _isUpdatingUi = false; }
            ActivityStatus.Text = $"실행 모드를 저장하지 못했습니다. {error.Message}";
        }
        UpdateButtons();
    }

    private async void CompatChanged(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;
        bool selected = CompatSwitch.IsChecked == true;
        if (selected == _allowCompatible) return;

        try
        {
            SaveHookSettings.WriteCompatibleEnabled(selected);
            _allowCompatible = selected;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            _isUpdatingUi = true;
            try { CompatSwitch.IsChecked = _allowCompatible; }
            finally { _isUpdatingUi = false; }
            ActivityStatus.Text = $"설정을 저장하지 못했습니다. {error.Message}";
            return;
        }

        if (_plan is LaunchPlan current)
        {
            await RunOperation(async () =>
            {
                _plan = await HwpInstallations.InspectWithTimeoutAsync(_ => CreatePlan(current.HwpPath));
                BuildStatus.Text = DescribeBuild(_plan);
            });
        }
        ActivityStatus.Text = selected
            ? "검증되지 않은 버전에도 시도합니다. 저장한 뒤 파일 형식을 꼭 확인하세요."
            : "검증된 한글 빌드에서만 HWP 저장 모드를 사용합니다.";
    }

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
        string launcherExe = WindowsIntegration.GetCurrentLauncherExecutablePath();
        bool repaired = false;
        try
        {
            // 연동을 켜 둔 사용자에게서 한컴 업데이트·기본 앱 변경으로 풀린 한글 문서 연결을 다시 감싼다.
            repaired = WindowsIntegration.RepairFileAssociation(launcherExe);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException) { }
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

    private async Task Start(bool useHook)
    {
        if (_plan is not LaunchPlan selected) return;
        await RunOperation(async () =>
        {
            ActivityStatus.Text = "한글을 시작하는 중입니다.";
            // 창을 열어 둔 사이 다른 런처에서 경로나 모드를 바꿨을 수 있다.
            bool expectedMode = _useHook;
            var (plan, changedPath) = await HwpInstallations.InspectWithTimeoutAsync(token =>
            {
                bool savedMode = SaveHookSettings.ReadHookEnabled();
                string? savedPath = SaveHookSettings.ReadSelectedPathRaw();
                if (savedPath is not null && !FileIdentity.SameFile(savedPath, selected.HwpPath))
                    return ((LaunchPlan?)null, savedPath);
                if (savedMode != expectedMode)
                    return ((LaunchPlan?)null, (string?)null);
                string? path = HwpInstallations.FindPreferred(selected.HwpPath, token);
                if (path is null) throw new InvalidOperationException("선택한 한글 실행 파일을 찾을 수 없습니다.");
                return ((LaunchPlan?)CreatePlan(path, forceNormal: !useHook), (string?)null);
            });
            if (changedPath is not null)
            {
                ShowPlan(null, manual: false);
                HwpPath.Text = changedPath;
                throw new InvalidOperationException("지정한 한글 경로가 바뀌었습니다. [다시 찾기]를 누른 뒤 다시 시도하세요.");
            }
            if (plan is null)
            {
                RefreshMode();
                throw new InvalidOperationException("HWP 저장 모드 설정이 바뀌었습니다. 스위치를 확인한 뒤 다시 시도하세요.");
            }
            _logPath = null;
            LogButton.Visibility = Visibility.Collapsed;
            VerifyButton.Visibility = Visibility.Collapsed;
            if (useHook && !plan.Hooked)
            {
                _plan = plan;
                BuildStatus.Text = DescribeBuild(plan);
                ActivityStatus.Text = "한글을 시작하지 않았습니다.";
                return;
            }

            string? log = useHook ? RejitLog.NewPath() : null;
            Process process = await Task.Run(() => UpdateTransaction.UseRuntimeFiles(AppDomain.CurrentDomain.BaseDirectory,
                () => SaveHookLauncher.Launch(plan, profilerLog: log)));
            if (log is null)
            {
                using (process)
                {
                    ActivityStatus.Text = await Task.Run(() => process.WaitForExit(300))
                        ? "시작한 한글 프로세스가 바로 종료됐습니다."
                        : "한글을 일반 모드로 시작했습니다.";
                }
                return;
            }

            ActivityStatus.Text = "한글이 시작됐습니다. HWP 저장 준비를 확인하는 중입니다.";
            _observation?.Cancel();
            var observation = new CancellationTokenSource();
            _observation = observation;
            bool continueObserving = false;
            try
            {
                RejitStatus status = await RejitLog.WaitAsync(process, log, waitForCompilation: false,
                    timeout: TimeSpan.FromSeconds(6), cancellationToken: observation.Token, targetToken: plan.TargetToken);
                ShowRejitStatus(status, log);
                continueObserving = status is RejitStatus.RequestAccepted or RejitStatus.NotObserved;
                if (continueObserving) _ = ObserveCompilation(process, log, observation, plan.TargetToken);
            }
            catch (OperationCanceledException) when (observation.IsCancellationRequested) { }
            finally
            {
                if (!continueObserving) EndObservation(process, observation);
            }
        });
    }

    private LaunchPlan CreatePlan(string path, bool forceNormal = false) =>
        SaveHookLauncher.CreatePlan(path, SaveHookLauncher.DefaultProfilerPath, SaveHookLauncher.ProfilerClsid,
            ClrKind.NetFramework, SaveHookLauncher.DefaultExpectedSha256, forceRunWithoutHook: forceNormal,
            allowCompatible: _allowCompatible);

    private async Task ObserveCompilation(Process process, string log, CancellationTokenSource observation, int targetToken)
    {
        try
        {
            RejitStatus status = await RejitLog.WaitAsync(process, log, waitForCompilation: true, timeout: null,
                cancellationToken: observation.Token, targetToken: targetToken);
            if (_observation == observation && !observation.IsCancellationRequested) ShowRejitStatus(status, log);
        }
        catch (OperationCanceledException) when (observation.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            if (_observation == observation) ActivityStatus.Text = $"HWP 저장 상태를 확인하지 못했습니다. {error.Message}";
        }
        finally { EndObservation(process, observation); }
    }

    private void EndObservation(Process process, CancellationTokenSource observation)
    {
        if (_observation == observation) _observation = null;
        observation.Dispose();
        process.Dispose();
    }

    private void ShowRejitStatus(RejitStatus status, string log)
    {
        _logPath = File.Exists(log) ? log : null;
        LogButton.Visibility = _logPath is null ? Visibility.Collapsed : Visibility.Visible;
        VerifyButton.Visibility = LogButton.Visibility;
        ActivityStatus.Text = status switch
        {
            RejitStatus.RequestAccepted => "HWP 저장 요청이 접수됐습니다. 첫 저장에서 적용 결과를 확인합니다.",
            RejitStatus.Applied => "이 한글 프로세스에 HWP 저장 모드가 적용됐습니다.",
            RejitStatus.Failed => "HWP 저장 모드 적용에 실패했습니다. 실행 로그와 실제 저장 형식을 확인하세요.",
            RejitStatus.ProcessExited => "시작한 한글이 HWP 저장 모드 적용 확인 전에 종료됐습니다.",
            _ => "HWP 저장 모드가 아직 확인되지 않았습니다. 한글의 저장 형식을 확인하세요."
        };
    }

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
