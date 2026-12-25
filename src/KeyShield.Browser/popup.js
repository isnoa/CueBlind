// Popup UI: only sends validated user intents to the service worker and displays fixed state labels.
const STATE_LABELS = Object.freeze({
  protected: "보호 중 (확인됨)",
  partially_protected: "부분 보호",
  attention_required: "확인 필요",
  unavailable: "사용 불가",
  unknown: "알 수 없음",
});

// The Agent cannot push status changes to the extension, so an old answer is no proof of protection.
// While the popup is open it asks again before the last answer expires.
const RESPONSE_FRESH_MS = 10000;
// Shows at once what the shortcut, the tray icon or automatic protection changed. One answer takes about 10 ms.
const QUERY_INTERVAL_MS = 100;
const UNAVAILABLE_QUERY_INTERVAL_MS = 2000;
const STALE_STATE_LABELS = Object.freeze({
  protected: "마지막 확인 시 보호 중 · 현재 확인 안 됨",
  partially_protected: "마지막 확인 시 부분 보호 · 현재 확인 안 됨",
});
const STATE_TONES = Object.freeze({
  protected: "ok",
  partially_protected: "warn",
  attention_required: "warn",
});

const ERROR_LABELS = Object.freeze({
  native_host_unavailable: "Native Host에 연결할 수 없습니다. 설치/등록과 실행 상태를 확인해 주세요.",
  native_host_timeout: "Native Host 응답 시간이 초과되었습니다.",
  native_host_disconnected: "Native Host 연결이 끊어졌습니다.",
  request_in_flight: "이전 요청을 처리 중입니다.",
  invalid_request_id: "응답 검증에 실패했습니다.",
  invalid_inbound_message: "응답 검증에 실패했습니다.",
  invalid_outbound_message: "요청 형식이 올바르지 않습니다.",
  message_too_large: "요청 크기가 제한을 초과했습니다.",
  forbidden: "허용되지 않은 요청입니다.",
  no_active_tab: "현재 탭을 확인할 수 없습니다.",
  unsupported_tab: "이 페이지에서는 검사할 수 없습니다.",
  injection_failed: "페이지 검사 스크립트를 실행할 수 없습니다.",
  inspection_unavailable: "페이지 검사를 사용할 수 없습니다.",
  extension_unavailable: "확장 서비스에 연결할 수 없습니다.",
});

const PROTOCOL_ERROR_LABELS = Object.freeze({
  invalid_schema: "Agent가 요청을 거부했습니다. KeyShield 창의 'OBS 설정'에서 설정을 저장했는지 확인해 주세요.",
  invalid_json: "요청 형식이 올바르지 않습니다.",
  unsupported_protocol_version: "지원하지 않는 프로토콜 버전입니다.",
  unknown_message_type: "허용되지 않은 메시지 유형입니다.",
  message_too_large: "메시지 크기가 제한을 초과했습니다.",
  invalid_request_id: "요청 ID가 올바르지 않아 거부되었습니다.",
  forbidden_content: "허용되지 않은 콘텐츠가 포함되어 요청이 거부되었습니다.",
});

const NOTICE_LABELS = Object.freeze({
  no_sensitive_signals: "민감 신호가 감지되지 않았습니다.",
});

const DIAGNOSTIC_LABELS = Object.freeze({
  inspect_started: "활성 탭 확인 중",
  inspect_unavailable: "탭 확인 API를 사용할 수 없음",
  inspect_no_active_tab: "활성 탭을 찾지 못함",
  inspect_unsupported_tab: "검사할 수 없는 페이지",
  inspect_injection_failed: "검사 스크립트 주입 실패",
  inspect_injected: "검사 스크립트 주입 성공 · Content Script 응답 대기",
  content_message_received: "Content Script 메시지 수신",
  content_sender_rejected: "Content Script 발신자 검증 실패",
  content_schema_rejected: "Content Script 메시지 형식 검증 실패",
  content_origin_rejected: "Content Script origin 형식 검증 실패",
  content_origin_mismatch: "Content Script origin 불일치",
  content_script_failed: "Content Script 실행 오류",
  content_script_unsupported_page: "지원하지 않는 페이지",
  content_no_signals: "민감 신호 없음",
  content_detection_valid: "민감 신호 확인 · Native Host 전송 준비",
  native_request_sending: "Native Host 연결/요청 준비 중",
  native_port_connected: "Native Host 연결됨",
  native_request_sent: "Native Host 전송 완료 · Agent 응답 대기",
  native_response_received: "Agent 응답 수신",
  native_response_invalid: "Agent 응답 검증 실패",
  page_watch_failed: "로그인·결제 페이지 자동 보호 준비 실패",
  native_request_invalid: "Agent 요청 형식 검증 실패",
  native_request_in_flight: "이전 Agent 요청 대기 중",
  native_host_unavailable: "Native Host 연결 실패",
  native_host_disconnected: "Native Host 연결 끊김",
  native_host_timeout: "Agent 응답 시간 초과",
  forbidden: "발신자/요청 검증 실패",
});

