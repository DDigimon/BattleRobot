(() => {
  "use strict";
  const page = document.body.dataset.page;
  if (!["setting", "play", "wars"].includes(page)) return;
  const storageKey = "dg-activity:v1", maxQueue = 128, maxBatch = 32,
    maxBytes = 64 * 1024, maxAttempts = 3,
    events = new Set(["click", "select", "change", "view", "key_down", "key_up", "pointer_down", "pointer_up", "start", "stop", "pause", "resume"]),
    targets = new Set(["factory_reset", "robot_card", "assembly_part", "assembly_option", "assembly_battery", "assembly_scale", "armor_material", "assembly_save", "assembly_publish", "assembly_clear", "assembly_remove", "assembly_confirm", "assembly_step", "assembly_view", "navigation", "drive", "weapon", "power", "round", "debug_parameter", "battery_parameter", "opponent", "algorithm", "battle_start", "battle_pause", "battle_resume", "control_surface"]),
    keys = new Set(["ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight", "Q", "W", "E", "R", "Escape"]),
    actions = new Set(["configure", "start", "manual_pause", "resume", "connect", "pause", "heartbeat", "enable", "disable", "trigger", "remove", "clear", "save", "publish", "confirm", "next", "back"]),
    groups = new Set(["chassis", "wheels", "weaponQ", "weaponW", "armor", "accessory"]),
    parameters = new Set(["drive_speed_m_s", "turn_speed_deg_s", "weapon_rpm", "weapon_cycle_speed", "weapon_grip_force_n", "voltage_v", "capacity_ah", "mass_kg", "position_x", "position_y", "position_z", "rotation_x", "rotation_y", "rotation_z"]),
    identifiers = new Set(["robot_id", "red_robot_id", "part_id", "option_id", "design_id", "instance_id", "round_id", "match_id"]),
    numbers = new Set(["generation", "data_generation", "selection_revision", "round_revision", "battery_count", "scale", "slot", "forward", "turn", "speed_m_s", "turn_speed_deg_s", "rpm", "grip_force_n", "cycle_speed", "value"]),
    uuid = /^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/,
    identifier = /^[A-Za-z0-9_./:-]{1,160}$/;
  let sessionID, pageID, sequence = 0, queue = [], context = () => ({}),
    request = null, timer = null, leaving = false, sent = 0, failed = 0, dropped = 0;
  try {
    const saved = JSON.parse(sessionStorage.getItem(storageKey));
    sessionID = uuid.test(saved?.session_id) ? saved.session_id : crypto.randomUUID();
    sequence = Number.isSafeInteger(saved?.sequence) && saved.sequence >= 0 ? saved.sequence : 0;
    pageID = crypto.randomUUID();
    queue = Array.isArray(saved?.queue) ? saved.queue.filter((row) =>
      row?.event && uuid.test(row.event.event_id) && uuid.test(row.event.page_id) &&
      Number.isSafeInteger(row.event.seq) && row.event.seq > 0 &&
      Number.isFinite(row.event.client_at) && ["setting", "play", "wars"].includes(row.event.page) &&
      events.has(row.event.event) && targets.has(row.event.target) &&
      Number.isInteger(row.attempts) && row.attempts >= 0 && row.attempts < maxAttempts,
    ).slice(-maxQueue) : [];
  } catch (_) {
    try { sessionID = crypto.randomUUID(); pageID = crypto.randomUUID(); } catch (_) { return; }
  }
  function cleanData(value) {
    const clean = {};
    if (!value || typeof value !== "object") return clean;
    for (const [key, item] of Object.entries(value)) {
      if (identifiers.has(key) && validIdentifier(key, item)) clean[key] = item;
      else if (numbers.has(key) && Number.isFinite(item) && Math.abs(item) <= 1e6 &&
        (!["generation", "data_generation", "selection_revision", "round_revision", "slot", "battery_count"].includes(key) || Number.isSafeInteger(item) && item >= 0)) clean[key] = item;
      else if (["enabled", "selected"].includes(key) && typeof item === "boolean") clean[key] = item;
      else if (key === "key" && keys.has(item)) clean[key] = item;
      else if (key === "action" && actions.has(item)) clean[key] = item;
      else if (key === "group" && groups.has(item)) clean[key] = item;
      else if (key === "algorithm" && ["goap", "hfsm", "hybrid"].includes(item)) clean[key] = item;
      else if (key === "material_id" && ["aluminum_6061", "steel", "titanium_6_4"].includes(item)) clean[key] = item;
      else if (key === "destination" && ["setting", "play", "wars"].includes(item)) clean[key] = item;
      else if (key === "parameter" && parameters.has(item)) clean[key] = item;
      else if (key === "phase" && ["idle", "running", "complete", "error"].includes(item)) clean[key] = item;
    }
    return clean;
  }
  function validIdentifier(key, value) {
    if (typeof value !== "string") return false;
    if (["design_id", "match_id"].includes(key)) return uuid.test(value);
    if (key === "round_id") return value === "initial" || uuid.test(value);
    if (["robot_id", "red_robot_id"].includes(key)) return /^[a-z][a-z0-9_]{0,100}$/.test(value);
    if (key === "part_id") return /^P-\d{4}$/.test(value);
    if (key === "option_id") return value === "weapon:none" || /^[CWGAT]-\d{3}$/.test(value);
    if (key === "instance_id") return /^[A-Za-z0-9_-]{1,100}$/.test(value);
    return identifier.test(value);
  }
  // Restored rows pass through the same allowlist as new events.
  queue = queue.map((row) => ({ attempts: row.attempts, event: {
    event_id: row.event.event_id, page_id: row.event.page_id, seq: row.event.seq,
    client_at: row.event.client_at, page: row.event.page, event: row.event.event,
    target: row.event.target, data: cleanData(row.event.data),
  } }));
  sequence = Math.max(sequence, ...queue.map((row) => row.event.seq));
  function persist() {
    try { sessionStorage.setItem(storageKey, JSON.stringify({ session_id: sessionID, sequence, queue })); } catch (_) {}
  }
  function schedule(delay = 1000) {
    if (timer !== null || leaving) return;
    timer = setTimeout(() => { timer = null; flush(); }, delay);
  }
  function record(event, target, data = {}) {
    try {
      if (!events.has(event) || !targets.has(target)) return false;
      if (queue.length >= maxQueue) { queue.shift(); dropped++; }
      queue.push({ attempts: 0, event: {
        event_id: crypto.randomUUID(), page_id: pageID, seq: ++sequence,
        client_at: Date.now() / 1000, page, event, target,
        data: cleanData({
          design_id: target.startsWith("assembly_") || target === "armor_material"
            ? document.getElementById("assembly-dialog")?.dataset.activityDesign : undefined,
          ...context(), ...data,
        }),
      } });
      schedule();
      return true;
    } catch (_) { return false; }
  }
  async function flush(keepalive = false) {
    if (request || !queue.length) return;
    const batch = [];
    for (const row of queue.slice(0, maxBatch)) {
      const candidate = JSON.stringify({ schema_version: 1, session_id: sessionID, events: [...batch.map((entry) => entry.event), row.event] });
      if (new TextEncoder().encode(candidate).byteLength > maxBytes) break;
      batch.push(row);
    }
    if (!batch.length) { queue.shift(); dropped++; persist(); schedule(); return; }
    for (const row of batch) row.attempts++;
    persist();
    const controller = new AbortController(), timeout = setTimeout(() => controller.abort(), 3000),
      ids = new Set(batch.map((row) => row.event.event_id));
    request = controller;
    let retryDelay = 1000;
    try {
      const response = await fetch("/api/activity/events", {
        method: "POST", headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ schema_version: 1, session_id: sessionID, events: batch.map((row) => row.event) }),
        // The private tunnel needs existing same-origin authentication; no cookies enter event data.
        cache: "no-store", credentials: "same-origin", priority: "low", keepalive, signal: controller.signal,
      }), ack = await response.json();
      if (!response.ok || !Number.isInteger(ack.accepted) || !Number.isInteger(ack.duplicates) ||
        ack.accepted < 0 || ack.duplicates < 0 || ack.accepted + ack.duplicates !== batch.length ||
        typeof ack.queued !== "boolean" || (ack.accepted > 0 && !ack.queued) ||
        ack.dropped !== 0 || ack.recording !== true) throw Error("Activity acknowledgement incomplete");
      queue = queue.filter((row) => !ids.has(row.event.event_id));
      sent += batch.length;
    } catch (_) {
      failed++;
      retryDelay = 2000;
      queue = queue.filter((row) => {
        if (ids.has(row.event.event_id) && row.attempts >= maxAttempts) { dropped++; return false; }
        return true;
      });
    } finally {
      clearTimeout(timeout); request = null; persist();
      if (queue.length) schedule(retryDelay);
    }
  }
  window.DGActivity = {
    context(value) { context = typeof value === "function" ? value : () => value || {}; },
    record, flush,
    get status() { return { pending: queue.length, sent, failed, dropped }; },
  };
  const staticTargets = {
    "factory-reset-open": ["factory_reset", "configure"], "factory-reset-confirm": ["factory_reset", "confirm"],
    "factory-reset-cancel": ["factory_reset", "back"], "factory-reset-check": ["factory_reset", "configure"],
    "keyboard-toggle": ["power"], "round-start": ["round", "start"], "wars-new-round": ["round", "start"],
    "wars-pause": ["battle_pause"], "debug-apply": ["debug_parameter", "save"], "debug-reset": ["debug_parameter", "configure"],
    "battery-install": ["battery_parameter", "save"], "debug-target-reset": ["control_surface", "configure"],
    "assembly-open": ["assembly_view", "enable"], "assembly-close": ["assembly_view", "disable"],
    "assembly-new": ["assembly_clear", "configure"], "assembly-clear": ["assembly_clear", "clear"],
    "assembly-save": ["assembly_save", "save"], "assembly-publish": ["assembly_publish", "publish"], "assembly-drive": ["assembly_publish", "publish"],
    "assembly-confirm": ["assembly_confirm", "confirm"], "assembly-back": ["assembly_step", "back"], "assembly-next": ["assembly_step", "next"],
    "assembly-reset-view": ["assembly_view", "configure"], "assembly-library-refresh": ["assembly_view", "configure"],
  };
  function identify(node) {
    if (!node) return null;
    const data = {}, known = staticTargets[node.id];
    let target = known?.[0];
    if (known?.[1]) data.action = known[1];
    if (keys.has(node.dataset?.move)) { target = "drive"; data.key = node.dataset.move; }
    else if (/^[0-3]$/.test(node.dataset?.weapon)) { target = "weapon"; data.slot = Number(node.dataset.weapon); }
    else if (["setting", "play", "wars"].includes(node.dataset?.robotLink)) { target = "navigation"; data.destination = node.dataset.robotLink; }
    else if (targets.has(node.dataset?.activityTarget)) {
      target = node.dataset.activityTarget;
      Object.assign(data, cleanData({ option_id: node.dataset.activityOption, part_id: node.dataset.activityPart,
        instance_id: node.dataset.activityInstance, group: node.dataset.activityGroup, design_id: node.dataset.activityDesign,
        action: node.dataset.activityAction, robot_id: node.dataset.activityRobot,
        value: node.dataset.activityStep === undefined ? undefined : Number(node.dataset.activityStep) }));
    } else if (node.name === "robot" && node.type === "radio") { target = "robot_card"; data.robot_id = node.value; }
    else if (parameters.has(node.dataset?.activityParameter)) {
      const parameter = node.dataset.activityParameter;
      target = ["voltage_v", "capacity_ah", "mass_kg"].includes(parameter) ? "battery_parameter" : "debug_parameter";
      data.parameter = parameter;
    }
    if (!target) return null;
    const designID = document.getElementById("assembly-dialog")?.dataset.activityDesign;
    if ((target.startsWith("assembly_") || target === "armor_material") && !data.design_id) data.design_id = designID;
    return { target, data: cleanData({ ...data, enabled: !node.disabled && node.getAttribute?.("aria-disabled") !== "true" }) };
  }
  const observe = (type, callback, surface = document) => surface.addEventListener(type, callback, { capture: true, passive: true });
  observe("click", (event) => {
    const found = identify(event.target?.closest?.("button,a,input,select"));
    if (found) record("click", found.target, found.data);
  });
  observe("change", (event) => {
    const node = event.target;
    if (node?.name === "robot" && node.type === "radio") {
      record("select", "robot_card", { robot_id: node.value, selected: node.checked === true });
    } else if (node?.id === "wars-red-robot") record("select", "opponent", { red_robot_id: node.value });
    else if (node?.id === "wars-algorithm") record("select", "algorithm", { algorithm: node.value });
    else if (node?.type === "number" || node?.type === "range") {
      const raw = String(node.value).trim(), value = Number(raw);
      if (!raw || !Number.isFinite(value)) return;
      if (node.id === "assembly-battery-count") record("change", "assembly_battery", { battery_count: value });
      else if (node.dataset?.activityTarget === "assembly_scale") {
        const found = identify(node); if (found) record("change", found.target, { ...found.data, scale: value / 100 });
      } else if (parameters.has(node.dataset?.activityParameter)) record("change",
        ["voltage_v", "capacity_ah", "mass_kg"].includes(node.dataset.activityParameter) ? "battery_parameter" : "debug_parameter", {
        parameter: node.dataset.activityParameter, value,
        slot: node.dataset.activitySlot === undefined ? undefined : Number(node.dataset.activitySlot),
        instance_id: node.dataset.activityInstance,
      });
    }
  });
  const pressed = new Set(), pointers = new Map();
  function keyEvent(event, down) {
    const key = /^Key[QWER]$/.test(event.code) ? event.code.slice(3) : event.code;
    if (!keys.has(key) || event.ctrlKey || event.metaKey || event.altKey || event.isComposing || (down && event.repeat)) return;
    const editable = event.target?.closest?.('input,textarea,select,[contenteditable="true"]');
    if (editable && !editable.readOnly && !editable.disabled) return;
    if (down) { if (pressed.has(key)) return; pressed.add(key); }
    else { if (!pressed.delete(key) || key === "Escape") return; }
    record(down ? "key_down" : "key_up", key.startsWith("Arrow") ? "drive" : key === "Escape" ? "control_surface" : "weapon", { key });
  }
  observe("keydown", (event) => keyEvent(event, true));
  observe("keyup", (event) => keyEvent(event, false));
  observe("pointerdown", (event) => {
    const found = identify(event.target?.closest?.("button,a,input,select"));
    if (!found || !["drive", "weapon"].includes(found.target) || pointers.size >= 8) return;
    pointers.set(event.pointerId, found); record("pointer_down", found.target, found.data);
  });
  for (const type of ["pointerup", "pointercancel"]) observe(type, (event) => {
    const found = pointers.get(event.pointerId); if (!found) return;
    pointers.delete(event.pointerId); record("pointer_up", found.target, found.data);
  });
  window.addEventListener("blur", () => { pressed.clear(); pointers.clear(); });
  window.addEventListener("pagehide", () => {
    leaving = true; clearTimeout(timer); timer = null;
    pressed.clear(); pointers.clear();
    // Include stop intents emitted by the application's other pagehide handlers.
    Promise.resolve().then(() => { persist(); flush(true); });
  });
  window.addEventListener("pageshow", () => { leaving = false; if (queue.length) schedule(); });
  record("view", "navigation");
  persist();
})();
