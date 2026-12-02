# Project Audit

감사 기준일은 2026-12-02 KST다. 대상은 `main`의 `13f2c70`, 제품 표시 버전 v1.4.4다. 이 보고서는 루트 감사 문서를 현행 코드 기준으로 갱신한다. 이전 감사와 조치 내역은 Git 이력 및 후속 보고서에 있다. [후속 감사](PROJECT_AUDIT_2.md) · [추가 감사 및 조치](PROJECT_AUDIT_3.md)

**후속 조치(2026-12-02 KST).** 아래 평가는 감사 기준 커밋의 상태다. 이후 GUI와 복구 도우미에 공용 코드를 포함하고, 분리 DLL을 쓰는 레거시 상태에서도 EXE를 복원하기 전 새 Core DLL을 제거하지 않도록 수정했다. 직접 지정 경로와 저장 모드를 읽지 못하면 시작을 중단하도록 했으며, 여러 설치가 있고 선택 이력이 없으면 경로 확인을 받는다. 내보내기 입출력을 도우미로 옮기고, 출력 확정 전에 취소하면 뒤늦게 최종 파일이 생기지 않도록 했다. 확정 도중 결과를 잃으면 대상 파일 확인을 안내한다.

Windows x64 전체 빌드, 자체 테스트 250개, x86 프로파일러 로드 검사, WPF 시작 검사와 선택 창의 경로 확정·자동 선택·취소 동작을 확인했다. 실제 한글 저장·COM 변환, 탐색기 연동, UNC 차단, 서명된 패키지 배포는 실기 검증 항목에 남아 있다. [사용 안내](README.md) · [실기 검증](docs/MANUAL-VERIFICATION.md)

## 1. Executive Summary

**전체 위험도는 높음(High)이다.** 현재 소스의 Release CLI 빌드와 자체 테스트 237개, WPF 시작 검사는 통과했다. 정상 배포물은 시작할 수 있었지만, 업데이트 중단 뒤 설치된 EXE에 필요한 Core DLL이 사라지면 같은 EXE를 다시 실행해 복구를 시작하는 경로까지 막힌다.

| 이슈 | 우선순위 / 신뢰도 | 핵심 영향 |
| --- | --- | --- |
| ISSUE-001 | High / Confirmed | Core DLL이 처음 추가되는 업데이트의 롤백 중 런처가 복구를 시작할 수 없는 상태가 남는다. |
| ISSUE-002 | High / Confirmed | 직접 지정한 한글 경로 설정을 읽지 못하면 다른 설치본으로 조용히 전환된다. |
| ISSUE-003 | Medium / Confirmed | 내보내기 전후의 동기 파일 I/O가 멈추면 취소와 정상적인 창 닫기가 함께 지연된다. |

격리 재현에서 설치 파일 집합의 무결성 문제가 확인됐다. 실제 사용자 문서의 손상이나 유실은 관찰하지 않았다. 잘못된 설치본으로 문서를 열 경우 사용자가 기대한 저장 형식이 유지되지 않을 수 있다. 내보내기는 원본을 쓰지 않으며, 검증한 임시 출력을 덮어쓰기 없는 이동으로 게시한다.

우선 복구 진입점이 교체 중인 파일에 의존하지 않도록 해야 한다. 다음으로 직접 지정 경로를 읽지 못할 때 시작을 중단하고, 내보내기의 취소 경계를 파일 검사부터 게시까지 확장한다.

## 2. Project Understanding

HwpLegacySave는 Windows에서 한글의 기존 HWP 저장 동작을 유지하는 런처다. 검증 목록의 한글 2022 교육기관용 x86 `12.0.0.4645`와, 사용자가 허용한 구조 호환 빌드에 x86 CLR 프로파일러를 적용한다. HWPX를 HWP로 내보낼 때는 설치된 한글의 COM 오토메이션을 별도 STA 도우미에서 사용한다. [README](README.md) · [빌드 및 CLI](docs/BUILD.md)

