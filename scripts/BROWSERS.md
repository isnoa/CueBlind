# 브라우저가 CueBlind를 찾는 방법

브라우저는 레지스트리에서 `com.cueblind.native_host`라는 이름의 파일 위치를 찾아 NativeHost를 실행합니다. 모두 `HKCU\Software` 아래입니다. 설치 프로그램과 `install-native-messaging.ps1`은 아래 세 곳에 등록하고, 제거할 때 지웁니다.

| 등록하는 곳 | 읽는 브라우저 |
|---|---|
| `Google\Chrome\NativeMessagingHosts` | Chrome, Brave, Vivaldi, Opera. Edge도 자기 키가 없으면 읽습니다. |
| `Microsoft\Edge\NativeMessagingHosts` | Edge |
| `Mozilla\NativeMessagingHosts` | Firefox. 다른 형식의 파일을 씁니다. |

## 근거

| 브라우저 | 근거 | 실제 시험 |
|---|---|---|
| Chrome | [Chromium 소스](https://github.com/chromium/chromium/blob/main/chrome/browser/extensions/api/messaging/launch_context_win.cc). 설치된 159의 파일에도 이 키만 있습니다. | 함 |
| Edge | [Microsoft 문서](https://learn.microsoft.com/microsoft-edge/extensions/developer-guide/native-messaging). Edge → Chromium → Chrome 순서로 찾습니다. | 함. 두 키를 하나씩만 두고 각각 연결되는 것을 확인 |
| Firefox | [Firefox 소스](https://github.com/mozilla-firefox/firefox/blob/release/toolkit/components/extensions/NativeManifests.sys.mjs) | 함 |
| Vivaldi | [공개된 소스](https://github.com/ric2b/Vivaldi-browser/blob/master/chromium/chrome/browser/extensions/api/messaging/launch_context_win.cc)가 Chromium과 같습니다. | 안 함 |
| Brave | [공개된 소스](https://github.com/brave/brave-core)에 이 부분을 바꾼 것이 없습니다. | 안 함 |
| Opera | [Opera 문서](https://help.opera.com/en/extensions/message-passing/)가 Chrome 키를 쓰라고 합니다. | 안 함 |
| 네이버 웨일 | **확인하지 못했습니다.** 공식 문서가 없고, 다른 프로그램들이 쓰는 경로도 서로 다릅니다. Chromium을 바꾸지 않았다면 Chrome 키를 읽습니다. | 안 함 |

근거가 없는 경로는 등록하지 않습니다. 웨일에서 연결되지 않으면 [이슈](https://github.com/isnoa/CueBlind/issues)로 알려 주세요.
