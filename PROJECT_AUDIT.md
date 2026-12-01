# Project Audit

감사 기준일은 2026-11-30 KST이며, 대상은 `main`의 `67ee920`과 제품 버전 v1.4.3이다. 이 문서는 기존 루트 감사 보고서를 현재 버전 기준으로 갱신한 것이다. 이전 보고서는 Git 이력에서 확인할 수 있다. [후속 감사 기록](PROJECT_AUDIT_2.md)

**후속 구현.** 아래 평가는 감사 기준 커밋의 상태를 기록한다. 후속 변경에서 ISSUE-001~003을 수정하고, 내보내기 임시 파일 회수, 일시적 다운로드 오류 재시도, 게시 매니페스트의 버전 역행 차단을 추가했다. Release 자체 테스트 224개, WPF 시작 검사, 새로 빌드한 x86 DLL의 CLR 인스턴스 검사가 통과했다. 게시 버전 검사는 로컬 임시 매니페스트에서 이전·동일·새 버전으로 확인했다. 실제 한글 저장·COM·탐색기 및 GitHub 배포 검증은 수동 체크리스트에 남겼다. [수동 검증](docs/MANUAL-VERIFICATION.md)

이후 실행 상태, 파일 읽기 제한 시간, 배포 서명을 추가로 감사하고 수정했다. 적용 내용과 검증 결과는 후속 보고서에 기록했다. [추가 감사 및 조치](PROJECT_AUDIT_3.md)

## 1. Executive Summary

**전체 위험도는 높음이다.** Windows 런처 자체 테스트 213개, WPF 시작 검사, 기존 x86 DLL의 CLR 프로파일러 인스턴스화 검사가 통과했다. 업데이트 복구와 파일 연결 복원에서는 격리된 입력으로 상태 불일치를 재현했다. GUI와 바로가기의 설치 경로 처리 차이는 코드에서 확인했다.

| 우선순위 | 신뢰도 | 핵심 문제 |
| --- | --- | --- |
| High | Confirmed | 업데이트 복구에서 EXE가 먼저 롤백되고 뒤의 파일 복원에 실패하면, 기존 복구 도우미에서 [확인]을 다시 눌러도 설치 EXE 비교를 통과할 수 없다. |
| Medium | Confirmed | 자동 복구가 한글의 새 열기 명령을 감싼 뒤 연동을 끄면 오래된 명령을 복원할 수 있다. |
| Medium | Confirmed | 직접 지정한 한글이 사라지면 GUI는 다른 설치를 실행할 수 있지만, 같은 설정의 바로가기와 탐색기 실행은 중단된다. |

**사용자 문서의 손상·유실은 확인되지 않았다.** 확인된 무결성 영향은 일부만 복원된 설치 파일과 갱신된 사용자별 파일 연결 값에 있다. 저장 경로 선택의 불일치는 사용자가 예상한 한글 버전이나 HWP 저장 유지 적용 여부에 영향을 줄 수 있다. 내보내기는 원본을 읽고, 후보 검사와 덮어쓰기 없는 이동으로 새 파일을 게시한다.

가장 먼저 업데이트 복구의 재시도 경계를 수정한다. 이어 자동 재연동 이후의 복원 대상을 바로잡고 직접 지정 경로의 실패 정책을 통일한다.

## 2. Project Understanding

HwpLegacySave는 Windows에서 지원하는 한글 빌드의 저장 시 HWP5 형식을 유지하는 런처다. 검증 목록에는 한글 2022 교육기관용 x86 `12.0.0.4645`가 있으며, 실험 모드는 x86 CLR 및 대상 메서드 구조 확인과 사용자 동의를 거친다. HWPX 내보내기는 Windows에 등록된 한글 오토메이션을 사용한다.