| 진입점 | 입력부터 결과까지 |
| --- | --- |
| WPF 시작과 한글 실행 | `App_Startup → MainWindow.Scan / Start` → 직접 지정 경로 또는 Windows 설치 탐지 → PE·해시·메타데이터 검사 및 실행 계획 → 설치 잠금과 세션 뮤텍스 → `Process.Start` → CLR 환경으로 x86 프로파일러 로드 → `ModuleLoadFinished / RequestOnWorker`, ReJIT 콜백 → 한글이 문서를 저장하고 런처가 PID·토큰 기준 로그 상태를 표시 |
| 바탕화면과 탐색기 | `.lnk / HKCU ProgId → HwpSaveHook.exe --open → RunTransparentAsync → ResolveLaunchPath` → 지정 경로·캐시·탐지 결과 확인 → 기존 한글의 설치와 적용 상태 확인·사용자 확인 → `LaunchTransparent`가 잠금 안에서 재확인 → 문서 인수 전달 및 시작 상태 보고 |
| CLI | `launcher/Program.cs → LauncherCli.Run` → 인수·경로 검증 → 공용 코어의 진단·계획·실행 또는 내보내기 → JSON·표준 오류·종료 코드. 업데이트 서명·검증 명령은 릴리스 워크플로에서도 사용 |
| HWPX 내보내기와 형식 검사 | `Export_Click / export-hwp → ExportAsync → Export` → HWPX 구조, 출력 확장자와 충돌 확인 → `RunWorker → ReadHwpData`와 COM의 열기·변환·종료 → 임시 응답 및 HWP 데이터 → `PublishHwp`의 구조 확인과 같은 폴더 내 이동 → 성공·실패·종료 경고. 독립 형식 검사는 `Verify_Click → SavedFileInspector` |
| 파일 연결 | 토글 또는 시작 시 자동 복구 → `WindowsIntegration` → 사용자별 뮤텍스와 이전 명령 백업 → HKCU ProgId 열기 명령 기록 및 셸 알림 → 해제 시 현재 값의 소유권을 확인하고 이전 연결을 복원 |
| 업데이트 | `CheckForUpdate / InstallUpdate → UpdateInstaller.Check / Stage / LaunchHelper` → HTTPS 매니페스트·서명·만료·버전·ZIP 검증 → 복사한 도우미가 부모 종료·설치 잠금 확인 → `Apply → Replace`의 백업·저널·교체·시작 검사 → 결과 기록·재시작. 중단 복구는 `App_Startup → LaunchRecoveryHelper → RecoverAfterParentExit → Recover` |

공용 코어는 `Discovery`, `Inspection`, `Execution`, `Platform`, `Update`에 있다. WPF는 .NET Framework 4.8 x64와 별도 `HwpSaveHook.Core.dll`을 사용한다. CLI·자체 테스트는 .NET 10 Windows를 대상으로 하며, 프로파일러는 MSVC로 별도 빌드한다. 외부 런타임 경계는 Windows 레지스트리·셸·COM·CLR, 설치된 한글, GitHub 업데이트 매니페스트와 ZIP이다. 릴리스 서명 키는 GitHub Actions Secret에서 제공하며 클라이언트에는 검증용 공개키가 들어 있다. [소스 안내](private/save-hook/README.md) · [빌드 스크립트](Build-Local.ps1) · [업데이트 명세](updates/README.md)

사용자 모드, 직접 지정 및 탐지 경로, 연동 백업, 로그, 작업·결과 파일은 `%LOCALAPPDATA%\HwpSaveHook`에 저장한다. 연동은 HKCU, 설치 변경은 설치 폴더의 배타 잠금과 백업·저널을 사용한다. DB, 스키마 마이그레이션, SQL 경로는 적용 대상이 없다.

## 3. Audit Coverage & Limitations

