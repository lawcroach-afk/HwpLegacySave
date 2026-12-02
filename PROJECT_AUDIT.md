# Project Audit

- 감사 기준일: 2026-12-02 (KST)
- 대상: `main` HEAD `ab17f2d` + 작업 트리의 미커밋 변경(`SaveHookLauncher`·`HwpBuildInspector`의 해시 핀 처리와 단일 읽기, `renew-manifest.yml` 재시도, `inspect_format.py` 메시지, 관련 테스트)
- 범위: 저장소 전체(GUI, 공용 코어, CLI, 테스트, x86 프로파일러, 릴리스 워크플로, 개발 도구). 코드는 수정하지 않았다.
- 이전 감사([PROJECT_AUDIT_2.md](PROJECT_AUDIT_2.md), [PROJECT_AUDIT_3.md](PROJECT_AUDIT_3.md), 이 파일의 이전 판)의 지적 사항은 현재 코드에 반영됐다. 이 보고서는 그 위에서 남은 문제만 다룬다.

> **조치 상태 (2026-12-02, 작업 트리 기준).** 아래 본문은 감사 당시의 기록이다. 이후 다음과 같이 조치했고 자체 테스트 270/270이 통과했다.
>
> | 항목 | 조치 |
> |---|---|
> | ISSUE-001 | `HangulProcesses.HasStartingInstance`·`WaitForSettledState(ForPath)` 추가. 10초 안에 시작된 한글이 있으면 최대 8초까지 결정적 상태를 기다린다. 잠금 안 재검증은 `HangulStartingException`으로 재시도를 요청하고, `App.RunTransparentAsync`는 잠금을 놓은 뒤 기다렸다가 최대 3회 시도한다. 사후 확인도 같은 대기를 쓴다. 프로파일러가 끝내 확인되지 않는 한글(시작 메뉴로 연 경우)은 기존처럼 거부한다(가짜 `Hwp.exe`로 8초 대기 후 `SomeUnhooked` 확인). |
> | ISSUE-002 | `UpdateInstaller.CountOtherLauncherProcesses` 추가. GUI는 내려받기 전에, 도우미는 교체 직전(`Apply`)과 복구 직전(`RecoverPendingUpdate`)에 같은 실행 파일의 다른 프로세스를 검사해 파일을 바꾸지 않고 안내한다. |
> | 복구 도우미 폴더 누수 | `LaunchRecoveryHelper`가 폴더 생성 직후 `lease`를 만들고, 실패하면 폴더를 지운다. |
> | GUI 상태 조회 전체 읽기 | `HangulProcesses.TargetTokenFor`가 경로·크기·수정 시각으로 대상 토큰을 캐시한다. |
> | `EvaluateGate` | 운영에서 쓰지 않는 메서드를 제거하고 해당 테스트를 `CreatePlan` 기반(읽기 불가, 핀 대소문자 무시)으로 옮겼다. |
> | 문서 | `docs/BUILD.md`에 동시 열기 대기와 업데이트 사전 검사 설명, `docs/MANUAL-VERIFICATION.md`에 다중 열기·다른 런처 창 업데이트 항목을 추가했다. |
> | 미조치 | Phase 3의 `RunTransparentAsync` 전체 코어 분리(대기·재시도 판정만 코어로 옮김)와 테스트 파일 분할. |

---

## 1. Executive Summary

**전체 상태:** 성숙하고 방어적으로 작성된 Windows 전용 도구다. 업데이트 교체는 저널·백업·커밋 표식으로 되돌릴 수 있고, HWPX 내보내기는 기존 파일을 덮어쓰지 않는다. 파일 연결은 되돌리기 정보를 남기고 현재 값의 소유권을 확인한 뒤에만 바꾼다. 설정 쓰기는 원자적이다. 판정이 불확실하면 후킹을 하지 않거나 사용자에게 묻는 쪽으로 수렴한다. 자체 테스트 257건이 모두 통과했다.

**전체 위험도: 낮음(Low).** 데이터 손상·유실로 이어지는 경로는 찾지 못했다.

**가장 중요한 문제**

| 순서 | 문제 | 우선순위 / 신뢰도 |
|---|---|---|
| 1 | 여러 문서를 동시에 열면(탐색기 다중 선택 후 Enter, 빠른 연속 더블클릭) 두 번째 이후 런처가 방금 시작된 한글을 "HWP 저장 모드 미적용"으로 오판해 문서 열기를 거부하거나 경고한다 (ISSUE-001) | Medium / Likely |
| 2 | 같은 설치 폴더의 다른 런처 창이 열려 있으면 자동 업데이트가 매번 롤백되며, 사전 검사나 원인 안내가 없다 (ISSUE-002) | Low / Confirmed |
| 3 | 복구 도우미 시작이 실패하면 `%LOCALAPPDATA%\HwpSaveHook\updates\recovery-*` 폴더가 정리 대상에서 영구히 빠진다 (Gap) | Low / Confirmed Gap |
| 4 | GUI·투명 실행(`App.RunTransparentAsync`) 흐름에는 자동 테스트가 없다. 1번 경합도 이 공백 때문에 드러나지 않았다 (Gap) | Confirmed Gap |

**데이터 손상/유실 가능성:** 찾지 못했다. 위 문제는 모두 "열지 않음", "경고 표시", "업데이트 롤백"처럼 안전한 방향으로 실패한다.

**가장 먼저 수정할 영역:** 투명 실행(`--open`)의 실행 중 한글 상태 판정(`HangulProcesses.GetStateForPath` → `SaveHookLauncher.ValidateTransparentState`)에서 "다른 런처가 막 시작한 한글"을 별도로 처리하는 부분.

