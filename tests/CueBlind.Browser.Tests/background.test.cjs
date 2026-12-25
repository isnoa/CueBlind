"use strict";

const assert = require("assert");
const fs = require("fs");
const path = require("path");
const vm = require("vm");

const backgroundPath = process.argv[2];
if (!backgroundPath) {
  console.error("service-worker.js path is required");
  process.exit(2);
}
const source = fs.readFileSync(backgroundPath, "utf8");
const readScript = (name) => fs.readFileSync(path.join(path.dirname(backgroundPath), name), "utf8");
const contentScriptSource = readScript("detect.js") + readScript("content-script.js");
const pageWatchSource = readScript("detect.js") + readScript("page-watch.js");
const EXTENSION_ID = "geademnohkliapiojhbpflfchfbnnjpl";
const popupSender = { id: EXTENSION_ID, url: `chrome-extension://${EXTENSION_ID}/popup.html` };
const contentSender = {
  id: EXTENSION_ID,
  frameId: 0,
  url: "https://example.com/login?token=secret",
  tab: { id: 7, url: "https://example.com/login?token=secret" },
};

// Firefox makes up the address of the extension for each profile; the ID is the one of its manifest.
const FIREFOX_ID = "cueblind@isnoa.github.io";
const FIREFOX_ORIGIN = "moz-extension://6f0c5c5e-1d2b-4b0c-8e2f-6c0c5e1d9a34/";

function createHarness({ id = EXTENSION_ID, extensionOrigin = `chrome-extension://${EXTENSION_ID}/`, hasGetContexts = true } = {}) {
  let uuidCounter = 0;
  const messageListeners = [];
  const popupMessages = [];
  const connectCalls = [];
  const executedScripts = [];
  const ports = [];
  const connectListeners = [];
  const registered = new Map();
  const permissionListeners = [];
  const access = { granted: false };
  const files = { version: JSON.parse(readScript("manifest.json")).version, popupOpen: false, reloads: 0 };
  let activeTabs = [{ id: 7, url: "https://example.com/login" }];

  function createPort() {
    const messageHandlers = [];
    const disconnectHandlers = [];
    const port = {
      posted: [],
      disconnected: false,
      onMessage: { addListener(fn) { messageHandlers.push(fn); } },
      onDisconnect: { addListener(fn) { disconnectHandlers.push(fn); } },
      postMessage(message) {
        if (port.disconnected) {
          throw new Error("disconnected");
        }
        port.posted.push(message);
      },
      disconnect() {
        if (port.disconnected) {
          return;
        }
        port.disconnected = true;
        for (const handler of disconnectHandlers) {
          handler();
        }
      },
      emitMessage(message) {
        for (const handler of messageHandlers) {
          handler(message);
        }
      },
      emitDisconnect() {
        for (const handler of disconnectHandlers) {
          handler();
        }
      },
    };
    return port;
  }

  const chrome = {
    runtime: {
      id,
      lastError: undefined,
      onMessage: { addListener(fn) { messageListeners.push(fn); } },
      onConnect: { addListener(fn) { connectListeners.push(fn); } },
      onInstalled: { addListener(fn) { chrome.install = fn; } },
      onStartup: { addListener() {} },
      getURL: (name) => `${extensionOrigin}${name}`,
      getManifest: () => ({ version: files.version }),
      ...(hasGetContexts ? { getContexts: async () => (files.popupOpen ? [{}] : []) } : {}),
      reload() { files.reloads += 1; },
      connectNative(name) {
        connectCalls.push(name);
        const port = createPort();
        ports.push(port);
        return port;
      },
      sendMessage(message) {
        popupMessages.push(JSON.parse(JSON.stringify(message)));
        return Promise.resolve();
      },
    },
    tabs: {
      async query() {
        return activeTabs.map((tab) => ({ ...tab }));
      },
      onRemoved: { addListener(fn) { chrome.closeTab = fn; } },
    },
    permissions: {
      async contains() { return access.granted; },
      onAdded: { addListener(fn) { permissionListeners.push(fn); } },
      onRemoved: { addListener(fn) { permissionListeners.push(fn); } },
    },
    scripting: {
      async getRegisteredContentScripts({ ids }) { return ids.filter((id) => registered.has(id)); },
      async unregisterContentScripts({ ids }) { ids.forEach((id) => registered.delete(id)); },
      async registerContentScripts(scripts) {
        for (const script of scripts) {
          assert.ok(!registered.has(script.id), "never registered twice");
          registered.set(script.id, JSON.parse(JSON.stringify(script)));
        }
      },
      async executeScript(options) {
        executedScripts.push(options);
        return [{ result: null }];
      },
    },
  };

  // The repeated report of an open page runs only when a test asks for it.
  let repeat = null;
  const nextSteps = [];
  // So does the check for replaced files.
  let updateCheck = null;
  let announceAgain = null;
  const context = {
    async fetch(url) {
      assert.strictEqual(url, `${extensionOrigin}manifest.json`, "only its own file");
      if (files.version === null) {
        throw new Error("being replaced");
      }
      return { json: async () => ({ version: files.version }) };
    },
    chrome,
    URL,
    TextEncoder,
    setTimeout(fn, delay) {
      if (delay === 500) {
        nextSteps.push(fn);
        return "next step";
      }
      if (delay === 3000) {
        updateCheck = fn;
        return "update check";
      }
      if (delay === 8000) {
        announceAgain = fn;
        return "announce again";
      }
      if (delay !== 5000) {
        return setTimeout(fn, delay);
      }
      repeat = fn;
      return "repeat";
    },
    clearTimeout(timer) {
      if (timer === "repeat") {
        repeat = null;
      } else if (timer === "update check") {
        updateCheck = null;
      } else {
        clearTimeout(timer);
      }
    },
    crypto: {
      randomUUID() {
        uuidCounter += 1;
        return `00000000-0000-4000-8000-${String(uuidCounter).padStart(12, "0")}`;
      },
    },
  };
  vm.createContext(context);
  vm.runInContext(source, context, { filename: backgroundPath });

  function dispatch(message, sender) {
    return new Promise((resolve, reject) => {
      let responded = false;
      const sendResponse = (value) => {
        if (responded) {
          return;
        }
        responded = true;
        resolve(value);
      };
      try {
        const listener = messageListeners[messageListeners.length - 1];
        const keepOpen = listener(message, sender, sendResponse);
        if (keepOpen !== true && !responded) {
          resolve(undefined);
        }
      } catch (error) {
        reject(error);
      }
    });
  }

  return {
    context,
    chrome,
    ports,
    connectCalls,
    popupMessages,
    executedScripts,
    dispatch,
    registered,
    async changeAccess(granted) {
      access.granted = granted;
      await Promise.all(permissionListeners.map((fn) => fn()));
    },
    /** A page that the watcher connected to the service worker. */
    connectPage(sender, name = "cueblind.sensitive_page") {
      const port = Object.assign(createPort(), { name, sender });
      port.hide = () => {
        port.emitMessage({ type: "page.hidden" });
        port.emitDisconnect();
      };
      connectListeners.forEach((fn) => fn(port));
      return port;
    },
    setTabs(tabs) { activeTabs = tabs; },
    get repeat() { return repeat; },
    files,
    get updateCheck() { return updateCheck; },
    /** Runs the next try to reach CueBlind, or returns false when none is planned. */
    announceAgain() {
      const run = announceAgain;
      announceAgain = null;
      return run ? run() : false;
    },
    nextSteps,
    get lastPort() { return ports[ports.length - 1]; },
  };
}

function assertJsonEqual(actual, expected) {
  assert.deepStrictEqual(JSON.parse(JSON.stringify(actual)), expected);
}

const TOLD_VERSION = { extensionVersion: JSON.parse(readScript("manifest.json")).version, minProgramVersion: "0.12.0" };

function lastDiagnostic(h) {
  const updates = h.popupMessages.filter((entry) => entry.type === "popup.status_update");
  return updates.length > 0 ? updates[updates.length - 1].state.diagnostic : null;
}

function validStatus(requestId) {
  return {
    schemaVersion: 2,
    type: "protection.status",
    requestId,
    overall: "unavailable",
    camera: "unavailable",
    screen: "unavailable",
    audio: "unavailable",
    details: ["agent_unavailable"],
  };
}

async function testProtectionSetFlowAndDuplicateConnection() {
  const h = createHarness();
  const first = h.dispatch(
    { type: "popup.set_protection", target: "obs_camera", cameraProtection: false, screenProtection: false, audioProtection: true },
    popupSender);

  assert.deepStrictEqual(h.connectCalls, ["com.cueblind.native_host"]);
  const port = h.lastPort;
  assert.strictEqual(port.posted.length, 1);
  const request = port.posted[0];
  assert.deepStrictEqual(
    Object.keys(request).sort(),
    ["audioProtection", "cameraProtection", "optional", "requestId", "schemaVersion", "screenProtection", "source", "target", "type"]);
  assert.strictEqual(request.schemaVersion, 2);
  assert.strictEqual(request.type, "protection.set");
  assert.strictEqual(request.target, "obs_camera");
  assert.strictEqual(request.audioProtection, true);
  assert.strictEqual(request.cameraProtection, false);
  assert.strictEqual(request.screenProtection, false);
  assert.strictEqual(request.source, "user_action");
  assert.match(request.requestId, /^[A-Za-z0-9_-]{1,64}$/);
  assert.strictEqual(lastDiagnostic(h), "native_request_sent", "request-sent diagnostic is published");

  const busy = await h.dispatch(
    { type: "popup.set_protection", target: "obs_camera", cameraProtection: true, screenProtection: false, audioProtection: false },
    popupSender);
  assertJsonEqual(busy, { ok: false, error: "request_in_flight" });
  assert.strictEqual(h.connectCalls.length, 1, "no second Native Messaging connection while pending");
  assert.strictEqual(port.posted.length, 1);

  port.emitMessage(validStatus(request.requestId));
  const firstResult = await first;
  assert.strictEqual(firstResult.ok, true);
  assert.strictEqual(firstResult.response.type, "protection.status");
  assert.strictEqual(firstResult.response.requestId, request.requestId);
  assert.strictEqual(lastDiagnostic(h), "native_response_received", "response-received diagnostic is published");

  const second = h.dispatch(
    { type: "popup.set_protection", target: "obs_camera", cameraProtection: true, screenProtection: false, audioProtection: false },
    popupSender);
  assert.strictEqual(h.connectCalls.length, 1, "existing connection is reused");
  assert.strictEqual(port.posted.length, 2);
  port.emitMessage(validStatus(port.posted[1].requestId));
  assert.strictEqual((await second).ok, true);
}

async function testContentDetectionDataMinimization() {
  const h = createHarness();
  const resultPromise = h.dispatch({
    type: "content_script.detection",
    detection: {
      origin: "https://example.com",
      signals: { urlKeywordMatched: true, passwordInputPresent: true, authFormHintPresent: false },
    },
  }, contentSender);

  assert.strictEqual(h.connectCalls.length, 1);
  const port = h.lastPort;
  assert.strictEqual(port.posted.length, 1);
  const request = port.posted[0];
  assert.deepStrictEqual(
    Object.keys(request).sort(),
    ["confidence", "optional", "origin", "requestId", "schemaVersion", "signals", "type"]);
  assert.strictEqual(request.type, "sensitive_context.detected");
  assert.strictEqual(request.origin, "https://example.com");
  assert.strictEqual(request.confidence, "high");
  assert.strictEqual(lastDiagnostic(h), "native_request_sent", "detection reaches native request-sent stage");
  const serialized = JSON.stringify(request);
  assert.ok(!serialized.includes("token=secret"), "query string is not forwarded");
  assert.ok(!serialized.includes("/login"), "path is not forwarded");
  assert.ok(!serialized.includes("password\""), "no password field is forwarded");

  port.emitMessage(validStatus(request.requestId));
  const result = await resultPromise;
  assert.strictEqual(result.ok, true);
  assert.strictEqual(result.response.requestId, request.requestId);
  assert.strictEqual(lastDiagnostic(h), "native_response_received", "detection response reaches popup status");
}

