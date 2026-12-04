(() => {
  "use strict";
  const tr = (text) => window.DGI18n?.t(text) ?? text;
  const localizedFetch = (input, options) => window.DGI18n?.fetch ? window.DGI18n.fetch(input, options) : fetch(input, options);
  const markerKey = "dg-factory-generation:v1", hooks = new Map(), controllers = new Set(),
    businessRoute = /^\/api\/(?:(?:robots|status|control|select|tuning|battery|round|wars|debug-scene)|assembly\/(?:catalogue|designs(?:\/[A-Za-z0-9-]+)?|publications|publish|robots\/visibility))$/,
    phases = new Set(["idle", "running", "complete", "error"]),
    el = (id) => document.getElementById(id);
  let state = null, boundGeneration = null, boundDataGeneration = null,
    stale = false, posting = false, poll = null, refreshRequest = null, activeRequestID = null, navigating = false, lastAnnouncement = null, bootstrapFailed = false, serverOffset = null;
  const blocked = () => stale || posting || !state || state.enabled && !state.available;
  function fence() {
    if (!stale) {
      stale = true;
      for (const controller of controllers) controller.abort();
      for (const hook of hooks.values()) { try { hook(); } catch (_) {} }
    }
    document.body.dataset.factoryReset = "blocked";
  }
  function clearBusinessStorage() {
    for (const key of ["dg-selected-robot", "dg-assembly-workspace:v1"]) localStorage.removeItem(key);
    const keys = [];
    for (let i = 0; i < sessionStorage.length; i++) {
      const key = sessionStorage.key(i);
      if (key === "dg-client-reload-attempt:v1" || key?.startsWith("dg-unapplied-client-draft:v1:")) keys.push(key);
    }
    for (const key of keys) sessionStorage.removeItem(key);
  }
  function rejectLegacyStorage(dataGeneration) {
    if (dataGeneration === 0) return;
    for (const key of ["dg-selected-robot", "dg-assembly-workspace:v1"]) {
      try { if (JSON.parse(localStorage.getItem(key))?.data_generation !== dataGeneration) localStorage.removeItem(key); }
      catch (_) { localStorage.removeItem(key); }
    }
    const keys = [];
    for (let i = 0; i < sessionStorage.length; i++) {
      const key = sessionStorage.key(i);
      if (key?.startsWith("dg-unapplied-client-draft:v1:")) keys.push(key);
    }
    for (const key of keys) {
      try { if (JSON.parse(sessionStorage.getItem(key))?.data_generation !== dataGeneration) sessionStorage.removeItem(key); }
      catch (_) { sessionStorage.removeItem(key); }
    }
  }
  function announce(value) {
    const marker = { generation: value.generation, data_generation: value.data_generation, phase: value.phase };
    const encoded = JSON.stringify(marker);
    if (encoded === lastAnnouncement) return;
    lastAnnouncement = encoded;
    try { localStorage.setItem(markerKey, encoded); } catch (_) {}
    try { channel?.postMessage(marker); } catch (_) {}
  }
  function render() {
    const status = el("factory-reset-status");
    if (status && state) status.textContent = state.phase === "running" || !state.available && state.phase !== "error"
      ? ({ stopping: tr("正在结束当前对局并停止仿真…"), archiving: tr("正在清空自定义内容与旧配置，日志会保留…"), starting: tr("正在载入 10 台内置机器人并重启仿真…"),
        verifying: tr("正在核对场景、初始 HP 与满电状态…"), rolling_back: tr("复原未完成，正在恢复设计、调参及电量 / HP 数据…") }[state.stage] || tr("正在结束对局并重启仿真，请等待初始状态确认…"))
      : state.phase === "error"
        ? state.available ? tr("复原未完成，设计、调参及电量 / HP 等持久数据已保留。仿真重启后请核对场景。") : tr("恢复未完成，控制保持关闭，请等待恢复服务。")
        : state.phase === "complete" && stale ? tr("初始状态已确认，正在返回选择页…") : tr("操作与轨迹日志、源码和资源库会保留。");
    const confirm = el("factory-reset-confirm");
    if (confirm) confirm.disabled = posting || stale || navigating || !state?.enabled || state.phase === "running" || !state.available || !state.confirmation_token;
    const cancel = el("factory-reset-cancel");
    if (cancel) cancel.disabled = posting || state?.phase === "running";
    const button = el("factory-reset-open");
    if (button) button.disabled = !state?.enabled || posting;
    const retry = el("factory-reset-check");
    if (retry && state?.phase === "error" && !state.available) retry.hidden = false;
  }
  function record(event) {
    window.DGActivity?.record?.(event, "factory_reset", {
      generation: state?.generation, data_generation: state?.data_generation,
      phase: state?.phase, action: event === "start" ? "start" : "confirm",
    });
  }
  function applyState(value) {
    if (!value || typeof value.enabled !== "boolean" || !Number.isSafeInteger(value.generation) || value.generation < 0 ||
      !Number.isSafeInteger(value.data_generation) || value.data_generation < 0 || value.data_generation > value.generation || !phases.has(value.phase) || typeof value.available !== "boolean")
      throw Error(tr("复原状态响应无效"));
    if (state && value.generation < state.generation) return;
    try {
      const marker = JSON.parse(localStorage.getItem(markerKey));
      if (Number.isSafeInteger(marker?.generation) && marker.generation > value.generation) {
        fence(); clearTimeout(poll); poll = setTimeout(() => refresh().catch(showError), 700); return;
      }
    } catch (_) {}
    const initial = boundGeneration === null;
    if (initial) { boundGeneration = value.generation; boundDataGeneration = value.data_generation; }
    else if (value.generation !== boundGeneration) fence();
    state = value;
    if (value.enabled && !value.available || value.phase === "running" || value.data_generation !== boundDataGeneration) fence();
    if (initial) rejectLegacyStorage(value.data_generation);
    if (value.data_generation !== boundDataGeneration) clearBusinessStorage();
    announce(value); render();
    if (initial && bootstrapFailed && value.available && !navigating) {
      navigating = true; location.replace("/setting"); return;
    }
    if (stale && value.available && value.phase !== "running") {
      if (!navigating) {
        record(value.phase === "complete" ? "stop" : "view");
        navigating = true; location.replace("/setting");
      }
    }
    if (value.phase === "running" || value.enabled && !value.available && value.phase !== "error") {
      if (!initial) fence();
      clearTimeout(poll);
      activeRequestID = value.request_id || activeRequestID;
      poll = setTimeout(() => refresh(activeRequestID).catch(showError), 700);
    }
  }
  function showError(error) {
    const status = el("factory-reset-status");
    if (status) status.textContent = tr("复原状态尚未确认：") + error.message + tr("。不会重复提交，请重试读取状态。");
    const retry = el("factory-reset-check");
    if (retry) retry.hidden = false;
  }
  async function refresh(requestID = null) {
    if (refreshRequest) return refreshRequest;
    const task = (async () => {
      const started = performance.now();
      const options = { cache: "no-store", credentials: "same-origin", signal: AbortSignal.timeout(3000) };
      let response = await localizedFetch("/api/reset" + (requestID ? "?request_id=" + encodeURIComponent(requestID) : ""), options);
      if (requestID && response.status === 404) response = await localizedFetch("/api/reset", options);
      const value = await response.json();
      if (!response.ok) throw Error(value.error || tr("无法读取复原状态"));
      if (Number.isFinite(value.server_time)) serverOffset = value.server_time - (started + performance.now()) / 2000;
      applyState(value);
      return value;
    })();
    refreshRequest = task;
    try { return await task; } finally { if (refreshRequest === task) refreshRequest = null; }
  }
  const ready = refresh().catch((error) => { bootstrapFailed = true; showError(error); throw error; });
  // Consumers await ready; attach a handler now so a temporarily unavailable server is not an unhandled rejection.
  ready.catch(() => {});
  async function fencedFetch(input, options = {}) {
    const url = new URL(typeof input === "string" ? input : input.url, location.href);
    if (url.origin !== new URL(location.href).origin || !businessRoute.test(url.pathname)) return localizedFetch(input, options);
    await ready;
    if (blocked()) throw Error(tr("应用已进入复原流程，旧页面不能继续修改状态"));
    const captured = boundGeneration, controller = new AbortController(), abort = () => controller.abort();
    if (options.signal?.aborted) abort(); else options.signal?.addEventListener("abort", abort, { once: true });
    const headers = new Headers(options.headers);
    if (state.enabled && !["GET", "HEAD"].includes((options.method || "GET").toUpperCase())) headers.set("X-DG-Reset-Generation", String(captured));
    controllers.add(controller);
    try {
      const response = await localizedFetch(input, { ...options, headers, signal: controller.signal });
      const json = response.json.bind(response);
      response.json = async () => {
        const value = await json();
        if (value?.code === "reset_generation_changed") {
          fence(); refresh().catch(showError);
        }
        if (blocked() || captured !== boundGeneration) throw Error(tr("旧页面响应已失效"));
        return value;
      };
      return response;
    } finally { controllers.delete(controller); options.signal?.removeEventListener("abort", abort); }
  }
  window.DGFactoryReset = {
    ready, fetch: fencedFetch,
    register(name, hook) { hooks.set(name, hook); if (stale || state?.enabled && !state.available) hook(); },
    refresh: () => refresh(activeRequestID),
    get blocked() { return blocked(); },
    get dataGeneration() { return state?.data_generation ?? 0; },
    get enabled() { return state?.enabled === true; },
  };
  let channel = null;
  function observeMarker(marker) {
    if (!Number.isSafeInteger(marker?.generation) || boundGeneration === null || marker.generation <= boundGeneration) return;
    if (stale && state?.generation === marker.generation && state?.data_generation === marker.data_generation && state?.phase === marker.phase) return;
    fence(); refresh().catch(showError);
  }
  try { channel = new BroadcastChannel("dg-factory-reset:v1"); channel.addEventListener("message", (event) => observeMarker(event.data)); } catch (_) {}
  window.addEventListener("storage", (event) => {
    if (event.key === markerKey) { try { observeMarker(JSON.parse(event.newValue)); } catch (_) {} }
  });
  function checkOnReturn() {
    try { observeMarker(JSON.parse(localStorage.getItem(markerKey))); } catch (_) {}
    refresh(activeRequestID).catch(showError);
  }
  for (const type of ["focus", "pageshow"]) window.addEventListener(type, checkOnReturn);
  document.addEventListener("visibilitychange", () => { if (!document.hidden) checkOnReturn(); });
  document.addEventListener("DOMContentLoaded", () => {
    el("factory-reset-open")?.addEventListener("click", async () => {
      el("factory-reset-dialog").showModal();
      try { const value = await refresh();
        const counts = value.counts || {};
        el("factory-reset-counts").textContent = [[tr("自定义机器人"), counts.custom_robots], [tr("已保存设计"), counts.design_drafts ?? counts.designs]]
          .filter(([, count]) => Number.isSafeInteger(count) && count >= 0).map(([label, count]) => label + " " + count).join(" · ");
      } catch (error) { showError(error); }
    });
    el("factory-reset-cancel")?.addEventListener("click", () => { if (!posting && state?.phase !== "running") el("factory-reset-dialog").close(); });
    el("factory-reset-dialog")?.addEventListener("cancel", (event) => { if (posting || state?.phase === "running") event.preventDefault(); });
    el("factory-reset-check")?.addEventListener("click", () => refresh(activeRequestID).catch(showError));
    el("factory-reset-confirm")?.addEventListener("click", async () => {
      if (posting || stale || navigating || !state?.enabled || !state.available || !state.confirmation_token) return;
      const body = { request_id: crypto.randomUUID(), expected_generation: state.generation,
        confirmation_token: state.confirmation_token, confirmed: true, sent_at: serverOffset === null ? Date.now() / 1000 : performance.now() / 1000 + serverOffset };
      activeRequestID = body.request_id; posting = true; record("start"); fence(); render();
      try {
        const response = await localizedFetch("/api/reset", { method: "POST", headers: { "Content-Type": "application/json" },
          body: JSON.stringify(body), credentials: "same-origin", signal: AbortSignal.timeout(5000) }), value = await response.json();
        if (!response.ok) throw Object.assign(Error(value.error || tr("复原未确认")), { status: response.status });
        if (value.request_id !== body.request_id) throw Error(tr("复原请求确认标识不匹配"));
        applyState(value);
      } catch (error) {
        try { await refresh(activeRequestID); } catch (_) { showError(error); }
        if (error.status && error.status < 500) showError(error);
      } finally { posting = false; render(); }
    });
    render();
  }, { once: true });
})();
