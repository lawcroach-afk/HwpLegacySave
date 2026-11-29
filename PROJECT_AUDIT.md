# Project Audit

**감사일** 2026년 11월 29일

**대상** `main`의 커밋 `f313f23` (v1.4.0, 작업 트리 변경 없음)

**방식** 기능 구현과 런타임 안정성 관점의 일회성 감사다. 코드는 수정하지 않았다. 이전 감사 보고서(v1.4.0 조치 전, 커밋 `fb8465a`의 `PROJECT_AUDIT.md`)가 지적한 5건의 조치 상태를 다시 확인했고, 그 범위 밖에서 새로 찾은 문제만 이슈로 남겼다.

**판정 기준** Confirmed는 호출 경로와 보호 장치를 코드로 끝까지 확인했거나 테스트로 입증한 경우다. Likely는 코드 근거는 강하지만 실제 한글이나 Windows 환경에서 재현하지 못한 경우다.

---

## 1. Executive Summary

**프로젝트 상태는 양호하다. 전체 위험도는 Low~Medium이다.** 로컬 테스트 181건이 모두 통과했다. 이전 감사의 High 위험 5건(업데이트 검증 경계, 업데이트 복구 수명주기, 롤백 정리 범위, 투명 실행 상태 판정, 연동 해제 소유권)은 모두 코드에 조치가 반영돼 있다. Critical이나 High 등급의 문제는 새로 찾지 못했다.

새로 찾은 문제는 장기 사용, 내보내기 중단, 업데이트 중단 같은 경계 조건에 몰려 있다.

| 순위 | 이슈 | 등급 / 신뢰도 |
|---|---|---|
| 1 | 실행 로그 정리가 아직 실행 중인 한글의 로그를 지운다. 이후 그 한글은 "적용 여부 확인 불가"로 판정되고, 더블클릭할 때마다 경고가 뜬다. | Medium / Confirmed |
| 2 | HWPX 내보내기를 시간 초과나 취소로 끝내면 도우미 프로세스만 종료된다. COM으로 띄운 한글(Hwp.exe)은 화면 없이 남아 이후 실행·내보내기·업데이트를 막을 수 있다. | Medium / Likely |
| 3 | 프로파일러 로그 쓰기와 런처의 로그 읽기가 같은 순간에 겹치면 로그 한 줄이 조용히 사라질 수 있다. 사라진 줄이 `failed`이면 실패한 한글이 "대기 중"으로 보인다. | Low / Likely |
| 4 | 커밋까지 끝난 업데이트도 작업 폴더 이름 변경이 실패하면 "업데이트 실패·복구 필요"로 보고되고 런처가 다시 열리지 않는다. | Low / Likely |
| 5 | 중단된 업데이트를 복구할 때 한글이 실행 중이면 복구가 거부된다. 이때 더블클릭한 문서는 열리지 않고 영어 오류 문구만 표시된다. | Low / Confirmed |

**데이터 손상·유실 가능성은 확인되지 않았다.**
- 업데이트는 백업, 저널, 커밋 표식으로 롤백할 수 있다. 정리 대상은 저널에 기록된 파일로 한정된다.
- 파일 연결 해제는 현재 값이 이 런처가 쓴 값인지 확인한 뒤에만 지운다.
- HWPX 내보내기는 원본을 수정하지 않고, 같은 이름의 출력을 덮어쓰지 않는다.
- 이슈 3은 저장 형식 판정이 틀릴 수 있는 문제다. 실제로 일어나려면 드문 두 사건(ReJIT 실패, 쓰기와 읽기의 순간적 충돌)이 겹쳐야 한다.

**가장 먼저 손볼 영역**은 실행 로그의 수명주기(이슈 1, 3)와 내보내기 중단 후 남는 한글 정리(이슈 2)다.

---

## 2. Project Understanding

HwpLegacySave는 한글 2022 교육기관용처럼 `.hwp` 저장을 `.hwpx`로 바꾸는 빌드에서 HWP 저장을 유지하도록 돕는 비공식 Windows 런처다. 런처가 띄운 Hwp.exe에 CLR 프로파일러 DLL을 환경 변수로 연결한다. 프로파일러는 `Hwp.HwpFrame::ConvertToHwpxPath`를 ReJIT로 바꿔 HWPX 경로 변환을 건너뛴다. 디스크의 한글 파일은 수정하지 않는다. 이와 별도로, 설치된 한글의 COM 오토메이션으로 HWPX를 새 HWP 파일로 내보내는 기능이 있다.

저장소에는 `CLAUDE.md`와 `AGENTS.md`가 없다. 이 절은 `README.md`, `docs/BUILD.md`, `updates/README.md`, 빌드·워크플로 파일, 코드를 근거로 정리했다.

**주요 entrypoint**

| Entrypoint | 위치 | 역할 |
|---|---|---|
| GUI 일반 시작 | [App.xaml.cs](private/save-hook/gui/App.xaml.cs) `App_Startup` → [MainWindow.xaml.cs](private/save-hook/gui/MainWindow.xaml.cs) | 탐지, 실행, 모드·연동 설정, 업데이트, 내보내기 |
| `--open` 투명 실행 | `App.RunTransparentAsync` | 바로가기와 탐색기 더블클릭. 창 없이 한글을 띄운다 |
| `--apply-update` / `--recover-update` | `App.ApplyUpdate` | 임시 폴더로 복사된 도우미가 설치 폴더를 교체하거나 복구한다 |
| `--smoke` | `App_Startup` | 업데이트 직전·직후의 시작 검사 |
| `--export-worker` | `HwpxExport.RunWorker` | 별도 프로세스의 STA에서 COM 내보내기를 수행한다 |
| CLI | [launcher/Program.cs](private/save-hook/launcher/Program.cs) `LauncherCli.Run` | list, plan, run, inspect, export-hwp, update-keygen, update-sign |
| 프로파일러 | [HwpSaveHookProfiler.cpp](private/save-hook/profiler/HwpSaveHookProfiler.cpp) | x86 CLR 프로파일러. MVID·토큰 또는 시그니처를 확인한 뒤 ReJIT한다 |

