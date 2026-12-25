// CueBlind MV3 background, a service worker in Chrome and an event page in Firefox: the only extension context that talks to the Native Messaging host.
// Content scripts send minimal detection flags here; this worker validates sender/schema and forwards
// only Contracts v2 request types to com.cueblind.native_host. No message content is logged.

// The version of this code, the same as in manifest.json. When the files were replaced while Chrome was closed, Chrome
// shows the new manifest but goes on with the old code, so chrome.runtime.getManifest() cannot tell the difference.
const CODE_VERSION = "0.13.0";
// Raise it when this code needs a newer CueBlind. CueBlind then tells the user, and offers an update once there is one.
const MIN_PROGRAM_VERSION = "0.12.0";
const NATIVE_HOST_NAME = "com.cueblind.native_host";
// The version of the messages, not of CueBlind. What both sides may add later goes into the object "optional", and
// the receiver ignores the entries that it does not know. Everything else stays strict.
const SCHEMA_VERSION = 2;
const MAX_OPTIONAL_COUNT = 16;
const MAX_MESSAGE_BYTES = 16 * 1024;
const REQUEST_TIMEOUT_MS = 7000;
const PAGE_WATCH_FILES = ["detect.js", "page-watch.js"];
// Also known to the Agent: after three missing reports it treats the page as left.
const REPEAT_REPORT_MS = 5000;
const RETRY_REPORT_MS = 50;
// The next step of a login often needs a moment to appear. A hidden or closed page has none.
const NEXT_STEP_MS = 500;
// An update of CueBlind ends the host first and is finished within this many checks.
const UPDATE_CHECK_MS = 3000;
const UPDATE_CHECKS = 20;
// The setup of CueBlind ends the host and needs some seconds before a new one can start.
const ANNOUNCE_AGAIN_MS = 8000;
const ANNOUNCE_TRIES = 3;

// chrome-extension://<ID>/ or, with an ID that Firefox makes up for each profile, moz-extension://<UUID>/
const EXTENSION_ORIGIN = chrome.runtime.getURL("");
const IS_CHROME = EXTENSION_ORIGIN.startsWith("chrome-extension:");

// Automatic detection exists only while the user grants access to web pages in the popup.
const SITE_ACCESS = Object.freeze({ origins: ["http://*/*", "https://*/*"] });
const PAGE_WATCH_ID = "cueblind-page-watch";
const PAGE_PORT_NAME = "cueblind.sensitive_page";

const OUTBOUND_TYPES = new Set(["sensitive_context.detected", "protection.set", "protection.query"]);
const INBOUND_TYPES = new Set(["protection.status", "protocol.error"]);
const CHANNELS = ["camera", "screen", "audio"];
const PROTECTION_SWITCHES = CHANNELS.map((channel) => `${channel}Protection`);
const PROTECTION_STATES = new Set([
  "protected",
  "attention_required",
  "partially_protected",
  "unavailable",
  "unknown",
]);
const ERROR_MESSAGES = Object.freeze({
  invalid_json: "Message is not valid JSON.",
  invalid_schema: "Message contains an unknown or invalid field.",
  unsupported_protocol_version: "Unsupported schema version. Current version is 2.",
  unknown_message_type: "Message type is not allowed.",
  message_too_large: "Message exceeds the 16384-byte limit.",
  invalid_request_id: "Request ID is missing or invalid.",
  forbidden_content: "Media or secret content is not allowed in control messages.",
});

let nativePort = null;
let pendingRequest = null;
let pageWatchSync = Promise.resolve();
// One open port for each visible page or embedded frame with a login, sign-up or payment form.
const sensitivePages = new Map();
// Origins of the pages that the Agent knows as open, and those to report once more.
const reportedPages = new Set();
const repeatedPages = new Set();
let reportingPages = false;
let repeatTimer = null;
let failedReports = 0;
let updateTimer = null;
let announceTimer = null;
let announceTries = 0;
// Whether the user turned on automatic protection; unknown until the browser answers.
let pageAccess = null;
let responseReceivedAt = null;
let currentState = { connection: "disconnected", response: null, error: null, notice: null, diagnostic: null };

function isPlainObject(value) {
  return value !== null && typeof value === "object" && !Array.isArray(value);
}

function hasExactKeys(value, expectedKeys) {
  if (!isPlainObject(value)) {
    return false;
  }
  const keys = Object.keys(value);
  return keys.length === expectedKeys.length
    && expectedKeys.every((key) => Object.prototype.hasOwnProperty.call(value, key));
}

