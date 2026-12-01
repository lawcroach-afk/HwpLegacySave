# 한글 버전별 호환성

2026년 11월 29일 기준 자동 저장 유지와 HWPX 내보내기를 실기 검증한 빌드는 **한글 2022 교육기관용 `12.0.0.4645` x86**입니다.

## 요약

| 상황 | HWP로 저장하는 방법 | 이 런처 필요 여부 |
|---|---|---|
| 일반판(개인·기업) 2014 VP·NEO·2018·2020·2022·2024 | [도구] → [환경 설정] → [파일] → **다음 형식으로 파일 저장**에서 HWP 선택 | 필요 없음 |
| 교육기관용 2022 `12.0.0.4645` | 일반 실행에서 로컬 HWP 저장이 HWPX로 전환됨 | 자동 저장 유지 실기 검증 |
| 공공기관용 2022 | 검증한 교육기관용 바이너리에 공공기관 판정 분기도 있음 | 공공기관용 설치본의 빌드와 실제 저장 결과 확인 필요 |
| 공공기관용 2018·2020·2024 (2026-11 업데이트 이후) | HWPX가 저장됐다면 **[HWPX를 HWP로…]** 시도 | 자동 저장 유지는 구조가 맞을 때 실험 모드로 시도 |
| 교육기관용 2024 | HWPX가 저장됐다면 **[HWPX를 HWP로…]** 시도 | 자동 저장 유지는 구조가 맞을 때 실험 모드로 시도 |

공공기관·교육기관에서는 HWPX 사용이 기관·정부 정책일 수 있습니다. 먼저 소속 기관의 문서 정책을 확인하세요.

## 공개 자료로 확인한 사실

