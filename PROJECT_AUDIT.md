# Project Audit

감사 일시: 2026-12-03 (UTC) / 기준 커밋: `67ae33e`
감사 방식: 코드 수정 없이 읽기·추적·테스트 실행만 수행. `PROJECT_AUDIT_2.md`, `PROJECT_AUDIT_3.md`, 기존 `PROJECT_AUDIT.md`의 주장을 그대로 가져오지 않고 전수 재확인했다.

## 1. Executive Summary

프로젝트 전체 상태: 양호한 편이다. 핵심 위험 경로(실행 게이트, 업데이트 교체, 내보내기 덮어쓰기, 설정 저장)에 fail-safe와 원자성 장치가 들어 있고, 자체 테스트 293개가 전부 통과했다(`293/293 passed, 0 failed`, 로컬 툴체인으로 직접 실행 확인).

전체 위험도: **중간 이하**. 데이터 손상·유실로 직결되는 확정적 결함은 발견하지 못했다.

가장 중요한 문제:

1. **[ISSUE-001] 실험(compatible) 모드에서 검증되지 않은 한글 빌드의 저장 메서드를 통째로 `return false`로 교체한다.** 게이트는 3중 확인을 하지만 "의미 동등성"은 IL 호출 지문(존재 여부) 추정에 의존한다. 기본값 OFF·실험 명시·저장 후 형식 확인 안내가 있어 영향은 제한적이다 (Medium / Likely).
2. **검증된 빌드가 정확히 1개다** (한글 2022 교육기관용 `12.0.0.4645` x86). 2026-11 이후 공공기관용 2018~2024에 HWPX 기본 저장이 순차 적용되는 상황에서(프로젝트 문서 `docs/VERSION-COMPATIBILITY.md` 자체 기술), 그 외 빌드 사용자는 실험 모드 또는 일반 실행 둘 중 하나를 골라야 한다 (Likely Gap).
3. **파일 연결 백업(`assoc-backup.txt`)이 유실된 상태에서 연동을 끄면 원본 열기 명령을 복원하지 못한다.** 키 삭제로 끝나고 시스템 기본값으로 폴백된다. 백업 파일을 사용자가 직접 지우거나 클리너가 지워야 발생하는 조건부 경로다 (Low / Likely).

데이터 손상/유실 가능성 여부: **낮다.** 업데이트 교체는 저널·백업·롤백 트랜잭션으로 보호되고, 내보내기는 기존 파일 덮어쓰기를 거부하며(`FileMode.CreateNew` + `File.Move` 무덮어쓰기), 저장 유지는 실패 시 후킹 없이 실행하는 방향으로만 무너진다. 세 경로 모두 반증 시도에서 방어 장치가 실제로 동작함을 코드로 확인했다.

가장 먼저 수정해야 할 영역: 실험 모드의 위험 고지·지문 엄격화(ISSUE-001), 검증 빌드 확대(갭 1), 연결 백업 유실 대비(갭 2).

## 2. Project Understanding

### 목적

한글 2022 교육기관용 등에서 새 문서·기존 문서 저장이 HWPX(`.hwpx`)로 강제 전환되는 문제를 우회한다. 설치 파일을 손대지 않고, 런처가 띄운 한글 프로세스에만 CLR 프로파일러를 연결해 저장 형식 변환 함수(`Hwp.HwpFrame::ConvertToHwpxPath`)가 `false`(변환 불필요)를 반환하게 만든다. 프로세스 종료 시 변경은 사라진다. 부가 기능으로 HWPX→HWP 내보내기(COM 오토메이션), 바탕화면 바로가기·더블클릭 연동(HKCU 레지스트리), 서명된 자동 업데이트를 제공한다.

### 주요 entrypoint

| 진입점 | 위치 | 역할 |
|---|---|---|
| WPF GUI | `private/save-hook/gui/App.xaml.cs` → `MainWindow.*` | `HwpSaveHook.exe`, 일반 실행·설정·연동·업데이트 UI |
| 투명 실행 | `App.RunTransparentAsync` → `TransparentRunner` | `--open` (바로가기·더블클릭) 문서 전달 실행 |
| CLI | `private/save-hook/launcher/Program.cs` → `LauncherCli` | `plan`·`launch`·`inspect`·`list`·`export-hwp`·`update-*` |
| 내보내기 워커 | `--export-worker` → `HwpxExport.RunWorker` | STA COM 오토메이션 격리 실행 |
| 업데이트 헬퍼 | `--apply-update`·`--recover-update` → `UpdateInstaller` | 부모 종료 후 설치 폴더 교체·복구 |
| 스모크 | `--smoke` → `CheckRuntimeFiles` + 창 생성 검사 | 설치·업데이트 검증 |
| x86 프로파일러 | `private/save-hook/profiler/HwpSaveHookProfiler.cpp` | CLR ReJIT로 대상 메서드 IL 교체 |