function isValidRequestId(value) {
  return typeof value === "string"
    && value.length >= 1
    && value.length <= 64
    && /^[A-Za-z0-9_-]+$/.test(value);
}

function isValidIdentifier(value, maxLength = 64) {
  return typeof value === "string"
    && value.length >= 1
    && value.length <= maxLength
    && /^[A-Za-z0-9][A-Za-z0-9._:-]*$/.test(value)
    && !value.includes("..");
}

function isValidOrigin(value) {
  if (typeof value !== "string" || value.length === 0 || value.length > 256) {
    return false;
  }
  if (/[^ -~]/.test(value) || /[A-Z]/.test(value) || /\s/.test(value)) {
    return false;
  }

  let scheme;
  if (value.startsWith("https://")) {
    scheme = "https";
  } else if (value.startsWith("http://")) {
    scheme = "http";
  } else {
    return false;
  }
  const authority = value.slice(scheme.length + 3);
  if (!isValidAuthority(authority, scheme)) {
    return false;
  }

  try {
    const parsed = new URL(value);
    if (parsed.protocol !== `${scheme}:`) {
      return false;
    }
    if (parsed.username || parsed.password || parsed.pathname !== "/" || parsed.search || parsed.hash) {
      return false;
    }
    return value === parsed.origin;
  } catch {
    return false;
  }
}

function isValidAuthority(authority, scheme) {
  if (authority.length === 0 || authority.length > 253) {
    return false;
  }
  if (authority[0] === "[") {
    const closingBracket = authority.indexOf("]");
    if (closingBracket <= 1) {
      return false;
    }
    const suffix = authority.slice(closingBracket + 1);
    return suffix.length === 0 || isValidPortSuffix(suffix, scheme);
  }

  let host;
  const colon = authority.indexOf(":");
  if (colon >= 0) {
    if (authority.indexOf(":", colon + 1) >= 0) {
      return false;
    }
    host = authority.slice(0, colon);
    if (!isValidPortSuffix(authority.slice(colon), scheme)) {
      return false;
    }
  } else {
    host = authority;
  }

  if (host.length === 0 || host.length > 253) {
    return false;
  }
  for (const label of host.split(".")) {
    if (label.length === 0
        || label.length > 63
        || label.startsWith("-")
        || label.endsWith("-")
        || !/^[a-z0-9-]+$/.test(label)) {
      return false;
    }
  }
  return true;
}

function isValidPortSuffix(suffix, scheme) {
  if (suffix.length < 2 || suffix.length > 6 || suffix[0] !== ":") {
    return false;
  }
  const digits = suffix.slice(1);
  if (!/^[0-9]+$/.test(digits)) {
    return false;
  }
  const port = Number(digits);
  if (!Number.isInteger(port) || port < 1 || port > 65535) {
    return false;
  }
  const defaultPort = scheme === "http" ? 80 : 443;
  return port !== defaultPort;
}

function originOfUrl(url) {
  if (typeof url !== "string") {
    return null;
  }
  try {
    const parsed = new URL(url);
    if (parsed.protocol !== "http:" && parsed.protocol !== "https:") {
      return null;
    }
    return parsed.origin;
  } catch {
    return null;
  }
}

/** Browsers open host names that Contracts v2 does not accept, for example with an underscore. */
function reportableOrigin(origin) {
  return isValidOrigin(origin) ? origin : null;
}

function createRequestId() {
  const randomUuid = globalThis.crypto && typeof globalThis.crypto.randomUUID === "function"
    ? globalThis.crypto.randomUUID()
    : `${Date.now().toString(36)}_${Math.random().toString(36).slice(2)}`;
  const compact = String(randomUuid).replace(/-/g, "");
  const id = `req_${compact}`.slice(0, 64);
  return isValidRequestId(id) ? id : "req_0000000000000000";
}

function utf8ByteLength(text) {
  return new TextEncoder().encode(text).length;
}

function evaluateConfidence(signals) {
  const domSignal = signals.passwordInputPresent || signals.authFormHintPresent;
  if (signals.urlKeywordMatched && domSignal) {
    return "high";
  }
  if (domSignal) {
    return "medium";
  }
  return signals.urlKeywordMatched ? "low" : "none";
}