- **일반판 설정:** 한컴 FAQ는 [도구] → [환경 설정] → [파일] 탭의 "다음 형식으로 파일 저장"에서 HWP/HWPX를 고를 수 있다고 안내합니다. 새로 설치하면 기본값은 HWPX입니다. 기존 설치본은 업데이트 뒤에도 HWP가 기본이고 HWPX 권고 메시지가 표시됩니다. 자동 변환은 하지 않는다고 설명합니다. [한컴 FAQ 2784](https://www.hancom.com/support/faqCenter/faq/detail/2784)
- **2021년 패치**는 2014 VP·NEO·2018·2020의 신규 설치에서 HWPX를 기본으로 제시했습니다. HWP도 선택할 수 있다고 안내합니다. 2024 도움말에도 HWP/HWPX 기본 형식 선택이 있습니다. [한컴 2021년 정기 패치 공지](https://www.hancom.com/news/notice/detail/10924?type=notice) [한글 2024 파일 환경 설정](https://help.hancom.com/hoffice130/ko-KR/Hwp/file/options/options%28file%29.htm)
- **2026년 11월 공공기관용 전환:** 한컴은 공공기관용 '한글'에 HWPX 기본 저장을 적용한다고 발표했습니다. 2018부터 시작해 2020·2022·2024와 최신 버전까지 2026년 11월 26일까지 순차 업데이트하며, 업데이트 뒤에는 별도 설정 없이 새 문서가 HWPX로 저장됩니다. HWP 문서 일괄 변환기도 함께 공급합니다. 기사들은 HWP 선택이 계속 가능한지, 교육기관용도 대상인지는 다루지 않았습니다. [아이뉴스24](https://m.inews24.com/v/2029648), [테크월드](https://www.epnc.co.kr/news/articleView.html?idxno=410224), [콕스뉴스](https://www.coxnews.co.kr/news/articleView.html?idxno=6918)
- **2024의 구성:** 한컴 오류 FAQ는 2024 설치에 .NET Framework가 필요하다고 안내합니다. `Office 2024\HOffice130\Bin\HncOfficeModule.dll`도 언급합니다. 이 DLL은 2022 `Hwp.exe`가 에디션 판정에 쓰는 어셈블리와 이름이 같습니다. 2024 `Hwp.exe`도 같은 구조일 가능성이 있지만 아직 확인하지 않았습니다. [한컴 FAQ 3285](https://m.hancom.com/support/faqCenter/faq/detail/3285)

한컴의 2026년 11월 업데이트 안내에는 다음 한글 빌드의 HWPX 저장 개선이 명시돼 있습니다. 이 환경에서 한컴 다운로드 센터의 패치 파일 URL은 오류 페이지로 연결됐습니다. 2018·2020·2024의 바이너리와 에디션별 실제 저장 동작은 확인이 필요합니다.

| 배포일 | 한글 빌드 | 공식 업데이트 안내 |
|---|---|---|
| 11월 17일 | 2018 `10.0.0.14945` | [2018](https://help.hancom.com/updates/hoffice100/ko-KR/HOffice2018_update.htm) |
| 11월 19일 | 2020 `11.0.0.9172` | [2020](https://help.hancom.com/updates/hoffice110/ko-KR/HOffice2020_update.htm) |
| 11월 23일 | 2022 `12.0.0.4645` | [2022](https://help.hancom.com/updates/hoffice120/ko-KR/HOffice2022_update.htm) |
| 11월 25일 | 2024 `13.0.0.4288` | [2024](https://help.hancom.com/updates/hoffice130/ko-KR/HOffice2024_update.htm) |

## 실제 설치 경로 확인

아래는 Windows 기본 설치 경로의 예입니다. 런처는 한컴 설치 레지스트리, HWP·HWPX 파일 연결, 실행 중인 한글, 시작 메뉴 바로가기를 확인합니다. 레지스트리가 알려준 설치 폴더와 고정 드라이브의 한컴 폴더에서는 일정 깊이까지 실행 파일을 찾습니다. 여러 설치본이 나오면 목록에서 선택할 수 있습니다.

직접 지정할 때는 `Hwp.exe`, 한글 바로가기 또는 설치 폴더를 선택하거나 경로를 붙여넣습니다. 지정한 경로가 사라지면 바로가기와 문서 더블클릭은 런처에서 새 경로를 고르도록 안내합니다. 다른 설치본이 이미 실행 중이면 그 창에 문서를 보내기 전에 종료를 안내합니다. 자동 탐지로 돌아가려면 **[자동 선택]**을 누릅니다.

| 버전 | 기본 경로 예 | 확인 근거 |
|---|---|---|
| 2018 | `C:\Program Files (x86)\HNC\Office 2018\HOffice100\Bin\Hwp.exe` | [한글 2018 도움말](https://help.hancom.com/hoffice100/ko-KR/Hwp/table/autofill/table%28autofill_content%29_custom.htm) · [한컴디벨로퍼 포럼](https://forum.developer.hancom.com/t/c/666) |
| 2020 | `C:\Program Files (x86)\HNC\Office 2020\HOffice110\Bin\Hwp.exe` | [한컴디벨로퍼 답변](https://forum.developer.hancom.com/t/c/666) |
| 2022 | `C:\Program Files (x86)\HNC\Office 2022\HOffice120\Bin\Hwp.exe` | 로컬 설치본 확인 |
| 2024 | `C:\Program Files (x86)\HNC\Office 2024\HOffice130\Bin\Hwp.exe` | [한컴디벨로퍼 답변](https://forum.developer.hancom.com/t/topic/3068) · [한컴 지원 FAQ](https://m.hancom.com/support/faqCenter/faq/detail/3285) |

한컴 지원 FAQ는 2024에서 `Office 2024\WindowsDesktopOffice\Bin`의 구성 요소도 언급합니다. 런처는 이 폴더에 실행 가능한 `Hwp.exe`가 있을 때도 목록에 표시합니다. 2018·2020·2024의 경로는 테스트 파일로 각각 재현했고, 2022는 실제 설치본으로 확인했습니다. 2024 체험판 다운로드도 패치 파일과 마찬가지로 이 환경에서 오류 페이지로 연결됐습니다. [한컴 지원 FAQ](https://m.hancom.com/support/faqCenter/faq/detail/3285) · [2024 체험판 안내](https://www.hancom.com/support/faqCenter/faq/detail/3100)

### 2024 오류 제보에 필요한 정보

한컴은 일부 2024 빌드에서 .NET의 interop 어셈블리를 통해 오토메이션을 호출할 때 오류를 확인했고, `HWPFrame.HwpObject.2`의 동적 호출을 안내했습니다. 앱의 내보내기는 등록된 COM 서버를 동적으로 호출하고, 변환에 성공하면 그 서버의 `Version`을 표시합니다. 이 포럼 사례가 이 프로젝트에 접수된 오류와 일치하는지는 제보 빌드와 발생 단계로 대조해야 합니다. [한컴디벨로퍼 2024 오토메이션 오류 답변](https://forum.developer.hancom.com/t/topic/2115)

- **한글 열기 또는 저장 유지**에서 오류가 나면 런처에 표시되는 실행 파일 경로, 빌드 버전, 오류 문구 및 가능하면 실행 로그를 확인하세요. `list`의 `installations[].reason`에는 저장 유지 판정이 나옵니다.
- **HWPX를 HWP로 내보내기**에서 오류가 나면 오류 문구의 단계와 HRESULT, `list`의 `automation` 항목을 확인하세요. 내보내기는 Windows에 등록된 오토메이션을 쓰므로 선택한 실행 파일과 오토메이션 등록 경로가 다를 수 있습니다. [한컴디벨로퍼 오토메이션 경로 안내](https://forum.developer.hancom.com/t/c/666)

## HWPX 파일 내보내기

런처에서 **[HWPX를 HWP로…]**를 눌러 이미 저장된 HWPX 문서를 새 HWP 파일로 내보낼 수 있습니다. Windows에 등록된 `HWPFrame.HwpObject`가 HWPX를 열고 HWP 바이너리를 반환해야 합니다. 한컴에 따르면 HWPX 필터는 2010 SE+부터 제공되며, 하위 호환성 개선은 2014 VP부터 반영됐습니다. 이 정보는 파일 필터에 관한 것이며 런처의 내보내기 실기 검증 범위는 2022 교육기관용입니다. [한컴 HWPX FAQ](https://www.hancom.com/support/faqCenter/faq/detail/2784) [한컴 오토메이션 개발 가이드](https://developer.hancom.com/hwpautomation)

내보내기는 한글을 모두 닫은 상태에서 시작합니다. 한글이 파일 접근 승인을 표시하면 해당 창에서 처리합니다. 여러 한글이 설치된 경우 Windows에 오토메이션으로 등록된 한글이 변환합니다. 런처는 오토메이션이 반환한 데이터에서 HWP 5 서명·버전과 `DocInfo`를 확인한 뒤 새 이름으로 저장합니다. 원본과 같은 이름의 기존 출력 파일은 각각 보존됩니다. [한컴 HWP 5 형식 명세](https://www.hancom.co.kr/support/downloadCenter/hwpOwpml)

## 한글 2022 교육기관용의 실제 동작 (정적 분석)

설치된 `Hwp.exe`(`12.0.0.4645`, SHA-256 `8211F34E…CDD4`)는 x86 전용 .NET Framework 4 WPF 앱입니다. `PresentationFramework`를 참조하고, `HwpAppModule`·`HncOfficeModule`·`HwpEngineWrapper` 어셈블리로 문서 엔진을 부릅니다.

저장 흐름은 `HwpFrame::DoSaveDocument`와 `DoSaveActiveDocument`에서 시작합니다. 한컴 실행 파일은 수정하지 않고 IL을 읽기만 했습니다.

```text
DoSaveDocument
  ├─ ConvertToHwpxPath(ref path, ref format)   ← 이 런처가 false를 돌려주게 하는 메서드
  ├─ HwpFrameProxy.SaveDocument(path, format)
  └─ (전환됐으면) ShowHwpxConvertedMessage → "IDS_HwpxConvertDoneMsg" 메시지 상자
```

`ConvertToHwpxPath`는 아래 조건을 **모두** 만족할 때만 경로를 `GetUniqueHwpxPath`로 바꾸고 형식을 `"HWPX"`로 고친 뒤 `true`를 돌려줍니다.

1. 경로가 비어 있지 않고 `.hwp`로 끝난다.
2. 형식이 `"HWP30"`(한글 3.0 형식)이 아니다.
3. 가상 파일(VFS)이 아니고 로컬 파일 URI다.
4. `HncCertificationProxy.IsGovernmentProduct()` 또는 `IsEducationProduct()`가 참이다.

나머지 경우는 모두 `false`입니다. 따라서 다음 두 가지가 성립합니다.

- 교육기관용·공공기관용에서는 사용자가 [다른 이름으로 저장]에서 HWP를 골라도 `.hwpx`로 저장됩니다. 환경 설정의 기본 형식과 관계없는 별도 분기입니다.
- 이 런처가 `false`를 돌려주는 것은 **일반판에서 이 메서드가 하는 동작과 같습니다.** 저장 엔진·형식 처리 자체는 건드리지 않습니다.

## 다른 버전에 적용하기 위한 조건

1. `Hwp.exe`에 CLR 헤더가 있다(.NET 어셈블리).
2. x86 전용(`32BITREQUIRED`)이다. 프로파일러 DLL이 x86입니다.
3. `Hwp.HwpFrame`에 `instance bool ConvertToHwpxPath(string&, string&)`가 있다.
4. 그 메서드가 위와 같은 의미다(에디션 조건에서만 경로를 HWPX로 바꾼다).

1~3번은 런처가 자동으로 확인합니다. 4번은 **IL 지문**으로 정적으로 좁힙니다. 메서드 본문의 호출 대상에 에디션 판정(`IsGovernmentProduct` 또는 `IsEducationProduct`)과 `GetUniqueHwpxPath`가 모두 있어야 합니다. 없으면 `target-semantics-differ`로 적용하지 않습니다. IL 지문이 맞아도 저장 결과는 실기 시험으로 확인해야 합니다.

### 버전별 검증 범위

| 버전 | `Hwp.exe` 구조·저장 분기 | 설치 탐지 | 실제 저장·내보내기 |
|---|---|---|---|
| 2018 `10.0.0.14945` | 공식 패치의 HWPX 저장 개선 확인 | `HOffice100` 경로 재현 | 실설치본 필요 |
| 2020 `11.0.0.9172` | 공식 패치의 HWPX 저장 개선 확인 | `HOffice110` 경로 재현 | 실설치본 필요 |
| 2022 교육기관용 `12.0.0.4645` | .NET WPF x86, `ConvertToHwpxPath` 확인 | 실설치본 | 저장 유지 및 내보내기 검증 |
| 2022 공공기관용 및 다른 빌드 | 교육기관용 바이너리에 공공기관 조건이 포함됨 | `HOffice120` 경로 | 에디션별 실설치본 필요 |
| 2024 `13.0.0.4288` | 공식 패치의 HWPX 저장 개선 확인. `Hwp.exe` 구현 확인 필요 | `HOffice130`·`WindowsDesktopOffice` 경로 재현 | 실설치본 필요. 제보 오류의 원인 미확인 |

2026년 11월 29일에 2022 교육기관용의 실제 편집 저장을 다시 비교했습니다. ON에서는 편집 내용이 기존 HWP 5 파일에 기록됐고 같은 실행의 로그에서 ReJIT 적용과 컴파일 성공이 확인됐습니다. OFF에서는 원래 HWP의 SHA-256이 유지됐고 별도 HWPX가 만들어졌습니다. ON에서 기존 HWPX를 편집해 저장했을 때는 HWPX 형식이 유지됐습니다. 시험 전후 `Hwp.exe`의 SHA-256도 같았습니다. 한글 두 문단과 굵은 글씨가 포함된 HWPX는 내보낸 HWP와 각각 다시 열어 본문과 굵은 서식이 유지되는 것을 확인했습니다.

한컴 업데이트로 `Hwp.exe`의 SHA-256이 바뀌면 런처가 새 바이너리의 구조를 다시 검사합니다. 실험 모드는 위 네 조건을 충족한 빌드에서 시도할 수 있습니다. 업데이트 뒤에는 `inspect`로 다시 확인하세요.

## 런처의 판정 단계

| 판정(`reason`) | 의미 | HWP 모드 |
|---|---|---|
| `build-hash-match` | SHA-256이 검증 목록과 일치 | 적용(verified) |
| `compatible-needs-opt-in` | 검증 목록에 없는 빌드의 시그니처와 IL 지문 일치 | 사용자가 **검증되지 않은 한글 버전에도 시도**를 켜야 적용 |
| `compatible-signature` | 위 설정을 켠 상태 | 적용(compatible, 실험) |
| `native-build-unsupported` | `Hwp.exe`가 .NET이 아님 | 불가 |
| `target-not-found` | .NET이지만 대상 메서드가 없거나 x86 전용이 아님 | 불가 |
| `target-semantics-differ` | 이름·시그니처는 같지만 IL 지문(에디션 판정·HWPX 경로 생성)이 다름 | 불가 |

프로파일러도 같은 판정을 한 번 더 합니다.
- **verified:** MVID·토큰이 `profiler/Target.h`의 `VERIFIED_TARGETS` 한 행과 일치해야 합니다.
- **compatible:** 이름·시그니처로 찾은 토큰이 런처가 넘긴 `HWP_SAVEHOOK_TARGET_TOKEN`과 같아야 합니다.

불일치하면 아무것도 바꾸지 않고 한글 기본 동작으로 실행됩니다.

## 새 빌드를 검증 목록에 추가하는 방법

1. 해당 한글이 설치된 PC에서 빌드 정보를 읽습니다. 실행 파일은 읽기만 합니다.

   ```powershell
   dotnet private/save-hook/launcher/bin/Release/net10.0-windows/win-x64/hwp-save-hook.dll inspect --hwp "C:\Program Files (x86)\HNC\Office 2024\HOffice130\Bin\Hwp.exe"
   ```

   `kind`가 `managed`이고 `x86`과 `targetSemanticsMatch`가 `true`이면 후보입니다. `native`이면 지원할 수 없습니다. 여러 버전이 설치돼 있으면 `list`로 전체 설치본과 자동 선택 결과를 봅니다.
2. 일반 실행(OFF)으로 대조군을 먼저 확인합니다. [다른 이름으로 저장]에서 HWP를 골랐을 때 HWPX로 바뀌는지 봅니다. 바뀌지 않으면 그 빌드는 런처가 필요 없습니다.
3. GUI에서 **검증되지 않은 한글 버전에도 시도**를 켜고 [검증 기록](superpowers/specs/2026-11-26-hwp-save-hook-rejit-handoff.md)의 시험을 반복합니다. 빈 문서, 서식 문서, 기존 HWP 편집 저장, 명시적 HWPX 저장, OFF 대조군입니다. `tools/inspect_format.py`로 결과 형식을 검사합니다.
4. 통과하면 `inspect`의 `sha256`·`fileVersion`·`mvid`·`targetToken`을 같은 값으로 두 곳에 추가합니다.
   - `private/save-hook/core/Execution/SaveHookLauncher.cs`의 `HwpBuildCatalog.Verified`
   - `private/save-hook/profiler/Target.h`의 `VERIFIED_TARGETS`
5. 검증 기록 문서에 시험 결과를 남깁니다.

`inspect` 결과(JSON)를 이슈로 보내 주시면 목록 추가에 도움이 됩니다. 설치 경로(`hwp`)는 지우고 보내도 됩니다.