async function testContentSenderAndSchemaValidation() {
  const h = createHarness();
  const badOrigin = await h.dispatch({
    type: "content_script.detection",
    detection: {
      origin: "https://example.com",
      signals: { urlKeywordMatched: true, passwordInputPresent: false, authFormHintPresent: false },
    },
  }, {
    ...contentSender,
    url: "https://evil.example/login",
    tab: { id: 7, url: "https://evil.example/login" },
  });
  assertJsonEqual(badOrigin, { ok: false, error: "forbidden" });
  assert.strictEqual(h.connectCalls.length, 0);
  assert.strictEqual(lastDiagnostic(h), "content_origin_mismatch", "origin mismatch is diagnosed");

  const extraField = await h.dispatch({
    type: "content_script.detection",
    detection: {
      origin: "https://example.com",
      signals: { urlKeywordMatched: true, passwordInputPresent: true, authFormHintPresent: false },
      password: "secret-value",
    },
  }, contentSender);
  assertJsonEqual(extraField, { ok: false, error: "forbidden" });
  assert.strictEqual(h.connectCalls.length, 0);
  assert.strictEqual(lastDiagnostic(h), "content_schema_rejected", "schema rejection is diagnosed");

  const noSignals = await h.dispatch({
    type: "content_script.detection",
    detection: {
      origin: "https://example.com",
      signals: { urlKeywordMatched: false, passwordInputPresent: false, authFormHintPresent: false },
    },
  }, contentSender);
  assertJsonEqual(noSignals, { ok: true, skipped: true, response: null });
  assert.strictEqual(h.connectCalls.length, 0);
  const lastState = h.popupMessages[h.popupMessages.length - 1];
  assert.ok(lastState && lastState.type === "popup.status_update", "no-signal result is broadcast to popup");
  assert.strictEqual(lastState.state.notice, "no_sensitive_signals");
  assert.strictEqual(lastState.state.diagnostic, "content_no_signals", "no-signal diagnostic is published");

  const failure = await h.dispatch(
    { type: "content_script.failure", code: "content_script_failed" },
    contentSender);
  assertJsonEqual(failure, { ok: true });
  assert.strictEqual(lastDiagnostic(h), "content_script_failed", "content script failure is diagnosed");

  const invalidFailure = await h.dispatch(
    { type: "content_script.failure", code: "raw error text" },
    contentSender);
  assertJsonEqual(invalidFailure, { ok: false, error: "forbidden" });
  assert.strictEqual(lastDiagnostic(h), "content_schema_rejected", "unknown failure code is rejected");
}

async function testProtectionStatusAggregateValidation() {
  const h = createHarness();
  const api = h.context.CueBlindBackground;
  const states = ["protected", "attention_required", "partially_protected", "unavailable", "unknown"];
  const aggregate = (...channels) => {
    const has = (...wanted) => channels.some((state) => wanted.includes(state));
    if (!channels.some((state) => state !== "protected")) {
      return "protected";
    }
    if (has("protected", "partially_protected")) {
      return "partially_protected";
    }
    return ["unavailable", "attention_required"].find((state) => has(state)) ?? "unknown";
  };

  for (const camera of states) {
    for (const screen of states) {
      for (const audio of states) {
        const overall = aggregate(camera, screen, audio);
        for (const claimed of states) {
          assert.strictEqual(
            api.validateInboundMessage({
              schemaVersion: 2, type: "protection.status", requestId: "req-1",
              overall: claimed, camera, screen, audio, details: [],
            }, "req-1").ok,
            claimed === overall,
            `${camera}/${screen}/${audio} as ${claimed}`);
        }
      }
    }
  }

  // The message of the version before, which knew only video.
  assert.strictEqual(
    api.validateInboundMessage({
      schemaVersion: 1, type: "protection.status", requestId: "req-1",
      overall: "protected", audio: "protected", video: "protected", details: [],
    }, "req-1").ok,
    false);

  const h2 = createHarness();
  const resultPromise = h2.dispatch(
    { type: "popup.set_protection", target: "obs_camera", cameraProtection: false, screenProtection: false, audioProtection: true },
    popupSender);
  const port = h2.lastPort;
  const request = port.posted[0];
  port.emitMessage({
    schemaVersion: 2,
    type: "protection.status",
    requestId: request.requestId,
    overall: "protected",
    camera: "unavailable",
    screen: "unavailable",
    audio: "unavailable",
    details: [],
  });
  assertJsonEqual(await resultPromise, { ok: false, error: "invalid_inbound_message" });
  assert.strictEqual(
    h2.popupMessages.some((entry) => entry.type === "popup.status_update"
      && entry.state.response
      && entry.state.response.overall === "protected"),
    false,
    "contradictory protected status is never delivered to popup");
}

async function testInboundValidationRequestIdAndReconnectPolicy() {
  const h = createHarness();
  const first = h.dispatch(
    { type: "popup.set_protection", target: "obs_camera", cameraProtection: false, screenProtection: false, audioProtection: true },
    popupSender);
  const firstPort = h.lastPort;
  const request = firstPort.posted[0];
  firstPort.emitMessage({
    schemaVersion: 2,
    type: "protection.status",
    requestId: "wrong-request-id",
    overall: "protected",
    camera: "unavailable",
    screen: "unavailable",
    audio: "protected",
    details: [],
  });
  const mismatch = await first;
  assertJsonEqual(mismatch, { ok: false, error: "invalid_request_id" });
  assert.strictEqual(lastDiagnostic(h), "native_response_invalid", "invalid response is diagnosed");
  assert.strictEqual(firstPort.disconnected, true, "mismatched response discards the connection");

  const second = h.dispatch(
    { type: "popup.set_protection", target: "obs_camera", cameraProtection: false, screenProtection: false, audioProtection: true },
    popupSender);
  assert.strictEqual(h.connectCalls.length, 2, "next user request creates one new connection");
  const secondPort = h.lastPort;
  secondPort.emitDisconnect();
  const disconnected = await second;
  assertJsonEqual(disconnected, { ok: false, error: "native_host_unavailable" });
  assert.strictEqual(lastDiagnostic(h), "native_host_disconnected", "disconnect is diagnosed");
  assert.strictEqual(h.connectCalls.length, 2, "disconnect does not trigger an automatic reconnect loop");
  assert.ok(h.popupMessages.some((entry) => entry.type === "popup.status_update"
    && entry.state.connection === "disconnected" && entry.state.error === "native_host_unavailable"));

  const third = h.dispatch(
    { type: "popup.set_protection", target: "obs_camera", cameraProtection: false, screenProtection: false, audioProtection: true },
    popupSender);
  assert.strictEqual(h.connectCalls.length, 3);
  h.lastPort.emitMessage(validStatus(h.lastPort.posted[0].requestId));
  assert.strictEqual((await third).ok, true);
}

async function testSenderValidationAndInspectActiveTab() {
  const h = createHarness();
  const unauthorized = await h.dispatch({ type: "popup.inspect_active_tab" }, {
    id: "different-extension-id",
    url: "chrome-extension://different-extension-id/popup.html",
  });
  assertJsonEqual(unauthorized, { ok: false, error: "forbidden" });

  const contentAttempt = await h.dispatch({ type: "popup.inspect_active_tab" }, contentSender);
  assertJsonEqual(contentAttempt, { ok: false, error: "forbidden" });

  const inspectResult = await h.dispatch({ type: "popup.inspect_active_tab" }, popupSender);
  assertJsonEqual(inspectResult, { ok: true, requested: true });
  assert.strictEqual(h.executedScripts.length, 1);
  assertJsonEqual(h.executedScripts[0], { target: { tabId: 7 }, files: ["detect.js", "content-script.js"] });
  assert.strictEqual(lastDiagnostic(h), "inspect_injected", "injection success is diagnosed");

  h.setTabs([{ id: 8, url: "chrome://settings" }]);
  const unsupported = await h.dispatch({ type: "popup.inspect_active_tab" }, popupSender);
  assertJsonEqual(unsupported, { ok: false, error: "unsupported_tab" });
  assert.strictEqual(lastDiagnostic(h), "inspect_unsupported_tab", "unsupported tab is diagnosed");

  const state = await h.dispatch({ type: "popup.get_state" }, popupSender);
  assert.strictEqual(state.ok, true);
  assert.strictEqual(state.state.connection, "disconnected");
}

function testAllowedMessageDirectionAndContractsShape() {
  const h = createHarness();
  const api = h.context.CueBlindBackground;
  assert.ok(api, "test hook is available");

  assert.strictEqual(api.validateOutboundMessage({
    schemaVersion: 2,
    type: "protection.status",
    requestId: "req-1",
    overall: "unavailable",
    camera: "unavailable",
    screen: "unavailable",
    audio: "unavailable",
    details: [],
  }), false, "response type cannot be sent to Native Host");

  assert.strictEqual(api.validateOutboundMessage({
    schemaVersion: 2,
    type: "protection.set",
    requestId: "req-1",
    target: "obs_camera",
    cameraProtection: false, screenProtection: false, audioProtection: true,
    source: "automatic_mode",
  }), false, "automatic source is not allowed from popup");

  assert.strictEqual(api.validateInboundMessage({
    schemaVersion: 2,
    type: "protocol.error",
    requestId: "req-1",
    code: "invalid_schema",
    message: "Text not in the catalog",
  }, "req-1").ok, false, "protocol.error message must be canonical");

  assert.strictEqual(api.isValidOrigin("https://example.com"), true);
  assert.strictEqual(api.isValidOrigin("https://example.com:8443"), true);
  assert.strictEqual(api.isValidOrigin("http://[::1]:8080"), true);
  assert.strictEqual(api.isValidOrigin("https://example.com."), false, "trailing dot host is rejected");
  assert.strictEqual(api.isValidOrigin("https://under_score.test"), false, "underscore host is rejected");
  assert.strictEqual(api.isValidOrigin("https://example.com:443"), false, "default port is rejected");
  assert.strictEqual(api.isValidOrigin("https://example.com/login"), false);
  assert.strictEqual(api.isValidOrigin("https://example.com/?q=1"), false);
  assert.strictEqual(api.isValidOrigin("https://Example.com"), false);
  assert.strictEqual(api.isValidOrigin("https://user@example.com"), false);
  assert.strictEqual(api.isValidOrigin("https://exa mple.com"), false);
}

/** An input element with only what the detection may look at; reading its value fails the test. */
function fakeInput(attributes = {}, { visible = true, label = "", ...properties } = {}) {
  const input = {
    getAttribute: (name) => attributes[name] ?? null,
    checkVisibility: () => visible,
    get labels() { throw new Error("slow in Chrome after every change of the page"); },
    disabled: false,
    readOnly: false,
    get value() { throw new Error("the value was read"); },
    ...properties,
  };
  fakeLabels.set(input, label ? [{ textContent: "", control: input }, { textContent: label, control: input }] : []);
  return input;
}
const fakeLabels = new Map();
const fakeRoot = (getInputs, getElements = () => []) => ({
  querySelectorAll: (selector) => {
    assert.ok(["input", "label", "*"].includes(selector), selector);
    if (selector === "label") {
      return [{ textContent: "카드 번호", control: null }, ...getInputs().flatMap((input) => fakeLabels.get(input))];
    }
    return selector === "input" ? getInputs() : getElements();
  },
});