function aggregateProtectionState(...states) {
  if (states.length > 0 && states.every((state) => state === "protected")) {
    return "protected";
  }
  if (states.some((state) => state === "protected" || state === "partially_protected")) {
    return "partially_protected";
  }
  return ["unavailable", "attention_required"].find((state) => states.includes(state)) ?? "unknown";
}

/** Removes "optional" from a message, or returns null when it is not a short list of simple values. */
function withoutOptional(message) {
  if (!isPlainObject(message) || !("optional" in message)) {
    return message;
  }
  const { optional, ...rest } = message;
  return isPlainObject(optional)
    && Object.keys(optional).length <= MAX_OPTIONAL_COUNT
    && Object.entries(optional).every(([name, value]) => isValidIdentifier(name)
      && (typeof value === "boolean" || typeof value === "number" || isValidIdentifier(value)))
    ? rest
    : null;
}

function validateOutboundMessage(outbound) {
  const message = withoutOptional(outbound);
  if (isPlainObject(message) && message.type === "protection.query") {
    return hasExactKeys(message, ["schemaVersion", "type", "requestId"])
      && message.schemaVersion === SCHEMA_VERSION
      && isValidRequestId(message.requestId);
  }
  if (!isPlainObject(message)) {
    return false;
  }
  if (message.schemaVersion !== SCHEMA_VERSION || !OUTBOUND_TYPES.has(message.type)
      || !isValidRequestId(message.requestId)) {
    return false;
  }

  if (message.type === "sensitive_context.detected") {
    const { origin, ...rest } = message;
    if (!hasExactKeys(rest, ["schemaVersion", "type", "requestId", "signals", "confidence"])
        || ("origin" in message && !isValidOrigin(origin))
        || !hasExactKeys(message.signals, ["urlKeywordMatched", "passwordInputPresent", "authFormHintPresent"])) {
      return false;
    }
    const { signals } = message;
    if (typeof signals.urlKeywordMatched !== "boolean"
        || typeof signals.passwordInputPresent !== "boolean"
        || typeof signals.authFormHintPresent !== "boolean") {
      return false;
    }
    return message.confidence === evaluateConfidence(signals);
  }

  return hasExactKeys(message, ["schemaVersion", "type", "requestId", "target", ...PROTECTION_SWITCHES, "source"])
    && isValidIdentifier(message.target)
    && PROTECTION_SWITCHES.every((name) => typeof message[name] === "boolean")
    && message.source === "user_action";
}

function validateInboundMessage(inbound, expectedRequestId) {
  const message = withoutOptional(inbound);
  // The program and the extension are updated at different times. This is the one answer that is understood also from
  // another version of the protocol, so that the user learns what to update.
  if (isPlainObject(message) && message.type === "protocol.error" && message.code === "unsupported_protocol_version"
      && Number.isInteger(message.schemaVersion) && message.schemaVersion !== SCHEMA_VERSION
      && (message.requestId === null || message.requestId === expectedRequestId)) {
    return { ok: false, error: message.schemaVersion > SCHEMA_VERSION ? "extension_outdated" : "program_outdated" };
  }
  if (!isPlainObject(message) || message.schemaVersion !== SCHEMA_VERSION
      || !INBOUND_TYPES.has(message.type)) {
    return { ok: false, error: "invalid_inbound_message" };
  }

  if (message.type === "protection.status") {
    if (!hasExactKeys(message, ["schemaVersion", "type", "requestId", "overall", ...CHANNELS, "details"])
        || typeof message.requestId !== "string") {
      return { ok: false, error: "invalid_inbound_message" };
    }
    if (message.requestId !== expectedRequestId) {
      return { ok: false, error: "invalid_request_id" };
    }
    if (!PROTECTION_STATES.has(message.overall)
        || CHANNELS.some((channel) => !PROTECTION_STATES.has(message[channel]))
        || !Array.isArray(message.details)
        || message.details.length > 32
        || message.details.some((detail) => !isValidIdentifier(detail))) {
      return { ok: false, error: "invalid_inbound_message" };
    }
    if (message.overall !== aggregateProtectionState(...CHANNELS.map((channel) => message[channel]))) {
      return { ok: false, error: "invalid_inbound_message" };
    }
    return { ok: true, message };
  }

  if (!hasExactKeys(message, ["schemaVersion", "type", "requestId", "code", "message"])) {
    return { ok: false, error: "invalid_inbound_message" };
  }
  if (message.requestId !== expectedRequestId) {
    return { ok: false, error: "invalid_request_id" };
  }
  if (!Object.prototype.hasOwnProperty.call(ERROR_MESSAGES, message.code)
      || message.message !== ERROR_MESSAGES[message.code]) {
    return { ok: false, error: "invalid_inbound_message" };
  }
  return { ok: true, message };
}

