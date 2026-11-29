# Project Audit

**감사일** 2026년 11월 29일

**대상** `main`의 기준 커밋 `e91c38c`와 감사 시작 시 존재하던 v1.4.0 작업 트리 변경분

**판정 기준** Confirmed는 호출 경로와 보호 장치를 확인했거나 시험으로 입증한 경우다. 코드로 확인한 항목에는 실제 장애나 공격을 재현했는지 별도로 명시했다.

## 1. Executive Summary

**전체 위험도는 High다.** 지원 빌드의 기본 흐름과 로컬 회귀 테스트는 안정적으로 통과했다. 높은 위험은 업데이트 도중 신뢰와 복구 상태가 끊기는 경계, 그리고 여러 프로세스가 같은 파일 연결이나 한글 상태를 다루는 경계에 집중된다.

| 우선순위 | 가장 중요한 문제 |
|---|---|
| 1 | 업데이트 헬퍼가 적용 직전에 서명과 적용 대상 파일을 다시 검증하지 않는다. |
| 2 | 업데이트 작업이 겹치거나 중간에 종료되면 작업 폴더와 설치 파일을 일관되게 복구할 수 없다. |
| 3 | 업데이트 실패 후 정리가 이번 실행이 만들지 않은 일치 파일까지 삭제한다. |
| 4 | 문서 더블클릭에서 프로파일러가 로드됐거나 상태를 읽지 못한 한글에 저장 모드가 확인된 것처럼 문서를 넘길 수 있다. |
| 5 | 파일 연결 해제 시 런처가 처음 만든 확장자 매핑을 이후 다른 프로그램으로 바꾼 경우에도 삭제할 수 있다. |

설치 폴더에 함께 보관한 파일은 실패 후 정리 범위에 이름이 걸리면 유실 가능성이 있다. 일반 문서 파일을 일괄 수정하는 경로는 확인되지 않았다. HWPX 내보내기는 원본을 수정하지 않고 같은 이름의 출력도 덮어쓰지 않는다. 우선 수정할 영역은 업데이트 검증과 적용을 잇는 경계, 작업별 복구 기록과 정리 범위다.

## 2. Project Understanding

HwpLegacySave는 Windows에 설치된 한글에서 지원 빌드의 HWPX 자동 전환을 제어하고, 별도 기능으로 저장된 HWPX를 HWP 5로 내보내는 비공식 런처다. 저장 유지용 프로파일러는 자식 한글 프로세스의 CLR에 로드되고, 검증된 대상의 IL을 메모리에서 교체한다. 내보내기는 Windows에 별도로 등록된 한글 오토메이션 서버를 사용한다.

- **GUI**는 `App.xaml.cs::App_Startup`와 `MainWindow.xaml.cs`에서 시작한다. 일반 시작은 WPF 창으로, `--open`은 바로가기와 탐색기 연동으로, `--apply-update`와 `--smoke`는 업데이트에 연결된다.
- **CLI**는 `launcher/Program.cs::LauncherCli.Run`에서 설치 목록, 계획, 실행, 바이너리 구조 확인, 내보내기 및 릴리스 서명 작업을 분기한다.
- **핵심 모듈**에는 설치 탐지를 맡는 `HwpInstallations`, PE·CLR 판정을 맡는 `HwpBuildInspector`, 실행과 프로파일러 환경을 구성하는 `SaveHookLauncher`, 프로세스와 로그를 읽는 `HangulProcesses`·`RejitLog`, 파일 연결을 맡는 `WindowsIntegration`, 변환 및 형식 검사를 맡는 `HwpxExport`·`SavedFileInspector`, 업데이트를 맡는 `UpdateInstaller`·`UpdateManifestVerifier`가 있다.
- **저장 방식**은 `%LOCALAPPDATA%\HwpSaveHook`의 설정·캐시·로그·업데이트 작업 파일, 바탕화면 `.lnk`, `HKCU\Software\Classes`의 열기 명령이다. 내보내기 출력은 사용자가 선택한 폴더에 생성된다. 저장소 자체에는 DB, 스키마, 마이그레이션, SQL 또는 서버 측 트랜잭션이 없다.
- **외부 의존성**은 Windows 레지스트리와 Shell Link, 한글 및 CLR 프로파일러 API, 한글 COM 오토메이션, OLE Structured Storage, GitHub의 매니페스트·릴리스 파일이다. GUI는 WPF x64/.NET Framework 4.8, CLI·코어 테스트는 .NET 10 Windows, DLL은 MSVC x86이다. Python 검사 도구는 별도이며 CFB 세부 검사에 선택적 `olefile`을 사용한다. 릴리스 서명의 개인키는 Actions Secret에서 공급된다.