| 기능 | 입력부터 결과까지 |
| --- | --- |
| 설치 검색·선택 | WPF `App_Startup → MainWindow.Scan / SelectPath`, CLI `list / inspect / plan` → 사용자 입력, 레지스트리, 바로가기, 프로세스 및 설치 폴더 → `HwpInstallations` 검증 → `HwpBuildInspector` 및 `CreatePlan` → UI·JSON 결과와 GUI 선택 경로·탐지 캐시 |
| HWP 저장 유지 | GUI `MainWindow.Start` 또는 CLI `launch` → `CreatePlan`의 해시·PE·메타데이터 확인 → `SaveHookLauncher.Launch → StartSingleInstance → Process.Start` → 자식에 CLR 환경 전달 → x86 DLL의 `ModuleLoadFinished → RequestOnWorker`, CLR의 `GetReJITParameters` 및 컴파일 콜백 → 한글이 문서 저장 → `RejitLog`에서 요청 접수·적용·실패 판독 |
| 바로가기·탐색기 | `Shortcut_Click / AssocChanged → WindowsIntegration` → 바탕화면 `.lnk` 또는 HKCU ProgId와 백업 → `App_Startup --open → RunTransparentAsync → ResolveLaunchPath` → 열린 한글의 설치 경로·상태 확인과 필요한 사용자 확인 → `LaunchTransparent → LaunchTransparentCore`에서 잠금 안에 재확인 → 한글에 인수 전달 |
| 내보내기·형식 확인 | `Export_Click` 또는 CLI `export-hwp → HwpxExport.ExportAsync` → HWPX 구조, 출력 확장자·존재 여부 검사 → STA 도우미 `RunWorker → ReadHwpData` → COM `Open / GetTextFile / Clear / Quit` → 임시 응답·데이터 → `PublishHwp`에서 후보 검사 후 같은 폴더에서 이동 → 결과·취소·종료 경고. WPF의 형식 확인은 별도로 `SavedFileInspector` 사용 |
| 업데이트 | `CheckForUpdate / InstallUpdate → UpdateInstaller.Check / Stage / LaunchHelper` → HTTPS·서명·만료·버전·ZIP 크기·해시 검증 → `App.ApplyUpdate → UpdateInstaller.Apply → UpdateTransaction.Replace` → 잠금, 재검증, 시작 검사, 백업·저널·교체·커밋 → 결과 기록 및 재실행. 중단 시 `App_Startup → LaunchRecoveryHelper → RecoverAfterParentExit → Recover` |

WPF는 .NET Framework 4.8 x64이며 공용 C# 소스를 EXE에 포함한다. CLI와 자체 테스트는 .NET 10 Windows에서 공용 코어 프로젝트를 참조하며, MSVC로 별도의 x86 네이티브 DLL을 빌드한다. 런타임 외부 의존성은 Windows 레지스트리, 셸, COM 및 구조적 저장소, 설치된 한글, GitHub 업데이트 매니페스트와 릴리스 ZIP이다. 배포물에는 ECDSA P-256 검증 공개키가 있고, 서명 개인키는 릴리스 작업에서 사용한다.

모드·직접 지정 경로·탐지 캐시·연동 백업·로그·업데이트 작업과 결과는 `%LOCALAPPDATA%\HwpSaveHook`에 저장한다. 연동 변경은 HKCU와 사용자별 뮤텍스, 한글 시작과 COM 실행 구간은 세션별 뮤텍스, 설치 교체는 설치 폴더의 배타 파일 잠금과 백업·저널을 사용한다. 문서는 한글에서 저장하며 DB 트랜잭션과 마이그레이션은 적용 대상이 없다.

## 3. Audit Coverage & Limitations