function publicState() {
  return {
    connection: currentState.connection,
    response: currentState.response,
    error: currentState.error,
    notice: currentState.notice,
    diagnostic: currentState.diagnostic,
    responseAgeMs: currentState.response ? Date.now() - responseReceivedAt : null,
  };
}

function notifyPopup() {
  if (!chrome.runtime || typeof chrome.runtime.sendMessage !== "function") {
    return;
  }
  try {
    const maybePromise = chrome.runtime.sendMessage({ type: "popup.status_update", state: publicState() });
    if (maybePromise && typeof maybePromise.catch === "function") {
      maybePromise.catch(() => {});
    }
  } catch {
    // No popup is open.
  }
}

function setState(connection, response, error, notice = null) {
  if (response) {
    responseReceivedAt = Date.now();
  }
  currentState = {
    connection,
    response: response ?? null,
    error: error ?? null,
    notice: notice ?? null,
    diagnostic: currentState.diagnostic,
  };
  notifyPopup();
}

function setDiagnostic(diagnostic) {
  currentState = {
    ...currentState,
    diagnostic,
  };
  notifyPopup();
}

function finishPendingRequest(result) {
  if (!pendingRequest) {
    return;
  }
  const current = pendingRequest;
  pendingRequest = null;
  clearTimeout(current.timer);
  current.resolve(result);
}

function handleNativeMessage(port, message) {
  if (port !== nativePort) {
    return;
  }
  if (!pendingRequest) {
    return;
  }
  const validation = validateInboundMessage(message, pendingRequest.requestId);
  if (!validation.ok) {
    const failedPort = nativePort;
    nativePort = null;
    setDiagnostic("native_response_invalid");
    finishPendingRequest({ ok: false, error: validation.error });
    if (failedPort) {
      try {
        failedPort.disconnect();
      } catch {
        // Already disconnected.
      }
    }
    setState("disconnected", null, validation.error);
    return;
  }
  if (pendingRequest.isAutomatic) {
    // The popup shows this answer itself. Publishing it would replace the result of a user action.
    currentState = { ...currentState, connection: "connected", error: null };
    if (validation.message.type === "protection.status") {
      responseReceivedAt = Date.now();
      currentState.response = validation.message;
    }
    finishPendingRequest({ ok: true, response: validation.message });
    return;
  }
  setDiagnostic("native_response_received");
  finishPendingRequest({ ok: true, response: validation.message });
  setState("connected", validation.message, null);
}

function handleNativeDisconnect(port) {
  if (port !== nativePort) {
    return;
  }
  nativePort = null;
  // Touch lastError to suppress Chrome's unchecked runtime error warning without exposing its text.
  try {
    void chrome.runtime.lastError;
  } catch {
    // Ignore unavailable runtime error state.
  }
  finishPendingRequest({ ok: false, error: "native_host_unavailable" });
  setDiagnostic("native_host_disconnected");
  setState("disconnected", null, "native_host_unavailable");
  watchForUpdate(UPDATE_CHECKS);
  if (pageAccess && announceTries < ANNOUNCE_TRIES) {
    announceTries += 1;
    clearTimeout(announceTimer);
    announceTimer = setTimeout(announce, ANNOUNCE_AGAIN_MS);
  }
}

/** Tells CueBlind that and in which version the extension runs here. The host is then also ready for the first page. */
async function announce() {
  const { ok } = await sendNativeRequest({
    schemaVersion: SCHEMA_VERSION,
    type: "protection.query",
    requestId: createRequestId(),
  });
  if (ok) {
    announceTries = 0;
  }
}

/**
 * Only for the folder that the setup of CueBlind writes. Firefox takes a signed package as a whole and starts the
 * new version itself. Without getContexts nobody could tell whether the popup is open.
 */
function watchForUpdate(checks) {
  if (!IS_CHROME || typeof chrome.runtime.getContexts !== "function") {
    return;
  }
  clearTimeout(updateTimer);
  updateTimer = checks > 0
    ? setTimeout(() => reloadAfterUpdate().then(() => watchForUpdate(checks - 1)), UPDATE_CHECK_MS)
    : null;
}

