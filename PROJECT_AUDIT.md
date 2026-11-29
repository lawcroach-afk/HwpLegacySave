# Project Audit

감사 기준은 2026-11-29 KST, `main`의 `4636793`과 제품 버전 v1.4.2다. 이 문서는 현재 버전을 기준으로 갱신했다. 이전 보고서와 v1.4.1·v1.4.2 조치 이력은 Git의 해당 커밋에 남아 있으며, 후속 보고서 [PROJECT_AUDIT_2.md](PROJECT_AUDIT_2.md)도 참고했다.

**후속 구현 상태.** 아래 평가와 줄 번호는 위 기준 커밋에 대한 기록이다. 후속 변경에서 ISSUE-001의 추정 PID 강제 종료를 제거하고 COM 종료를 확인할 수 없을 때 안내하도록 했다. ISSUE-002는 런처 실행 경계에 설치 잠금과 복구 저널 검사를 추가했고, ISSUE-003은 자동 복구 쓰기를 대상 ProgId로 제한했다. 로그 조회 한도, 격리된 업데이트 작업 폴더 정리, 내보내기 스트리밍 및 취소 검사, 개발·사용 안내도 수정했다. 후속 자체 테스트 212개, x86 프로파일러 로드와 WPF 시작 검사가 통과했다. 실제 한글과 탐색기에서 수행할 시험은 [수동 검증 체크리스트](docs/MANUAL-VERIFICATION.md)에 있다.

## 1. Executive Summary

**전체 위험도는 높음이다.** 지원 빌드의 정적 판정, 배포 프로파일러 로드, WPF 시작, 런처 자체 테스트 204개가 통과했다. 실제 한글과 Windows 셸이 호출을 이어받거나 두 런처가 동시에 동작할 때는 다음 세 경계에 빈틈이 있다.

| 순서 | 문제 | 우선순위 / 신뢰도 |
| --- | --- | --- |
| 1 | 내보내기 정리가 COM 소유권을 증명하지 못한 한글 프로세스를 강제 종료할 수 있다. | High / Likely |
| 2 | 업데이트가 교체 중 중단되면 이미 열린 런처에서 복구 전 설치 파일을 사용할 수 있다. | High / Confirmed |
| 3 | 일부 ProgId의 자동 복구가 다른 런처를 가리키는 ProgId까지 덮어쓴다. | Medium / Confirmed |

**데이터 유실 가능성은 있다.** ISSUE-001에서 별도로 열린 한글을 잘못 종료하면 그 창에서 저장하지 않은 작업이 유실될 수 있다. 실제 유실은 관찰하지 않았다. 내보내기 결과는 같은 폴더에서 구조를 검사한 뒤 기존 파일을 덮어쓰지 않는 방식으로 게시한다. 업데이트 중단의 확인된 영향 범위는 런처 설치 파일과 저장 모드의 동작이다.

가장 먼저 내보내기의 프로세스 소유권 확인과 종료 경계를 수정한다. 이어 업데이트 복구 확인을 실제 실행 경계에 두고, 자동 파일 연결 복구의 쓰기 대상을 제한한다.

## 2. Project Understanding

한글 HWP 저장 런처는 지원하는 Windows 한글 프로세스에서 HWP5 저장을 유지한다. 별도 내보내기 기능은 설치된 한글 오토메이션으로 HWPX를 새 HWP 파일로 변환한다. 지원이 검증된 저장 유지 대상은 한글 2022 교육기관용 x86 `12.0.0.4645`이며, 실험 모드는 x86 CLR 및 저장 변환 메서드의 구조 판정과 사용자 동의를 거친다.