function testContentScriptSendsMinimalDetectionAndFailure() {
  function runContentScript(location, document) {
    const messages = [];
    const chrome = {
      runtime: {
        lastError: undefined,
        sendMessage(message, callback) {
          messages.push(JSON.parse(JSON.stringify(message)));
          if (typeof callback === "function") {
            callback();
          }
        },
      },
    };
    const window = {};
    window.top = window;
    const context = { chrome, location, document, window, performance };
    vm.createContext(context);
    vm.runInContext(contentScriptSource, context, { filename: "content-script.js" });
    return messages;
  }

  const detectionMessages = runContentScript(
    {
      protocol: "https:",
      origin: "https://accounts.google.com",
      hostname: "accounts.google.com",
      pathname: "/v3/signin/identifier",
    },
    fakeRoot(() => [fakeInput({ type: "password", autocomplete: "current-password" })]));
  assert.strictEqual(detectionMessages.length, 1);
  assertJsonEqual(detectionMessages[0], {
    type: "content_script.detection",
    detection: {
      origin: "https://accounts.google.com",
      signals: {
        urlKeywordMatched: true,
        passwordInputPresent: true,
        authFormHintPresent: true,
      },
    },
  });
  const serialized = JSON.stringify(detectionMessages[0]);
  assert.ok(!serialized.includes("/v3/signin"), "path is not sent");
  assert.ok(!serialized.includes("password\""), "password field is not sent");

  const unsupportedMessages = runContentScript(
    { protocol: "chrome:", origin: "null", hostname: "", pathname: "" },
    { querySelectorAll() { return []; } });
  assertJsonEqual(unsupportedMessages[0], {
    type: "content_script.failure",
    code: "content_script_unsupported_page",
  });

  const failedMessages = runContentScript(
    {
      protocol: "https:",
      origin: "https://example.com",
      hostname: "example.com",
      pathname: "/",
    },
    {
      querySelectorAll() { throw new Error("dom failure secret"); },
    });
  assertJsonEqual(failedMessages[0], {
    type: "content_script.failure",
    code: "content_script_failed",
  });
}

// Most tests show the same for camera and screen.
const CHANNEL_PAIR = ["camera", "screen"];
const PICTURE_DETAILS = [
  "obs_program_scene_verified", "obs_privacy_scene_inactive", "obs_transition_in_progress", "obs_sources_excluded",
];
const status = (audio, video, overall, details = []) => ({
  type: "protection.status", overall, camera: video, screen: video, audio, details: details.flatMap((detail) =>
    PICTURE_DETAILS.includes(detail) ? CHANNEL_PAIR.map((channel) => `${detail}:${channel}`) : [detail]),
});
const PROTECTED = status("protected", "protected", "protected", ["obs_microphones_muted", "obs_program_scene_verified"]);
const popupState = (extra) => ({
  connection: "connected", response: null, error: null, notice: null, diagnostic: null, responseAgeMs: null, ...extra,
});
const setRequests = (popup) => popup.sent.filter(({ type }) => type === "popup.set_protection");
const audioRequest = (enabled) => ({
  type: "popup.set_protection", target: "obs_microphones", cameraProtection: false, screenProtection: false, audioProtection: enabled,
});
const cameraRequest = (enabled) => ({
  type: "popup.set_protection", target: "obs_camera", cameraProtection: enabled, screenProtection: false, audioProtection: false,
});

function createPopup(initialState, extensionOrigin = `chrome-extension://${EXTENSION_ID}/`) {
  const popupPath = path.join(path.dirname(backgroundPath), "popup.js");
  const elements = {};
  const timers = new Map();
  const polls = new Map(); // The automatic status query, kept apart from the expiry timer.
  let nextTimer = 0;
  let onMessage = null;
  const popup = {
    elements, timers, polls, sent: [], access: false, userAnswer: true,
    query: { ok: false, error: "native_host_unavailable" },
    answer: () => ({ ok: false, error: "native_host_unavailable" }),
    push: (state) => onMessage({ type: "popup.status_update", state }),
  };
  const document = {
    getElementById(id) {
      elements[id] ??= { textContent: "", checked: false, dataset: {}, addEventListener(type, fn) { this[type] = fn; } };
      return elements[id];
    },
  };
  const chrome = {
    permissions: {
      async contains(wanted) {
        assertJsonEqual(wanted, { origins: ["http://*/*", "https://*/*"] });
        return popup.access;
      },
      async request() {
        if (popup.userAnswer === null) {
          throw new Error("Only permissions specified in the manifest may be requested.");
        }
        popup.access = popup.userAnswer;
        return popup.access;
      },
      async remove() { popup.access = false; return true; },
    },
    runtime: {
      getURL: (name) => `${extensionOrigin}${name}`,
      onMessage: { addListener(fn) { onMessage = fn; } },
      async sendMessage(message) {
        popup.sent.push(message);
        switch (message.type) {
          case "popup.get_state": return { ok: true, state: initialState };
          case "popup.query_status": return popup.query;
          case "popup.set_protection": return popup.answer(message);
          default: return { ok: true };
        }
      },
    },
  };
  const context = {
    chrome,
    document,
    setTimeout(fn, delay) {
      nextTimer += 1;
      (delay === 100 || delay === 2000 ? polls : timers).set(nextTimer, { fn, delay });
      return nextTimer;
    },
    clearTimeout(id) { timers.delete(id); polls.delete(id); },
  };
  vm.runInNewContext(fs.readFileSync(popupPath, "utf8"), context, { filename: popupPath });
  popup.poll = async () => {
    assert.strictEqual(polls.size, 1, "exactly one status query is scheduled");
    const [[id, timer]] = polls;
    polls.delete(id);
    await timer.fn();
  };
  popup.pollDelay = () => [...polls.values()][0].delay;
  popup.expire = () => {
    assert.strictEqual(timers.size, 1, "exactly one expiry timer is pending");
    const [[id, timer]] = timers;
    timers.delete(id);
    timer.fn();
  };
  // Like a real click: a switch that is not known turns on.
  popup.click = (key) => {
    const choice = elements[`${key}-choice`];
    choice.checked = choice.indeterminate || !choice.checked;
    choice.indeterminate = false;
    return choice.change();
  };
  return popup;
}

async function openPopup(extra = {}) {
  const popup = createPopup(popupState(extra));
  await new Promise(setImmediate);
  return popup;
}

const switchOf = (popup, key) => {
  const { indeterminate, checked } = popup.elements[`${key}-choice`];
  return indeterminate ? null : checked;
};

async function testPopupShowsUserDisabledChannel() {
  const popup = await openPopup({
    responseAgeMs: 0,
    response: status("attention_required", "protected", "partially_protected", ["audio_protection_disabled_by_user"]),
  });
  assert.strictEqual(popup.elements.audio.textContent, "꺼짐");
  assert.strictEqual(popup.elements.camera.textContent, "보호 중 (확인됨)");
  assert.strictEqual(popup.elements.overall.textContent, "부분 보호");
  assert.strictEqual(switchOf(popup, "audio"), false);

  // Switched off on purpose in both channels: nothing needs attention.
  popup.push(popupState({
    responseAgeMs: 0,
    response: status("attention_required", "attention_required", "attention_required",
      ["audio_protection_disabled_by_user", "camera_protection_disabled_by_user", "screen_protection_disabled_by_user"]),
  }));
  assert.strictEqual(popup.elements.overall.textContent, "보호 꺼짐");
  assert.strictEqual(popup.elements.message.textContent, "");
}

async function testPopupDoesNotShowStaleProtection() {
  const staleLabel = "마지막 확인 시 보호 중 · 현재 확인 안 됨";
  const assertStale = (popup) => {
    assert.strictEqual(popup.elements.overall.textContent, "현재 확인 안 됨");
    for (const id of ["camera", "screen", "audio"]) {
      assert.strictEqual(popup.elements[id].textContent, staleLabel);
      assert.notStrictEqual(popup.elements[`${id}-choice`].dataset.tone, "ok", "the switch is not green");
      assert.notStrictEqual(popup.elements[id].dataset.tone, "ok", "not coloured as protected");
    }
    assert.ok(popup.elements.message.textContent.includes("확인하지 못하고 있습니다"));
  };

  // Opened long after the last answer, or with an unusable age: never shown as protected.
  for (const responseAgeMs of [10000, 60000, -1, undefined, null]) {
    const popup = await openPopup({ response: PROTECTED, responseAgeMs });
    assertStale(popup);
    assert.strictEqual(popup.timers.size, 0);
  }

  // Left open: the label expires for the remaining time only.
  const open = await openPopup({ response: PROTECTED, responseAgeMs: 4000 });
  assert.strictEqual(open.elements.audio.textContent, "보호 중 (확인됨)");
  assert.strictEqual(open.elements.audio.dataset.tone, "ok");
  assert.strictEqual([...open.timers.values()][0].delay, 6000);
  open.expire();
  assertStale(open);

  // A new answer restores the label and restarts a single timer.
  open.push(popupState({ response: PROTECTED, responseAgeMs: 0 }));
  assert.strictEqual(open.elements.audio.textContent, "보호 중 (확인됨)");
  assert.strictEqual([...open.timers.values()][0].delay, 10000);

  // An unrelated message is not overwritten, and a cleared response cancels the timer.
  open.elements.message.textContent = "다른 안내";
  open.expire();
  assert.strictEqual(open.elements.audio.textContent, staleLabel);
  assert.strictEqual(open.elements.message.textContent, "다른 안내");
  open.push(popupState({ response: PROTECTED, responseAgeMs: 0 }));
  open.push(popupState({}));
  assert.strictEqual(open.timers.size, 0);
  assert.strictEqual(open.elements.audio.textContent, "확인되지 않음");
}

async function testPopupSwitchFollowsKnownState() {
  const switchFor = async (video, details = []) =>
    switchOf(await openPopup({ response: status("unavailable", video, "unavailable", details), responseAgeMs: 0 }), "camera");
  assert.strictEqual(await switchFor("protected"), true);
  assert.strictEqual(await switchFor("attention_required", ["camera_protection_disabled_by_user", "screen_protection_disabled_by_user"]), false);
  assert.strictEqual(await switchFor("attention_required", ["obs_privacy_scene_inactive"]), false, "one click turns it on again");
  assert.strictEqual(await switchFor("unavailable", ["obs_not_reachable"]), false);

  // Not known is never shown as "off".
  assert.strictEqual(await switchFor("unknown"), null);
  assert.strictEqual(await switchFor("unavailable", ["agent_unavailable"]), null);
  for (const response of [null, { type: "protocol.error", code: "invalid_schema" }]) {
    assert.strictEqual(switchOf(await openPopup({ response }), "camera"), null);
  }

  // Opening the popup and receiving answers never sends a request by itself.
  const popup = await openPopup({ response: PROTECTED, responseAgeMs: 0 });
  popup.push(popupState({ response: status("protected", "attention_required", "partially_protected"), responseAgeMs: 0 }));
  assert.strictEqual(switchOf(popup, "camera"), false);
  assert.strictEqual(setRequests(popup).length, 0);

  // A transition proves nothing: the switch keeps what the user asked for.
  popup.answer = () => ({ ok: true, response: status("protected", "unknown", "partially_protected", ["obs_transition_in_progress"]) });
  await popup.click("camera");
  assert.strictEqual(switchOf(popup, "camera"), true);
  assert.strictEqual(popup.elements.camera.textContent, "알 수 없음");
}