// One request can change only one channel, so each channel has its own target.
const CHANNELS = Object.freeze([
  Object.freeze({ key: "audio", name: "오디오", target: "obs_microphones" }),
  Object.freeze({ key: "video", name: "영상", target: "obs_profile" }),
]);
const AUDIO_SETUP_HINT = "오디오 보호를 쓰려면 KeyShield 창의 'OBS 설정'에서 '오디오 보호 사용'을 켜고 저장해 주세요.";

// Only true right after an answer, so these are not shown for an expired one.
const CONFIRMATION_LABELS = Object.freeze({
  obs_microphones_muted: "말소리도 OBS로 나가지 않습니다. 마이크를 직접 쓰는 다른 앱은 보호되지 않습니다.",
  obs_sources_hidden: "지금 장면의 카메라와 화면 캡처를 숨겼습니다. 카메라를 직접 쓰는 다른 앱은 보호되지 않습니다.",
  obs_microphones_excluded: "막을 소리는 모두 음소거했습니다. 'OBS 설정'에서 체크를 뺀 소리는 계속 나갑니다.",
  obs_sources_excluded: "막을 소스는 방송에 나오지 않습니다. 'OBS 설정'에서 체크를 뺀 소스는 계속 보입니다.",
  obs_program_scene_verified: "카메라를 직접 쓰는 다른 앱은 보호되지 않습니다.",
});