### 핵심 모듈

| 모듈 | 파일 | 책임 |
|---|---|---|
| 실행 계획·게이트 | `core/Execution/SaveHookLauncher.cs` | SHA-256 핀·프로파일러 존재·구조 판정 → `LaunchPlan`, 자식 프로세스 실행 |
| 투명 실행 오케스트레이션 | `core/Execution/TransparentRunner.cs` | 상태 확인·사용자 확인·재시도·ReJIT 대기 |
| 설치 탐색 | `core/Discovery/HwpInstallations.cs` | 레지스트리·바로가기·실행 중 프로세스·고정 드라이브 탐색 |
| 실행 중 상태 | `core/Discovery/HangulProcesses.cs` | 모듈 로드·ReJIT 로그로 `RunningHangulState` 판정 |
| 빌드 판별 | `core/Inspection/HwpBuildInspector.cs` | PE·메타데이터 직접 파싱, 대상 메서드·IL 지문 확인 |
| 파일 판별 | `core/Inspection/SavedFileInspector.cs`, `FileIdentity.cs` | HWP/HWPX 후보 판정, 동일 파일 판정(8.3·SUBST·정션 대응) |
| ReJIT 상태 | `core/Execution/RejitStatus.cs` | 프로파일러 로그 기록·판독·대기·정리(200개·14일) |
| 설정 | `core/Platform/SaveHookSettings.cs` | `%LOCALAPPDATA%\HwpSaveHook\` 원자적 읽기·쓰기 |
| 파일 연결 | `core/Platform/WindowsIntegration.cs` | 바로가기·ProgId 래퍼·백업·복구 |
| 내보내기 | `core/Execution/HwpxExport.cs` | COM 변환·게이트·임시 출력·방치 작업 정리 |
| 업데이트 | `core/Update/UpdateInstaller.cs`, `UpdateTransaction.cs`, `UpdateManifest.cs` | 서명 검증·다운로드·스테이징·원자 교체·롤백 |

### 데이터 저장 방식

- DB 없음. `%LOCALAPPDATA%\HwpSaveHook\` 아래 텍스트 설정(`save-mode.txt`, `compatible-mode.txt`, `hwp-path*.txt`, `assoc-backup.txt`), 실행 로그(`logs/hwp-*.log`), 업데이트 스테이징(`updates/`), 내보내기 작업(`exports/`)을 파일로 관리한다. 설정 쓰기는 `WriteSettingAtomic`(임시 파일 + `File.Replace`)으로 원자화하고, 읽기는 공유 위반 시 최대 4회 재시도한다.

### 외부 의존성

- 한글 `Hwp.exe` (대상, x86·.NET Framework 빌드 1개 검증), 한글 COM 오토메이션(`HWPFrame.HwpObject`), Windows 레지스트리(HKCU/HKLM 읽기, HKCU 쓰기), GitHub 릴리스·`raw.githubusercontent.com` 매니페스트(HTTPS 전용, ECDSA P-256 서명), .NET 10 SDK(빌드·CLI·테스트), MSVC x86(프로파일러), .NET Framework 4.8(GUI 실행).

### 핵심 실행 흐름

```text
[한글 열기] Entry Point → Handler → Core Logic → DB/File/API → Result
GUI 클릭 → MainWindow.Launch.Start → SaveHookLauncher.CreatePlan(해시·구조 판정)
  → UpdateTransaction.UseRuntimeFiles(설치 락) → 자식 Hwp.exe 실행(환경변수로만 프로파일러 연결)
  → RejitLog.WaitAsync(로그 판독) → 상태 표시(request-accepted → applied/failed)

[더블클릭] --open → TransparentRunner.RunAsync → RepairAssociation(연동 복구)
  → ResolveLaunchPath(저장 경로·자동 탐지·선택) → settled 상태 대기 → LaunchTransparent(뮤텍스+재검증)
  → WaitRejitAsync → 전달 확인·경고