async function testPopupAppliesEachSwitchAtOnce() {
  // One click is enough, and only the clicked channel is changed.
  const one = await openPopup();
  one.answer = () => ({ ok: true, response: status("unknown", "protected", "partially_protected") });
  await one.click("camera");
  assertJsonEqual(setRequests(one), [cameraRequest(true)]);
  assert.strictEqual(one.elements.camera.textContent, "보호 중 (확인됨)");
  assert.strictEqual(switchOf(one, "audio"), null);
  one.answer = () => ({ ok: true, response: status("unknown", "attention_required", "attention_required", ["camera_protection_disabled_by_user", "screen_protection_disabled_by_user"]) });
  await one.click("camera");
  assertJsonEqual(setRequests(one)[1], cameraRequest(false));
  assert.strictEqual(one.elements.camera.textContent, "꺼짐");

  // Both switched quickly: one request at a time, and no channel looks protected before its answer.
  const both = await openPopup();
  const waiting = [];
  both.answer = () => new Promise((resolve) => waiting.push(resolve));
  const done = both.click("audio");
  both.click("camera");
  assert.strictEqual(both.elements.audio.textContent, "적용 중…");
  assert.strictEqual(both.elements.camera.textContent, "적용 중…");
  assert.notStrictEqual(both.elements["audio-choice"].dataset.tone, "ok");
  await new Promise(setImmediate);
  assertJsonEqual(setRequests(both), [audioRequest(true)]);
  waiting.shift()({ ok: true, response: status("protected", "attention_required", "partially_protected") });
  await new Promise(setImmediate);
  assertJsonEqual(setRequests(both), [audioRequest(true), cameraRequest(true)]);
  assert.strictEqual(both.elements.audio.textContent, "보호 중 (확인됨)");
  assert.strictEqual(both.elements.camera.textContent, "적용 중…");
  assert.strictEqual(switchOf(both, "camera"), true, "an answer for audio does not undo the video click");
  waiting.shift()({ ok: true, response: PROTECTED });
  await done;
  assert.strictEqual(both.elements.overall.textContent, "보호 중 (확인됨)");
  assert.strictEqual(both.polls.size, 1, "checked again while open");

  // Switched back while waiting: the last choice wins.
  const undone = both.click("audio");
  await new Promise(setImmediate);
  both.click("audio");
  waiting.shift()({ ok: true, response: status("attention_required", "protected", "partially_protected", ["audio_protection_disabled_by_user"]) });
  await new Promise(setImmediate);
  assertJsonEqual(setRequests(both).slice(2), [audioRequest(false), audioRequest(true)]);
  assert.strictEqual(both.elements.audio.textContent, "적용 중…");
  waiting.shift()({ ok: true, response: PROTECTED });
  await undone;
  assert.strictEqual(switchOf(both, "audio"), true);
}

async function testPopupShowsRefusedSwitch() {
  // Audio is not set up: the switch goes back, the reason stays, and video is still applied.
  const notConfigured = status("unavailable", "protected", "partially_protected", ["audio_protection_not_configured"]);
  const popup = await openPopup();
  popup.query = { ok: true, response: notConfigured };
  popup.answer = ({ target }) => ({
    ok: true, response: target === "obs_camera" ? notConfigured : { type: "protocol.error", code: "invalid_schema" },
  });
  const done = popup.click("audio");
  popup.click("camera");
  await done;
  assert.strictEqual(switchOf(popup, "audio"), false);
  assert.strictEqual(switchOf(popup, "camera"), true);
  assert.strictEqual(popup.elements.audio.textContent, "사용 불가");
  assert.ok(popup.elements["audio-note"].textContent.includes("'오디오 보호'를 켜고"));
  assert.ok(popup.elements.message.textContent.startsWith("오디오: Agent가 요청을 거부했습니다."));
  await popup.poll();
  assert.ok(popup.elements.message.textContent.startsWith("오디오:"), "an automatic query keeps the reason");

  // No host at all: neither on nor off is claimed.
  const offline = await openPopup();
  await offline.click("camera");
  assert.strictEqual(switchOf(offline, "camera"), null);
  assert.strictEqual(offline.elements.camera.textContent, "확인되지 않음");
  assert.ok(offline.elements.message.textContent.includes("CueBlind에 연결할 수 없습니다"));
}

async function testStatusQueryIsReadOnlyAndQuiet() {
  const h = createHarness();
  const query = () => h.dispatch({ type: "popup.query_status" }, popupSender);
  for (const sender of [contentSender, { id: "other", url: popupSender.url }]) {
    assertJsonEqual(await h.dispatch({ type: "popup.query_status" }, sender), { ok: false, error: "forbidden" });
  }
  assertJsonEqual(
    await h.dispatch({ type: "popup.query_status", target: "obs_camera" }, popupSender),
    { ok: false, error: "forbidden" });
  assert.strictEqual(h.connectCalls.length, 0);

  const first = query();
  const port = h.lastPort;
  assert.deepStrictEqual(Object.keys(port.posted[0]).sort(), ["optional", "requestId", "schemaVersion", "type"]);
  assert.strictEqual(port.posted[0].type, "protection.query");
  const updates = h.popupMessages.length;
  port.emitMessage(validStatus(port.posted[0].requestId));
  assert.strictEqual((await first).response.type, "protection.status");
  assert.strictEqual(h.popupMessages.length, updates, "an answer is not published over a user result");
  const { state } = await h.dispatch({ type: "popup.get_state" }, popupSender);
  assert.strictEqual(state.connection, "connected");
  assert.strictEqual(state.response.type, "protection.status", "a reopened popup starts from the last answer");

  // An Agent or host without this message type: the last known status is kept.
  const refused = query();
  port.emitMessage({
    schemaVersion: 2, type: "protocol.error", requestId: port.posted[1].requestId,
    code: "unknown_message_type", message: "Message type is not allowed.",
  });
  assert.strictEqual((await refused).response.type, "protocol.error");
  assert.strictEqual((await h.dispatch({ type: "popup.get_state" }, popupSender)).state.response.type, "protection.status");

  const api = h.context.CueBlindBackground;
  const valid = { schemaVersion: 2, type: "protection.query", requestId: "req-1" };
  assert.strictEqual(api.validateOutboundMessage(valid), true);
  assert.strictEqual(api.validateOutboundMessage({ ...valid, origin: "https://example.com" }), false);
  assert.strictEqual(api.validateOutboundMessage({ ...valid, schemaVersion: 1 }), false);
}

async function testStatusQueryNeverBlocksUserRequest() {
  const setMessage = { type: "popup.set_protection", target: "obs_camera", cameraProtection: true, screenProtection: false, audioProtection: false };
  const h = createHarness();
  const query = h.dispatch({ type: "popup.query_status" }, popupSender);
  const set = h.dispatch(setMessage, popupSender);
  const port = h.lastPort;
  assert.strictEqual(port.posted.length, 1, "the user request waits for the answer");
  port.emitMessage(validStatus(port.posted[0].requestId));
  await query;
  await new Promise(setImmediate);
  assert.strictEqual(port.posted[1].type, "protection.set");

  // The other way round the query gives way.
  assertJsonEqual(await h.dispatch({ type: "popup.query_status" }, popupSender), { ok: false, error: "request_in_flight" });
  assert.strictEqual(lastDiagnostic(h), "native_request_sent");
  port.emitMessage(validStatus(port.posted[1].requestId));
  assert.strictEqual((await set).ok, true);

  // The host is lost during the query: the user request still runs, on a new connection.
  const lost = h.dispatch({ type: "popup.query_status" }, popupSender);
  const retried = h.dispatch(setMessage, popupSender);
  port.emitDisconnect();
  assertJsonEqual(await lost, { ok: false, error: "native_host_unavailable" });
  await new Promise(setImmediate);
  assert.strictEqual(h.ports.length, 2);
  h.lastPort.emitMessage(validStatus(h.lastPort.posted[0].requestId));
  assert.strictEqual((await retried).ok, true);
}

async function testPopupQueriesStatusWhileOpen() {
  const queries = (popup) => popup.sent.filter(({ type }) => type === "popup.query_status").length;
  const isProtected = { ok: true, response: PROTECTED };
  const popup = createPopup(popupState({ response: PROTECTED, responseAgeMs: 60000 }));
  popup.query = isProtected;
  await new Promise(setImmediate);

  // Opened with an old answer: checked at once, and kept current without any click.
  assert.strictEqual(popup.elements.overall.textContent, "보호 중 (확인됨)");
  assert.strictEqual(switchOf(popup, "camera"), true);
  await popup.poll();
  assert.strictEqual(queries(popup), 2);
  assert.strictEqual([...popup.timers.values()][0].delay, 10000, "a new answer restarts the expiry");
  popup.query = { ok: true, response: status("protected", "attention_required", "partially_protected", ["obs_privacy_scene_inactive"]) };
  await popup.poll();
  assert.strictEqual(popup.elements.camera.textContent, "확인 필요");
  assert.strictEqual(popup.elements["camera-note"].textContent, "OBS가 보호 장면이 아닙니다.");
  assert.strictEqual(setRequests(popup).length, 0, "a query never applies protection");

  // A failure text of the user's own action is kept, while the states stay current.
  popup.elements.message.textContent = "실패 안내";
  popup.query = isProtected;
  await popup.poll();
  assert.strictEqual(popup.elements.camera.textContent, "보호 중 (확인됨)");
  assert.strictEqual(popup.elements.message.textContent, "실패 안내");

  // A connection error is removed once an answer arrives, and a busy worker is asked again later.
  popup.push(popupState({ connection: "disconnected", error: "native_host_unavailable" }));
  popup.query = { ok: false, error: "request_in_flight" };
  await popup.poll();
  assert.ok(popup.elements.message.textContent.includes("CueBlind에 연결할 수 없습니다"));
  popup.query = isProtected;
  await popup.poll();
  assert.strictEqual(popup.elements.connection.textContent, "연결됨");
  assert.strictEqual(popup.elements.message.textContent, "");

  // No host, or one that does not know the message: no retry loop, and the old answer still expires.
  for (const failure of [
    { ok: false, error: "native_host_unavailable" },
    { ok: true, response: { type: "protocol.error", code: "unknown_message_type" } },
  ]) {
    popup.answer = () => isProtected;
    await popup.click("camera");
    popup.query = failure;
    await popup.poll();
    assert.strictEqual(popup.polls.size, 0);
    assert.strictEqual(popup.elements.overall.textContent, "보호 중 (확인됨)");
    popup.expire();
    assert.strictEqual(popup.elements.overall.textContent, "현재 확인 안 됨");
  }
}

async function testPopupExplainsDetails() {
  const show = async (details, responseAgeMs = 0) => {
    const { elements } = await openPopup({
      responseAgeMs, response: status("unavailable", "unavailable", "unavailable", details),
    });
    return [elements["audio-note"].textContent, elements["camera-note"].textContent, elements.notice.textContent];
  };
  const providerFailed = "CueBlind가 보호 상태를 확인하지 못했습니다. CueBlind 창을 확인해 주세요.";

  // OBS is closed: one instruction instead of the codes of both channels.
  const [audio, video, closed] = await show(["provider_unavailable", "obs_not_reachable"]);
  assertJsonEqual([audio, video], ["", ""]);
  assert.ok(closed.startsWith("OBS에 연결할 수 없습니다."), closed);
  assert.strictEqual(closed.split("\n").length, 1);

  // Each reason stands with its own channel.
  assertJsonEqual(await show(["obs_microphone_live", "obs_privacy_scene_inactive"]),
    ["OBS에 음소거되지 않은 마이크가 있습니다.", "OBS가 보호 장면이 아닙니다.", ""]);

  // Without another reason a provider failure is still reported, once; a confirmed channel does not hide it.
  assertJsonEqual(await show(["provider_quarantined", "provider_apply_failed"]), ["", "", providerFailed]);
  assert.strictEqual((await show(["obs_microphones_muted", "provider_query_failed"]))[2], providerFailed);

  // Already explained elsewhere, and a code this version does not know.
  assertJsonEqual(await show(["agent_unavailable"]), ["", "", ""]);
  assertJsonEqual(await show(["new_code"]), ["", "", "new_code"]);

  // A confirmation is not repeated as a fact once the answer has expired.
  const confirmed = ["obs_microphones_muted", "obs_program_scene_verified"];
  assert.ok((await show(confirmed)).slice(0, 2).every((note) => note.includes("다른 앱은 보호되지 않습니다")));
  assertJsonEqual(await show(confirmed, 60000), ["", "", ""]);

  // What the user excluded is named with its own channel.
  const excluded = await show(["obs_microphones_excluded", "obs_sources_excluded"]);
  assert.ok(excluded[0].includes("소리는 계속") && excluded[1].includes("소스는 계속") && excluded[2] === "");
}