// Shown with the channel they belong to; the common ones can come from both.
const CHANNEL_DETAIL_LABELS = Object.freeze({
  audio: Object.freeze({
    audio_protection_not_configured: AUDIO_SETUP_HINT,
    obs_microphone_live: "OBS에 음소거되지 않은 마이크가 있습니다.",
    obs_microphone_not_found: "OBS에 음소거할 마이크가 없습니다.",
    obs_microphones_left_muted: "KeyShield가 음소거한 기록이 없어 마이크를 그대로 두었습니다. OBS에서 직접 음소거를 풀어 주세요.",
  }),
  video: Object.freeze({
    video_protection_not_configured: "영상 보호를 쓰려면 KeyShield 창의 'OBS 설정'에서 보호 방식을 고르고 저장해 주세요.",
    obs_privacy_scene_inactive: "OBS가 보호 장면이 아닙니다.",
    obs_privacy_scene_has_camera: "보호 장면에 카메라가 있습니다. OBS에서 카메라를 빼거나 숨겨 주세요.",
    obs_privacy_scene_unverified_source: "보호 장면에 카메라가 비칠 수 있는 소스가 있어 확인할 수 없습니다. 이미지·텍스트·색상 소스만 사용해 주세요.",
    obs_transition_in_progress: "장면 전환이 끝나기를 기다리고 있습니다. 그동안 카메라가 방송에 보일 수 있습니다. 끝나면 다시 확인합니다.",
    obs_transition_override_unsupported: "OBS 장면의 전환 재정의를 '없음'으로 바꿔야 확인할 수 있습니다.",
    obs_studio_mode_unsupported: "OBS 스튜디오 모드를 꺼야 확인할 수 있습니다.",
    obs_source_visible: "지금 OBS 장면에 카메라나 화면이 나올 수 있는 소스가 보입니다.",
    obs_sources_left_hidden: "KeyShield가 숨긴 기록이 없어 소스를 그대로 두었습니다. OBS 소스 목록에서 직접 표시해 주세요.",
    obs_previous_scene_unknown: "돌아갈 장면을 알 수 없습니다. OBS에서 직접 장면을 바꿔 주세요.",
  }),
});
const COMMON_DETAIL_LABELS = Object.freeze({
  obs_not_reachable: "OBS에 연결할 수 없습니다. OBS가 실행 중인지, WebSocket 서버가 켜져 있는지 확인한 뒤 원하는 보호를 켜 주세요.",
  obs_disconnected: "OBS 연결이 끊어졌습니다. OBS가 실행 중인지 확인해 주세요.",
  obs_not_ready: "OBS가 아직 준비되지 않았습니다. 잠시 뒤 다시 켜 주세요.",
  obs_timed_out: "OBS가 제때 응답하지 않았습니다. 잠시 뒤 다시 시도해 주세요.",
  obs_request_failed: "OBS가 요청을 처리하지 못했습니다. 잠시 뒤 다시 시도해 주세요.",
  obs_scene_not_found: "OBS에서 필요한 장면이나 소스를 찾을 수 없습니다. KeyShield 창의 'OBS 설정'에서 보호 장면을 다시 골라 주세요.",
  obs_password_missing: "OBS WebSocket 비밀번호가 없습니다. KeyShield 창의 'OBS 설정'에서 입력해 주세요.",
  obs_authentication_failed: "OBS WebSocket 비밀번호가 맞지 않습니다. KeyShield 창의 'OBS 설정'에서 다시 입력해 주세요.",
  obs_authentication_disabled: "OBS의 WebSocket 서버 설정에서 인증을 켜 주세요.",
  obs_version_unsupported: "지원하지 않는 OBS WebSocket 버전입니다.",
  obs_settings_invalid: "OBS 설정 파일이 올바르지 않습니다. KeyShield 창의 'OBS 설정'에서 다시 저장해 주세요.",
  obs_no_source_selected: "막을 캠이나 화면을 하나 이상 체크해 주세요.",
  obs_no_microphone_selected: "막을 소리를 하나 이상 체크해 주세요.",
  obs_protection_active: "보호를 끈 뒤 'OBS 설정'을 다시 저장해 주세요.",
  obs_settings_save_failed: "OBS 설정을 저장하거나 지우지 못했습니다.",
  obs_credential_store_failed: "Windows 자격 증명 관리자를 사용할 수 없습니다.",
  obs_target_unsupported: "이 보호 대상은 OBS 보호를 지원하지 않습니다. KeyShield 창의 'OBS 설정'에서 다시 저장해 주세요.",
  provider_deactivation_unconfirmed: "보호가 꺼졌는지 확인하지 못했습니다. OBS에서 장면과 마이크를 확인해 주세요.",
});
const PROVIDER_LABEL = "KeyShield가 보호 상태를 확인하지 못했습니다. KeyShield 창을 확인해 주세요.";
// Explained by the channel state or the message.
const EXPLAINED_DETAILS = Object.freeze([
  "agent_unavailable",
  "audio_protection_disabled_by_user",
  "video_protection_disabled_by_user",
]);

const connectionElement = document.getElementById("connection");
const overallElement = document.getElementById("overall");
const stateElements = Object.freeze({
  audio: document.getElementById("audio"),
  video: document.getElementById("video"),
});
const noteElements = Object.freeze({
  audio: document.getElementById("audio-note"),
  video: document.getElementById("video-note"),
});
const choices = Object.freeze({
  audio: document.getElementById("audio-choice"),
  video: document.getElementById("video-choice"),
});
const noticeElement = document.getElementById("notice");
const messageElement = document.getElementById("message");
const diagnosticElement = document.getElementById("diagnostic");
const inspectButton = document.getElementById("inspect");
const watchChoice = document.getElementById("watch-choice");
const watchNoteElement = document.getElementById("watch-note");
const SITE_ACCESS = Object.freeze({ origins: ["http://*/*", "https://*/*"] });

let staleTimer = null;
let queryTimer = null;
let shownStatusMessage = "";
let applying = false;
let inspecting = false;
// Switched by the user and not answered yet: channel key -> requested value.
const requested = new Map();