| 기능 | 진입점에서 결과까지 |
| --- | --- |
| 설치 검색·선택 | WPF `App_Startup → MainWindow.Scan / SelectPath` 또는 CLI `list / inspect / plan` → `HwpInstallations`의 레지스트리·바로가기·파일 탐색과 경로 검증 → `HwpBuildInspector`의 PE·메타데이터 검사 및 `SaveHookLauncher.CreatePlan` → 선택 경로·탐지 캐시 기록 또는 계획·오류 표시 |
| 저장 유지 | WPF `MainWindow.Start` 또는 CLI `launch` → 실행 파일과 계획 재검사 → `SaveHookLauncher.Launch → StartSingleInstance → Process.Start` → 자식에만 CLR 환경 전달 → x86 프로파일러의 `ModuleLoadFinished → RequestOnWorker → GetReJITParameters` → 실제 저장은 한글 → `RejitLog.WaitAsync`와 GUI·CLI 상태 |
| 탐색기·바로가기 | WPF `AssocChanged / Shortcut_Click → WindowsIntegration` → HKCU ProgId 및 백업 또는 바탕화면 `.lnk` → `App_Startup --open → RunTransparentAsync` → 저장된 경로와 모드, 현재 프로세스 상태 확인 및 필요 시 사용자 확인 → `LaunchTransparentCore`에서 잠금 안에 상태 재확인 → 한글이 문서를 열거나 기존 인스턴스로 전달 |
| 저장 형식 검사·내보내기 | WPF 파일 선택 또는 CLI `export-hwp` → `HwpxExport.ExportAsync`에서 HWPX 구조와 출력 경로 검사 → 별도 STA 도우미 `RunWorker → ReadHwpData` → 등록된 `HWPFrame.HwpObject`의 `Open / GetTextFile / Clear / Quit` → 임시 응답 → `PublishHwp`에서 HWP5 후보 검사 후 이동, 실패 시 정리 및 오류 표시 |
| 업데이트·복구 | WPF `CheckForUpdate / InstallUpdate → UpdateInstaller.Check / Stage / LaunchHelper` → HTTPS, 서명·만료·버전 및 ZIP 해시·크기 검사 → `App.ApplyUpdate → UpdateInstaller.Apply → UpdateTransaction.Replace` → 설치 잠금, 재검증, 시작 검사, 백업·저널 기록, 파일 교체·커밋 → 결과 기록과 재시작. 복구는 `App_Startup → LaunchRecoveryHelper → RecoverAfterParentExit → Recover`로 진행 |

공용 C# 코어는 WPF에서 .NET Framework 4.8 x64 실행 파일에 포함되고, CLI와 자체 테스트에서는 .NET 10 Windows 프로젝트로 참조된다. 네이티브 DLL은 MSVC로 빌드한 x86 CLR 프로파일러다. 외부 의존성은 Windows 레지스트리·셸·COM·구조적 저장소, 설치된 한글, GitHub의 업데이트 매니페스트 및 릴리스 ZIP이다. 릴리스 서명 키는 빌드 워크플로에서 사용하고 제품에는 검증 공개키를 둔다.

DB가 없으며 스키마·마이그레이션 대신 사용자별 파일과 레지스트리, 설치 폴더의 파일 트랜잭션을 사용한다. `%LOCALAPPDATA%\HwpSaveHook`에 모드·선택 경로·탐지 캐시·연동 백업·로그·업데이트 작업/결과를 저장한다. 연동 변경은 사용자 SID별 전역 뮤텍스, 한글 시작·변환·일부 업데이트 작업은 Windows 세션별 뮤텍스, 업데이트 파일 교체는 설치 폴더별 배타 파일 잠금을 사용한다.

## 3. Audit Coverage & Limitations

- 루트 [README.md](README.md), [빌드 가이드](docs/BUILD.md), [호환성 문서](docs/VERSION-COMPATIBILITY.md), [수동 검증 체크리스트](docs/MANUAL-VERIFICATION.md), [설계](docs/superpowers/specs/2026-11-26-hwp-save-hook-design.md), [검증 기록](docs/superpowers/specs/2026-11-26-hwp-save-hook-rejit-handoff.md), [업데이트 명세](updates/README.md), 프로젝트 파일·빌드 스크립트·릴리스/갱신 워크플로를 확인했다. 루트에 `CLAUDE.md`와 `AGENTS.md` 파일이 없어 세션으로 전달된 CodeGraph 우선 및 `main` 작업 규칙을 적용했다.
- CodeGraph MCP의 `codegraph_explore`로 WPF 시작과 투명 실행, GUI·CLI의 내보내기 공용 경로, 파일 연결 자동 복구, 업데이트 교체·복구·잠금, 네이티브 ReJIT와 로그 판독 관련 호출부를 확인했다. XAML 이벤트, 자식 프로세스 실행 인수, COM 호출, CLR 콜백과 YAML 워크플로는 소스와 설정으로 연결했다. CodeGraph의 자동 호출 관계는 동적 라이브러리 내부 동작이나 실행 순서를 증명하지 않는다.
- 감사 호스트는 Windows ARM64이며 로컬 x64 .NET SDK 10.0.404와 MSVC x86 도구를 사용했다. 기존 복원 자산으로 CLI와 테스트를 Release 빌드했고 두 빌드 모두 경고·오류가 0개였다. CLI 경로를 넘겨 런처 자체 테스트를 실행해 **204/204 통과**했다. 설치된 한글의 MVID·토큰과 IL 지문은 테스트에서 읽기 전용으로 확인했다.
- x86 DLL을 새로 빌드하고 WPF를 임시 폴더에 Release 게시했다. 게시본과 같은 DLL을 대상으로 `build-and-probe.ps1 -ProfilerPath`가 로드·클래스 팩터리 및 CLR 콜백 인터페이스 검사를 통과했고, 새 WPF의 `--smoke`도 종료 코드 0이었다. 프로브는 실제 한글 저장 시 ReJIT된 코드가 실행됐다는 증거로 사용하지 않았다.
- 실제 한글의 저장·COM 변환·탐색기 기본 앱 전환, 복수 로그인 세션, 물리 x64 Windows 및 실제 GitHub 다운로드·설치와 CI 게시를 실행하지 않았다. 테스트의 가짜 프로세스, 임시 폴더와 격리된 레지스트리 키를 사용했다. Linux·macOS는 제품 지원 범위 밖이다. 이번 이슈의 재현 조건은 코드 또는 테스트로 확인된 범위와 수동 확인이 남은 범위를 각 항목에 표시했다.