async function testPopupReportsPageCheck() {
  const popup = await openPopup({ response: PROTECTED, responseAgeMs: 0 });
  await popup.elements.inspect.click();
  popup.push(popupState({ notice: "no_sensitive_signals" }));
  assert.strictEqual(popup.elements.message.textContent, "민감 신호가 감지되지 않았습니다.");
  assert.strictEqual(popup.elements.overall.textContent, "보호 중 (확인됨)", "the page check does not clear the status");

  const found = (response) => popup.push(popupState({ response, responseAgeMs: 0, diagnostic: "native_response_received" }));
  await popup.elements.inspect.click();
  found(status("attention_required", "attention_required", "attention_required"));
  assert.ok(popup.elements.message.textContent.includes("보호를 켜 주세요"));
  found(PROTECTED);
  assert.ok(popup.elements.message.textContent.includes("보호가 켜져 있습니다"));

  // The next switch ends the page check.
  popup.answer = () => ({ ok: true, response: PROTECTED });
  await popup.click("camera");
  assert.strictEqual(popup.elements.message.textContent, "");
}

const flush = () => new Promise(setImmediate);
const pageDetection = (passwordInputPresent = true) => ({
  type: "content_script.detection",
  detection: {
    origin: "https://example.com",
    signals: { urlKeywordMatched: false, passwordInputPresent, authFormHintPresent: false },
  },
});

async function testOpenTabsAreWatchedAtOnce() {
  const h = createHarness();
  h.setTabs([{ id: 3, url: "https://example.com/" }, { id: 4, url: "https://example.com/", discarded: true }]);
  await h.changeAccess(false);
  await flush();
  assert.strictEqual(h.executedScripts.length, 0);
  await h.changeAccess(true);
  await flush();
  // The harness raises both events that start watching.
  assertJsonEqual(h.executedScripts, Array(2).fill({
    target: { tabId: 3, allFrames: true }, files: ["detect.js", "page-watch.js"], injectImmediately: true,
  }));
}

async function testPageWatchFollowsSiteAccess() {
  const h = createHarness();
  await h.changeAccess(false);
  assert.strictEqual(h.registered.size, 0, "nothing runs on pages without the user's permission");
  assert.strictEqual(h.connectCalls.length, 0);
  await h.changeAccess(true);
  assert.strictEqual(h.connectCalls.length, 1, "the host is started before the first login page");
  assert.strictEqual(h.lastPort.posted.length, 1);
  assert.strictEqual(h.lastPort.posted[0].type, "protection.query", "changes nothing");
  assertJsonEqual(h.lastPort.posted[0].optional, { ...TOLD_VERSION, pageAccess: true });
  h.lastPort.emitMessage(validStatus(h.lastPort.posted[0].requestId));
  await flush();
  assertJsonEqual([...h.registered.values()], [{
    id: "cueblind-page-watch",
    js: ["detect.js", "page-watch.js"],
    matches: ["http://*/*", "https://*/*"],
    allFrames: true,
    matchOriginAsFallback: true,
    runAt: "document_start",
  }]);
  await h.changeAccess(false);
  assert.strictEqual(h.registered.size, 0);
  assert.strictEqual(h.lastPort.posted.at(-1).optional.pageAccess, false, "CueBlind learns that it was turned off");

  // Added but not allowed yet: CueBlind can tell the user the next step.
  const added = createHarness();
  added.chrome.install();
  await flush();
  assert.strictEqual(added.registered.size, 0);
  assert.strictEqual(added.lastPort.posted.length, 1);
  assertJsonEqual(added.lastPort.posted[0].optional, { ...TOLD_VERSION, pageAccess: false });
}

async function testExtensionTellsCueBlindAgainAfterItsUpdate() {
  const h = createHarness();
  await h.changeAccess(true);
  h.lastPort.emitMessage(validStatus(h.lastPort.posted[0].requestId));
  await flush();

  // The setup ends the host. While it runs no new one starts.
  h.lastPort.emitDisconnect();
  const connect = h.chrome.runtime.connectNative;
  h.announceAgain();
  await flush();
  assert.strictEqual(h.connectCalls.length, 2);
  h.lastPort.emitDisconnect();
  await flush();
  h.announceAgain();
  await flush();
  assert.strictEqual(h.connectCalls.length, 3);
  h.lastPort.emitMessage(validStatus(h.lastPort.posted[0].requestId));
  await flush();

  // Without CueBlind it gives up, until something else needs the host.
  for (let tries = 0; tries < 3; tries += 1) {
    h.lastPort.emitDisconnect();
    await flush();
    assert.notStrictEqual(h.announceAgain(), false, "tries again");
    await flush();
  }
  h.lastPort.emitDisconnect();
  await flush();
  assert.strictEqual(h.announceAgain(), false, "but not for ever");
  assert.strictEqual(connect, h.chrome.runtime.connectNative);
}

async function testSensitivePagesAreReportedOnceAndCleared() {
  const h = createHarness();
  const first = h.connectPage(contentSender);
  first.emitMessage(pageDetection());
  const native = h.lastPort;
  assert.strictEqual(native.posted.length, 1);
  assert.strictEqual(native.posted[0].type, "sensitive_context.detected");
  assert.strictEqual(native.posted[0].confidence, "medium");

  // A second visible page changes nothing, and neither does leaving only one of them.
  const second = h.connectPage(contentSender);
  second.emitMessage(pageDetection());
  first.hide();
  native.emitMessage(validStatus(native.posted[0].requestId));
  await flush();
  assert.strictEqual(native.posted.length, 1);

  // A user action that is still running is neither lost nor made to fail.
  const user = h.dispatch(
    { type: "popup.set_protection", target: "obs_camera", cameraProtection: true, screenProtection: false, audioProtection: false },
    popupSender);
  second.hide();
  await flush();
  assert.strictEqual(native.posted.length, 2);
  assert.strictEqual(native.posted[1].type, "protection.set");
  native.emitMessage(validStatus(native.posted[1].requestId));
  assert.strictEqual((await user).ok, true);
  await flush();
  assertJsonEqual(native.posted[2], {
    optional: { ...TOLD_VERSION, pageAccess: false },
    schemaVersion: 2,
    type: "sensitive_context.detected",
    requestId: native.posted[2].requestId,
    origin: "https://example.com",
    signals: { urlKeywordMatched: false, passwordInputPresent: false, authFormHintPresent: false },
    confidence: "none",
  });

  // While that answer is awaited, a click waits instead of failing.
  const click = h.dispatch(
    { type: "popup.set_protection", target: "obs_camera", cameraProtection: false, screenProtection: false, audioProtection: false },
    popupSender);
  native.emitMessage(validStatus(native.posted[2].requestId));
  await flush();
  native.emitMessage(validStatus(native.posted[3].requestId));
  assert.strictEqual((await click).ok, true);
}

async function testPopupFollowsOutsideChangesQuickly() {
  const popup = createPopup(popupState());
  popup.query = { ok: true, response: validStatus("q1") };
  await new Promise(setImmediate);
  assert.strictEqual(popup.pollDelay(), 2000, "CueBlind is not running");
  popup.query = { ok: true, response: { ...validStatus("q2"), camera: "protected", details: ["obs_sources_hidden:camera"] } };
  await popup.poll();
  assert.strictEqual(popup.pollDelay(), 100);
}

async function testOpenSensitivePageIsReportedAgain() {
  const h = createHarness();
  await flush();
  const page = h.connectPage(contentSender);
  page.emitMessage(pageDetection());
  assert.strictEqual(h.repeat, null, "not while the answer is awaited");
  h.lastPort.emitMessage(validStatus(h.lastPort.posted[0].requestId));
  await flush();

  // CueBlind may have been started meanwhile.
  h.repeat();
  await flush();
  const native = h.lastPort;
  assert.strictEqual(native.posted.length, 2);
  assert.notStrictEqual(native.posted[1].requestId, native.posted[0].requestId);
  assertJsonEqual({ ...native.posted[1], requestId: "" }, JSON.parse(JSON.stringify({ ...native.posted[0], requestId: "" })));

  // The page is left while the repeated report is answered: that is still reported, and then it ends.
  page.hide();
  native.emitMessage(validStatus(native.posted[1].requestId));
  await flush();
  assert.strictEqual(native.posted[2].confidence, "none");
  native.emitMessage(validStatus(native.posted[2].requestId));
  await flush();
  assert.strictEqual(h.repeat, null);
}

async function testEachSiteIsReportedOnItsOwn() {
  const h = createHarness();
  const connect = (origin) => {
    const page = h.connectPage({ ...contentSender, url: `${origin}/login`, tab: { id: 7, url: `${origin}/login` } });
    page.emitMessage({ type: "content_script.detection", detection: { ...pageDetection().detection, origin } });
    return page;
  };
  const first = connect("https://a.example");
  const native = h.lastPort;
  const answer = async () => {
    native.emitMessage(validStatus(native.posted.at(-1).requestId));
    await flush();
  };
  const reports = () => native.posted.map(({ origin, confidence }) => `${origin.slice(8, 9)} ${confidence}`).join();
  await answer();
  const second = connect("https://b.example");
  await answer();
  assert.strictEqual(reports(), "a medium,b medium");

  // Left while the reports are repeated: nothing stays open in CueBlind.
  h.repeat();
  second.hide();
  await answer();
  await answer();
  assert.strictEqual(reports(), "a medium,b medium,a medium,b none");

  // The next page is reported before the one that it replaces is reported as left.
  first.hide();
  connect("https://c.example");
  await answer();
  await answer();
  assert.strictEqual(reports(), "a medium,b medium,a medium,b none,a none,c medium");
}

async function testOnlyAPossibleNextStepIsWaitedFor() {
  const h = createHarness();
  const connect = (tabId) => {
    const page = h.connectPage({ ...contentSender, tab: { ...contentSender.tab, id: tabId } });
    page.emitMessage(pageDetection());
    return page;
  };
  const answer = async () => {
    h.lastPort.emitMessage(validStatus(h.lastPort.posted.at(-1).requestId));
    await flush();
  };
  const confidences = () => h.lastPort.posted.map(({ confidence }) => confidence).join();

  // The next step appears in time: nothing is reported.
  const first = connect(7);
  await answer();
  first.emitDisconnect();
  await flush();
  connect(7);
  h.nextSteps.shift()();
  await flush();
  assert.strictEqual(confidences(), "medium");

  // A closed tab has no next step, and other tabs do not matter.
  h.chrome.closeTab(8);
  await flush();
  assert.strictEqual(confidences(), "medium");
  h.chrome.closeTab(7);
  await answer();
  assert.strictEqual(confidences(), "medium,none");

  // No next step.
  connect(7).emitDisconnect();
  await answer();
  assert.strictEqual(confidences(), "medium,none,medium");
  h.nextSteps.shift()();
  await answer();
  assert.strictEqual(confidences(), "medium,none,medium,none");
}

async function testSensitivePagePortIsValidated() {
  const h = createHarness();
  const rejected = [
    [contentSender, pageDetection(), "another.port"],
    [{ ...contentSender, frameId: 3, url: "https://other.example/" }, pageDetection()],
    [{ ...contentSender, frameId: 3, url: undefined }, pageDetection()],
    [{ ...contentSender, frameId: -1 }, pageDetection()],
    [{ ...contentSender, frameId: undefined }, pageDetection()],
    [{ ...contentSender, id: "other" }, pageDetection()],
    [popupSender, pageDetection()],
    [{ ...contentSender, tab: { id: 7, url: "https://evil.example/" } }, pageDetection()],
    [contentSender, pageDetection(false)],
    [contentSender, { ...pageDetection(), password: "x" }],
    [contentSender, { type: "popup.set_protection" }],
    [contentSender, { type: "page.hidden" }],
  ];
  for (const [sender, message, name] of rejected) {
    const port = h.connectPage(sender, name);
    port.emitMessage(message);
    assert.strictEqual(port.disconnected, true, JSON.stringify([sender, message, name]));
  }
  await flush();
  assert.strictEqual(h.connectCalls.length, 0, "nothing reaches the native host");
}

