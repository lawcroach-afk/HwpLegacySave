# Project Audit — Follow-up (UI·배포 파이프라인·테스트 체질)

감사 일시: 2026-12-03 (UTC) / 기준 커밋: 1차 감사·조치 이후 작업 트리(조치분 포함).
감사 방식: 코드 수정 없이 읽기·추적·실행만 수행. 1차(`PROJECT_AUDIT.md`), 2차(`PROJECT_AUDIT_2.md`), 3차(`PROJECT_AUDIT_3.md`)가 다룬 범위와 겹치지 않는 것만 독립적으로 재확인했다. 기존 보고서의 결론은 인용하지 않고, 3차가 지적한 항목이 현 트리에서 해소됐는지만 코드로 대조했다.

## 1. Executive Summary

이번 범위(UI 배선·릴리스 파이프라인·테스트 체질·문서/라이선스 정합)는 전반적으로 양호하다. High-Risk에 올릴 확정적 결함은 없다.

찾은 코드 이슈는 1건이다.

- **[F-001] 파일 연결 복구가 UI 스레드에서 전역 뮤텍스를 최대 5초 기다린다.** 생성자·창 활성화·연동 토글·바로가기 버튼에서 동기 실행된다. 경합이 있어야 발현하고 영향은 일시 멈춤이라 Low로 본다. 수정한다.

나머지는 설계대로 동작함을 확인했거나(3차 지적 3건 모두 현 트리에서 해소 확인), 설계상 의도된 동작(Gap 기록)이다.

데이터 손상/유실 가능성 여부: **없다.** 이번 범위에서 상태를 바꾸는 경로는 연결 복구(레지스트리 쓰기, 뮤텍스 직렬화)와 릴리스 게시(서명·해시·버전 가드)뿐이며, 둘 다 보호 장치가 코드로 확인된다.

가장 먼저 할 일: F-001 수정(백그라운드화), CLI 저장 경로 무시(Gap, 수정 없음·사유 명시), 실기 E2E는 한글 PC에서 수동으로.

## 2. Scope Understanding

1차는 코어 실행·게이트·업데이트·내보내기를, 2차는 서명 도구·프로브 스크립트·XAML 이름 일치를, 3차는 업데이트 서명 검증·타임아웃·종료 판정을 다뤘다(3차는 분리 전 파일 구조 기준). 이번 범위는 그 밖에 남았던 것이다.

- **UI 배선:** `gui/MainWindow.xaml`·`gui/App.xaml` 마크업과 `MainWindow.xaml.cs`(셸)·`InstallationChoiceWindow.cs`의 배선·수명주기. 코드비하인드 6분할 파일은 1차에서 읽었고, 이번에는 마크업 선언(`x:Name`·이벤트)과 생성자·`Activated`·종료 경로만 본다.
- **배포 파이프라인:** `.github/workflows/release.yml`·`renew-manifest.yml`, `Build-Local.ps1`(1차 기독), `Directory.Build.props`, `profiler/build.ps1`, `updates/README.md`.
- **테스트 체질:** 301개 자체 테스트의 타이밍·격리·외부 의존(가짜 한글·실물 한글 분기)을 취약성 관점에서만 본다. 테스트가 다루는 제품 로직 자체는 1차 범위라 다시 판정하지 않는다.
- **문서/라이선스 정합:** `THIRD-PARTY-NOTICES.md`·`profiler/inc/` 고지, `MANUAL-VERIFICATION.md`·`docs/BUILD.md`의 현재 코드와의 정합, `.gitignore`의 키·산출물 제외.

핵심 흐름(이번 범위):

```text
GUI 시작 → 생성자(RefreshMode·RefreshIntegrationStatus 동기) → Window_Loaded(Scan 비동기)
창 활성화 → RefreshMode·연동 복구·계획 갱신
태그 푸시 → release.yml(버전 대조·빌드·스모크·서명·제품키 검증·선행조상·다운그레이드 거부 → 게시)
매월 1일 → renew-manifest.yml(만료 90일 전·해시 대조 후 만료시각만 재서명 → 게시)
```

