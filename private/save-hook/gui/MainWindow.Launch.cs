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

/// <summary>MainWindow 분할: 한글 시작·모드·ReJIT 관찰.</summary>
public partial class MainWindow
{
        private async void Launch_Click(object sender, RoutedEventArgs e)
        {
            await Start(_useHook && _plan?.Hooked == true);
        }

        private bool RefreshMode()
        {
            bool previousCompatible = _allowCompatible;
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
            return _allowCompatible != previousCompatible;
        }

        private async Task RefreshPlanAsync(string hwpPath)
        {
            await RunOperation(async () =>
            {
                LaunchPlan updated = await HwpInstallations.InspectWithTimeoutAsync(_ => CreatePlan(hwpPath));
                ShowPlan(updated, _isManualPath);
            });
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
                await RefreshPlanAsync(current.HwpPath);
            }
            ActivityStatus.Text = selected
                ? "검증되지 않은 버전에도 시도합니다. 저장한 뒤 파일 형식을 꼭 확인하세요."
                : "검증된 한글 빌드에서만 HWP 저장 모드를 사용합니다.";
        }

        private async Task Start(bool useHook)
        {
            if (_plan is not LaunchPlan selected) return;
            await RunOperation(async () =>
            {
                ActivityStatus.Text = "한글을 시작하는 중입니다.";
                // 창을 열어 둔 사이 다른 런처에서 경로나 모드를 바꿨을 수 있다.
                bool expectedMode = _useHook;
                bool expectedCompatible = _allowCompatible;
                var (plan, changedPath, modeChanged) = await HwpInstallations.InspectWithTimeoutAsync(token =>
                {
                    bool savedMode = SaveHookSettings.ReadHookEnabled();
                    bool savedCompatible = SaveHookSettings.ReadCompatibleEnabled();
                    string? savedPath = SaveHookSettings.ReadSelectedPathRaw();
                    if (savedPath is not null && !FileIdentity.SameFile(savedPath, selected.HwpPath))
                        return ((LaunchPlan?)null, savedPath, false);
                    if (savedMode != expectedMode || savedCompatible != expectedCompatible)
                        return ((LaunchPlan?)null, (string?)null, true);
                    string? path = HwpInstallations.FindPreferred(selected.HwpPath, token);
                    if (path is null) throw new InvalidOperationException("선택한 한글 실행 파일을 찾을 수 없습니다.");
                    return ((LaunchPlan?)CreatePlan(path, forceNormal: !useHook), (string?)null, false);
                });
                if (changedPath is not null)
                {
                    ShowPlan(null, manual: false);
                    HwpPath.Text = changedPath;
                    throw new InvalidOperationException("지정한 한글 경로가 바뀌었습니다. [다시 찾기]를 누른 뒤 다시 시도하세요.");
                }
                if (modeChanged || plan is null)
                {
                    bool compatibleChanged = RefreshMode();
                    if (compatibleChanged)
                    {
                        LaunchPlan refreshed = await HwpInstallations.InspectWithTimeoutAsync(_ => CreatePlan(selected.HwpPath));
                        ShowPlan(refreshed, _isManualPath);
                    }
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
}