function hasDetail(response, detail) {
  return Array.isArray(response.details) && response.details.includes(detail);
}

function isDisabledByUser(response, channel) {
  return response[channel] === "attention_required" && hasDetail(response, `${channel}_protection_disabled_by_user`);
}

function errorLabel(code) {
  return ERROR_LABELS[code] || "요청을 처리하지 못했습니다.";
}

function diagnosticLabel(code) {
  if (!code) {
    return "검사 전";
  }
  return DIAGNOSTIC_LABELS[code] || "진단 코드 없음";
}

async function sendRuntimeMessage(message) {
  try {
    return await chrome.runtime.sendMessage(message);
  } catch {
    return { ok: false, error: "extension_unavailable" };
  }
}

/** Only what the states and notes do not already say. */
function describeResponse(response, stale = false) {
  if (!response || typeof response !== "object") {
    return "";
  }
  if (response.type === "protocol.error") {
    return PROTOCOL_ERROR_LABELS[response.code] || "Agent가 요청을 거부했습니다.";
  }
  if (response.type !== "protection.status") {
    return "응답을 확인할 수 없습니다.";
  }
  if (hasDetail(response, "agent_unavailable")) {
    return "KeyShield가 실행 중이 아닙니다. KeyShield를 실행해 주세요.";
  }
  return stale && STALE_STATE_LABELS[response.overall]
    ? "현재 보호 상태를 확인하지 못하고 있습니다. 팝업을 다시 열어 주세요."
    : "";
}

function describeDetails(details, stale) {
  const lines = { audio: [], video: [], common: [] };
  let providerFailed = false;
  let explained = false;
  for (const detail of Array.isArray(details) ? details : []) {
    const channel = CHANNELS.find(({ key }) => CHANNEL_DETAIL_LABELS[key][detail])?.key;
    if (CONFIRMATION_LABELS[detail]) {
      if (!stale) {
        lines[detail.startsWith("obs_microphones_") ? "audio" : "video"].push(CONFIRMATION_LABELS[detail]);
      }
    } else if (channel) {
      lines[channel].push(CHANNEL_DETAIL_LABELS[channel][detail]);
      explained = true;
    } else if (COMMON_DETAIL_LABELS[detail]) {
      lines.common.push(COMMON_DETAIL_LABELS[detail]);
      explained = true;
    } else if (detail.startsWith("provider_")) {
      providerFailed = true;
    } else if (!EXPLAINED_DETAILS.includes(detail)) {
      lines.common.push(detail); // Better an unexplained code than a hidden problem.
    }
  }
  // A provider code only repeats that something failed; the other details say what.
  if (providerFailed && !explained) {
    lines.common.push(PROVIDER_LABEL);
  }
  return lines;
}

// Failures and notices stay until the next user action; a status text may be replaced any time.
function showStatusMessage(text) {
  shownStatusMessage = text;
  write(messageElement, text);
}

/** Screen readers announce every write to a status element, also of the same text. */
function write(element, text) {
  if (element.textContent !== text) {
    element.textContent = text;
  }
}

function showsStatusMessage() {
  return messageElement.textContent === "" || messageElement.textContent === shownStatusMessage;
}

function setState(element, text, tone = "off") {
  write(element, text);
  element.dataset.tone = tone;
}

function renderChannel(key, text, tone, note) {
  const waiting = requested.has(key);
  setState(stateElements[key], waiting ? "적용 중…" : text, waiting ? "off" : tone);
  choices[key].dataset.tone = stateElements[key].dataset.tone; // Green only for confirmed protection.
  write(noteElements[key], waiting ? "" : note);
}

function clearStatus() {
  setState(overallElement, "확인되지 않음");
  CHANNELS.forEach(({ key }) => renderChannel(key, "확인되지 않음", "off", ""));
  noticeElement.textContent = "";
}

function isStale(ageMs) {
  // An unknown or negative age (clock change) cannot prove freshness.
  return !(Number.isFinite(ageMs) && ageMs >= 0 && ageMs < RESPONSE_FRESH_MS);
}

function describeState(state, stale) {
  return stale && STALE_STATE_LABELS[state]
    ? [STALE_STATE_LABELS[state], "off"]
    : [STATE_LABELS[state] || "알 수 없음", STATE_TONES[state] || "off"];
}