## 3. Audit Coverage & Limitations

### 실제 확인한 것

- `MainWindow.xaml` 전문, `App.xaml`, `InstallationChoiceWindow.cs` 전문. `x:Name` 23개와 코드비하인드 참조·XAML 이벤트 배선을 전수 대조했다(누락·오배선 없음).
- `release.yml`·`renew-manifest.yml` 전문, `Directory.Build.props`(`Version 1.4.5` = `updates/latest.json` 일치 확인), `profiler/build.ps1` 전문, `updates/README.md` 전문.
- `ConcurrencyTests`·`TransparentCoreTests`·`TransparentRunnerTests`·`CliTests`·`RejitInspectionTests`의 대기 상수·뮤텍스 이름·자식 프로세스 종류를 취약성 관점에서만 확인했다(테스트는 모두 통과 상태, 제품 로직 재심 없음).
- `THIRD-PARTY-NOTICES.md`·`profiler/inc/README.md`·`inc/LICENSE.TXT` 존재, `.gitignore`의 키·산출물 제외(`private/release-keys`는 `/private/*` 예외 규칙으로 미추적).
- 3차 지적 3건의 현 트리 해소 여부를 코드로 대조했다(§5).
- `git ls-files private/release-keys`에 해당하는 추적 파일 없음을 2차가 확인했고, `.gitignore` 규칙으로 재확인했다(재실행 아님).

### CodeGraph

`.codegraph/` DB는 있으나 이 세션에는 조회 수단(MCP·CLI)이 없어 사용하지 않았다. `muse.search`와 직접 열람으로 호출 관계를 확인했다.

### 실행한 테스트

이번 범위 자체는 UI·CI 파이프라인이라 자가 스위트로 직접 운동할 수 있는 부분이 적다. F-001 수정 뒤 전체 자가 스위트를 재실행해 301/301 통과를 확인했고, GUI `--smoke`(배포 레이아웃 재현: EXE·config·x86 프로파일러 배치)도 종료 코드 0으로 통과했다(XAML 파싱·창 생성·STA 마샬링 경로). GUI 실기는 디스플레이·상호작용이 필요해 제외한다.

### 확인하지 못한 것

실물 한글에서의 저장·내보내기·연동 실기, 릴리스 워크플로 실실행(서명 키 필요), `--smoke` 외 GUI 실기(디스플레이·상호작용 필요).

## 4. Findings

High-Risk(Confirmed·근거 강한 Likely)에 올릴 항목은 없다. 아래 1건은 코드 근거가 확정적이나 심각도가 낮아 Findings로 기록하고 수정한다.

### [F-001] 파일 연결 복구가 UI 스레드에서 전역 뮤텍스를 최대 5초 기다린다