async function testEmbeddedFormIsReportedForItsPage() {
  const h = createHarness();
  const shop = { id: 7, url: "https://shop.example/order" };
  const frame = h.connectPage({ ...contentSender, tab: shop, frameId: 3, url: "https://example.com/card?token=1" });
  frame.emitMessage(pageDetection());
  assert.strictEqual(h.lastPort.posted[0].origin, "https://shop.example");
  assert.ok(!/token|order|example.com/.test(JSON.stringify(h.lastPort.posted[0])));

  // Without a web address only the origin that Chrome reports counts.
  const blank = { ...contentSender, tab: shop, frameId: 4, url: "about:blank" };
  h.connectPage({ ...blank, origin: "https://example.com" }).emitMessage(pageDetection());
  for (const origin of ["https://other.example", "null", undefined]) {
    const port = h.connectPage({ ...blank, origin });
    port.emitMessage(pageDetection());
    assert.strictEqual(port.disconnected, true, String(origin));
  }
  assert.strictEqual(vm.runInContext("sensitivePages.size", h.context), 2);

  // The check that the user starts in the popup looks only at the page itself.
  const answer = await h.dispatch(pageDetection(), { ...contentSender, tab: shop, frameId: 3, url: "https://example.com/" });
  assert.strictEqual(answer.error, "forbidden");
}

function testDetectionCoversLoginSignUpAndPayment() {
  class HTMLElement {
    constructor(open, closed = null) { Object.assign(this, { shadowRoot: open, closed }); }
  }
  const dom = {
    openOrClosedShadowRoot(element) {
      assert.ok(element instanceof HTMLElement, "Chrome accepts only HTML elements");
      return element.closed;
    },
  };
  function run(url, inputs = [], { embedded = false, width = 300, height = 40, watching = true, elements, origin } = {}) {
    const window = { innerWidth: width, innerHeight: height, origin };
    window.top = embedded ? {} : window;
    const document = fakeRoot(() => inputs, () => elements ?? []);
    const context = { window, location: new URL(url), document, HTMLElement, chrome: { dom }, performance: { now: () => 0 } };
    vm.createContext(context);
    vm.runInContext(readScript("detect.js"), context, { filename: "detect.js" });
    return context.cueBlindDetect(watching);
  }
  function detect(...args) {
    const { signals } = run(...args);
    return Object.keys(signals).filter((name) => signals[name]).join();
  }
  const text = (attributes, options) => fakeInput({ type: "text", ...attributes }, options);
  const URL_WORD = "urlKeywordMatched";
  const FIELD = "authFormHintPresent";

  for (const path of ["login", "users/sign_in", "signup", "logon", "create-account", "forgot_password", "register"]) {
    assert.strictEqual(detect(`https://a.example/${path}`), URL_WORD, path);
  }
  // Writing about a login is not a login, until there is something to type into.
  for (const path of ["docs/login-guide", "blog/how-we-built-sign-in", "help/forgot-password", "how-to-login", "questions/12/login"]) {
    const url = `https://a.example/${path}`;
    assert.strictEqual(detect(url), "", path);
    assert.strictEqual(detect(url, [text({ placeholder: "문서 검색" })]), "", path);
    assert.strictEqual(detect(url, [text({ name: "email" })]), URL_WORD, path);
  }
  assert.strictEqual(detect("https://support.example/login", [fakeInput({ type: "password" })]).includes("passwordInputPresent"), true);
  assert.strictEqual(detect("https://a.example/helpful/login"), URL_WORD, "only whole words");
  assert.strictEqual(detect("https://a.example/?mode=login#/login"), "", "never looks behind the path");

  for (const attributes of [
    { placeholder: "보안코드 3자리" }, { placeholder: "인증번호 6자리", type: "number" }, { "aria-label": "인증 코드" },
    { placeholder: "주민등록번호" }, { placeholder: "주민번호 뒷자리" }, { "aria-label": "외국인 등록번호" }, { placeholder: "핀 번호" },
    { name: "pin", type: "tel" }, { id: "user_pin" }, { placeholder: "PIN 6자리" }, { name: "otp" }, { name: "sms-otp-1" },
    { placeholder: "Verification code" }, { name: "auth_code" }, { id: "passcode" }, { name: "juminNo1" },
  ]) {
    assert.strictEqual(detect("https://a.example/", [text(attributes)]), FIELD, JSON.stringify(attributes));
    assert.strictEqual(detect("https://a.example/", [text(attributes, { visible: false })]), "", JSON.stringify(attributes));
  }
  assert.strictEqual(detect("https://a.example/", [text({}, { label: "인증번호" })]), FIELD);
  assert.strictEqual(detect("https://a.example/", [text({ placeholder: "간편비밀번호 6자리" })]), "passwordInputPresent");
  for (const attributes of [
    { placeholder: "인증번호 안내 검색" }, { name: "pincode" }, { name: "shipping" }, { name: "pinned" }, { placeholder: "사업자등록번호" },
    { placeholder: "주문번호" }, { placeholder: "전화번호" }, { name: "optional" }, { placeholder: "쿠폰 코드" }, { placeholder: "우편번호" },
  ]) {
    assert.strictEqual(detect("https://a.example/", [text(attributes)]), "", JSON.stringify(attributes));
  }

  for (const attributes of [
    { autocomplete: "cc-number" }, { autocomplete: "section-pay billing cc-csc" }, { name: "cardNumber" },
    { id: "card_no1" }, { name: "cardNumberInput" }, { placeholder: "MM / YY" }, { "aria-label": "Security code" }, { name: "cardCvc", type: "tel" },
    { placeholder: "카드 번호" }, { placeholder: "계좌번호 입력" },
  ]) {
    assert.strictEqual(detect("https://a.example/", [text(attributes)]), FIELD, JSON.stringify(attributes));
  }
  assert.strictEqual(detect("https://a.example/", [text({}, { label: "유효기간" })]), FIELD);
  assert.strictEqual(detect("https://a.example/", [text({ name: "cardNumber" }, { visible: false })]), "");
  assert.strictEqual(detect("https://a.example/", [fakeInput({ type: "checkbox", name: "card_no" })]), "");
  assert.strictEqual(detect("https://a.example/", [text({ name: "card_notice" })]), "");

  // These words are also used elsewhere, so there has to be something to type into.
  for (const path of ["checkout", "payment", "join", "orderForm", "order/pay"]) {
    const url = `https://a.example/${path}`;
    assert.strictEqual(detect(url), "", path);
    assert.strictEqual(detect(url, [text({ name: "email" })]), URL_WORD, path);
    assert.strictEqual(detect(url, [
      text({ name: "q" }), text({ placeholder: "상품 검색" }), fakeInput({ type: "search" }),
      text({ name: "email" }, { visible: false }), text({ name: "email" }, { disabled: true }),
      text({ name: "email" }, { readOnly: true }),
    ]), "", path);
  }
  for (const path of ["cart", "payments", "display", "paypal-news", "joints", "orders", "blog/logins"]) {
    assert.strictEqual(detect(`https://a.example/${path}`, [text({ name: "email" })]), "", path);
  }

  // A frame counts by what can be typed into it, not by its address alone.
  const embedded = { embedded: true };
  assert.strictEqual(detect("https://a.example/login/silent", [], embedded), "");
  assert.strictEqual(detect("https://a.example/login", [text({ name: "email" })], embedded), URL_WORD);
  assert.strictEqual(detect("https://pay.example/elements", [text({ autocomplete: "cc-number" })], embedded).includes(FIELD), true);
  assert.strictEqual(detect("https://pay.example/", [fakeInput({ type: "password" })], { ...embedded, width: 1, height: 1 }), "");

  const inner = new HTMLElement(null, fakeRoot(() => [fakeInput({ type: "password" })]));
  const outer = new HTMLElement(fakeRoot(() => [], () => [inner]));
  const elements = [{ shadowRoot: null }, new HTMLElement(null), outer];
  assert.strictEqual(detect("https://a.example/", [], { elements }), "passwordInputPresent", "open and closed shadow DOM");

  // A page that takes long to scan is scanned less often, but its ordinary fields are always read.
  let now = 0;
  let scans = 0;
  let fields = [];
  const window = { innerWidth: 300, innerHeight: 40 };
  window.top = window;
  const slow = {
    window, HTMLElement, chrome: { dom }, location: new URL("https://a.example/"), performance: { now: () => now },
    document: fakeRoot(() => fields, () => { scans += 1; now += 20; return []; }),
  };
  vm.createContext(slow);
  vm.runInContext(readScript("detect.js"), slow, { filename: "detect.js" });
  for (let i = 0; i < 4; i += 1, now += 500) {
    slow.cueBlindDetect(true);
  }
  assert.strictEqual(scans, 1, "2 seconds pause after 20 ms");
  fields = [fakeInput({ type: "password" })];
  assert.strictEqual(slow.cueBlindDetect(true).signals.passwordInputPresent, true);
  now += 500;
  slow.cueBlindDetect(true);
  assert.strictEqual(scans, 2);

  // A frame without an address has the origin of its page; a sandboxed one only its address.
  assert.strictEqual(run("about:blank", [], { embedded: true, origin: "https://a.example" }).origin, "https://a.example");
  assert.strictEqual(run("https://pay.example/x", [], { embedded: true, origin: "null" }).origin, "https://pay.example");
}

function testRevealedPasswordIsStillAPassword() {
  let type = "password";
  let visible = true;
  const field = Object.assign(fakeInput(), {
    getAttribute: (name) => (name === "type" ? type : null),
    checkVisibility: () => visible,
  });
  const window = { innerWidth: 300, innerHeight: 40 };
  window.top = window;
  const context = {
    chrome: {},
    window, document: fakeRoot(() => [field]), location: new URL("https://a.example/"), performance: { now: () => 0 },
  };
  vm.createContext(context);
  const detect = () => context.cueBlindDetect(true).signals.passwordInputPresent;
  const load = () => vm.runInContext(readScript("detect.js"), context, { filename: "detect.js" });
  load();
  assert.strictEqual(detect(), true);
  // "Show password" turns it into a text field, which is when it can be read on the screen.
  type = "text";
  assert.strictEqual(detect(), true, "shown password");
  load();
  assert.strictEqual(detect(), true, "also after the script was added again");
  visible = false;
  assert.strictEqual(detect(), false);
  visible = true;
  type = "checkbox";
  assert.strictEqual(detect(), false);

  // A page can also show it as text from the start.
  const window2 = { innerWidth: 300, innerHeight: 40 };
  window2.top = window2;
  const named = (attributes, label = "") => {
    const inputs = [fakeInput({ type: "text", ...attributes }, { label })];
    const page = { ...context, window: window2, document: fakeRoot(() => inputs) };
    vm.createContext(page);
    vm.runInContext(readScript("detect.js"), page, { filename: "detect.js" });
    return page.cueBlindDetect(true).signals.passwordInputPresent;
  };
  for (const attributes of [{ name: "password" }, { id: "user_passwd" }, { placeholder: "비밀번호" }, { name: "userPwd" }]) {
    assert.strictEqual(named(attributes), true, JSON.stringify(attributes));
  }
  assert.strictEqual(named({}, "비밀 번호"), true);
  assert.strictEqual(named({ name: "email" }), false);
  assert.strictEqual(named({ type: "search", placeholder: "비밀번호 찾는 방법" }), false);
  assert.strictEqual(named({ placeholder: "검색: password" }), false);
}

async function testExtensionReloadsAfterAnUpdate() {
  const h = createHarness();
  await h.updateCheck();
  assert.strictEqual(h.files.reloads, 0, "same version");
  assert.strictEqual(h.updateCheck, null, "not checked for ever");

  const page = h.connectPage(contentSender);
  page.emitMessage({
    type: "content_script.detection",
    detection: {
      origin: "https://example.com",
      signals: { urlKeywordMatched: true, passwordInputPresent: true, authFormHintPresent: false },
    },
  });
  h.lastPort.emitMessage(validStatus(h.lastPort.posted[0].requestId));
  await new Promise((resolve) => setImmediate(resolve));
  h.lastPort.emitDisconnect();
  h.files.version = null;
  await h.updateCheck();
  h.files.version = "99.0.0";
  await h.updateCheck();
  assert.strictEqual(h.files.reloads, 0, "never while a sensitive page is open");

  page.hide();
  h.lastPort.emitMessage(validStatus(h.lastPort.posted[0].requestId));
  await new Promise((resolve) => setImmediate(resolve));
  h.files.popupOpen = true;
  await h.updateCheck();
  assert.strictEqual(h.files.reloads, 0, "never while the popup is open");

  const next = createHarness();
  next.files.version = "99.0.0";
  await next.updateCheck();
  assert.strictEqual(next.files.reloads, 1, "found when the worker starts again, also when Chrome knows the new manifest");
}