## 4. High-Risk Issues

### [ISSUE-001] 내보내기를 취소할 때 별도로 열린 한글을 강제 종료할 수 있다

- **위치** `core/HwpxExport.cs`의 `RunWorker`(22행), `SessionHangulProcesses`(95행), `RecordServer`(116행), `TerminateRecordedServer`(129행), `ReadHwpData`(245행). 파일 경로는 `private/save-hook/` 기준이다.
- **우선순위** High
- **신뢰도** Likely
- **문제** COM 활성화 전후에 같은 세션에서 새로 나타난 `Hwp.exe`가 하나면 그 프로세스를 내보내기 서버로 기록한다. 작업 취소나 시간 초과 때 기록된 PID와 시작 시각이 맞으면 해당 프로세스를 강제 종료한다. 프로세스가 그대로임을 확인하는 정보로는 COM 객체가 그 프로세스에 속하는지 판단할 수 없다.
- **발생 조건** 두 스냅샷 사이에 사용자가 시작 메뉴 등으로 독립적으로 한글을 열고, 실제 COM 서버의 생성·종료 또는 스냅샷 접근 실패가 겹쳐 새 사용자 프로세스만 관찰된다. 이후 내보내기가 취소되거나 오류로 끝나야 한다.
- **영향** 사용자가 직접 연 한글 창이 닫힐 수 있고, 저장하지 않은 편집이 있었다면 유실될 수 있다. 실제 COM 스케줄링과 사용자 문서 유실은 재현하지 않았다.
- **근거** `ReadHwpData`는 `Activator.CreateInstance` 직전에 목록을 얻고 반환 직후에 차이를 계산한다. `SessionHangulProcesses`는 조회 실패를 건너뛴다. `RecordServer`는 관찰된 추가 항목 수만 확인한다. 부모 정리와 watchdog 모두 `TerminateRecordedServer`를 호출한다.
- **반증 확인** 시작 시 한글 실행 여부 검사와 세션별 뮤텍스는 동일 런처 계열의 동시 시작을 제어한다. 시작 메뉴에서의 독립 실행은 이 잠금에 참여하지 않는다. 추가 항목이 둘 이상이면 기록하지 않는 방어와 PID 재사용 방어는 이미 있다. 관찰된 항목이 하나지만 소유권이 틀린 경우는 그대로 남는다. 자체 테스트는 모호한 목록과 PID 재사용, 기록된 가짜 프로세스의 종료를 검증한다.
- **호출/영향 범위** CodeGraph에서 WPF `Export_Click`과 CLI `ExportHwp`가 `ExportAsync`로 합류하는 관계, `RunWorker → ReadHwpData`와 정리 호출을 확인했다. COM 서버 내부의 프로세스 선택은 동적 경계다.
- **권장 수정 방향** COM 세션과 연결된 프로세스 식별 정보를 확인한 경우에만 강제 종료를 허용한다. 확인 수단이 없는 설치에서는 귀속이 불명확한 프로세스를 남기고 종료 상태를 안내한다.
- **필요한 회귀 테스트** 독립적으로 시작한 테스트 프로세스 하나만 감지되고 소유권 증거가 없는 상황에서 취소 시 그 프로세스가 살아 있어야 한다. 귀속을 확인한 격리 테스트 서버는 취소·제한 시간 종료 뒤 정리돼야 한다. 양쪽에서 원본과 기존 출력의 해시가 유지돼야 한다.