[내보내기] ExportAsync → 격리 워커(STA) → ValidatePaths → COM Open/GetTextFile/Clear/Quit
  → DecodeHwp → PublishHwp(HWP 구조 확인 후 무덮어쓰기 이동) → response 기록

[업데이트] Check(서명 검증) → Stage(다운로드·해시·스테이징) → LaunchHelper(도우미 복사·부모 종료)
  → Apply(재검증·락·journal·백업·교체·smoke·commit/rollback)
```

## 3. Audit Coverage & Limitations

### 실제 확인한 주요 모듈

`core/` 15개, `launcher/` 5개, `gui/` 7개, `profiler/` 2개, `tools/inspect_format.py`, `updates/latest.json`, `docs/BUILD.md`, `docs/VERSION-COMPATIBILITY.md`(일부), `Build-Local.ps1`, `.github/workflows` 목록을 직접 읽었다. 특히 `SaveHookLauncher.CreatePlan`·`LaunchTransparentCore`, `TransparentRunner.RunAsync`, `HangulProcesses.GetState`, `HwpBuildInspector.InspectCore`, `UpdateInstaller.Apply`·`ExtractPackage`·`Download`, `UpdateTransaction.Replace`·`Recover`, `HwpxExport.Export`·`RunWorkerCore`·`PublishHwp`, `WindowsIntegration` 연결·백업·복구, `SaveHookSettings` 원자 쓰기, 프로파일러 `VerifyTarget`·`GetReJITParameters`·`Shutdown`을 전수 추적했다.

### CodeGraph로 분석한 호출 관계

`.codegraph/` DB 파일은 존재하지만, 이 세션에는 CodeGraph MCP 도구와 `codegraph` CLI가 모두 없어 호출 그래프를 조회할 수 없었다. "CodeGraph로 분석했다"고 쓰지 않는다. 대신 `muse.search`(리터럴·정규식)와 파일 직접 열람으로 호출 관계를 확인했다. 확인한 주요 관계:

- `SaveHookLauncher.Launch` 호출자: `MainWindow.Launch.Start`, `LauncherCli`(launch) — 둘 다 `UpdateTransaction.UseRuntimeFiles` 안에서 호출해 설치 락 → 세션 뮤텍스 순서를 지킨다.
- `LaunchTransparent` 호출자: `TransparentRunner` (테스트용 `LaunchTransparentCore` 직접 호출 포함). `ValidateTransparentState`는 후킹 계획일 때만 미적용·불명 상태를 거부한다.
- `RejitLog.WaitAsync` 호출자: GUI 관찰, CLI launch(6초), 투명 실행(12초). 판정 토큰은 계획의 `TargetToken`으로 통일된다.
- `UpdateTransaction.Replace` 호출자: `UpdateInstaller.Apply`, 테스트 전용 `ReplaceFiles`. `Recover`는 `Apply`·복구 헬퍼·시작 정리에서 호출된다.
- `EnableFileAssociation` 호출자: GUI 스위치. `RepairFileAssociation` 호출자: GUI 활성화 시점 + 매 `--open` 실행(미연동이면 즉시 복귀).

### 실행한 테스트

로컬 툴체인(`private/toolchain/dotnet-10.0.404`)으로 사전 빌드된 자체 스위트를 직접 실행했다.

```text
hwp-save-hook-tests.exe --cli <local dotnet> <hwp-save-hook.dll>
결과: 293/293 passed, 0 failed.
```

게이트·탐색·ReJIT 판정·투명 실행 결정·연동 백업·로그 정리·내보내기 게이트·업데이트 서명·트랜잭션 복구·다운로드 재시도·동시성 직렬화가 모두 통과했다. 한글 실기(`Hwp.exe` 필요)와 업데이트 서버 E2E는 이 환경에 한글 설치본이 없어 실행하지 않았다.

### 확인하지 못한 환경/외부 서비스

실제 한글 2022 설치본에서의 ReJIT 적용·저장 결과, COM 내보내기, GitHub 릴리스 다운로드, 장시간·다중 사용자·백신 공존 환경, 관리자 권한·읽기 전용 설치 폴더(`Program Files`)에서의 업데이트 폴백(코드는 분기되나 미실행).

### 분석상의 한계

- 정적 추적 + 단위 수준 자가 테스트가 근거이며, 한글 프로세스 내 동작은 프로파일러 코드와 로그 규약으로만 검증했다.
- `CLAUDE.md`·`AGENTS.md` 파일이 저장소에 없어(루트·`private/save-hook` 모두 부재) 작업 순서의 해당 항목은 확인할 수 없었다.
- 기존 감사 문서(`PROJECT_AUDIT.md` 외 2건)의 결론을 인용하지 않았다.

## 4. High-Risk Issues

### [ISSUE-001] 실험 모드에서 미검증 빌드의 저장 메서드를 통째로 `return false`로 교체

- **위치:** `private/save-hook/profiler/HwpSaveHookProfiler.cpp` `GetReJITParameters` (IL `ldc.i4.0; ret` 삽입), `VerifyTarget` compatible 분기 / `private/save-hook/core/Execution/SaveHookLauncher.cs` `EvaluateStructure`·`CreatePlan` (`allowCompatible`)
- **우선순위:** Medium
- **신뢰도:** Likely (코드 근거 강함 — 대체 IL과 판정 로직이 확정적이나, 미검증 빌드에서의 런타임 재현은 못함)
- **문제:** compatible 모드에서 대상 메서드(`Hwp.HwpFrame::ConvertToHwpxPath`) 본문 전체가 무조건 `false` 반환으로 바뀐다. 판정은 `HwpBuildInspector.MatchesSemantics`(에디션 판정 호출 + `GetUniqueHwpxPath` 호출의 존재 여부)에 의존하는데, 이는 호출 "존재"만 보고 호출 순서·조건 분기·반환값 사용처·`ref` 인자 부수효과를 보지 않는다. 메서드가 `false` 경로에서도 `ref` 인자를 쓰거나, 에디션 판정 외 조건으로 분기하는 빌드라면 호출자의 기대와 달라진다.
- **발생 조건:** 사용자가 "검증되지 않은 한글 버전에도 시도"(기본 OFF)를 켜고, 카탈로그에 없는 빌드를 실행한 경우에만. 검증된 빌드(`12.0.0.4645`)는 해당 없음.
- **영향:** HWPX로 저장되어야 할 상황에서 HWP로 저장되는 형식 오류, 또는 호출자가 `ref` 인자 기록을 기대할 때의 정의되지 않은 후속 동작. 데이터 파기(크래시·파일 손상) 방향이 아니라 "잘못된 형식으로 멀쩡히 저장" 방향이라 발견이 늦을 수 있다.
- **근거:** 프로파일러 `GetReJITParameters`는 토큰 일치 시 항상 `SetILFunctionBody(body)`를 수행하고, `body`는 `{ 0x16, 0x2A }` 고정이다. 런처 측 `EvaluateStructure`는 `TargetSemanticsMatch`가 이름 목록 포함 검사임을 `HwpBuildInspector.MatchesSemantics`에서 확인할 수 있다.
- **반증 확인:** 상위 보호 장치를 확인했다. (1) 기본 OFF이며 GUI·문서에서 실험으로 명시된다. (2) 런처는 토큰을 계산해 전달하고, 프로파일러 compatible 분기는 `m_expectedToken`과 실제 발견 메서드가 일치해야만 적용한다(이름·시그니처·토큰 3중 확인). (3) MVID·토큰이 카탈로그와 다르면 verified 모드에서는 절대 적용되지 않는다(`CORPROF_E_PROFILER_CANCEL_ACTIVATION` 또는 mismatch 로그 후 S_OK 복귀). (4) 저장 후 파일 형식 수동 확인을 안내한다. 이 장치들은 "엉뚱한 메서드를 거는" 사고는 막지만, "같은 이름·시그니처·유사 본문이나 의미가 미묘하게 다른 메서드"까지는 막지 못한다 — 지문이 의미 동등성의 필요조건이지 충분조건이 아니기 때문이다.
- **호출/영향 범위:** `MainWindow.CompatChanged`·`SaveHookSettings.ReadCompatibleEnabled` → `CreatePlan(allowCompatible)` → 자식 환경변수 `HWP_SAVEHOOK_TARGET_MODE=compatible`, `HWP_SAVEHOOK_TARGET_TOKEN` → 프로파일러 `ReadCompatibleMode`·`ReadExpectedToken`·`VerifyTarget` → `RequestReJIT` → `GetReJITParameters`. 영향은 해당 자식 한글 프로세스 1개로 격리되며(환경변수 상속 외 전파 없음), 다른 프로세스는 실행 파일명 검사에서 탈락한다.
- **권장 수정 방향:** (a) compatible 모드 진입 시 "실험: 저장 후 반드시 확장자를 확인" 경고를 1회성이 아니라 실행마다 표시하거나, (b) 지문을 강화한다(호출 순서·기본 분기 구조까지 비교, `ref` 인자 쓰기 여부 비교). 또는 (c) 빌드별 확인 결과를 `%LOCALAPPDATA%\HwpSaveHook\`에 기록해 같은 해시는 재경고 없이, 다른 해시는 다시 경고한다.
- **필요한 회귀 테스트:** Unit — `MatchesSemantics`에 호출 순서가 뒤바뀐·조건이 다른 합성 어셈블리(테스트 Fixture)를 넣고 거부되는지 확인. Integration — 실제 미검증 빌드(2018·2020·2024)에서 compatible ON/OFF 각각 저장 형식을 기록하는 수동 체크리스트 항목 추가(현재 `MANUAL-VERIFICATION.md`에 준하는 항목이 있으면 연결).

## 5. Potential Functional Gaps

- **Likely Gap — 검증 빌드가 1개뿐이다.** 카탈로그(`HwpBuildCatalog.Verified`)와 프로파일러(`VERIFIED_TARGETS`) 모두 한글 2022 교육기관용 `12.0.0.4645` x86 단일 행이다. 프로젝트 문서 스스로 2026-11 이후 공공기관용 2018~2024 확산을 기록하고 있어, 그 외 빌드 사용자는 실험 모드(ISSUE-001) 아니면 일반 실행뿐이다. 코드·문서 근거가 명확해 추정으로 쓰지 않는다.
- **Likely Gap — 파일 연결 백업 유실 시 복원이 어긋난다.** `assoc-backup.txt`가 삭제된 뒤 래퍼가 걸린 상태에서 연동을 끄면(`DisableAssociationCore`), 원본 명령을 모르기 때문에 키를 삭제하고 끝난다. 이후 더블클릭은 시스템 기본값으로 폴백된다. 정상 경로(백업 존재)에서는 복원 테스트가 통과하므로, 유실 경로만의 문제다. 재현 조건이 "사용자·클리너가 설정 파일을 지움"이라 Low로 본다.
- **추정 — 내보내기가 단일 파일씩만 된다.** GUI·CLI 모두 1회 1파일이며 폴더 일괄 변환이 없다. 대량移行 수요가 있으면 수동 반복이 필요하다. 코드상 제한이 명확하나 수요는 추정이다.
- **추정 — 저장 형식의 자동 감시가 없다.** 제품이 저장 이벤트를 보지 않으므로(문서화된 설계), 적용 실패·해제는 사용자가 저장된 파일을 열어 확인해야 한다. `SavedFileInspector` 확인 기능이 있으나 수동 실행이다.
- **확인됨 — x64 `Hwp.exe`는 아키텍처상 미지원이다.** `HasTargetMethod`가 `IsX86`을 요구하고, x86 프로파일러 DLL이라 구조적으로 당연하다. 단, 거부 사유 문구는 일괄 "저장 형식 변환 코드를 찾지 못해"로 나가므로(x64 managed 빌드도 `target-not-found`), 안내 정확성은 떨어진다. 기능상 fail-safe라 버그가 아니라 갭·문구 문제로 분류한다.

## 6. Documentation Mismatches

- `README.md` 프로젝트 구조에서 `tools/`를 "저장된 파일(HWP/HWPX) 포맷 정밀 검사 유틸리티"로 소개한다. 실제 `tools/inspect_format.py`와 `SavedFileInspector`는 주석·반환 문구에서 스스로 "후보 수준이며 내용 fidelity는 검증하지 않는다"고 밝힌다. "정밀" 표현이 과장이다. 기능상 영향은 없다.
- 작업 순서가 지목한 `CLAUDE.md`·`AGENTS.md`가 저장소에 존재하지 않는다(루트·`private/save-hook` 모두 확인). 규칙·에이전트 안내가 필요하다면 파일 부재 자체가 갭이다.
- 그 외 README의 상태 문구·동작 설명(게이트 실패 시 일반 실행, 로그 위치, 업데이트 흐름, 되돌리기 범위)은 코드와 일치함을 확인했다. `renew-manifest.yml` 존재로 "만료 전 자동 재서명" 주장도 뒷받침된다.

## 7. Recommended Fix Plan

### Phase 1 — Immediate

- ISSUE-001 대응 중 실행 시점 고지 강화(또는 지문 강화). 데이터 파기형 결함은 아니나, "잘못된 형식으로 멀쩡히 저장"은 발견이 늦어 파급이 큰 방향이다.
- 검증 빌드 확대 프로세스 가동(갭 1): 2018·2020·2024 실측 해시·MVID·토큰을 카탈로그·`Target.h`에 추가. 코드는 `inspect` 출력값을 그대로 넣는 구조라 변경 범위가 좁다.

### Phase 2 — Stability

- 연결 백업 유실 경로 보완: 래퍼가 걸려 있는데 백업이 없으면, 끄기 전에 현재 기계값(HKLM)을 조회해 백업으로 재생성하거나 사용자에게 "원본을 모르니 시스템 기본값으로 폴백된다"고 명시 안내.
- x64 등 비-x86 managed 빌드의 거부 사유를 `target-not-found`와 분리해 안내(`DescribePlan`·`EvaluateStructure`에 사유 추가, 테스트 1건).
- 설정 임시 파일(`setting-*.tmp`) 정리: 비정상 종료 시 잔류하므로 시작 정리(`CleanupAfterStart` 계열)에 패턴 삭제를 추가.

### Phase 3 — Structural

- `MatchesSemantics`를 호출 존재 검사에서 순서·분기 구조 비교로 강화(빌드 판별기의 책임 범위 내).
- 내보내기 일괄 변환(폴더 단위) — 수요 확인 후. 현재 단일 파일 흐름과 워커·게이트를 재사용한다.
- `UserChoiceLatest` 우선 판정에 대한 주석 근거 명시(현재는 읽기 전용이라 무해하나, Windows 동작 주장의 출처가 코드에 없음).

실제 코드는 수정하지 않는다.

## 8. Test Recommendations

- **Unit — compatible 지문 강화:** 호출 순서가 다른 합성 메서드(에디션 판정 없이 `GetUniqueHwpxPath`만 호출, `ref` 인자 기록 추가)를 `HwpBuildInspector` Fixture로 넣고 `HasCompatibleTarget == false`를 기대한다. 현재 스위트에 순서 변형 케이스가 없다.
- **Unit — x64 거부 사유 분리:** x64 managed Fixture에 대해 사유가 `target-not-found`가 아닌 전용 사유임을 단언한다(Phase 2 문구 작업의 회귀망).
- **Integration — 백업 유실 시 연동 해제:** 래퍼 적용 후 `assoc-backup.txt`를 삭제하고 `DisableFileAssociation`을 실행해, (a) 크래시 없음, (b) 최종 상태가 문서화된 폴백(시스템 기본값)임을 단언한다.
- **End-to-End — 실험 모드 저장 형식:** 실제 미검증 빌드가 있는 PC에서 compatible ON으로 저장 후 `SavedFileInspector` + 실물 확인을 기록한다. 자동화 불가이므로 `MANUAL-VERIFICATION.md` 항목으로.
- **Concurrency — 빠른 연속 더블클릭:** 동일 문서 2회 연속 `--open`에서 뮤텍스 직렬화·`HangulStartingException` 재시도(최대 2회) 후 종료 코드가 0·5 중 하나로 끝나고 좀비·교착이 없음을 확인한다(부분적으로 커버됨, 실물 타이밍 케이스 추가).
- **Regression — 업데이트 중단 복구:** `Replace` 중간 강제 종료 Fixture(스위트에 존재)의 변형으로, `smoke` 실패·`incoming` 잔류·`journal` 미기록 세 경우의 최종 상태(applied / rolled-back / recovery-required)를 각각 단언한다(대부분 커버됨, `journal` 미기록+백업 존재 조합을 추가).
- **Platform-specific — 8.3·SUBST·정션 경로:** 동일 파일의 표기 변형에 대해 `GetStateForPath`·`SameFile`이 동일 판정을 내림을 단언한다(일부 커버됨, SUBST 실물 1건 추가).

"테스트 추가"가 아니라 입력 조건과 기대 결과를 명시했다. 기존 293건은 모두 통과 상태이므로 위 항목은 추가분이다.

## 9. Final Assessment

- **Functional Correctness: Good.** 게이트가 실패 방향으로만 무너지고(Hook 아니면 일반 실행), 293개 자체 테스트가 전부 통과했다. 확정적 기능 오류는 찾지 못했다.
- **Runtime Stability: Good.** 세션 뮤텍스·설치 락 순서 일관, 타임아웃·취소·재시도 상한(다운로드 1회 재시도, 시작 재시도 최대 2회)이 있고, 예외는 사용자 안내 메시지로 수렴한다.
- **Data Integrity: Acceptable.** 업데이트 원자 교체·내보내기 무덮어쓰기·설정 원자 쓰기는 견고하다. ISSUE-001(실험 모드의 형식 오류 가능성)이 있어 Good으로 올리지 않는다.
- **Error Resilience: Good.** 읽기 실패·공유 위반·좀비 프로세스·취소·타임아웃 경로마다 fail-safe(보수적 판정 + 안내)가 있다. 반증 과정에서 NoUpdateAvailable·부모 종료·검증 실패 경로가 모두 정상 수렴함을 확인했다.
- **Cross-platform Robustness: Acceptable.** Windows 전용이 설계 목적이므로 Linux/macOS 미지원은 감점이 아니다. Windows 내에서는 8.3·SUBST·정션·인용 규칙·TLS 버전을 처리한다. x64 미지원은 문서화된 아키텍처 한계이나 안내 문구가 뭉뚱그려져 있어 Good은 아니다.
- **Test Confidence: Good.** 자체 스위트 293/293을 직접 실행 확인했고, 한글 실기 검증은 별도 문서로 분리되어 있다. 이 환경에서 실행 못 한 실기·서버 E2E가 잔여분이다.

**실제로 먼저 수정할 문제 3개:**

1. 실험(compatible) 모드의 의미-동등 추정 위험 — 실행 시점 고지 강화 또는 IL 지문 엄격화 ([ISSUE-001](#issue-001-실험-모드에서-미검증-빌드의-저장-메서드를-통째로-return-false로-교체)).
2. 검증 빌드 1개 문제 — 2018·2020·2024 실측 후 카탈로그·`Target.h` 확대 (Potential Functional Gaps 1).
3. 연결 백업 유실 시 복원 어긋남 — 백업 재생성 또는 폴백 명시 안내 (Potential Functional Gaps 2).

## 10. Follow-up (2026-12-03, 조치 완료분)

위 권고 중 이 환경에서 조치 가능한 항목을 구현하고 자체 테스트로 확인했다(301/301 통과, 기존 293 + 신규 8).

- ISSUE-001: `HwpBuildInspector.MatchesSemantics`가 호출 존재가 아니라 **순서**(에디션 판정이 `GetUniqueHwpxPath`보다 앞)를 요구하도록 강화. 순서가 뒤바뀐·판정 없는 지문은 `target-semantics-differ`로 거부된다. 회귀 테스트 3건 추가.
- x64 등 비-x86 managed 거부 사유를 `target-not-found`에서 `unsupported-architecture`로 분리하고 안내 문구를 추가. 기존 AnyCPU 테스트 단언을 새 사유로 갱신하고 회귀 테스트 1건 추가.
- 백업 유실 대응: 이미 감싸진 상태에서 백업이 없으면 다시 켤 때 기계 등록값을 원본으로 간주해 `assoc-backup.txt`에 재생성한다. 이후 해제는 키 삭제 대신 이 값을 복원한다(기록된 원본이 없을 때만 기존 폴백 유지). 회귀 테스트 2건 추가.
- 설정 원자 쓰기 잔재(`setting-*.tmp`) 정리: 1일 지난 파일만 지우는 `SaveHookSettings.PruneTempFiles`를 추가하고 GUI 시작 정리에서 호출한다. 회귀 테스트 2건 추가.
- 문서: `README.md`의 `tools/` 설명을 "정밀 검사"에서 "형식 후보 판정(내용 검증 아님)"으로 수정. `UserChoiceLatest` 주석을 실제 동작(읽기 전용 폴백) 기술로 교체.
- 미조치(사유 명시): 검증 빌드 확대(실물 한글 2018·2020·2024와 실기 저장 필요), 내보내기 일괄 변환(신규 기능, UX 결정 필요), 실기·서버 E2E(한글 설치본·네트워크 필요).