/**
 * The setup of CueBlind replaces the files of this extension, but Chrome goes on with the old ones until the
 * extension is loaded again, even after a restart of Chrome. Never while a sensitive page or the popup is open.
 */
async function reloadAfterUpdate() {
  try {
    const installed = await (await fetch(chrome.runtime.getURL("manifest.json"), { cache: "no-store" })).json();
    if (installed.version !== CODE_VERSION
        && (await chrome.runtime.getContexts({ contextTypes: ["POPUP"] })).length === 0
        && sensitivePages.size === 0 && reportedPages.size === 0 && !pendingRequest) {
      chrome.runtime.reload();
    }
  } catch {
    // The files are being replaced. The next check follows.
  }
}

function ensureNativePort() {
  if (nativePort) {
    return nativePort;
  }
  let port;
  try {
    port = chrome.runtime.connectNative(NATIVE_HOST_NAME);
  } catch {
    setDiagnostic("native_host_unavailable");
    setState("disconnected", null, "native_host_unavailable");
    return null;
  }
  if (!port || typeof port.postMessage !== "function" || !port.onMessage || !port.onDisconnect) {
    setDiagnostic("native_host_unavailable");
    setState("disconnected", null, "native_host_unavailable");
    return null;
  }
  nativePort = port;
  port.onMessage.addListener((message) => handleNativeMessage(port, message));
  port.onDisconnect.addListener(() => handleNativeDisconnect(port));
  setDiagnostic("native_port_connected");
  setState("connecting", null, null);
  return port;
}

/** An automatic request never replaces the result of a user action or makes one fail. */
function sendNativeRequest(message, isAutomatic = message.type === "protection.query") {
  if (!validateOutboundMessage(message)) {
    setDiagnostic("native_request_invalid");
    return Promise.resolve({ ok: false, error: "invalid_outbound_message" });
  }
  message = {
    ...message,
    optional: {
      extensionVersion: CODE_VERSION,
      minProgramVersion: MIN_PROGRAM_VERSION,
      ...(pageAccess === null ? {} : { pageAccess }),
    },
  };
  let serialized;
  try {
    serialized = JSON.stringify(message);
  } catch {
    setDiagnostic("native_request_invalid");
    return Promise.resolve({ ok: false, error: "invalid_outbound_message" });
  }
  if (utf8ByteLength(serialized) > MAX_MESSAGE_BYTES) {
    setDiagnostic("native_request_invalid");
    return Promise.resolve({ ok: false, error: "message_too_large" });
  }
  if (pendingRequest) {
    if (message.type === "protection.query") {
      return Promise.resolve({ ok: false, error: "request_in_flight" });
    }
    if (isAutomatic || pendingRequest.isAutomatic) {
      return pendingRequest.done.then(() => sendNativeRequest(message, isAutomatic));
    }
    setDiagnostic("native_request_in_flight");
    return Promise.resolve({ ok: false, error: "request_in_flight" });
  }
  if (!isAutomatic) {
    setDiagnostic("native_request_sending");
  }
  const port = ensureNativePort();
  if (!port) {
    return Promise.resolve({ ok: false, error: "native_host_unavailable" });
  }

  const done = new Promise((resolve) => {
    const requestId = message.requestId;
    const timer = setTimeout(() => {
      if (!pendingRequest || pendingRequest.requestId !== requestId) {
        return;
      }
      const timedOutPort = nativePort;
      nativePort = null;
      setDiagnostic("native_host_timeout");
      finishPendingRequest({ ok: false, error: "native_host_timeout" });
      if (timedOutPort) {
        try {
          timedOutPort.disconnect();
        } catch {
          // Already disconnected.
        }
      }
      setState("disconnected", null, "native_host_timeout");
    }, REQUEST_TIMEOUT_MS);

    pendingRequest = { requestId, resolve, timer, isAutomatic, done: null };
    try {
      port.postMessage(message);
      if (!isAutomatic) {
        setDiagnostic("native_request_sent");
      }
    } catch {
      if (nativePort === port) {
        nativePort = null;
      }
      setDiagnostic("native_host_unavailable");
      finishPendingRequest({ ok: false, error: "native_host_unavailable" });
      try {
        port.disconnect();
      } catch {
        // Already disconnected.
      }
      setState("disconnected", null, "native_host_unavailable");
    }
  });
  if (pendingRequest?.requestId === message.requestId) {
    pendingRequest.done = done;
  }
  return done;
}