- 루트 README, 소스 README, 빌드·호환성·설계·수동 검증 문서, 프로젝트 설정·빌드 스크립트와 두 업데이트 워크플로를 확인했다. 루트와 Git 추적 파일에 `CLAUDE.md` 및 `AGENTS.md`가 없어 이 대화로 전달된 저장소 지침을 적용했다. [빌드](docs/BUILD.md) · [호환성](docs/VERSION-COMPATIBILITY.md) · [설계](docs/superpowers/specs/2026-11-26-hwp-save-hook-design.md) · [수동 검증](docs/MANUAL-VERIFICATION.md) · [릴리스](.github/workflows/release.yml) · [갱신](.github/workflows/renew-manifest.yml)
- CodeGraph MCP `codegraph_explore`를 먼저 사용했다. WPF·CLI의 코어 호출자, `ResolveLaunchPath → ReadSelectedPathRaw → ReadPathFile`, `Export_Click → ExportAsync → Export → PublishHwp`, `App_Startup → LaunchRecoveryHelper → CopyHelperRuntimeFiles`, 업데이트 `Replace / Recover`의 호출자, ProgId 복구·설정 쓰기, ReJIT 관찰 경계를 확인했다. 출력에서 생략된 분기와 XAML 연결, CLR·COM 및 프로세스 간 경계, YAML은 직접 확인했다. 정적 그래프로 COM 내부 동작과 실제 프로세스 간 순서까지 확인할 수는 없다.
- Windows x64에서 기존 .NET SDK 10.0.404와 복원 자산으로 `dotnet build private/save-hook/launcher -c Release -r win-x64 --no-restore`를 실행했다. 경고·오류 0개였다. Release 자체 테스트에 새 CLI를 넘겨 **237/237 통과**를 확인했다. 범위는 경로·인수, 시작 경합·ReJIT 상태, 격리 레지스트리, 서명·ZIP·저널, 다운로드 대역, 내보내기 게시·작업 취소를 포함한다. 설치된 한글의 MVID·토큰·IL 지문 검사도 통과했다. [자체 테스트](private/save-hook/launcher.tests/Program.cs)
- WPF를 임시 경로에 Release 게시하고 기존 배포용 x86 DLL과 함께 `--smoke`를 실행해 종료 코드 0을 확인했다. 별도 임시 디렉터리에서 Core DLL 의존성 오류, 합성 저널의 롤백 중 파일 상태, 직접 지정 설정의 공유 위반을 재현했다. 세부 입력과 기대 결과는 각 이슈에 기록했다.
- 실제 한글 GUI의 Ctrl+S·다른 이름으로 저장, 탐색기 실제 파일 연결, 실제 COM 내보내기, 느린 UNC·이동식 저장장치, 실제 GitHub 다운로드·서명 게시, 배포 업그레이드 전체와 실제 전원 중단은 실행하지 않았다. 네이티브 DLL은 이번 감사에서 다시 빌드하거나 CLR에 로드하지 않았다. 테스트용 작업은 임시 파일과 기존 자체 테스트가 사용하는 격리 경로를 사용했다. Linux/macOS는 WPF·HKCU·한글 COM·CLR 프로파일러가 필요한 제품 런타임의 지원 범위 밖이다.

## 4. High-Risk Issues

아래 위치는 별도 표기가 없으면 `private/save-hook/` 기준이다.

### [ISSUE-001] 롤백 중 Core DLL을 먼저 잃으면 자동 복구를 다시 시작할 수 없다

