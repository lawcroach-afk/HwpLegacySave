# 로컬 빌드와 실행

Windows x64, .NET 10 SDK, Visual Studio Build Tools의 MSVC x86/x64 및 Windows SDK가 필요합니다. 새로 클론했다면 `dotnet.exe`를 PATH에 둡니다. .NET Framework 4.8 참조 어셈블리가 로컬에 없으면 SDK가 NuGet에서 복원합니다. 기존 PC에 `private/toolchain/`의 로컬 SDK와 NuGet 캐시가 있으면 빌드 스크립트가 사용합니다.

```powershell
powershell.exe -NoProfile -File .\Build-Local.ps1
```

스크립트는 x86 프로파일러와 CLI를 빌드하고 x64 WPF UI를 .NET Framework 4.8용으로 게시합니다. 마지막으로 런처 테스트를 실행합니다. UI는 아래 경로에 생성됩니다.

```text
private/save-hook/dist/win-x64/
  HwpSaveHook.exe
  HwpSaveHook.exe.config
  profiler/HwpSaveHookProfiler.dll
  LICENSE
  THIRD-PARTY-NOTICES.md
```

배포할 때는 라이선스 파일 두 개를 함께 포함하세요. 파일의 상대 경로를 유지하세요. GUI는 PC에 설치된 .NET Framework 4.8 이상을 사용합니다. 게시 폴더에 .NET 런타임은 포함되지 않습니다.

GUI와 업데이트 도우미에 동일한 공용 코어 소스를 포함합니다. 배포 GUI는 공용 Core DLL을 따로 로드하지 않으므로 이전 설치의 DLL을 교체하는 도중에도 복구 코드에 진입할 수 있습니다. CLI와 테스트는 공용 코어 프로젝트를 참조합니다.

## 릴리스와 업데이트

`private/save-hook/Directory.Build.props`의 `Version`과 같은 `vX.Y.Z` 태그를 올리면 `.github/workflows/release.yml`이 다음을 수행합니다.

1. `Build-Local.ps1`로 빌드하고 테스트합니다.
2. `--smoke`를 확인한 뒤 `HwpSaveHook-win-x64.zip`을 만듭니다.
3. `update-sign`으로 서명한 `latest.json`을 `update-verify`로 검사합니다. 제품에 내장된 공개키, 게시 버전 및 ZIP 크기·해시가 일치하면 릴리스에 첨부하고 main의 `updates/latest.json`에 커밋합니다.

저장소 Secret `HWPSAVEHOOK_UPDATE_PRIVATE_KEY`가 필요합니다. 키는 한 번만 만듭니다. 출력된 공개키를 `core/Update/UpdateInstaller.cs`의 `PublicKeyBase64`에 넣습니다.

```powershell
dotnet private/save-hook/launcher/bin/Release/net10.0-windows/win-x64/hwp-save-hook.dll update-keygen --private-key-out private/release-keys/update-private-key.txt
gh secret set HWPSAVEHOOK_UPDATE_PRIVATE_KEY -R twbeatles/HwpLegacySave < private/release-keys/update-private-key.txt
```

`private/release-keys/`는 `.gitignore` 대상입니다. 개인키를 잃으면 새 키로 바꿔야 하며, 그 전 버전 런처는 자동 업데이트를 받지 못합니다.

GUI의 업데이트 흐름은 다음과 같습니다.