function renderResponse(response, ageMs) {
  clearTimeout(staleTimer);
  staleTimer = null;
  if (response?.type !== "protection.status") {
    clearStatus();
    return;
  }
  const stale = isStale(ageMs);
  if (!stale) {
    staleTimer = setTimeout(() => {
      renderResponse(response, RESPONSE_FRESH_MS);
      if (showsStatusMessage()) {
        showStatusMessage(describeResponse(response, true));
      }
    }, RESPONSE_FRESH_MS - ageMs);
  }
  const lines = describeDetails(response.details, stale);
  for (const { key } of CHANNELS) {
    const [text, tone] = isDisabledByUser(response, key) ? ["꺼짐", "off"] : describeState(response[key], stale);
    renderChannel(key, text, tone, lines[key].join("\n"));
  }
  const allOff = CHANNELS.every(({ key }) => isDisabledByUser(response, key));
  const [overall, overallTone] = allOff ? ["보호 꺼짐", "off"] : describeState(response.overall, stale);
  setState(overallElement, stale && STALE_STATE_LABELS[response.overall] ? "현재 확인 안 됨" : overall, overallTone);
  write(noticeElement, lines.common.join("\n"));
}

function setChoice(key, enabled) {
  choices[key].indeterminate = enabled === null;
  choices[key].checked = enabled === true;
}

/** A switch is on only for a protected channel, so one click always requests what the user sees missing. */
function syncChoices(response) {
  if (response?.type !== "protection.status") {
    return;
  }
  for (const { key } of CHANNELS) {
    const state = response[key];
    // "unknown" proves neither on nor off, for example during a scene transition: keep what is shown.
    if (requested.has(key) || state === "unknown") {
      continue;
    }
    const enabled = state === "protected" || state === "partially_protected";
    setChoice(key, hasDetail(response, "agent_unavailable") ? null : enabled);
  }
}

function renderState(state) {
  if (!state || typeof state !== "object") {
    return;
  }
  const connectionLabels = {
    connecting: "연결 중",
    connected: "연결됨",
    disconnected: "연결 안 됨",
  };
  connectionElement.textContent = connectionLabels[state.connection] || "알 수 없음";
  diagnosticElement.textContent = diagnosticLabel(state.diagnostic);
  if (state.response || !state.notice) {
    // A page without signals says nothing about the protection: the last answer stays until it expires.
    renderResponse(state.response, state.responseAgeMs);
    syncChoices(state.response);
  }
  if (state.error) {
    // Replaceable: a later answer proves that the connection works again.
    showStatusMessage(errorLabel(state.error));
  } else if (state.notice) {
    messageElement.textContent = NOTICE_LABELS[state.notice] || "추가 확인이 필요합니다.";
  } else if (inspecting && state.diagnostic === "native_response_received") {
    messageElement.textContent = state.response?.overall === "protected"
      ? "로그인이나 결제 정보를 입력하는 페이지로 보입니다. 보호가 켜져 있습니다."
      : "로그인이나 결제 정보를 입력하는 페이지로 보입니다. 입력하기 전에 보호를 켜 주세요.";
  } else {
    showStatusMessage(describeResponse(state.response, isStale(state.responseAgeMs)));
  }
}

async function refreshState() {
  const result = await sendRuntimeMessage({ type: "popup.get_state" });
  if (result && result.ok) {
    renderState(result.state);
  }
}

function scheduleQuery(interval = QUERY_INTERVAL_MS) {
  clearTimeout(queryTimer);
  queryTimer = setTimeout(queryStatus, interval);
}

/** Asks for the current status without changing anything. Runs only while the popup is open. */
async function queryStatus() {
  if (applying) {
    return; // Applying schedules the next query when it is done.
  }
  const result = await sendRuntimeMessage({ type: "popup.query_status" });
  if (applying) {
    return;
  }
  if (result?.ok) {
    connectionElement.textContent = "연결됨";
  }
  if (result?.ok && result.response?.type === "protection.status") {
    renderResponse(result.response, 0);
    syncChoices(result.response);
    if (showsStatusMessage()) {
      showStatusMessage(describeResponse(result.response));
    }
  } else if (result?.error !== "request_in_flight") {
    // Without a working host or with an older one, asking again would only repeat the failure.
    // The last answer expires on its own.
    return;
  }
  const isUnavailable = result.response && hasDetail(result.response, "agent_unavailable");
  scheduleQuery(isUnavailable ? UNAVAILABLE_QUERY_INTERVAL_MS : QUERY_INTERVAL_MS);
}