---

## 2. Project Understanding

### 목적
한글 2022 교육기관용·공공기관용처럼 `.hwp` 저장을 HWPX로 강제 전환하는 빌드에서 HWP5 저장을 유지한다. 설치 파일은 건드리지 않고, 런처가 띄운 `Hwp.exe`에 CLR 프로파일러를 붙여 `Hwp.HwpFrame::ConvertToHwpxPath`의 IL을 `return false`로 ReJIT 교체한다. 부가 기능으로 HWPX를 HWP로 내보내기(한글 COM 오토메이션), 서명된 자동 업데이트, 바탕화면 바로가기와 문서 더블클릭 연동(HKCU)을 제공한다.

루트에 `CLAUDE.md`·`AGENTS.md`는 없다. README, `docs/`, `private/save-hook/README.md`, `updates/README.md`로 파악했다.

### 주요 Entrypoint

| 진입점 | 파일 | 역할 |
|---|---|---|
| GUI 런처 (`HwpSaveHook.exe`, net48 x64 WPF) | [gui/App.xaml.cs](private/save-hook/gui/App.xaml.cs) `App_Startup` | 인자에 따라 아래 모드로 분기 |
| ├ 일반 실행 | [gui/MainWindow.xaml.cs](private/save-hook/gui/MainWindow.xaml.cs) | 설치 탐색, 경로 지정, 한글 열기, 연동, 업데이트, 내보내기, 형식 확인 |
| ├ `--open` (바로가기·더블클릭) | `App.RunTransparentAsync` | 창 없이 계획 수립 후 한글 실행 |
| ├ `--apply-update` / `--recover-update` | `App.ApplyUpdate` | 임시 폴더에 복사된 도우미로 설치 교체·복구 |
| ├ `--export-worker` | `HwpxExport.RunWorker` | STA에서 COM 변환을 수행하는 별도 프로세스 |
| └ `--smoke` | `App_Startup` | 배포 파일 구조와 XAML 초기화만 확인 |
| CLI (`hwp-save-hook`, net10) | [launcher/Program.cs](private/save-hook/launcher/Program.cs) | `plan`/`launch`/`inspect`/`list`/`export-hwp`/`update-*` (개발·릴리스용) |
| 프로파일러 (x86 DLL) | [profiler/HwpSaveHookProfiler.cpp](private/save-hook/profiler/HwpSaveHookProfiler.cpp) | `Hwp.exe` 내부에서 대상 확인 후 ReJIT |
| 릴리스 | [.github/workflows/release.yml](.github/workflows/release.yml), [renew-manifest.yml](.github/workflows/renew-manifest.yml) | 빌드·서명·매니페스트 게시, 만료 전 재서명 |

### 핵심 모듈 (`private/save-hook/core/`)

| 폴더 | 모듈 | 책임 |
|---|---|---|
| Inspection | `HwpBuildInspector`, `SavedFileInspector`, `FileIdentity` | PE·ECMA-335 메타데이터 파싱, HWP/HWPX 판정, 경로 별칭과 무관한 파일 동일성 |
| Discovery | `HwpInstallations`, `HangulProcesses` | 레지스트리·폴더·바로가기·실행 중 프로세스 기반 탐색, 실행 중 한글의 적용 상태 |
| Execution | `SaveHookLauncher`, `RejitStatus`(`RejitLog`), `HwpxExport` | 해시·구조 게이트, 자식 프로세스 환경 구성, 단일 실행 뮤텍스, ReJIT 로그 판독, 내보내기 |
| Platform | `WindowsIntegration`, `SaveHookSettings` | 바로가기·파일 연결(HKCU)과 되돌리기 정보, 사용자 설정 파일 |
| Update | `UpdateInstaller`, `UpdateTransaction`, `UpdateManifest` | 다운로드·서명 검증·스테이징, 저널 기반 교체·롤백 |

### 데이터 저장 방식
DB는 없다. 모든 상태는 파일과 레지스트리에 있다.

- `%LOCALAPPDATA%\HwpSaveHook\`: `save-mode.txt`, `compatible-mode.txt`, `hwp-path*.txt`, `assoc-backup.txt`(원자적 교체 쓰기), `logs\hwp-*.log`(프로파일러 로그, 14일·200개 보존), `updates\`(스테이징, 결과 파일), `exports\`(내보내기 작업)
- 설치 폴더: `.hwpsavehook-update.lock`, `.hwpsavehook-update\`(저널·백업·커밋/롤백 표식)
- 레지스트리: `HKCU\Software\Classes\{ProgId}\shell\open\command`, 필요 시 `HKCU\Software\Classes\.hwp`

### 외부 의존성
- Windows API: Toolhelp32, `QueryFullProcessImageName`, `MoveFileEx`, `StgOpenStorage`, `GetBinaryType`, Shell Link COM, `SHChangeNotify`
- 한글: `Hwp.exe`(대상), `HWPFrame.HwpObject` COM 오토메이션(내보내기)
- 네트워크: `raw.githubusercontent.com`(매니페스트), GitHub Releases(ZIP). 모두 HTTPS이며 ECDSA P-256 서명과 SHA-256으로 검증한다.
- 외부 NuGet 패키지 없이 BCL만 사용한다(.NET Framework 4.8 / .NET 10).

### 핵심 실행 흐름

```text
[문서 더블클릭]
Explorer → HwpSaveHook.exe --open "%1"
  → App.RunTransparentAsync
  → TryRepairAssociation (HKCU 래퍼 복구)
  → HwpInstallations.ResolveLaunchPath (hwp-path.txt → 자동 탐지 캐시 → 전체 탐지 / 다중 설치면 선택 창)
  → SaveHookLauncher.CreatePlan (전체 읽기 1회 → SHA-256 → 카탈로그 / 구조 분석 → GateResult)
  → HangulProcesses.GetStateForPath (모듈 목록 + ReJIT 로그) → 필요 시 경고 대화상자
  → UpdateTransaction.UseRuntimeFiles (설치 잠금, 복구 대기 확인)
  → SaveHookLauncher.LaunchTransparent (Local\HwpSaveHook.Launch 뮤텍스 → 상태 재검증 → Process.Start + COR_* 환경)
  → [Hwp.exe] 프로파일러: 경로·MVID·토큰 확인 → RequestReJIT → IL 교체 → 로그
  → RejitLog.WaitAsync (최대 12초) → 결과/경고