- **위치:** `private/save-hook/gui/MainWindow.xaml.cs` `RefreshIntegrationStatus` → `WindowsIntegration.RepairFileAssociation` → `WithAssociationLock` (`mutex.WaitOne(TimeSpan.FromSeconds(5))`)
- **우선순위:** Low / **신뢰도:** Likely (코드는 확정적, 실발현 재현은 못함)
- **문제:** 생성자·창 `Activated`·연동 토글·바로가기 버튼에서 연동 복구를 동기 실행한다. 복구는 전역 뮤텍스(`Global\HwpSaveHook.Association.<SID>`)를 최대 5초 기다린 뒤 레지스트리를 읽고, 필요할 때만 쓴다. 다른 런처 창이나 문서 열기(`--open`도 매번 복구를 시도한다)가 뮤텍스를 잡고 있는 순간 창 활성화가 걸리면 UI가 최대 5초 멈춘다.
- **발생 조건:** GUI 창 2개 동시 실행, 또는 연동 쓰기 작업과 창 활성화가 겹칠 때. 읽기만 하는 경우에도 뮤텍스 대기는 동일하다.
- **영향:** 일시적인 입력 멈춤. 데이터·설정 손상은 없다(쓰기는 뮤텍스 안에서 직렬화되고, 실패 시 조용히 넘어간다).
- **근거:** 호출 4곳이 모두 UI 스레드이며, `WithAssociationLock`의 대기는 동기식이다. `--open` 경로도 같은 뮤텍스를 사용하므로 경합 상대가 실재한다.
- **반증 확인:** 평상시 대기는 수 ms이며 쓰기는 변경 필요 시에만 일어난다. `Activated`는 `_busy`일 때 스킵한다. 즉 경합이 없으면 체감되지 않는다 — 그래서 Low이며, "항상 느리다"는 주장은 반증된다. `RefreshMode`의 설정 읽기 재시도(최대 약 400ms)도 같은 층위라 이번 수정에서는 건드리지 않는다(상한이 작고 발현 조건이 같다).
- **호출/영향 범위:** 생성자(시작 1회) · `Activated`(매 활성화) · `AssocChanged` · `Shortcut_Click` → `RepairFileAssociation` → 쓰기 필요 시 `EnableAssociationCore`. 수정은 이 호출을 백그라운드로 옮기고 컨트롤 갱신만 디스패처로 되돌린다. 동작(읽기·쓰기·문구)은 그대로 둔다.
- **권장 수정 방향:** `RefreshIntegrationStatus`를 "백그라운드 복구 + UI 스레드 컨트롤 갱신"으로 분리한다. 뮤텍스·쓰기는 그대로 둔다.
- **필요한 회귀 테스트:** GUI라 자가 스위트에 직접 넣지 못한다. 대신 빌드 0경고·`--smoke`(XAML 파싱·창 생성 경로) 통과로 배선 회귀를 막고, `--open`·연동 토글의 기존 스위트(`assoc repair` 계열)가 그대로 통과하는지로 복구 로직 무변경임을 확인한다.

## 5. Potential Functional Gaps

- **확인됨 · 3차 지적 3건은 현 트리에서 해소되어 있다.** (a) 서명기는 `ValidateArtifact(url, size)`로 크기·HTTPS를 검사하고(`UpdateCommands.Sign`), 릴리스·갱신 워크플로는 게시 전에 제품 공개키로 `update-verify`를 실행한다 → 잘못된 키·규격 외 ZIP은 게시 전에 중단된다. (b) 투명 실행의 `CreatePlan`은 `ResolveTimeout` 제한 안에 들어갔고(`TransparentOperations.ResolveLaunchAsync`), 형식 확인은 백그라운드 작업(`RunCancellableOperation` + 8초 제한), CLI `list`·`inspect`는 전체 판독을 `InspectWithTimeoutAsync`로 감싼다. (c) `RejitLog.WaitAsync`는 로그 판독 전후로 `process.HasExited`를 확인하고 종료를 `ProcessExited`로 반환한다. 재감사한 것이 아니라 코드 대조이며, 각 항목의 원래 재현은 3차 보고서를 따른다.
- **확인됨 · CLI `plan`·`launch`는 저장된 수동 선택(`hwp-path.txt`)을 읽지 않는다.** `FindPreferred(hwp, token)`는 인자 없으면 자동 탐지만 한다. 문서는 `--hwp` 지정을 안내하므로 오동작이 아니라 설계이며, 자동화용 무상태(stateless)라는 이점이 있다. 저장 선택과 달라질 수 있다는 점만 Gap으로 기록하고 코드는 바꾸지 않는다(바꾸면 자동화 동작이 바뀌는 부작용이 크다).
- **남음(추정) · 실기 E2E.** 1·2차와 동일. 한글 설치 PC에서 `MANUAL-VERIFICATION.md` 절차가 필요하다.
- **해당 없음 · 테스트 체질.** 대기 상수는 5~10초급, 뮤텍스는 실행마다 고유 이름, 자식 프로세스는 `cmd /c exit`·자가 슬립·사본 실행 파일로 자체 완결된다. 실물 한글 의존 분기는 스킵 가드가 있다. 깨지기 쉬운 구조(고정 포트·공유 뮤텍스·시간 경쟁 단언)는 찾지 못했다.