- 루트와 소스 디렉터리의 README, 빌드·호환성·설계·수동 검증 문서, 업데이트 명세, 프로젝트 설정·솔루션·빌드 스크립트, 릴리스·매니페스트 갱신 워크플로를 확인했다. 루트에 `CLAUDE.md`와 `AGENTS.md` 파일이 없어 세션으로 전달받은 CodeGraph와 Git 작업 규칙을 적용했다. [README](README.md) · [빌드](docs/BUILD.md) · [호환성](docs/VERSION-COMPATIBILITY.md) · [설계](docs/superpowers/specs/2026-11-26-hwp-save-hook-design.md) · [수동 검증](docs/MANUAL-VERIFICATION.md) · [업데이트 명세](updates/README.md)
- CodeGraph MCP의 `codegraph_explore`를 먼저 사용했다. `Apply → Replace → Recover` 호출 경로, `ExportAsync`의 GUI·CLI 호출자와 `PublishHwp`, `EnableAssociationCore`의 등록·복구 호출자, `ResolveLaunchPath`와 경로 탐지, `Launch`와 세션 잠금, `ReadRunning`의 로그 판독 호출 관계를 확인했다. XAML 이벤트, 프로세스 인수, COM·CLR의 런타임 연결, PowerShell·YAML과 출력에서 생략된 분기는 직접 확인했다. 그래프의 호출 관계만으로 스레드·프로세스 간 순서나 외부 구현 동작을 판정하지 않았다.
- Windows ARM64에서 로컬 .NET SDK 10.0.404와 기존 복원 자산을 사용했다. Release CLI 빌드는 경고·오류 0개였고, CLI DLL을 전달한 Release 자체 테스트는 **213/213 통과**했다. 테스트 안에서 설치된 한글의 MVID·토큰·IL 지문도 읽기 전용으로 확인했다.
- WPF를 임시 폴더로 Release 게시해 기존 x86 DLL을 함께 배치했고 `--smoke`의 종료 코드가 0이었다. `build-and-probe.ps1 -ProfilerPath`로 같은 기존 DLL의 로드, 클래스 팩터리, CLR 프로파일러 콜백 인터페이스 생성을 확인했다. 네이티브 DLL 자체의 재빌드는 수행하지 않았다.
- v1.4.3에 반영된 이전 감사 조치도 확인했다. 내보내기는 추정한 한글 PID를 강제 종료하지 않고, 실행 경계에서 미완료 업데이트 저널을 검사하며, 파일 연결 자동 복구의 쓰기 대상을 개별 ProgId로 제한한다. 이번 이슈는 그 조치 이후에 남은 경로에서 확인했다.
- 추가로 임시 디렉터리와 고유한 HKCU 테스트 키를 사용해 재연동 후 복원과 부분 롤백을 확인했다. 복구 시험은 실제 `Recover`와 EXE 내용 비교 함수를 호출했고 GUI 도우미의 대화상자는 코드로 추적했다. 운영 파일 연결, 설치 디렉터리, 사용자 문서를 변경하지 않았다.
- 실제 한글 저장·COM 변환, 탐색기 기본 앱 전환, 물리 x64 PC, 복수 로그인 세션, 실제 GitHub 다운로드·설치와 Actions 게시를 실행하지 않았다. Linux·macOS는 Windows WPF·COM·CLR 구성의 제품 지원 범위 밖이다. [수동 검증 체크리스트](docs/MANUAL-VERIFICATION.md)

## 4. High-Risk Issues

아래 위치의 파일은 `private/save-hook/` 기준이다.

### [ISSUE-001] 일부 롤백 후 기존 복구 도우미의 재시도가 막힌다