**핵심 모듈**: `HwpInstallations`(탐지), `HwpBuildInspector`(PE·CLR·IL 판정), `SaveHookLauncher`(계획, 실행, 단일 실행 뮤텍스), `HangulProcesses`·`RejitLog`(실행 상태, 로그 판정), `WindowsIntegration`(바로가기, HKCU 파일 연결), `SaveHookSettings`(설정 파일), `HwpxExport`·`SavedFileInspector`(내보내기, 형식 확인), `UpdateInstaller`·`UpdateTransaction`·`UpdateManifestVerifier`(업데이트).

**데이터 저장 방식**: DB, 마이그레이션, SQL은 없다.
- `%LOCALAPPDATA%\HwpSaveHook\`: 설정 txt(원자적 교체로 저장), `assoc-backup.txt`, `logs\hwp-*.log`, `updates\`(스테이징, 결과 파일)
- 설치 폴더의 `.hwpsavehook-update\`: 저널, 백업, 커밋 표식. `.hwpsavehook-update.lock`: 설치 폴더 잠금
- `HKCU\Software\Classes`: 열기 명령
- 바탕화면 `.lnk`
- 사용자가 고른 내보내기 출력 파일

**외부 의존성**: Windows 레지스트리, Shell Link, Toolhelp, CLR Profiling API, 한글 COM(`HWPFrame.HwpObject`), OLE Structured Storage, GitHub raw(매니페스트)와 Releases(ZIP). GUI는 .NET Framework 4.8 x64 WPF이고 Core 소스를 직접 포함한다. CLI와 테스트는 .NET 10이다. 프로파일러는 MSVC x86으로 빌드한다.

**핵심 실행 흐름**

```
[한글 열기] Launch_Click → Start → FindPreferred/CreatePlan(해시·구조 판정)
  → SaveHookLauncher.Launch → StartSingleInstance(Local\HwpSaveHook.Launch, 실행 중 검사)
  → Process.Start(자식 전용 COR_* 환경) → RejitLog.WaitAsync/ObserveCompilation → 상태 문구

[더블클릭] HKCU 열기 명령 "HwpSaveHook.exe --open %1" → App_Startup(복구 대기 확인)
  → RunTransparentAsync → RepairFileAssociation → ResolveLaunchPath → CreatePlan
  → HangulProcesses.GetStateForPath(모듈·로그 판정) → (필요하면 확인 대화상자)
  → LaunchTransparent(뮤텍스 안에서 상태 재검증) → Hwp.exe(기존 창이면 문서 전달 후 종료)
  → RejitLog.WaitAsync(12초) → 종료 코드

[업데이트] CheckForUpdate → Download(HTTPS, 기한) → Verify(ECDSA P-256)
  → Stage(ZIP 크기·해시) → LaunchHelper(임시 폴더 복사본) → 부모 종료
  → Apply(lease → 부모 대기 → 설치 폴더 잠금 → 서명·해시 재검증 → Recover → Replace)
  → Replace(백업 → 저널 → MoveFileEx → 설치본 smoke → 커밋 → Retire) → 결과 파일 → 재실행

[HWPX 내보내기] Export_Click → HwpxExport.Export(입력 HWPX 확인, 출력 미존재 확인)
  → 도우미 프로세스 --export-worker(뮤텍스, 실행 중 검사, COM Open/GetTextFile)
  → 응답 파일 → PublishHwp(임시 파일, HWP 5 구조 확인, 같은 폴더 이름 변경)
