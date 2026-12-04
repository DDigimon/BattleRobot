(() => {
  "use strict";
  const tr = (text) => window.DGI18n?.t(text) ?? text;
  const handlers = new Map(),
    versionPattern = /^[a-f0-9]{64}$/,
    reloadKey = "dg-client-reload-attempt:v1";
  let currentVersion =
      document.querySelector('meta[name="dg-client-version"]')?.content || null,
    request = null,
    reloading = false,
    lastStarted = -Infinity,
    retry = null;
  function retryLater() {
    clearTimeout(retry);
    retry = setTimeout(() => refresh("retry"), 1000);
  }
  function callHandlers(method, ...args) {
    return Promise.allSettled(
      [...handlers.values()].map((handler) => handler[method]?.(...args)),
    );
  }
  async function allReady(method) {
    const results = await callHandlers(method);
    return results.every(
      (result) => result.status === "fulfilled" && result.value !== false,
    );
  }
  function clearReloadAttempt() {
    try {
      sessionStorage.removeItem(reloadKey);
    } catch (_) {}
  }
  async function refresh(reason = "manual") {
    if (document.hidden || reloading || window.DGFactoryReset?.blocked) return;
    if (request) return request;
    if (
      reason !== "manual" &&
      reason !== "retry" &&
      performance.now() - lastStarted < 300
    )
      return;
    lastStarted = performance.now();
    request = (async () => {
      let version = null;
      try {
        const response = await fetch("/api/client-version", {
            cache: "no-store",
            signal: AbortSignal.timeout(3000),
          }),
          value = await response.json();
        if (!response.ok || !versionPattern.test(value.version))
          throw Error(tr("网页版本暂不可用"));
        version = value.version;
      } catch (_) {
        // State reads still recover independently when the version endpoint is unreachable.
      }
      if (document.hidden || reloading || window.DGFactoryReset?.blocked) return;
      if (!currentVersion && version) currentVersion = version;
      if (version && version !== currentVersion) {
        // Every page checks readiness and saves drafts before any control exits.
        if (!(await allReady("canReload")) || !(await allReady("persistDrafts"))) {
          retryLater();
          return;
        }
        let previous = null;
        try {
          previous = JSON.parse(sessionStorage.getItem(reloadKey));
        } catch (_) {}
        if (previous?.version === version && Date.now() - previous.at < 60000) {
          document.body.dataset.clientUpdate = "reload-required";
          for (const id of ["health", "selection-status"]) {
            const status = document.getElementById(id);
            if (status)
              status.textContent = tr("网页更新尚未完成，请手动刷新页面后继续");
          }
          return;
        }
        if (!(await allReady("beforeReload"))) {
          retryLater();
          return;
        }
        try {
          sessionStorage.setItem(
            reloadKey,
            JSON.stringify({ version, at: Date.now() }),
          );
        } catch (_) {}
        reloading = true;
        document.body.dataset.clientUpdate = "reloading";
        location.replace(location.href);
        return;
      }
      if (version) clearReloadAttempt();
      const results = await callHandlers("refresh", { reason, version });
      if (
        results.some(
          (result) => result.status === "fulfilled" && result.value === false,
        )
      ) {
        retryLater();
      }
    })();
    try {
      return await request;
    } finally {
      request = null;
    }
  }
  window.DGClientSync = {
    register(name, handler) {
      handlers.set(name, handler);
    },
    refresh,
    async prepareReload() {
      if (reloading || !(await allReady("canReload")) || !(await allReady("persistDrafts"))) return false;
      return allReady("beforeReload");
    },
    get version() {
      return currentVersion;
    },
  };
  window.addEventListener("focus", () => refresh("focus"));
  window.addEventListener("pageshow", (event) => {
    if (event.persisted && reloading) {
      reloading = false;
      clearReloadAttempt();
    }
    refresh("pageshow");
  });
  document.addEventListener("visibilitychange", () => {
    if (!document.hidden) refresh("visible");
  });
  document.addEventListener("DOMContentLoaded", () => refresh("open"), {
    once: true,
  });
})();
