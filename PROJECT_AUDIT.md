# Project Audit

> **감사 기준 시점:** 2026-12-02 (대상 저장소: `d:\twbeatles-repos\HwpLegacySave-clean`, 기준 커밋 `6ea0488`, 제품 버전 `1.4.4`)  
> **감사 원칙:** 코드 수정 없이 기능 구현·런타임 안정성 관점에서 CodeGraph 구조 분석, 전체 프로덕션 소스 직접 열람, 반증 확인, 기존 테스트 스위트 및 `.NET Framework 4.8` 런타임 검증을 수행함.
>
> **후속 조치 완료 (v1.4.5):** 본 감사 완료 후 아래 Phase 1~3 전체 수정 사항(`ISSUE-001`~`006`, 잠재 기능 격차 1~7, 문서·주석 불일치 1~4)을 코드와 워크플로에 모두 반영했습니다. `Build-Local.ps1` 전체 빌드·x86 프로파일러 `InstantiateProbe`(비대상 `CANCEL_ACTIVATION` 포함)·확장 `--smoke`(MTA→STA `Dispatcher` 마샬링)·자체 테스트 **293/293 통과(0 실패)** 및 `.NET Framework 4.8` 런타임 `PruneStaging` 검증을 마쳤습니다. (아래 본문은 감사 시점의 원본 기록입니다.)

---

## 1. Executive Summary

* **프로젝트 전체 상태:** 전반적으로 방어적 설계 수준이 매우 높다. 파일 해시·메타데이터·IL 지문 기반 2중 게이트, 세션/설치 폴더 잠금, 저널 기반 업데이트 트랜잭션 및 롤백, 격리 워커 기반 HWPX 내보내기, 레지스트리 백업/복구 등 핵심 안전장치가 체계적으로 구현되어 있다. 그러나 최근 Phase 3 구조 리팩터링(커밋 `3913b5a`) 과정에서 도입된 **WPF STA 스레드 위반 회귀 버그**와 네이티브 프로파일러 종료 경합, 복구 도우미 시작 예외, 다중 창 설정 동기화 누락 등 기능·런타임 안정성 이슈가 확인되었다.
* **전체 위험도:** **Medium-High** (핵심 저장 유지 로직과 파일 무결성 보호는 견고하나, 다중 설치 PC의 투명 실행이 확정적으로 실패하는 회귀 결함과 네이티브 종료 경합이 존재함)
* **가장 중요한 문제 5개:**
  1. **[ISSUE-001] (High / Confirmed):** 투명 실행(`--open`)에서 다중 한글 설치 선택 창(`InstallationChoiceWindow`) 호출 시 `TransparentRunner.RunAsync`의 `.ConfigureAwait(false)`로 인해 스레드풀 MTA 스레드에서 WPF `Window`를 생성하여 `InvalidOperationException`(STA 스레드 필요)으로 매번 실행이 실패함.
  2. **[ISSUE-002] (High / Likely):** 네이티브 x86 CLR 프로파일러(`HwpSaveHookProfiler.cpp`)의 `Shutdown()`이 ReJIT 워커 스레드(`RequestOnWorker`)의 완료를 동기화하지 않고 즉시 반환해, 문서 전달 직후 빠르게 종료되는 `Hwp.exe`에서 무효화된 `ICorProfilerInfo4` 접근/해제 경합이 발생할 수 있음.
  3. **[ISSUE-003] (Medium / Confirmed):** 업데이트 복구 도우미 시작(`UpdateInstaller.LaunchRecoveryHelper`)이 `HwpSaveHook.exe.config` 존재를 확인하지 않고 무조건 복사해, `.config`가 누락/손상된 중단 상태에서 자동 복구 진입 자체가 차단됨.
  4. **[ISSUE-004] (Medium / Confirmed):** 다른 창에서 `compatible-mode`를 변경한 뒤 기존 GUI 창이 다시 활성화되면 `RefreshMode()`가 `CompatSwitch` UI만 갱신하고 `_plan`을 재계산하지 않아, 스위치는 ON인데 한글이 일반 모드(`forceNormal: true`)로 실행되는 불일치가 발생함.
  5. **[ISSUE-005] (Medium / Likely):** 탐색기에서 여러 문서를 동시에 열 때 `UpdateTransaction.UseRuntimeFiles`의 설치 폴더 잠금(`.hwpsavehook-update.lock`, 3초 제한) 경합 시 `TransparentRunner`가 재시도하지 않고 `IOException`으로 즉시 실패함.
* **데이터 손상/유실 가능성 여부:** **낮음(제한적).**
  * 설치된 `Hwp.exe` 바이너리와 시스템 파일은 디스크에서 수정하지 않으며(메모리 내 CLR ReJIT만 사용), HWPX 내보내기는 임시 파일 검증 후 비덮어쓰기 `File.Move`로 게시하고, 업데이트 교체는 저널·백업·스모크 테스트를 거친다.
  * 다만 `[ISSUE-004]` 상황에서 사용자가 실험 모드가 켜진 것으로 오인해 일반 모드로 저장하면 의도와 달리 `.hwpx`로 저장될 수 있으며, `[ISSUE-003]`은 중단된 업데이트의 자동 복구를 방해한다.
* **가장 먼저 수정해야 할 영역:**
  1. `TransparentRunner.cs` / `App.xaml.cs`의 `WpfTransparentInteraction.ChooseInstallation` STA 스레드 마샬링 수정 (`[ISSUE-001]`)
  2. `HwpSaveHookProfiler.cpp`의 `Shutdown()`–`RequestOnWorker` 수명 및 `ICorProfilerInfo4` 접근 동기화 (`[ISSUE-002]`)
  3. `UpdateInstaller.LaunchRecoveryHelper`의 `.config` 조건부 복사 보완 및 `net48` GUI 회귀 테스트 추가 (`[ISSUE-003]`)

---

## 2. Project Understanding

`README.md`, `docs/BUILD.md`, `docs/VERSION-COMPATIBILITY.md`, `updates/README.md`, `.csproj` 및 CodeGraph MCP 분석 결과를 바탕으로 정리한다. (`CLAUDE.md`, `AGENTS.md`는 저장소에 존재하지 않음.)