- **위치** `core/Update/UpdateTransaction.cs`의 `Replace`(64행)·`Recover`(122행), `core/Update/UpdateInstaller.cs`의 `RecoverAfterParentExit`(394행), `gui/App.xaml.cs`의 `ApplyUpdate`(83행).
- **우선순위** High
- **신뢰도** Confirmed
- **문제** 교체는 런처 EXE를 마지막에 처리하고, 롤백은 저널을 역순으로 처리한다. EXE를 이전 버전으로 복원한 뒤 설정이나 DLL에서 실패하면, 현재 도우미는 새 EXE의 복사본인 상태로 남는다. 다음 시도는 같은 도우미와 이미 복원된 이전 EXE를 비교하는 단계에서 중단된다.
- **발생 조건** 업데이트가 새 EXE를 배치한 뒤 커밋 전에 중단된다. 첫 복구에서는 EXE만 되돌린 후 백신·백업 도구 등이 잡고 있는 다른 파일 때문에 실패한다. 사용자가 잠금을 해소하고 기존 복구 창에서 [확인]을 누른다.
- **영향** 재시도 안내가 제공하는 경로로는 런처 설치를 복구하거나 대기하던 문서를 열 수 없다. 저널과 백업은 남으며, 남은 잠금이 해소되고 복원된 EXE를 새로 실행할 수 있으면 다시 복구를 시작할 수 있다.
- **근거** 임시 설치 폴더에서 EXE 및 설정 백업과 저널을 준비하고 설정 파일에 배타 핸들을 열었다. 첫 롤백은 EXE를 이전 내용으로 되돌리고 설정에서 실패했다. 잠금을 해제한 뒤 저널이 대기 상태이고 도우미 복사본과 복원된 EXE의 비교가 실패함을 확인했다. `Recover` 자체에 도달시키면 같은 백업으로 남은 설정을 복원했다.
- **반증 확인** 설치 잠금은 작업 간 충돌을 막고, 저널과 백업은 롤백을 반복할 수 있게 하며, 복구 대기 검사는 GUI·바로가기의 설치 파일 사용을 막는다. 그러나 `RecoverAfterParentExit`는 저널이 남았을 때 매 시도마다 EXE 동일성 검사를 통과해야 한다. `App.ApplyUpdate`의 [확인] 반복은 새 도우미를 만들지 않는다.
- **호출/영향 범위** 업데이트 중단 후 GUI 또는 `--open` → `LaunchRecoveryHelper → App.ApplyUpdate → RecoverAfterParentExit → Recover`. 런처 복구, 전달된 문서 인수 및 GUI 한글 시작에 영향을 준다.
- **권장 수정 방향** 복구 작업의 설치 대상과 신뢰 근거를 시작 시 검증하고, 동일 작업의 진행 상태를 저널에 기록해 정상적으로 복원된 EXE 변경을 다음 시도에서 인정한다. 설치 경로와 도우미의 검증은 유지한다.
- **필요한 회귀 테스트** 새 EXE 배치 직후 중단된 설치에서 설정 파일을 잠근다. EXE 복구 뒤 첫 실패를 확인하고 잠금을 풀어 같은 도우미에서 재시도한다. 모든 기존 해시가 복원되고 복구 대기가 해제되며 전달 문서가 한 번만 열린다. [복구 도우미](private/save-hook/core/Update/UpdateInstaller.cs#L394) · [트랜잭션](private/save-hook/core/Update/UpdateTransaction.cs#L122) · [재시도 UI](private/save-hook/gui/App.xaml.cs#L103)

### [ISSUE-002] 자동 재연동 후 OFF가 오래된 한글 열기 명령을 복원한다

- **위치** `core/Platform/WindowsIntegration.cs`의 `RepairAssociationCommands`(408행), `EnableAssociationCore`(431행), `DisableAssociationCore`(547행).
- **우선순위** Medium
- **신뢰도** Confirmed
- **문제** 이미 백업된 ProgId를 재연동할 때 현재 명령을 감싸면서 백업 값은 처음 등록 시점의 명령으로 유지한다. 이후 OFF는 그 오래된 값을 복원한다.
- **발생 조건** 연동을 켠 뒤 한컴 업데이트나 재설치가 같은 ProgId의 HKCU 열기 명령을 새 설치 경로로 바꾼다. 런처 또는 바로가기에서 자동 복구가 실행된 후 사용자가 연동을 끈다.
- **영향** 갱신된 열기 명령이 유실된다. 오래된 설치가 삭제된 경우 탐색기 더블클릭이 실패할 수 있으며, 남아 있으면 다른 버전이 열릴 수 있다.
- **근거** 임시 HKCU 키에서 같은 ProgId를 구 경로로 등록한 뒤 새 경로로 갱신했다. 실제 `RepairAssociationCommands`가 해당 명령을 감쌌고, `DisableFileAssociation`은 새 경로 대신 구 경로를 복원했다.
- **반증 확인** 사용자별 뮤텍스와 원자적 백업 기록은 런처끼리 쓰기가 엇갈리는 상황을 줄인다. 재연동 전에 다른 위치의 런처 래퍼를 제외하고, OFF는 현재 명령이 래퍼일 때만 복원한다. 이 경우 현재 값은 이 런처가 재연동한 래퍼이므로 소유권 검사를 통과하고, 기존 백업 항목 때문에 직전 열기 명령은 백업에 반영되지 않는다.
- **호출/영향 범위** GUI `RefreshIntegrationStatus` 및 `App.TryRepairAssociation → RepairFileAssociation → RepairAssociationCommands → EnableAssociationCore`, 이후 GUI `AssocChanged → DisableFileAssociation → DisableAssociationCore`. 재연동된 ProgId를 사용하는 확장자에 영향을 준다.
- **권장 수정 방향** 래퍼가 풀려 실제 한글 명령으로 갱신됐으면 새 래퍼를 쓰기 전에 해당 ProgId의 복원 값을 갱신한다. 기존 래퍼 형식만 고치는 경우에는 직전 원본 명령과 기본 매핑 소유권을 보존한다.
- **필요한 회귀 테스트** 구 한글 명령 → 연동 ON → 같은 ProgId를 새 한글 명령으로 갱신 → 자동 재연동 → OFF에서 새 명령과 인수가 그대로 복원된다. 함께 등록한 다른 ProgId는 유지된다. [재연동](private/save-hook/core/Platform/WindowsIntegration.cs#L408) · [백업](private/save-hook/core/Platform/WindowsIntegration.cs#L463) · [해제](private/save-hook/core/Platform/WindowsIntegration.cs#L547)

### [ISSUE-003] 직접 지정 경로가 사라지면 GUI와 바로가기의 동작이 갈린다

- **위치** `gui/MainWindow.xaml.cs`의 `Scan`(151행), `ShowPlan`(201행), `Launch_Click`(237행), `Start`(534행), `UpdateButtons`(774행), `core/Discovery/HwpInstallations.cs`의 `ResolveLaunchPath`(109행).
- **우선순위** Medium
- **신뢰도** Confirmed
- **문제** GUI 탐색은 직접 지정 경로가 유효하지 않으면 다른 설치의 자동 선택 계획을 먼저 적용한다. 경고를 표시하고 반환할 때도 그 계획은 실행 가능하며, 직접 지정 설정은 계속 사라진 경로를 담고 있다.
- **발생 조건** A를 직접 지정한 뒤 삭제·이동하거나 경로가 바뀌고, B가 자동 탐지된다. 런처를 열거나 [다시 찾기] 후 GUI 실행 버튼을 누른다.
- **영향** GUI는 B를 열 수 있다. 동일 설정으로 바탕화면 바로가기나 탐색기에서 열면 경로 재지정 안내가 뜨고 중단된다. B가 저장 유지 미지원 빌드라면 GUI 버튼은 일반 모드로 표시되며, 그 상태에서 저장 형식은 B의 정책을 따른다.
- **근거** `Scan`은 유효한 수동 계획이 없으면 자동 후보를 골라 `ShowPlan`에서 `_plan`과 경로 입력란을 갱신한 다음 경고를 표시한다. `RunOperation`이 끝나면 `UpdateButtons`가 그 계획으로 실행을 허용한다. `ResolveLaunchPath`는 같은 설정에서 예외를 반환한다. 기존 테스트의 수동 경로 누락 사례는 투명 실행의 코어 경로를 검증한다.
- **반증 확인** GUI는 경고와 자동 선택 상태를 표시하고, `Start`는 현재 계획의 경로를 재검사한다. 그러나 현재 계획은 이미 B이며 저장된 직접 지정 경로와의 일치를 확인하지 않는다. [자동 선택]을 눌러 설정을 해제하는 분기와도 별개다.
- **호출/영향 범위** GUI `Window_Loaded / Scan_Click → Scan → ShowPlan → Launch_Click → Start → SaveHookLauncher.Launch`와 `App_Startup --open → RunTransparentAsync → ResolveLaunchPath` 사이의 차이다.
- **권장 수정 방향** 직접 지정한 경로가 사라지면 어떤 진입점에서도 실행을 중단하고, 후보 목록과 [자동 선택]으로 명시적인 재지정을 받는다. 해제 또는 재지정이 성공하면 화면 상태·저장값·실행 계획을 함께 갱신한다.
- **필요한 회귀 테스트** 임시 A·B 설치 중 A를 지정한 뒤 A를 제거한다. 시작과 [다시 찾기] 모두 B를 제시하되 선택 전까지 GUI·바로가기에서 한글을 시작하지 않는다. B를 직접 선택하거나 [자동 선택]을 누르면 두 경로 모두 같은 B를 실행한다. [GUI 탐색](private/save-hook/gui/MainWindow.xaml.cs#L151) · [버튼 활성화](private/save-hook/gui/MainWindow.xaml.cs#L774) · [투명 실행 경로](private/save-hook/core/Discovery/HwpInstallations.cs#L109)

## 5. Potential Functional Gaps

- **Confirmed Gap — 중단된 내보내기의 임시 데이터 정리.** 통상 오류와 취소는 부모의 `finally`가 작업 폴더를 정리한다. 부모가 강제 종료되면 워치독이 도우미 수명을 제한하지만 작업 폴더를 정리하지 않는다. 문서의 임시 복사본이나 게시 직전의 옆 폴더 임시 파일이 남을 수 있다. 내보내기 전용 임시 저장 위치, 작업 소유권 및 다음 실행 시 청소가 필요하다. [작업 폴더](private/save-hook/core/Execution/HwpxExport.cs#L113) · [게시](private/save-hook/core/Execution/HwpxExport.cs#L185)
- **Confirmed Gap — 게시 매니페스트 버전의 단조 증가 검사.** 릴리스 작업은 태그와 프로젝트 버전 일치, 태그 커밋의 main 포함, 게시 작업 직렬화를 확인한다. 게시 직전 main의 기존 매니페스트 버전과 비교하는 단계가 없다. 이전 태그를 다시 게시하면 이미 최신 설치는 낮은 버전을 거부하지만, 오래된 설치가 다시 오래된 대상을 안내받을 수 있다. 실제 Actions 게시는 수행하지 않았다. [릴리스](.github/workflows/release.yml#L80) · [클라이언트 버전 검사](private/save-hook/core/Update/UpdateManifest.cs#L85)
- **Likely Gap — 오프라인·일시 네트워크 장애의 자동 복구.** 매니페스트 확인과 다운로드는 전체 제한 시간·취소·크기 제한을 갖추고 있으며 수동으로 다시 시도할 수 있다. 같은 요청에 대한 제한된 자동 재시도는 없다. 일시 오류에서만 후퇴 시간을 둔 재시도를 적용하고, 서명·크기·버전 오류는 즉시 종료하는 정책을 검토할 수 있다. [전송 경계](private/save-hook/core/Update/UpdateInstaller.cs#L566)
- **추정 — 오토메이션 COM 인스턴스의 소유권.** 도우미는 작업 직전 같은 세션에 한글이 있는지 확인한다. 확인 직후 외부에서 연 한글과 COM 서버의 인스턴스가 공유되는지는 등록된 한글 빌드에서 확인이 필요하다. 현재 도우미는 취소 시 자체 프로세스만 종료하며, 정상·예외 경로의 `Quit` 대상은 활성화한 COM 객체다. 실제 문서 유실로 분류할 증거는 없다. [도우미](private/save-hook/core/Execution/HwpxExport.cs#L27) · [COM 종료](private/save-hook/core/Execution/HwpxExport.cs#L219)

## 6. Documentation Mismatches

- README는 복구 후 문서 열기를 안내하고, 빌드 가이드는 복구 창의 [확인] 재시도를 설명한다. 일부 파일이 먼저 복원되면 기존 복구 도우미에서 그 흐름을 완료할 수 없는 조건이 있다(ISSUE-001). [README](README.md) · [빌드 가이드](docs/BUILD.md)
- README는 연동을 끄면 저장한 이전 연결로 돌아간다고 안내하고, 빌드 가이드는 이후 다른 앱이 설정한 값을 보존한다고 설명한다. 변경된 한글 명령을 자동으로 다시 감싼 다음 OFF를 하면 재연동 직전 값을 잃을 수 있다는 설명이 빠져 있다(ISSUE-002). [README](README.md) · [빌드 가이드](docs/BUILD.md)
- 빌드 가이드는 직접 지정 경로가 다음 GUI 실행·바로가기·더블클릭에 적용된다고 설명한다. 저장한 경로를 잃었을 때 GUI에서 자동 탐지 후보가 실행 가능해지지만 바로가기에서는 실행이 중단된다는 차이가 빠져 있다(ISSUE-003). [빌드 가이드](docs/BUILD.md)

## 7. Recommended Fix Plan

### Phase 1 — Immediate

- ISSUE-001의 복구 재시도를 바로잡고, 같은 도우미에서 부분 실패 복구가 끝난 뒤 대기 문서가 열리는지 검증한다.

### Phase 2 — Stability

- ISSUE-002의 백업 갱신과 레지스트리 쓰기 순서를 검증한다. ISSUE-003의 직접 지정 경로 실패 정책을 GUI와 투명 실행에서 통일한다.
- 내보내기 강제 종료 후 작업 파일 회수와 릴리스 매니페스트의 버전 검사에 회귀 검증을 추가한다.

### Phase 3 — Structural

- 업데이트 파일 트랜잭션부터 도우미 재실행까지 한 작업으로 테스트할 수 있도록, 작업 상태와 실패를 주입할 수 있는 경계를 만든다.
- 파일 연결과 설치 경로의 상태를 임시 설정·레지스트리로 주입해 WPF 동작과 코어 결과가 일치하는지 검증한다. 실제 한글과 탐색기가 필요한 항목은 버전·플랫폼별 검증 기록에 남긴다.

## 8. Test Recommendations

| 유형 | 입력·조건 | 기대 결과 |
| --- | --- | --- |
| Unit | 이전 버전·동일 버전·새 버전의 게시 후보, 수동 경로가 없거나 무효인 경우의 탐지 후보 | 이전 버전 게시 차단, 동일 버전 갱신 정책 적용, 새 버전 게시 허용. 무효 수동 경로에는 GUI와 투명 실행이 같은 차단 결과를 받음 |
| Integration / Regression | EXE를 배치한 상태의 갱신 저널, 설정 파일 잠금으로 첫 복구 실패, 잠금 해제 후 동일 도우미 재시도 | 기존 해시 복원, 복구 저널 종료, 새로 추가된 파일만 제거, 요청한 문서 인수 유지(ISSUE-001) |
| Integration / Regression | 임시 HKCU의 같은 ProgId에서 한글 경로와 추가 인수를 변경하고 재연동 후 OFF | 직전 명령 복원, 별개 ProgId와 이후 바뀐 기본 앱 보존(ISSUE-002) |
| End-to-End | 직접 지정 A가 사라지고 자동 탐지 B가 남은 환경에서 GUI·바로가기 시작, 이어 B를 명시적으로 선택 | 동의 전 양쪽 중단, 선택 후 같은 B를 시작하고 일관된 저장 유지 상태를 표시(ISSUE-003) |
| End-to-End | 지원 한글에서 새 문서와 기존 HWP를 Ctrl+S로 저장하고 명시적으로 HWPX도 저장. 별도 HWPX를 HWP로 내보냄 | HWP5·HWPX 각각 기대한 구조, ReJIT 요청·적용 구분, 내보낸 본문·표·이미지·각주 재열기 확인과 원본 해시 유지 |
| Concurrency | 동일 설치에서 업데이트 복구·GUI 시작·`--open`을 동시에 요청. 내보내기 동안 기존 출력 또는 동일 경로의 새 파일 생성 | 복구 완료 전 한글 시작 차단, 완료 뒤 재시도 가능, 기존 출력 해시 유지, 게시 후 부분 파일 없음 |
| Platform-specific | Windows x64 및 ARM64 에뮬레이션, 공백·한글 경로, 쓰기 제한 설치 경로와 다중 한글 설치 | WPF 및 x86 콜백 프로브 정상, 인수 경계 보존, 쓰기 제한에서는 수동 업데이트 안내, 설치·파일 연결·COM 사용 버전 판별 가능 |
| Error resilience | 테스트 전송에서 응답 중단·취소·변조 ZIP, 테스트 내보내기에서 승인 대기 중 취소 및 부모 종료 | 오류와 취소 구분, 변조 패키지 미설치, 입력·기존 출력 해시 유지, 미완료 임시 파일은 다음 실행에서 정리 |

## 9. Final Assessment

| 항목 | 평가 | 근거 |
| --- | --- | --- |
| Functional Correctness | Needs Work | 자동 판정과 공용 코어의 주요 회귀 테스트는 통과했다. 재연동 해제 및 직접 지정 경로에 사용자 흐름 차이가 있다. |
| Runtime Stability | Needs Work | 프로세스·설치 잠금과 전송 제한 시간은 있으나 부분 롤백 이후 같은 도우미에서 복구가 막힌다. |
| Data Integrity | Needs Work | 내보내기 결과의 비덮어쓰기와 업데이트 백업은 확인했다. 설치 파일과 HKCU 연결 상태가 일부 분기에서 기대와 어긋난다. |
| Error Resilience | Needs Work | 취소·오류 처리와 백업이 마련돼 있지만 복구 재시도와 강제 종료 후 임시 파일 정리에 빈틈이 있다. |
| Cross-platform Robustness | Acceptable | 지원 범위는 Windows다. 이번 ARM64 환경의 WPF·x86 프로브는 통과했다. 물리 x64와 실제 탐색기·COM 동작은 별도 검증이 필요하다. |
| Test Confidence | Acceptable | 자체 테스트 213개, 격리된 결함 재현 두 건, WPF 시작 및 x86 DLL 검사를 완료했다. 실제 한글의 저장·내보내기와 배포 업데이트는 이번 실행에 포함하지 않았다. |

**실제로 먼저 수정할 문제 3개**

1. ISSUE-001 — 부분 롤백 후 동일한 도우미에서 복구를 끝낼 수 있게 한다.
2. ISSUE-002 — 자동 재연동 후 해제할 때 가장 최근의 한글 열기 명령을 복원한다.
3. ISSUE-003 — 직접 지정한 한글이 사라졌을 때 GUI와 바로가기의 실행 조건을 맞춘다.
