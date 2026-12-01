# Project Audit

추가 감사 기준일은 2026-11-30 KST다. 대상은 `main`의 `67ee920`, 제품 v1.4.3, 앞선 감사 조치를 적용한 현재 작업 트리다. 이번 감사는 실행·진단·서명 경로를 중심으로 범위를 넓혔다. 업데이트 롤백, 파일 연결 복원, 직접 지정 경로 처리, 내보내기 임시 파일 정리, 다운로드 재시도, 매니페스트 버전 역행 차단의 조치는 앞선 보고서에 기록돼 있다. [전체 감사](PROJECT_AUDIT.md) · [이전 후속 감사](PROJECT_AUDIT_2.md)

**후속 구현.** 아래 이슈는 감사 시점의 동작을 기록한다. 이후 ISSUE-001~003을 수정하고, 키 생성의 동시 쓰기 방지와 C#·Python의 형식 판정 기준 정렬을 추가했다. Release 자체 테스트 237개, WPF 시작 검사, CLI `list`·`inspect`, Python HWPX 샘플 및 두 워크플로의 게시 전 검증 순서를 로컬에서 확인했다. 실제 GitHub 게시와 느린 공유 폴더·한글 실행은 수동 검증에 남았다. [수동 검증](docs/MANUAL-VERIFICATION.md)

최종 로컬 검증에서 `Build-Local.ps1`로 Release 배포 폴더를 다시 만들었다. 자체 테스트 237개, 배포용 x86 DLL의 CLR 로드 검사, 배포 폴더의 `HwpSaveHook.exe --smoke`가 통과했다. [빌드 가이드](docs/BUILD.md)

## 1. Executive Summary

**이번 범위의 전체 위험도는 중간이다.** 소스와 테스트에서 세 가지 추가 결함을 확인했다. 자동 업데이트의 서명 검증은 정상적으로 거부하므로, 배포 도구에서 잘못된 입력을 성공으로 처리한 경우 자동 업데이트가 중단될 수 있다.

| 순서 | 문제 | 우선순위 / 신뢰도 |
| --- | --- | --- |
| 1 | 서명 CLI가 클라이언트에서 사용할 수 없는 매니페스트를 성공으로 기록할 수 있다. | High / Confirmed |
| 2 | 투명 실행과 형식 검사는 느린 파일 I/O로 UI가 멈출 수 있고, CLI 진단은 제한 시간이 끝난 구간 밖에서 파일을 다시 읽는다. | Medium / Confirmed |
| 3 | 이미 종료된 프로세스가 남긴 적용 로그로 실행 성공을 보고할 수 있다. | Medium / Confirmed |

사용자 문서 손상·유실은 확인되지 않았다. 영향은 업데이트 전달 실패, 런처 응답 지연, 실행 결과 오판이다. 가장 먼저 배포를 시작하기 전에 제품 공개키와 제품 검증기로 매니페스트를 확인하는 경계를 둔다.

## 2. Project Understanding

HwpLegacySave는 Windows의 한글 실행 파일을 찾고, 지원 대상의 저장 동작에 x86 CLR 프로파일러를 연결한다. GUI는 WPF/.NET Framework 4.8, CLI는 .NET 10 Windows를 사용한다. 사용자 설정과 실행 로그는 로컬 파일로 관리하며, 런처와 탐색기 연동에는 Windows 레지스트리와 셸이 관여한다. 이 범위의 외부 경계는 파일시스템·UNC 경로·CLR과 GitHub 릴리스다. DB나 마이그레이션은 없다.

| 진입점 | 이번에 추적한 흐름 |
| --- | --- |
| 탐색기·바로가기 | `App_Startup --open → RunTransparentAsync → ResolveLaunchPath → CreatePlan → LaunchTransparent → WaitAsync` → 실행 또는 경고 |
| 실행·진단 CLI | `LauncherCli.Run → FindPreferred / ListInstallations / Inspect → TryHashFile / HwpBuildInspector.Inspect` → JSON 결과, `launch`는 자식 시작과 ReJIT 상태 관찰까지 진행 |
| 실행 상태 | x86 프로파일러 `RequestOnWorker / GetReJITParameters / ReJITCompilationFinished` → 파일 로그 → `RejitLog.WaitAsync` 또는 `HangulProcesses.GetState → ReadRunning` → 현재 상태 표시 또는 문서 전달 판단 |
| 저장 형식 검사 | `MainWindow.Verify_Click → SavedFileInspector.Inspect` → OLE 구조적 저장소 또는 ZIP 확인 → 후보 표시. 개발용 `tools/inspect_format.py`도 별도로 판정 |
| 릴리스·매니페스트 갱신 | GitHub Actions → `UpdateCommands.Sign` → ZIP 해시와 서명 JSON → 릴리스·main 게시 → 런처 `UpdateInstaller.Check → UpdateManifestVerifier.Verify` → 버전 안내 또는 오류 |

