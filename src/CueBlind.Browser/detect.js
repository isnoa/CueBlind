// Shared by content-script.js and page-watch.js. Reads only whether the page looks like a login, sign-up
// or payment page: no form values, no passwords, no key events, no path/query/fragment in the result.
globalThis.cueBlindDetect = (() => {
  const MAX_SCAN_PAUSE_MS = 5000;
  let shadowRoots = [];
  let nextScanAt = 0;
  // Fields that were password fields before: "show password" turns them into text fields, which is when the
  // password can be read on the screen. Kept when this script is added to the page again.
  const passwordInputs = globalThis.cueBlindPasswordInputs ??= new WeakSet();

  // Only Chromium has chrome.dom. Firefox gives content scripts a property of the element instead.
  const { dom } = chrome;
  const openShadowRoot = (element) =>
    (dom ? dom.openOrClosedShadowRoot(element) : element.openOrClosedShadowRoot);

  // Also opens closed shadow roots, which some login and payment components use. This looks at every
  // element, so a large page is scanned less often: it takes about 1% of the time at most.
  function findShadowRoots() {
    const startedAt = performance.now();
    if (startedAt < nextScanAt) {
      return shadowRoots;
    }
    shadowRoots = [];
    const scan = (root) => {
      for (const element of root.querySelectorAll("*")) {
        const shadow = element.shadowRoot
          ?? (element instanceof HTMLElement ? openShadowRoot(element) : null);
        if (shadow) {
          shadowRoots.push(shadow);
          scan(shadow);
        }
      }
    };
    scan(document);
    const endedAt = performance.now();
    nextScanAt = endedAt + Math.min((endedAt - startedAt) * 100, MAX_SCAN_PAUSE_MS);
    return shadowRoots;
  }

  return (watching) => {
    const TYPED = new Set(["", "text", "email", "tel", "number", "password"]);
    const AUTH_TOKENS = new Set(["current-password", "new-password", "username", "one-time-code"]);
    const LOGIN_WORD = /(^|[^a-z])(log[-_]?in|log[-_]?on|sign[-_]?in|sign[-_]?up|register|create[-_]?account|password[-_]?reset|(reset|forgot)[-_]?password)([^a-z]|$)/;
    // Pages that write about logging in. Other pages count without a field, because a login can begin with a list of
    // accounts or a code to scan.
    const ARTICLE_WORD = /(^|[^a-z])(docs?|documentation|guides?|manual|help|support|faq|kb|learn|tutorials?|how[-_]?to|blog|posts?|articles?|news|wiki|questions)([^a-z]|$)/;
    // Also used for other things, so these count only next to a field to type into.
    const FORM_WORD = /(^|[^a-z])(join|registration|checkout|payment|pay|billing|order[-_]?(form|sheet))([^a-z]|$)/;
    // Found on ordinary settings pages, so these are not enough to act on without the user.
    const GENERAL_WORD = /(^|[^a-z])(auth|authentication|account)([^a-z]|$)/;
    const PAYMENT_FIELD = /card[-_\s]?(number|(num|no)([^a-z]|$))|cvc|cvv|security[-_\s]?code|mm\s*\/\s*yy|account[-_\s]?number|카드\s*번호|유효\s*기간|계좌\s*번호|보안\s*코드/;
    // One-time codes, PINs and identity numbers. A "pincode" is a postal code.
    const SECRET_FIELD = /(^|[^a-z])(otp|pin|ssn)([^a-z]|$)|one[-_\s]?time[-_\s]?(code|password)|(verification|auth|authentication)[-_\s]?code|passcode|jumin|인증\s*(번호|코드)|핀\s*번호|주민\s*(등록)?\s*번호|외국인\s*등록\s*번호/;
    const PASSWORD_FIELD = /passw(or)?d|pwd|비밀\s*번호/;
    const OTHER_FIELD = /search|query|keyword|newsletter|subscri|검색|구독|(^|\s)q(\s|$)/;

    const embedded = window.top !== window;
    // A frame without an address of its own, such as about:blank, has the origin of the page that made it.
    const origin = window.origin && window.origin !== "null" ? window.origin : location.origin;
    const result = (urlKeywordMatched, passwordInputPresent, authFormHintPresent) => ({
      origin,
      signals: { urlKeywordMatched, passwordInputPresent, authFormHintPresent },
    });
    // Pages carry many tiny helper frames that nobody can type into.
    if (embedded && (window.innerWidth < 30 || window.innerHeight < 10)) {
      return result(false, false, false);
    }

    const roots = [document, ...findShadowRoots()];
    const inputs = roots.flatMap((root) => [...root.querySelectorAll("input")]);

    // Asking each input for its labels makes Chrome search the whole page again after every change of the page,
    // which stops a page with many fields for a moment. Asking each label for its input does not.
    let labels = null;
    const labelsOf = (input) => {
      if (labels === null) {
        labels = new Map();
        for (const label of roots.flatMap((root) => [...root.querySelectorAll("label")])) {
          const { control } = label;
          if (labels.has(control)) {
            labels.get(control).push(label);
          } else {
            labels.set(control, [label]);
          }
        }
      }
      return labels.get(input) ?? [];
    };

    const read = (input, name) => (input.getAttribute(name) || "").toLowerCase();
    const describe = (input) => [
      ...["name", "id", "placeholder", "aria-label"].map((name) => read(input, name)),
      ...labelsOf(input).map((label) => label.textContent.slice(0, 100).toLowerCase()),
    ].join(" ");
    // While watching, only what the user can see counts: many pages carry a hidden login form.
    const isVisible = (input) => !watching || input.checkVisibility({ visibilityProperty: true });
    const isTyped = (input) => TYPED.has(read(input, "type"));
    const isPassword = (input) => {
      if (read(input, "type") === "password") {
        passwordInputs.add(input);
        return true;
      }
      if (!isTyped(input) || passwordInputs.has(input)) {
        return isTyped(input);
      }
      const text = describe(input);
      return PASSWORD_FIELD.test(text) && !OTHER_FIELD.test(text);
    };
    const isSensitive = (input) => {
      if (read(input, "autocomplete").split(/\s+/).some((token) => AUTH_TOKENS.has(token) || token.startsWith("cc-"))) {
        return true;
      }
      if (!isTyped(input)) {
        return false;
      }
      const text = describe(input);
      return PAYMENT_FIELD.test(text) || (SECRET_FIELD.test(text) && !OTHER_FIELD.test(text));
    };

    const urlHintText = `${location.hostname}${location.pathname}`.toLowerCase();
    const hasField = () => inputs.some((input) =>
      isTyped(input) && !input.disabled && !input.readOnly && isVisible(input) && !OTHER_FIELD.test(describe(input)));
    const urlKeywordMatched = (LOGIN_WORD.test(urlHintText) && ((!embedded && !ARTICLE_WORD.test(urlHintText)) || hasField()))
      || (FORM_WORD.test(urlHintText) && hasField())
      || (!watching && GENERAL_WORD.test(urlHintText));

    return result(
      urlKeywordMatched,
      inputs.some((input) => isPassword(input) && isVisible(input)),
      inputs.some((input) => isSensitive(input) && isVisible(input)));
  };
})();