function isExtensionPageSender(sender) {
  if (!sender || sender.id !== chrome.runtime.id || sender.tab) {
    return false;
  }
  return typeof sender.url === "string"
    && sender.url.startsWith(EXTENSION_ORIGIN);
}

function isContentScriptSender(sender, allowEmbedded = false) {
  return Boolean(sender)
    && sender.id === chrome.runtime.id
    && Boolean(sender.tab)
    && Number.isInteger(sender.tab.id)
    && (sender.frameId === 0 || (allowEmbedded && Number.isInteger(sender.frameId) && sender.frameId > 0));
}

async function inspectActiveTab() {
  setDiagnostic("inspect_started");
  if (!chrome.tabs || typeof chrome.tabs.query !== "function") {
    setDiagnostic("inspect_unavailable");
    return { ok: false, error: "inspection_unavailable" };
  }
  let tabs;
  try {
    tabs = await chrome.tabs.query({ active: true, lastFocusedWindow: true });
  } catch {
    setDiagnostic("inspect_unavailable");
    return { ok: false, error: "inspection_unavailable" };
  }
  if (!Array.isArray(tabs) || tabs.length !== 1 || !Number.isInteger(tabs[0].id)) {
    setDiagnostic("inspect_no_active_tab");
    return { ok: false, error: "no_active_tab" };
  }
  const tab = tabs[0];
  if (typeof tab.url !== "string" || originOfUrl(tab.url) === null) {
    setDiagnostic("inspect_unsupported_tab");
    return { ok: false, error: "unsupported_tab" };
  }
  try {
    await chrome.scripting.executeScript({
      target: { tabId: tab.id },
      files: ["detect.js", "content-script.js"],
    });
  } catch {
    setDiagnostic("inspect_injection_failed");
    return { ok: false, error: "injection_failed" };
  }
  if (currentState.diagnostic === "inspect_started") {
    setDiagnostic("inspect_injected");
  }
  return { ok: true, requested: true };
}

/** The origin that Chrome reports for the sender, never the one that the message claims. */
function originOfSender(sender) {
  // An embedded frame has its own address, which is not the one of the tab.
  const url = sender.frameId === 0 && typeof sender.tab.url === "string" ? sender.tab.url : sender.url;
  // Without a web address, as in about:blank, it is the origin of the page that made the frame.
  return originOfUrl(url) ?? originOfUrl(sender.origin);
}

/** Returns the checked detection, or the diagnostic that says why it was rejected. */
function readDetection(message, sender, allowEmbedded = false) {
  if (!isContentScriptSender(sender, allowEmbedded)) {
    return { rejected: "content_sender_rejected" };
  }
  if (!hasExactKeys(message, ["type", "detection"])
      || message.type !== "content_script.detection"
      || !hasExactKeys(message.detection, ["origin", "signals"])
      || !hasExactKeys(message.detection.signals, ["urlKeywordMatched", "passwordInputPresent", "authFormHintPresent"])
      || Object.values(message.detection.signals).some((signal) => typeof signal !== "boolean")) {
    return { rejected: "content_schema_rejected" };
  }
  const { origin, signals } = message.detection;
  if (typeof origin !== "string") {
    return { rejected: "content_origin_rejected" };
  }
  if (originOfSender(sender) !== origin) {
    return { rejected: "content_origin_mismatch" };
  }
  return { origin: reportableOrigin(origin), signals, hasSignal: Object.values(signals).some(Boolean) };
}

/** @param origin null for a page whose host name the contract does not accept; the Agent protects it all the same. */
function createDetectionRequest(origin, { urlKeywordMatched, passwordInputPresent, authFormHintPresent }) {
  const signals = { urlKeywordMatched, passwordInputPresent, authFormHintPresent };
  return {
    schemaVersion: SCHEMA_VERSION,
    type: "sensitive_context.detected",
    requestId: createRequestId(),
    ...(origin === null ? {} : { origin }),
    signals,
    confidence: evaluateConfidence(signals),
  };
}

function handleContentDetection(message, sender, sendResponse) {
  const detection = readDetection(message, sender);
  if (detection.rejected) {
    setDiagnostic(detection.rejected);
    sendResponse({ ok: false, error: "forbidden" });
    return false;
  }
  if (!detection.hasSignal) {
    sendResponse({ ok: true, skipped: true, response: null });
    setDiagnostic("content_no_signals");
    setState(currentState.connection, null, null, "no_sensitive_signals");
    return false;
  }

  setDiagnostic("content_detection_valid");
  sendNativeRequest(createDetectionRequest(detection.origin, detection.signals)).then(sendResponse);
  return true;
}

