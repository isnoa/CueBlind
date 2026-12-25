# Firefox 확장 프로그램 만들기

Chrome과 같은 코드를 씁니다. 다른 것은 `manifest.json`뿐이고, `build-firefox-extension.ps1`이 Chrome용에서 만들어 냅니다. Firefox 142 이상이 필요합니다.

아래 명령은 모두 이 저장소의 폴더에서 실행합니다. PowerShell을 새로 열었다면 `cd`로 먼저 옮겨 가세요. 관리자 권한은 필요 없습니다. 스크립트를 실행할 수 없다고 나오면 그 창에서 `Set-ExecutionPolicy -Scope Process Bypass`를 한 번 실행합니다.

## 내 PC에서 임시로 써 보기

1. 확장과 버전이 같거나 더 새로운 CueBlind를 설치합니다. 0.11.2까지는 Firefox의 연결을 거부합니다. 직접 만들려면 `.\scripts\build-installer.ps1`을 실행합니다.
2. Firefox용 폴더를 만듭니다.

   ```powershell
   .\scripts\build-firefox-extension.ps1
   ```

3. Firefox 주소창에 `about:debugging#/runtime/this-firefox`를 넣고 **임시 부가 기능 로드…**를 누른 뒤 `artifacts\firefox\manifest.json`을 고릅니다.
4. 도구 모음의 퍼즐 단추에서 **CueBlind**를 열고 **로그인·결제 페이지 자동 보호**를 켠 뒤 **허용**을 누릅니다.

임시로 넣은 확장 프로그램은 Firefox를 닫으면 사라집니다.

## Mozilla에 보내기

| 방법 | 명령 | 결과 |
|---|---|---|
| 스토어 (`listed`) | `.\scripts\sign-firefox-extension.ps1` | 심사가 끝나면 스토어에 올라가고, 사용자의 Firefox가 저절로 업데이트합니다. |
| 파일로 배포 (`unlisted`) | `.\scripts\sign-firefox-extension.ps1 -Channel unlisted` | `artifacts`에 `.xpi`가 생깁니다. 저절로 업데이트되지 않습니다. |

1. [addons.mozilla.org](https://addons.mozilla.org/developers/)에 로그인하고 개발자 약관에 동의합니다.
2. [API 키 페이지](https://addons.mozilla.org/developers/addon/api/key/)에서 키를 만듭니다. **JWT 발급자**가 키, **JWT 비밀 키**가 시크릿입니다.
3. 같은 PowerShell 창에서 한 줄씩 실행합니다. 값은 파일에 적지 마세요.

   ```powershell
   $env:WEB_EXT_API_KEY = Read-Host 'JWT issuer'
   ```

   ```powershell
   $env:WEB_EXT_API_SECRET = Read-Host 'JWT secret'
   ```

   ```powershell
   .\scripts\sign-firefox-extension.ps1
   ```

- 스토어의 설명과 검수자 메모는 [`store/amo-metadata.json`](../store/amo-metadata.json)에 있고, 보낼 때마다 함께 올라갑니다. 확장이 주고받는 정보나 권한이 바뀌면 메모도 고칩니다.
- **한 버전은 방법과 관계없이 한 번만** 보낼 수 있습니다. 다시 보내려면 `manifest.json`과 `service-worker.js`의 버전을 함께 올립니다.
- 키 없이 검사만 하려면 `.\scripts\sign-firefox-extension.ps1 -LintOnly`를 씁니다.

### 출시할 때 저절로 보내기

저장소 시크릿에 키를 한 번 넣어 두면, `v<버전>` 태그로 출시할 때마다 스토어에도 저절로 보냅니다. 출시는 이것을 기다리지 않습니다. 시크릿이 없으면 보내는 것만 건너뜁니다.

```powershell
gh secret set AMO_API_KEY --repo isnoa/CueBlind
```

```powershell
gh secret set AMO_API_SECRET --repo isnoa/CueBlind
```

출시하지 않고 보내려면 Actions의 **firefox**를 직접 실행하고 `listed`를 고릅니다.

## 심사를 기다려야 하는 출시인가요

보통은 아닙니다. CueBlind와 확장 프로그램은 버전이 달라도 통합니다. 주고받는 형식의 규칙은 [`ProtocolConstants.cs`](../src/CueBlind.Contracts/Ipc/ProtocolConstants.cs)에 있습니다.

| 바뀐 것 | 할 일 |
|---|---|
| 형식은 그대로이거나 `optional` 안에 항목을 더함 | 바로 출시합니다. |
| 확장이 새 버전이어야 제대로 됨 | `MinExtensionVersion`을 올립니다. 예전 확장에는 "브라우저 확장 업데이트 대기 중"이라고 나옵니다. |
| 확장에 새 CueBlind가 필요함 | `service-worker.js`의 `MIN_PROGRAM_VERSION`을 올립니다. 확장이 먼저 퍼지면 CueBlind의 **브라우저 연결** 창이 알려 줍니다. CueBlind를 먼저 출시하세요. |
| 형식이 바뀌어 예전 확장이 못 알아들음 | `CurrentSchemaVersion`을 올립니다. 예전 확장은 멈추고 같은 안내가 나옵니다. |

`MinExtensionVersion`이나 `CurrentSchemaVersion`을 올렸다면 출시하기 전에 스토어에 승인된 버전을 확인합니다.

```powershell
.\scripts\check-firefox-store.ps1
```

`Ready.`가 나오면 출시해도 됩니다. 키는 필요 없습니다.

## 알아 둘 점

- 설치할 때 Firefox가 "방문 기록" 정보를 쓴다고 알립니다. 열린 로그인·결제 페이지의 주소 앞부분(예: `https://example.com`)을 같은 PC의 CueBlind에 보내기 때문입니다. Mozilla는 Native Messaging으로 PC 프로그램에 보내는 것도 [밝히도록 합니다](https://extensionworkshop.com/documentation/develop/best-practices-for-collecting-user-data-consents/). 그래서 `data_collection_permissions`는 `none`이 아니라 `browsingActivity`입니다.
- 확장 ID `cueblind@isnoa.github.io`는 NativeHost와 host manifest에도 적혀 있습니다. 바꾸지 않습니다.