async function testFirefoxWorksWithAndWithoutGetContexts() {
  for (const hasGetContexts of [false, true]) {
    const h = createHarness({ id: FIREFOX_ID, extensionOrigin: FIREFOX_ORIGIN, hasGetContexts });
    assert.strictEqual(h.updateCheck, null, "Firefox replaces the package itself");

    const sender = { id: FIREFOX_ID, url: `${FIREFOX_ORIGIN}popup.html` };
    const state = h.dispatch({ type: "popup.query_status" }, sender);
    assert.deepStrictEqual(h.connectCalls, ["com.cueblind.native_host"]);
    h.lastPort.emitMessage(validStatus(h.lastPort.posted[0].requestId));
    assert.strictEqual((await state).ok, true, "the popup of Firefox is accepted");
    for (const url of [popupSender.url, "moz-extension://00000000-0000-4000-8000-000000000000/popup.html", "https://example.com/"]) {
      assertJsonEqual(
        await h.dispatch({ type: "popup.query_status" }, { id: FIREFOX_ID, url }),
        { ok: false, error: "forbidden" });
    }

    await h.changeAccess(true);
    assert.strictEqual(h.registered.size, 1, "pages are watched");
    h.lastPort.emitMessage(validStatus(h.lastPort.posted.at(-1).requestId));
    await flush();
    const page = h.connectPage({ ...contentSender, id: FIREFOX_ID });
    page.emitMessage({
      type: "content_script.detection",
      detection: {
        origin: "https://example.com",
        signals: { urlKeywordMatched: true, passwordInputPresent: true, authFormHintPresent: false },
      },
    });
    assert.strictEqual(h.lastPort.posted.at(-1).type, "sensitive_context.detected");
    h.lastPort.emitMessage(validStatus(h.lastPort.posted.at(-1).requestId));
    await new Promise(setImmediate);

    // As after an update of CueBlind, which ends the host.
    h.lastPort.emitDisconnect();
    h.files.version = "99.0.0";
    assert.strictEqual(h.updateCheck, null, "nothing to reload");
    assert.strictEqual(h.files.reloads, 0);
  }

  // Chrome without the API: rather the old code than a reload behind an open popup.
  assert.strictEqual(createHarness({ hasGetContexts: false }).updateCheck, null);
}

function testFirefoxFindsFieldsInClosedShadowRoots() {
  class HTMLElement {
    constructor(closed) { Object.assign(this, { shadowRoot: null, openOrClosedShadowRoot: closed }); }
  }
  const password = fakeInput({ type: "password" });
  const closed = fakeRoot(() => [password]);
  const run = (element) => {
    const window = { innerWidth: 300, innerHeight: 40 };
    window.top = window;
    const context = {
      window,
      location: new URL("https://a.example/"),
      document: fakeRoot(() => [], () => [element]),
      HTMLElement,
      chrome: {}, // No chrome.dom.
      performance: { now: () => 0 },
    };
    vm.createContext(context);
    vm.runInContext(readScript("detect.js"), context, { filename: "detect.js" });
    return context.cueBlindDetect(true).signals.passwordInputPresent;
  };
  assert.strictEqual(run(new HTMLElement(closed)), true);
  assert.strictEqual(run(new HTMLElement(null)), false);
}

async function testPopupTextFitsEveryBrowser() {
  for (const [origin, others] of [[FIREFOX_ORIGIN, /Chrome|chrome:/], [undefined, /Chrome|chrome:|Firefox/]]) {
    const popup = createPopup(popupState({}), origin);
    await new Promise(setImmediate);
    const texts = [popup.elements["watch-note"].textContent];
    popup.userAnswer = null;
    popup.elements["watch-choice"].checked = true;
    await popup.elements["watch-choice"].change();
    texts.push(popup.elements.message.textContent);
    popup.push(popupState({ error: "extension_outdated" }));
    texts.push(popup.elements.message.textContent);
    assert.ok(texts.every((text) => text.length > 0 && !others.test(text)), texts.join(" | "));
  }
}

function testMessagesOfOtherVersionsAreUnderstood() {
  const { validateInboundMessage, validateOutboundMessage } = createHarness().context.CueBlindBackground;
  const answer = validStatus("req-1");
  const accepted = (message) => validateInboundMessage(message, "req-1").ok;

  assert.ok(accepted(answer), "program up to 0.11.2");
  assert.ok(accepted({ ...answer, optional: {} }));
  assert.ok(accepted({ ...answer, optional: { somethingNew: true, another: 3, name: "value-1" } }), "newer program");
  // Only there. Anything else is as strict as before.
  assert.ok(!accepted({ ...answer, somethingNew: true }));
  const many = Object.fromEntries(Array.from({ length: 17 }, (_, index) => [`n${index}`, 1]));
  for (const optional of [null, [], "text", { nested: {} }, { list: [] }, { none: null }, { text: "two words" }, { "bad name": 1 }, many]) {
    assert.ok(!accepted({ ...answer, optional }), JSON.stringify(optional));
    assert.ok(!validateOutboundMessage({ schemaVersion: 2, type: "protection.query", requestId: "req-1", optional }));
  }

  // Another protocol: the user learns which side is behind.
  const refusal = (schemaVersion, requestId = "req-1") =>
    ({ schemaVersion, type: "protocol.error", requestId, code: "unsupported_protocol_version", message: `Current version is ${schemaVersion}.` });
  assertJsonEqual(validateInboundMessage(refusal(3), "req-1"), { ok: false, error: "extension_outdated" });
  assertJsonEqual(validateInboundMessage(refusal(3, null), "req-1"), { ok: false, error: "extension_outdated" });
  assertJsonEqual(validateInboundMessage(refusal(1), "req-1"), { ok: false, error: "program_outdated" });
  assert.strictEqual(validateInboundMessage(refusal(3, "req-2"), "req-1").error, "invalid_inbound_message");
  assert.strictEqual(validateInboundMessage({ ...answer, schemaVersion: 3 }, "req-1").error, "invalid_inbound_message");
}

async function testPopupTellsThatAnUpdateIsWaiting() {
  const WAITING = "브라우저 확장 업데이트 대기 중입니다.";
  const working = await openPopup({ responseAgeMs: 0, response: { ...PROTECTED, details: [...PROTECTED.details, "extension_update_required"] } });
  assert.ok(working.elements.notice.textContent.startsWith(WAITING), "told by a program that still understands it");
  assert.strictEqual(working.elements.overall.textContent, "보호 중 (확인됨)", "what is confirmed stays confirmed");
  const stopped = await openPopup({ connection: "disconnected", error: "extension_outdated" });
  assert.ok(stopped.elements.message.textContent.startsWith(WAITING), "told when it does not");
  const program = await openPopup({ connection: "disconnected", error: "program_outdated" });
  assert.ok(program.elements.message.textContent.includes("새 버전이 나왔는지"), program.elements.message.textContent);
}

async function testHostNameOutsideTheContractIsReportedWithoutIt() {
  // Browsers open such names, but Contracts v1 accepts no underscore.
  const h = createHarness();
  const url = "https://my_shop.example/login";
  const page = h.connectPage({ ...contentSender, url, tab: { id: 7, url } });
  page.emitMessage({
    type: "content_script.detection",
    detection: { ...pageDetection().detection, origin: "https://my_shop.example" },
  });
  const native = h.lastPort;
  assert.strictEqual(native?.posted.length, 1, "the page is protected");
  assertJsonEqual({ ...native.posted[0], requestId: "" }, {
    optional: { ...TOLD_VERSION },
    schemaVersion: 2,
    type: "sensitive_context.detected",
    requestId: "",
    signals: { urlKeywordMatched: false, passwordInputPresent: true, authFormHintPresent: false },
    confidence: "medium",
  });
  native.emitMessage(validStatus(native.posted[0].requestId));
  await flush();
  page.hide();
  await flush();
  assert.strictEqual(native.posted[1].confidence, "none");
  assert.strictEqual("origin" in native.posted[1], false);

  // It still has to be the address of the page.
  const other = h.connectPage(contentSender);
  other.emitMessage({
    type: "content_script.detection",
    detection: { ...pageDetection().detection, origin: "https://my_shop.example" },
  });
  assert.strictEqual(native.posted.length, 2);
}

function testPageWatchReportsOnlyVisibleLogin() {
  function watch({ pathname = "/", visible = true } = {}) {
    const page = { ports: [], inputs: [], check: null, listeners: {}, broken: false, stopped: false, now: 0, scheduled: null };
    const connect = ({ name }) => {
      if (page.broken) {
        throw new Error("Extension context invalidated.");
      }
      const port = { name, posted: [], open: true, disconnect() { port.open = false; } };
      port.onDisconnect = { addListener(fn) { port.closedByWorker = () => { port.open = false; fn(); }; } };
      port.postMessage = (message) => port.posted.push(JSON.parse(JSON.stringify(message)));
      page.ports.push(port);
      return port;
    };
    const document = {
      visibilityState: visible ? "visible" : "hidden",
      ...fakeRoot(() => page.inputs),
      addEventListener(type, fn) { page.listeners[type] = fn; },
      removeEventListener() {},
    };
    const window = { addEventListener(type, fn) { page.listeners[type] = fn; }, removeEventListener() {} };
    window.top = window;
    const context = {
      chrome: { runtime: { connect } },
      performance: { now: () => page.now },
      MutationObserver: class {
        constructor(fn) { page.change = fn; }
        observe(target) { assert.strictEqual(target, document); }
        disconnect() { page.change = () => {}; }
      },
      setTimeout(fn, delay) { page.scheduled = { fn, delay }; return "scheduled"; },
      clearTimeout() { page.scheduled = null; },
      document,
      window,
      location: { origin: "https://example.com", hostname: "example.com", pathname },
      setInterval(fn) { page.check = fn; return 1; },
      clearInterval() { page.stopped = true; },
    };
    vm.createContext(context);
    vm.runInContext(pageWatchSource, context, { filename: "page-watch.js" });
    page.setVisible = (value) => {
      document.visibilityState = value ? "visible" : "hidden";
      page.listeners.visibilitychange();
    };
    page.context = context;
    page.open = () => page.ports.filter((port) => port.open).length;
    return page;
  }
  const input = (visible) => fakeInput({ type: "password" }, { visible });

  // An ordinary page with a hidden login form is not a login page until the form is shown.
  const page = watch();
  page.inputs = [input(false)];
  page.check();
  assert.strictEqual(page.ports.length, 0);
  page.inputs = [input(true)];
  page.check();
  page.check();
  assert.strictEqual(page.ports.length, 1, "connected once");
  assertJsonEqual(page.ports[0].posted, [pageDetection()]);
  page.setVisible(false);
  assert.strictEqual(page.open(), 0, "another tab is in front");
  assertJsonEqual(page.ports[0].posted[1], { type: "page.hidden" });
  page.setVisible(true);
  assert.strictEqual(page.open(), 1);
  page.inputs = [];
  page.check();
  assert.strictEqual(page.open(), 0, "signed in without leaving the page");

  // A change of the page is checked at once, many changes together, and not while the form is known.
  const changing = watch();
  changing.inputs = [input(true)];
  changing.change();
  const { scheduled } = changing;
  assert.strictEqual(scheduled.delay, 20);
  changing.change();
  assert.strictEqual(changing.scheduled, scheduled, "one check for all of them");
  scheduled.fn();
  assert.strictEqual(changing.open(), 1);
  changing.change();
  assert.strictEqual(changing.scheduled, null);

  // Slow checks are repeated less often, and hidden pages are not checked at all.
  const slow = watch();
  Object.defineProperty(slow, "inputs", { get() { slow.now += 4; return [input(false)]; } });
  slow.check();
  slow.change();
  assert.ok(slow.scheduled.delay >= 200 && slow.scheduled.delay <= 500, String(slow.scheduled.delay));
  const hidden = watch({ visible: false });
  hidden.change();
  assert.strictEqual(hidden.scheduled, null);

  // The address alone is enough for a login page, but not for account settings.
  assert.strictEqual(watch({ pathname: "/signup" }).open(), 1);
  assert.strictEqual(watch({ pathname: "/settings/account" }).open(), 0);
  assert.strictEqual(watch({ pathname: "/login", visible: false }).open(), 0);
  const left = watch({ pathname: "/login" });
  left.listeners.pagehide();
  assert.strictEqual(left.open(), 0);

  // A stopped service worker is reached again, but a refusal is not repeated forever.
  const refused = watch({ pathname: "/login" });
  for (let i = 0; i < 5; i += 1) {
    assert.strictEqual(refused.stopped, false);
    refused.ports.at(-1).closedByWorker();
    if (!refused.stopped) {
      refused.check();
    }
  }
  assert.strictEqual(refused.stopped, true);
  assert.strictEqual(refused.ports.length, 5);

  // A page that stays open for long may lose its connection any number of times.
  const lasting = watch({ pathname: "/login" });
  for (let i = 0; i < 20; i += 1) {
    lasting.now += 2000;
    lasting.ports.at(-1).closedByWorker();
    lasting.check();
  }
  assert.strictEqual(lasting.stopped, false);
  assert.strictEqual(lasting.open(), 1);

  // Kept in memory by Chrome and shown again.
  lasting.listeners.pagehide();
  assert.strictEqual(lasting.open(), 0);
  lasting.listeners.pageshow();
  assert.strictEqual(lasting.open(), 1);

  // Added again after an update of the extension: the first one ends, and only one stays connected.
  vm.runInContext(pageWatchSource, lasting.context, { filename: "page-watch.js" });
  assert.strictEqual(lasting.stopped, true);
  assert.strictEqual(lasting.open(), 1);

  // After an extension reload the old watcher ends quietly.
  const reloaded = watch();
  reloaded.broken = true;
  reloaded.inputs = [input(true)];
  reloaded.check();
  assert.strictEqual(reloaded.stopped, true);
}