1. HTTPS로 매니페스트를 받아 서명을 확인합니다. 일시적인 연결 오류나 일부 서버 오류는 한 번 재시도합니다. 재시도를 포함한 전체 제한 시간은 매니페스트 30초, ZIP 다운로드 2분입니다. 수동 확인과 다운로드는 **[작업 취소]**를 지원합니다.
2. `%LOCALAPPDATA%\HwpSaveHook\updates` 아래 작업마다 별도 폴더에 서명된 매니페스트와 원본 ZIP을 저장합니다. 7일이 지난 미사용 작업과 업데이트·복구 도우미 폴더는 런처를 열 때와 다음 다운로드에서 정리합니다.
3. 현재 EXE를 작업 폴더에 복사한 도우미가 부모 런처 종료를 기다리고 설치 폴더의 잠금을 잡습니다. 설치된 EXE를 확인하고 서명·만료·버전·크기·SHA-256을 재검증합니다. 해시를 확인한 같은 ZIP 핸들에서 풀고 교체 전 시작 검사도 실행합니다.
4. 설치 폴더의 `.hwpsavehook-update`에 백업과 복구 기록을 남긴 뒤 파일을 교체합니다. 설치 중 오류가 나면 작업 기록의 파일만 되돌립니다. 중단되면 이미 열린 런처에서도 한글을 시작하기 전에 복구를 안내합니다. 런처를 다시 실행하면 복구 도우미가 이전 설치 복구를 시도합니다. 한글이 실행 중이라 복구할 수 없으면 열려던 문서를 알려 주고, 한글을 닫은 뒤 [확인]으로 다시 시도할 수 있습니다. 복구가 끝나면 그 문서를 엽니다.
5. 설치 경로별로 결과를 저장합니다. 커밋을 마친 뒤 백신 등이 작업 폴더를 잠시 잡아 정리가 막혀도 설치 성공으로 보고하고, 남은 작업 폴더는 다음 시작에서 정리합니다. 자동 복구가 실패하면 오류와 복구 작업 폴더 경로를 표시합니다. 파일을 바꾸기 전에 멈춘 실패(한글 실행 중, 검증 실패)는 설치가 그대로이므로 이전 런처를 다시 엽니다. 설치된 런처가 시작되지 않을 때는 복구 폴더의 `backup`을 보관하고 릴리스 ZIP에서 정상 런처를 복원합니다.

`--smoke`는 WPF 창을 띄우지 않고 XAML 초기화, 스레드풀(MTA)에서 UI(STA) 스레드로의 `InstallationChoiceWindow` 마샬링, EXE·x86 프로파일러 PE 구조와 설정 파일 XML을 검사합니다. `Build-Local.ps1`은 실제 배포 x86 DLL을 로드하고 CLR 시작·ReJIT 콜백 인터페이스 생성 및 비대상 프로세스 활성화 취소(`CORPROF_E_PROFILER_CANCEL_ACTIVATION`)도 확인합니다. 실제 저장과 COM 변환은 한글 설치본에서 별도로 검증합니다. [Windows 파일 교체 API](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-movefileexw)

테스트용으로 `HWPSAVEHOOK_UPDATE_MANIFEST_URL` 환경변수에 다른 HTTPS 매니페스트 주소를 지정할 수 있습니다.

## UI에서 확인할 항목

- 처음 열 때 다음 위치에서 `Hwp.exe`를 찾습니다.
  - App Paths, COM(`HWPFrame.HwpObject`·`HWPFrame.HwpObject.2`) 등록, `.hwp`·`.hwpx` 문서 연결(`UserChoiceLatest`·`UserChoice`)
  - 한컴 설치 프로그램의 `HNC` 레지스트리: `Hwp\{버전}\Capabilities`, `Shared`의 `Hnc Path*`, `Install Information\Hwp*`, `Common*`, `HncUpdate\HOffice_*`
  - 프로그램 추가/제거 목록, 실행 중인 한글 프로세스
  - 모든 고정 디스크의 `HNC`·`Hancom`, `Program Files`, `Program Files (x86)` 아래 `Office*\HOffice*\Bin`

  버전 번호를 고정하지 않으므로 2018(`HOffice100`)부터 2024(`HOffice130`)와 이후 버전도 같은 방식으로 찾습니다. 같은 실행 파일을 가리키는 경로 별칭은 후보 하나로 표시합니다. 처음 여러 설치본을 찾으면 런처나 문서 열기에서 경로를 고릅니다. 사용자가 [자동 선택]을 고르면 검증된 빌드, 저장 형식 변환 코드 구조가 같은 빌드, 첫 실행 파일 순으로 고릅니다.