### [ISSUE-002] 열린 런처에서 업데이트 복구 대기 중에도 한글을 열 수 있다

- **위치** `gui/App.xaml.cs`의 `App_Startup`(49행 부근), `gui/MainWindow.xaml.cs`의 `Start`(534행), `core/SaveHookLauncher.cs`의 `Launch`(325행)와 `StartSingleInstance`(436행), `core/UpdateTransaction.cs`의 `Replace`(41행)와 `HasPendingRecovery`(35행), `core/UpdateInstaller.cs`의 `Apply`(241행)와 `RecoverAfterParentExit`(392행).
- **우선순위** High
- **신뢰도** Confirmed
- **문제** WPF 시작 시에는 미커밋 저널을 확인하지만, 이미 열린 창의 [한글 열기]는 실행 직전 저널을 확인하지 않는다. 업데이트 도우미가 중단되고 잠금이 풀리면 이 창은 복구 대기 상태에서도 실행을 시도한다.
- **발생 조건** 같은 설치본의 런처 창 두 개 중 한쪽에서 업데이트하고, 저널을 기록해 일부 파일을 교체한 뒤 커밋 전에 도우미가 중단된다. 이미 열려 있던 다른 창에서 한글이 꺼진 상태로 실행한다.
- **영향** 기존 런처 코드와 교체된 프로파일러·설정이 함께 사용될 수 있다. 버전 조합에 따라 저장 모드 실패나 상태 오판이 가능하다. 그때 한글이 시작되면 정상 복구 도우미는 한글을 닫을 때까지 복구를 보류한다. 저널 검사 누락과 실행 경로 도달은 소스로 확인했고, 특정 혼합 버전의 실제 저장 결과는 검증하지 않았다.
- **근거** `Replace`는 파일 교체 전에 저널을 게시하고 EXE를 마지막에 교체한다. `MainWindow.Start`는 경로를 다시 읽고 실행 계획을 세우지만 설치 저널을 읽지 않는다. `StartSingleInstance`는 방치된 뮤텍스 획득을 허용하고 실행 중인 한글이 없으면 시작 콜백을 실행한다. 한편 `Apply`의 초기 `Recover(target)`는 설치 잠금 아래에서 실행되지만 한글 실행 여부를 검사하는 뮤텍스보다 앞에 있다.
- **반증 확인** 배타 설치 잠금은 도우미 사이의 교체를 직렬화한다. 런처 창에서 한글을 여는 경로는 해당 설치 잠금을 사용하지 않는다. 세션 뮤텍스는 교체 도중 시작을 지연시키지만 도우미가 끝난 뒤 저널의 지속 상태를 검사하지 않는다. 사전·사후 smoke, 백업, 재시작 복구가 있어도 이미 열린 창의 호출 경로는 그대로 남는다.
- **호출/영향 범위** CodeGraph에서 `MainWindow.Start → SaveHookLauncher.Launch → StartSingleInstance`와 `App.ApplyUpdate → UpdateInstaller → UpdateTransaction` 경로를 확인했다. 중단 후 시작 검사 누락을 직접 확인한 대상은 배포 WPF의 기존 창이다.
- **권장 수정 방향** 설치 파일을 사용하는 실행 경계에서 저널 상태를 잠금 아래 확인하고, 교체·복구와 한글 시작이 같은 규약을 사용하도록 한다. 기존 GUI에서 복구나 재시작으로 이어질 방법을 제공하고 잠금 순서를 명시한다.
- **필요한 회귀 테스트** 동일한 임시 설치의 첫 번째 업데이트를 프로파일러 파일 교체 후 커밋 전에 중단한다. 두 번째 창의 실행은 자식을 시작하기 전에 거부돼야 하고, 복구 뒤 기존 EXE·설정·DLL의 해시가 일치해야 한다. 커밋이 완료된 상태에는 정상 실행을 허용한다.

### [ISSUE-003] 자동 파일 연결 복구가 다른 런처의 ProgId까지 다시 쓴다