[업데이트]
MainWindow.CheckForUpdate → UpdateInstaller.Check (HTTPS + 서명·만료·버전)
  → InstallUpdate → Stage (ZIP 다운로드, 크기·해시) → LaunchHelper (EXE 복사, 부모 종료)
  → [도우미] Apply: 부모 종료 대기 → 설치 잠금 → 설치 EXE 동일성 → 재검증
  → StartSingleInstance(한글 미실행) → UpdateTransaction.Recover → Replace
     (백업 → 저널 → MoveFileEx 교체, 런처 EXE 마지막 → 새 EXE --smoke → 커밋)
  → 실패 시 저널 역순 롤백 → 결과 파일 → 런처 재실행 → ConsumeResult 표시

[HWPX → HWP 내보내기]
MainWindow.Export_Click → HwpxExport.ExportAsync → 도우미 프로세스 --export-worker
  → 입력 HWPX 후보 확인, 출력 미존재 확인 → StartSingleInstance(한글 미실행)
  → COM Open/GetTextFile("HWP")/Quit → base64 디코드 → 같은 폴더 임시 파일
  → HWP5 구조 확인 → 게시 게이트 선점 → File.Move(덮어쓰기 없음) → 응답 파일
```

---

## 3. Audit Coverage & Limitations

### 실제로 확인한 모듈
전문을 직접 읽었다: `App.xaml.cs`, `MainWindow.xaml.cs`, `InstallationChoiceWindow.cs`, `SaveHookLauncher.cs`, `HangulProcesses.cs`, `RejitStatus.cs`, `HwpxExport.cs`, `WindowsIntegration.cs`, `SaveHookSettings.cs`, `HwpInstallations.cs`, `FileIdentity.cs`, `HwpBuildInspector.cs`, `SavedFileInspector.cs`, `UpdateInstaller.cs`, `UpdateTransaction.cs`, `UpdateManifest.cs`, `launcher/Program.cs`, `HwpSaveHookProfiler.cpp`, 두 워크플로, `Build-Local.ps1`, `tools/inspect_format.py`, `updates/latest.json`, 문서 전체(README, `docs/*.md`, `updates/README.md`). 테스트 파일(`launcher.tests/Program.cs`, 2,043줄)은 관련 구간만 읽었다.

### CodeGraph 사용 범위
- `codegraph_explore`(MCP)로 `UpdateInstaller`·`UpdateTransaction`의 호출 관계와 영향 범위를 확인했다(`UpdateInstaller` 호출자 7곳: `UpdateTransaction`, `App.xaml.cs`, `MainWindow.xaml.cs`, 테스트).
- 프롬프트 훅이 제공한 CodeGraph 요약(`FileIdentity.Identify` 호출자, `UpdateTransaction` 내부 호출)도 참고했다.
- 나머지 호출 관계(`RunTransparentAsync` → `LaunchTransparent` → `ValidateTransparentState`, `Apply` → `Replace` 등)는 파일 전문 판독과 `Grep`으로 확인했다. CodeGraph는 보조 수단으로만 썼다.

### 실행한 검증
모두 비파괴로 진행했다. 테스트는 GUID로 격리한 HKCU 하위 키와 임시 폴더만 쓴다.

1. **자체 테스트 전체:** 번들 SDK(`private/toolchain/dotnet-10.0.404`)로 CLI를 Release 빌드한 뒤 `launcher.tests`를 `--cli` 모드로 실행했다. 결과 **257/257 통과**, 경고 0, 오류 0. 작업 트리의 미커밋 변경을 포함한다.
2. **실행 중 EXE 교체 실험(ISSUE-002 근거):** 임시 폴더에서 실행 중인 EXE에 `MoveFileEx(MOVEFILE_REPLACE_EXISTING | WRITE_THROUGH)`을 호출했다. 실패했고 `GetLastError = 5`(ERROR_ACCESS_DENIED)였다. 프로세스를 종료한 뒤에는 성공했다.
3. **막 시작된 한글의 상태 판정 재현(ISSUE-001 근거):** 회사명 "Hancom Test"로 x86 `Hwp.exe`(10초 대기 프로그램)를 임시 폴더에 컴파일해 실행했다. 이미 빌드돼 있던 `dist/win-x64/HwpSaveHook.exe`(이번 세션에서 재빌드하지 않음, 해당 함수는 미커밋 변경과 무관)를 리플렉션으로 로드해 실제 판정 함수를 호출했다.
   - `HangulProcesses.GetStateForPath(path, 0x06000244)`의 결과는 `SomeUnhooked`였다.
   - `SaveHookLauncher.ValidateTransparentState(true, SomeUnhooked, null)`는 "한글의 HWP 저장 모드 상태가 바뀌었습니다…" 예외로 거부했다.

### 확인하지 못한 것
- 실제 한글 실행, 실제 COM 내보내기, 실제 업데이트 다운로드·교체. 사용자 환경에 영향을 줄 수 있어 실행하지 않았다.
- ISSUE-001의 **실제 타이밍**: 실제 `Hwp.exe`가 시작부터 `request-accepted` 로그를 남기기까지 걸리는 시간은 측정하지 않았다.
- GUI 상호작용(WPF 창), Windows ARM64 에뮬레이션, 관리자 권한·다중 세션·네트워크 드라이브 설치 조합.
- GitHub Actions 워크플로 실제 실행(액션 버전 존재 여부 포함), 서명 키 취급.
- `Build-Local.ps1` 전체(프로파일러 MSVC 빌드, 프로브, GUI 게시)는 다시 실행하지 않았다.

### 분석상의 한계
- 테스트 하네스가 프레임워크 없이 한 파일에 모여 있다. 개별 테스트 이름은 출력으로 확인했지만 커버리지 수치는 측정하지 않았다.
- 프로파일러의 CLR 내부 동작은 코드와 로그 계약(`ReJITState: token=… state=…` ↔ `RejitLog.ReadStatus`)의 일치로만 검토했다.

---

## 4. High-Risk Issues

### [ISSUE-001] 여러 문서를 동시에 열면 두 번째 이후 런처가 방금 시작된 한글을 "미적용"으로 오판한다

- **위치:**
  - [gui/App.xaml.cs](private/save-hook/gui/App.xaml.cs) `RunTransparentAsync` (210–247행: 최초 상태 조회, 경고, `UseRuntimeFiles` → `LaunchTransparent`; 251–263행: 사후 확인)
  - [core/Execution/SaveHookLauncher.cs](private/save-hook/core/Execution/SaveHookLauncher.cs) `LaunchTransparent`(365–375행), `ValidateTransparentState`(377–385행)
  - [core/Discovery/HangulProcesses.cs](private/save-hook/core/Discovery/HangulProcesses.cs) `GetState`(80–134행)
- **우선순위:** Medium
- **신뢰도:** Likely. 판정 로직은 실행으로 재현했고, 실제 한글에서의 타이밍은 재현하지 못했다.
- **문제:**
  `GetState`는 프로파일러 모듈이 없는 `Hwp.exe`를 `unhooked`로, 모듈은 있으나 ReJIT 로그가 아직 없는 프로세스를 `unknown`으로 분류한다(109–122행). "다른 런처가 방금 프로파일러를 붙여 시작했고 아직 CLR이나 ReJIT 요청 전인 한글"도 같은 분류에 들어간다. 실행 직후 수백 ms~수 초 동안은 "시작 메뉴로 연 훅 없는 한글"과 구분되지 않는다.
- **발생 조건:**
  한글이 꺼져 있고 더블클릭 연동이 켜진 상태에서 문서 2개 이상을 거의 동시에 연다. 예를 들어 탐색기에서 여러 `.hwp`를 선택하고 Enter를 누르면, 탐색기는 `%1` 동사를 파일마다 별도 프로세스로 실행한다. 빠르게 연속으로 더블클릭해도 같다.
  - 런처 A와 B가 함께 시작한다. 둘 다 최초 상태(210행)를 `None`으로 읽는다.
  - A가 설치 잠금(`UseRuntimeFiles`)과 `Local\HwpSaveHook.Launch` 뮤텍스를 잡고 `Process.Start`로 한글 #1을 띄운 뒤 곧바로 둘 다 놓는다.
  - B는 설치 잠금을 100ms 간격으로 재시도하다(`OpenExclusive`) 곧바로 잡는다. 이어 `beforeStart`에서 상태를 다시 읽는다. 이때 한글 #1은 생긴 지 수십~백 ms라 프로파일러 DLL이 아직 로드되지 않았으므로 `SomeUnhooked`가 나온다. 스냅샷이 실패하면 `Unknown`이 나온다.
  - `approvedUnverifiedState`가 `null`이므로 `ValidateTransparentState`가 `HangulAlreadyRunningException`을 던진다. 이 예외는 279행의 일반 catch로 가서 "한글을 실행하지 못했습니다. 한글의 HWP 저장 모드 상태가 바뀌었습니다…"를 표시한다. **B의 문서는 열리지 않는다.**
  - B가 조금 늦어 최초 조회(210행)에서 전이 상태를 보면 "HWP 저장 모드를 적용하지 못했습니다 … 그래도 문서를 열까요?"(기본값 아니요)가 뜬다. 사용자가 기본값을 고르면 역시 열리지 않는다.
  - B가 진행하더라도 사후 확인(255–263행)에서 한글 #1이 아직 `Unknown`이면 "적용했는지 확인할 수 없습니다" 허위 경고와 함께 종료 코드 5를 반환한다.
- **영향:**
  여러 문서를 한 번에 여는 흔한 동작에서 첫 문서만 열리고 나머지는 오류나 경고로 거부된다. 저장 형식이나 데이터에는 영향이 없다. 사용자가 다시 더블클릭하면 열린다. 다만 "훅 없는 한글"이라는 잘못된 안내가 사용자를 혼란스럽게 하고 경고에 대한 신뢰를 떨어뜨린다.
- **근거:**
  - 코드 흐름: B의 `beforeStart` 재검증은 A가 잠금을 놓은 직후 실행되도록 직렬화돼 있다. 그래서 두 런처의 임계 구역이 겹치면 B는 "생성 직후의 한글 #1"을 관찰하게 된다.
  - 실행 재현(§3-3): 프로파일러 없는 `Hwp.exe`는 `SomeUnhooked`로 판정되고 `ValidateTransparentState(true, SomeUnhooked, null)`가 거부된다.
  - 설계 의도와의 불일치: 테스트 주석(`launcher.tests/Program.cs` 677–678행)은 "동시 더블클릭 등"에서 두 번째 실행도 프로파일러를 붙여 진행해야 한다고 적는다. 그런데 이 테스트는 `beforeStart` 없이 `LaunchTransparentCore`를 직접 호출해 상태 재검증을 우회한다. 운영 경로인 `LaunchTransparent`는 항상 재검증을 붙인다.
- **반증 확인:**
  - `RunningHangulState.Pending`(요청 접수)은 허용된다. 그러나 `request-accepted`가 기록되기 전에는 `Pending`이 될 수 없다.
  - `UseRuntimeFiles`(3초)와 뮤텍스(5초) 대기는 직렬화만 하고 상태가 안정되기를 기다리지 않는다. 오히려 B가 A 직후에 상태를 읽게 만든다.
  - `HasModule`의 5회 재시도(50ms)는 스냅샷 실패만 다루고, 모듈 미로드는 다루지 않는다.
  - 수동 검증표(`docs/MANUAL-VERIFICATION.md` §1)는 "한글을 켠 채" 순차 더블클릭만 다루고 동시 열기는 다루지 않는다.
  - 결과가 "열지 않음"이라 데이터는 안전하다. 그래서 High가 아닌 Medium으로 둔다.
- **호출/영향 범위:**
  `App.RunTransparentAsync` → `HangulProcesses.GetStateForPath` → `GetState` → `HasModule` / `RejitLog.ReadRunning`, 그리고 `UpdateTransaction.UseRuntimeFiles` → `SaveHookLauncher.LaunchTransparent` → `LaunchTransparentCore(beforeStart)` → `ValidateTransparentState`. 영향은 바로가기·더블클릭(`--open`) 경로에 한정된다. GUI `[한글 열기]`와 CLI `launch`는 한글이 실행 중이면 `StartSingleInstance`로 일관되게 거부하므로 해당하지 않는다.
- **권장 수정 방향:**
  - "최근에 시작된(예: `StartTime` 10초 이내) 한글이 있고, 그 프로세스가 프로파일러 환경으로 시작됐을 가능성"을 전이 상태로 구분한다.
  - 가장 단순한 방법은 `beforeStart` 안에서 결정적 상태(`Pending`/`AllHooked`/확정 `Failed`)가 나올 때까지 짧게 폴링하는 것이다(예: 최대 5초, 200ms 간격).
  - 또는 런처가 자식 PID와 시작 시각을 `%LOCALAPPDATA%\HwpSaveHook`에 짧게 기록한다. 다른 런처는 그 PID의 `NotObserved`·모듈 미로드를 `Pending`으로 취급한다.
  - 사후 확인(251–263행)도 같은 기준으로 맞춘다.
- **필요한 회귀 테스트:**
  - 가짜 `Hwp.exe`(회사명 Hancom, x86, 대기)를 띄운 직후 `LaunchTransparent`(beforeStart 포함)를 호출한다. 처음 N초 안에는 거부하지 않고 대기하는지, 그 뒤 해당 PID의 `ReJITState … request-accepted` 줄을 로그 폴더에 쓰면 진행하는지 확인한다.
  - 모듈 없는 오래된(시작 후 N초 초과) 가짜 `Hwp.exe`는 여전히 `SomeUnhooked`로 거부되는지 확인한다(기존 보호 유지).

### [ISSUE-002] 같은 설치 폴더의 다른 런처 창이 열려 있으면 자동 업데이트가 매번 롤백된다

- **위치:**
  - [core/Update/UpdateInstaller.cs](private/save-hook/core/Update/UpdateInstaller.cs) `Apply`(248–310행; 279행 `StartSingleInstance`는 한글 실행 여부만 검사)
  - [core/Update/UpdateTransaction.cs](private/save-hook/core/Update/UpdateTransaction.cs) `Replace`(80–106행: 런처 EXE를 마지막에 `MoveFileEx`로 교체; 119–131행: 실패 시 `Recover`)
  - [gui/MainWindow.xaml.cs](private/save-hook/gui/MainWindow.xaml.cs) `InstallUpdate`(429–460행)
- **우선순위:** Low
- **신뢰도:** Confirmed. OS 동작은 실험으로, 코드 경로는 판독으로 확인했다.
- **문제:**
  업데이트 도우미는 시작한 런처의 종료만 기다린다(`WaitForParent`). 같은 `HwpSaveHook.exe`로 떠 있는 다른 프로세스는 확인하지 않는다. 예를 들어 두 번째 런처 창, 또는 `--open`이 띄운 선택 창·확인 대화상자가 떠 있는 경우다. 이때 `MoveFileEx(…, REPLACE_EXISTING)`이 실행 중인 EXE를 덮어쓰지 못해 ERROR_ACCESS_DENIED(5)로 실패한다.
- **발생 조건:** [설치]를 누를 때 같은 설치 폴더의 런처 프로세스가 하나라도 더 살아 있다.
- **영향:**
  설정·프로파일러 DLL이 먼저 교체됐다가 롤백된다(롤백은 정상 동작한다). 결과는 `rolled-back`이고 다음 시작 때 "업데이트를 완료하지 못했습니다. 이전 설치를 유지했습니다. 액세스가 거부되었습니다."가 표시된다. 원인(다른 창)은 안내하지 않는다. 사용자가 그 창을 닫지 않는 한 같은 실패가 되풀이되고 다운로드도 매번 반복된다. 데이터 손상은 없다.
- **근거:**
  - 실험(§3-2): 실행 중 EXE에 대한 `MoveFileEx(0x09)`는 실패(오류 5), 종료 후에는 성공.
  - 코드: `Replace`의 `entries`는 런처 EXE를 마지막에 둔다(82행). 따라서 다른 파일은 교체된 뒤 EXE 단계에서 `Win32Exception`이 나고, `IsFileFailure`로 잡혀 `Recover`가 실행된다.
- **반증 확인:**
  - `Apply`의 `SameFileContents`(273행)는 설치 EXE의 내용만 비교한다.
  - `UseRuntimeFiles`의 설치 잠금은 다른 런처가 한글을 *시작하는 순간*만 막는다. 창이 열려 있는 상태는 막지 않는다.
  - GUI의 `InstallUpdate`도 `IsHangulRunningInSession`만 확인한다.
  - 롤백 자체는 테스트(`--self-interrupt-update` 등)와 코드상 정상이므로 우선순위는 Low다.
- **호출/영향 범위:** `MainWindow.InstallUpdate` → `UpdateInstaller.Stage` → `LaunchHelper` → [도우미] `App.ApplyUpdate` → `UpdateInstaller.Apply` → `UpdateTransaction.Replace` → `Move` → `Recover`.
- **권장 수정 방향:**
  - `InstallUpdate`에서 다운로드 전에, 같은 경로의 `HwpSaveHook.exe` 프로세스(`TryGetProcessPath` + `FileIdentity.SameFile`, 자기 자신 제외)가 있는지 확인하고 "다른 런처 창을 닫으세요"라고 안내한다.
  - 도우미 `Apply`에서도 교체 직전에 같은 검사를 하고, 걸리면 `failed`(파일 미변경)로 끝낸다. 그러면 기존 "변경 전 실패 → 이전 런처 재실행" 경로를 탄다.
  - `Win32Exception(5)`이 EXE 단계에서 나면 원인 문구를 구체화한다.
- **필요한 회귀 테스트:**
  임시 설치 폴더에서 `HwpSaveHook.exe`(테스트용 대기 EXE)를 실행해 둔 채 `UpdateInstaller.ReplaceFiles`를 호출한다. (a) 현재: `rolled-back`이고 모든 파일 해시가 이전과 같은지. (b) 수정 후: 교체 전에 `failed`로 끝나고 파일이 하나도 바뀌지 않는지, 안내 문구에 "다른 런처"가 포함되는지 확인한다.

> High-Risk 절에는 이 두 건만 남겼다. Critical·High 등급에 해당하는 문제는 찾지 못했다. 아래 후보는 반증돼 제외했다.

**반증돼 제외한 주요 후보**

| 후보 | 제외 이유 |
|---|---|
| 업데이트 중단 시 설치 파손 | 저널을 기록한 뒤 이동한다. 롤백은 `incoming`에 남은 파일을 건너뛰고 백업을 `restore.tmp` → `MoveFileEx`로 멱등 복원한다. 런처 EXE는 교체는 마지막, 복원도 마지막(레거시 Core DLL은 그 뒤)이다. 중단·재시도 테스트가 통과했다. |
| 스모크 검사가 설치 잠금과 교착 | `--smoke`는 `CanRelaunch`·잠금보다 먼저 분기한다(`App_Startup` 27–46행). |
| HWPX 내보내기가 기존 파일 덮어쓰기 | 출력 존재 시 거부하고, 최종 `File.Move`는 덮어쓰기 없이 같은 폴더에서 이름만 바꾼다. 취소·시간 초과와 게시의 경합은 `publish-gate` 파일의 `CreateNew`로 한쪽만 이긴다. |
| 파일 연결 해제가 다른 앱 설정을 지움 | 현재 값이 래퍼일 때만 복원·삭제하고, 확장자 기본값은 자신이 쓴 ProgId일 때만 지운다(`DeleteOwnedDefault`). |
| 설정 쓰기 중 손상 | 임시 파일 → `File.Replace`/`File.Move`로 원자적 교체, 읽기는 공유 위반을 4회 재시도한다. |
| 업데이트 ZIP 경로 탈출·폭탄 | 구성요소 검증, 루트 접두 확인, 항목 64개·총량 제한, 항목 길이 불일치 거부, 교체 시 재파싱 지점 거부. |
| 매니페스트 위조·다운그레이드 | 정규화 페이로드에 대한 P-256 서명, 서명 후 값 재검증, 버전은 현재보다 커야 하고, 만료도 검사한다. 리디렉션 후 HTTPS를 확인한다. |
| 프로파일러가 다른 빌드·프로세스에 작용 | 실행 파일 이름, 모듈 경로, MVID·토큰(verified) 또는 런처가 넘긴 토큰(compatible)이 모두 맞아야 ReJIT한다. 상속받은 다른 프로세스에서는 이벤트 마스크 없이 아무것도 하지 않는다. |

---

## 5. Potential Functional Gaps

| 구분 | 내용 |
|---|---|
| **Confirmed Gap** | **복구 도우미 폴더 누수.** `UpdateInstaller.LaunchRecoveryHelper`(396–413행)는 `recovery-<guid>` 폴더를 만들고 EXE와 `.config`를 복사한 뒤 도우미를 시작한다. `.config`가 없거나 `Process.Start`가 실패하면(백신 차단 등) `lease` 파일이 없는 폴더가 남는다. `PruneStaging`(561–580행)은 `lease`가 없는 폴더를 건너뛰므로 영구히 남는다. 복구 대기 상태에서 런처를 실행할 때마다 EXE 사본이 하나씩 쌓일 수 있다. 영향은 디스크 수백 KB 단위다. 생성 직후 `lease`를 만들거나, 예외 시 폴더를 지우면 된다. |
| **Confirmed Gap** | **GUI·투명 실행 흐름의 자동 테스트 부재.** `App.RunTransparentAsync`, `App.ApplyUpdate`의 재시도·재실행 분기, `MainWindow`의 상태 전이는 `--smoke` 외에 자동 검증이 없다. ISSUE-001처럼 실행 중 상태와 잠금의 상호작용 문제는 수동 체크리스트로만 확인된다. 판정 로직을 `RunTransparentAsync`에서 UI 의존이 없는 코어 함수로 분리하면 시험할 수 있다. |
| **Confirmed Gap (테스트 신뢰도)** | `SaveHookLauncher.EvaluateGate`는 운영 코드에서 호출되지 않는다(테스트 92–108행만 사용). 운영 게이트는 `CreatePlan`이다. 기능 위험은 없지만 테스트가 실제 경로를 검증한다고 오해하기 쉽다. |
| **Likely Gap** | **오래 걸리는 GUI 상태 조회.** `HangulProcesses.GetState()`(GUI 스캔과 `HangulAlreadyRunningException` 처리)는 토큰을 모를 때 실행 중인 한글마다 `HwpBuildInspector.Inspect(path)`로 `Hwp.exe` 전체(약 50MB)를 읽는다(116행). 이 호출은 `Task.Run`으로 돌지만 시간 제한이 없다. 네트워크 드라이브에 설치된 한글이 여러 개 떠 있으면 상태 문구 갱신이 오래 걸릴 수 있다. 설치 경로 확인과 같은 `InspectWithTimeoutAsync` 적용을 고려한다. |
| **추정** | 같은 PC의 다른 Windows 세션(빠른 사용자 전환)에서 같은 설치 폴더의 프로파일러 DLL을 로드한 한글이 실행 중이면, 현재 세션만 검사하는 `IsHangulRunningInSession` 때문에 업데이트가 DLL 교체 단계에서 롤백될 것으로 보인다. ISSUE-002와 같은 안전한 실패이며 재현하지 않았다. |

---

## 6. Documentation Mismatches

기능 설명 수준의 실질적 불일치는 **없다**. README·`docs/BUILD.md`·`docs/MANUAL-VERIFICATION.md`·`updates/README.md`의 시간 제한(8초/15초/12초, `list` 20초, `inspect` 8초), 로그 보존(14일·200개), 매니페스트 만료(1년)와 갱신(90일 전, 월 1회), 업데이트 재시도(1회), 종료 코드 표가 구현과 일치함을 확인했다.

참고 사항:
- `launcher.tests/Program.cs` 677–678행의 주석은 "동시 더블클릭 등"에서 두 번째 실행이 진행된다고 설명한다. 운영 경로는 상태 재검증 때문에 이를 거부할 수 있다(ISSUE-001). 문서가 아닌 테스트 주석과 동작의 불일치다.
- `CLAUDE.md`·`AGENTS.md`는 저장소에 없다. 개발 규칙은 README와 `docs/BUILD.md`가 대신한다.
- README의 "프로젝트 감사 보고서" 링크는 이 파일을 가리키며, 이번 개정으로 내용이 전면 교체됐다. 이전 판은 Git 이력에서 볼 수 있다.

---

## 7. Recommended Fix Plan

### Phase 1 — Immediate
데이터 손상·심각한 보안 문제는 없다. 사용자가 체감하는 기능 실패를 먼저 고친다.
1. **ISSUE-001:** 투명 실행의 상태 재검증에 "최근 시작된 한글" 유예를 도입한다(짧은 폴링 또는 PID 기록). 최초 조회, `beforeStart`, 사후 확인 세 지점의 기준을 하나로 맞춘다.

### Phase 2 — Stability
2. **ISSUE-002:** 업데이트 다운로드 전(GUI)과 교체 직전(도우미)에 같은 설치 폴더의 다른 런처 프로세스를 검사한다. 걸리면 파일을 바꾸지 않고 `failed`와 구체적인 안내를 반환한다.
3. **복구 도우미 폴더 누수:** `LaunchRecoveryHelper`에서 폴더를 만든 직후 `lease`를 생성하거나, 실패 시 폴더를 정리한다.
4. GUI `GetState()` 호출에 시간 제한을 적용하거나, 토큰을 모를 때 전체 파일을 읽지 않도록 `CreatePlan`에서 얻은 토큰을 재사용한다.

### Phase 3 — Structural
5. `RunTransparentAsync`의 판정 흐름(경로 해석 → 계획 → 상태 → 확인 필요 여부 → 실행 → 사후 판정)을 UI 콜백을 주입받는 코어 함수로 분리해 자동 테스트 대상으로 만든다.
6. 사용되지 않는 `EvaluateGate`를 제거하거나 `CreatePlan`이 이를 쓰도록 통합해 테스트와 운영 경로를 일치시킨다.
7. 2,000줄짜리 단일 테스트 파일을 영역별(판정·탐색·연동·업데이트·내보내기)로 나눠 실패 위치와 커버리지를 파악하기 쉽게 한다.

---

## 8. Test Recommendations

| 종류 | 대상 | 입력 조건 | 기대 결과 |
|---|---|---|---|
| Concurrency | ISSUE-001 | 가짜 `Hwp.exe`(Hancom 버전 정보, x86, 대기)를 시작하고 50ms 뒤 `LaunchTransparent(hooked plan, approved=null)` 호출 | 수정 전: `HangulAlreadyRunningException`. 수정 후: 유예 시간 안에서 대기하고, 해당 PID의 `ReJITState … request-accepted` 로그를 쓰면 진행 |
| Concurrency | ISSUE-001 보호 유지 | 같은 가짜 `Hwp.exe`를 시작 후 유예 시간보다 오래 둔 뒤 호출(로그 없음) | `SomeUnhooked`로 거부(시작 메뉴로 연 한글 경고 유지) |
| Integration | ISSUE-001 사후 확인 | 자식이 즉시 종료(`ProcessExited`)하고 기존 한글이 `Pending`인 상태 | 경고 없이 0 반환, 로그 삭제 |
| Integration | ISSUE-002 | 임시 설치 폴더에서 `HwpSaveHook.exe`를 실행해 둔 채 `ReplaceFiles` | 수정 전: `rolled-back`, 모든 파일 해시 보존. 수정 후: 교체 전 `failed`, 파일 무변경, 안내 문구 |
| Regression | 복구 폴더 누수 | `LaunchRecoveryHelper`에 `.config` 없는 런처 경로 전달 → 예외 → 8일 뒤 기준 `PruneStaging` | 남은 `recovery-*` 폴더가 정리됨(또는 처음부터 남지 않음) |
| Unit | 상태 판정 표 | `GetState` 입력 조합: 모듈 없음/있음 × 로그 없음/`request-accepted`/`il-installed`+`compiled`/`failed` × 경로 일치/불일치 | `SomeUnhooked`/`Unknown`/`Pending`/`AllHooked`/`OtherInstallation`이 문서(BUILD.md) 설명과 일치 |
| End-to-End (수동, 실제 한글) | 다중 열기 | 한글을 끈 상태에서 `.hwp` 5개를 선택하고 Enter | 5개 모두 같은 한글 창에서 열리고 오류·경고 없음. 저장 시 모두 HWP 5 후보 |
| End-to-End (수동) | 업데이트 | 런처 창 2개를 연 상태에서 [설치] | 수정 후: 다운로드 전에 "다른 런처 창을 닫으세요" 안내. 닫은 뒤 재시도하면 성공 |
| Platform-specific | 경로 별칭 | `SUBST` 드라이브·8.3 이름으로 지정한 `Hwp.exe`로 투명 실행 + 실행 중 상태 조회 | `OtherInstallation`으로 오판하지 않음(`FileIdentity`) |
| Platform-specific | ARM64 | Windows ARM64(x64 에뮬레이션)에서 GUI `--smoke`, `list`, 다중 열기 | x86 프로파일러 로드와 상태 판정이 x64와 같음 |

---

## 9. Final Assessment

| 항목 | 평가 | 근거 |
|---|---|---|
| Functional Correctness | **Acceptable** | 핵심 흐름(계획·게이트·실행·내보내기·업데이트)은 판독과 257개 테스트로 확인했다. 다중 문서 동시 열기에서 기능 실패 가능성(ISSUE-001, Likely)이 남아 있다. |
| Runtime Stability | **Good** | 탐색·검사에 시간 제한이 있고, 블로킹 I/O는 백그라운드에서 수행한다. 예외는 사용자 메시지로 수렴하고, 프로파일러는 예외를 CLR로 던지지 않는다. |
| Data Integrity | **Good** | 저널 기반 업데이트와 역순 롤백, 덮어쓰기 없는 내보내기, 소유권을 확인하는 레지스트리 복원, 원자적 설정 쓰기를 갖췄다. 손상 경로를 찾지 못했다. |
| Error Resilience | **Good** | 중단 후 재실행 시 복구 도우미가 동작하고, 커밋 후 정리 실패를 허용하며, 다운로드는 1회 재시도하고 전체 시한이 있다. 내보내기 고아 작업도 정리한다. 남은 것은 경미한 누수(Gap)뿐이다. |
| Cross-platform Robustness | **Acceptable** | 의도적으로 Windows 전용이다(Linux/macOS 미지원은 결함이 아님). 경로 별칭·한글 경로·공백 인용은 처리한다. ARM64 에뮬레이션과 다중 세션은 실측하지 않았다. |
| Test Confidence | **Acceptable** | 코어 로직 테스트는 촘촘하고 모두 통과한다(격리된 HKCU·임시 폴더, 프로세스 중단 시나리오 포함). GUI·투명 실행 흐름과 실제 한글 연동은 수동 체크리스트에만 의존한다. |

### 실제로 먼저 수정할 문제 3개

1. **ISSUE-001:** 동시 문서 열기에서 방금 시작된 한글을 미적용으로 오판하는 상태 재검증. 유예 또는 PID 기록을 도입하고 회귀 테스트를 추가한다.
2. **ISSUE-002:** 다른 런처 창이 열려 있을 때 업데이트가 반복 롤백되는 문제. 교체 전에 검사하고 원인을 안내한다.
3. **복구 도우미 폴더 누수:** `LaunchRecoveryHelper` 실패 시 `recovery-*` 폴더가 영구히 남는 문제. `lease`를 즉시 생성하거나 실패 시 정리한다.