/**
 * Tells the Agent which pages with a visible login or payment form are open, and which were left. Repeats it
 * while a form stays visible, because CueBlind or OBS may be started later. The Agent decides what happens.
 */
async function reportSensitivePages() {
  if (reportingPages) {
    return; // The running loop also reports what changes meanwhile.
  }
  reportingPages = true;
  clearTimeout(repeatTimer);
  for (let request = nextPageReport(); request !== null; request = nextPageReport()) {
    const { ok } = await sendNativeRequest(request, true);
    failedReports = ok ? 0 : failedReports + 1;
  }
  reportingPages = false;
  if (sensitivePages.size === 0) {
    // It may have been updated meanwhile.
    watchForUpdate(1);
  } else {
    // After a lost connection the old host reports the pages as left, so the first retry follows soon.
    repeatTimer = setTimeout(repeatPageReports, failedReports === 1 ? RETRY_REPORT_MS : REPEAT_REPORT_MS);
  }
}

function repeatPageReports() {
  reportedPages.forEach((origin) => repeatedPages.add(origin));
  reportSensitivePages();
}

/** Opened pages come first, so that protection does not end between two pages. */
function nextPageReport() {
  const pages = [...sensitivePages.values()];
  const opened = pages.find(({ origin }) => !reportedPages.has(origin) || repeatedPages.has(origin));
  if (opened) {
    reportedPages.add(opened.origin);
    repeatedPages.delete(opened.origin);
    return createDetectionRequest(opened.origin, opened.signals);
  }
  const left = [...reportedPages].find((reported) => pages.every(({ origin }) => origin !== reported));
  if (left === undefined) {
    return null;
  }
  reportedPages.delete(left);
  repeatedPages.delete(left);
  return createDetectionRequest(left, {
    urlKeywordMatched: false,
    passwordInputPresent: false,
    authFormHintPresent: false,
  });
}

chrome.runtime.onConnect.addListener((port) => {
  if (port.name !== PAGE_PORT_NAME || !isContentScriptSender(port.sender, true)) {
    port.disconnect();
    return;
  }
  let hidden = false;
  port.onMessage.addListener((message) => {
    if (sensitivePages.has(port) && hasExactKeys(message, ["type"]) && message.type === "page.hidden") {
      hidden = true;
      return;
    }
    const detection = readDetection(message, port.sender, true);
    if (detection.rejected || !detection.hasSignal) {
      port.disconnect();
      return;
    }
    // A frame belongs to the page that the user sees.
    const pageOrigin = originOfUrl(port.sender.tab.url);
    sensitivePages.set(port, {
      ...detection,
      origin: pageOrigin === null ? detection.origin : reportableOrigin(pageOrigin),
    });
    reportSensitivePages();
  });
  port.onDisconnect.addListener(() => {
    // Read lastError only to suppress Chrome's unchecked runtime error warning.
    void chrome.runtime.lastError;
    if (hidden) {
      leavePages((page) => page === port);
    } else if (sensitivePages.has(port)) {
      setTimeout(() => leavePages((page) => page === port), NEXT_STEP_MS);
    }
  });
});

chrome.tabs.onRemoved.addListener((tabId) => leavePages(({ sender }) => sender.tab.id === tabId));

function leavePages(isLeft) {
  const left = [...sensitivePages.keys()].filter(isLeft);
  left.forEach((port) => sensitivePages.delete(port));
  if (left.length > 0) {
    reportSensitivePages();
  }
}

/** Registers the page watcher exactly while the user grants access to web pages. */
function syncPageWatch() {
  pageWatchSync = pageWatchSync.then(async () => {
    try {
      const filter = { ids: [PAGE_WATCH_ID] };
      if ((await chrome.scripting.getRegisteredContentScripts(filter)).length > 0) {
        await chrome.scripting.unregisterContentScripts(filter);
      }
      const hadAccess = pageAccess;
      pageAccess = await chrome.permissions.contains(SITE_ACCESS);
      if (!pageAccess && hadAccess) {
        announce();
      }
      if (pageAccess) {
        await chrome.scripting.registerContentScripts([{
          id: PAGE_WATCH_ID,
          js: PAGE_WATCH_FILES,
          matches: [...SITE_ACCESS.origins],
          allFrames: true,
          matchOriginAsFallback: true,
          runAt: "document_start",
        }]);
        // Starting the host takes longer than everything after it, so it is ready before the first login page.
        announce();
        watchOpenTabs();
      }
    } catch {
      setDiagnostic("page_watch_failed");
    }
  });
  return pageWatchSync;
}

