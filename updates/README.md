# 업데이트 매니페스트

`latest.json`은 릴리스 워크플로(`.github/workflows/release.yml`)가 `v*` 태그를 빌드할 때 만들어 main에 커밋합니다. 런처는 아래 주소에서 이 파일을 읽습니다.

```text
https://raw.githubusercontent.com/twbeatles/HwpLegacySave/main/updates/latest.json
```

형식은 평면 JSON입니다. `signature`는 아래 서명 대상 문자열에 대한 ECDSA P-256/SHA-256 서명(IEEE P1363, base64)입니다.

```text
hwpsavehook-update-v1
version=<버전>
artifact_url=<HTTPS ZIP 주소>
sha256=<소문자 16진>
size=<바이트>
expires_at=<UTC ISO-8601>
```

- 개인키는 저장소에 두지 않습니다. GitHub 저장소 Secret `HWPSAVEHOOK_UPDATE_PRIVATE_KEY`에만 등록합니다.
- 공개키는 `private/save-hook/core/Update/UpdateInstaller.cs`의 `PublicKeyBase64`에 들어 있습니다. 키를 바꾸면 이전 버전 런처는 새 매니페스트를 받아들이지 않습니다. 그때는 수동 업데이트를 안내해야 합니다.
- 서명하지 않은 임시 매니페스트를 커밋하지 마세요.
- 릴리스 워크플로는 현재 main에 게시된 버전보다 낮은 매니페스트를 거부합니다. 같은 버전의 재게시는 허용합니다.
- 릴리스와 만료 갱신은 게시 전에 `update-verify --version V --artifact ZIP --manifest FILE`을 실행합니다. 이 명령은 제품의 공개키로 서명과 만료를 확인하고, 게시 버전과 ZIP의 크기·해시를 대조합니다.
- `expires_at`은 서명 시점부터 1년입니다. 릴리스가 오래 없어도 만료되지 않도록 `.github/workflows/renew-manifest.yml`이 매월 1일 확인합니다. 만료까지 90일 미만이면 같은 릴리스 ZIP을 내려받아 해시가 매니페스트와 같은지 확인한 뒤 만료 시각만 새로 서명해 main에 커밋합니다. Actions에서 `force`를 켜고 수동 실행할 수도 있습니다.

직접 서명하려면 다음 명령을 씁니다.

```powershell
$env:HWPSAVEHOOK_UPDATE_PRIVATE_KEY = Get-Content <개인키 파일>
dotnet private/save-hook/launcher/bin/Release/net10.0-windows/win-x64/hwp-save-hook.dll update-sign `
  --version 1.2.1 --artifact HwpSaveHook-win-x64.zip `
  --url https://github.com/twbeatles/HwpLegacySave/releases/download/v1.2.1/HwpSaveHook-win-x64.zip `
  --out updates/latest.json
```
