// Injected only after a user action on the active tab. Collects minimal boolean signals only:
// no form values, no passwords, no key events, no path/query/fragment, no audio/video content.
(() => {
  const sendMessage = (message) => {
    try {
      chrome.runtime.sendMessage(message, () => {
        // Read lastError only to suppress Chrome's unchecked runtime error warning.
        void chrome.runtime.lastError;
      });
    } catch {
      // Service worker unavailable; no retry loop and no sensitive logging.
    }
  };

  try {
    if (location.protocol !== "http:" && location.protocol !== "https:") {
      sendMessage({ type: "content_script.failure", code: "content_script_unsupported_page" });
      return;
    }

    sendMessage({ type: "content_script.detection", detection: globalThis.keyShieldDetect(false) });
  } catch {
    sendMessage({ type: "content_script.failure", code: "content_script_failed" });
  }
})();