| 사용자 흐름 | 입력에서 결과까지 |
|---|---|
| 탐지·직접 지정 | `Scan` / `SelectPath` → 레지스트리·프로세스·바로가기·폴더 후보 또는 명시 입력 → `ResolveInput` / `ChoosePreferred` → 실행 파일 판정 → 수동 설정 또는 자동 캐시 → 선택 경로와 상태 표시 |
| GUI·CLI 실행 | `Start` / `LauncherCli.Run` → `CreatePlan` → SHA-256 카탈로그 또는 실험용 CLR·시그니처·IL 판정 → 세션 뮤텍스와 중복 검사 → 자식 프로세스 전용 환경 → DLL의 MVID·토큰 또는 시그니처 재검사 → PID·토큰별 ReJIT 결과 |
| 탐색기·바로가기 | HKCU 열기 명령 또는 `.lnk` → `App_Startup` → 파일 연결 복구 및 경로 설정 조회 → 현재 실행 상태 판정 → 뮤텍스 안에서 다른 설치본 재확인 → 한글에 전달 → 래퍼 종료 |
| 파일 연결 설정 | GUI 토글 또는 자동 복구 → `EnableFileAssociation` / `DisableFileAssociation` → ProgID별 이전 값 기록 또는 조회 → HKCU 변경 → Shell 통지 |
| HWPX 내보내기 | GUI·CLI → `ExportAsync` → HWPX ZIP 구조·대상 검사 → 뮤텍스와 STA COM 열기 → HWP 데이터 디코딩 → 같은 폴더 임시 파일에서 HWP 5 검사 → 덮어쓰지 않는 이동 또는 오류 표시 |
| 업데이트 | GUI 확인 → HTTPS 매니페스트의 ECDSA·버전·만료 판정 → ZIP 크기·SHA-256과 추출 검증 → 헬퍼 실행 및 GUI 종료 → 파일별 백업·교체·스모크 → 롤백 또는 결과 기록·재실행 |

## 3. Audit Coverage & Limitations

- **문서와 규칙**은 `README.md`, `docs/BUILD.md`, `docs/VERSION-COMPATIBILITY.md`, 이전 감사 및 검증 기록, 프로젝트 설정, `Build-Local.ps1`, `.github/workflows/release.yml`, `updates/README.md`를 확인했다. 저장소의 루트와 추적 파일에 `CLAUDE.md`, `AGENTS.md`는 없었다. 대화에서 제공된 CodeGraph 우선·main 유지 규칙을 적용했다.
- **CodeGraph 관계**는 `App_Startup → ApplyUpdate → Apply → ReplaceFiles → Rollback`, `RepairFileAssociation → EnableFileAssociation → WriteAssociationBackup → WriteSettingAtomic`, `RunTransparentAsync → ResolveLaunchPath → FindPreferred → ResolveInput`, `PublishHwp → SavedFileInspector.Inspect → InspectCompoundFile`, GUI·CLI의 `RejitLog.ReadStatus` 호출을 우선 조사했다. 잘린 파일 구간, 스크립트·CI, 테스트의 실제 격리 경로는 직접 확인했다. COM 동적 호출 및 CLR 콜백은 CodeGraph만으로 런타임 동작을 보장할 수 없어 호출 코드와 확인 로그를 구분했다.
- **이번 감사에서 실행한 시험**은 이미 빌드된 v1.4.0 DLL로 자가 테스트를 `--no-build -- --cli` 경로에서 실행한 것이다. **163/163 통과, 실패 0, 건너뜀 0**이었다. 테스트의 파일과 레지스트리 쓰기는 임시 위치 및 `HKCU\Software\HwpSaveHookTest-<GUID>`로 격리됐다.
- **이번 감사에서 실행한 추가 확인**은 CLI `list`, 설치 폴더를 입력한 `inspect --hwp`, 배포 GUI의 `--smoke`다. Windows 빌드 26300 ARM64 호스트에서 x64 패키지를 실행했다. CLI는 실제 한글 2022 교육기관용 `12.0.0.4645` x86 한 개와 32비트 COM 등록 경로, 검증 해시 일치, 토큰 `0x06000244`를 확인했다. `--smoke`는 종료 코드 0이었다. 이 모드는 창을 띄우거나 한글과 COM을 기동하지 않는다.
- **미실행 범위**는 실제 문서 편집·내보내기 재시험, 사용자 탐색기 연결 변경, 실제 업데이트·서명 키·릴리스 배포, 의도적인 강제 종료, 실제 사용자 파일 삭제다. 2022 ON/OFF 저장과 한글 본문·굵은 서식 내보내기는 [기존 실기 기록](docs/VERSION-COMPATIBILITY.md)에 있는 증거다. 2018·2020·2024는 설치 구조 테스트만 있고 실설치 검증과 제보된 2024 오류 재현은 남아 있다.
- **반증되어 제외한 이전 지적**으로는 손상된 PE 파서의 지정 예외, 이름만 같은 프로세스의 차단, 후속 업데이트가 기존 수동 복원 백업을 지우는 경로가 있다. 현재 방어 분기와 통과한 회귀 테스트를 확인했다. 보안 경계 결함은 소스 흐름으로 확인했으며, 신뢰 경계 우회 실행은 수행하지 않았다.