* **프로젝트 목적:** 교육기관용·공공기관용 한글(실기 검증: 한글 2022 교육기관용 `12.0.0.4645` x86, 그 외 구조 호환 빌드는 실험 모드)에서 디스크 바이너리를 수정하지 않고 런타임 CLR ReJIT 프로파일러를 연결해 `Hwp.HwpFrame::ConvertToHwpxPath(ref string, ref string)`가 `false`를 반환하도록 함으로써 `.hwp` 저장을 유지하고, 기존 `.hwpx` 문서를 한글 COM 오토메이션으로 `.hwp`로 내보내는 Windows 전용 도구.
* **주요 Entrypoint:**
  * **WPF GUI / 투명 래퍼 / 업데이트·복구·내보내기 도우미 (`HwpSaveHook.exe`, `.NET Framework 4.8`, x64):** [App.xaml.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/gui/App.xaml.cs)의 `App_Startup`이 인자에 따라 `--export-worker`, `--smoke`, `--apply-update`, `--recover-update`, `--open`(투명 실행), 일반 GUI(`MainWindow`)로 분기함. (단일 EXE에 `core/**/*.cs`를 직접 포함 컴파일하여 분리 DLL 없이 업데이트 복구 가능.)
  * **개발·진단·릴리스 서명 CLI (`hwp-save-hook`, `.NET 10`, win-x64/win-x86):** [Program.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/launcher/Program.cs) → [LauncherCli.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/launcher/LauncherCli.cs) (`plan`, `launch`, `inspect`, `list`, `export-hwp`, `update-keygen`, `update-sign`, `update-verify`, `--export-worker`).
  * **네이티브 CLR 프로파일러 (`HwpSaveHookProfiler.dll`, C++17, x86):** [HwpSaveHookProfiler.cpp](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/profiler/HwpSaveHookProfiler.cpp)의 `DllGetClassObject` → `CClassFactory` → `CProfiler` (`ICorProfilerCallback4`).
  * **보조 파일 형식 검사 스크립트:** [inspect_format.py](file:///d:/twbeatles-repos/HwpLegacySave-clean/tools/inspect_format.py) (Python, 선택적 `olefile` + 표준 `zipfile`).
* **핵심 모듈 (`private/save-hook/core/`):**
  * `Inspection`: [HwpBuildInspector.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Inspection/HwpBuildInspector.cs) (외부 의존성 없는 PE/ECMA-335 메타데이터·IL 지문 파서), [SavedFileInspector.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Inspection/SavedFileInspector.cs) (CFB `StgOpenStorage` / ZIP HWPX 판별), [FileIdentity.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Inspection/FileIdentity.cs) (볼륨 시리얼+파일 인덱스 및 SHA-256 동일 파일 판정).
  * `Discovery`: [HwpInstallations.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Discovery/HwpInstallations.cs) (레지스트리·COM·파일연결·실행중 프로세스·시작메뉴·고정 드라이브 탐색), [HangulProcesses.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Discovery/HangulProcesses.cs) (`CreateToolhelp32Snapshot` 모듈 조사 + ReJIT 로그 기반 실행 중 한글 상태 판정).
  * `Execution`: [SaveHookLauncher.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Execution/SaveHookLauncher.cs) (해시·구조 게이트, `LaunchPlan`, 세션 뮤텍스 단일 실행/투명 실행), [TransparentRunner.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Execution/TransparentRunner.cs) (`--open` 오케스트레이터), [RejitStatus.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Execution/RejitStatus.cs) (프로파일러 상태 로그 추적·정리), [HwpxExport.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Execution/HwpxExport.cs) (STA 워커 격리 + COM `HWPFrame.HwpObject` 변환 + 임시 파일 검증/게시).
  * `Platform`: [SaveHookSettings.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Platform/SaveHookSettings.cs) (원자적 설정 파일 I/O), [WindowsIntegration.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Platform/WindowsIntegration.cs) (바탕화면 `.lnk` COM 생성 및 `HKCU\Software\Classes` 파일 연결 래핑/복구/해제).
  * `Update`: [UpdateManifest.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Update/UpdateManifest.cs) (자체 평면 JSON 파서 + ECDSA P-256 서명·만료 검증), [UpdateInstaller.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Update/UpdateInstaller.cs) (HTTPS 다운로드·재시도·ZIP 안전 해제·도우미 실행), [UpdateTransaction.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Update/UpdateTransaction.cs) (`.hwpsavehook-update` 저널·백업·교체·스모크·롤백·복구).
* **데이터 저장 방식:** 별도 DB 없음.
  * 사용자 설정·로그·작업 공간: `%LOCALAPPDATA%\HwpSaveHook\` (`save-mode.txt`, `compatible-mode.txt`, `hwp-path.txt`, `hwp-path-auto.txt`, `hwp-path-detected.txt`, `assoc-backup.txt`, `logs\hwp-*.log`, `exports\<guid>\`, `updates\update-*|recovery-*|result-*.txt`).
  * 파일 연결: 현재 사용자 레지스트리(`HKCU\Software\Classes\<ProgId>\shell\open\command`, `HKCU\Software\Classes\.hwp`).
  * 업데이트 트랜잭션 상태: 설치 폴더 내 `.hwpsavehook-update\` 및 `.hwpsavehook-update.lock`.
* **외부 의존성:** NuGet 외부 런타임 패키지 없음. Windows Win32 API(`kernel32`, `ole32`, `shell32`), WPF/.NET Framework 4.8(GUI), .NET 10(CLI/Tests), MSVC x86 + 벤더링된 CLR 프로파일링 헤더(`profiler/inc/`), GitHub raw/releases HTTPS 엔드포인트, 한컴오피스 COM 서버(`HWPFrame.HwpObject`).
* **핵심 실행 흐름:**
  1. **GUI 한글 실행:** `App_Startup` → `MainWindow.Launch_Click` → `Start` → `HwpInstallations.FindPreferred` + `SaveHookLauncher.CreatePlan` → `UpdateTransaction.UseRuntimeFiles` → `SaveHookLauncher.Launch` (`Local\HwpSaveHook.Launch` 뮤텍스 + `COR_PROFILER*` 환경변수) → `Hwp.exe` 내 `CProfiler::Initialize` → `ModuleLoadFinished` → `RequestOnWorker` (`RequestReJIT`) → 첫 저장 시 `GetReJITParameters`(`ldc.i4.0; ret`) → `RejitLog.WaitAsync` / `ObserveCompilation` → UI 상태 표시.
  2. **바탕화면 바로가기 / 문서 더블클릭(`--open`):** `App_Startup` → `UpdateInstaller.CanRelaunch` 확인 → `RunTransparentAsync` → `TransparentRunner.RunAsync` → `WindowsIntegration.RepairFileAssociation` → `HwpInstallations.ResolveLaunchPath` → (다중 설치 시 `ChooseInstallation`) → `HangulProcesses.WaitForSettledStateForPath` → `UpdateTransaction.UseRuntimeFiles` → `SaveHookLauncher.LaunchTransparent` → `RejitLog.WaitAsync` → 기존 창 전달 확인(`IsForwarded`) 및 임시 로그 삭제 → 종료.
  3. **HWPX → HWP 내보내기:** `MainWindow.Export_Click` 또는 CLI `export-hwp` → `HwpxExport.ExportAsync` → 작업 폴더+`lease` 생성 → 자식 `--export-worker` 실행(STA) → `ValidatePaths` → `SaveHookLauncher.StartSingleInstance` → COM `HWPFrame.HwpObject.Open` / `GetTextFile("HWP", "")` / `Quit` → `DecodeHwp` → `PublishHwp`(임시 파일 `SavedFileInspector.Inspect` 검증 + `publish-gate` 획득 + `File.Move`) → `response` 기록 → 부모 결과 반환.
  4. **서명된 자동 업데이트:** `MainWindow.CheckForUpdate` → `UpdateInstaller.Check`(HTTPS `latest.json` + ECDSA P-256 검증) → `InstallUpdate` → `UpdateInstaller.Stage`(ZIP 다운로드·SHA-256 검증) → `LaunchHelper`(임시 복사본 `--apply-update` 실행 + 부모 종료) → `UpdateInstaller.Apply`(부모 종료 대기 + 설치 잠금 + 매니페스트/ZIP 재검증 + 세션 뮤텍스) → `UpdateTransaction.Replace`(백업→저널→교체→`--smoke`→커밋/롤백) → `result-*.txt` 기록 및 재실행.

---

## 3. Audit Coverage & Limitations

* **실제 확인한 주요 모듈:**
  * GUI 전체: `App.xaml`, `App.xaml.cs`, `MainWindow.xaml`, `MainWindow.xaml.cs`, `MainWindow.Launch.cs`, `MainWindow.Scan.cs`, `MainWindow.Documents.cs`, `MainWindow.Update.cs`, `InstallationChoiceWindow.cs`
  * Core 전체: `SaveHookLauncher.cs`, `TransparentRunner.cs`, `RejitStatus.cs`, `HwpxExport.cs`, `HwpInstallations.cs`, `HangulProcesses.cs`, `HwpBuildInspector.cs`, `SavedFileInspector.cs`, `FileIdentity.cs`, `SaveHookSettings.cs`, `WindowsIntegration.cs`, `UpdateManifest.cs`, `UpdateInstaller.cs`, `UpdateTransaction.cs`
  * CLI 전체: `Program.cs`, `LauncherCli.cs`, `InstallDiagnostics.cs`, `ExportCommand.cs`, `UpdateCommands.cs`
  * 네이티브 프로파일러 및 빌드/CI/유틸리티: `HwpSaveHookProfiler.cpp`, `Target.h`, `HwpSaveHookProfiler.def`, `build.ps1`, `InstantiateProbe.cpp`, `build-and-probe.ps1`, `Build-Local.ps1`, `.github/workflows/release.yml`, `.github/workflows/renew-manifest.yml`, `tools/inspect_format.py`
  * 테스트 코드 검토: `Program.cs`, `TransparentRunnerTests.cs`, `UpdateTransactionTests.cs`, `MaintenanceTests.cs`, `RegressionTests.cs`, `CliTests.cs`, `ConcurrencyTests.cs`
* **CodeGraph로 분석한 호출 관계:**
  * `.codegraph/` 인덱스를 활용해 `codegraph_explore` MCP 도구를 6개 영역(GUI, Core Execution, Core Discovery/Inspection, Core Platform/Update, CLI, Native Profiler/Python)에 걸쳐 실행함.
  * 확인한 핵심 blast radius: `SaveHookLauncher`(16 callers), `RejitStatus`(17 callers), `UpdateManifest`(9 callers), `UpdateInstaller`(8 callers), `HwpxExport`(3 callers), `HangulProcesses`(3 callers), `LogRejitState`(5 callers in C++), `TransparentRunner`(직접 테스트 커버리지 외 GUI 연동 경로 확인).
* **실행한 테스트 및 런타임 검증:**
  1. 기존 빌드된 테스트 바이너리 실행: `private/toolchain/dotnet-10.0.404/dotnet.exe private/save-hook/launcher.tests/bin/Release/net10.0-windows/hwp-save-hook-tests.dll --cli ...` → **287/288 통과, 1 실패** (`FAIL update: the current process alone is not another launcher`, 원인 분석 완료 → `[ISSUE-006]`).
  2. 배포 바이너리 스모크 검사: `private/save-hook/dist/win-x64/HwpSaveHook.exe --smoke` → **종료 코드 0** (단, 해당 로컬 `dist` 산출물은 `3913b5a` 리팩터링 이전 빌드임을 리플렉션으로 확인).
  3. `.NET Framework 4.8` 런타임 검증(Windows PowerShell 5.1, CLR `4.0.30319.42000`):
     * `InstallationChoiceWindow`를 스레드풀 MTA 스레드에서 생성 → `System.InvalidOperationException: 많은 UI 구성 요소에서 호출 스레드가 필요하므로 해당 스레드는 STA여야 합니다.` 직접 재현 (`[ISSUE-001]` 확정).
     * `UpdateInstaller.PruneStaging`을 `.NET Framework 4.8` + Windows 11 NTFS에서 실행 → 만료된 스테이징 폴더(`lease` 및 `package.zip` 포함) 정상 삭제 확인(초기 가설 반증 완료).
* **확인하지 못한 환경/외부 서비스:**
  * 실제 한글(`Hwp.exe` 2018/2020/2022/2024) 설치본 대상 실기 저장 및 COM 오토메이션(`HWPFrame.HwpObject`) 호출은 실행하지 않음.
  * 실제 GitHub 원격 업데이트 엔드포인트 다운로드 및 외부 네트워크 환경은 호출하지 않음.
  * Windows 10 1903 미만, Windows ARM64, 비-NTFS(FAT32/SMB 리다이렉션 프로필) 환경은 직접 실행하지 못함.
* **CodeGraph 또는 분석상의 한계:**
  * CodeGraph는 일부 대형 파일의 심볼을 요약/생략하므로, 모든 프로덕션 소스 파일의 전문을 `read_file`로 보완 열람하여 누락을 제거함.
  * C++ 프로파일러의 멀티스레드 CLR 셧다운 경합(`[ISSUE-002]`)은 실제 CLR 호스트 프로세스에서의 타이밍 재현 없이 정적 분석과 CLR 프로파일링 규격으로 판정함.

---

## 4. High-Risk Issues

### [ISSUE-001] 투명 실행(`--open`)에서 다중 한글 설치 선택 창 호출 시 STA 스레드 위반으로 실행 실패

* **위치:** [TransparentRunner.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Execution/TransparentRunner.cs#L52-L74) (`TransparentRunner.RunAsync`), [App.xaml.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/gui/App.xaml.cs#L162-L169) (`WpfTransparentInteraction.ChooseInstallation`)
* **우선순위:** High
* **신뢰도:** Confirmed
* **문제:** `TransparentRunner.RunAsync` 내부에서 `RepairAssociation`과 `ResolveLaunchAsync`를 `.ConfigureAwait(false)`로 대기한 직후, 스레드풀(MTA) 스레드 상에서 `interaction.ChooseInstallation(launch.Choices)`를 호출한다. 그러나 WPF 구현체 `WpfTransparentInteraction.ChooseInstallation`은 UI(STA) 스레드로 마샬링하지 않고 직접 WPF `Window` 파생 클래스인 `new InstallationChoiceWindow(choices)`를 생성한다. WPF `Window`는 STA 스레드에서만 생성 가능하므로 즉시 `InvalidOperationException`이 발생한다.
* **발생 조건:**
  1. PC에 한글 실행 파일(`Hwp.exe`)이 2개 이상 설치되어 있음(예: 한글 2020 + 한글 2022).
  2. 사용자가 아직 경로를 직접 지정(`hwp-path.txt`)하거나 `[자동 선택]`(`hwp-path-auto.txt`)을 저장하지 않음.
  3. 바탕화면 바로가기 또는 탐색기 문서 더블클릭(`HwpSaveHook.exe --open ...`)으로 실행함.
* **영향:** 문서화된 핵심 사용자 흐름("바로가기·문서 더블클릭에서는 선택 창을 띄웁니다")이 100% 실패한다. `TransparentRunner.RunAsync`의 `catch (Exception error)`(L162)가 예외를 잡아 `"한글을 실행하지 못했습니다.\n많은 UI 구성 요소에서 호출 스레드가 필요하므로 해당 스레드는 STA여야 합니다."` 오류 대화상자를 띄우고 종료 코드 1로 종료한다.
* **근거:**
  * `TransparentRunner.cs:58`: `await Task.Run(ops.RepairAssociation, cancellationToken).ConfigureAwait(false);`
  * `TransparentRunner.cs:65`: `var launch = await ops.ResolveLaunchAsync(cancellationToken).ConfigureAwait(false);`
  * `TransparentRunner.cs:69`: `(bool confirmed, string? selected) = interaction.ChooseInstallation(launch.Choices);`
  * `App.xaml.cs:164-169`: `var choice = new InstallationChoiceWindow(choices);` (UI `Dispatcher.Invoke` 없음)
  * `.NET Framework 4.8` 런타임에서 스레드풀(`Task.Run`) 내 `InstallationChoiceWindow` 생성 실행 결과: `System.InvalidOperationException: 많은 UI 구성 요소에서 호출 스레드가 필요하므로 해당 스레드는 STA여야 합니다.` 직접 재현됨.
* **반증 확인:**
  * `App_Startup`이 STA 스레드에서 시작하고 `RunTransparentAsync`(L190)는 `ConfigureAwait(false)`를 쓰지 않지만, `TransparentRunner.RunAsync` 내부의 `await Task.Run(...).ConfigureAwait(false)` 및 `HwpInstallations.InspectWithTimeoutAsync` 내부의 `Task.Run` + `ConfigureAwait(false)`가 완료된 뒤 연속 실행은 `SynchronizationContext`를 복원하지 않으므로 L69는 스레드풀 MTA 스레드에서 실행된다.
  * `App.xaml.cs`의 `--smoke` 검사는 `App_Startup`의 UI 스레드에서 `new InstallationChoiceWindow(...)`를 직접 호출하고, `TransparentRunnerTests.cs`는 WPF `Window`를 만들지 않는 `StubInteraction`을 사용하므로 기존 테스트는 이 버그를 탐지하지 못한다.
  * 참고로 `ConfirmNormalMode`와 `ConfirmUnverifiedRunning`은 Win32 `MessageBox.Show`를 호출해 MTA 스레드에서도 예외 없이 표시되지만, `ChooseInstallation`은 WPF `Window`이므로 예외를 피할 수 없다.
* **호출/영향 범위:** `App.App_Startup` → `App.RunTransparentAsync` → `TransparentRunner.RunAsync` → `WpfTransparentInteraction.ChooseInstallation` → `InstallationChoiceWindow`. 모든 `--open` 경로(바탕화면 바로가기 및 `.hwp`/`.hwpx`/`.hwt`/`.hwtx`/`.hml`/`.owpml` 더블클릭)에 영향.
* **권장 수정 방향:** `WpfTransparentInteraction`의 `ChooseInstallation`(및 일관성·포커스 관리를 위해 `ConfirmNormalMode`/`ConfirmUnverifiedRunning` 포함)이 `Application.Current.Dispatcher.Invoke(...)`를 통해 WPF UI(STA) 스레드에서 창/대화상자를 띄우도록 마샬링한다.
* **필요한 회귀 테스트:** `.NET Framework 4.8` WPF 환경(또는 `Dispatcher`를 가진 STA 스레드)에서 `TransparentRunner.RunAsync`에 실제 `WpfTransparentInteraction` 또는 `Thread.CurrentThread.GetApartmentState() == ApartmentState.STA`를 단언하는 구현체를 연결하고, `Choices.Count >= 2`일 때 `ChooseInstallation`이 예외 없이 STA 스레드에서 호출되는지 검증한다.

---

### [ISSUE-002] 네이티브 C++ 프로파일러의 `Shutdown()`과 ReJIT 워커 스레드(`RequestOnWorker`) 간 종료 경합

* **위치:** [HwpSaveHookProfiler.cpp](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/profiler/HwpSaveHookProfiler.cpp#L117) (`~CProfiler`), [L180-L215](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/profiler/HwpSaveHookProfiler.cpp#L180-L215) (`Shutdown`, `ModuleLoadFinished`), [L451-L475](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/profiler/HwpSaveHookProfiler.cpp#L451-L475) (`RequestOnWorker`)
* **우선순위:** High
* **신뢰도:** Likely
* **문제:** `ModuleLoadFinished`는 `AddRef()` 후 분리된 워커 스레드(`RequestOnWorker`)를 생성하고 스레드 핸들을 즉시 닫는다(`CloseHandle`). 이후 프로세스 종료 시 CLR이 호출하는 `Shutdown()`은 `m_targetModule.store(0)`만 기록하고 즉시 `S_OK`를 반환한다. `RequestOnWorker`가 `m_targetModule.load()`(L454)를 통과한 뒤 `Shutdown()`이 실행·반환되면, 워커 스레드는 CLR 프로파일링 규격상 이미 무효화된 `ICorProfilerInfo4* m_info`에 대해 `InitializeCurrentThread()`(L459) 및 `RequestReJIT()`(L462)를 호출하게 되며, 마지막 참조 해제 시 `~CProfiler()`(L117)도 `Shutdown()` 이후에 `m_info->Release()`를 호출한다.
* **발생 조건:** 한글이 이미 실행 중인 상태에서 사용자가 탐색기의 `.hwp`/`.hwpx` 문서를 더블클릭할 때마다 `--open`은 프로파일러가 부착된 두 번째 `Hwp.exe`를 실행한다. 이 자식 `Hwp.exe`는 `Hwp.exe` 모듈을 로드해 `ModuleLoadFinished` → `RequestOnWorker` 스레드를 띄운 직후(약 0.3초 이내), 기존 창에 문서를 전달하고 곧바로 종료(`Shutdown()`)한다.
* **영향:** 종료 중인 `Hwp.exe` 프로세스에서 무효화된 CLR 내부 인터페이스 포인터 역참조로 인한 액세스 위반(Access Violation) 크래시, Windows 오류 보고(WER) 팝업, 또는 비정상 종료 코드 발생 가능성이 있다. (이미 기존 창에 문서를 넘긴 뒤 종료하는 경로이므로 문서 자체 손상 가능성은 낮으나 런타임 안정성을 해친다.)
* **근거:**
  * `HwpSaveHookProfiler.cpp:180-185`: `Shutdown()`에 워커 스레드 동기화나 `m_info` 안전 해제 로직 없음.
  * `HwpSaveHookProfiler.cpp:200-205`: `CreateThread` 반환 핸들을 즉시 `CloseHandle`해 추적 수단 없음.
  * `HwpSaveHookProfiler.cpp:454-473`: `m_targetModule.load()`와 `info->InitializeCurrentThread()` / `info->RequestReJIT()` 사이에 종료 차단 락/상태 전이가 없음.
* **반증 확인:**
  * `m_targetModule`은 `std::atomic`이지만, `load()` 이후 `m_info` 호출 시점까지의 구간을 보호하지 못한다(TOCTOU).
  * `AddRef()`/`Release()`는 `CProfiler` 객체 자체의 메모리 수명만 연장할 뿐, CLR이 `Shutdown()` 반환 이후 `ICorProfilerInfo4` 구현 객체와 내부 런타임 상태를 해제하는 것을 막지 못한다.
* **호출/영향 범위:** `HwpSaveHookProfiler.dll`의 `CProfiler::ModuleLoadFinished` → `CProfiler::RequestOnWorker` ↔ CLR `CProfiler::Shutdown` / `~CProfiler`. 프로파일러가 부착되는 모든 `Hwp.exe` 실행(특히 반복 발생하는 `--open` 문서 전달 실행)에 영향.
* **권장 수정 방향:**
  * `std::atomic<bool> m_shuttingDown`과 상태 머신(또는 워커 스레드 시작/종료 시 `Shutdown()`이 `RequestReJIT` 호출 전 진입을 차단하도록)을 도입한다.
  * 주의: `RequestReJIT()` 내부가 런타임 일시 중지 락을 기다리는 도중 `Shutdown()`이 워커 스레드를 무조건 무한 `WaitForSingleObject`하면 교착(deadlock) 위험이 있으므로, `Shutdown()`에서 `m_shuttingDown = true` 설정 후 워커가 `RequestReJIT` 호출 직전인지 확인하고, `m_info` 해제는 `Shutdown()` 직전/직후 안전한 소유권 프로토콜(예: `RequestOnWorker`가 이미 종료됐을 때만 `Shutdown()`에서 `m_info->Release()` 수행, 또는 프로파일러 종료 이벤트 시그널)로 처리한다.
* **필요한 회귀 테스트:** x86 테스트 대상 관리 EXE(`Hwp.exe` 이름으로 복사)를 프로파일러 부착 상태로 시작해 `ModuleLoadFinished` 직후 즉시 `Environment.Exit(0)` / 정상 `Main` 종료를 수백 회 반복 실행해 액세스 위반(exit code `0xC0000005`)이나 행(hang)이 발생하지 않는지 스트레스 테스트한다.

---

### [ISSUE-003] 업데이트 복구 도우미 시작(`LaunchRecoveryHelper`) 시 `.config` 파일 누락으로 자동 복구가 차단됨

* **위치:** [UpdateInstaller.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Update/UpdateInstaller.cs#L402-L429) (`LaunchRecoveryHelper`), [App.xaml.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/gui/App.xaml.cs#L56-L72) (`App_Startup`)
* **우선순위:** Medium
* **신뢰도:** Confirmed
* **문제:** 일반 업데이트용 `LaunchHelper`(L228-229)는 `if (File.Exists(config)) File.Copy(config, helper + ".config");`로 `.config` 파일 존재 여부를 검사한 뒤 복사한다. 반면 중단된 업데이트를 복구하기 위해 호출되는 `LaunchRecoveryHelper`(L412)는 존재 검사 없이 `File.Copy(launcher + ".config", helper + ".config");`를 무조건 실행한다.
* **발생 조건:** 업데이트 교체 중 또는 중단 직후 설치 폴더에서 `HwpSaveHook.exe.config`가 누락된 상태(예: `.config` 교체/롤백 중 중단, 백신 격리, 사용자가 `.config`만 누락한 구버전에서의 업데이트 중단)에서 사용자가 `HwpSaveHook.exe`를 다시 실행해 자동 복구를 시도할 때.
* **영향:** `.NET Framework 4.8` 실행 파일인 `HwpSaveHook.exe`는 `.config` 없이도 정상 기동되어 복구 분기(`!UpdateInstaller.CanRelaunch(...)`)까지 진입하고 `.hwpsavehook-update\backup\`에 원본 `.config` 백업도 존재하지만, `LaunchRecoveryHelper`가 `FileNotFoundException`을 던져 자동 복구가 전면 실패한다. 사용자는 `"중단된 업데이트를 복구하지 못했습니다."` 오류만 보고 런처를 열 수 없게 된다.
* **근거:**
  * `UpdateInstaller.cs:228-229` (`LaunchHelper`): `if (File.Exists(config)) File.Copy(config, helper + ".config");`
  * `UpdateInstaller.cs:412` (`LaunchRecoveryHelper`): `File.Copy(launcher + ".config", helper + ".config");` (조건 검사 없음)
  * [RegressionTests.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/launcher.tests/RegressionTests.cs#L75-L82)에서 `"exe without config"` 픽스처로 `LaunchRecoveryHelper`를 호출할 때 `IOException`(`FileNotFoundException`)이 발생하는 것이 직접 확인됨.
* **반증 확인:** `UpdateTransaction.Replace`에서 `HwpSaveHook.exe`는 마지막에 이동되지만 `HwpSaveHook.exe.config`는 그보다 먼저 교체된다. 교체·롤백 중단이나 외부 간섭으로 `.config`만 없을 때 `App_Startup`은 `LaunchRecoveryHelper` 외에 다른 자동 복구 진입 경로가 없다.
* **호출/영향 범위:** `App.App_Startup` → `UpdateInstaller.LaunchRecoveryHelper`. 중단된 업데이트 이후 런처 재실행 및 `--open` 복구 경로 전체.
* **권장 수정 방향:** `LaunchRecoveryHelper` L412를 `LaunchHelper`와 동일하게 `string config = launcher + ".config"; if (File.Exists(config)) File.Copy(config, helper + ".config");`로 변경한다. (`RegressionTests.cs`의 "시작 실패 시 폴더 정리" 테스트는 누락된 `.config` 대신 존재하지 않는 `launcher` 경로 등 실제 시작 불가 조건으로 분리한다.)
* **필요한 회귀 테스트:** 설치 폴더에 `HwpSaveHook.exe`와 미완료 `.hwpsavehook-update` 저널·백업(원본 `HwpSaveHook.exe.config` 포함)이 있고 `HwpSaveHook.exe.config`만 삭제된 상태에서 `LaunchRecoveryHelper` 호출 시 도우미가 정상 생성·실행되어 `HwpSaveHook.exe.config`까지 복원되는지 검증한다.

---

### [ISSUE-004] 다른 창에서 `compatible-mode` 변경 후 창 활성화 시 `_plan`이 갱신되지 않아 모드 불일치 발생

* **위치:** [MainWindow.Launch.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/gui/MainWindow.Launch.cs#L26-L56) (`Launch_Click`, `RefreshMode`), [L117-L157](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/gui/MainWindow.Launch.cs#L117-L157) (`Start`), [MainWindow.xaml.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/gui/MainWindow.xaml.cs#L59-L66) (`Activated`)
* **우선순위:** Medium
* **신뢰도:** Confirmed
* **문제:** `MainWindow`가 다시 활성화(`Activated`)될 때 호출되는 `RefreshMode()`는 `SaveHookSettings.ReadCompatibleEnabled()`로 `_allowCompatible`과 `CompatSwitch.IsChecked`를 갱신하지만, 현재 표시 중인 `_plan`과 `BuildStatus`를 재계산하지 않는다. 또한 `Start()`(L125-136)는 `save-mode.txt`와 `hwp-path.txt`의 외부 변경은 감지해 실행을 중단하지만 `compatible-mode.txt`의 변경은 검사하지 않는다.
* **발생 조건:**
  1. 검증되지 않은 호환 빌드(예: 한글 2024)가 선택된 상태로 런처 창 A를 열어둠(`CompatSwitch = OFF`, `_plan.Hooked = false`).
  2. 런처 창 B(또는 설정 파일)에서 **"검증되지 않은 한글 버전에도 시도"**를 ON으로 변경함.
  3. 창 A로 돌아오면(`Activated`) `CompatSwitch`는 ON으로 바뀌지만 `_plan.Hooked`는 `false`, 버튼은 `일반 모드로 열기` 상태로 유지됨.
  4. 사용자가 창 A에서 실행 버튼을 누르면 `Launch_Click`이 `Start(_useHook && _plan?.Hooked == true)` → `Start(false)`를 호출하여 `forceNormal: true`로 한글을 **일반 모드(비후킹)**로 실행함.
* **영향:** GUI 상에서 `HWP 저장 유지`와 `검증되지 않은 한글 버전에도 시도`가 모두 ON으로 보이는 상태에서 한글이 비후킹 일반 모드로 실행되어, 사용자가 HWP 저장이 적용된 것으로 착각하고 문서를 HWPX로 저장할 위험이 있다. (반대 방향인 ON → OFF 변경 시에는 `Start(true)` 내부의 `CreatePlan`이 `plan.Hooked == false`를 산출해 L151에서 실행을 안전하게 중단함.)
* **근거:**
  * `MainWindow.Launch.cs:48-49`: `_allowCompatible = SaveHookSettings.ReadCompatibleEnabled(); CompatSwitch.IsChecked = _allowCompatible;` (`_isUpdatingUi = true` 상태이므로 `CompatChanged`가 호출되지 않고 `_plan` 미갱신)
  * `MainWindow.Launch.cs:28`: `await Start(_useHook && _plan?.Hooked == true);`
  * `MainWindow.Launch.cs:127-135`: `Start()` 내부에서 `ReadHookEnabled()`와 `ReadSelectedPathRaw()`만 재조회하고 `ReadCompatibleEnabled()`는 조회하지 않음.
* **반증 확인:** `UpdateButtons()`는 `RefreshMode()` 끝에서 호출되지만 `_plan.Hooked` 자체가 `false`로 남아 있으므로 버튼 라벨은 `"일반 모드로 열기"`로 유지되며, `Start()` 내부에서도 `useHook == false`로 전달되어 `forceNormal: true`로 `CreatePlan`을 호출하므로 어떤 가드도 이 불일치를 차단하지 못한다.
* **호출/영향 범위:** `MainWindow.Activated` → `MainWindow.RefreshMode` → `MainWindow.Launch_Click` → `MainWindow.Start`. 호환(실험) 모드를 사용하는 다중 창 시나리오에 영향.
* **권장 수정 방향:**
  1. `RefreshMode()`에서 `_allowCompatible` 값이 이전과 달라졌고 `_plan is not null`이면 비동기 재평가(`CreatePlan` + `BuildStatus` + `UpdateButtons`)를 트리거한다.
  2. `Start()` 내부 검증 블록(L125-136)에서도 `SaveHookSettings.ReadCompatibleEnabled()`를 재조회해 `expectedCompatible`과 다르면 `RefreshMode()` 후 재확인을 요청하도록 `save-mode.txt`와 동일한 안전 경계를 적용한다.
* **필요한 회귀 테스트:** `compatible-mode.txt`를 외부에서 `"off"` → `"on"`(및 `"on"` → `"off"`)로 변경한 뒤 창 활성화 및 시작 시 `_plan.Hooked`와 실제 실행 모드가 설정 파일과 항상 일치하는지 검증한다.

---

### [ISSUE-005] 다중 문서 동시 열기 시 설치 폴더 잠금(`.hwpsavehook-update.lock`) 3초 경합 시 재시도 없이 실패

* **위치:** [UpdateTransaction.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Update/UpdateTransaction.cs#L26-L68) (`OpenExclusive`, `UseRuntimeFiles`, `AcquireRuntimeLock`), [TransparentRunner.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Execution/TransparentRunner.cs#L122-L134) (`RunAsync`)
* **우선순위:** Medium
* **신뢰도:** Likely
* **문제:** 투명 실행(`--open`)은 `UpdateTransaction.UseRuntimeFiles`를 통해 설치 폴더의 `.hwpsavehook-update.lock`을 배타적 잠금(`FileShare.None`, 최대 대기 3초)으로 잡은 채 `SaveHookLauncher.LaunchTransparent`(세션 뮤텍스 5초 대기 + `HangulProcesses.GetStateForPath` 모듈/로그/PE 검사 + `Process.Start`)를 실행한다. 사용자가 탐색기에서 여러 문서를 한꺼번에 열면(예: 5개 이상 선택 후 Enter), 여러 `HwpSaveHook.exe --open` 프로세스가 동시에 같은 `.hwpsavehook-update.lock`에서 직렬화된다. 앞선 프로세스들의 실행·모듈/로그 스캔·백신 검사 시간이 누적 3초를 넘기면 대기하던 후속 프로세스가 `OpenExclusive`에서 `IOException`(공유 위반, HRESULT `0x80070020`)을 던지고, `TransparentRunner`는 `HangulStartingException`만 재시도하므로 문서 열기가 즉시 실패한다.
* **발생 조건:** 쓰기 가능한 설치 폴더에서 탐색기로 여러 `.hwp`/`.hwpx` 파일을 동시에 선택해 열거나 빠르게 연속 더블클릭할 때, 디스크/AV 스캔이나 초기 `Hwp.exe` 시작 부하로 앞선 프로세스들이 잠금을 3초 이상 점유하는 경우.
* **영향:** 동시에 연 문서 중 일부가 열리지 않고 `"한글을 실행하지 못했습니다.\n다른 프로세스에서 파일을 사용 중이기 때문에 프로세스가 액세스할 수 없습니다."` 오류 창이 뜬다.
* **근거:**
  * `UpdateTransaction.cs:60`: `OpenExclusive(path, TimeSpan.FromSeconds(3))` (`FileShare.None` — 읽기 전용 실행끼리도 상호 배타적으로 직렬화함)
  * `SaveHookLauncher.cs:386`: 내부 세션 뮤텍스 대기는 5초(`TimeSpan.FromSeconds(5)`)인데 바깥쪽 설치 폴더 잠금이 더 짧은 3초임.
  * `TransparentRunner.cs:130`: `catch (HangulStartingException) when (ShouldRetryOnStarting(attempt))` — 설치 폴더 잠금 경합 `IOException`은 재시도하지 않고 L162의 일반 예외 처리로 떨어짐.
* **반증 확인:**
  * 읽기 전용 폴더(`UnauthorizedAccessException` 분기, L65)에서는 `FileShare.Read` 공유 읽기 핸들을 사용해 여러 실행 프로세스가 동시에 잠금을 공유할 수 있지만, 일반적인 쓰기 가능 설치 폴더(`%LOCALAPPDATA%\Programs\HwpSaveHook` 등, `MANUAL-VERIFICATION.md:5` 권장 경로)에서는 L60이 `FileShare.None`을 열어 실행 프로세스 간에도 불필요한 배타적 경합이 발생한다.
  * `UseRuntimeFiles`의 원래 목적은 **실행(읽기) vs 업데이트(쓰기)** 간 상호 배제이지, 실행(읽기)끼리의 3초 배타 잠금이 아니다(실행 직렬화는 이미 내부의 5초 세션 뮤텍스가 담당).
* **호출/영향 범위:** `TransparentRunner.RunAsync` 및 `MainWindow.Start` → `UpdateTransaction.UseRuntimeFiles` → `AcquireRuntimeLock` → `OpenExclusive`.
* **권장 수정 방향:**
  * `AcquireRuntimeLock`이 업데이트가 아닌 런타임 읽기 경로에서는 `FileAccess.Read, FileShare.Read`로 잠금을 열어 **다중 런처 간 공유(reader-reader 공존)**를 허용하고, `UpdateTransaction.Acquire`(업데이트·복구 쓰기 경로)만 `FileAccess.ReadWrite, FileShare.None`(exclusive writer)을 사용하도록 독자-저자(RW) 잠금 의미를 맞춘다(파일이 아직 없을 때만 `OpenOrCreate`로 생성 후 즉시 공유 읽기 핸들로 전환).
  * 추가로 잠금 대기 타임아웃도 세션 뮤텍스(5초) 이상으로 맞추고, 경합 시 사용자 친화적 한국어 메시지를 반환한다.
* **필요한 회귀 테스트:** 5개 이상의 스레드/프로세스가 동시에 `UpdateTransaction.UseRuntimeFiles`를 호출하고 내부 작업이 각 1초 소요되는 상황에서, 모든 호출이 잠금 경합 `IOException` 없이 성공하는지(반면 `UpdateTransaction.Acquire`와 동시에 실행할 때는 여전히 상호 배제되는지) 검증한다.

---

### [ISSUE-006] `RegressionTests`의 `CountOtherLauncherProcesses` 테스트가 호스트 `dotnet.exe` 공유로 인해 환경 의존적으로 실패함

* **위치:** [RegressionTests.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/launcher.tests/RegressionTests.cs#L47-L67)
* **우선순위:** Low
* **신뢰도:** Confirmed
* **문제:** `RegressionTests.cs:49-66`은 현재 테스트 프로세스의 실행 파일(`Environment.ProcessPath!`, 즉 `dotnet.exe`)과 프로세스 이름(`"dotnet"`)으로 `UpdateInstaller.CountOtherLauncherProcesses(selfPath, selfName) == 0`을 검증한다. 같은 SDK의 `dotnet.exe`를 사용하는 다른 프로세스(예: 직전 `dotnet build`가 남긴 MSBuild/VBCSCompiler 상주 빌드 서버, IDE 백그라운드 프로세스)가 시스템에 하나라도 실행 중이면 테스트가 실패한다.
* **발생 조건:** `private/toolchain/dotnet-10.0.404/dotnet.exe`(또는 시스템 `dotnet.exe`)가 빌드 서버 노드 재사용(`VBCSCompiler`/MSBuild)이나 다른 터미널 작업으로 이미 실행 중인 상태에서 테스트 스위트를 실행할 때.
* **영향:** 프로덕션 런처(`HwpSaveHook.exe`)의 동작 결함은 아니나, 로컬 빌드·CI 검증(`Build-Local.ps1`)에서 비결정적 테스트 실패(false negative)를 유발한다. 본 감사에서 기존 테스트 실행 시 실제로 `287/288 passed, 1 failed` (`FAIL update: the current process alone is not another launcher`)가 재현되었으며, 당시 `PID 16564`로 같은 `dotnet-10.0.404\dotnet.exe` 프로세스가 상주 중이었다.
* **근거:**
  * `RegressionTests.cs:65-66`: `UpdateInstaller.CountOtherLauncherProcesses(selfPath, selfName) == 0`
  * 본 감사 테스트 실행 로그: `FAIL update: the current process alone is not another launcher` (`Get-Process dotnet`으로 동일 경로 `dotnet.exe` PID 16564 확인).
* **반증 확인:** `UpdateInstaller.CountOtherLauncherProcesses`의 구현(`UpdateInstaller.cs:438-460`) 자체는 `process.Id == self`를 정확히 제외하고 `FileIdentity.SameFile`로 같은 실행 파일을 세므로 정상이다. 결함은 테스트가 `dotnet.exe`를 다른 프로세스가 절대 쓰지 않는다고 가정한 점에 있다.
* **호출/영향 범위:** `private/save-hook/launcher.tests/RegressionTests.cs` 및 이를 호출하는 `Build-Local.ps1`, `.github/workflows/release.yml`.
* **권장 수정 방향:** 테스트 시작 전 `int baseline = UpdateInstaller.CountOtherLauncherProcesses(selfPath, selfName);`를 측정해 자식 프로세스 실행 중 `baseline + 1`, 종료 후 `baseline`으로 돌아오는지 검증하거나, 임시 폴더에 고유 이름의 실행 파일 복사본(예: `timeout.exe` 복사본)을 띄워 격리 테스트한다.
* **필요한 회귀 테스트:** 동일 `dotnet.exe` 프로세스가 백그라운드에 실행 중인 환경에서도 `RegressionTests`가 100% 결정적으로 통과하는지 확인한다.

---

## 5. Potential Functional Gaps

* **[Confirmed Gap] `.NET Framework 4.8` GUI 런타임 경로에 대한 자동화 테스트 부재**
  * 288개의 자체 테스트(`launcher.tests`)는 모두 `.NET 10`(`net10.0-windows`)에서 실행되며 `App.xaml.cs`, `MainWindow.*.cs`, `InstallationChoiceWindow.cs`는 `--smoke` 기동 검사만 수행한다. 이로 인해 `[ISSUE-001]`(STA 스레드 위반)처럼 `core` 리팩터링과 WPF GUI 경계에서 발생하는 결함이 자동 테스트에서 전혀 걸러지지 않는다.
* **[Confirmed Gap] 설치 탐색(`HwpInstallations.Discover`)의 Windows 11 `UserChoiceLatest\ProgId` 미조회**
  * [WindowsIntegration.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Platform/WindowsIntegration.cs#L170)는 Windows 11 24H2+의 `UserChoiceLatest\ProgId`를 우선 읽지만, [HwpInstallations.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Discovery/HwpInstallations.cs#L212-L215)는 구 `UserChoice` 키만 조회한다. 비표준 경로에 설치되고 Windows 11 기본 앱으로만 연결된 한글은 파일 연결 기반 탐지에서 누락될 수 있다.
* **[Confirmed Gap] 오토메이션 서버 진단(`GetAutomationServers`)의 `HWPFrame.HwpObject.2` 미조회**
  * [HwpxExport.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Execution/HwpxExport.cs#L413)는 `HWPFrame.HwpObject` 조회 실패 시 `HWPFrame.HwpObject.2`로 폴백하지만, CLI `list` 진단에 쓰이는 [HwpInstallations.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Discovery/HwpInstallations.cs#L351)의 `ReadAutomationServer`는 `HWPFrame.HwpObject\CLSID`만 읽는다. `HWPFrame.HwpObject.2`만 등록된 환경에서는 내보내기가 동작하더라도 `list`의 `automation` 항목이 비어 표시된다.
* **[Confirmed Gap] 프로파일러가 비대상 x86 .NET 자식 프로세스에서 언로드되지 않고 잔류**
  * [HwpSaveHookProfiler.cpp](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/profiler/HwpSaveHookProfiler.cpp#L151)에서 프로세스 이름이 `Hwp.exe`가 아닐 때 `CORPROF_E_PROFILER_CANCEL_ACTIVATION` 대신 `S_OK`를 반환한다. `Hwp.exe`가 상속 환경변수로 x86 .NET 자식 프로세스를 띄우면 `HwpSaveHookProfiler.dll`이 해당 자식 프로세스에 로드된 채 남게 되어, `Hwp.exe` 종료 후에도 자식 프로세스가 살아 있으면 업데이트 시 DLL 교체가 막힐 수 있다.
* **[Confirmed Gap] `PruneStaging`의 비-POSIX 삭제 파일시스템 호환성 여지**
  * [UpdateInstaller.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Update/UpdateInstaller.cs#L629-L630)은 `OpenStageLease` 핸들을 연 상태에서 `Directory.Delete(dir, recursive: true)`를 호출한다. 본 감사에서 Windows 11 NTFS + `.NET Framework 4.8` 환경에서는 정상 삭제됨을 확인했으나, POSIX delete를 지원하지 않는 구형 Windows 10(1903 미만)이나 리다이렉션된 SMB/FAT32 경로에서는 `RemoveDirectoryW`가 `ERROR_DIR_NOT_EMPTY`로 실패하고 `lease`만 삭제되어 빈 `update-*`/`recovery-*` 폴더가 영구 잔류할 수 있다. (`HwpxExport.CleanupWork`처럼 `lease` 삭제 후 핸들을 닫고 `Directory.Delete`를 호출하는 편이 더 안전하다.)
* **[Confirmed Gap] `.github/workflows/release.yml`의 `workflow_dispatch` 수동 실행 불가**
  * [release.yml](file:///d:/twbeatles-repos/HwpLegacySave-clean/.github/workflows/release.yml#L10-L41)에 `workflow_dispatch`가 선언되어 있으나 입력 파라미터가 없고 `${{ github.ref_name }}`이 `vX.Y.Z` 형식인지 검사하므로, 기본 브랜치(`main`)에서 수동 실행하면 항상 실패한다.
* **[Likely Gap] `WindowsIntegration`의 마이너 엣지 케이스 2건**
  * `BuildWrapperCommand`([WindowsIntegration.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Platform/WindowsIntegration.cs#L315-L318))는 `CommandExecutable`과 달리 `Environment.ExpandEnvironmentVariables`를 호출하지 않아, 따옴표 없이 환경변수만으로 `Hwp.exe`를 가리키는 비표준 레지스트리 명령에서 `.exe` 검색이 `-1`을 반환해 잘못된 문자열 슬라이싱이 발생할 수 있다.
  * `DisableAssociationCore`([WindowsIntegration.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Platform/WindowsIntegration.cs#L605))는 `backupFile`의 상위 설정 디렉터리가 없는 상태에서 호출되면 `File.Delete(backupFile)`이 `DirectoryNotFoundException`을 던질 수 있다.
* **[추정] 한글 2018·2020·2024 및 공공기관용 에디션의 실기 저장·내보내기 호환성**
  * `HwpBuildCatalog.Verified`와 `profiler/Target.h`에 실기 검증 등록된 빌드는 한글 2022 교육기관용 `12.0.0.4645` x86 1종뿐이다. 한글 2024 등 최신 빌드의 실제 저장 분기·IL 구조·COM 오토메이션 동작은 실기 검증 전까지 런타임 불확실성이 남아 있다.

---

## 6. Documentation Mismatches

문서(`README.md`, `docs/BUILD.md`, `docs/VERSION-COMPATIBILITY.md`, `updates/README.md`)와 실제 구현은 전반적으로 매우 잘 일치하지만, 아래 4건의 불일치가 확인되었다.

1. **CLI `inspect` 오류 시 종료 코드 및 출력 형식 불일치**
   * **문서:** [docs/BUILD.md](file:///d:/twbeatles-repos/HwpLegacySave-clean/docs/BUILD.md#L91) 및 [L104](file:///d:/twbeatles-repos/HwpLegacySave-clean/docs/BUILD.md#L104)는 `list`·`inspect`의 검사 실패를 `inspection-failed`와 종료 코드 `5`로 안내한다.
   * **실제 구현:** [InstallDiagnostics.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/launcher/InstallDiagnostics.cs#L109-L119)의 `Inspect`는 `TimeoutException`만 JSON(`inspection-failed`) + 종료 코드 `5`를 반환하고, `IOException`·`UnauthorizedAccessException`·`SecurityException`은 표준 오류(평문) + 종료 코드 `2`를 반환한다(반면 `list`·`plan`·`launch`는 동일 예외를 모두 `inspection-failed` + 종료 코드 `5`로 반환).
2. **Windows 11 `UserChoiceLatest` 지원 범위 차이**
   * **문서:** [docs/BUILD.md](file:///d:/twbeatles-repos/HwpLegacySave-clean/docs/BUILD.md#L75)는 더블클릭 연동에서 `UserChoice`·`UserChoiceLatest`를 모두 확인한다고 기술하고 구현도 일치하지만, 설치 탐색([HwpInstallations.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Discovery/HwpInstallations.cs#L212-L215))은 구 `UserChoice`만 조회한다.
3. **소스 내부의 구버전 분리 DLL 주석 잔존**
   * **문서:** [docs/BUILD.md](file:///d:/twbeatles-repos/HwpLegacySave-clean/docs/BUILD.md#L22)는 배포 GUI가 공용 Core DLL을 따로 로드하지 않고 단일 EXE로 포함한다고 정확히 설명한다.
   * **실제 구현(주석):** [UpdateInstaller.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/core/Update/UpdateInstaller.cs#L208-L211)의 `LaunchHelper` 상단에 과거 분리 DLL 시절의 XML 주석(`"GUI가 Core를 별도 DLL로 참조하므로 헬퍼 폴더에도 함께 둔다"`)이 그대로 남아 있다.
4. **CLI 진입 파일 상단 주석의 명령 목록 누락**
   * **문서:** `docs/BUILD.md` 및 `LauncherCli.Usage`에는 `list`, `export-hwp`, `update-verify`가 모두 포함되어 있으나, [Program.cs](file:///d:/twbeatles-repos/HwpLegacySave-clean/private/save-hook/launcher/Program.cs#L24-L30) 상단 주석에는 해당 3개 명령이 누락되어 있다.

---

## 7. Recommended Fix Plan

### Phase 1 — Immediate

1. **`[ISSUE-001]` WPF STA 스레드 위반 수정:** `App.xaml.cs`의 `WpfTransparentInteraction.ChooseInstallation`(및 일관성을 위해 `ConfirmNormalMode`, `ConfirmUnverifiedRunning`)에서 `Application.Current.Dispatcher.Invoke(...)`로 UI 스레드 마샬링을 적용한다.
2. **`[ISSUE-002]` 네이티브 프로파일러 `Shutdown()`–`RequestOnWorker` 동기화:** `HwpSaveHookProfiler.cpp`에 종료 플래그/원자적 상태 전이를 추가해 `Shutdown()` 이후 `ICorProfilerInfo4` 메서드 호출과 `Release()`가 일어나지 않도록 보호하고, 비대상 프로세스에서는 `CORPROF_E_PROFILER_CANCEL_ACTIVATION` 반환을 검토한다.
3. **`[ISSUE-003]` `LaunchRecoveryHelper`의 `.config` 조건부 복사:** `UpdateInstaller.cs:412`를 `LaunchHelper`와 동일하게 `if (File.Exists(config))` 가드로 수정해 `.config` 누락 시에도 중단된 업데이트가 자동 복구되도록 보장한다.

### Phase 2 — Stability

1. **`[ISSUE-004]` `compatible-mode` 다중 창 동기화:** `MainWindow.RefreshMode()`에서 `_allowCompatible` 변경 감지 시 `_plan`을 재계산하고, `MainWindow.Start()`에서도 `SaveHookSettings.ReadCompatibleEnabled()`를 재검증한다.
2. **`[ISSUE-005]` `UpdateTransaction.AcquireRuntimeLock` 독자-저자 잠금 전환:** 런타임 읽기 경로(`UseRuntimeFiles`)는 공유 읽기 핸들(`FileShare.Read`)로 다중 문서 동시 열기 시 불필요한 3초 배타 경합을 제거하고, 업데이트 쓰기 경로(`Acquire`)만 배타 잠금(`FileShare.None`)을 유지한다.
3. **OS/진단/정리 보완:**
   * `HwpInstallations.Discover`에 `UserChoiceLatest\ProgId` 추가, `ReadAutomationServer`에 `HWPFrame.HwpObject.2` 폴백 추가.
   * `UpdateInstaller.PruneStaging`에서 `lease` 파일 삭제 후 핸들을 닫은 다음 `Directory.Delete`를 호출하도록 순서 개선.
   * `InstallDiagnostics.Inspect`의 `IOException`/`UnauthorizedAccessException`/`SecurityException` 반환 코드·형식을 `list`/`plan`과 일관되게 통일(exit 5 + `inspection-failed`).
   * `WindowsIntegration.BuildWrapperCommand`의 환경변수 확장 및 `DisableAssociationCore`의 `DirectoryNotFoundException` 방어 추가.

### Phase 3 — Structural

1. **`[ISSUE-006]` 테스트 격리 개선:** `RegressionTests`의 `CountOtherLauncherProcesses` 테스트가 호스트 `dotnet.exe`에 의존하지 않고 baseline 비교 또는 고유 임시 실행 파일로 독립 검증하도록 수정한다.
2. **`.NET Framework 4.8` GUI/WPF 통합 테스트 하네스 추가:** `Build-Local.ps1`에서 `--smoke` 외에 `net48` WPF `Dispatcher` + `TransparentRunner` + `WpfTransparentInteraction` 경계와 `MainWindow` 상태 전이를 검증하는 자동 테스트 단계를 추가한다.
3. **CI 워크플로 정리:** `release.yml`의 `workflow_dispatch`에 태그 입력을 추가하거나 불필요 시 제거한다.

---

## 8. Test Recommendations

* **Unit**
  * **`MainWindow` / `SaveHookLauncher` 호환 모드 전환:** `compatible-mode.txt`가 외부에서 `"off"`→`"on"`으로 변경된 뒤 `RefreshMode()`가 `_plan.Hooked == true`로 갱신하고 `Start()`가 불일치 시 실행을 중단하는지 검증 (입력: 호환 메타데이터를 가진 더미 x86 PE + `compatible-mode.txt` 변경 / 기대: UI 상태와 실제 `LaunchPlan.Hooked` 일치).
  * **`LaunchRecoveryHelper` `.config` 부재 복구:** 설치 폴더에 `HwpSaveHook.exe`와 미완료 `.hwpsavehook-update` 저널·백업이 있고 `HwpSaveHook.exe.config`가 없는 상태에서 `LaunchRecoveryHelper` 호출 시 예외 없이 도우미를 시작하고 복구 후 원본 `.config`가 복원되는지 검증.
  * **`WindowsIntegration.BuildWrapperCommand` 환경변수 확장:** 입력 `originalCommand = "%HWP_VAR% %1"`(환경변수 `%HWP_VAR%`가 `C:\HNC\Hwp.exe`로 확장됨)일 때 래퍼 명령에 `"%1"`만 정확히 포함되고 깨진 문자열이 남지 않는지 검증.
* **Integration**
  * **WPF STA 스레드 경계 통합 테스트 (`.NET Framework 4.8`):** `App`의 `WpfTransparentInteraction`을 `TransparentRunner.RunAsync`에 연결하고 `ResolveLaunchAsync`가 `Choices = ["C:\\a\\Hwp.exe", "C:\\b\\Hwp.exe"]`를 비동기(`Task.Run`)로 반환할 때, `ChooseInstallation`이 STA 스레드에서 실행되어 `InvalidOperationException` 없이 `InstallationChoiceWindow`를 생성하는지 검증.
  * **CLI `inspect` 예외 일관성:** 접근 거부된 `Hwp.exe` 경로로 `hwp-save-hook inspect --hwp ...` 실행 시 `list`/`plan`과 동일하게 JSON `{"status": "inspection-failed", ...}`와 종료 코드 `5`를 반환하는지 검증.
* **End-to-End**
  * **다중 설치 PC 투명 실행 흐름:** 2개의 더미 `Hwp.exe` 설치본과 빈 설정 폴더에서 `HwpSaveHook.exe --open sample.hwp` 실행 → 설치 선택 창 표시 → `[이 경로 사용]` 선택 시 `hwp-path.txt` 저장 후 실행, `[취소]` 선택 시 종료 코드 0 및 실행 안 함, `[자동 선택]` 선택 시 `hwp-path-auto.txt` 저장 확인.
  * **업데이트 중단 후 `.config` 누락 복구 E2E:** 업데이트 교체 직후 `.config` 삭제 및 프로세스 강제 종료 → `HwpSaveHook.exe` 재실행 → 자동 복구 도우미 기동 → 원본 `HwpSaveHook.exe` + `HwpSaveHook.exe.config` + `profiler\HwpSaveHookProfiler.dll` 해시 복원 확인.
* **Concurrency**
  * **다중 문서 동시 열기(`UseRuntimeFiles` 경합):** 쓰기 가능한 설치 폴더에서 8개의 동시 태스크가 `UpdateTransaction.UseRuntimeFiles`를 호출하고 각 태스크 내부가 1.5초 소요될 때, 8개 모두 `IOException` 없이 성공하는지 검증. 동시에 별도 태스크가 `UpdateTransaction.Acquire`를 호출하면 모든 런타임 작업이 끝날 때까지 배타적으로 대기하는지 검증.
  * **네이티브 프로파일러 빠른 종료 스트레스 테스트:** x86 관리 테스트 프로세스를 `HwpSaveHookProfiler.dll` 부착 상태로 시작해 `ModuleLoadFinished` 직후 종료하는 시나리오를 200회 반복해 크래시(`0xC0000005`)·교착·미처리 예외 0건 확인.
* **Regression**
  * **`RegressionTests`의 `CountOtherLauncherProcesses` 호스트 독립성:** 동일 경로의 별도 `dotnet.exe` 프로세스를 백그라운드에 띄워 둔 상태에서 `hwp-save-hook-tests`를 실행해도 `CountOtherLauncherProcesses` 회귀 테스트가 통과하는지 검증.
* **Platform-specific**
  * **Windows 11 24H2+ `UserChoiceLatest` 탐지:** `HKCU\...\FileExts\.hwp\UserChoiceLatest\ProgId`에만 등록된 비표준 경로 `Hwp.exe`를 `HwpInstallations.FindAll()`이 탐지하는지 검증.
  * **비-POSIX 삭제 환경 / 공유 폴더 스테이징 정리:** `PruneStaging` 호출 시 `lease` 핸들을 닫은 뒤 디렉터리를 삭제해 `Directory.Exists(work) == false`가 파일시스템 특성과 무관하게 보장되는지 검증.

---

## 9. Final Assessment

| 평가 항목 | 등급 | 근거 |
|---|---|---|
| **Functional Correctness** | **Needs Work** | 핵심 게이트·내보내기·업데이트 로직은 탄탄하나, 다중 설치 PC 투명 실행의 STA 스레드 충돌(`[ISSUE-001]`)과 호환 모드 창 활성화 불일치(`[ISSUE-004]`)가 확인됨. |
| **Runtime Stability** | **Needs Work** | 네이티브 프로파일러의 `Shutdown()`–워커 스레드 수명 경합(`[ISSUE-002]`)과 다중 문서 동시 실행 시 3초 설치 잠금 경합(`[ISSUE-005]`)이 존재함. |
| **Data Integrity** | **Good** | 디스크 바이너리 무변경, HWPX 내보내기 비덮어쓰기 게시·형식 검증, 저널·백업 기반 업데이트 트랜잭션, 원자적 설정 저장 등 데이터 보호 설계가 우수함. |
| **Error Resilience** | **Acceptable** | 타임아웃·취소·재시도·롤백 설계가 전반적으로 꼼꼼하나, 복구 도우미의 `.config` 무조건 복사(`[ISSUE-003]`)가 자동 복구의 단일 실패 지점이 됨. |
| **Cross-platform Robustness** | **Good** | Windows 전용(WPF/COM/Win32/CLR 프로파일러) 프로젝트로서 x64 GUI + x86 프로파일러, 8.3/정션 경로(`FileIdentity`), 한글/공백 경로 인용 처리가 잘 되어 있음(단, Windows 11 `UserChoiceLatest` 탐색 및 구형 NTFS 정리 여지는 보완 필요). |
| **Test Confidence** | **Acceptable** | 288개 자체 테스트가 코어 로직·CLI·업데이트 트랜잭션을 폭넓게 다루나, `.NET 10` 전용 실행으로 인해 `net48` WPF GUI 경계 회귀(`[ISSUE-001]`)를 놓쳤고 `RegressionTests` 1건(`[ISSUE-006]`)이 호스트 환경에 취약함. |

### 실제로 가장 먼저 수정할 문제 3개

1. **`[ISSUE-001]` `WpfTransparentInteraction.ChooseInstallation` STA 스레드 위반 수정** — 다중 한글 설치 PC에서 바로가기·문서 더블클릭이 100% 실패하는 확정 회귀 버그.
2. **`[ISSUE-002]` `HwpSaveHookProfiler.cpp`의 `Shutdown()`–`RequestOnWorker` 종료 경합 해소** — 문서 더블클릭 전달마다 실행되는 네이티브 CLR 프로파일러의 Use-After-Shutdown 크래시 위험 제거.
3. **`[ISSUE-003]` `UpdateInstaller.LaunchRecoveryHelper`의 `.config` 존재 확인 추가** — 중단된 업데이트 자동 복구가 `.config` 누락만으로 막히지 않도록 복구 탄력성 확보.