```

---

## 3. Audit Coverage & Limitations

**직접 읽은 코드(전체)**: `UpdateTransaction`, `UpdateInstaller`, `UpdateManifest`, `SaveHookLauncher`, `HangulProcesses`, `RejitStatus`, `HwpInstallations`, `WindowsIntegration`, `SaveHookSettings`, `SavedFileInspector`, `HwpxExport`, `App.xaml.cs`, `MainWindow.xaml.cs`, `release.yml`, `Build-Local.ps1`, `updates/latest.json`, `Directory.Build.props`, GUI csproj.

**부분 확인**: `launcher/Program.cs`(명령 분기와 예외 처리), `HwpBuildInspector`(입력 크기 제한과 예외 경계), 프로파일러 C++(로그 함수, 상태 기록 지점, 환경 변수 파싱). 프로파일러의 IL 교체 자체와 검증 대상 판정은 이번에 다시 감사하지 않았다. 이전 감사에서 다룬 범위다.

**CodeGraph 사용**: `codegraph_explore`로 `RejitLog.Prune`·`NewPath`·`ReadRunning`, `HangulProcesses.GetState`, `SaveHookLauncher.StartSingleInstance`, `HwpxExport.WaitForWorker`의 호출 관계와 영향 범위를 확인했다. 프롬프트 제출 시 자동으로 붙은 CodeGraph 문맥(`UpdateTransaction`, `WindowsIntegration`)도 참고했다. 나머지 흐름은 파일을 직접 읽어 추적했다.

**실행한 테스트**:
- `dotnet build launcher -c Release -r win-x64`: 성공, 오류 0개
- `dotnet run --project launcher.tests -c Release -- --cli <dotnet> <hwp-save-hook.dll>`: **181/181 통과, 실패 0**

테스트는 임시 폴더와 전용 테스트 레지스트리 경로만 사용한다. 실행 전에 이를 확인했다.

**실행하지 않은 것**:
- `Build-Local.ps1` 전체(MSVC 프로파일러 빌드와 프로브)
- 실제 한글 실행, ReJIT, COM 내보내기
- 실제 업데이트 설치
- GitHub 릴리스 워크플로

**분석상의 한계**:
- CodeGraph는 `Prune`을 "3홉 안에 테스트 없음"으로 보고했다. 실제로는 테스트([launcher.tests/Program.cs:793](private/save-hook/launcher.tests/Program.cs#L793))가 직접 호출한다. 테스트 연결 정보는 참고용으로만 썼다.
- 한글 COM 서버가 클라이언트 종료 후 어떻게 동작하는지(이슈 2)와 CRT 파일 공유 충돌(이슈 3)은 공개 API 동작과 코드로만 판단했고 재현하지 못했다.

**이전 감사 지적 사항 재확인**

| 이전 이슈 | 확인한 조치 | 상태 |
|---|---|---|
| 적용 직전 재검증 없음 | `Apply`가 lease를 잡은 상태에서 서명 매니페스트를 다시 검증하고, 같은 `FileStream`으로 해시를 확인한 뒤 압축을 푼다. ZIP 안 실행 파일 버전과 서명된 버전도 대조한다. | 조치됨 |
| 작업 중복·중단 복구 없음 | 설치 폴더 잠금, 저널, 커밋 표식, `Recover`, 시작 시 `CanRelaunch` → 복구 도우미 | 조치됨 |
| 롤백 정리 범위 과다 | `Recover`는 저널에 기록된 경로만 복원하거나 삭제한다. 기존 파일은 미리 백업한다. | 조치됨 |
| 투명 실행 상태 판정 부족 | `GetStateForPath`가 로그로 ReJIT 상태를 판정하고, `ValidateTransparentState`가 뮤텍스 안에서 상태를 다시 확인한다. | 조치됨(이슈 1, 3은 이 판정이 기대는 로그의 신뢰성 문제다) |
| 연동 해제가 타인 값 삭제 | `DeleteOwnedDefault`가 현재 값이 자신의 ProgId일 때만 지운다. 래퍼 명령일 때만 복원한다. | 조치됨 |

---

## 4. High-Risk Issues

### [ISSUE-001] 실행 로그 정리가 실행 중인 한글의 로그를 지워 상태 판정을 무너뜨린다

- **위치:** [RejitStatus.cs:33-63](private/save-hook/core/RejitStatus.cs#L33-L63) `RejitLog.NewPath` / `RejitLog.Prune`, [HangulProcesses.cs:104-112](private/save-hook/core/HangulProcesses.cs#L104-L112) `GetState`
- **우선순위:** Medium
- **신뢰도:** Confirmed (코드 흐름)
- **문제:** `Prune`은 최근 수정 시각 순으로 200번째 이후 파일과 14일이 지난 파일을 모두 지운다. 그 로그를 쓴 한글이 아직 실행 중인지는 보지 않는다. 주석에는 "실행 중인 한글이 쓰고 있는 파일은 건너뛴다"고 적혀 있다. 하지만 프로파일러는 한 줄을 쓸 때마다 파일을 열고 닫으므로([HwpSaveHookProfiler.cpp:53-72](private/save-hook/profiler/HwpSaveHookProfiler.cpp#L53-L72)) 삭제가 막히지 않는다.
- **발생 조건:** 한글 하나를 계속 켜 둔 채로 HWP 저장 모드 실행(더블클릭, 바로가기, [한글 열기])을 200번 넘게 하는 경우다. 기존 창으로 문서를 넘기는 실행도 매번 새 로그를 만든다. 프로파일러 `Initialize`가 `SetEventMask2` 줄을 쓰기 때문이다. 하루 수십 건을 여는 사무 환경에서 며칠이면 도달한다. 한 세션이 14일을 넘겨도 같은 일이 생긴다. 메인 한글의 로그는 첫 저장 때 `compiled`를 쓴 뒤로 거의 갱신되지 않아 가장 먼저 정리된다.
- **영향:** 로그가 지워지면 `ReadRunning`이 `NotObserved`를 돌려주고, 상태는 `Unknown`이 된다. 이후 더블클릭할 때마다 "이미 실행 중인 한글에 HWP 저장 모드가 적용됐는지 확인할 수 없습니다… 그래도 문서를 열까요?"가 뜬다. GUI도 "확인할 수 없습니다. 문서를 저장하고 종료한 뒤…"를 표시한다. 저장 결과 자체는 바뀌지 않지만, 정상 상태를 오경보한다. 그러면 사용자가 불필요하게 재시작하거나 경고에 무감각해진다.
- **근거:** `NewPath`는 GUI의 `Start`, `RunTransparentAsync`, CLI `run`에서 실행할 때마다 호출된다(CodeGraph 호출자 3곳). `Prune`이 삭제를 건너뛰는 경우는 정렬 순위와 보관 기간 조건뿐이다. `GetState`는 모듈이 로드된 프로세스에서 로그 상태가 `Applied`나 `RequestAccepted`가 아니면 `unknown = true`로 둔다.
- **반증 확인:** `ReadRunning`의 `.Take(MaxFiles)`와 시작 시각 필터는 읽는 범위만 줄인다. 삭제를 막지 않는다. 삭제 실패(IOException)만 건너뛰는데, 프로파일러는 파일을 계속 열어 두지 않는다. 로그를 다시 확인하거나 다른 신호로 대체하는 경로는 없다.
- **호출/영향 범위:** `NewPath` ← `App.RunTransparentAsync`, `MainWindow.Start`, `LauncherCli` run. `ReadRunning` ← `HangulProcesses.GetState` ← `GetStateForPath`(투명 실행 사전·사후 판정, `ValidateTransparentState`), `GetState()`(GUI 상태 문구, 실행 거부 시 안내).
- **권장 수정 방향:** 정리 대상에서 살아 있는 프로세스의 로그를 뺀다. 예를 들어 같은 세션의 Hwp.exe PID와 시작 시각을 구하고, 로그 줄의 `[pid N]`과 시각을 대조해 일치하면 보존한다. 또는 메인 프로세스가 주기적으로 heartbeat 줄을 쓰게 한다. 문서를 넘기기만 하고 바로 끝나는 실행의 로그는 즉시 지워도 된다.
- **필요한 회귀 테스트:** 임시 폴더에 로그 201개를 만들고, 가장 오래된 로그에 현재 테스트 프로세스 PID의 `request-accepted`·`il-installed`·`compiled` 줄을 둔다. `Prune(maxFiles: 200)`을 실행한 뒤 그 파일이 남아 있어야 하고, 이 PID로 `ReadRunning`을 호출하면 `Applied`여야 한다.

### [ISSUE-002] 내보내기 시간 초과·취소 후 COM으로 띄운 한글이 남을 수 있다

- **위치:** [HwpxExport.cs:61-79](private/save-hook/core/HwpxExport.cs#L61-L79) `WaitForWorker`, [HwpxExport.cs:31-33](private/save-hook/core/HwpxExport.cs#L31-L33) watchdog, [HwpxExport.cs:170-219](private/save-hook/core/HwpxExport.cs#L170-L219) `ReadHwpData`
- **우선순위:** Medium
- **신뢰도:** Likely (코드 근거는 확정적이다. 한글 COM 서버의 종료 동작은 재현하지 못했다.)
- **문제:** 시간 초과(2분)나 [작업 취소] 때 `WaitForWorker`는 도우미 프로세스만 `Kill`한다. 한글 오토메이션 서버는 DCOM이 띄운 별도의 Hwp.exe다. 도우미의 자식 프로세스가 아니며, 코드 어디에서도 추적하거나 정리하지 않는다. 도우미 안의 watchdog도 `Environment.Exit(1)`로 끝나므로 `finally`의 `Quit()`이 실행되지 않는다.
- **발생 조건:** README가 안내하는 "파일 접근 승인" 창에 2분 안에 답하지 않거나, 그 사이 [작업 취소]를 누른 경우다. 이때 Hwp.exe는 `Open` 호출 안에서 모달 대화상자를 띄운 채 멈춰 있다. 클라이언트가 사라진 뒤에도 그 프로세스가 남을 가능성이 높다.
- **영향:** 남은 Hwp.exe는 화면에 창이 없고 프로파일러도 없다. 그러면 다음 문제가 생긴다.
  - `IsHangulRunningInSession`이 true가 되어 [한글 열기], 다음 내보내기, 업데이트 설치가 "한글을 닫으라"는 안내로 막힌다. 사용자가 닫을 창이 보이지 않는다.
  - 더블클릭은 `SomeUnhooked` 경고를 띄운다. 경고를 무시하고 열면 문서가 훅 없는 한글로 넘어가 HWPX로 저장될 수 있다.
  - 시간 초과 문구는 "다시 시도하세요"라고 안내하지만, 다시 시도하면 바로 `busy`가 된다.
- **근거:** `WaitForWorker`의 `catch (OperationCanceledException)` 블록은 `process.Kill()`만 호출한다. `ReadHwpData`가 COM 인스턴스의 프로세스 ID를 얻거나 기록하는 코드는 없다. 기존 테스트("export: cancellation terminates the isolated worker", "deadline terminates…")는 가짜 도우미로 도우미 종료만 확인한다.
- **반증 확인:** 런처 쪽 뮤텍스가 남는 문제는 없다. 버려진 뮤텍스는 `AbandonedMutexException`으로 회수된다. 원본과 출력 파일도 보존된다(`PublishHwp` 이전 단계). 남는 것은 Hwp.exe 프로세스 하나다. 한글이 클라이언트 연결이 끊긴 뒤 스스로 종료하도록 구현돼 있다면 문제가 사라진다. 이 동작은 확인하지 못했다.
- **호출/영향 범위:** `WaitForWorker` ← `HwpxExport.Export` ← `ExportAsync` ← `MainWindow.Export_Click`, CLI `export-hwp`. 남은 프로세스는 `IsHangulRunningInSession`(Launch, Apply, 내보내기)과 `GetState`/`GetStateForPath`(GUI 상태, 투명 실행)에 모두 영향을 준다.
- **권장 수정 방향:**
  - 도우미가 COM 생성 직전과 직후의 Hwp.exe PID 목록 차이로 오토메이션 서버 PID와 시작 시각을 응답 파일이나 별도 파일에 먼저 기록한다. 부모는 취소·시간 초과 때 그 프로세스를 PID와 시작 시각으로 확인한 뒤 종료한다.
  - watchdog은 `Environment.Exit` 전에 같은 정리를 시도한다.
  - 실패 문구에는 남은 한글을 작업 관리자에서 종료하라는 안내를 넣는다.
- **필요한 회귀 테스트:** 가짜 COM 서버 역할의 자식 프로세스를 따로 띄우고 그 PID를 기록하는 가짜 도우미를 만든다. `WaitForWorker`가 시간 초과로 끝난 뒤 기록된 서버 프로세스도 종료돼야 한다. PID가 재사용된 경우(시작 시각 불일치)에는 종료하지 않아야 한다.

### [ISSUE-003] 프로파일러 로그 줄이 동시 읽기와 겹치면 조용히 유실된다

- **위치:** [HwpSaveHookProfiler.cpp:46-73](private/save-hook/profiler/HwpSaveHookProfiler.cpp#L46-L73) `Log`, [RejitStatus.cs:95-144](private/save-hook/core/RejitStatus.cs#L95-L144) `ReadRunning` / `WaitAsync`
- **우선순위:** Low
- **신뢰도:** Likely (CRT와 .NET의 공유 모드 명세로 판단했다. 재현하지 못했다.)
- **문제:** 프로파일러는 `_wfopen_s(..., L"a+, ccs=UTF-8")`로 로그를 연다. MS 문서에 따르면 `_wfopen_s`로 연 파일은 공유되지 않는다. 런처는 `File.ReadAllLines`·`File.ReadLines`로 읽는다. 이 API는 `FileShare.Read`로 열기 때문에, 런처가 읽는 순간에는 프로파일러가 쓰기 위해 파일을 열 수 없다. 이때 `Log`는 아무것도 하지 않고 반환한다. 재시도도 없다.
- **발생 조건:** 투명 실행(150ms 주기, 12초), GUI 관찰(500ms 주기), 상태 조회(`ReadRunning`)가 파일을 여는 짧은 순간에 프로파일러가 상태 줄을 쓰는 경우다.
- **영향:**
  - `compiled` 줄이 사라지면 GUI가 "요청 접수"에 계속 머무른다.
  - 더 나쁜 경우는 `request-accepted` 뒤의 `failed` 줄이 사라지는 것이다. 그러면 실패한 한글이 `Pending`으로 판정되고, 투명 실행은 이 상태를 정상으로 보고 경고 없이 문서를 넘긴다. 이 제품이 막으려는 "모르는 사이 HWPX 저장"이 일어난다.
  - 다만 ReJIT 실패와 짧은 충돌이 겹쳐야 하므로 빈도는 낮다.
- **근거:** `Log`는 `_wfopen_s`가 실패하면 `return`한다. 런처가 읽는 쪽은 실패 시 `NotObserved`로 처리하고 다음 주기에 다시 읽으므로 읽기 쪽 유실은 없다. 문제는 쓰기 쪽만이다.
- **반증 확인:** 런처의 재시도는 읽기 실패만 보완한다. 프로파일러 쪽에는 유실을 감지할 수단(순번, 재시도)이 없다.
- **호출/영향 범위:** 모든 `LogRejitState` 호출 지점(`request-accepted`, `il-installed`, `compiled`, `failed`)과 `ReadStatus`를 쓰는 모든 상태 판정(`WaitAsync`, `ReadRunning` → `GetState`).
- **권장 수정 방향:** 프로파일러를 `_wfsopen(path, L"a+, ccs=UTF-8", _SH_DENYNO)`로 바꾸거나, `CreateFileW`에 `FILE_SHARE_READ | FILE_SHARE_WRITE`를 주고 `FILE_APPEND_DATA`로 쓴다. 공유 위반이 나면 짧게 재시도한다. 런처 쪽 읽기는 `FileShare.ReadWrite`로 연다.
- **필요한 회귀 테스트:** 한 프로세스가 `FileShare.Read`로 로그를 잡고 있는 동안 프로파일러 `Log`(또는 같은 공유 모드를 쓰는 테스트 헬퍼)가 줄을 추가한 경우를 만든다. 잠금을 풀면 그 줄이 파일에 있어야 한다. 프로브 빌드(`build-and-probe.ps1`) 단계에서 실행할 수 있다.

### [ISSUE-004] 커밋된 업데이트도 작업 폴더 정리 실패 시 실패로 보고된다

- **위치:** [UpdateTransaction.cs:75-92](private/save-hook/core/UpdateTransaction.cs#L75-L92) `Replace`, [UpdateTransaction.cs:164-171](private/save-hook/core/UpdateTransaction.cs#L164-L171) `Retire`, [App.xaml.cs:104-127](private/save-hook/gui/App.xaml.cs#L104-L127) `ApplyUpdate`
- **우선순위:** Low
- **신뢰도:** Likely (상태 전이는 코드로 확인했다. 발생 조건은 환경에 따라 다르다.)
- **문제:** 커밋 표식을 쓴 뒤의 `Retire`(`Directory.Move`)도 같은 `try` 안에 있다. 이름 변경이 실패하면 catch로 넘어가 `Recover`를 호출한다. 커밋 표식이 있으므로 롤백하지 않고 다시 `Retire`를 시도한다. 같은 이유로 또 실패하면 `"recovery-required"`와 "업데이트 실패… 자동 복구 실패" 문구를 돌려준다.
- **발생 조건:** 백신, 검색 인덱서, 동기화 클라이언트가 방금 만든 `.hwpsavehook-update\backup` 아래 파일을 공유 삭제 없이 잠시 잡고 있는 경우다.
- **영향:** 새 버전은 정상 설치됐는데 도우미가 경고 대화상자를 띄운다. `--relaunch` 조건(`applied`, `rolled-back`, `recovered`)에 맞지 않아 런처가 다시 열리지 않는다. 다음 시작 화면에도 "업데이트를 완료하지 못했습니다"가 표시된다. 데이터 손상은 없고, 다음 업데이트의 `Recover`가 남은 폴더를 정리한다.
- **근거:** `Replace`의 catch 필터에 `IOException`이 포함된다. `Recover`의 `rollback` 조건은 `!File.Exists(committed)`다. `Retire` 실패는 두 번 모두 그대로 전파된다.
- **반증 확인:** 커밋 이후라 롤백이 일어나지 않는 것은 확인했다. 데이터는 안전하다. 잘못되는 것은 상태 보고뿐이다. `HasPendingRecovery`는 커밋이 있으면 false이므로 다음 실행은 정상이다.
- **호출/영향 범위:** `Replace` ← `UpdateInstaller.Apply`, `ReplaceFiles`(테스트). 결과는 `WriteResult` → `ConsumeResult`(GUI 시작 문구)와 `ApplyUpdate` 재실행 판정으로 전달된다.
- **권장 수정 방향:** 커밋 표식을 쓴 뒤의 `Retire` 실패는 별도로 잡는다. 결과는 `"applied"`로 두고 남은 폴더는 다음 시작에 정리한다. `Retire` 안에서 이름 변경을 짧게 재시도하는 방법도 있다.
- **필요한 회귀 테스트:** `Replace` 성공 경로에서 커밋 직후 `backup` 아래 파일 하나를 `FileShare.Read`로 열어 둔다(테스트 훅이나 smoke 콜백 사용). 결과가 `"applied"`여야 하고, 설치 파일은 새 버전이어야 하며, `HasPendingRecovery`는 false여야 한다.

### [ISSUE-005] 업데이트 복구 대기 중 한글이 실행돼 있으면 더블클릭한 문서가 열리지 않는다

- **위치:** [App.xaml.cs:49-65](private/save-hook/gui/App.xaml.cs#L49-L65), [UpdateInstaller.cs:382-409](private/save-hook/core/UpdateInstaller.cs#L382-L409) `RecoverAfterParentExit`, [SaveHookLauncher.cs:436-453](private/save-hook/core/SaveHookLauncher.cs#L436-L453) `StartSingleInstance`
- **우선순위:** Low
- **신뢰도:** Confirmed (코드 흐름)
- **문제:** 업데이트가 중단돼 복구가 대기 중이면, `App_Startup`은 `--open`을 해석하기 전에 복구 도우미로 넘긴다. 복구는 `StartSingleInstance(IsHangulRunningInSession)` 안에서만 진행된다. 한글이 떠 있으면 `HangulAlreadyRunningException`이 나서 `"recovery-required"`가 되고, 재실행하지 않는다. 함께 넘긴 문서 인자는 버려진다. 표시되는 문구는 영어 하드코딩 문자열 `"Close the running Hangul instance before starting another."`다. 업데이트 적용(`Apply`) 중 한글이 실행돼 있는 경우에도 같은 영어 문구가 대화상자에 그대로 나온다.
- **발생 조건:** 업데이트가 중단된 뒤(전원 차단, 강제 종료) 사용자가 시작 메뉴로 한글을 열어 둔 채 문서를 더블클릭하는 경우다.
- **영향:** 사용자가 한글을 닫을 때까지 런처, 바로가기, 더블클릭으로 문서를 열 수 없다. 원인을 알기 어려운 영어 문구만 보인다. 한글을 닫으면 복구할 수 있다.
- **근거:** `App_Startup`의 분기 순서(`CanRelaunch` 검사가 `ParseOpenArgs`보다 먼저다), `ApplyUpdate`의 재실행 조건, `StartSingleInstance`의 예외 문자열.
- **반증 확인:** 한글이 프로파일러 DLL을 잡고 있으면 롤백할 수 없으므로, 실행 중 검사 자체는 타당하다. 문제는 문서 인자를 버리는 것과 안내 문구다. GUI의 `RunOperation`은 이 예외를 한국어 상태 문구로 바꾸지만, 업데이트 도우미 경로는 `result.Message`를 그대로 표시한다.
- **호출/영향 범위:** `App_Startup`(모든 실행 경로) → `LaunchRecoveryHelper` → `RecoverAfterParentExit`. `Apply`도 같은 예외 문자열을 그대로 보여 준다.
- **권장 수정 방향:** 업데이트 도우미에서 `HangulAlreadyRunningException`을 한국어 안내("한글을 모두 닫은 뒤 런처를 다시 실행하세요")로 바꾼다. 복구가 실패하면 넘겨받은 문서 경로를 대화상자에 표시하거나, 한글을 닫은 뒤 다시 시도하는 선택지를 준다. `StartSingleInstance`의 메시지 자체를 한국어로 바꾸는 방법도 있다.
- **필요한 회귀 테스트:** `isRunning`이 true를 돌려주는 가짜로 `RecoverAfterParentExit`에 해당하는 경로를 실행한다. 결과 문구에 영어 문자열이 없어야 하고, 결과 상태는 `recovery-required`여야 한다. 저널은 그대로 남아 다음 실행에서 복구할 수 있어야 한다.

---

## 5. Potential Functional Gaps

| 구분 | 내용 |
|---|---|
| Confirmed Gap | 업데이트 도우미(`update-*\helper`)와 복구 도우미(`recovery-*`) 폴더는 `PruneStaging`이 7일 뒤에 정리한다. 그런데 이 정리는 `Stage`(다음 업데이트 다운로드)에서만 호출된다. 업데이트가 없으면 남은 폴더가 계속 쌓인다. 크기가 작아 영향은 미미하다. |
| Confirmed Gap | 실제 한글 없이는 ReJIT 적용, COM 내보내기, 실제 업데이트 교체를 자동으로 검증할 수 없다. 181개 테스트는 판정 로직과 가짜 프로세스 수준까지만 다룬다. 문서(`VERSION-COMPATIBILITY.md`)에 수동 검증 항목으로 남아 있다. |
| Likely Gap | `updates/latest.json`의 `expires_at`는 서명 시점부터 1년이다(현재 2027-11-29). 매니페스트는 릴리스 태그 때만 다시 서명된다. 1년 동안 릴리스가 없으면 모든 설치본이 시작 시 "매니페스트가 만료됐습니다"를 표시하고 자동 업데이트가 멈춘다. 갱신 절차나 예약 워크플로가 없다. |
| Likely Gap | 투명 실행 상태 판정은 실행 중인 Hwp.exe에 이 런처의 프로파일러 DLL 이름이 있는지만 본다. DLL 경로는 확인하지 않는다(`HasModule`이 이름으로 비교). 다른 위치의 런처 사본이 띄운 한글도 "적용됨"으로 본다. 그 사본이 같은 빌드라면 결과는 같지만, 오래된 사본이면 판정과 실제 동작이 다를 수 있다. |
| 추정 | `GetState`의 `OtherInstallation` 판정은 대소문자만 무시한 문자열 비교다. 사용자가 8.3 짧은 이름, SUBST 드라이브, 정션 경로로 Hwp.exe를 지정하면, 같은 설치본인데도 "다른 한글이 실행 중"으로 판정돼 더블클릭이 거부될 수 있다. |
| 추정 | 원래 열기 명령이 `%1`을 따옴표 없이 쓰는 ProgId라면, 래퍼가 그 인자를 그대로 이어 받는다. Explorer가 공백 포함 경로를 여러 인자로 쪼개 넘기면, 래퍼가 각각을 따로 따옴표로 감싸 Hwp.exe에 전달하므로 문서를 열지 못할 수 있다. 한글 2022 기본 명령은 `"%1"`로 보여 해당하지 않을 가능성이 높다. |

---

## 6. Documentation Mismatches

- **코드 주석과 동작 불일치:** [RejitStatus.cs:41](private/save-hook/core/RejitStatus.cs#L41) `Prune`의 "실행 중인 한글이 쓰고 있는 파일은 건너뛴다"는 실제와 다르다(ISSUE-001).
- **README 업데이트 FAQ:** "복구에 실패하면 도우미가 오류와 작업 경로를 표시합니다"는 `Replace`의 실패 경로에서만 맞다(`복구 작업 폴더 {work}` 포함). 시작 시 복구 도우미(`RecoverAfterParentExit`)는 `error.Message`만 표시하므로, `MoveFileEx` 실패처럼 경로가 없는 메시지에서는 작업 경로가 나오지 않는다.
- **README 업데이트 FAQ:** "시작할 때 GitHub의 업데이트 정보를 확인"은 대체로 맞다. 다만 직전 업데이트 결과를 표시하는 시작에서는 `Window_Loaded`가 확인을 건너뛴다. 기능상 영향은 작다.
- **저장소 규칙 문서:** 이 감사 요청이 참조한 `CLAUDE.md`·`AGENTS.md`는 저장소에 없다.
- 그 밖의 README·`docs/BUILD.md` 설명(설정 위치, 연동 대상 확장자, 해제 시 소유권 확인, 내보내기 보존 동작, `--smoke` 범위, 서명 형식)은 코드와 일치한다.

---

## 7. Recommended Fix Plan

### Phase 1 — Immediate

1. **ISSUE-001:** `RejitLog.Prune`에서 살아 있는 Hwp.exe(PID와 시작 시각 일치)의 로그를 보존한다. 문서를 넘기고 바로 끝난 실행의 로그는 바로 정리해 쌓이지 않게 한다.
2. **ISSUE-003:** 프로파일러 로그를 공유 가능한 모드(`_wfsopen` + `_SH_DENYNO` 또는 `CreateFileW`의 공유 플래그)와 재시도로 쓴다. 런처는 `FileShare.ReadWrite`로 읽는다. `failed`가 유실되면 실패가 "대기 중"으로 보이는 안전 문제이므로 우선한다.
3. **ISSUE-002:** 오토메이션 서버 PID를 기록하고, 취소·시간 초과·watchdog 때 PID와 시작 시각을 확인한 뒤 정리한다.

### Phase 2 — Stability

4. **ISSUE-004:** 커밋 이후 `Retire` 실패를 성공으로 처리하고, 남은 폴더는 다음 시작에 정리한다.
5. **ISSUE-005:** 업데이트·복구 도우미의 영어 예외 문구를 한국어 안내로 바꾸고, 복구 실패 시 문서 인자 처리를 개선한다.
6. 매니페스트 만료 전에 다시 서명하는 절차나 예약 워크플로를 추가한다(Gap).
7. 모든 시작 경로에서 `PruneStaging`을 실행해 도우미 폴더가 쌓이지 않게 한다(Gap).

### Phase 3 — Structural

8. 실행 상태 판정을 "로그 파일 존재"에 기대지 않게 한다. 예를 들어 프로파일러가 프로세스별 이름 있는 이벤트나 공유 메모리로 상태를 노출하면 로그 정리, 유실, PID 재사용 문제를 함께 줄일 수 있다.
9. `GetState`의 경로 비교를 정규화된 실제 경로(`GetFinalPathNameByHandle`) 기준으로 바꾼다.
10. 한글 실기 검증(ReJIT, 내보내기, 업데이트 중단)을 체크리스트 기반의 반자동 스크립트로 묶는다.

---

## 8. Test Recommendations

| 유형 | 입력 조건 | 기대 결과 |
|---|---|---|
| Unit (ISSUE-001) | 로그 201개. 가장 오래된 파일에 현재 PID와 현재 시각의 `request-accepted`·`il-installed`·`compiled` 줄. `Prune(maxFiles: 200)` | 그 파일이 남는다. `ReadRunning(현재 프로세스, token)` == `Applied`. 다른 오래된 파일은 지워진다 |
| Unit (ISSUE-001) | 같은 조건에서 PID는 같지만 줄의 시각이 현재 프로세스 시작보다 이전(PID 재사용) | 보존 대상이 아니므로 지워진다 |
| Integration (ISSUE-003) | 리더가 `FileShare.Read`로 로그를 연 상태에서 프로파일러와 같은 공유 모드로 한 줄 추가, 리더 해제 | 파일에 줄이 존재한다. 런처의 `ReadStatus`가 그 상태를 반환한다 |
| Concurrency (ISSUE-003) | 쓰기 스레드가 상태 줄 1,000개를 쓰는 동안 150ms마다 `File.ReadAllLines` | 1,000줄이 모두 기록된다 |
| Integration (ISSUE-002) | 가짜 도우미가 "서버" 자식 프로세스 PID를 기록한 뒤 대기. `WaitForWorker(timeout: 100ms)` | 도우미와 기록된 서버 모두 종료된다. `IOException` 메시지가 반환된다 |
| Integration (ISSUE-002) | 위와 같고 서버 PID의 시작 시각이 기록과 다름 | 서버를 종료하지 않는다 |
| Regression (ISSUE-004) | `ReplaceFiles` 성공 경로의 smoke 콜백에서 `work\backup` 안 파일을 열어 두고, 반환 후 해제 | 결과 `applied`. 설치 파일은 새 버전. `HasPendingRecovery` false. 다음 `Recover` 호출이 남은 폴더를 정리한다 |
| Regression (ISSUE-005) | 저널만 있고 커밋이 없는 설치 폴더 + `isRunning = () => true` | 결과 `recovery-required`, 한국어 안내, 저널 보존. 이후 `isRunning = false`로 호출하면 `rolled-back` |
| E2E (핵심 흐름, 수동) | 한글 2022 교육기관용: 더블클릭으로 첫 실행 → 저장 → 두 번째 문서 더블클릭 → 저장 | 두 문서 모두 HWP 5. 두 번째 실행에서 경고 없음 |
| E2E (ISSUE-001, 수동) | 한글을 켠 채 바로가기로 210번 실행(스크립트) → 문서 더블클릭 | 경고 없이 열린다(수정 후). 현재는 확인 대화상자가 뜬다 |
| E2E (ISSUE-002, 수동) | 내보내기 중 파일 접근 승인 창에서 [작업 취소] | 작업 관리자에 Hwp.exe가 남지 않는다. 바로 다음 내보내기가 `busy` 없이 진행된다 |
| E2E (업데이트, 수동) | 도우미가 백업을 마친 직후 프로세스를 강제 종료 → 런처 실행 | 복구 도우미가 이전 설치를 복원하고 런처가 다시 열린다 |
| Platform-specific | `TEMP`가 8.3 경로인 계정, 비ASCII 사용자 이름, OneDrive 리디렉션 바탕화면 | 내보내기 도우미의 경로 검사 통과, 바로가기 생성·판정 정상 |
| Platform-specific | 설치 폴더가 SUBST 드라이브나 정션 아래 | 더블클릭이 `OtherInstallation`으로 거부되지 않는다(정규화 후) |

---

## 9. Final Assessment

| 항목 | 평가 | 근거 |
|---|---|---|
| Functional Correctness | **Good** | 탐지, 계획, 실행, 연동, 업데이트, 내보내기의 주 흐름이 의도대로 구현돼 있다. 새로 찾은 문제는 장기 사용이나 중단 같은 경계 조건이다. |
| Runtime Stability | **Acceptable** | 뮤텍스, 잠금, 시간 제한이 갖춰져 있다. 다만 로그 정리로 인한 오경보(ISSUE-001)와 내보내기 후 남는 한글(ISSUE-002)이 장시간·중단 시나리오에서 사용성을 떨어뜨린다. |
| Data Integrity | **Good** | 업데이트는 저널과 백업으로 롤백할 수 있다. 연동 해제는 소유권을 확인한다. 내보내기는 덮어쓰지 않는다. 데이터 손상 경로를 찾지 못했다. |
| Error Resilience | **Acceptable** | 예외 경계는 넓게 잡혀 있다. 하지만 커밋된 업데이트를 실패로 보고하거나(ISSUE-004) 영어 문구를 노출하는(ISSUE-005) 등 보고가 부정확한 곳이 있다. |
| Cross-platform Robustness | **Acceptable** | 설계상 Windows 전용이다. Windows 안에서도 경로 정규화(8.3, SUBST, 정션)는 문자열 비교에 머문다(추정). |
| Test Confidence | **Acceptable** | 181/181 통과. 업데이트 트랜잭션, 서명, 연동 소유권까지 단위·통합 테스트가 있다. 반면 실제 한글, COM, 프로파일러 로그 동시성, 장기 로그 정리는 자동 테스트 밖이다. |

**실제로 먼저 수정할 문제 3개**

1. **[ISSUE-001]** 실행 중인 한글의 로그를 정리 대상에서 뺀다. 오래 켜 둔 한글에서 더블클릭할 때마다 뜨는 오경보를 없앤다.
2. **[ISSUE-003]** 프로파일러 로그를 공유 모드로 쓰고 재시도한다. `failed` 유실로 실패한 한글이 정상으로 보이는 경로를 막는다.
3. **[ISSUE-002]** 내보내기 취소·시간 초과 때 COM으로 띄운 Hwp.exe를 확인한 뒤 정리한다. 보이지 않는 한글이 이후 작업을 막지 않게 한다.

---

## 10. 조치 결과 (v1.4.1)

이 보고서의 제안을 v1.4.1에 반영했다. `Build-Local.ps1` 전체(x86 프로파일러 빌드, 배포 DLL 프로브 `RESULT: PASS`, GUI 게시, CLI 빌드)와 테스트 **199/199 통과**를 확인했다. 실제 한글에서의 확인 항목은 [실기 검증 체크리스트](docs/MANUAL-VERIFICATION.md)로 옮겼다.

| 항목 | 조치 | 회귀 테스트 |
|---|---|---|
| ISSUE-001 | `RejitLog.Prune`이 같은 세션에서 실행 중인 Hwp.exe의 PID·시작 시각과 맞는 로그를 보존한다. 문서를 기존 창으로 넘기고 끝난 `--open` 실행의 로그는 즉시 지운다. | 실행 중 로그 보존, PID 재사용 로그 삭제, 시작 시각 미확인 시 보존, 보존 로그의 `Applied` 판정, 전달 실행 로그 삭제 |
| ISSUE-002 | 내보내기 도우미가 COM 생성 전후 Hwp.exe 목록 차이로 오토메이션 서버(정확히 하나일 때만)의 PID·시작 시각을 `Open` 전에 기록한다. 부모는 결과가 `ok`가 아니면(취소·시간 초과·비정상 종료) 그 프로세스를 확인 후 종료한다. watchdog도 종료 전에 정리한다. | 모호한 목록 미기록, 단일 서버 기록, PID 재사용 시 미종료, 기록된 프로세스 종료, 기록 없음 |
| ISSUE-003 | 프로파일러 로그를 `_wfsopen(..., _SH_DENYNO)`로 열고 실패하면 5ms 간격으로 최대 20회 재시도한다. 런처는 `FileShare.ReadWrite | Delete`로 읽는다. | 읽는 중 추가 쓰기 가능, 쓰는 중 읽기 가능 (프로파일러 자체는 배포 DLL 프로브로 빌드·로드 확인) |
| ISSUE-004 | 커밋 후 `Retire` 실패는 결과를 바꾸지 않는다(`applied`). `Retire`는 이름 변경을 짧게 재시도한다. GUI 시작 시 `CleanupCommitted`가 남은 작업 폴더를 정리한다. | 백업 파일을 잡은 채 커밋 → `applied`·복구 대기 없음, 시작 정리로 폴더 제거 |
| ISSUE-005 | `StartSingleInstance` 문구를 한국어로 바꿨다. 복구 도우미는 한글 실행 중이면 열려던 문서를 표시하고 [확인]으로 다시 시도한다. 성공하면 그 문서로 런처를 다시 연다. 복구 실패 문구에 작업 폴더 경로를 넣었다. | 단일 실행 거부 문구 한국어 확인 |
| Gap: 도우미 폴더 누적 | GUI 시작 시 `PruneStaging`을 실행한다(7일 경과·lease 확인). | 기존 스테이징 정리 테스트 |
| Gap: 매니페스트 만료 | `.github/workflows/renew-manifest.yml`이 매월 만료 90일 전부터 같은 릴리스 ZIP의 해시를 확인하고 다시 서명해 main에 게시한다. | 워크플로(수동 `force` 실행 지원) |
| Gap: 프로파일러 경로 | 로드된 모듈의 경로가 이 런처의 DLL과 같은 파일이거나 내용이 같을 때만 "적용됨"으로 본다. | `FileIdentity` 테스트 |
| 추정: 경로 정규화 | `OtherInstallation` 판정을 볼륨 일련번호·파일 인덱스 비교로 바꿨다. | 다른 표기 같은 파일, 별도 파일, 없는 경로 |
| 추정: 따옴표 없는 `%1` | 래퍼 명령에서 단독 `%1`·`%L`을 `"%1"`로 감싼다. 연동을 켜 둔 사용자는 런처·`--open` 실행 때 자동 복구가 이전 버전의 따옴표 없는 래퍼 명령도 다시 쓴다. | `%1`·`%L`·`%10`·`%1x` 변환 |
| 문서 | `Prune` 주석, README·BUILD·`updates/README.md`의 업데이트·로그·내보내기 설명, 직전 업데이트 결과 표시 후에도 새 버전 확인(문구는 유지). | — |

**v1.4.2 후속 조치**

| 항목 | 조치 | 회귀 테스트 |
|---|---|---|
| 따옴표 없는 `%1` 기존 연동 | `CommandNeedsRepair`가 이 런처로 감쌌지만 따옴표 없는 `%1`·`%L`이 남은 명령을 복구 대상으로 본다. 다시 켜지 않아도 런처·`--open` 실행 때 갱신된다. | 미연동·구버전 래퍼는 복구, 현재 래퍼·다른 위치 런처는 유지, 재작성 후 재복구 없음 |
| 업데이트 실패 후 런처가 닫힌 채 남음 | 파일 교체 전 실패(`failed`)이고 이전 런처가 이미 종료됐으면 기존 런처를 다시 연다. 이전 런처가 살아 있거나 복구 대기 중이면 열지 않는다. | `IsProcessRunning`의 실행 중·PID 재사용·종료 판정 |

**보류한 항목 — Phase 3 #8 (상태 판정을 로그 대신 프로세스 간 신호로 바꾸기).** 이 변경은 프로파일러와 런처 사이의 프로토콜을 새로 만드는 일이다. 그런데 실제 한글에서 ReJIT 경로를 검증할 수 없는 환경이라, 이번에는 로그 경로의 신뢰성(ISSUE-001·003)을 보강하는 데서 멈췄다. 실기 검증 환경에서 따로 진행할 것을 권한다.