## 3. Audit Coverage & Limitations

- README, 빌드 및 수동 검증 안내, 제품 버전과 프로젝트 대상 프레임워크, 두 게시 워크플로, 이전 감사 결과를 확인했다. 저장소 루트에 `CLAUDE.md`와 `AGENTS.md` 파일은 없었으며 세션의 작업 규칙을 적용했다. [README](README.md) · [빌드](docs/BUILD.md) · [수동 검증](docs/MANUAL-VERIFICATION.md)
- 소스 탐색은 CodeGraph MCP `codegraph_explore`를 우선 사용했다. `GetState → ReadRunning` 호출 경로, `WaitAsync`의 GUI·CLI·투명 실행 호출자, `CreatePlan`과 `InspectWithTimeoutAsync`의 범위, `InspectZip`의 호출자, `Sign`과 제품 검증 로직을 확인했다. 그래프가 생략한 분기, WPF 이벤트 연결과 YAML 게시 순서는 직접 읽었다.
- Windows ARM64에서 기존 복원 자산으로 Release CLI를 다시 빌드했다. 경고·오류 0개로 빌드됐고 자체 테스트 **224/224**가 통과했다.
- 임시 파일과 일회성 .NET 프로세스로 종료 이후 `Applied` 반환을 재현했다. 합성 HWPX 하나에 대해 C#과 Python의 판정 차이도 재현했다. `https://`의 접두사 검사와 절대 URI 검사 차이는 로컬에서 확인했다.
- 이상 입력을 서명 CLI에서 제품 검증기까지 연결하려던 별도 명령은 실행 정책에 차단됐다. 서명 결함의 근거는 소스 흐름과 분리한 URI 검사다. 실제 서명 키, GitHub 게시, 실제 한글 시작·저장, 탐색기, 느린 UNC, 물리 x64 환경은 이번에 시험하지 않았다. 프로파일러의 CLR 내부 동작은 호출 관계와 로그 계약을 검토했다.

## 4. High-Risk Issues

경로는 별도 표시가 없으면 `private/save-hook/` 기준이다.

### [ISSUE-001] 서명 성공한 매니페스트를 제품 업데이트가 거부할 수 있다

