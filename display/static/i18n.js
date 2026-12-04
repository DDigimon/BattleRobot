(() => {
  "use strict";
  const preferenceKey = "dg-ui-language:v1";
  const supported = new Set(["en", "zh"]);
  const strings = Object.assign({}, ...Object.values(window.DGTranslations || {}));
  const currentURL = new URL(location.href);
  let stored = null;
  try { stored = localStorage.getItem(preferenceKey); } catch (_) {}
  const requested = currentURL.searchParams.get("lang");
  const language = supported.has(requested) ? requested : supported.has(stored) ? stored : "en";
  try { localStorage.setItem(preferenceKey, language); } catch (_) {}
  let switching = false;

  function t(source) {
    if (language !== "en" || typeof source !== "string") return source;
    if (Object.hasOwn(strings, source)) return strings[source];
    const normalized = source.replace(/\s+/g, " ").trim();
    if (!Object.hasOwn(strings, normalized)) return source;
    return (source.match(/^\s*/)?.[0] || "") + strings[normalized] + (source.match(/\s*$/)?.[0] || "");
  }
  function localizedURL(input) {
    const value = new URL(input, location.href);
    if (value.origin !== currentURL.origin) return input;
    value.searchParams.set("lang", language);
    return value.pathname + value.search + value.hash;
  }
  function localizedFetch(input, options = {}) {
    const value = new URL(typeof input === "string" ? input : input.url, location.href);
    if (value.origin !== currentURL.origin || !value.pathname.startsWith("/api/")) return fetch(input, options);
    const headers = new Headers(typeof input === "object" ? input.headers : undefined);
    new Headers(options.headers).forEach((value, key) => headers.set(key, value));
    headers.set("X-DG-Language", language);
    return fetch(input, { ...options, headers });
  }
  async function setLanguage(next) {
    if (!supported.has(next) || next === language || switching) return false;
    switching = true;
    const select = document.getElementById("ui-language");
    if (select) select.disabled = true;
    try {
      if (window.DGClientSync?.prepareReload && !(await window.DGClientSync.prepareReload())) {
        const status = document.getElementById("ui-language-status");
        if (status) status.textContent = t("请等待当前保存或更新完成后再切换语言。");
        if (select) select.value = language;
        return false;
      }
      try { localStorage.setItem(preferenceKey, next); } catch (_) {}
      const value = new URL(location.href);
      value.searchParams.set("lang", next);
      location.assign(value.href);
      return true;
    } finally {
      switching = false;
      if (select) select.disabled = false;
    }
  }
  function localizeStaticDocument() {
    document.documentElement.lang = language === "en" ? "en" : "zh-CN";
    document.documentElement.dataset.uiLanguage = language;
    // This runs once, before the application renders API data or user names.
    // Live strings are translated explicitly at their rendering sites.
    const walker = document.createTreeWalker(document.documentElement, NodeFilter.SHOW_TEXT);
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      if (!node.parentElement?.closest("script,style,textarea,[contenteditable],[data-i18n-ignore]"))
        node.nodeValue = t(node.nodeValue);
    }
    for (const node of document.querySelectorAll("[aria-label],[title],[placeholder],[alt]")) {
      if (node.closest("[data-i18n-ignore]")) continue;
      for (const name of ["aria-label", "title", "placeholder", "alt"])
        if (node.hasAttribute(name)) node.setAttribute(name, t(node.getAttribute(name)));
    }
    for (const link of document.querySelectorAll("[data-localized-link]"))
      link.setAttribute("href", localizedURL(link.getAttribute("href")));
    const select = document.getElementById("ui-language");
    if (select) {
      select.value = language;
      select.addEventListener("change", () => { setLanguage(select.value).catch(() => { select.value = language; }); });
    }
  }
  window.DGI18n = { language, t, fetch: localizedFetch, url: localizedURL, setLanguage };
  localizeStaticDocument();
})();