- **위치** `core/WindowsIntegration.cs`의 `FindHangulProgIds`(234행), `NeedsAssociationRepair`(379행), `CommandNeedsRepair`(391행), `RepairFileAssociation`(400행), `EnableAssociationCore`(420행).
- **우선순위** Medium
- **신뢰도** Confirmed
- **문제** 자동 복구가 필요한 ProgId를 하나 찾으면 명시적 연동 켜기와 같은 쓰기 루틴을 호출한다. 이 루틴은 감싼 ProgId 전체를 순회하며 현재 런처 경로로 다시 기록한다.
- **발생 조건** 이전에 연동을 켠 사용자의 기본 `.hwp`가 현재 런처를 가리키고, 다른 지원 형식의 ProgId 하나는 다른 위치의 런처를 가리킨다. 또 하나의 발견된 ProgId가 한컴 업데이트 뒤 풀렸거나 따옴표가 빠진 구형 명령이면 자동 복구가 시작된다.
- **영향** 사용자가 따로 지정한 다른 런처 위치가 바뀐다. 이후 해당 형식은 예상과 다른 런처 버전으로 열리고, 현재 런처 위치를 이동하거나 제거하면 문서 열기가 실패할 수 있다.
- **근거** `NeedsAssociationRepair`는 `Any(CommandNeedsRepair)`로 결론만 반환한다. `RepairFileAssociation`은 대상 목록을 전달하지 않고 `EnableAssociationCore`를 호출한다. 이 함수는 이미 다른 런처로 감싼 항목까지 포함하는 `FindHangulProgIds`의 결과를 순회하고 485행에서 각 HKCU 명령 기본값을 쓴다.
- **반증 확인** 기본 `.hwp` 자체가 다른 위치를 가리키면 조기에 반환하며, 항목별 `CommandNeedsRepair`도 다른 위치를 제외한다. 기본 `.hwp`가 현재 위치이고 다른 항목이 복구를 시작시키면 이 보호는 전체 쓰기 작업에 전달되지 않는다. SID별 뮤텍스는 동시 쓰기를 제한한다. 테스트는 분류 함수에서 다른 위치를 유지하는지 확인하지만, 다중 ProgId 자동 복구의 최종 쓰기 범위는 검사하지 않는다.
- **호출/영향 범위** CodeGraph에서 GUI `RefreshIntegrationStatus`와 문서 열기 `App.TryRepairAssociation`이 같은 복구 함수로 이어짐을 확인했다. 지원 형식의 HKCU 열기 명령에 영향을 준다.
- **권장 수정 방향** 자동 복구에서는 잠금 안에서 변경 대상 ProgId와 예상 기존 명령을 정하고 그 항목만 갱신한다. 명시적으로 연동을 다시 켤 때의 동작은 자동 복구와 구분한다.
- **필요한 회귀 테스트** 격리된 레지스트리에 정상 `.hwp`, 다른 위치로 연결된 `.hwpx`, 복구가 필요한 `.hwt` ProgId를 구성한다. 자동 복구 후 `.hwt`만 갱신되고 다른 두 명령은 원문 그대로여야 한다.

## 5. Potential Functional Gaps

