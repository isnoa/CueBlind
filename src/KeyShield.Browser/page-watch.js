// Runs on web pages and the frames in them only after the user allowed it in the popup. While a login,
// sign-up or payment form is visible it keeps one connection to the service worker open; leaving or
// hiding the page closes it.
(() => {
  // Finds what no page change announces, for example inside shadow DOM or after a finished animation.
  const CHECK_INTERVAL_MS = 500;
  // Collects the changes of one moment, so that a form which is hidden again at once does not count.
  const SETTLE_MS = 20;
  // Checks caused by page changes take at most about 2% of the time.
  const PAUSE_FACTOR = 50;
  // A connection that ends at once was refused; one that lasted was only lost, and is opened again.
  const REJECTED_WITHIN_MS = 1000;
  const MAX_REJECTIONS = 5;
  let port = null;
  let rejections = 0;
  let timer = null;
  let scheduled = null;
  let nextCheckAt = 0;

  const close = () => {
    port?.disconnect();
    port = null;
  };
  const stop = () => {
    observer.disconnect();
    clearTimeout(scheduled);
    clearInterval(timer);
    document.removeEventListener("visibilitychange", check);
    window.removeEventListener("pageshow", check);
  };
  // The extension adds this script again to open pages, for example after an update.
  globalThis.keyShieldStopWatching?.();
  globalThis.keyShieldStopWatching = () => {
    stop();
    close();
  };

  function check() {
    clearTimeout(scheduled);
    scheduled = null;
    if (document.visibilityState !== "visible") {
      port?.postMessage({ type: "page.hidden" });
      close();
      return;
    }
    try {
      const startedAt = performance.now();
      const detection = globalThis.keyShieldDetect(true);
      const endedAt = performance.now();
      nextCheckAt = endedAt + Math.min((endedAt - startedAt) * PAUSE_FACTOR, CHECK_INTERVAL_MS);
      const { urlKeywordMatched, passwordInputPresent, authFormHintPresent } = detection.signals;
      if (!urlKeywordMatched && !passwordInputPresent && !authFormHintPresent) {
        close();
      } else if (port === null) {
        port = chrome.runtime.connect({ name: "keyshield.sensitive_page" });
        const connectedAt = performance.now();
        port.onDisconnect.addListener(() => {
          // Read lastError only to suppress Chrome's unchecked runtime error warning.
          void chrome.runtime.lastError;
          port = null;
          rejections = performance.now() - connectedAt < REJECTED_WITHIN_MS ? rejections + 1 : 0;
          if (rejections >= MAX_REJECTIONS) {
            stop();
          }
        });
        port.postMessage({ type: "content_script.detection", detection });
      }
    } catch {
      // The extension was reloaded or removed; the next page load uses the new version.
      stop();
    }
  }

  // Reads nothing from the changes. While a form is known, the interval is enough to see it go.
  const observer = new MutationObserver(() => {
    if (port === null && scheduled === null && document.visibilityState === "visible") {
      scheduled = setTimeout(check, Math.max(SETTLE_MS, nextCheckAt - performance.now()));
    }
  });
  observer.observe(document, {
    subtree: true,
    childList: true,
    attributes: true,
    attributeFilter: ["class", "style", "hidden", "open", "type"],
  });
  timer = setInterval(check, CHECK_INTERVAL_MS);
  document.addEventListener("visibilitychange", check);
  window.addEventListener("pagehide", close);
  window.addEventListener("pageshow", check);
  check();
})();