- 검증 목록에 없는 빌드는 `Hwp.exe`의 .NET 메타데이터를 읽어 판정합니다. **검증되지 않은 한글 버전에도 시도**(기본 OFF, `%LOCALAPPDATA%\HwpSaveHook\compatible-mode.txt`)를 켜야 compatible 모드로 적용합니다. 자세한 판정은 [버전별 호환성](VERSION-COMPATIBILITY.md)을 참고하세요.
- **[파일 선택…]**, **[폴더 선택…]**, 경로 붙여넣기 후 **[적용]**으로 지정할 수 있습니다. 같은 Windows 사용자의 다음 실행·바로가기·문서 더블클릭에도 적용됩니다. **[다시 찾기]**는 지정을 유지하고 **[자동 선택]**은 수동 지정을 해제하고 자동 선택 선호를 저장합니다.
- 직접 지정 설정을 읽지 못하거나 지정된 실행 파일을 잃으면 창과 바로가기 모두 시작을 중단합니다. 설정에 다시 접근할 수 있게 한 뒤 후보를 고르거나 **[자동 선택]**을 누르면 다시 열 수 있습니다. 저장 모드 설정을 읽을 수 없는 경우에도 오류를 표시합니다.
- **HWP 저장 유지** 토글을 ON으로 두면 지원되는 빌드와 DLL이 확인되면 **한글 열기**에 저장 모드를 적용합니다. OFF로 바꾸면 일반 실행합니다.
- 선택한 모드는 `%LOCALAPPDATA%\HwpSaveHook\save-mode.txt`에, 호환 시도 설정은 `compatible-mode.txt`에 저장됩니다. 이미 실행 중인 한글을 닫고 런처에서 다시 열면 선택한 모드가 적용됩니다. 런처 창이 활성화될 때 저장된 모드를 다시 읽고 호환 설정이 바뀌었으면 실행 계획을 갱신합니다. 여러 창에서 동시에 바꾸면 마지막에 기록된 값이 남습니다.
- 한글이 같은 Windows 세션에 열려 있거나 다른 런처(GUI·CLI)가 한글을 시작하는 중이면 런처는 시작을 중단합니다. 문서를 저장하고 한글을 닫은 뒤 다시 시도하세요.
- 런처 창의 설치 경로 검사에는 각 검사마다 최대 8초를 기다립니다. 바로가기와 문서 더블클릭으로 실행하면 설치 경로 조회와 실행 파일 판정을 합쳐 최대 15초 기다립니다. 시간이 지나면 **[파일 선택…]**으로 `Hwp.exe`를 직접 지정하거나 **[다시 찾기]**를 누르세요.
- **실행 로그 열기**로 마지막 HWP 모드 실행의 로그를 확인할 수 있습니다. 로그 위치는 `%LOCALAPPDATA%\HwpSaveHook\logs\`입니다. 새 로그를 만들 때 14일이 지났거나 최근 200개를 넘는 로그는 지웁니다. 아직 실행 중인 한글(로그의 PID와 시작 시각이 일치)이 쓴 로그는 한도를 넘어도 보존합니다. 실행 중인 한글의 상태를 조회할 때는 시작 이후 작성된 로그를 확인합니다. 문서를 기존 창으로 넘기고 바로 끝난 실행의 로그는 즉시 지웁니다. 프로파일러는 로그를 읽기·쓰기 공유로 열고, 런처가 읽는 순간과 겹쳐도 짧게 재시도합니다.
- **저장 파일 형식 확인**은 HWP 5의 헤더·버전·문서 정보와 HWPX의 MIME·핵심 항목을 확인합니다. 결과를 최대 8초 기다리며, 기다리는 동안 **[작업 취소]**를 누를 수 있습니다. 본문과 배치는 한글에서 파일을 다시 열어 확인하세요.
- 내보내기나 다른 시작 작업이 실행 중이면 문서 더블클릭은 잠시 기다립니다. 대기 시간 안에 작업이 끝나지 않거나 시작 직전에 다른 설치본이 감지되면 다시 열도록 안내합니다.
- 여러 문서를 한꺼번에 열면(탐색기 다중 선택 후 Enter, 빠른 연속 더블클릭) 먼저 시작된 한글은 잠시 동안 프로파일러 로드·ReJIT 요청 전이라 미적용처럼 보입니다. 10초 안에 시작된 한글이 있으면 최대 8초까지 요청 접수를 기다린 뒤 판정하고, 기다리는 동안 실행 잠금은 다른 문서의 런처와 공유합니다. 그 뒤에도 프로파일러가 확인되지 않으면 기존처럼 경고합니다.
- 업데이트는 같은 설치 폴더에서 실행 중인 다른 런처(다른 창, 문서 열기 확인 창)가 있으면 내려받기 전과 파일 교체·복구 직전에 멈추고 닫도록 안내합니다. 실행 중인 EXE는 교체할 수 없기 때문입니다.
- 런처는 프로파일러 모듈과 해당 프로세스의 시작 시각·PID·메서드 토큰이 맞는 ReJIT 로그를 확인합니다. 요청 수락과 컴파일 완료를 구분합니다. 기존 창의 상태를 확인할 수 없거나 실패했으면 문서를 넘기기 전에 확인을 요청합니다. 로드된 프로파일러가 이 런처의 DLL(같은 파일 또는 같은 내용)이 아니면 확인할 수 없는 상태로 봅니다. 실행 중인 한글과 지정 경로는 파일 식별자로 비교하므로 8.3 짧은 이름·SUBST·정션 경로도 같은 설치본으로 인식합니다. 새로 실행한 한글의 준비 상태도 최대 12초 확인합니다.
- 더블클릭 연동은 `.hwp`·`.hwpx`·`.hwt`·`.hwtx`·`.hml`·`.owpml`의 사용자 선택(`UserChoice`·`UserChoiceLatest`), 시스템 기본값, [연결 프로그램] 목록에서 열기 명령이 `Hwp.exe`인 ProgId를 모두 감쌉니다. 되돌리기 정보는 ProgId마다 `%LOCALAPPDATA%\HwpSaveHook\assoc-backup.txt`에 남습니다. 이 파일이 있으면 연동을 켠 것으로 보고, 런처·`--open` 실행 때 풀린 한글 ProgId를 다시 감쌉니다. 다른 위치의 런처를 가리키는 연결은 자동 복구 대상에서 제외합니다. 연동을 끌 때는 이 런처가 만든 기본값을 제거하고 이후 다른 앱이 설정한 값은 보존합니다. 원래 열기 명령이 `%1`을 따옴표 없이 쓰면 래퍼 명령에서 `"%1"`로 감싸 공백이 있는 경로가 쪼개지지 않게 합니다. 이전 버전이 만든 따옴표 없는 래퍼 명령은 자동 복구가 다시 씁니다.
- [자동 선택] 선호(`hwp-path-auto.txt`)를 저장한 경우 `--open`은 마지막 자동 탐지 경로(`hwp-path-detected.txt`)를 재사용할 수 있습니다. 직접 지정한 경로(`hwp-path.txt`)가 먼저입니다. 새로 설치한 한글까지 확인하려면 런처의 [다시 찾기]를 사용하세요.
- HWP 모드 상태는 단계별로 표시됩니다. **요청 접수**는 CLR이 ReJIT 요청을 수락했다는 뜻이며 아직 적용 확인은 아닙니다. 첫 저장에서 IL 설치와 컴파일이 성공하면 **적용됨**으로, 등록·IL 설치·컴파일 중 하나라도 실패하면 **적용 실패**로 바뀝니다. 같은 프로세스 ID와 대상 토큰의 `ReJITState` 로그만 반영합니다. 시작 확인 중 자식이 이미 종료됐다면 종료 상태를 먼저 보고합니다.

## CLI

CLI는 `private/save-hook/launcher/HwpSaveHook.Launcher.csproj`입니다. 개발 중에는 `plan`으로 대상과 해시 결과를 읽고, `launch`로 실행할 수 있습니다.

```powershell
dotnet run --project private/save-hook/launcher -- plan --clr netfx --profiler private/save-hook/profiler/bin/HwpSaveHookProfiler.dll
```

설치 정보가 바뀌었으면 `--hwp PATH`로 실행 파일을 지정하세요. 검증되지 않은 빌드에 시도하려면 `--allow-compatible`을 붙입니다. 계획 JSON의 `build`, `targetMode`, `targetToken`으로 판정 결과를 확인할 수 있습니다.

`list`는 찾은 설치본, 자동 선택 결과, 직접 지정한 경로와 유효 여부, 검증·호환 여부, 오토메이션 등록 경로를 JSON으로 출력합니다. `inspect --hwp PATH`에는 `Hwp.exe`, 한글 바로가기 또는 실행 파일이 하나인 설치 폴더를 넘길 수 있습니다. `targetCalls`와 `targetSemanticsMatch`가 IL 지문 결과입니다. 두 명령 모두 한글을 실행하지 않습니다.

`list`는 20초, `inspect`는 8초 안에 설치 경로 확인과 파일 검사를 기다립니다. 시간이 지나거나 파일을 읽지 못하면 `inspection-failed`와 종료 코드 5를 반환합니다.

```powershell
dotnet run --project private/save-hook/launcher -- inspect --hwp "C:\Program Files (x86)\HNC\Office 2024\HOffice130\Bin\Hwp.exe"
```

CLI의 `launch`도 GUI와 같은 실행 경계를 사용합니다. 같은 세션에 한글이 실행 중이거나 다른 런처가 시작하는 중이면 `already-running`을 반환합니다. HWP 모드로 실행하면 로그를 `%LOCALAPPDATA%\HwpSaveHook\logs\`에 만들고, 결과 JSON의 `log`와 `profilingStatus`(`request-accepted`, `applied`, `failed`, `process-exited`, `not-observed`, `disabled`)로 상태를 알려 줍니다.

| 종료 코드 | 의미 |
|---|---|
| 0 | 계획 출력 또는 실행 성공(HWP 모드는 요청 접수 이상) |
| 2 | 옵션 값 누락·공백, 잘못된 SHA-256·`--clr` 등 입력 오류 |
| 3 | 읽을 수 있는 `Hwp.exe`를 찾지 못함(`hwp-not-found`) |
| 5 | `inspection-failed`, `already-running`, `profiling-unconfirmed`, `process-exited`, `launch-failed` |

문법상 올바르지만 존재하지 않는 DLL 경로는 입력 오류가 아니라 계획의 `profiler-missing`으로 보고합니다. 체크아웃 경로에 공백이나 한글이 있어도 빌드할 수 있습니다.

## HWPX를 HWP로 내보내기

한글이 실행 중이면 문서를 저장하고 먼저 종료하세요. 아래 명령은 Windows에 등록된 한글 오토메이션으로 변환해 새 파일을 만듭니다. 한글의 파일 접근 승인 창이 뜨면 해당 창에서 처리하세요. 원본 검사부터 출력을 게시하는 도우미에 전체 2분 제한을 적용합니다. GUI의 **[작업 취소]**, 작업 중 창 닫기 또는 CLI의 Ctrl+C로도 도우미를 중단할 수 있습니다. 출력 이름을 확정하기 전에 취소하면 최종 파일을 게시하지 않습니다. 이름 확정을 시작한 뒤 도우미의 결과를 받지 못한 경우에는 대상 파일을 확인하도록 안내합니다. 오토메이션에는 COM 객체를 통해 종료를 요청합니다. 도우미가 중단되거나 종료 요청에 실패하면 한글이 남을 수 있으므로, 안내에 따라 열린 문서를 확인한 뒤 직접 닫으세요. CLI는 사용한 오토메이션 버전과 종료 경고를 표준 오류로 출력합니다. [한컴 오토메이션 버전 안내](https://forum.developer.hancom.com/t/topic/1065)

내보내기 작업 파일은 `%LOCALAPPDATA%\HwpSaveHook\exports`에 둡니다. 런처 실행이나 다음 CLI 내보내기에서 생성한 지 하루가 지난 작업 중 사용 중인 도우미가 없는 작업 파일과 해당 작업의 임시 출력 파일 정리를 시도합니다.

```powershell
dotnet private/save-hook/launcher/bin/Release/net10.0-windows/win-x64/hwp-save-hook.dll export-hwp ".\원본.hwpx" ".\변환본.hwp"
```