## 4. High-Risk Issues

### [ISSUE-001] 업데이트 적용 단계에서 서명과 적용 파일의 연결이 끊긴다

- **위치** [App.ApplyUpdate](private/save-hook/gui/App.xaml.cs#L46), [UpdateInstaller.Stage](private/save-hook/core/UpdateInstaller.cs#L73), [LaunchHelper](private/save-hook/core/UpdateInstaller.cs#L165), [Apply](private/save-hook/core/UpdateInstaller.cs#L192), [ReplaceFiles](private/save-hook/core/UpdateInstaller.cs#L236)
- **우선순위** High
- **신뢰도** Confirmed · 소스 흐름 확인
- **문제** 다운로드 단계는 매니페스트와 ZIP을 검증한다. 헬퍼에는 풀린 폴더와 설치 경로가 전달되고, 적용 단계에서는 해당 폴더의 파일을 다시 검증하지 않고 열거해 교체한다.
- **발생 조건** 검증된 ZIP과 헬퍼가 읽는 파일 집합이 달라지거나, 적용 진입점에서 이전 검증과 연결이 없는 작업을 받는 경우다.
- **영향** 동일 사용자 권한으로 쓰기 가능한 설치에서 교체된 내용이 스모크 검사나 재실행으로 이어질 수 있다. OS 권한 상승이나 원격에서 직접 이 경로에 도달한다는 증거는 없다.
- **근거** `Stage`의 해시 검증 결과나 서명된 매니페스트를 `Apply`가 전달받아 검증하지 않는다. `ReadPayloadVersion`은 실행 파일의 버전 표시만 읽고 `RunSmoke`는 교체 후에 실행한다.
- **반증 확인** HTTPS, ECDSA, ZIP 크기·해시, 추출 경로와 필수 파일 검사는 정상 다운로드를 보호한다. 사용자 승인, 부모 종료 대기, 한글 실행 검사, PE 스모크는 적용 시점의 파일 무결성을 보장하지 않는다.
- **호출/영향 범위** `MainWindow.InstallUpdate → Stage / LaunchHelper → App_Startup → ApplyUpdate → Apply → ReplaceFiles → RunSmoke`. 영향을 받는 것은 사용자 설치의 실행 파일, DLL, 구성 파일과 이후 재실행이다.
- **권장 수정 방향** 헬퍼가 서명된 매니페스트와 ZIP을 인계받아 적용 직전에 독립 검증하고, 검증된 파일 집합만 교체하도록 한다. 정상 업데이트의 설치 폴더와 작업 식별자도 검증 경계에 포함한다.
- **필요한 회귀 테스트** 검증 없이 들어온 작업, 검증 후 내용이 달라진 작업, 설치 대상이 다른 작업은 설치 파일의 해시와 내용이 모두 유지돼야 한다. 정상 서명 작업만 스모크에 도달해야 한다.

### [ISSUE-002] 업데이트 중복 실행과 중단을 복구할 작업 수명주기가 없다

- **위치** [UpdateInstaller.Stage](private/save-hook/core/UpdateInstaller.cs#L73), [CleanupStaging](private/save-hook/core/UpdateInstaller.cs#L384), [ReplaceFiles](private/save-hook/core/UpdateInstaller.cs#L236), [WriteResult / ConsumeResult](private/save-hook/core/UpdateInstaller.cs#L355)
- **우선순위** High
- **신뢰도** Confirmed · 소스 흐름 확인, 경쟁·강제 종료 실험 미실행
- **문제** 공유 스테이징에서 현재 작업이 쓰는 폴더와 이전 작업의 폴더를 구분하지 않는다. 설치 교체는 파일별 두 번의 이동으로 진행하고, 복원 목록은 헬퍼 프로세스 메모리에만 있다.
- **발생 조건** 두 런처에서 업데이트를 시작하거나, 기존 파일을 백업으로 이동한 뒤 새 파일을 놓기 전후에 헬퍼가 강제 종료되거나 시스템이 중단되는 경우다.
- **영향** 다운로드·교체가 실패하거나 구·신 파일이 섞인 설치가 남을 수 있다. 실행 파일 이동 사이에 종료되면 해당 설치에서 런처를 열 수 없다. 동일 사용자의 다른 설치본이 수행한 업데이트 결과도 공유 결과 파일로 혼재할 수 있다.
- **근거** `Stage`는 시작할 때 `CleanupStaging`으로 이름 접두사가 일치하는 폴더를 검사한다. 나이, 소유 작업, 실행 여부를 확인하지 않는다. `replaced`는 메모리 목록이고, 시작 시 이를 복원하는 경로가 없다.
- **반증 확인** GUI의 `_busy`는 해당 창만 제어한다. ZIP을 쓰는 동안의 공유 잠금이나 실행 중인 헬퍼 EXE 잠금은 추출된 별도 폴더 전체를 보호하지 않는다. 부모 PID·한글 검사와 GitHub Actions의 동시성 설정은 로컬 다중 업데이트를 직렬화하지 않는다. 예외를 포착하면 롤백하지만 프로세스가 중단되면 catch가 실행되지 않는다.
- **호출/영향 범위** `InstallUpdate → Stage → CleanupStaging`과 `ApplyUpdate → Apply → ReplaceFiles → Rollback`. 같은 사용자 아래 여러 포터블 설치본도 스테이징과 결과 위치를 공유한다.
- **권장 수정 방향** 설치 대상별 배타적 적용과 공유 스테이징의 작업별 소유권을 둔다. 파일 이동 전에 디스크에 복구 정보를 기록하고 다음 실행에서 복구한다. 종료됐음을 확인한 작업만 정리한다.
- **필요한 회귀 테스트** 첫 작업이 추출을 완료한 시점에 두 번째 작업을 시작해 첫 payload가 보존되는지 확인한다. 격리 설치에서 파일 교체의 각 단계마다 헬퍼를 중단한 뒤 재시작하여 일관된 구버전 또는 신버전으로 회복하는지 확인한다.

### [ISSUE-003] 업데이트 롤백 정리가 설치 폴더의 다른 파일을 지울 수 있다

- **위치** [UpdateInstaller.ReplaceFiles의 오류 처리](private/save-hook/core/UpdateInstaller.cs#L274)
- **우선순위** High
- **신뢰도** Confirmed · 소스 흐름 확인, 실제 삭제 실험 미실행
- **문제** 롤백 후 설치 트리를 재귀적으로 열거해 `*.update-*`와 일치하는 파일을 삭제한다. 이번 작업이 실제 생성한 임시 파일과 기존 파일을 구분하지 않는다.
- **발생 조건** 포터블 설치 폴더 또는 그 하위 폴더에 이름이 패턴에 해당하는 파일이 있으며 업데이트 교체나 스모크가 실패하는 경우다.
- **영향** 설치와 무관한 사용자 파일이나 다른 작업의 임시 파일이 삭제될 수 있다. 롤백 목록에는 이러한 파일의 백업이 없어 자동으로 되돌릴 수 없다.
- **근거** `replaced`는 교체된 대상과 백업 경로만 추적한다. 정리 분기는 그 목록과 무관하게 `Directory.GetFiles(target, "*.update-*", SearchOption.AllDirectories)`의 결과를 삭제한다. 이 열거 자체가 실패하면 원래 롤백 결과를 보고하는 코드에도 도달하지 못할 수 있다.
- **반증 확인** 같은 볼륨에 복사한 뒤 이동하는 방식과 GUID 임시 이름은 이번 작업의 임시 파일 이름을 구분한다. 삭제 분기가 그 구분을 사용하지 않으므로 보호 효과가 없다. 이전 실패의 `.update-backup-*` 디렉터리를 남겨두는 방어도 이 파일 패턴에 대한 보호가 아니다.
- **호출/영향 범위** `Apply → ReplaceFiles → Rollback → 실패 후 정리`. 삭제 범위는 업데이트 패키지의 파일 목록이 아니라 실제 설치 트리다.
- **권장 수정 방향** 이번 실행에서 생성한 임시 파일의 정확한 경로만 기록하고 정리한다. 정리 오류는 원래 업데이트 오류 및 복원 결과와 별도로 기록한다.
- **필요한 회귀 테스트** 임시 설치 폴더에 업데이트 전부터 존재하는 이름 일치 표식 파일과 무관한 하위 폴더를 둔다. 스모크를 실패시켜 기존 파일과 표식은 바이트 단위로 유지되고 이번 작업의 임시 파일만 사라지는지 확인한다.

### [ISSUE-004] 탐색기 실행에서 저장 모드 적용을 충분히 확인하지 않는다

- **위치** [HangulProcesses.GetState](private/save-hook/core/HangulProcesses.cs#L69), [App.RunTransparentAsync](private/save-hook/gui/App.xaml.cs#L111), [SaveHookLauncher.LaunchTransparent](private/save-hook/core/SaveHookLauncher.cs#L338), [RejitLog.ReadStatus](private/save-hook/core/RejitStatus.cs#L63)
- **우선순위** High
- **신뢰도** Confirmed · 판정 경로 확인, 권한 제한·ReJIT 실패 실기 재현 미실행
- **문제** 기존 한글에 DLL이 보이면 `AllHooked`가 된다. DLL이 있어도 ReJIT 요청 또는 IL 적용·컴파일이 실패할 수 있다. 모듈 조회가 불가능한 `Unknown`도 투명 실행에서는 경고 조건에 포함되지 않는다. 새 프로세스에 대해서도 전달 직후 결과를 관찰하지 않는다.
- **발생 조건** 같은 경로의 한글이 이미 실행 중이고 프로파일러가 로드된 뒤 작업에 실패했거나, 권한·일시 오류로 모듈 목록을 읽을 수 없는 경우다.
- **영향** 사용자가 저장 모드가 켜졌다고 기대하고 문서를 편집했는데 원래 한글 저장 동작에 따라 HWPX가 될 수 있다. 문서 본문이 사라진다는 증거는 없다.
- **근거** 네이티브 프로파일러에는 요청·컴파일 실패를 따로 기록하는 분기가 있다. GUI 및 CLI 실행은 로그 상태를 읽지만 `--open`은 `SomeUnhooked`에만 경고하고 반환된 프로세스를 바로 해제한다.
- **반증 확인** 실행 계획의 SHA-256·구조 검사, 프로파일러의 런타임 대상 확인, 뮤텍스 안의 다른 설치본 재검사는 잘못된 대상 적용을 줄인다. 같은 설치본의 실패 여부나 권한상 조회 불능을 해결하지 않는다. `request-accepted`를 최종 성공과 구분하는 기존 로그 판정은 이 경로에 연결되지 않는다.
- **호출/영향 범위** `.lnk` / 탐색기 → `App.RunTransparentAsync → GetStateForPath → HasModule`, 이후 `LaunchTransparentCore → Process.Start`. GUI 직접 실행 및 CLI의 로그 보고가 대조 경로다.
- **권장 수정 방향** 준비됨, 실제 적용됨, 실패, 확인 불가를 구분한다. 기존 프로세스 판정에 PID·토큰별 증거를 사용하고 확인 불가 또는 실패 상태에 사용자 선택을 제공한다. 첫 저장에서 컴파일되는 정상 흐름을 함께 보존한다.
- **필요한 회귀 테스트** DLL이 있으나 실패 로그가 있는 프로세스, 모듈 조회 불가, 정상 요청 접수, IL 설치·컴파일 완료를 각각 모델링한다. 불확실한 상태가 적용 완료로 표시되지 않고 기존 문서 전달 여부가 정책대로 결정되는지 확인한다.

### [ISSUE-005] 연동 해제가 이후 변경된 확장자 기본값을 제거할 수 있다

- **위치** [WindowsIntegration.EnableFileAssociation](private/save-hook/core/WindowsIntegration.cs#L420), [DisableFileAssociation](private/save-hook/core/WindowsIntegration.cs#L500), [TryDeleteDefaultAndEmptyKey](private/save-hook/core/WindowsIntegration.cs#L628)
- **우선순위** Medium
- **신뢰도** Confirmed · 소스 흐름 확인, 실제 사용자 레지스트리 변경 미실행
- **문제** 런처가 이전에 `.hwp` 기본값을 만들었다는 백업 표시만 보고 해제할 때 현재 확장자 기본값을 삭제한다. 삭제 전에 그 값이 여전히 런처가 만든 ProgID와 같은지 비교하지 않는다.
- **발생 조건** 처음에 `.hwp` 매핑이 없어서 런처가 HKCU 기본값을 만들고, 이후 프로그램·설치 관리자가 채택한 다른 ProgID로 그 기본값이 바뀌며 오래된 ProgID 열기 명령은 여전히 래퍼인 경우다. 이 조건은 Windows의 보호된 UserChoice 해시 변경과 구별된다.
- **영향** 런처 연동을 해제했을 때 이후 설정한 HKCU 기본 연결을 잃을 수 있다. 다른 시스템 연결로 돌아가거나 기본 앱 재지정이 필요해질 수 있다.
- **근거** `CreatedExtensionMapping`은 불리언이고 삭제 헬퍼에 비교할 이전 ProgID를 넘기지 않는다. 현재 명령이 외부 앱이면 보존하는 분기는 확장자의 기본값이 아니라 해당 ProgID의 열기 명령을 검사한다.
- **반증 확인** ProgID별 백업과 타 앱이 바꾼 열기 명령을 보존하는 처리, 빈 키만 지우는 처리까지 확인했다. 이들 모두 현재 `.hwp` 기본값을 비교하지 않는다. 기존 보존 테스트는 ProgID 열기 명령 변경을 시험한다.
- **호출/영향 범위** GUI 연동 토글 → `DisableFileAssociation → TryDeleteDefaultAndEmptyKey` → 사용자 레지스트리와 이후 탐색기 문서 열기.
- **권장 수정 방향** 생성 당시의 기본값을 복구 기록에 포함하고 현재 값이 일치할 때만 지운다. 연동 활성화·복구·해제에서 공유 기록과 레지스트리 변경을 직렬화한다.
- **필요한 회귀 테스트** 격리된 레지스트리 prefix에서 처음 매핑이 없는 상태로 활성화한 뒤 기본값만 다른 ProgID로 바꾼다. 해제 후 바뀐 매핑이 유지돼야 한다. 매핑이 계속 원래 값이면 정상 제거돼야 한다.

## 5. Potential Functional Gaps

| 판단 | 안정성 또는 기능 범위 | 근거 및 확인 조건 |
|---|---|---|
| Confirmed Gap | 내보내기 취소와 종료 제어 | `HwpxExport.ExportAsync`는 전경 STA 스레드를 시작하고 COM 호출의 취소·시간 제한을 받지 않는다. 창 닫기는 ReJIT 관찰만 취소한다. 승인 대기 또는 COM 응답 중단 시 창을 닫아도 작업 스레드와 실행 뮤텍스가 남을 수 있다. 이번에 실제 COM 중단은 유도하지 않았다. [Thread.IsBackground 문서](https://learn.microsoft.com/en-us/dotnet/api/system.threading.thread.isbackground?view=netframework-4.8) |
| Confirmed Gap | 업데이트 다운로드의 전체 완료 시한 | `Download`는 요청·읽기 시간 제한과 크기 제한을 두지만 GUI는 취소 토큰을 전달하지 않는다. 각 읽기가 시한 안에 조금씩 데이터를 받으면 설치 작업이 오래 잠길 수 있다. 전체 제한·취소 UI 및 네트워크 장애 재현 테스트가 없다. [HttpWebRequest.ReadWriteTimeout 문서](https://learn.microsoft.com/dotnet/api/system.net.httpwebrequest.readwritetimeout) |
| Confirmed Gap | 배포 스모크의 확인 범위 | 헬퍼는 PE 분류와 `--smoke`를 확인하며 이 옵션은 프로파일러 파일 존재만 검사한다. WPF 창의 XAML 로딩, CLR의 x86 DLL 로드, 2024 COM 호출은 이 검사로 보증되지 않는다. |
| Likely Gap | 저장 유지 대상과 변환 엔진 차이의 UI 확인 | GUI에서 고른 `Hwp.exe`와 내보내기에 쓰이는 Windows 등록 COM 서버가 서로 다른 설치본일 수 있다. 문서와 CLI `list`에 근거가 있으나 GUI 내보내기 결과는 사용한 엔진을 표시하지 않는다. 다중 설치에서 어느 버전으로 변환했는지 알 수 있도록 개선할 여지가 있다. |
| 추정 | 2024 제보 원인 및 다른 에디션의 저장 결과 | 공식 빌드와 경로는 확인했다. 해당 2024 바이너리, 제보 단계와 오류 문구가 없어 원인을 내보내기 또는 프로파일러 문제로 단정할 수 없다. 테스트 파일로 경로 탐지를 확인한 결과를 실제 저장 호환성 근거로 사용하지 않는다. |

## 6. Documentation Mismatches

| 문서 | 설명과 실제 구현의 차이 |
|---|---|
| `README.md`의 호환성 FAQ | 2018·2020·2024 등에서 변환 코드 구조가 같다고 읽힌다. 실제 구현은 실행 파일마다 x86 CLR·시그니처·IL 지문을 검사하며, 해당 세 버전의 실설치본은 검증하지 않았다. |
| `README.md`의 더블클릭 연동 | 이미 열린 한글에 문서가 바로 열리고 저장 모드가 적용된다는 설명은 설치본 불일치, 기존 일반 실행, 뮤텍스 대기 실패에서 달라진다. 준비 요청과 적용 확인의 차이도 남는다. |
| `README.md` 및 `docs/BUILD.md`의 업데이트 | 모든 파일을 되돌린다는 표현은 포착한 오류에서 수행하는 최선 노력의 롤백보다 강하다. 프로세스 중단은 catch에 도달하지 않고 복원 중 오류는 코드도 별도로 보고한다. |
| `docs/BUILD.md`의 자동 탐지 | 다른 설치본 개수를 표시한다고 적혀 있지만, 현재 창은 경로 목록과 선택 상태를 표시한다. |
| `CLAUDE.md`, `AGENTS.md` | 저장소에서 비교할 파일을 찾지 못했다. 대화로 주어진 작업 규칙은 별도로 적용했다. |

## 7. Recommended Fix Plan

### Phase 1 — Immediate

1. **ISSUE-001**의 적용 직전 검증을 추가하고 검증된 파일 목록과 설치 대상의 연결을 확인한다.
2. **ISSUE-002**의 다중 작업 격리, 설치 경로별 잠금, 중단 후 복구 기록을 구현한다.
3. **ISSUE-003**의 설치 트리 와일드카드 삭제를 제거하고 이번 작업의 임시 파일만 정리한다.

### Phase 2 — Stability

- **ISSUE-004**의 저장 상태 판정에 기존 프로세스와 새 프로세스의 ReJIT 증거를 연결한다.
- **ISSUE-005**의 확장자 기본값 비교 및 연동 등록·해제·자동 복구 직렬화를 적용한다.
- COM 내보내기 취소와 종료 경계를 마련하고, 업데이트 다운로드에 전체 시한과 작업 단위 취소를 추가한다.

### Phase 3 — Structural

- 스테이징, 설치 교체, 검증 및 복구를 작업 식별자 중심으로 연결하고, 독립적으로 실패를 주입할 수 있도록 경계를 분리한다.
- 릴리스 스모크와 실제 한글 설치본을 쓰는 검증을 분리한다. 빌드·에디션·아키텍처·COM 등록 서버·저장 결과를 같은 검증 기록에 남긴다.
- 문서가 설명하는 성공 조건을 실제 확인 가능한 단계와 일치시킨다.

## 8. Test Recommendations

| 종류 | 입력과 조건 | 기대 결과 |
|---|---|---|
| Unit | HWP 5 헤더가 있으나 `DocInfo`가 비었거나, 중복 엔트리가 있는 HWPX | 형식 확인에서 실패하고 내보내기 검증에서 출력 이름이 생성되지 않는다. 기존 회귀 사례로 유지한다. |
| Unit / Regression | HWPX 원본과 같은 이름의 기존 출력, 또는 변환 도중 다른 프로세스가 먼저 만든 결과 | 원본과 기존 출력 SHA-256이 동일하고 이번 변환의 임시 파일만 정리된다. |
| Integration | 정상 서명 파일과 적용 전에 검증이 끊긴 파일 집합을 각 임시 설치에서 비교 | 검증이 끊긴 쪽은 실행·교체하지 않고 정상 패키지만 적용된다. ISSUE-001 |
| Concurrency / Recovery | 같은 사용자에서 두 런처가 동시에 스테이징하고 한쪽을 파일 이동 직후 중단 | 실행 중 payload를 건드리지 않고 재시작 시 깨끗한 설치로 복구되며 결과가 작업별로 남는다. ISSUE-002 |
| Regression | 기존 파일명이 업데이트 임시 파일 패턴과 일치하는 상태에서 스모크를 실패시키거나 정리 단계에 IO 오류를 주입 | 기존 파일을 보존하고 최초 실패와 롤백 결과가 모두 남는다. ISSUE-003 |
| End-to-End | 실제 교육기관용 2022에서 ON/OFF로 동일한 HWP 복사본을 편집하고, ON에서 기존 HWPX도 편집 | ON은 HWP에 기록되고 로그에 적용 확인이 남는다. OFF는 원래 HWP를 보존하고 별도 HWPX를 생성한다. 기존 HWPX는 HWPX를 유지한다. |
| End-to-End / Regression | `--open`으로 이미 열린 한글에 문서를 전달하며 모듈 발견 후 ReJIT 실패 또는 조회 불가 상태를 주입 | 현재 상태에 맞는 안내가 나와야 하며 실패·조회 불가를 적용 완료로 취급하지 않는다. ISSUE-004 |
| Platform-specific | 임시 HKCU prefix에서 사용자 확장자 값을 다르게 바꾸고 연동을 해제한다. Windows x64 및 ARM64 에뮬레이션에서 각각 확인한다. | 변경한 기본값은 유지되고 런처가 소유한 래퍼만 복구된다. ISSUE-005 |
| Integration | 테스트 HTTPS 스트림이 읽기 시한마다 데이터를 조금씩 보내거나 한글 승인 창이 대기 상태에 머문다. | 전체 시한·취소가 동작하고 결과가 게시되지 않으며 다음 실행과 내보내기가 가능하다. |
| Platform-specific | 2018·2020·2024의 실설치본에서 경로, CLR 유형과 아키텍처, COM 서버, OFF 대조군을 기록한다. | 탐지 결과와 실제 저장 형식을 구분한다. 지원 판정을 통과한 빌드만 복사본으로 ON 저장을 시험하고 정확한 에디션과 빌드를 기록한다. |

## 9. Final Assessment

| 평가 항목 | 등급 | 근거 |
|---|---|---|
| Functional Correctness | Acceptable | 2022 검증 경로와 핵심 로컬 테스트가 통과했다. 투명 실행의 상태 판정과 다른 에디션 실기가 남아 있다. |
| Runtime Stability | Needs Work | 한글 시작 경계의 뮤텍스가 있으나 업데이트 작업 간 생명주기와 COM 종료 제어에 공백이 있다. |
| Data Integrity | High Risk | 내보내기는 원본과 기존 출력 파일을 보존한다. 업데이트 실패 후 정리가 이미 있던 파일을 지울 수 있고 중단 복구가 없다. |
| Error Resilience | Needs Work | 파일·실행·서명 오류 처리와 정상 롤백은 존재한다. 작업 강제 종료, 전체 시한, 공유 상태 복구는 보완이 필요하다. |
| Cross-platform Robustness | Acceptable | Windows 전용 범위에서 평가했다. 이번에 ARM64 호스트의 x64 빌드 검사를 수행했다. 네이티브 x64 Windows의 별도 실기, macOS, Linux는 이번 감사 범위 밖이다. |
| Test Confidence | Acceptable | 163개가 실패·건너뜀 없이 통과했다. 헬퍼 인계 경계, 중단 복구, 다중 설치 실기 및 실제 COM 대기 시험이 부족하다. |

**실제로 먼저 수정할 문제 3개**

1. 업데이트 적용 직전에 서명과 적용 파일을 검증한다.
2. 같은 설치에 대한 업데이트를 직렬화하고 중단에 대비한 복구 상태를 디스크에 남긴다.
3. 롤백 후 정리는 해당 작업이 만든 임시 경로로 제한한다.

## 10. 조치 결과 (v1.4.0)

**조치일** 2026년 11월 29일. 아래 항목은 v1.4.0에 반영했다. `Build-Local.ps1` 전체 빌드(x86 프로파일러 빌드·배포 DLL 프로브 포함)와 자가 테스트 **181/181 통과**로 확인했다.

| 항목 | 조치 | 회귀 테스트 |
|---|---|---|
| ISSUE-001 | 도우미가 작업 폴더의 서명된 매니페스트를 다시 검증하고, 해시를 확인한 같은 ZIP 핸들에서만 추출한다. 작업 폴더·설치 경로·설치된 런처 동일성·ZIP 안 런처 버전을 적용 직전에 대조하고, 교체 전 시작 검사를 수행한다. | `apply trust: *`, `apply: helper resolves only a Stage work folder` |
| ISSUE-002 | 작업별 GUID 폴더와 `lease` 잠금, 설치 폴더별 배타 잠금(`.hwpsavehook-update.lock`)을 둔다. 교체 전 백업과 `journal`을 디스크에 기록하고 `committed`가 없으면 다음 실행에서 복구 도우미가 되돌린다. 7일이 지난 미사용 작업만 정리한다. | `apply recovery: *`, `apply: same installation is serialized…`, `apply: staging cleanup keeps an active job…` |
| ISSUE-003 | 설치 트리 와일드카드 삭제를 제거했다. 복구는 journal에 기록된 경로만 되돌리며, 링크·작업 폴더 경로를 거부한다. 복구 실패는 원래 오류와 함께 `recovery-required`로 보고한다. | `apply: successful update replaces files and keeps unrelated ones`, `apply: failed smoke check rolls back every file`, `apply: stale backups…` |
| ISSUE-004 | `--open`이 `Unknown`·`SomeUnhooked`를 사용자 확인 대상으로 삼고, 새 프로세스의 ReJIT 상태를 PID·시작 시각·토큰으로 최대 12초 확인한다. 실패·미관찰은 적용 완료로 표시하지 않는다. | `transparent: *`, `ReJIT: *` |
| ISSUE-005 | 해제 시 `.hwp` 기본값이 런처가 만든 ProgID와 같을 때만 지운다. 등록·해제·자동 복구는 사용자별 뮤텍스로 직렬화한다. | `assoc: disable preserves a newer extension default`, `assoc: disable removes only the extension default it created` |
| 내보내기 취소·종료 | COM 호출을 별도 도우미 프로세스로 분리하고 2분 시한·취소 시 도우미를 종료한다. 도우미 자체에도 감시 타이머가 있다. 성공 시 사용한 오토메이션 버전을 표시한다. | `export: cancellation…`, `export: deadline…` |
| 다운로드 전체 시한 | 매니페스트 30초·ZIP 2분의 전체 시한과 GUI **[작업 취소]**를 추가했다. | `download: *` |
| 배포 스모크 | `--smoke`가 XAML 초기화와 설정 XML·PE 구조를 확인한다. 로컬·CI 빌드는 배포 x86 DLL을 실제 로드해 프로브한다. CI 스모크에 30초 시한을 둔다. | 빌드 단계 |
| 문서 불일치 | README·BUILD·VERSION-COMPATIBILITY의 호환성, 더블클릭, 업데이트 롤백, 설치본 목록 설명을 구현에 맞췄다. | — |

**남은 범위**: 2018·2020·2024 실설치본의 저장·내보내기 실기, 2024 제보 오류 재현, 실제 강제 종료 주입 실기는 이번 조치에서도 수행하지 않았다.