/** Chrome adds a registered script only to pages loaded later. */
async function watchOpenTabs() {
  const tabs = await chrome.tabs.query({ url: [...SITE_ACCESS.origins] }).catch(() => []);
  for (const { id } of tabs.filter(({ discarded }) => !discarded)) {
    chrome.scripting.executeScript({
      target: { tabId: id, allFrames: true },
      files: PAGE_WATCH_FILES,
      injectImmediately: true,
    }).catch(() => {
      // Chrome does not allow scripts there, for example on an error page.
    });
  }
}

chrome.permissions.contains(SITE_ACCESS).then((granted) => { pageAccess ??= granted; }, () => {
  // Told once it is known.
});
// Chrome may have stopped this worker before the update was finished.
watchForUpdate(1);
chrome.runtime.onInstalled.addListener(async () => {
  await syncPageWatch();
  if (!pageAccess) {
    // CueBlind shows that the extension is there, and that automatic protection still has to be turned on.
    await announce();
  }
});
chrome.runtime.onStartup.addListener(syncPageWatch);
chrome.permissions.onAdded.addListener(syncPageWatch);
chrome.permissions.onRemoved.addListener(syncPageWatch);

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (!isPlainObject(message) || typeof message.type !== "string") {
    return false;
  }

  if (message.type === "popup.inspect_active_tab") {
    if (!isExtensionPageSender(sender) || !hasExactKeys(message, ["type"])) {
      sendResponse({ ok: false, error: "forbidden" });
      return false;
    }
    inspectActiveTab().then(sendResponse);
    return true;
  }

  if (message.type === "popup.set_protection") {
    if (!isExtensionPageSender(sender)
        || !hasExactKeys(message, ["type", "target", ...PROTECTION_SWITCHES])
        || !isValidIdentifier(message.target)
        || PROTECTION_SWITCHES.some((name) => typeof message[name] !== "boolean")) {
      sendResponse({ ok: false, error: "forbidden" });
      return false;
    }
    const request = {
      schemaVersion: SCHEMA_VERSION,
      type: "protection.set",
      requestId: createRequestId(),
      target: message.target,
      ...Object.fromEntries(PROTECTION_SWITCHES.map((name) => [name, message[name]])),
      source: "user_action",
    };
    sendNativeRequest(request).then(sendResponse);
    return true;
  }

  if (message.type === "popup.query_status") {
    if (!isExtensionPageSender(sender) || !hasExactKeys(message, ["type"])) {
      sendResponse({ ok: false, error: "forbidden" });
      return false;
    }
    sendNativeRequest({
      schemaVersion: SCHEMA_VERSION,
      type: "protection.query",
      requestId: createRequestId(),
    }).then(sendResponse);
    return true;
  }

  if (message.type === "popup.get_state") {
    if (!isExtensionPageSender(sender) || !hasExactKeys(message, ["type"])) {
      sendResponse({ ok: false, error: "forbidden" });
      return false;
    }
    sendResponse({ ok: true, state: publicState() });
    return false;
  }

  if (message.type === "content_script.detection") {
    setDiagnostic("content_message_received");
    return handleContentDetection(message, sender, sendResponse);
  }

  if (message.type === "content_script.failure") {
    if (!isContentScriptSender(sender)) {
      setDiagnostic("content_sender_rejected");
      sendResponse({ ok: false, error: "forbidden" });
      return false;
    }
    if (!hasExactKeys(message, ["type", "code"])
        || (message.code !== "content_script_failed"
            && message.code !== "content_script_unsupported_page")) {
      setDiagnostic("content_schema_rejected");
      sendResponse({ ok: false, error: "forbidden" });
      return false;
    }
    setDiagnostic(message.code);
    sendResponse({ ok: true });
    return false;
  }

  return false;
});

globalThis.CueBlindBackground = Object.freeze({
  validateOutboundMessage,
  validateInboundMessage,
  isValidOrigin,
  evaluateConfidence,
  aggregateProtectionState,
});