async function testPopupWatchSwitchFollowsChrome() {
  const popup = await openPopup();
  const choice = popup.elements["watch-choice"];
  const click = () => { choice.checked = !choice.checked; return choice.change(); };
  assert.strictEqual(choice.checked, false);
  await click();
  assert.strictEqual(choice.checked, true, "granted");
  await click();
  assert.strictEqual(choice.checked, false, "removed");
  assert.strictEqual(popup.access, false);

  popup.userAnswer = false;
  await click();
  assert.strictEqual(choice.checked, false, "a refusal in Chrome is shown as off");
  popup.userAnswer = null;
  await click();
  assert.strictEqual(choice.checked, false);
  assert.ok(popup.elements.message.textContent.includes("껐다 켠"), "an older loaded version is explained");
}

async function testStateReportsResponseAge() {
  const harness = createHarness();
  let now = 1000000;
  harness.context.Date = { now: () => now };
  const getAge = async () => (await harness.dispatch({ type: "popup.get_state" }, popupSender)).state.responseAgeMs;
  assert.strictEqual(await getAge(), null);

  const pending = harness.dispatch(
    { type: "popup.set_protection", target: "obs_camera", cameraProtection: false, screenProtection: false, audioProtection: true }, popupSender);
  const port = harness.ports[0];
  port.emitMessage({
    schemaVersion: 2, type: "protection.status", requestId: port.posted[0].requestId,
    overall: "partially_protected", camera: "unavailable", screen: "unavailable", audio: "protected", details: [],
  });
  await pending;
  assert.strictEqual(await getAge(), 0);
  now += 12000;
  assert.strictEqual(await getAge(), 12000);
  port.emitDisconnect();
  assert.strictEqual(await getAge(), null);
}

async function testPopupKeepsCameraAndScreenApart() {
  const answer = (extra) => popupState({ responseAgeMs: 0, response: { ...PROTECTED, overall: "partially_protected", ...extra } });
  // What the user lets through is on, but not protected.
  const popup = createPopup(answer({
    screen: "attention_required", details: ["obs_sources_hidden:camera", "obs_sources_not_blocked:screen", "obs_microphones_muted"],
  }));
  await new Promise(setImmediate);
  assert.strictEqual(popup.elements.camera.textContent, "보호 중 (확인됨)");
  assert.ok(popup.elements["camera-note"].textContent.startsWith("지금 장면에 카메라가 나오지 않습니다."));
  assert.strictEqual(popup.elements.screen.textContent, "막지 않음");
  assert.strictEqual(popup.elements.screen.dataset.tone, "off");
  assert.ok(popup.elements["screen-note"].textContent.includes("방송에 그대로 나옵니다"));
  assert.strictEqual(switchOf(popup, "screen"), true, "one click turns it off");
  assert.strictEqual(popup.elements.notice.textContent, "", "every code is explained");
  popup.answer = () => ({ ok: true, response: PROTECTED });
  await popup.click("screen");
  assertJsonEqual(setRequests(popup), [{
    type: "popup.set_protection", target: "obs_screen",
    cameraProtection: false, screenProtection: false, audioProtection: false,
  }]);

  // A visible screen is a problem of the screen only.
  popup.push(answer({ screen: "attention_required", details: ["obs_sources_hidden:camera", "obs_source_visible:screen"] }));
  assert.strictEqual(popup.elements.screen.textContent, "확인 필요");
  assert.strictEqual(switchOf(popup, "screen"), false, "one click protects it again");
  assert.ok(popup.elements["screen-note"].textContent.includes("화면이 나올 수 있는 소스"));
  assert.ok(!popup.elements["camera-note"].textContent.includes("화면"));

  // Names of object members are no channels.
  popup.push(answer({ screen: "unknown", details: ["obs_sources_hidden:constructor"] }));
  assert.strictEqual(popup.elements.notice.textContent, "obs_sources_hidden:constructor");
}

// The popup must be able to explain whatever the Agent can report.
async function testPopupKnowsEveryDetailOfTheAgent() {
  const source = path.join(path.dirname(backgroundPath), "..", "CueBlind.Agent", "Modules", "Obs", "ObsDetailCodes.cs");
  const codes = [...fs.readFileSync(source, "utf8").matchAll(/const string \w+ = "(\w+)"/g)].map((match) => match[1]);
  assert.ok(codes.length > 30);
  const onlyInSettings = ["obs_no_source_selected", "obs_no_microphone_selected", "obs_nothing_selected"];
  for (const code of codes.filter((name) => !onlyInSettings.includes(name))) {
    const shown = [];
    for (const detail of [code, `${code}:camera`, `${code}:screen`]) {
      const { elements } = await openPopup({
        responseAgeMs: 0, response: { ...status("unknown", "unknown", "unknown"), details: [detail] },
      });
      const text = ["camera-note", "screen-note", "audio-note", "notice"].map((id) => elements[id].textContent).join("");
      shown.push(text !== "" && !text.includes(code));
    }
    assert.ok(shown[0] || (shown[1] && shown[2]), `${code} is explained`);
  }
}

const tests = [
  ["PopupKeepsCameraAndScreenApart", testPopupKeepsCameraAndScreenApart],
  ["PopupKnowsEveryDetailOfTheAgent", testPopupKnowsEveryDetailOfTheAgent],
  ["ProtectionSetFlowAndDuplicateConnection", testProtectionSetFlowAndDuplicateConnection],
  ["ContentDetectionDataMinimization", testContentDetectionDataMinimization],
  ["ContentSenderAndSchemaValidation", testContentSenderAndSchemaValidation],
  ["InboundValidationRequestIdAndReconnectPolicy", testInboundValidationRequestIdAndReconnectPolicy],
  ["SenderValidationAndInspectActiveTab", testSenderValidationAndInspectActiveTab],
  ["AllowedMessageDirectionAndContractsShape", testAllowedMessageDirectionAndContractsShape],
  ["ProtectionStatusAggregateValidation", testProtectionStatusAggregateValidation],
  ["ContentScriptSendsMinimalDetectionAndFailure", testContentScriptSendsMinimalDetectionAndFailure],
  ["PopupShowsUserDisabledChannel", testPopupShowsUserDisabledChannel],
  ["PopupDoesNotShowStaleProtection", testPopupDoesNotShowStaleProtection],
  ["PopupSwitchFollowsKnownState", testPopupSwitchFollowsKnownState],
  ["PopupAppliesEachSwitchAtOnce", testPopupAppliesEachSwitchAtOnce],
  ["PopupShowsRefusedSwitch", testPopupShowsRefusedSwitch],
  ["StatusQueryIsReadOnlyAndQuiet", testStatusQueryIsReadOnlyAndQuiet],
  ["StatusQueryNeverBlocksUserRequest", testStatusQueryNeverBlocksUserRequest],
  ["PopupQueriesStatusWhileOpen", testPopupQueriesStatusWhileOpen],
  ["PopupExplainsDetails", testPopupExplainsDetails],
  ["PopupReportsPageCheck", testPopupReportsPageCheck],
  ["OpenTabsAreWatchedAtOnce", testOpenTabsAreWatchedAtOnce],
  ["PageWatchFollowsSiteAccess", testPageWatchFollowsSiteAccess],
  ["SensitivePagesAreReportedOnceAndCleared", testSensitivePagesAreReportedOnceAndCleared],
  ["EachSiteIsReportedOnItsOwn", testEachSiteIsReportedOnItsOwn],
  ["OpenSensitivePageIsReportedAgain", testOpenSensitivePageIsReportedAgain],
  ["PopupFollowsOutsideChangesQuickly", testPopupFollowsOutsideChangesQuickly],
  ["OnlyAPossibleNextStepIsWaitedFor", testOnlyAPossibleNextStepIsWaitedFor],
  ["SensitivePagePortIsValidated", testSensitivePagePortIsValidated],
  ["EmbeddedFormIsReportedForItsPage", testEmbeddedFormIsReportedForItsPage],
  ["DetectionCoversLoginSignUpAndPayment", testDetectionCoversLoginSignUpAndPayment],
  ["RevealedPasswordIsStillAPassword", testRevealedPasswordIsStillAPassword],
  ["ExtensionReloadsAfterAnUpdate", testExtensionReloadsAfterAnUpdate],
  ["ExtensionTellsCueBlindAgainAfterItsUpdate", testExtensionTellsCueBlindAgainAfterItsUpdate],
  ["FirefoxWorksWithAndWithoutGetContexts", testFirefoxWorksWithAndWithoutGetContexts],
  ["FirefoxFindsFieldsInClosedShadowRoots", testFirefoxFindsFieldsInClosedShadowRoots],
  ["PopupTextFitsEveryBrowser", testPopupTextFitsEveryBrowser],
  ["MessagesOfOtherVersionsAreUnderstood", testMessagesOfOtherVersionsAreUnderstood],
  ["PopupTellsThatAnUpdateIsWaiting", testPopupTellsThatAnUpdateIsWaiting],
  ["HostNameOutsideTheContractIsReportedWithoutIt", testHostNameOutsideTheContractIsReportedWithoutIt],
  ["PageWatchReportsOnlyVisibleLogin", testPageWatchReportsOnlyVisibleLogin],
  ["PopupWatchSwitchFollowsChrome", testPopupWatchSwitchFollowsChrome],
  ["StateReportsResponseAge", testStateReportsResponseAge],
];

(async () => {
  let failed = 0;
  for (const [name, run] of tests) {
    try {
      await run();
      console.log(`PASS ${name}`);
    } catch (error) {
      failed += 1;
      console.log(`FAIL ${name}: ${error && error.message ? error.message : String(error)}`);
    }
  }
  console.log(`${tests.length - failed} passed, ${failed} failed, ${tests.length} total`);
  process.exitCode = failed === 0 ? 0 : 1;
})();