- **위치** `launcher/Program.cs`의 `UpdateCommands.Sign`(467행), `core/Update/UpdateManifest.cs`의 `Verify`(42행), 릴리스·갱신 워크플로.
- **우선순위** High
- **신뢰도** Confirmed
- **문제** 서명기는 HTTPS 접두사만 검사하고 ZIP 바이트 길이와 제품 최대 크기를 비교하지 않는다. 가져온 개인키가 배포 제품에 고정된 공개키와 쌍을 이루는지도 확인하지 않는다. 클라이언트에는 모두 수락 조건이다.
- **발생 조건** 빈 파일이나 최대 크기를 넘는 파일 또는 절대 URI로 해석할 수 없는 주소를 전달한다. 또는 릴리스 Secret에 제품 공개키와 다른 유효한 키가 등록된다.
- **영향** 배포 작업이 성공으로 진행돼도 설치된 클라이언트가 새 버전 확인을 거부할 수 있다. 일반 실행과 수동 다운로드는 가능하다. 정상 워크플로가 ZIP을 생성하고 고정 형식 URL을 조합하므로 크기·주소의 일부 이상 입력은 주로 수동 명령에서 현실적이다. 잘못된 키는 두 게시 경로에 영향이 있다.
- **근거** `Sign`은 URL 접두사 확인, 키 가져오기, 바이트 읽기, 서명 및 출력으로 이어진다. `https://`는 접두사 검사를 통과했으며 같은 호스트의 절대 URI 검사는 실패했다. 클라이언트는 고정된 제품 공개키, 절대 HTTPS URI, 양수 및 최대 크기 조건을 검사한다.
- **반증 확인** 릴리스는 GUI 시작과 태그를 확인하고 갱신은 ZIP 해시를 대조한다. 이전 버전 게시 차단은 버전 순서를 비교한다. 기존 서명 테스트는 생성한 키에 해당하는 공개키로 정상 매니페스트를 확인한다. 어느 경로도 게시 직전 결과를 제품에 내장된 공개키로 확인하지 않는다.
- **호출/영향 범위** 두 Actions 워크플로 → `LauncherCli.Run → UpdateCommands.Run → Sign`. 제품 측은 `UpdateInstaller.Check`와 교체 전 검증에서 `UpdateManifestVerifier.Verify`를 사용한다.
- **권장 수정 방향** URL·크기 검증을 공용화하고, 두 게시 작업에서 결과를 해당 배포 제품의 공개키와 동일한 검증기로 검사한다. 검증 실패 시 릴리스 파일 또는 main 매니페스트가 바뀌기 전에 중단한다. 일반 개발용 키 생성은 유지한다.
- **필요한 회귀 테스트** 빈 ZIP, 한도 초과 파일, `https://`, 제품 키와 다른 시험 키는 게시를 차단한다. 호환되는 시험 키와 정상 패키지는 생성·검증을 통과한다. 만료 연장에도 동일한 검증을 적용한다. [서명](private/save-hook/launcher/Program.cs#L467) · [검증](private/save-hook/core/Update/UpdateManifest.cs#L42) · [릴리스](.github/workflows/release.yml#L49) · [갱신](.github/workflows/renew-manifest.yml#L55)

### [ISSUE-002] 일부 진입점이 파일 입출력을 응답 시간 제한 밖에서 수행한다

- **위치** `gui/App.xaml.cs`의 `RunTransparentAsync`(154행), `gui/MainWindow.xaml.cs`의 `Verify_Click`(712행), `launcher/Program.cs`의 `ListInstallations`(303행)·`Inspect`(367행).
- **우선순위** Medium
- **신뢰도** Confirmed
- **문제** 투명 실행의 15초 작업은 경로 확인까지만 감싼다. 다음 `CreatePlan`은 WPF 호출 흐름에서 동기식 파일 해시·검사를 수행한다. 형식 확인 버튼도 문서 읽기와 OLE/ZIP 검사를 UI 스레드에서 처리한다. CLI `list`·`inspect`는 경로 확인을 마친 뒤 파일을 제한 시간 밖에서 다시 읽는다.
- **발생 조건** 공유 폴더 또는 이동식 드라이브에서 파일 경로 확인은 반환됐으나 해시, 파일 본문 또는 ZIP 중앙 디렉터리 읽기가 지연된다. 런처는 경로 붙여넣기와 파일 선택을 허용한다.
- **영향** 문서 더블클릭이 오류 없이 지연될 수 있고, 열린 WPF 창은 형식 확인 중 입력에 응답하지 못할 수 있다. 진단 CLI를 호출하는 자동화도 자체 제한이 없으면 대기한다. 이 감사에서 실네트워크 지연 시간은 측정하지 않았다.
- **근거** 세 경로의 호출 컨텍스트와 제한 시간 범위를 소스에서 확인했다. `TryHashFile`과 형식 판독은 동기 파일 작업이며 별도의 전달 제한을 받지 않는다.
- **반증 확인** 메인 창의 한글 실행과 CLI `plan/launch`는 계획 작성도 `InspectWithTimeoutAsync` 안에 둔다. 해당 보호는 다른 진입점에 전파되지 않는다. 예외 처리와 `TryHashFile`의 실패 반환은 쓰레드가 I/O에서 반환한 뒤에 동작한다.
- **호출/영향 범위** `--open → CreatePlan → TryHashFile / HwpBuildInspector.Inspect`, `Verify_Click → SavedFileInspector.Inspect`, `list / inspect → TryHashFile / HwpBuildInspector.Inspect`.
- **권장 수정 방향** 한 진입점의 경로 조회와 상세 판독을 같은 제한 작업에 포함하고, WPF의 형식 확인을 취소 가능한 백그라운드 작업으로 옮긴다. 차단된 Windows I/O가 늦게 끝나더라도 결과나 설정을 뒤늦게 갱신하지 않도록 한다.
- **필요한 회귀 테스트** 경로 확인은 성공하고 첫 본문 읽기에서 정지하는 대역을 사용한다. UI 입력을 유지하며 제한 시간을 표시하고, CLI는 정의한 오류 상태로 종료한다. 원래 작업이 늦게 풀려도 완료 결과를 적용하지 않는다. [투명 실행](private/save-hook/gui/App.xaml.cs#L161) · [형식 확인](private/save-hook/gui/MainWindow.xaml.cs#L712) · [CLI 진단](private/save-hook/launcher/Program.cs#L303)

### [ISSUE-003] 종료된 한글을 실행 성공으로 판정할 수 있다

- **위치** `core/Execution/RejitStatus.cs`의 `WaitAsync`(208행), `gui/MainWindow.xaml.cs`의 `ObserveCompilation / ShowRejitStatus`(612행, 635행), `gui/App.xaml.cs`의 투명 실행, CLI `LauncherCli.Run`.
- **우선순위** Medium
- **신뢰도** Confirmed
- **문제** `WaitAsync`는 로그에서 `Applied`를 읽으면 `process.HasExited`를 확인하기 전에 반환한다. 현재 실행이 가능한 상태와 종료 전에 적용됐던 이력이 같은 값으로 전달된다.
- **발생 조건** 대상이 IL 설치와 컴파일 로그를 쓴 뒤 런처가 다음 번 읽기를 하기 전에 종료된다. 정상 종료나 오류 종료 모두 해당할 수 있다.
- **영향** GUI가 이미 끝난 프로세스를 적용된 상태로 표시할 수 있고, CLI가 성공 코드와 `applied`를 반환할 수 있다. 투명 실행은 `ProcessExited`일 때 하는 기존 창으로의 전달 여부 확인을 건너뛸 수 있다.
- **근거** 종료 완료를 확인한 임시 .NET 자식과 해당 PID·토큰을 담은 합성 적용 로그를 실제 `WaitAsync`에 전달했다. `HasExited=True` 상태에서 `Applied`가 반환됐다.
- **반증 확인** PID·토큰과 IL 설치·컴파일 순서 검사는 과거 적용 로그의 의미를 확인한다. 현재 살아 있는지는 증명하지 않는다. `HangulProcesses.GetState`는 실행 중인 프로세스의 별도 경로이며, CLI와 투명 실행의 시작 성공 분기를 보완하지 않는다.
- **호출/영향 범위** 네이티브 콜백 → 로그 → `WaitAsync` → 메인 창·CLI·투명 실행. 기존 창의 별도 상태 조회에는 같은 재현을 적용하지 않았다.
- **권장 수정 방향** 종료가 관찰되면 실행 결과는 `ProcessExited`로 처리한다. 과거 ReJIT 적용 이력과 오류가 필요하면 진단 필드로 보존하고 투명 실행의 전달 확인은 유지한다.
- **필요한 회귀 테스트** 적용 로그 직후 종료, 적용 후 생존, 적용 로그 없이 종료를 각각 검사한다. 기존 창에 정상 전달된 경우와 전달 증거 없이 종료된 경우도 나눠 결과와 경고를 확인한다. [관찰 루프](private/save-hook/core/Execution/RejitStatus.cs#L208) · [GUI 상태](private/save-hook/gui/MainWindow.xaml.cs#L635) · [투명 실행](private/save-hook/gui/App.xaml.cs#L226)

## 5. Potential Functional Gaps

- **Confirmed Gap — 형식 판정 기준이 도구마다 다르다.** ZIP의 `mimetype`에 UTF-8 BOM을 넣은 동일한 합성 파일을 C#은 `HwpxCandidate`, Python은 `zip_candidate`와 종료 코드 6으로 판정했다. C#은 BOM을 인식하는 `StreamReader`를 사용하고 Python은 바이트를 직접 비교한다. 양쪽에서 같은 판정 규칙과 샘플을 공유할 수 있다. 이 차이만으로 해당 파일의 한글 호환성은 판정하지 않았다. [C#](private/save-hook/core/Inspection/SavedFileInspector.cs#L147) · [Python](tools/inspect_format.py#L30)
- **Likely Gap — 개발용 서명 키를 같은 경로에 동시에 만들 때의 배타성.** `update-keygen`은 `File.Exists` 후 일반 덮어쓰기 가능 쓰기를 한다. 동시 호출이 모두 존재 확인을 통과하면 출력이 충돌할 수 있다. 임시 경로의 반복 실행에서 기존 파일을 보호하는 순차 테스트는 통과했다. 동시 경합은 실행하지 않았다. [키 생성](private/save-hook/launcher/Program.cs#L455)

## 6. Documentation Mismatches

- README는 적용 성공 표시가 현재 실행 중인 프로세스의 상태라고 설명한다. 종료된 자식의 적용 이력이 성공으로 표시되는 조건이 있다(ISSUE-003). [README](README.md#L87)
- 빌드 문서는 CLI에서 `process-exited`를 실패 종료 코드 5의 범주로 문서화한다. ReJIT 적용 로그를 남긴 뒤 이미 종료된 경우 현재 상태 확인이 생략되어 이 결과가 누락될 수 있다(ISSUE-003). [CLI 안내](docs/BUILD.md#L75)

## 7. Recommended Fix Plan

### Phase 1 — Immediate

- 제품과 같은 방식으로 매니페스트를 검증하는 단계를 릴리스 생성과 갱신 게시보다 앞에 추가한다. 서명 도구와 클라이언트의 URL·크기 조건도 일치시킨다.

### Phase 2 — Stability

- 투명 실행·형식 확인·CLI 진단의 파일 I/O를 제한 경계에 넣는다.
- ReJIT 이력과 현재 프로세스 생존 상태를 분리하고 GUI·CLI의 실행 결과를 정리한다.

### Phase 3 — Structural

- 형식 검사기 양쪽에서 공유하는 후보 판정 입력을 마련한다. 개발용 키 생성의 배타적 파일 생성을 검증한다.

## 8. Test Recommendations

| 유형 | 입력과 기대 결과 |
| --- | --- |
| Unit | 빈 패키지, 64 MiB 초과, 호스트 없는 HTTPS URL은 서명·검증에서 동일하게 거부된다. |
| Integration | 정상 및 다른 시험 키로 생성된 매니페스트를 배포 검증 단계에 투입한다. 다른 키의 결과는 릴리스 생성과 main 변경 전에 실패한다. |
| End-to-End | 시험 공유 경로에서 경로 조회를 통과시킨 뒤 본문 읽기를 지연시킨다. 파일 선택 및 UI 상호작용은 유지되고 바로가기와 CLI의 상태가 제한 시간 안에 정리된다. |
| Regression | 종료된 자식의 로그에 대상 적용 기록이 있어도 현재 실행 결과는 종료다. 살아 있는 자식과 기존 창으로 전달된 문서는 각각 정상 상태를 표시한다. |
| Concurrency | 동일한 신규 임시 경로에 키 생성 명령을 동시에 실행한다. 성공한 한 호출의 공개키가 최종 파일과 일치하고 다른 호출은 기존 파일을 보존한다. |
| Platform-specific | Windows x64·ARM64에서 UNC·로컬 경로와 잠긴 파일을 검증한다. Python과 C#은 동일한 BOM·중복 ZIP 항목 샘플에서 합의된 후보 판정을 반환한다. |

## 9. Final Assessment

| 항목 | 평가 | 근거 |
| --- | --- | --- |
| Functional Correctness | Needs Work | 실행 성공과 제품이 수락하는 서명의 계약이 일부 진입점에서 불일치한다. |
| Runtime Stability | Needs Work | 동기 파일 I/O가 CLI의 제한과 WPF의 응답성을 벗어나는 경로가 있다. |
| Data Integrity | Acceptable | 이번 범위에서 문서 유실은 확인되지 않았다. 업무 진단과 업데이트 상태의 정확성에 영향이 있다. |
| Error Resilience | Needs Work | 클라이언트는 잘못된 서명을 거부하지만 배포 전 차단과 자식 종료 처리를 보완해야 한다. |
| Cross-platform Robustness | Acceptable | Windows ARM64에서 자체 테스트를 통과했다. 물리 x64·실제 UNC·탐색기 동작은 이번 범위에서 실행하지 않았다. |
| Test Confidence | Acceptable | 자체 테스트와 격리 재현은 통과했다. 제품 게시와 실제 한글을 연결한 시험이 남아 있다. |

**실제로 먼저 수정할 문제 3개**

1. 게시 직전 제품 공개키와 제품 검증기로 업데이트 매니페스트를 검증한다.
2. 투명 실행·형식 확인·CLI 진단의 파일 읽기를 제한 시간과 취소 범위에 포함한다.
3. 종료된 프로세스의 과거 ReJIT 적용 이력이 현재 실행 성공으로 반환되지 않게 한다.