/** Sends what the user switched, one request at a time as the service worker requires. */
async function applyRequested() {
  if (applying) {
    return; // The running loop also sends what was added meanwhile.
  }
  applying = true;
  clearTimeout(queryTimer);
  const failures = new Map();
  while (requested.size > 0) {
    const [[key, enabled]] = requested;
    const { name, target } = CHANNELS.find((channel) => channel.key === key);
    const result = await sendRuntimeMessage({
      type: "popup.set_protection",
      target,
      audioProtection: key === "audio" && enabled,
      videoProtection: key === "video" && enabled,
    });
    if (requested.get(key) !== enabled) {
      continue; // Switched again while waiting: only the last choice counts.
    }
    requested.delete(key);
    failures.delete(key);
    if (result?.ok && result.response?.type === "protection.status") {
      renderResponse(result.response, 0);
      syncChoices(result.response);
    } else {
      failures.set(key, `${name}: ${result?.ok ? describeResponse(result.response) : errorLabel(result?.error)}`);
      setChoice(key, null);
      renderChannel(key, "확인되지 않음", "off", "");
      if (result && !result.ok) {
        diagnosticElement.textContent = diagnosticLabel(result.error);
      }
    }
    showStatusMessage(describeResponse(result?.response));
  }
  applying = false;
  if (failures.size > 0) {
    messageElement.textContent = [...failures.values()].join("\n");
    await queryStatus(); // Show what is really active instead of the refused choice.
  } else {
    scheduleQuery();
  }
}

/** The switch shows what Chrome has granted, not what was clicked. */
async function refreshWatchChoice() {
  let granted = false;
  try {
    granted = await chrome.permissions.contains(SITE_ACCESS);
  } catch {
    // Shown as off: nothing is watched without access.
  }
  watchChoice.checked = granted;
  watchChoice.dataset.tone = granted ? "on" : "off";
  watchNoteElement.textContent = granted
    ? "영상과 오디오 중 하나만 막으려면 KeyShield 창의 '단축키·자동 보호'에서 고르세요."
    : "켜면 Chrome이 모든 사이트 접근을 허용할지 묻습니다. 로그인·카드 입력칸이 있는지만 확인하고 입력 내용은 읽지 않습니다.";
}

watchChoice.addEventListener("change", async () => {
  messageElement.textContent = "";
  try {
    // Chrome asks the user; the service worker starts or stops watching when the access changes.
    await (watchChoice.checked ? chrome.permissions.request(SITE_ACCESS) : chrome.permissions.remove(SITE_ACCESS));
  } catch {
    messageElement.textContent = "설정을 바꾸지 못했습니다. chrome://extensions에서 KeyShield를 새로고침한 뒤 다시 켜 주세요.";
  }
  await refreshWatchChoice();
});

inspectButton.addEventListener("click", async () => {
  inspecting = true;
  messageElement.textContent = "";
  diagnosticElement.textContent = diagnosticLabel("inspect_started");
  const result = await sendRuntimeMessage({ type: "popup.inspect_active_tab" });
  if (!result || !result.ok) {
    const code = result && result.error;
    diagnosticElement.textContent = diagnosticLabel(code);
    messageElement.textContent = errorLabel(code);
  }
});

for (const { key } of CHANNELS) {
  choices[key].addEventListener("change", () => {
    const enabled = choices[key].checked;
    inspecting = false;
    setChoice(key, enabled);
    requested.set(key, enabled);
    renderChannel(key);
    return applyRequested();
  });
}

chrome.runtime.onMessage.addListener((message) => {
  if (!message || message.type !== "popup.status_update") {
    return;
  }
  renderState(message.state);
});

CHANNELS.forEach(({ key }) => setChoice(key, null));
refreshWatchChoice();
refreshState().then(queryStatus);