- **위치** `core/Update/UpdateTransaction.cs`의 `Replace / Recover`, `core/Update/UpdateInstaller.cs`의 `LaunchRecoveryHelper`, `gui/App.xaml.cs`의 `App_Startup`.
- **우선순위** High
- **신뢰도** Confirmed
- **문제** 교체와 롤백 모두 EXE를 마지막에 처리한다. 이전 버전에 Core DLL이 없으면 롤백은 새 DLL부터 삭제한다. 이후 EXE 복원이 실패하거나 작업이 중단되면 새 EXE는 남은 DLL을 로드하지 못한다. 시작 코드가 저널을 확인하거나 복구 도우미를 띄우기 전에 실패한다.
- **발생 조건** 코어를 EXE에 포함한 이전 설치에서 분리 DLL을 사용하는 빌드로 교체한 뒤 롤백한다. DLL 제거 직후 실행 파일이 다른 핸들에 잠겨 있거나 중단이 발생한다. 감사 대상 소스는 DLL 분리 이후이며, 로컬 v1.4.4 릴리스 빌드 커밋 `9c781af`의 GUI 프로젝트는 소스를 EXE에 포함했다. GitHub의 실배포 ZIP은 확인하지 않았다.
- **영향** 일반 실행·바로가기·탐색기 연동으로 런처를 다시 시작해도 복구에 진입할 수 없다. 설치를 수동으로 복원하거나 별도 복구 진입점이 필요하다. 영향 대상은 설치 파일과 문서 열기 진입점이다.
- **근거** 임시 설치에 실제 현행 EXE·Core DLL과 이전 EXE 백업을 나타내는 합성 저널을 배치했다. 설치 잠금을 획득하고 EXE 파일의 삭제 공유를 막은 채 실제 `Recover`를 호출했더니 DLL이 삭제되고 EXE가 남았으며 미완료 저널도 유지됐다. 별도 임시 배포 폴더의 현행 EXE는 전체 구성에서 `--smoke` 0, Core DLL 누락 상태에서 `App_Startup` 진입 중 `FileNotFoundException`으로 비정상 종료했다.
- **반증 확인** 설치 잠금과 세션 뮤텍스는 협력하는 런처의 변경을 직렬화한다. 백업과 저널은 복구 데이터를 남긴다. 교체 전·후 시작 검사와 도우미 DLL 복사는 정상 구성에서 유효하지만, 중간 상태에서 설치된 EXE의 초기 로드를 보장하지 않는다. 기존 롤백 테스트의 대체 파일과 콜백은 현행 WPF EXE의 어셈블리 의존성을 실행하지 않는다.
- **호출/영향 범위** CodeGraph에서 `Apply → Replace / Recover`, `App_Startup → LaunchRecoveryHelper → CopyHelperRuntimeFiles`, `RecoverAfterParentExit → RecoverPendingUpdate → Recover`를 확인했다. WPF 설치 부트스트랩과 탐색기 진입이 영향을 받는다.
- **권장 수정 방향** 교체 대상과 독립적으로 시작할 수 있는 복구 진입점을 마련하고, 활성 EXE와 의존 DLL을 버전 단위로 전환한다. 패키지 검사에서 빌드별 필수 구성도 확인한다.
- **필요한 회귀 테스트** 단일 EXE에서 분리 DLL 배포로 이전하고 DLL 제거 후 EXE 복원을 잠그거나 도우미를 중단한다. 새 실행에서 복구가 시작돼 잠금 해제 뒤 이전 설치를 복원하며, 대기 문서가 복구 이후에만 전달되는지 확인한다. [롤백 순서](private/save-hook/core/Update/UpdateTransaction.cs#L135) · [시작과 복구](private/save-hook/gui/App.xaml.cs#L19) · [도우미 복사](private/save-hook/core/Update/UpdateInstaller.cs#L408)

### [ISSUE-002] 직접 지정 경로의 읽기 오류가 자동 선택으로 처리된다

- **위치** `core/Platform/SaveHookSettings.cs`의 `ReadSettingText / ReadSelectedPathRaw / ReadPathFile`, `core/Discovery/HwpInstallations.cs`의 `ResolveLaunchPath`, `gui/MainWindow.xaml.cs`의 `Scan`.
- **우선순위** High
- **신뢰도** Confirmed
- **문제** `ReadPathFile`은 설정 파일 부재와 공유 위반·접근 거부를 모두 `null`로 돌려준다. 이 경우 직접 지정 경로를 우선하는 분기를 건너뛰고 탐지 캐시 또는 자동 선택 결과를 사용한다.
- **발생 조건** 직접 지정 파일이 남아 있지만 재시도 동안 읽지 못하고, 캐시나 자동 탐색에는 다른 실행 가능한 설치가 있다.
- **영향** 런처 또는 탐색기에서 사용자가 고른 것과 다른 한글 버전으로 문서를 열 수 있다. 자동 선택된 설치가 유효한 적용 대상이면 기존 경고 분기 없이 실행 계획이 진행될 수 있다. 설치본 변경은 편집 호환성과 저장 결과에 영향을 줄 수 있다.
- **근거** 임시 설정에 합성 설치 경로 `Manual/Hwp.exe`, `Cached/Hwp.exe`를 두고 실제 `ResolveLaunchPath`를 호출했다. 두 실행 파일은 같은 PE의 별도 복사본이다. 평상시 직접 지정 경로, `hwp-path.txt`에 `FileShare.None`을 유지하는 동안 캐시 경로, 잠금을 풀면 다시 직접 지정 경로를 반환했다. 한글 프로세스는 실행하지 않았다.
- **반증 확인** 원자적 설정 쓰기와 읽기 재시도는 짧은 충돌을 줄인다. 읽기에 최종 실패하면 부재와 구분할 수 없다. 이미 읽은 경로의 실행 파일이 사라진 경우는 실제로 시작을 차단한다. 이 보호는 설정 파일을 읽기 전에 발생한 오류를 받지 못한다.
- **호출/영향 범위** CodeGraph의 `ResolveLaunchPath → ReadSelectedPathRaw → ReadPathFile` 호출 경로를 재현했다. `App.RunTransparentAsync`와 같은 설정을 읽는 WPF `Scan`의 자동 선택이 영향 범위에 있다. CLI `list`의 직접 지정 경로 표기에도 같은 판독기가 쓰인다.
- **권장 수정 방향** 직접 지정 설정의 부재, 값 읽기 성공, 일시적·영구적 읽기 실패를 구분한다. 실패 시 캐시를 사용하기 전에 오류를 표시하고 재시도 또는 명시적인 자동 선택을 받는다. 탐지 캐시는 계속 선택 사항으로 처리한다.
- **필요한 회귀 테스트** 지정 A, 캐시 B 상태에서 공유 위반·접근 거부·설정 부재·지정 EXE 부재를 각각 검사한다. 설정을 읽지 못하면 B를 실행하지 않고, 설정이 없을 때만 B 사용을 허용한다. [설정 읽기](private/save-hook/core/Platform/SaveHookSettings.cs#L86) · [경로 선택](private/save-hook/core/Discovery/HwpInstallations.cs#L118) · [GUI 스캔](private/save-hook/gui/MainWindow.xaml.cs#L157)

### [ISSUE-003] 파일 입출력이 막힌 내보내기는 취소와 창 닫기를 지연시킨다

- **위치** `core/Execution/HwpxExport.cs`의 `ExportAsync / Export / PublishHwp`, `gui/MainWindow.xaml.cs`의 `OnClosing / RunCancellableOperation`, CLI `export-hwp`.
- **우선순위** Medium
- **신뢰도** Confirmed
- **문제** 2분 제한은 도우미 프로세스 대기에 적용된다. 도우미 전의 HWPX 구조 검사와 도우미 후의 출력 쓰기·형식 검사·이동에는 동기 파일 I/O가 있다. 취소 토큰은 이 호출들이 반환할 때까지 실행 중인 I/O를 중단하지 않는다. WPF의 정상 닫기도 작업 완료를 기다린다.
- **발생 조건** UNC 경로, 응답이 끊긴 저장장치, 파일 시스템 필터 등에서 선택 이후 읽기나 출력 작업이 길게 차단된다. 원본과 출력은 파일 선택 대화상자 또는 CLI 경로로 지정할 수 있다.
- **영향** WPF UI 스레드는 살아 있어도 내보내기 작업과 창 닫기가 끝나지 않을 수 있다. CLI의 Ctrl+C도 해당 I/O 구간이 반환될 때까지 종료가 지연된다. 실제 차단 시간은 저장장치와 OS에 따라 달라진다.
- **근거** 코드의 대기·취소 범위를 확인했다. `Task.Run` 시작과 파일 작업 사이의 토큰 확인, `WaitForWorker` 제한, `Shutdown` 대신 닫기를 취소하고 작업 정리 시 다시 닫는 경로가 각각 분리돼 있다. 실제 느린 공유 폴더 실험은 하지 않았다.
- **반증 확인** 도우미는 부모의 취소·제한 시간 및 자체 watchdog의 보호를 받는다. 출력 검증·덮어쓰기 방지·임시 파일 정리는 데이터 무결성을 지킨다. 독립적인 형식 확인은 `InspectWithTimeoutAsync`를 사용한다. 어느 보호도 내보내기 부모가 이미 시작한 동기 파일 호출의 완료 시간을 제한하지 않는다.
- **호출/영향 범위** CodeGraph의 `Export_Click / export-hwp → ExportAsync → Export → PublishHwp`와 별도 `WaitForWorker` 경계에 해당한다. GUI의 `OnClosing → RunCancellableOperation` 연결은 직접 확인했다.
- **권장 수정 방향** 검사·변환·출력 준비를 중단 가능한 도우미 경계로 모으거나, 장시간 I/O에서 호출자가 안전하게 대기를 종료하는 계약을 만든다. 완료 또는 취소를 하나로 확정하고, 취소 뒤 뒤늦게 완료된 작업의 최종 이동을 차단한다.
- **필요한 회귀 테스트** 원본 검사와 출력 쓰기 각각을 차단한 뒤 취소·창 닫기·CLI Ctrl+C를 요청한다. 제한 시간 내 호출자가 반환하고, 차단을 해제해도 최종 파일이나 성공 메시지가 생기지 않으며 기존 파일이 유지되는지 확인한다. [내보내기 검증](private/save-hook/core/Execution/HwpxExport.cs#L108) · [출력 게시](private/save-hook/core/Execution/HwpxExport.cs#L267) · [창 닫기](private/save-hook/gui/MainWindow.xaml.cs#L655)

## 5. Potential Functional Gaps

- **Confirmed Gap** 패키지의 `RequiredFiles`에는 분리된 Core DLL이 반영돼 있지 않다. 운영 설치의 교체 전 시작 검사에서 DLL이 빠진 현행 빌드를 거부하므로, 누락 ZIP을 정상 설치하는 버그로 판정할 근거는 없다. 패키지 단계에서 빌드별 필수 파일을 검증하면 더 이른 시점에 정확한 오류를 낼 수 있다. [필수 파일](private/save-hook/core/Update/UpdateInstaller.cs#L38) · [시작 검사](private/save-hook/core/Update/UpdateInstaller.cs#L294)
- **Confirmed Gap** 기존 자동 검증은 저널 복원, WPF 시작 검사, 도우미 제한 시간을 각각 시험한다. 서로 다른 버전의 실제 배포 아티팩트로 중단 시점마다 재시작하는 검증과 실제 COM으로 변환한 파일을 한글에서 다시 여는 검증은 수동 또는 별도 실기 단계가 필요하다. [자체 테스트](private/save-hook/launcher.tests/Program.cs) · [수동 검증](docs/MANUAL-VERIFICATION.md)
- **Likely Gap** HWP 저장 모드 설정을 재시도 이후에도 읽을 수 없으면 OFF로 처리한다. 저장 모드가 실제로 꺼진 경우와 설정 I/O 실패를 사용자에게 구별해 표시할 수 있다. 해당 분기의 실제 한글 실행 결과는 확인하지 않았다. [모드 판독](private/save-hook/core/Platform/SaveHookSettings.cs#L25)

## 6. Documentation Mismatches

- `docs/BUILD.md`의 배포 트리 예시에 `HwpSaveHook.Core.dll`이 빠져 있다. 같은 문서 아래 문단은 DLL을 포함한다고 설명한다. 현재 WPF 게시물과 누락 실험으로 필수 의존성을 확인했다. [빌드 문서](docs/BUILD.md#L12)
- README와 빌드 문서는 재실행이 중단 업데이트의 복구 시도를 시작한다고 설명한다. ISSUE-001의 중간 상태에서는 그 코드까지 도달하지 못한다. 빌드 문서에는 런처 자체가 시작되지 않을 때 사용할 수동 복원 절차가 있다. [README](README.md#L51) · [복구 안내](docs/BUILD.md#L46)
- 직접 지정 경로 설명은 경로를 유지하며 선택한 실행 파일이 사라지면 시작을 막는다고 안내한다. 실행 파일 부재는 이 설명대로 처리된다. 설정 파일 자체를 읽지 못해 다른 경로로 전환되는 조건은 문서에 없다(ISSUE-002). [경로 선택 안내](README.md#L35)

## 7. Recommended Fix Plan

### Phase 1 — Immediate

1. ISSUE-001의 복구 실행 경계를 설치 바이너리와 분리하고, 설치 파일을 버전 단위로 전환한다. 현행 분리 배포와 이전 단일 EXE 배포 사이의 롤백을 릴리스 검사에 포함한다.
2. ISSUE-002의 수동 설정 읽기 실패를 경로 없음과 구분한다. GUI와 바로가기에서 임의 전환을 막고 같은 복구 선택지를 제공한다.

### Phase 2 — Stability

1. ISSUE-003의 파일 검증·출력 준비·게시 구간에 취소와 종료 계약을 적용한다. 임시 파일 회수와 덮어쓰기 방지를 함께 검증한다.
2. 필수 패키지 파일을 빌드 형태별로 검사하고, 배포 트리와 복구 안내를 실물에 맞춘다. UNC, 설정 접근 거부, 파일 잠금은 Windows 실기 검증에 포함한다.

### Phase 3 — Structural

1. WPF 시작 검사, 업데이트 도우미, 실제 배포 디렉터리 재시작을 하나의 교체·복구 통합 검증으로 연결한다. COM 및 느린 I/O는 대역으로 제어하고 실제 한글 검증 결과와 구분해 기록한다.
2. GUI와 CLI의 내보내기 단계별 오류 결과를 공용 코어에서 일관되게 전달한다. 테스트에서 취소, 도우미 실패, 형식 검증 실패, 출력 충돌을 각각 구별할 수 있게 한다.

## 8. Test Recommendations

| 종류 | 입력과 기대 결과 |
| --- | --- |
| Unit | 직접 지정 A·캐시 B에서 지정 파일 없음, 공유 위반, 접근 거부, 잘못된 지정 EXE를 분리한다. 지정 파일이 없는 경우에만 B를 선택한다. |
| Integration | 단일 EXE → 분리 DLL 설치를 구성하고 롤백 중 EXE 이동에 공유 위반을 주입한다. 두 번째 시작은 저널을 인식해 잠금 해제 후 이전 구성과 전달 인수를 복구한다. 분리 DLL 패키지에서 Core 누락은 교체 전에 명시적으로 거부한다. |
| End-to-End | 검증 한글 빌드에서 GUI·바로가기·탐색기로 각각 문서를 열어 Ctrl+S의 HWP5, 명시적 HWPX 저장, 모드 OFF의 원래 동작을 검사한다. HWPX를 내보낸 뒤 다시 열어 본문·표·이미지를 확인하고 원본 해시를 대조한다. |
| Concurrency | GUI·CLI·탐색기에서 동시 실행하고 도중에 업데이트·내보내기도 시작한다. 충돌하는 한글 실행은 안내와 함께 직렬화 또는 거부한다. 같은 내보내기 대상에 두 작업이 경쟁하면 한 파일만 게시되며 먼저 게시된 내용이 유지된다. |
| Regression | 출력 이동 전, 롤백 중, 커밋 직후에 작업을 중단한다. 이전 또는 새 버전이 완전하게 시작되며 미완료 기록이나 설치된 문서 연결이 중복 적용되지 않는지 검사한다. HWPX 원본 검사 및 출력 I/O를 각각 막았을 때 취소 후 늦은 쓰기가 없는지도 검사한다. |
| Platform-specific | Windows x64에서 한글·공백 경로, UNC 단절, Program Files 읽기 전용 설치, 백신 스캔과 비슷한 공유 잠금을 입력한다. 문서 인수가 보존되며, 작업 취소나 재시도가 가능하고, 쓰기 불가 설치는 수동 업데이트를 안내한다. |
| Network integration | 통제된 HTTPS 대역에서 일시적 503 후 성공, 응답 지연, ZIP 해시 불일치, 서명 오류를 반환한다. 503은 정의된 한 번의 재시도를 사용하고, 그 밖의 실패는 설치 변경 없이 사용자에게 전달한다. |

## 9. Final Assessment

| 평가 항목 | 등급 | 근거 |
| --- | --- | --- |
| Functional Correctness | Needs Work | 정상 계획·형식 검증은 자체 테스트를 통과했다. 직접 지정 경로의 읽기 실패에서 원치 않는 설치본을 선택한다. |
| Runtime Stability | High Risk | 설치가 파일 교체 도중의 상태에 남으면 런처의 복구 진입도 실패한다. 내보내기 취소의 시간 경계는 파일 작업 전체에 적용되지 않는다. |
| Data Integrity | Needs Work | 내보내기에는 원본 보존·출력 충돌 보호가 있다. 업데이트 롤백 도중 시작 불가능한 설치 파일 구성이 남을 수 있다. |
| Error Resilience | Needs Work | 서명·네트워크·저널·작업 도우미의 보호가 있다. 의존성 로드, 직접 지정 설정 판독, 차단 I/O의 실패 처리가 남아 있다. |
| Cross-platform Robustness | Acceptable | Windows x64 제품 범위에서 빌드·시작을 확인했다. 느린 UNC 및 이동식 저장장치 실기는 남아 있다. Linux와 macOS는 제품 지원 범위 밖이다. |
| Test Confidence | Acceptable | 현재 자체 테스트 237개와 WPF 시작 검증이 통과했다. 실제 배포 파일의 교체 중 재기동 및 한글의 저장·COM 실기는 확인 범위가 제한적이다. |

실제로 먼저 수정할 문제는 다음 세 가지다.

1. **ISSUE-001** 설치 파일이 일부 교체된 상태에서도 복구 도우미를 시작할 수 있게 한다.
2. **ISSUE-002** 직접 지정 설정의 읽기 실패에서 다른 설치를 자동으로 여는 경로를 차단한다.
3. **ISSUE-003** 파일 I/O가 지연되는 내보내기에서도 취소와 닫기가 완료되게 한다.