## 6. Documentation Mismatches

없음. 대조한 항목: `updates/README.md`의 서명 대상 문자열·1년 만료·재서명 주기는 코드·워크플로와 일치한다. `MANUAL-VERIFICATION.md`의 버튼·문구("저장 파일 형식 확인" 등)는 현재 XAML과 일치한다. `BUILD.md`의 종료 코드·2분 제한·취소 동작은 코드와 일치한다. `THIRD-PARTY-NOTICES.md`와 `inc/README.md`·`LICENSE.TXT`는 출처·버전(`v8.0.11`)·라이선스(MIT)가 서로 일치하고, 번들된 제3자 산출물은 헤더 4종뿐이다(olefile은 선택 의존이며 번들 아님). `README.md`의 보고서 목록에 본 문서를 추가한다(2차 선례와 동일).

## 7. Recommended Fix Plan

### Phase 1 — Immediate

- F-001 수정: 연동 복구 백그라운드화(동작·문구 무변경). 빌드 0경고 + 전체 스위트 + `--smoke` 시도.

### Phase 2 — Stability

- 없음. 이번 범위에서 추가 안정화 항목은 나오지 않았다.

### Phase 3 — Structural

- CLI 저장 선택 무시: 현행 유지. 장래에 바꾼다면 `--hwp` 미지정 시 저장 선택을 쓰는 옵트인 플래그 형태로만(자동화 호환 보존). 이번에는 하지 않는다.

실제 코드는 F-001과 README 목록 1줄만 수정한다.

## 8. Test Recommendations

- **Build:** `launcher`·`launcher.tests`·`gui` 3개 프로젝트 `--no-restore` 빌드 0경고·0오류.
- **Regression(기존 스위트):** `assoc repair` 계열(복구 로직 무변경 확인), `transparent run` 계열(뮤텍스·재시도 동작 무변경 확인) 전체 통과.
- **Smoke:** `HwpSaveHook.exe --smoke` 종료 코드 0(XAML 파싱·창 생성·마샬링 경로 회귀 방지). GUI 실기(디스플레이 필요)는 `MANUAL-VERIFICATION.md` §1·§2로.
- **E2E(수동):** GUI 창 2개를 동시에 띄우고 한쪽에서 연동 ON/OFF를 반복하는 동안 다른 쪽 창 전환·버튼 조작이 멈추지 않음을 확인(F-001 수정 검증). 기대 결과: 5초 멈춤 없음.

## 9. Final Assessment

- **Functional Correctness: Good.** 이번 범위에서 오배선·오판정 로직은 없다(XAML 23개 이름 전수 일치, 파이프라인 가드 완비).
- **Runtime Stability: Acceptable.** F-001 하나가 UI 멈춤 경로로 남아 있어 수정한다. 그 외 차단 I/O는 백그라운드·제한 안에 있다.
- **Data Integrity: Good.** 게시 파이프라인(서명·해시·버전·선행조상·다운그레이드 거부)과 연결 백업·뮤텍스 직렬화가 코드로 확인된다.
- **Error Resilience: Good.** 복구 실패는 조용히 넘기고(문서 열기에 지장 없음), 게시 실패는 태그·main 갱신 전에 중단된다.
- **Cross-platform Robustness: Acceptable.** Windows 전용 설계이며, 이번 범위의 Windows 의존(레지스트리·뮤텍스·vcvars·`Compress-Archive`)에 대안이 필요 없다.
- **Test Confidence: Acceptable.** 자가 스위트는 체질이 단단하나(§5), GUI·CI 파이프라인은 스위트 밖에 있어 `--smoke`·수동 절차에 의존한다.

**먼저 수정할 문제 3개:**

1. F-001 연동 복구의 UI 스레드 대기 — 백그라운드화 (본 보고서에서 수정).
2. CLI 저장 선택 무시 — 현행 유지하되 Gap으로 명시 (수정 없음).
3. 실기 E2E — 한글 PC에서 `MANUAL-VERIFICATION.md` §1·§2 수행 (환경 필요).