| 상태 | 항목 | 근거와 영향 |
| --- | --- | --- |
| Confirmed Gap | 보존한 실행 로그가 상태 읽기 범위에서 빠질 수 있음 | `RejitLog.Prune`은 실행 중인 프로세스의 오래된 로그를 보존한다. `ReadRunning`은 수정 시각순 상위 200개만 읽는다. 프로세스 시작 뒤 생성된 더 최신 로그가 200개 이상 남으면 보존된 로그가 조회에서 빠져 해당 프로세스의 상태를 확인하지 못할 수 있다. 기존 테스트는 보존 및 파싱을 확인한다. [RejitStatus.cs](private/save-hook/core/RejitStatus.cs#L173) |
| Likely Gap | COM 활성화 자체가 멈추거나 `Quit`가 실패하면 종료 상태가 불확실함 | 서버 기록은 `Activator.CreateInstance`가 반환한 뒤에만 가능하다. 또한 `Quit`의 COM 예외를 삼킨 뒤에도 도우미가 `ok`를 쓸 수 있고, 이 경우 부모의 추가 정리가 생략된다. 실제 한글에서 얼마나 자주 프로세스가 남는지는 확인하지 못했다. [HwpxExport.cs](private/save-hook/core/HwpxExport.cs#L245) |
| Confirmed Gap | 정리 중 파일 잠금이 풀린 뒤에도 이름을 바꾼 업데이트 폴더가 남을 수 있음 | `Retire`는 작업 폴더를 먼저 원자적으로 격리해 기록 손상을 예방한다. 그 후 삭제가 실패하면 시작 정리는 고정 이름의 커밋 폴더만 찾으므로 이미 격리된 `-retired-*`의 재정리가 없다. 설치 롤백과 별개인 디스크 정리 문제다. [UpdateTransaction.cs](private/save-hook/core/UpdateTransaction.cs#L167) |
| 추정 | 대형 파일·지연된 디스크에서 내보내기 취소 응답이 느릴 수 있음 | 도우미 응답의 Base64 문자열과 부모의 디코딩 결과가 메모리에 올라가며, 쓰기·형식 확인 내부에는 취소 확인 지점이 없다. 입력 크기별 메모리와 응답 시간은 측정하지 않았다. [HwpxExport.cs](private/save-hook/core/HwpxExport.cs#L192) |

## 6. Documentation Mismatches

- 설계 문서는 저장된 수동 경로가 유효하지 않으면 자동 검색한다고 설명한다. `--open`의 `ResolveLaunchPath`는 유효하지 않은 수동 경로에서 예외를 내고, 경로 재지정 또는 [자동 선택]을 안내한다. 진입점별 동작을 명시해야 한다. [설계](docs/superpowers/specs/2026-11-26-hwp-save-hook-design.md#L13) · [HwpInstallations.cs](private/save-hook/core/HwpInstallations.cs#L109)
- 빌드 가이드는 다른 위치의 런처를 가리키는 연결을 자동 복구에서 제외한다고 설명한다. ISSUE-003 경로에서 다른 ProgId가 복구를 시작시키면 그 연결도 다시 쓴다. [빌드 가이드](docs/BUILD.md) · [WindowsIntegration.cs](private/save-hook/core/WindowsIntegration.cs#L379)
- README와 수동 검증 체크리스트는 중단 시 내보내기용 한글도 종료된다고 설명한다. 실제 종료는 COM 활성화 후 프로세스를 식별하고 기록할 수 있는지와 종료 성공 여부에 달려 있다. [README.md](README.md) · [수동 검증 체크리스트](docs/MANUAL-VERIFICATION.md) · [HwpxExport.cs](private/save-hook/core/HwpxExport.cs#L115)
- 네이티브 빌드 스크립트의 머리말은 CLR 헤더를 저장소에 동봉하지 않는다고 설명한다. 필요한 네 헤더는 현재 추적 파일이며 신규 빌드는 동봉본을 사용한다. [profiler/build.ps1](private/save-hook/profiler/build.ps1) · [헤더 안내](private/save-hook/profiler/inc/README.md)

## 7. Recommended Fix Plan

### Phase 1 — Immediate

1. ISSUE-001의 강제 종료를 소유권 확인이 가능한 프로세스로 제한하고, 취소·시간 초과·작업 오류에서 같은 규칙을 사용한다.
2. ISSUE-002의 설치 잠금과 세션별 시작 잠금 순서를 정한다. 실제 한글 실행 경계에 저널 검사를 추가하고 기존 창에서도 복구 안내로 이어지도록 한다.

### Phase 2 — Stability

1. ISSUE-003의 자동 복구를 대상 ProgId별로 적용하고, 다중 형식 및 다른 설치본 명령 보존을 검증한다.
2. 로그 보존과 상태 조회가 같은 범위를 사용하게 하고, COM 종료 실패를 사용자에게 전달한다. 이미 격리된 업데이트 작업 폴더는 다시 정리할 수 있게 한다.
3. 제품 동작과 일치하도록 수동 경로 오류, 자동 파일 연결 복구, 내보내기 취소의 조건을 문서에 반영한다.

### Phase 3 — Structural

1. COM 호출·프로세스 조회·종료의 경계를 주입할 수 있게 만들어 실제 한글 없이 소유권 경쟁과 실패를 테스트한다.
2. 업데이트의 교체·커밋·복구를 외부에서 중단할 수 있는 임시 설치 시험을 추가한다. WPF와 탐색기 진입점의 동작까지 같은 시나리오로 확인한다.

## 8. Test Recommendations

| 유형 | 입력·실행 조건 | 기대 결과 |
| --- | --- | --- |
| Unit | 관측된 신규 PID 하나에 COM 귀속 정보 없음, PID 재사용, 귀속이 확인된 프로세스 | 앞의 두 경우는 종료하지 않고, 마지막 경우에만 대응하는 프로세스에 종료 요청 |
| Integration | 자동 복구에 정상 명령, 다른 디렉터리 런처 명령, 구형 또는 풀린 명령이 함께 존재 | 복구 대상만 바뀌고 나머지 두 명령과 별도 레지스트리 값은 유지 |
| End-to-End | 검증 빌드에서 공백·한글이 포함된 경로의 표·이미지·각주 HWP를 열고 ON 상태로 저장. 이어 별도 HWPX를 HWP로 내보내기 | 원래 경로의 HWP 저장과 ReJIT 완료 상태를 확인하고, 새 HWP를 재개방해 본문·서식·개체를 비교. 원본 HWPX 해시는 유지 |
| Concurrency | 같은 임시 설치에서 두 번째 런처가 열린 채 업데이트를 일부 교체 후 중단. 별도 시험에서 연속 더블클릭과 시작 요청을 겹치게 함 | 복구 전 두 번째 런처에서 한글 실행 차단, 복구 후 모든 파일이 이전 빌드와 일치. 중복 시작 시험에서는 기대한 한글 인스턴스 수와 문서 열기 결과 확인 |
| Regression | COM 승인 대기 중 취소, 마지막 파일 이동 직전 목적지 생성, 실행 중 프로세스의 로그보다 최신인 로그 200개 이상 배치 | 귀속이 확인된 내보내기 서버만 정리. 기존 파일 및 원본의 해시 유지. 최신 로그가 많아도 해당 프로세스의 적용 여부 판독 |
| Integration | 로컬 테스트 HTTPS에서 응답 중단·만료 매니페스트·해시 불일치·정상 서명, 교체 전후 smoke 실패를 각각 유도 | 취소와 제한 시간 구분. 검증 실패 시 설치 파일 변화 없음. 교체 뒤 smoke 실패 시 기존 설치 복구 및 원인 표시 |
| Platform-specific | 물리 Windows x64에서 x86 대상 한글과 WPF x64를 실행. 한글·공백 경로, 표준 사용자, 쓰기 불가 설치 경로, 여러 설치 버전 사용 | 지원 빌드에서 HWP 저장과 실제 셸 인자 전달을 확인. 권한 부족은 수동 설치 안내. 호환 빌드는 명시적 동의 이후에만 저장 모드를 시도 |

## 9. Final Assessment

| 평가 항목 | 등급 | 근거 |
| --- | --- | --- |
| Functional Correctness | Needs Work | 지원 빌드 판정과 핵심 보조 경로는 자동 검증됐다. 자동 파일 연결 복구에는 쓰기 범위 오류가 있다. |
| Runtime Stability | Needs Work | 프로세스 격리와 잠금이 있다. COM 소유권과 이미 열린 런처의 업데이트 중단 처리가 불완전하다. |
| Data Integrity | High Risk | 내보내기 원본과 기존 목적지는 보호한다. 잘못된 프로세스 종료 시 저장 전 편집을 잃을 가능성이 있다. |
| Error Resilience | Needs Work | 네트워크·변환 제한 시간과 업데이트 롤백을 갖췄다. 일부 종료 실패와 복구 대기 상태가 실제 진입점에 전달되지 않는다. |
| Cross-platform Robustness | Acceptable | Windows 전용 범위가 명시돼 있다. ARM64 호스트에서 x64 GUI·CLI와 x86 로드 검사를 통과했다. 물리 x64와 실제 한글·셸 경로의 최신 검증은 남아 있다. |
| Test Confidence | Acceptable | 204개 자체 검사, 새 x86 DLL 프로브, WPF smoke가 통과했다. 주요 이슈의 다중 프로세스·실제 셸·COM 경계를 직접 다루는 시험이 필요하다. |

실제로 먼저 수정할 문제는 다음 세 가지다.

1. **ISSUE-001** 내보내기 서버의 소유권을 확인할 수 있을 때만 해당 프로세스를 종료한다.
2. **ISSUE-002** 이미 열린 런처에서도 한글을 시작하기 전에 설치 저널과 복구 상태를 확인한다.
3. **ISSUE-003** 자동 파일 연결 복구에서 변경 요건이 맞는 ProgId만 갱신한다.
