(() => {
  "use strict";
  const tr = (text) => window.DGI18n?.t(text) ?? text;
  const apiFetch = (input, options) => window.DGFactoryReset?.fetch
    ? window.DGFactoryReset.fetch(input, options) : (window.DGI18n?.fetch || fetch)(input, options);
  const el = (id) => document.getElementById(id);
  const operationPages = new Set(["play", "wars"]);
  const isWars = document.body.dataset.page === "wars";
  const isPlay = operationPages.has(document.body.dataset.page);
  const driveKeys = new Set([
    "ArrowUp",
    "ArrowDown",
    "ArrowLeft",
    "ArrowRight",
  ]);
  const weaponCodes = ["KeyQ", "KeyW", "KeyE", "KeyR"];
  const heldKeys = new Set(),
    heldWeapons = new Set(),
    blockedWeapons = new Set(),
    pointers = new Map();
  const view = el("unity-view"),
    image = el("unity-frame");
  const moveButtons = [...document.querySelectorAll("[data-move]")];
  const weaponButtons = [...document.querySelectorAll("button[data-weapon]")];
  let robots = [],
    selectedRobot = null,
    selectedID = null,
    selectionRevision = null,
    selectionEpoch = 0,
    selectionNavigationID = null,
    selectionNavigationRevision = null;
  let selectionConfirmed = false,
    selectionInvalid = false,
    selectionRequest = null;
  let catalogueRequest = null,
    catalogueController = null,
    lastCatalogueRefresh = -Infinity,
    settingRosterBound = false;
  let initialized = false,
    pageRestoring = false,
    clientReloading = false,
    globalRefreshRequest = null;
  let robotVisibility = { revision: 0, deleted_robot_ids: [] },
    serverSelection = null,
    visibilityRequest = null,
    deleteCandidate = null;
  const selectableRobot = (robot) => Boolean(robot && robot.deleted !== true);
  let active = false,
    serverReady = false,
    runtimeReady = false,
    activeLease = null;
  let runtimeError = "";
  let closingControl = null,
    serverEditLock = null,
    lastLockReadStarted = -Infinity,
    pageFocused = true;
  function operationPhase() {
    return active
      ? runtimeReady
        ? "active"
        : "arming"
      : closingControl
        ? "closing"
        : "idle";
  }
  function canEditDebug() {
    return !isWars && canPrepareScene();
  }
  function canPrepareScene() {
    return (
      operationPhase() === "idle" &&
      !serverEditLock?.locked &&
      !batteryRequest &&
      !batteryLoading &&
      !batteryAwaitingNative &&
      !roundRequest &&
      !roundLoading &&
      !roundAwaitingNative &&
      !roundNeedsRefresh &&
      connected() &&
      !runtimeError &&
      !selectionInvalid &&
      !disposed &&
      !clientReloading &&
      !window.DGFactoryReset?.blocked &&
      !document.hidden &&
      pageFocused
    );
  }
  function sceneResetPending() {
    return Boolean(
      sceneContext &&
        sceneContext.reset_seq >
          (sceneActualMatches() &&
          sceneActual.scene_id === sceneContext.scene_id
            ? (sceneActual.target_reset_seq_applied ?? -1)
            : -1),
    );
  }
  function sceneReadyForOperation() {
    if (isWars) return warsActualMatches();
    return Boolean(
      sceneContext?.accepted &&
        roundReadyForOperation() &&
        sceneContext.round_revision === roundModel.round_revision &&
        sceneContext.round_id === roundModel.round_id &&
        sceneActualMatches() &&
        sceneActual.round_revision === roundModel.round_revision &&
        sceneActual.round_id === roundModel.round_id &&
        sceneActual.enabled &&
        sceneActual.scene_id === sceneContext.scene_id &&
        sceneActual.target_passive === true,
    );
  }
  function debugWorkPending() {
    if (isWars)
      return Boolean(
        roundRequest || roundLoading || roundNeedsRefresh || warsRequest,
      );
    return Boolean(
      debugRequest ||
        debugNeedsRefresh ||
        debugAwaitingNative ||
        batteryRequest ||
        batteryLoading ||
        batteryNeedsRefresh ||
        batteryAwaitingNative ||
        roundRequest ||
        roundLoading ||
        roundNeedsRefresh ||
        roundAwaitingNative ||
        sceneLoading ||
        sceneResetPending() ||
        (sceneContext && !sceneContext.accepted),
    );
  }
  function acceptEditLock(value, started = performance.now()) {
    if (
      started < lastLockReadStarted ||
      typeof value?.debug_edit_lock?.locked !== "boolean"
    )
      return;
    serverEditLock = value.debug_edit_lock;
    lastLockReadStarted = started;
  }
  function finishClosing(task) {
    if (closingControl !== task) return;
    closingControl = null;
    lastStatusRequest = -Infinity;
    showControls();
  }
  let command = { forward: 0, turn: 0, weapon_seq: [0, 0, 0, 0] };
  let pending = null,
    request = null,
    revision = 0,
    session = 0,
    sequence = 0;
  let acknowledgedWeapons = [0, 0, 0, 0],
    weaponEventTimes = [0, 0, 0, 0];
  let awaitingWeapons = [0, 0, 0, 0];
  let armingWeapons = [null, null, null, null],
    weaponNotice = "",
    stopReason = "";
  let actualBusy = [null, null, null, null],
    actualActive = [null, null, null, null];
  let serverOffset = null,
    lastContact = null,
    lastHeartbeat = 0;
  let statusRequest = null,
    lastStatusRequest = -Infinity,
    lastMetrics = 0,
    disposed = false;
  const frame = {
    available: false,
    busy: false,
    next: 0,
    version: null,
    url: null,
    displayedSrc: null,
    aspectRatio: null,
    loadingURL: null,
    controller: null,
    reader: null,
    cancelDecode: null,
    cancelPaint: null,
    epoch: 0,
    count: 0,
    times: [],
    transport: "jpeg",
    jpegRetryAt: 0,
    updatedAt: null,
    streaming: false,
    streamRetryAt: 0,
    pending: null,
    presenting: false,
  };
  // WARS power and participant state belong to the Native match, not the
  // short keyboard lease. Reconnecting only reacquires input and a pause lease.
  let warsConfig = null,
    warsActual = null,
    warsOwned = null,
    warsRequest = null,
    warsLeaseRequest = null,
    warsReadRequest = null,
    warsReadAt = -Infinity,
    warsLeaseAt = -Infinity,
    warsSnapshotAt = -Infinity,
    warsSampleStarted = -Infinity,
    warsServerTime = 0,
    warsError = "",
    warsFenced = false,
    warsPausePending = "";
  const warsAlgorithms = new Set(["hybrid", "goap", "hfsm"]);
  const warsPrepared = new Map();
  let warsEntry = null,
    warsEntryMessage = "",
    warsEntryFailed = false;
  function renderWarsEntry() {
    if (!isPlay || isWars) return;
    for (const link of document.querySelectorAll("[data-robot-link]")) {
      if (link.dataset.robotLink !== "wars") continue;
      link.setAttribute("aria-busy", String(Boolean(warsEntry)));
      link.classList.toggle("is-preparing", Boolean(warsEntry));
    }
    write(
      "wars-entry-label",
      warsEntry ? tr("正在准备 WARS…") : tr("继承调参，进入 WARS"),
    );
    write(
      "wars-entry-status",
      warsEntryMessage ||
        tr("自动应用有效调参，再将双方归位、恢复满电与 HP，关闭武器。刷新 WARS 不会重置。"),
    );
    if (el("wars-entry-status"))
      el("wars-entry-status").dataset.state = warsEntryFailed
        ? "error"
        : warsEntry
          ? "pending"
          : "ready";
  }
  function debugAppliedMatches() {
    return Boolean(
      debugModel &&
        debugActual &&
        !debugAwaitingNative &&
        !debugActual.error &&
        debugActual.robot_id === selectedID &&
        debugActual.selection_revision === selectionRevision &&
        performance.now() - debugActual.receivedAt <= 2000 &&
        debugActual.tuning_revision === debugModel.tuning_revision &&
        debugActual.tuning_id === debugModel.tuning_id &&
        sameTuning(debugActual.values, debugModel.requested),
    );
  }
  function warsBlueTuningMatches() {
    const p = warsParticipant("blue");
    return Boolean(
      p &&
        debugModel &&
        !p.tuning_error &&
        p.tuning_revision === debugModel.tuning_revision &&
        p.tuning_id === debugModel.tuning_id &&
        sameTuning(p.applied_tuning, debugModel.requested),
    );
  }
  function checkWarsEntry(task) {
    if (
      warsEntry !== task ||
      disposed ||
      selectionEpoch !== task.epoch ||
      selectedID !== task.robot_id ||
      selectionInvalid
    )
      throw Error(tr("机器人或页面已更改，本次进入已取消"));
  }
  async function waitWarsEntry(task, predicate, message, timeout = 15000) {
    const deadline = performance.now() + timeout;
    warsEntryMessage = message;
    renderWarsEntry();
    while (true) {
      checkWarsEntry(task);
      if (predicate()) return;
      if (performance.now() >= deadline)
        throw Error(message + tr("超时，请保持页面连接后重试；不会重复提交复位"));
      await new Promise((resolve) => setTimeout(resolve, 100));
    }
  }
  async function readEntryBattle(task) {
    checkWarsEntry(task);
    const response = await apiFetch(
        "/api/wars?robot=" + encodeURIComponent(selectedID),
        { cache: "no-store", signal: AbortSignal.timeout(3000) },
      ),
      value = await response.json();
    checkWarsEntry(task);
    if (!response.ok) throw Error(value.error || tr("对战状态读取失败"));
    if (
      value.robot_id !== selectedID ||
      value.selection_revision !== selectionRevision ||
      value.selected !== true ||
      value.config?.blue_robot_id !== selectedID ||
      value.config.selection_revision !== selectionRevision ||
      value.config.round_revision !== roundModel.round_revision ||
      value.config.round_id !== roundModel.round_id ||
      typeof value.config.started !== "boolean"
    )
      throw Error(tr("对战场次已更改，请等待状态确认后重试"));
    return value.config;
  }
  async function enterWars(link) {
    if (!isPlay || isWars || warsEntry || disposed) return;
    const task = {
      epoch: selectionEpoch,
      robot_id: selectedID,
      navigating: false,
    };
    warsEntry = task;
    warsEntryFailed = false;
    warsEntryMessage = tr("正在退出 PLAY 操作并确认对战状态…");
    stopControls(warsEntryMessage);
    stopDebugScene(tr("正在准备 WARS，已关闭调试目标"));
    renderWarsEntry();
    const navigate = (message = tr("调参已继承，正在进入 WARS…")) => {
      checkWarsEntry(task);
      task.navigating = true;
      warsEntryMessage = message;
      renderWarsEntry();
      location.assign(link.href);
    };
    try {
      await waitWarsEntry(
        task,
        () =>
          selectionConfirmed &&
          connected() &&
          roundModel &&
          !roundRequest &&
          !roundLoading,
        tr("正在确认当前机器人和场次…"),
      );
      if ((await readEntryBattle(task)).started) {
        navigate(tr("正在返回本场 WARS，不修改调参或对战状态…"));
        return;
      }
      await waitWarsEntry(
        task,
        () =>
          !active &&
          !closingControl &&
          !serverEditLock?.locked &&
          !debugRequest &&
          !debugLoading &&
          !batteryRequest &&
          !batteryLoading &&
          !batteryReadback &&
          debugModel &&
          batteryModel &&
          roundReadyForOperation(),
        tr("正在等待 PLAY 请求结束…"),
      );
      if (debugNeedsRefresh) await loadDebugTuning(true);
      if (batteryNeedsRefresh) await loadBattery(true);
      checkWarsEntry(task);
      if (debugNeedsRefresh || batteryNeedsRefresh)
        throw Error(tr("保存版本尚未确认，请检查连接后重试"));
      // Validate both before either write, so an invalid battery cannot partly
      // save otherwise valid tuning and then silently leave the page.
      const tuningValues = validateDebugDraft(),
        batteryValues = validateBatteryDraft();
      if (!sameTuning(tuningValues, debugModel.requested)) {
        await waitWarsEntry(
          task,
          () => canEditDebug() && !debugRequest && !debugLoading,
          tr("正在等待参数可保存…"),
        );
        warsEntryMessage = tr("正在保存驾驶与武器调参…");
        renderWarsEntry();
        await applyDebugTuning();
        checkWarsEntry(task);
        if (
          !sameTuning(debugModel.requested, tuningValues) ||
          debugNeedsRefresh
        )
          throw Error(debugMessage || tr("驾驶与武器参数保存未确认"));
      }
      await waitWarsEntry(
        task,
        () => debugAppliedMatches() && !debugRequest && !debugLoading,
        tr("正在等待驾驶与武器参数生效…"),
      );
      if (!sameBattery(batteryValues, batteryModel.requested)) {
        await waitWarsEntry(
          task,
          () => canEditDebug() && !batteryRequest && !batteryLoading,
          tr("正在等待电池参数可保存…"),
        );
        warsEntryMessage = tr("正在保存电池配置…");
        renderWarsEntry();
        await applyBatteryParameters();
        checkWarsEntry(task);
        if (
          !sameBattery(batteryModel.requested, batteryValues) ||
          batteryNeedsRefresh
        )
          throw Error(batteryMessage || tr("电池参数保存未确认"));
      }
      await waitWarsEntry(
        task,
        () =>
          debugAppliedMatches() &&
          batteryAppliedMatches() &&
          !batteryAwaitingNative &&
          !batteryRequest &&
          !batteryLoading,
        tr("正在等待蓝方完整调参生效…"),
      );
      if ((await readEntryBattle(task)).started) {
        navigate(tr("正在返回本场 WARS，不修改调参或对战状态…"));
        return;
      }
      await waitWarsEntry(task, canStartRound, tr("正在确认双方可以复位…"));
      let reset = null;
      warsEntryMessage = tr("正在将双方归位、恢复满电与 HP，关闭武器…");
      renderWarsEntry();
      await startRound((body) => {
        reset = {
          round_id: body.round_id,
          round_revision: body.expected_round_revision + 1,
        };
      });
      checkWarsEntry(task);
      if (!reset) throw Error(tr("复位尚未提交，请等待状态确认后重试"));
      if (roundError && roundModel?.round_id !== reset.round_id) {
        try {
          if ((await readEntryBattle(task)).started) {
            navigate(tr("其他页面已启动本场 WARS，保留状态并返回对战…"));
            return;
          }
        } catch (_) {
          // An uncertain reset is recovered below using its original identity.
        }
      }
      await waitWarsEntry(
        task,
        () =>
          roundModel?.round_revision === reset.round_revision &&
          roundModel.round_id === reset.round_id &&
          !roundRequest &&
          !roundLoading &&
          !roundNeedsRefresh &&
          !roundAwaitingNative &&
          roundReadyForOperation(),
        tr("正在等待双方复位完成…"),
        20000,
      );
      await waitWarsEntry(
        task,
        () => debugAppliedMatches() && batteryAppliedMatches(),
        tr("正在核对新局继承的蓝方调参…"),
      );
      navigate();
    } catch (error) {
      if (!disposed && warsEntry === task) {
        warsEntryFailed = true;
        warsEntryMessage = tr("未进入 WARS：") + error.message;
      }
    } finally {
      if (warsEntry === task && !task.navigating) warsEntry = null;
      showControls();
      renderWarsEntry();
    }
  }
  function bindWarsEntry() {
    if (isWars || !isPlay) return;
    for (const link of document.querySelectorAll("[data-robot-link]")) {
      if (link.dataset.robotLink !== "wars") continue;
      link.addEventListener("click", (event) => {
        if (
          event.ctrlKey ||
          event.metaKey ||
          event.shiftKey ||
          event.altKey ||
          (event.button !== undefined && event.button !== 0)
        )
          return;
        event.preventDefault();
        enterWars(link);
      });
    }
    renderWarsEntry();
  }
  function warsContext() {
    return {
      robot_id: selectedID,
      selection_revision: selectionRevision,
      round_revision: roundModel.round_revision,
      round_id: roundModel.round_id,
      sent_at: sourceNow(),
    };
  }
  function warsConfigMatches(value = warsConfig) {
    return Boolean(
      value &&
        value.version === 1 &&
        Number.isSafeInteger(value.revision) &&
        value.revision >= 0 &&
        typeof value.match_id === "string" &&
        value.match_id &&
        value.blue_robot_id === selectedID &&
        robots.some((r) => r.id === value.red_robot_id) &&
        warsAlgorithms.has(value.algorithm) &&
        value.selection_revision === selectionRevision &&
        value.round_revision === roundModel?.round_revision &&
        value.round_id === roundModel?.round_id &&
        typeof value.started === "boolean" &&
        (value.manual_paused === undefined ||
          typeof value.manual_paused === "boolean"),
    );
  }
  function warsActualMatches() {
    const value = warsActual;
    return Boolean(
      warsConfigMatches() &&
        value &&
        performance.now() - warsSnapshotAt <= 2000 &&
        warsServerTime -
          value.updated_at +
          (performance.now() - warsSampleStarted) / 1000 >=
          -0.25 &&
        warsServerTime -
          value.updated_at +
          (performance.now() - warsSampleStarted) / 1000 <=
          2 &&
        value.version === 1 &&
        value.match_id === warsConfig.match_id &&
        value.revision === warsConfig.revision &&
        value.selection_revision === selectionRevision &&
        value.round_revision === roundModel.round_revision &&
        value.round_id === roundModel.round_id &&
        value.blue_robot_id === selectedID &&
        value.red_robot_id === warsConfig.red_robot_id &&
        value.algorithm === warsConfig.algorithm &&
        value.started === warsConfig.started &&
        (value.manual_paused === true) ===
          (warsConfig.manual_paused === true) &&
        typeof value.terminal === "boolean" &&
        [
          "ready",
          "starting",
          "running",
          "paused",
          "finished",
          "error",
        ].includes(value.phase) &&
        ["blue", "red"].every((side) => {
          const p = value.participants?.[side],
            id = side === "blue" ? selectedID : warsConfig.red_robot_id;
          return (
            p &&
            p.side === side &&
            p.robot_id === id &&
            p.control === (side === "blue" ? "human" : "actions_ai") &&
            typeof p.powered === "boolean" &&
            typeof p.power_latched === "boolean" &&
            typeof p.alive === "boolean" &&
            validTargetHealth(p.hp, id) &&
            validBattery(p.battery) &&
            p.hp.round_revision === roundModel.round_revision &&
            p.hp.round_id === roundModel.round_id &&
            p.battery.round_revision === roundModel.round_revision &&
            p.battery.round_id === roundModel.round_id
          );
        }),
    );
  }
  function warsParticipant(side) {
    return warsActualMatches() ? warsActual.participants[side] : null;
  }
  function warsConnectionFresh() {
    return Boolean(
      warsOwned &&
        warsConfigMatches() &&
        warsOwned.match_id === warsConfig.match_id &&
        warsOwned.connected === true &&
        warsOwned.valid_until > sourceNow() &&
        !warsFenced &&
        pageFocused &&
        !document.hidden,
    );
  }
  function warsBlockReason() {
    if (!connected()) return tr("服务连接中，双方保持暂停");
    if (robots.some((robot) => robot.id === warsConfig?.red_robot_id && robot.deleted === true))
      return tr("红方机器人已删除，请重新选择对手");
    if (selectionInvalid) return tr("机器人选择已更改，请返回选择页");
    if (!selectionConfirmed || !roundReadyForOperation())
      return tr("等待机器人和场地就绪");
    if (runtimeError) return tr("运行状态异常，双方暂停");
    if (warsError) return warsError;
    if (warsFenced) return tr("另一浏览器已接管本场对战");
    if (warsRequest || roundRequest) return tr("正在确认对战请求");
    if (!warsConfigMatches() || !warsActualMatches())
      return tr("等待双方 HP、电量与对战状态确认");
    if (warsActual.error || warsActual.phase === "error")
      return tr("对战异常：") + (warsActual.error || tr("运行状态异常"));
    if (warsActual.terminal) return tr("对战已结束，可开始新一局");
    if (
      ["blue", "red"].some((side) => {
        const p = warsActual.participants[side];
        return p.hp.error || p.battery.error;
      })
    )
      return tr("双方状态异常，等待原生运行状态确认");
    if (warsConfig.started && warsConfig.manual_paused === true)
      return tr("已手动暂停 · HP 与电量保留，点击继续对战后恢复");
    if (warsConfig.started)
      return warsActual.phase === "running"
        ? ""
        : tr("双方已暂停，连接恢复后自动继续");
    if (
      debugLoading ||
      !debugModel ||
      debugNeedsRefresh ||
      debugAwaitingNative ||
      !warsBlueTuningMatches()
    )
      return tr("等待蓝方继承 PLAY 驾驶与武器调参确认");
    if (
      batteryLoading ||
      !batteryModel ||
      batteryNeedsRefresh ||
      batteryAwaitingNative ||
      !batteryAppliedMatches()
    )
      return tr("等待蓝方继承 PLAY 电池配置确认");
    if (
      ["blue", "red"].some((side) => {
        const p = warsActual.participants[side];
        return (
          !p.alive ||
          p.hp.error ||
          p.battery.error ||
          p.battery.depleted ||
          !p.battery.can_start
        );
      })
    )
      return tr("双方需有可用 HP 和足够启动电量");
    return "";
  }
  function renderWars() {
    if (!isWars) return;
    const hpText = (value) =>
      value > 0 && value < 0.1 ? "<0.1" : Number(value.toFixed(2));
    const configured = warsConfigMatches(),
      matched = warsActualMatches(),
      started = configured && warsConfig.started,
      terminal = matched && warsActual.terminal;
    for (const side of ["blue", "red"]) {
      const p = matched ? warsActual.participants[side] : null,
        id = side === "blue" ? selectedID : warsConfig?.red_robot_id,
        name = robots.find((robot) => robot.id === id)?.name || tr("等待机器人"),
        hp = p && !p.hp.error ? p.hp : null,
        battery = p && !p.battery.error ? p.battery : null;
      write("wars-" + side + "-name", name);
      write(
        "wars-" + side + "-hp",
        hp ? hpText(hp.hp) + " / " + hpText(hp.max_hp) + " HP" : "— / — HP",
      );
      write(
        "wars-" + side + "-energy",
        battery
          ? battery.remaining_wh.toFixed(2) +
              " / " +
              battery.capacity_wh.toFixed(2) +
              " Wh"
          : "— / — Wh",
      );
      write(
        "wars-" + side + "-power",
        battery ? battery.power_w.toFixed(1) + " W" : "— W",
      );
      write(
        "wars-" + side + "-state",
        !p
          ? tr("等待实时状态")
          : !p.alive
            ? tr("已击毁")
            : terminal
              ? tr("对战结束")
              : warsActual.phase === "paused"
                ? tr("暂停 · 电量保留")
                : p.powered
                  ? tr("已启动 · 仿真电池")
                  : tr("待启动 · 仿真电池"),
      );
      for (const [metric, data] of [
        ["hp", hp],
        ["energy", battery],
      ]) {
        const bar = el("wars-" + side + "-" + metric + "-bar");
        bar.value = data ? data.percent : 0;
        bar.setAttribute(
          "aria-valuetext",
          data ? data.percent.toFixed(1) + "%" : tr("等待实时确认"),
        );
      }
      el("wars-" + side + "-card").dataset.state = !p
        ? "unknown"
        : !p.alive
          ? "destroyed"
          : "ready";
    }
    const blue = matched ? warsActual.participants.blue : null,
      tuning =
        blue &&
        !blue.tuning_error &&
        sameTuning(blue.applied_tuning, blue.applied_tuning)
          ? blue.applied_tuning
          : null,
      battery = blue && !blue.battery.error ? blue.battery : null,
      number = (n) => String(Number(n.toFixed(2))),
      slots =
        selectedRobot?.weapon_slots.filter((slot) => slot.installed) || [],
      slotValues = (key, filter, suffix) =>
        tuning
          ? slots
              .filter(filter)
              .map(
                (slot) =>
                  slot.key + " " + number(tuning[key][slot.slot]) + suffix,
              )
              .join(" · ") || tr("未装备")
          : "—";
    write(
      "wars-inherit-speed",
      tuning ? number(tuning.drive_speed_m_s) + " m/s" : "—",
    );
    write(
      "wars-inherit-turn",
      tuning ? number(tuning.turn_speed_deg_s) + "°/s" : "—",
    );
    write(
      "wars-inherit-rpm",
      slotValues("weapon_rpm", (slot) => slot.mode === "toggle", " RPM"),
    );
    write(
      "wars-inherit-force",
      slotValues("weapon_grip_force_n", (slot) => slot.grip === true, " N"),
    );
    write(
      "wars-inherit-cycle",
      slotValues("weapon_cycle_speed", (slot) => slot.mode === "cycle", "×"),
    );
    write(
      "wars-inherit-battery",
      battery
        ? number(battery.voltage_v) +
            " V · " +
            number(battery.capacity_ah) +
            " Ah · " +
            number(battery.battery_mass_kg) +
            " kg"
        : "—",
    );
    write(
      "wars-inherit-state",
      warsBlueTuningMatches() ? tr("已同步蓝方当前应用参数") : tr("等待蓝方参数确认"),
    );
    write(
      "motor-speed",
      tuning
        ? number(tuning.drive_speed_m_s) +
            " m/s · " +
            number(tuning.turn_speed_deg_s) +
            "°/s"
        : "—",
    );
    const red = el("wars-red-robot"),
      algorithm = el("wars-algorithm");
    write(
      "wars-red-caption",
      robots.find((robot) => robot.id === warsConfig?.red_robot_id)?.name ||
        tr("等待对手"),
    );
    if (configured) {
      red.value = warsConfig.red_robot_id;
      algorithm.value = warsConfig.algorithm;
    }
    red.disabled = algorithm.disabled =
      !configured || started || Boolean(warsRequest) || !selectionConfirmed;
    const reason = warsBlockReason();
    el("keyboard-toggle").disabled = started || Boolean(reason) || !pageFocused;
    el("keyboard-toggle").setAttribute("aria-pressed", String(started));
    buttonLabel(
      "keyboard-toggle",
      started
        ? terminal
          ? tr("对战已结束")
          : tr("机器已启动")
        : warsRequest
          ? tr("正在启动…")
          : tr("启动对战"),
    );
    let status =
      reason ||
      (started
        ? runtimeReady
          ? tr("对战中 · 方向键驾驶，Q/W/E/R 使用武器 · Esc 清空输入")
          : tr("对战已启动，正在连接键盘控制")
        : tr("选择红方和策略，启动后进入对战"));
    if (terminal)
      status =
        (warsActual.winner_side === "draw"
          ? tr("平局")
          : warsActual.winner_side === "blue"
            ? tr("蓝方获胜")
            : warsActual.winner_side === "red"
              ? tr("红方获胜")
              : tr("对战结束")) +
        (warsActual.end_reason ? " · " + warsActual.end_reason : "");
    write("wars-status", status);
    write("keyboard-status", weaponNotice || status);
    write(
      "wars-ai-state",
      !started
        ? tr("策略待命")
        : matched && warsActual.participants.red.ai
          ? warsActual.participants.red.ai.state ||
            warsActual.participants.red.ai.intent ||
            tr("策略待命")
          : tr("等待策略状态"),
    );
    el("wars-new-round").hidden = !terminal;
    el("wars-new-round").disabled = !canStartRound();
    renderWarsPause(configured, matched, started, terminal);
    document.body.classList.toggle("wars-started", started && !terminal);
  }
  function warsResumeConfirmed(matched = warsActualMatches()) {
    return Boolean(
      matched && warsActual.phase === "paused" && !warsActual.error,
    );
  }
  function renderWarsPause(configured, matched, started, terminal) {
    const pause = el("wars-pause");
    if (!pause) return;
    const manualPaused = configured && warsConfig.manual_paused === true;
    pause.hidden = !started || terminal;
    pause.disabled =
      !started ||
      terminal ||
      !connected() ||
      !pageFocused ||
      document.hidden ||
      warsFenced ||
      Boolean(warsRequest) ||
      Boolean(roundRequest) ||
      Boolean(runtimeError) ||
      (manualPaused && !warsResumeConfirmed(matched));
    pause.setAttribute("aria-pressed", String(manualPaused));
    pause.setAttribute("aria-busy", String(Boolean(warsPausePending)));
    pause.textContent = warsPausePending
      ? warsPausePending === "resume"
        ? tr("正在继续…")
        : tr("正在暂停…")
      : manualPaused
        ? tr("继续对战")
        : tr("暂停对战");
  }
  function acceptWars(value, started) {
    if (started < warsSampleStarted || performance.now() - started > 2000)
      return false;
    if (
      value.robot_id !== selectedID ||
      value.selection_revision !== selectionRevision ||
      value.selected !== true ||
      !Number.isFinite(value.server_time) ||
      !warsConfigMatches(value.config)
    )
      throw Error(tr("对战响应不属于当前机器人和场次"));
    if (
      warsConfig &&
      value.config.match_id === warsConfig.match_id &&
      value.config.revision < warsConfig.revision
    )
      return false;
    if (warsConfig?.match_id !== value.config.match_id) {
      if (active) stopControls(tr("场次已更改，等待新对战确认"));
      warsOwned = null;
      warsFenced = false;
    }
    const opponentChanged = warsConfig?.red_robot_id !== value.config.red_robot_id;
    warsConfig = value.config;
    if (opponentChanged) renderWarsOpponentOptions();
    warsActual = value.actual || null;
    warsSnapshotAt = performance.now();
    warsSampleStarted = started;
    warsServerTime = value.server_time;
    warsError = "";
    if (warsOwned && value.connection?.revision >= warsOwned.revision) {
      if (value.connection.session_id !== warsOwned.session_id) {
        warsFenced = true;
        warsOwned = null;
        if (active) stopControls(tr("另一浏览器已接管对战"));
      } else if (
        value.connection.revision > warsOwned.revision ||
        value.connection.seq >= warsOwned.seq
      ) {
        warsOwned = value.connection;
      }
    }
    if (
      active &&
      (!warsActualMatches() ||
        warsActual.terminal ||
        warsActual.phase !== "running" ||
        !warsConnectionFresh())
    )
      stopControls(tr("对战暂停，输入已清空"));
    showControls();
    return true;
  }
  async function readWars() {
    if (
      warsReadRequest ||
      !roundModel ||
      !selectionConfirmed ||
      disposed ||
      document.hidden ||
      selectionInvalid
    )
      return;
    const task = new AbortController(),
      epoch = selectionEpoch,
      started = performance.now();
    warsReadRequest = task;
    warsReadAt = started;
    const timeout = setTimeout(() => task.abort(), 2000);
    try {
      const response = await apiFetch(
          "/api/wars?robot=" + encodeURIComponent(selectedID),
          { cache: "no-store", signal: task.signal },
        ),
        value = await response.json();
      if (!response.ok) throw Error(value.error || "HTTP " + response.status);
      if (
        epoch === selectionEpoch &&
        !disposed &&
        !document.hidden &&
        !task.signal.aborted
      )
        acceptWars(value, started);
    } catch (error) {
      if (!disposed && epoch === selectionEpoch) {
        warsError = tr("对战状态读取失败：") + error.message;
        if (active) stopControls(tr("对战连接中断，双方将暂停"));
      }
    } finally {
      clearTimeout(timeout);
      if (warsReadRequest === task) warsReadRequest = null;
      showControls();
    }
  }
  async function mutateWars(action, extra) {
    if (warsRequest || !warsConfigMatches()) return;
    if (["start", "manual_pause", "resume"].includes(action))
      window.DGActivity?.record?.(
        action === "manual_pause" ? "pause" : action,
        action === "start" ? "battle_start" : action === "resume" ? "battle_resume" : "battle_pause",
        { action },
      );
    const task = new AbortController(),
      epoch = selectionEpoch,
      started = performance.now(),
      body = {
        ...warsContext(),
        action,
        expected_revision: warsConfig.revision,
        request_id: crypto.randomUUID(),
        ...extra,
      };
    warsRequest = task;
    warsPausePending = ["manual_pause", "resume"].includes(action)
      ? action
      : "";
    warsError = "";
    showControls();
    const timeout = setTimeout(() => task.abort(), 3000);
    try {
      const response = await apiFetch("/api/wars", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify(body),
          signal: task.signal,
        }),
        value = await response.json();
      if (!response.ok) throw Error(value.error || "HTTP " + response.status);
      if (epoch === selectionEpoch && !disposed && !task.signal.aborted)
        acceptWars(value, started);
    } catch (error) {
      if (epoch === selectionEpoch && !disposed)
        warsError = tr("对战请求待确认：") + error.message;
      if (action === "start" && epoch === selectionEpoch && !disposed) {
        debugNeedsRefresh = true;
        batteryNeedsRefresh = true;
      }
      // A timeout may have committed start. Read it back; never replay start.
    } finally {
      clearTimeout(timeout);
      if (warsRequest === task) {
        warsRequest = null;
        warsPausePending = "";
      }
      warsReadAt = -Infinity;
      readWars();
      showControls();
    }
  }
  function startWars() {
    if (
      !isWars ||
      warsConfig?.started ||
      warsBlockReason() ||
      !pageFocused ||
      document.hidden
    )
      return;
    return mutateWars("start", {
      match_id: warsConfig.match_id,
      start_id: crypto.randomUUID(),
      expected_tuning_revision: debugModel.tuning_revision,
      expected_tuning_id: debugModel.tuning_id,
      expected_battery_revision: batteryModel.battery_revision,
      expected_battery_id: batteryModel.battery_id,
    });
  }
  function toggleWarsPause() {
    if (
      !isWars ||
      !connected() ||
      !warsConfigMatches() ||
      !warsConfig.started ||
      warsRequest ||
      roundRequest ||
      warsFenced ||
      !pageFocused ||
      document.hidden ||
      warsActual?.terminal
    )
      return;
    const resuming = warsConfig.manual_paused === true;
    if (resuming && !warsResumeConfirmed()) return;
    stopControls(
      resuming ? tr("正在继续对战，等待状态确认") : tr("正在暂停双方，输入已清空"),
    );
    return mutateWars(resuming ? "resume" : "manual_pause", {
      match_id: warsConfig.match_id,
    });
  }
  async function sendWarsLease(action) {
    if (
      warsLeaseRequest ||
      !warsConfigMatches() ||
      warsActual?.terminal ||
      warsFenced ||
      !pageFocused ||
      document.hidden
    )
      return;
    const connecting = action === "connect",
      owner = connecting
        ? { session_id: crypto.randomUUID(), seq: 0 }
        : warsOwned;
    if (!owner) return;
    const epoch = selectionEpoch,
      started = performance.now(),
      body = {
        ...warsContext(),
        action,
        match_id: warsConfig.match_id,
        session_id: owner.session_id,
        seq: ++owner.seq,
      };
    if (!connecting) body.expected_connection_revision = owner.revision;
    const task = new AbortController();
    warsLeaseRequest = task;
    warsLeaseAt = started;
    const timeout = setTimeout(() => task.abort(), 1200);
    try {
      const response = await apiFetch("/api/wars", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify(body),
          signal: task.signal,
        }),
        value = await response.json();
      if (!response.ok) throw Error(value.error || "HTTP " + response.status);
      if (
        epoch !== selectionEpoch ||
        disposed ||
        !pageFocused ||
        document.hidden ||
        task.signal.aborted
      )
        return;
      const connection = value.connection;
      if (
        connection?.session_id !== owner.session_id ||
        connection.match_id !== body.match_id ||
        connection.connected !== true ||
        !Number.isSafeInteger(connection.revision)
      )
        throw Error(tr("对战连接确认不匹配"));
      warsOwned = connection;
      acceptWars(value, started);
    } catch (error) {
      if (
        epoch === selectionEpoch &&
        !disposed &&
        pageFocused &&
        !document.hidden
      ) {
        warsOwned = connecting ? null : { ...owner, connected: false };
        warsError = tr("对战连接中断，双方暂停后自动重连");
        if (active) stopControls(warsError);
      }
    } finally {
      clearTimeout(timeout);
      if (warsLeaseRequest === task) warsLeaseRequest = null;
      showControls();
    }
  }
  function pauseWars(message) {
    if (!isWars) return;
    const owner = warsOwned;
    warsOwned = null;
    warsLeaseAt = -Infinity;
    warsLeaseRequest?.abort();
    warsLeaseRequest = null;
    if (owner && warsConfigMatches() && serverOffset !== null) {
      const body = {
        ...warsContext(),
        action: "pause",
        match_id: owner.match_id,
        session_id: owner.session_id,
        seq: owner.seq + 1,
        expected_connection_revision: owner.revision,
      };
      apiFetch("/api/wars", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(body),
        keepalive: true,
      }).catch(() => {});
    }
    if (message) warsError = message;
  }
  function warsNetworkTick(now) {
    if (!isWars) return;
    if (!warsReadRequest && now - warsReadAt >= 500) readWars();
    if (!connected()) {
      if (warsOwned) pauseWars(tr("连接中断，双方暂停后自动重连"));
      return;
    }
    if (
      !warsConfigMatches() ||
      warsRequest ||
      warsActual?.terminal ||
      warsActual?.error ||
      warsFenced ||
      !pageFocused
    )
      return;
    const preparedAt = warsPrepared.get(warsConfig.match_id);
    if (
      !warsConfig.started &&
      !warsActual &&
      warsConfig.revision === 0 &&
      (preparedAt === undefined ||
        (now - preparedAt >= 1000 && warsSampleStarted >= preparedAt))
    ) {
      warsPrepared.set(warsConfig.match_id, now);
      mutateWars("configure", {
        red_robot_id: warsConfig.red_robot_id,
        algorithm: warsConfig.algorithm,
      });
      return;
    }
    if (!warsLeaseRequest && now - warsLeaseAt >= 500)
      sendWarsLease(warsConnectionFresh() ? "heartbeat" : "connect");
    if (
      warsConfig.started &&
      warsActualMatches() &&
      !active &&
      !closingControl &&
      warsConnectionFresh() &&
      warsActual.phase === "running"
    )
      enableControls(true);
  }
  function renderWarsOpponentOptions() {
    const select = el("wars-red-robot");
    if (!select) return;
    const selected = warsConfig?.red_robot_id || select.value || "pussycat";
    select.replaceChildren();
    const visible = robots.filter(selectableRobot),
      removed = robots.find((robot) => robot.id === selected && robot.deleted === true);
    if (removed) {
      const placeholder = document.createElement("option");
      placeholder.value = selected;
      placeholder.disabled = true;
      placeholder.textContent = tr("已删除，请重新选择机器人");
      select.appendChild(placeholder);
    }
    for (const robot of visible) {
      const option = document.createElement("option");
      option.value = robot.id;
      option.textContent = robot.name;
      select.appendChild(option);
    }
    select.value = removed || visible.some((robot) => robot.id === selected)
      ? selected
      : visible[0]?.id || "";
  }
  function bindWars() {
    renderWarsOpponentOptions();
    const select = el("wars-red-robot");
    const configure = () => {
      if (!warsConfigMatches() || warsConfig.started || warsRequest)
        return renderWars();
      const red = select.value,
        algorithm = el("wars-algorithm").value;
      if (
        !robots.some((robot) => robot.id === red && selectableRobot(robot)) ||
        !warsAlgorithms.has(algorithm)
      )
        return renderWars();
      mutateWars("configure", { red_robot_id: red, algorithm });
    };
    select.addEventListener("change", configure);
    el("wars-algorithm").addEventListener("change", configure);
    el("wars-new-round").addEventListener("click", startRound);
    el("wars-pause")?.addEventListener("click", toggleWarsPause);
  }
  function write(id, value) {
    const node = el(id);
    if (node) node.textContent = value;
  }
  function buttonLabel(id, value) {
    const node = el(id);
    if (node) (node.querySelector("span") || node).textContent = value;
  }
  function connected() {
    return (
      lastContact !== null &&
      performance.now() - lastContact <= 20000 &&
      serverOffset !== null
    );
  }
  function sourceNow() {
    return (performance.now() + serverOffset) / 1000;
  }
  function movement() {
    return new Set([...heldKeys, ...[...pointers.values()].map((p) => p.key)]);
  }
  function slotConfig(slot) {
    return selectedRobot?.weapon_slots.find((item) => item.slot === slot);
  }
  function isGripSlot(slot) {
    return (
      slotConfig(slot)?.installed === true && slotConfig(slot)?.grip === true
    );
  }
  function gripSlots() {
    return (
      selectedRobot?.weapon_slots.filter(
        (slot) => slot.installed && slot.grip === true,
      ) || []
    );
  }
  function busyWeapon(slot) {
    return (
      (actualBusy[slot] === true && !gripSceneActive(slot)) ||
      awaitingWeapons[slot] > 0
    );
  }
  function operationBlockReason() {
    if (isWars) return warsBlockReason();
    if (!connected()) return stopReason || tr("服务连接中，暂不可启用操作");
    if (selectionInvalid) return tr("机器人选择已更改，请返回选择页重新进入");
    if (runtimeError) return tr("运行状态异常，暂不可启用操作");
    if (!selectionConfirmed) return tr("等待所选机器人就绪");
    if (closingControl) return tr("正在确认退出操作，请稍候");
    if (serverEditLock?.locked) return tr("其他操作会话尚未退出，请稍候");
    if (roundRequest) return tr("正在开始新一局，请等待确认");
    if (roundModel?.error) return tr("本局开始失败；退出操作后可明确开始新一局");
    if (roundLoading || roundNeedsRefresh || !roundModel)
      return tr("等待当前场次确认");
    if (!roundReadyForOperation())
      return roundModel.physics_reset_required
        ? tr("等待全场机器人、武器与目标完成新局复位")
        : tr("等待 ") + robots.length + tr(" 台机器人确认当前场次");
    if (debugRequest || debugLoading || debugNeedsRefresh)
      return tr("正在读取或保存机器人参数");
    if (debugAwaitingNative)
      return debugModel?.tuning_revision === 0
        ? tr("等待默认调试参数确认")
        : tr("等待机器人调试参数生效");
    if (
      batteryRequest ||
      batteryLoading ||
      batteryNeedsRefresh ||
      batteryAwaitingNative
    )
      return tr("等待电池参数生效确认");
    const battery = batteryAppliedMatches() ? batteryActual.value : null;
    if (!battery) return tr("电池状态尚未确认，暂不可启用操作");
    if (battery.error) return tr("电池状态异常；可在退出操作后开始新一局");
    if (battery.depleted) return tr("电池电量已耗尽，本局保持停机");
    if (!battery.can_start) return tr("剩余能量不足启动，本局保持停机");
    if (sceneLoading || sceneResetPending() || !sceneReadyForOperation())
      return tr("等待被动测试目标与场景就绪");
    return "";
  }
  function showControls(message) {
    if (!isPlay) return;
    const maxHP = expectedMaxHP(selectedID);
    write(
      "robot-max-hp",
      maxHP === null ? "— HP" : Number(maxHP.toFixed(2)) + " HP",
    );
    const keys = movement();
    for (const button of moveButtons) {
      button.disabled = !active || !runtimeReady;
      button.classList.toggle(
        "is-held",
        active && keys.has(button.dataset.move),
      );
      button.setAttribute(
        "aria-pressed",
        String(active && keys.has(button.dataset.move)),
      );
    }
    for (const button of weaponButtons) {
      const slot = Number(button.dataset.weapon),
        config = slotConfig(slot),
        installed = config?.installed === true,
        gripMode = isGripSlot(slot);
      button.setAttribute(
        "aria-label",
        (config?.key || weaponCodes[slot].slice(3)) +
          tr("，武器槽") +
          (slot + 1) +
          tr("，") +
          (installed ? config.label : tr("未装备")) +
          (installed
            ? gripMode
              ? tr("，按一次闭合并保持，再按松开")
              : config.mode === "toggle"
                ? tr("，按一次开启，再按关闭")
                : tr("，单次完整动作")
            : ""),
      );
      const known =
        typeof actualBusy[slot] === "boolean" &&
        typeof actualActive[slot] === "boolean";
      button.disabled =
        !installed ||
        !active ||
        !runtimeReady ||
        busyWeapon(slot) ||
        gripSceneTransitioning(slot);
      button.dataset.state = !installed
        ? "empty"
        : !known
          ? "unknown"
          : actualBusy[slot]
            ? "busy"
            : actualActive[slot]
              ? "active"
              : "ready";
      const label = button.querySelector("[data-weapon-label]"),
        mode = button.querySelector("[data-weapon-mode]");
      if (label) label.textContent = installed ? config.label : tr("未装备");
      if (mode)
        mode.textContent = !installed
          ? tr("空武器槽")
          : !known
            ? tr("等待遥测")
            : awaitingWeapons[slot]
              ? tr("等待确认")
              : gripMode
                ? actualActive[slot]
                  ? sceneActual?.is_gripped
                    ? tr("已夹持 · 再按松开")
                    : tr("闭合保持 · 再按松开")
                  : tr("按一次闭合并保持")
                : actualBusy[slot]
                  ? tr("动作中")
                  : config.mode === "toggle"
                    ? actualActive[slot]
                      ? tr("旋转中 · 再按关闭")
                      : tr("按一次开启")
                    : tr("单次完整动作");
      button.setAttribute(
        "aria-pressed",
        String(installed && actualActive[slot] === true),
      );
    }
    el("keyboard-toggle").disabled =
      Boolean(warsEntry) ||
      (!active &&
        (!connected() ||
          !selectionConfirmed ||
          selectionInvalid ||
          Boolean(closingControl) ||
          Boolean(serverEditLock?.locked) ||
          debugWorkPending() ||
          !batteryReadyForOperation() ||
          !sceneReadyForOperation()));
    el("keyboard-toggle").setAttribute("aria-pressed", String(active));
    buttonLabel(
      "keyboard-toggle",
      active ? tr("退出操作") : closingControl ? tr("正在退出操作…") : tr("启用操作"),
    );
    write(
      "keyboard-status",
      message ||
        (!active && (operationBlockReason() || stopReason)) ||
        (runtimeError
          ? tr("运行状态异常，操作不可用")
          : active
            ? weaponNotice ||
              (!runtimeReady
                ? tr("等待控制确认")
                : blockedWeapons.size
                  ? tr("松开武器键，再按一次操作")
                  : tr("操作已启用 · 方向键驾驶，Q/W/E/R 使用武器"))
            : selectionConfirmed
              ? tr("点击启用，驾驶 ") + selectedRobot.name
              : tr("等待所选模型就绪")),
    );
    el("keyboard-panel").classList.toggle("is-active", active);
    document.body.classList.toggle("keyboard-active", active);
    if (selectedRobot) {
      write(
        "weapon-note",
        selectedRobot.weapon_slots
          .filter((s) => s.installed)
          .map(
            (s) =>
              s.key +
              " " +
              s.label +
              "：" +
              (isGripSlot(s.slot)
                ? tr("按一次闭合并保持，再按松开")
                : s.mode === "toggle"
                  ? tr("按一次开启，再按关闭")
                  : tr("单次完整动作，忙时不排队")),
          )
          .join("；"),
      );
    }
    renderDebug();
    renderScene();
    renderTargetHealth();
    renderBattery();
    renderRound();
    if (isWars) renderWars();
    renderWarsEntry();
  }
  function clearHeld() {
    heldKeys.clear();
    heldWeapons.clear();
    const previousPointers = [...pointers];
    pointers.clear();
    for (const [id, pointer] of previousPointers) {
      try {
        pointer.node.releasePointerCapture(id);
      } catch (_) {}
    }
    pointers.clear();
  }
  async function neutralStop(lease) {
    if (!lease || serverOffset === null) return;
    const body = {
      robot_id: lease.robot_id,
      selection_revision: lease.selection_revision,
      round_revision: lease.round_revision,
      round_id: lease.round_id,
      session_id: lease.session_id,
      seq: ++sequence,
      forward: 0,
      turn: 0,
      stop: true,
      sent_at: sourceNow(),
    };
    if (isWars) {
      body.battle_id = lease.battle_id;
      body.battle_connection_id = lease.battle_connection_id;
    }
    const task = {
      lease,
      body,
      started: performance.now(),
      cutoff: body.sent_at + 0.5,
    };
    closingControl = task;
    const controller = new AbortController(),
      timeout = setTimeout(() => controller.abort(), 3000);
    try {
      const response = await apiFetch("/api/control", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(body),
        keepalive: true,
        signal: controller.signal,
      });
      const result = await response.json();
      if (
        response.ok &&
        result.robot_id === lease.robot_id &&
        result.selection_revision === lease.selection_revision &&
        result.session_id === lease.session_id &&
        result.stopped === true
      )
        finishClosing(task);
    } catch (_) {
      /* A fresh status must confirm closed/expired before editing. */
    } finally {
      clearTimeout(timeout);
    }
  }
  function stopControls(message) {
    const lease = active ? activeLease : null;
    if (lease) window.DGActivity?.record?.("stop", "power", { action: "disable", enabled: false });
    active = serverReady = runtimeReady = false;
    for (const key of heldWeapons) blockedWeapons.add(key);
    armingWeapons = [null, null, null, null];
    weaponNotice = "";
    stopReason = message || tr("操作已退出");
    clearHeld();
    pending = null;
    revision++;
    session++;
    const previous = request;
    request = null;
    previous?.controller.abort();
    command.forward = command.turn = 0;
    awaitingWeapons = [0, 0, 0, 0];
    if (lease) neutralStop(lease);
    activeLease = null;
    showControls(message);
    if (isPlay && frame.streaming) cancelFrameWork();
  }
  function connectionLost(message) {
    if (isWars) pauseWars(message);
    stopControls(message);
    lastContact = null;
    showControls(message);
    el("health").dataset.state = "offline";
    write("health", tr("服务连接中断"));
  }
  function enableControls(resumingWars = false) {
    if (warsEntry) return;
    if (isWars && resumingWars !== true) return startWars();
    if (
      !isPlay ||
      window.DGFactoryReset?.blocked ||
      clientReloading ||
      document.hidden ||
      !connected() ||
      !selectionConfirmed ||
      selectionInvalid
    ) {
      showControls(tr("所选模型尚未就绪"));
      return;
    }
    if (
      closingControl ||
      (!isWars && serverEditLock?.locked) ||
      debugWorkPending() ||
      !batteryReadyForOperation() ||
      !sceneReadyForOperation()
    ) {
      showControls(operationBlockReason() || tr("请等待调试请求确认，再启用操作"));
      return;
    }
    active = true;
    window.DGActivity?.record?.("start", "power", { action: "enable", enabled: true });
    serverReady = runtimeReady = false;
    session++;
    sequence = 0;
    activeLease = {
      robot_id: selectedID,
      selection_revision: selectionRevision,
      round_revision: roundModel.round_revision,
      round_id: roundModel.round_id,
      session_id: crypto.randomUUID(),
    };
    if (isWars) {
      activeLease.battle_id = warsConfig.match_id;
      activeLease.battle_connection_id = warsOwned.session_id;
    }
    acknowledgedWeapons = [...command.weapon_seq];
    armingWeapons = [null, null, null, null];
    weaponNotice = "";
    stopReason = "";
    clearHeld();
    command.forward = command.turn = 0;
    showControls();
    el("unity-view").focus({ preventScroll: true });
    cancelFrameWork();
    queueCommand(true);
    networkTick();
  }
  function queueCommand(initial = false) {
    if (!active || document.hidden || disposed || (!initial && !serverReady))
      return;
    if (!connected()) {
      connectionLost(tr("服务连接已过期，操作已退出"));
      return;
    }
    pending = {
      ...command,
      weapon_seq: [...command.weapon_seq],
      weaponEventTimes: [...weaponEventTimes],
      lease: { ...activeLease },
      epoch: selectionEpoch,
      initial,
      revision: ++revision,
    };
    lastHeartbeat = performance.now();
    flushControl();
  }
  async function flushControl() {
    if (!active || request || !pending || document.hidden) return;
    const value = pending;
    pending = null;
    const unsent = value.weapon_seq.map((n, i) =>
      !value.initial && n > acknowledgedWeapons[i]
        ? value.weaponEventTimes[i]
        : sourceNow(),
    );
    const body = {
      ...value.lease,
      forward: value.forward,
      turn: value.turn,
      weapon_seq: value.weapon_seq,
      seq: ++sequence,
      sent_at: Math.min(sourceNow(), ...unsent),
    };
    const task = {
      body,
      session,
      epoch: value.epoch,
      initial: value.initial,
      controller: new AbortController(),
    };
    request = task;
    const timeout = setTimeout(() => task.controller.abort(), 450),
      started = performance.now();
    try {
      const response = await apiFetch("/api/control", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(body),
        signal: task.controller.signal,
      });
      const result = await response.json();
      if (!response.ok) throw Error(result.error || "HTTP " + response.status);
      if (
        task.session !== session ||
        task.epoch !== selectionEpoch ||
        !active ||
        task.controller.signal.aborted
      )
        return;
      if (
        result.robot_id !== body.robot_id ||
        result.selection_revision !== body.selection_revision ||
        result.round_revision !== body.round_revision ||
        result.round_id !== body.round_id ||
        result.session_id !== body.session_id
      )
        throw Error(tr("控制响应不属于当前机器人"));
      lastContact = performance.now();
      write("control-rtt", Math.round(performance.now() - started) + " ms");
      if (task.initial) {
        command.weapon_seq = [...result.weapon_seq];
        acknowledgedWeapons = [...result.weapon_seq];
        serverReady = true;
        lastStatusRequest = -Infinity;
      } else
        acknowledgedWeapons = acknowledgedWeapons.map((n, i) =>
          Math.max(n, body.weapon_seq[i], result.weapon_seq?.[i] || 0),
        );
      showControls();
      write(
        "control-result",
        task.initial ? tr("控制已连接，等待原生确认") : tr("指令已送达"),
      );
    } catch (error) {
      if (task.session !== session || task.epoch !== selectionEpoch || !active)
        return;
      connectionLost(tr("控制连接中断，请重新启用"));
      write("control-result", tr("控制失败：") + error.message);
    } finally {
      clearTimeout(timeout);
      if (request === task) request = null;
      if (active && pending) flushControl();
    }
  }
  function updateDrive() {
    if (!active || !serverReady) return;
    const keys = movement(),
      forward = runtimeReady
        ? Number(keys.has("ArrowUp")) - Number(keys.has("ArrowDown"))
        : 0,
      turn = runtimeReady
        ? Number(keys.has("ArrowRight")) - Number(keys.has("ArrowLeft"))
        : 0;
    if (forward !== command.forward || turn !== command.turn) {
      command.forward = forward;
      command.turn = turn;
      queueCommand();
    }
    showControls();
  }
  function triggerWeapon(slot, sentAt = sourceNow()) {
    const config = slotConfig(slot);
    if (
      !active ||
      !runtimeReady ||
      !config?.installed ||
      busyWeapon(slot) ||
      gripSceneTransitioning(slot)
    )
      return false;
    armingWeapons[slot] = null;
    window.DGActivity?.record?.("start", "weapon", { action: "trigger", slot, key: "QWER"[slot] });
    weaponNotice = "";
    command.weapon_seq[slot]++;
    weaponEventTimes[slot] = sentAt;
    awaitingWeapons[slot] = command.weapon_seq[slot];
    queueCommand();
    showControls();
    return true;
  }
  function pressKeyboardWeapon(slot) {
    const config = slotConfig(slot);
    if (!config?.installed) return;
    if (runtimeReady) {
      triggerWeapon(slot);
      return;
    }
    armingWeapons[slot] ||= {
      sentAt: sourceNow(),
      createdAt: performance.now(),
      epoch: selectionEpoch,
      session,
    };
    weaponNotice = config.key + tr(" 已记录，等待控制确认（0.5 秒内有效）");
    showControls();
  }
  function flushArmingWeapons() {
    if (!active) return;
    const notices = [];
    for (let slot = 0; slot < 4; slot++) {
      const intent = armingWeapons[slot];
      if (!intent) continue;
      if (intent.epoch !== selectionEpoch || intent.session !== session) {
        armingWeapons[slot] = null;
        continue;
      }
      const key = slotConfig(slot)?.key || weaponCodes[slot].slice(3);
      if (performance.now() - intent.createdAt > 500) {
        armingWeapons[slot] = null;
        notices.push(key + tr(" 按键已过期，未执行；请松开后重新按下"));
      } else if (runtimeReady) {
        armingWeapons[slot] = null;
        if (!triggerWeapon(slot, intent.sentAt))
          notices.push(key + tr(" 尚未就绪，未执行；请松开后重新按下"));
      }
    }
    if (notices.length) {
      weaponNotice = notices.join("；");
      showControls();
    }
  }
  function suppressButtonShortcut(event) {
    if (!event.repeat || (event.code !== "Space" && event.code !== "Enter"))
      return false;
    return Boolean(
      event.target?.closest?.(
        "#keyboard-toggle,#battery-install,#round-start,#wars-pause,button[data-weapon],[data-move]",
      ),
    );
  }
  function bindControls() {
    el("keyboard-toggle").addEventListener("click", () => {
      if (isWars) startWars();
      else active ? stopControls(tr("操作已退出")) : enableControls();
    });
    for (const button of weaponButtons) {
      button.addEventListener("pointerdown", (event) => {
        if (event.pointerType === "mouse" && event.button !== 0) return;
        event.preventDefault();
        triggerWeapon(Number(button.dataset.weapon));
      });
      button.addEventListener("click", (event) => {
        if (event.detail === 0) triggerWeapon(Number(button.dataset.weapon));
      });
    }
    for (const button of moveButtons) {
      button.style.touchAction = "none";
      button.addEventListener("pointerdown", (event) => {
        if (
          !active ||
          !runtimeReady ||
          !driveKeys.has(button.dataset.move) ||
          (event.pointerType === "mouse" && event.button !== 0)
        )
          return;
        event.preventDefault();
        pointers.set(event.pointerId, {
          key: button.dataset.move,
          node: button,
        });
        try {
          button.setPointerCapture(event.pointerId);
        } catch (_) {}
        updateDrive();
      });
      button.addEventListener("lostpointercapture", (event) => {
        pointers.delete(event.pointerId);
        updateDrive();
      });
      button.addEventListener("contextmenu", (event) => event.preventDefault());
    }
    for (const type of ["pointerup", "pointercancel"])
      window.addEventListener(
        type,
        (event) => {
          pointers.delete(event.pointerId);
          updateDrive();
        },
        true,
      );
    window.addEventListener(
      "keydown",
      (event) => {
        if (suppressButtonShortcut(event)) {
          event.preventDefault();
          return;
        }
        if (
          !active ||
          event.ctrlKey ||
          event.metaKey ||
          event.altKey ||
          event.isComposing ||
          (!driveKeys.has(event.code) &&
            !weaponCodes.includes(event.code) &&
            event.code !== "Escape")
        )
          return;
        if (
          !event.target?.closest?.("#debug-panel") &&
          event.target?.closest?.(
            'textarea,select,input,[contenteditable="true"]',
          )
        )
          return;
        event.preventDefault();
        if (event.code === "Escape") {
          if (!event.repeat) {
            if (isWars) {
              clearHeld();
              armingWeapons = [null, null, null, null];
              command.forward = command.turn = 0;
              queueCommand();
              showControls(tr("输入已清空 · 对战继续，机器保持启动"));
            } else stopControls(tr("操作已退出"));
          }
          return;
        }
        const slot = weaponCodes.indexOf(event.code);
        if (slot >= 0) {
          if (event.repeat || heldWeapons.has(event.code)) return;
          heldWeapons.add(event.code);
          // A fresh keydown also proves a release that happened outside this page.
          blockedWeapons.delete(event.code);
          pressKeyboardWeapon(slot);
          return;
        }
        if (event.repeat) return;
        heldKeys.add(event.code);
        updateDrive();
      },
      true,
    );
    window.addEventListener(
      "keyup",
      (event) => {
        if (suppressButtonShortcut(event)) event.preventDefault();
        heldKeys.delete(event.code);
        heldWeapons.delete(event.code);
        blockedWeapons.delete(event.code);
        updateDrive();
        showControls();
      },
      true,
    );
  }
  function updateRobotContent() {
    const fields = {
      name: selectedRobot.name,
      role: selectedRobot.role,
      description: selectedRobot.description,
      competition: selectedRobot.competition,
    };
    for (const [field, value] of Object.entries(fields))
      for (const node of document.querySelectorAll(
        "[data-robot-" + field + "]",
      ))
        node.textContent = value;
    const equipped = selectedRobot.weapon_slots.filter((s) => s.installed),
      summary = equipped.map((s) => s.key + " · " + s.label).join(" / ");
    for (const node of document.querySelectorAll("[data-weapon-summary]"))
      node.textContent = summary || tr("无武器");
    for (const link of document.querySelectorAll("[data-robot-link]")) {
      link.href =
        "/" +
        link.dataset.robotLink +
        "?robot=" +
        encodeURIComponent(selectedID) +
        (!isPlay &&
        operationPages.has(link.dataset.robotLink) &&
        selectionNavigationID
          ? "&select=" +
            encodeURIComponent(selectionNavigationID) +
            "&from=" +
            selectionNavigationRevision
          : "");
      if (operationPages.has(link.dataset.robotLink))
        link.removeAttribute("aria-disabled");
    }
    for (const input of document.querySelectorAll('input[name="robot"]'))
      input.checked = input.value === selectedID;
    const preview = el("robot-preview-image");
    if (preview) {
      preview.src = selectedRobot.thumbnail;
      preview.alt = selectedRobot.name + tr(" 实际模型预览");
    }
    write(
      "weapon-note",
      equipped
        .map(
          (s) =>
            s.key +
            " " +
            s.label +
            "：" +
            (s.grip === true
              ? tr("按一次闭合并保持，再按松开")
              : s.mode === "toggle"
                ? tr("按一次开启，再按关闭")
                : tr("单次完整动作，忙时不排队")),
        )
        .join("；"),
    );
    try {
      if (!window.DGFactoryReset?.blocked)
        localStorage.setItem("dg-selected-robot", window.DGFactoryReset?.enabled
          ? JSON.stringify({ robot_id: selectedID, data_generation: window.DGFactoryReset.dataGeneration }) : selectedID);
    } catch (_) {}
    showControls();
  }
  function chooseSetting(robotID) {
    if (window.DGFactoryReset?.blocked) return;
    const robot = robots.find((r) => r.id === robotID);
    if (!selectableRobot(robot)) return;
    selectedID = robotID;
    selectedRobot = robot;
    selectionInvalid = false;
    stopReason = "";
    selectionEpoch++;
    // One navigation intent is shared by both operation pages for this choice. A
    // reload reuses the same transaction until acknowledged, never a new grant.
    selectionNavigationID = crypto.randomUUID();
    const url = new URL(location.href);
    url.searchParams.set("robot", robotID);
    history.replaceState(null, "", url.pathname + url.search + url.hash);
    updateRobotContent();
    el("enter-play")?.removeAttribute("aria-disabled");
    el("health").dataset.state = "online";
    write("health", tr("模型库已连接"));
    write(
      "selection-status",
      tr("已选择 ") + robot.name + tr(" · 换机进入后自动归位、恢复满电与满 HP"),
    );
  }
  function renderRobotRoster() {
    const list = el("robot-list"),
      existing = new Map(
        [...list.querySelectorAll("[data-robot-select]")].map((card) => [
          card.dataset.robotSelect,
          card,
        ]),
      ),
      template = existing.values().next().value;
    if (!template) throw Error(tr("机器人卡片模板缺失"));
    const fragment = document.createDocumentFragment();
    const visible = robots.filter(selectableRobot);
    visible.forEach((robot, index) => {
      const card = existing.get(robot.id) || template.cloneNode(true),
        radio = card.querySelector('input[name="robot"]'),
        thumbnail = card.querySelector("img");
      card.dataset.robotSelect = robot.id;
      radio.value = robot.id;
      radio.checked = false;
      radio.removeAttribute("checked");
      thumbnail.src = robot.thumbnail;
      thumbnail.alt = robot.name + tr(" 模型缩略图");
      card.querySelector(".robot-card-copy strong").textContent = robot.name;
      card.querySelector(".robot-card-copy small").textContent = robot.role;
      card.querySelector(".robot-card-index").textContent = String(
        index + 1,
      ).padStart(2, "0");
      if (robot.custom === true) {
        const entry = document.createElement("div"), button = document.createElement("button");
        entry.className = "robot-card-entry";
        button.type = "button";
        button.id = "robot-delete-" + robot.id;
        button.className = "robot-card-delete";
        button.textContent = tr("删除");
        button.setAttribute("aria-label", tr("删除自定义机器人 ") + robot.name);
        button.dataset.activityTarget = "robot_card";
        button.dataset.activityAction = "configure";
        button.dataset.activityRobot = robot.id;
        button.disabled = Boolean(visibilityRequest);
        button.addEventListener("click", () => openRobotDeletion(robot.id));
        entry.appendChild(card);
        entry.appendChild(button);
        fragment.append(entry);
      } else fragment.append(card);
    });
    list.replaceChildren(fragment);
    write("robot-count", String(visible.length).padStart(2, "0") + tr(" 台可选"));
  }
  function bindSettingRoster() {
    if (isPlay || settingRosterBound) return;
    el("robot-list").addEventListener("change", (event) => {
      const input = event.target;
      if (
        input?.name === "robot" &&
        input.checked &&
        robots.some((robot) => robot.id === input.value && selectableRobot(robot))
      )
        chooseSetting(input.value);
    });
    settingRosterBound = true;
    const dialog = el("robot-delete-dialog");
    el("robot-delete-cancel")?.addEventListener("click", closeRobotDeletion);
    el("robot-delete-confirm")?.addEventListener("click", confirmRobotDeletion);
    dialog?.addEventListener("cancel", (event) => {
      event.preventDefault();
      closeRobotDeletion();
    });
  }
  function acceptRobotVisibility(value) {
    const state = value.custom_visibility || { revision: 0, deleted_robot_ids: value.robots.filter((robot) => robot.deleted === true).map((robot) => robot.id) };
    if (!Number.isSafeInteger(state.revision) || state.revision < 0 || !Array.isArray(state.deleted_robot_ids) ||
      state.deleted_robot_ids.some((id) => typeof id !== "string" || !/^custom_[a-f0-9]{32}_v[1-9][0-9]*$/.test(id)))
      throw Error(tr("机器人列表可见性状态无效"));
    if (state.revision < robotVisibility.revision) return false;
    robotVisibility = { revision: state.revision, deleted_robot_ids: [...state.deleted_robot_ids] };
    serverSelection = value.selection;
    if (typeof window.dispatchEvent === "function" && typeof CustomEvent === "function")
      window.dispatchEvent(new CustomEvent("dg-robot-visibility", { detail: robotVisibility }));
    return true;
  }
  function fallbackSettingPreview(value) {
    const fallback = robots.find((robot) => robot.id === value.selection.robot_id && selectableRobot(robot)) ||
      robots.find((robot) => robot.id === value.default_robot && selectableRobot(robot)) || robots.find(selectableRobot);
    if (!fallback) throw Error(tr("没有可用机器人，请稍后刷新"));
    selectedID = fallback.id;
    selectionNavigationID = null;
    const url = new URL(location.href);
    url.searchParams.set("robot", selectedID);
    url.searchParams.delete("select"); url.searchParams.delete("from");
    history.replaceState(null, "", url.pathname + url.search + url.hash);
    return fallback;
  }
  function blockDeletedRobot() {
    selectionInvalid = true; selectionConfirmed = false;
    stopDebugScene(tr("该机器人已从选择列表移除"));
    stopControls(tr("该自定义机器人已删除，请返回选择页恢复或重新选择"));
    cancelFrameWork(true);
    write("selection-status", stopReason);
    for (const link of document.querySelectorAll("[data-robot-link]"))
      if (operationPages.has(link.dataset.robotLink)) {
        link.removeAttribute("href"); link.setAttribute("aria-disabled", "true");
      }
  }
  function deletionBlockReason(robotID) {
    return robotID === serverSelection?.robot_id
      ? tr("该机器人仍是服务器当前操作对象。请先结束当前对局，再进入另一台机器人的 PLAY / WARS 完成换机后删除。")
      : "";
  }
  async function openRobotDeletion(robotID) {
    const robot = robots.find((row) => row.id === robotID && row.custom === true && selectableRobot(row));
    if (!robot || visibilityRequest) return;
    const candidate = { robot_id: robotID };
    deleteCandidate = candidate;
    write("robot-delete-name", robot.name);
    write("robot-delete-status", tr("正在核对服务器当前操作对象…"));
    el("robot-delete-confirm").disabled = true;
    el("robot-delete-confirm").dataset.activityTarget = "robot_card";
    el("robot-delete-confirm").dataset.activityAction = "remove";
    el("robot-delete-confirm").dataset.activityRobot = robotID;
    el("robot-delete-cancel").dataset.activityTarget = "robot_card";
    el("robot-delete-cancel").dataset.activityAction = "back";
    el("robot-delete-cancel").dataset.activityRobot = robotID;
    el("robot-delete-dialog").showModal();
    try {
      await refreshRobotCatalogue(true);
      if (deleteCandidate !== candidate || disposed) return;
      const exists = robots.some((row) => row.id === robotID && selectableRobot(row)), reason = deletionBlockReason(robotID);
      write("robot-delete-status", !exists ? tr("该机器人已经从列表移除。装配设计仍保留。") : reason || tr("确认后仅移出此自定义版本；不会删除装配设计。"));
      el("robot-delete-confirm").disabled = !exists || Boolean(reason);
    } catch (error) {
      if (deleteCandidate === candidate) write("robot-delete-status", tr("暂不能删除：") + error.message);
    }
  }
  function closeRobotDeletion() {
    if (visibilityRequest) return;
    const robotID = deleteCandidate?.robot_id;
    deleteCandidate = null;
    el("robot-delete-dialog")?.close();
    const button = robotID && el("robot-delete-" + robotID), radio = [...document.querySelectorAll('input[name="robot"]')].find((input) => input.checked);
    (button || radio)?.focus();
  }
  async function changeRobotVisibility(robotID, action) {
    if (visibilityRequest) throw Error(tr("正在处理机器人列表，请稍候"));
    const robot = robots.find((row) => row.id === robotID);
    if (robot?.custom !== true) throw Error(tr("只能管理自定义机器人"));
    const body = { robot_id: robotID, action, expected_revision: robotVisibility.revision, request_id: crypto.randomUUID(), sent_at: sourceNow() },
      controller = new AbortController(), timeout = setTimeout(() => controller.abort(), 3000);
    visibilityRequest = controller;
    try {
      const response = await apiFetch("/api/assembly/robots/visibility", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body), signal: controller.signal }),
        value = await response.json();
      if (!response.ok) throw Object.assign(Error(value.error || tr("机器人列表更新失败")), { status: response.status });
      if (value.robot_id !== robotID || value.request_id !== body.request_id || value.deleted !== (action === "delete")) throw Error(tr("机器人列表更新结果不匹配"));
      await refreshRobotCatalogue(true);
      if (robotVisibility.deleted_robot_ids.includes(robotID) !== (action === "delete")) throw Error(tr("列表状态仍在同步，请刷新后核对"));
      return value;
    } catch (error) {
      try {
        await refreshRobotCatalogue(true);
        if (!error.status && robotVisibility.revision > body.expected_revision && robotVisibility.deleted_robot_ids.includes(robotID) === (action === "delete"))
          return { robot_id: robotID, deleted: action === "delete", visibility: robotVisibility };
      } catch (_) {}
      throw error;
    } finally {
      clearTimeout(timeout);
      if (visibilityRequest === controller) visibilityRequest = null;
      if (!isPlay && !disposed) renderRobotRoster();
    }
  }
  async function confirmRobotDeletion() {
    if (!deleteCandidate || visibilityRequest || el("robot-delete-confirm").disabled) return;
    const candidate = deleteCandidate;
    el("robot-delete-confirm").disabled = true;
    el("robot-delete-cancel").disabled = true;
    write("robot-delete-status", tr("正在从列表移除自定义机器人…"));
    try {
      await changeRobotVisibility(candidate.robot_id, "delete");
      window.DGActivity?.record?.("select", "robot_card", { robot_id: candidate.robot_id, action: "remove", selected: false });
      closeRobotDeletion();
      write("selection-status", tr("自定义机器人已从列表移除，装配设计保留，可恢复到列表。"));
    } catch (error) {
      if (deleteCandidate === candidate) {
        write("robot-delete-status", deletionBlockReason(candidate.robot_id) || tr("未删除：") + error.message);
        el("robot-delete-confirm").disabled = Boolean(deletionBlockReason(candidate.robot_id));
      }
    } finally { el("robot-delete-cancel").disabled = false; }
  }
  async function refreshRobotCatalogue(force = false) {
    if (catalogueRequest) return catalogueRequest;
    if (!force && performance.now() - lastCatalogueRefresh < 1000) return;
    const started = performance.now();
    lastCatalogueRefresh = started;
    const controller = new AbortController(),
      catalogueEpoch = selectionEpoch;
    catalogueController = controller;
    catalogueRequest = (async () => {
      const response = await apiFetch("/api/robots", {
          cache: "no-store",
          signal: controller.signal,
        }),
        value = await response.json();
      if (!response.ok) throw Error(value.error || tr("机器人列表刷新失败"));
      if (
        !Array.isArray(value.robots) ||
        !value.robots.length ||
        value.robots.some(
          (robot) => !robot.id || !Array.isArray(robot.weapon_slots),
        ) ||
        new Set(value.robots.map((robot) => robot.id)).size !==
          value.robots.length ||
        !Number.isSafeInteger(value.selection?.revision) ||
        !Number.isFinite(value.server_time)
      )
        throw Error(tr("机器人列表响应无效"));
      if (
        disposed ||
        controller.signal.aborted ||
        catalogueEpoch !== selectionEpoch
      )
        return;
      if (!acceptRobotVisibility(value)) return;
      let current = value.robots.find((robot) => robot.id === selectedID);
      if (!current) throw Error(tr("当前机器人暂未出现在已就绪列表中"));
      robots = value.robots;
      if (!isPlay && current.deleted === true) current = fallbackSettingPreview(value);
      selectedRobot = current;
      serverOffset =
        value.server_time * 1000 - (started + performance.now()) / 2;
      lastContact = performance.now();
      if (!isPlay) {
        selectionNavigationRevision = value.selection.revision;
        renderRobotRoster();
      }
      if (isWars) renderWarsOpponentOptions();
      updateRobotContent();
      if (isPlay && current.deleted === true) blockDeletedRobot();
      return value;
    })();
    const task = catalogueRequest,
      timeout = setTimeout(() => controller.abort(), 3000);
    try {
      return await task;
    } finally {
      clearTimeout(timeout);
      if (catalogueRequest === task) catalogueRequest = null;
      if (catalogueController === controller) catalogueController = null;
    }
  }
  const clientDraftKey = (id) => "dg-unapplied-client-draft:v1:" + id;
  function writeClientDrafts(value) {
    const key = clientDraftKey(selectedID);
    if (value.tuning || value.battery)
      sessionStorage.setItem(key, JSON.stringify(value));
    else sessionStorage.removeItem(key);
  }
  function persistClientDrafts() {
    if (window.DGFactoryReset?.blocked) return true;
    if (!isPlay || isWars || !selectedID) return true;
    const value = { robot_id: selectedID };
    if (window.DGFactoryReset?.enabled) value.data_generation = window.DGFactoryReset.dataGeneration;
    if (
      debugModel &&
      debugDraft &&
      !sameTuning(debugDraft, debugModel.requested)
    )
      value.tuning = {
        revision: debugModel.tuning_revision,
        id: debugModel.tuning_id,
        baseline: copyTuning(debugModel.requested),
        draft: copyTuning(debugDraft),
      };
    if (
      batteryModel &&
      batteryDraft &&
      !sameBattery(batteryDraft, batteryModel.requested)
    )
      value.battery = {
        revision: batteryModel.battery_revision,
        id: batteryModel.battery_id,
        baseline: copyBattery(batteryModel.requested),
        draft: copyBattery(batteryDraft),
      };
    try {
      writeClientDrafts(value);
      return true;
    } catch (_) {
      return !value.tuning && !value.battery;
    }
  }
  function restoreClientDraft(kind, snapshot) {
    if (isWars || window.DGFactoryReset?.blocked) return null;
    try {
      const value = JSON.parse(
          sessionStorage.getItem(clientDraftKey(selectedID)),
        ),
        entry = value?.[kind];
      if (value?.robot_id !== selectedID || !entry) return null;
      if (window.DGFactoryReset?.enabled && window.DGFactoryReset.dataGeneration > 0 && value.data_generation !== window.DGFactoryReset.dataGeneration) return null;
      const isTuning = kind === "tuning",
        revision = isTuning
          ? snapshot.tuning_revision
          : snapshot.battery_revision,
        id = isTuning ? snapshot.tuning_id : snapshot.battery_id,
        same = isTuning ? sameTuning : sameBattery;
      if (
        entry.revision !== revision ||
        entry.id !== id ||
        !same(entry.baseline, snapshot.requested)
      )
        return null;
      if (
        isTuning &&
        !["weapon_rpm", "weapon_cycle_speed", "weapon_grip_force_n"].every(
          (key) =>
            Array.isArray(entry.draft?.[key]) && entry.draft[key].length === 4,
        )
      )
        return null;
      if (!entry.draft || typeof entry.draft !== "object") return null;
      const result = isTuning
        ? copyTuning(entry.draft)
        : copyBattery(entry.draft);
      delete value[kind];
      writeClientDrafts(value);
      return result;
    } catch (_) {
      return null;
    }
  }
  function cancelGlobalStateReads() {
    catalogueController?.abort();
    catalogueController = null;
    catalogueRequest = null;
    statusRequest?.abort();
    statusRequest = null;
    debugLoading?.abort();
    debugLoading = null;
    batteryLoading?.abort();
    batteryLoading = null;
    roundLoading?.abort();
    roundLoading = null;
  }
  function clientStateWritePending() {
    return Boolean(
      selectionRequest ||
        debugRequest ||
        batteryRequest ||
        roundRequest ||
        warsRequest ||
        warsEntry ||
        visibilityRequest,
    );
  }
  async function refreshGlobalState() {
    if (
      !initialized ||
      !selectedID ||
      disposed ||
      document.hidden ||
      clientReloading
    )
      return;
    if (clientStateWritePending()) return false;
    if (globalRefreshRequest) return globalRefreshRequest;
    cancelGlobalStateReads();
    globalRefreshRequest = (async () => {
      try {
        const value = await refreshRobotCatalogue(true);
        if (!value || disposed || document.hidden || !isPlay) return;
        if (selectedRobot?.deleted === true) return;
        if (
          value.selection.robot_id !== selectedID ||
          value.selection.revision !== selectionRevision
        ) {
          selectionInvalid = true;
          selectionConfirmed = false;
          stopDebugScene(tr("机器人选择已更改，测试场景已关闭"));
          stopControls(tr("其他页面已切换机器人，请返回选择页"));
          cancelFrameWork(true);
          write("selection-status", tr("机器人选择已更改，请返回选择页重新进入。"));
          return;
        }
        if (pageRestoring) {
          pageRestoring = false;
          selectionInvalid = false;
          stopReason = tr("页面状态已同步，请重新启用操作");
        }
        const keepTuning = Boolean(
            debugModel &&
              debugDraft &&
              !sameTuning(debugDraft, debugModel.requested),
          ),
          keepBattery = Boolean(
            batteryModel &&
              batteryDraft &&
              !sameBattery(batteryDraft, batteryModel.requested),
          );
        await Promise.allSettled([
          refreshStatus(),
          loadDebugTuning(keepTuning),
          loadBattery(keepBattery),
          loadRound(),
        ]);
        if (isWars) await readWars();
      } catch (_) {
        write("health", tr("全局状态更新中，连接恢复后重试"));
      }
    })();
    const task = globalRefreshRequest;
    try {
      return await task;
    } finally {
      if (globalRefreshRequest === task) globalRefreshRequest = null;
    }
  }
  function canReloadClient() {
    return initialized && !clientStateWritePending();
  }
  async function prepareClientReload() {
    if (!canReloadClient()) return false;
    clientReloading = true;
    pageFocused = false;
    if (isPlay) {
      if (isWars) pauseWars(tr("网页版本已更新，双方暂停"));
      stopDebugScene(tr("网页版本已更新，正在同步"));
      stopControls(tr("网页版本已更新，操作已退出"));
      cancelFrameWork(true);
    }
    cancelGlobalStateReads();
    // The neutral command is keepalive; the existing server TTL also expires the old lease.
    if (closingControl)
      await new Promise((resolve) => setTimeout(resolve, 600));
    return true;
  }
  function exposeSettingRoster() {
    if (isPlay) return;
    window.DGSettingRobots = {
      refresh: () => refreshRobotCatalogue(true),
      async restore(robotID) {
        await refreshRobotCatalogue(true);
        return changeRobotVisibility(robotID, "restore");
      },
      async select(robotID, options = {}) {
        await refreshRobotCatalogue(true);
        if (!robots.some((robot) => robot.id === robotID && selectableRobot(robot)))
          throw Error(tr("机器人仍在等待原生程序就绪"));
        chooseSetting(robotID);
        const href = el("enter-play").href;
        if (options.enter === "play") location.assign(href);
        return { robot_id: selectedID, href };
      },
    };
    if (
      typeof window.dispatchEvent === "function" &&
      typeof CustomEvent === "function"
    )
      window.dispatchEvent(new CustomEvent("dg-setting-robots-ready"));
  }
  function consumeSelectionNavigation() {
    const url = new URL(location.href);
    if (!url.searchParams.has("select")) return;
    url.searchParams.delete("select");
    url.searchParams.delete("from");
    history.replaceState(null, "", url.pathname + url.search + url.hash);
  }
  async function beginSelection(expectedRevision, navigationID = null) {
    const epoch = selectionEpoch,
      robotID = selectedID,
      controller = new AbortController();
    const selectionID = navigationID || crypto.randomUUID();
    stopReason = "";
    selectionRequest = controller;
    const timeout = setTimeout(() => controller.abort(), 3000);
    write("selection-status", tr("正在载入 ") + selectedRobot.name + tr(" 模型…"));
    showControls();
    try {
      const response = await apiFetch("/api/select", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          robot_id: robotID,
          expected_revision: expectedRevision,
          selection_id: selectionID,
          sent_at: sourceNow(),
        }),
        signal: controller.signal,
      });
      const value = await response.json();
      if (!response.ok) throw Error(value.error || "HTTP " + response.status);
      if (epoch !== selectionEpoch || disposed || controller.signal.aborted)
        return;
      if (value.robot_id !== robotID || !Number.isSafeInteger(value.revision))
        throw Error(tr("模型选择响应不匹配"));
      selectionRevision = value.revision;
      consumeSelectionNavigation();
      loadDebugTuning();
      loadBattery();
      loadRound();
      lastStatusRequest = -Infinity;
      networkTick();
    } catch (error) {
      if (epoch !== selectionEpoch || disposed) return;
      if (controller.signal.aborted) {
        try {
          const check = await apiFetch("/api/robots", {
            cache: "no-store",
            signal: AbortSignal.timeout(3000),
          });
          const recovered = (await check.json()).selection;
          if (
            check.ok &&
            epoch === selectionEpoch &&
            !disposed &&
            (recovered?.selection_id === selectionID ||
              recovered?.revision === expectedRevision) &&
            recovered.robot_id === robotID &&
            Number.isSafeInteger(recovered.revision)
          ) {
            selectionRevision = recovered.revision;
            consumeSelectionNavigation();
            loadDebugTuning();
            loadBattery();
            loadRound();
            lastStatusRequest = -Infinity;
            networkTick();
            return;
          }
        } catch (_) {
          /* A selection readback never resends a command. */
        }
      }
      selectionInvalid = true;
      write(
        "selection-status",
        tr("载入失败：") + error.message + tr("。请返回选择页重试。"),
      );
      showControls();
    } finally {
      clearTimeout(timeout);
      if (selectionRequest === controller) selectionRequest = null;
    }
  }
  async function initialize() {
    const started = performance.now();
    try {
      const response = await apiFetch("/api/robots", {
        cache: "no-store",
        signal: AbortSignal.timeout(3000),
      });
      if (!response.ok) throw Error("HTTP " + response.status);
      const value = await response.json();
      if (disposed) return;
      if (
        !Array.isArray(value.robots) ||
        !value.robots.length ||
        value.robots.some(
          (robot) => typeof robot.id !== "string" || !robot.id,
        ) ||
        new Set(value.robots.map((robot) => robot.id)).size !==
          value.robots.length
      )
        throw Error(tr("机器人名单无效，请稍后重试"));
      robots = value.robots;
      acceptRobotVisibility(value);
      const retiredCustomSelection = clearRetiredCustomCache();
      serverOffset =
        value.server_time * 1000 - (started + performance.now()) / 2;
      lastContact = performance.now();
      const params = new URLSearchParams(location.search);
      let saved;
      try {
        saved = localStorage.getItem("dg-selected-robot");
        if (window.DGFactoryReset?.enabled) {
          try {
            const entry = JSON.parse(saved);
            saved = entry?.data_generation === window.DGFactoryReset.dataGeneration ? entry.robot_id : undefined;
          } catch (_) { if (window.DGFactoryReset.dataGeneration > 0) saved = undefined; }
        }
      } catch (_) {}
      selectedID = params.has("robot")
        ? params.get("robot")
        : robots.some((r) => r.id === saved)
          ? saved
          : value.default_robot;
      const removedCustom = (!params.has("robot") && retiredCustomSelection) ||
        (selectedID?.startsWith("custom_") && !robots.some((robot) => robot.id === selectedID));
      if (removedCustom) {
        const fallback = robots.find((robot) => robot.id === value.selection?.robot_id && robot.custom !== true && selectableRobot(robot)) ||
          robots.find((robot) => robot.id === value.default_robot && robot.custom !== true && selectableRobot(robot)) ||
          robots.find((robot) => robot.custom !== true && selectableRobot(robot));
        if (!fallback) throw Error(tr("没有可用机器人，请稍后刷新"));
        selectedID = fallback.id;
        if (isPlay) {
          selectionInvalid = true;
          disposed = true;
          pageFocused = false;
          write("selection-status", tr("旧的自组机器人已移除，请重新选择机器人。"));
          const next = new URL("/setting", location.href);
          next.searchParams.set("robot", fallback.id);
          next.searchParams.set("notice", "removed_custom");
          if (params.has("lang")) next.searchParams.set("lang", params.get("lang"));
          location.assign(window.DGI18n?.url?.(next.href) || next.pathname + next.search);
          return;
        }
      }
      if (!isPlay && robots.some((robot) => robot.id === selectedID && robot.deleted === true))
        fallbackSettingPreview(value);
      if (!isPlay) {
        renderRobotRoster();
        bindSettingRoster();
        for (const fieldset of document.querySelectorAll(
          "fieldset.robot-selector",
        ))
          fieldset.disabled = false;
      }
      if (
        !Number.isSafeInteger(value.selection?.revision) ||
        value.selection.revision < 0
      )
        throw Error(tr("机器人选择状态无效，请稍后重试"));
      if (!isPlay) selectionNavigationRevision = value.selection.revision;
      selectedRobot = robots.find((r) => r.id === selectedID);
      if (!selectedRobot) throw Error(tr("未知机器人，请返回选择页重新选择"));
      if (isPlay && selectedRobot.deleted === true)
        throw Error(tr("该自定义机器人已从列表删除，请返回选择页恢复或选择其他机器人"));
      el("health").dataset.state = "online";
      write("health", tr("模型库已连接"));
      updateRobotContent();
      if (!isPlay) {
        chooseSetting(selectedID);
        if (removedCustom || params.get("notice") === "removed_custom") {
          write("selection-status", tr("旧的自组机器人已移除，请重新选择机器人。"));
          const next = new URL(location.href);
          next.searchParams.delete("notice");
          history.replaceState(null, "", next.pathname + next.search + next.hash);
        }
        exposeSettingRoster();
        return;
      }
      image.hidden = true;
      bindControls();
      bindDebugPanel();
      bindBattery();
      bindWarsEntry();
      if (isWars) bindWars();
      el("round-start")?.addEventListener("click", startRound);
      const navigationID = params.get("select"),
        navigationFrom = params.get("from"),
        navigationRevision = Number(navigationFrom),
        changingRobot = value.selection.robot_id !== selectedID;
      if (changingRobot && !navigationID) {
        const currentRobot = robots.find(
          (robot) => robot.id === value.selection.robot_id,
        );
        selectionInvalid = true;
        stopReason = tr("请返回选择页确认换机；刷新不会重置模拟");
        write(
          "selection-status",
          tr("当前操作对象是 ") +
            (currentRobot?.name || tr("另一台机器人")) +
            tr("。请返回选择页确认切换，刷新不会重置模拟。"),
        );
        showControls();
        return;
      }
      if (
        changingRobot &&
        (!/^[A-Za-z0-9_-]{8,100}$/.test(navigationID) ||
          !/^\d+$/.test(navigationFrom || "") ||
          !Number.isSafeInteger(navigationRevision) ||
          navigationRevision !== value.selection.revision)
      ) {
        selectionInvalid = true;
        stopReason = tr("换机选择已过期，请返回选择页重新确认");
        write("selection-status", stopReason);
        showControls();
        return;
      }
      await beginSelection(
        changingRobot ? navigationRevision : value.selection.revision,
        changingRobot ? navigationID : null,
      );
    } catch (error) {
      selectionInvalid = true;
      write("selection-status", error.message);
      el("health").dataset.state = "offline";
      write("health", tr("无法载入模型库"));
      for (const link of document.querySelectorAll("[data-robot-link]")) {
        if (!operationPages.has(link.dataset.robotLink)) continue;
        link.removeAttribute("href");
        link.setAttribute("aria-disabled", "true");
      }
      showControls();
    } finally {
      initialized = true;
    }
  }
  function clearRetiredCustomCache() {
    // Session storage is per tab: every old tab performs its own one-time
    // cleanup, without later removing drafts for newly published robots.
    const marker = "dg-numbered-client-migration:v1", namespace = "numbered_v1";
    try {
      if (sessionStorage.getItem(marker) === namespace) return false;
      const known = new Set(robots.map((robot) => robot.id));
      const raw = localStorage.getItem("dg-selected-robot");
      let cached = raw;
      try { cached = JSON.parse(raw)?.robot_id || raw; } catch (_) {}
      const retiredSelection = typeof cached === "string" && cached.startsWith("custom_") && !known.has(cached);
      if (retiredSelection)
        localStorage.removeItem("dg-selected-robot");
      const retired = [];
      for (let i = 0; i < sessionStorage.length; i++) {
        const key = sessionStorage.key(i), prefix = "dg-unapplied-client-draft:v1:";
        if (key?.startsWith(prefix + "custom_") && !known.has(key.slice(prefix.length))) retired.push(key);
      }
      for (const key of retired) sessionStorage.removeItem(key);
      sessionStorage.setItem(marker, namespace);
      return retiredSelection;
    } catch (_) {}
    return false;
  }
  const debugRows = [...document.querySelectorAll("[data-debug-slot]")];
  let debugModel = null,
    debugDraft = null,
    debugDefinitions = [],
    debugRequest = null;
  let debugLoading = null,
    debugActual = null,
    debugMessage = "",
    debugError = false,
    debugNeedsRefresh = false;
  let debugAwaitingNative = false,
    lastDebugRefresh = -Infinity;
  const tuningKeys = [
    "drive_speed_m_s",
    "turn_speed_deg_s",
    "weapon_rpm",
    "weapon_cycle_speed",
    "weapon_grip_force_n",
  ];
  const copyTuning = (values) => ({
    drive_speed_m_s: values.drive_speed_m_s,
    turn_speed_deg_s: values.turn_speed_deg_s,
    weapon_rpm: [...values.weapon_rpm],
    weapon_cycle_speed: [...values.weapon_cycle_speed],
    weapon_grip_force_n: [...values.weapon_grip_force_n],
  });
  function sameTuning(a, b) {
    if (!a || !b) return false;
    return tuningKeys.every((key) =>
      Array.isArray(a[key]) && Array.isArray(b[key])
        ? a[key].length === 4 &&
          b[key].length === 4 &&
          a[key].every(
            (n, i) => Number.isFinite(n) && Math.abs(n - b[key][i]) < 0.0001,
          )
        : Number.isFinite(a[key]) &&
          Number.isFinite(b[key]) &&
          Math.abs(a[key] - b[key]) < 0.0001,
    );
  }
  function debugValue(values, def) {
    return def.slot === undefined ? values[def.key] : values[def.key][def.slot];
  }
  function validateDebugDraft() {
    if (!debugModel || !debugDraft) throw Error(tr("参数尚未载入"));
    for (const def of debugDefinitions) {
      const n = debugValue(debugDraft, def),
        bounds = debugModel.limits[def.key];
      if (
        def.invalid ||
        !Number.isFinite(n) ||
        n < bounds.min ||
        n > bounds.max
      )
        throw Error(
          def.label + tr("需为 ") + bounds.min + "–" + bounds.max + tr(" 之间的数值"),
        );
    }
    return copyTuning(debugDraft);
  }
  function fillDebugInputs() {
    for (const def of debugDefinitions) {
      def.invalid = false;
      for (const input of [def.range, def.number])
        input.value = String(debugValue(debugDraft, def));
    }
  }
  function renderDebug() {
    if (!isPlay || isWars || !el("debug-fields")) return;
    const busy = Boolean(debugRequest || debugLoading),
      ready = Boolean(debugModel) && canEditDebug();
    const phase = operationPhase();
    const editState =
      phase !== "idle" || serverEditLock?.locked
        ? "locked"
        : busy || debugWorkPending()
          ? "pending"
          : ready
            ? "editable"
            : "loading";
    write(
      "debug-edit-state",
      phase === "closing"
        ? tr("正在确认退出，暂不可修改调试")
        : phase !== "idle" || serverEditLock?.locked
          ? tr("操作优先：退出操作后可修改调试")
          : busy || debugWorkPending()
            ? tr("正在确认调试请求，请稍候")
            : ready
              ? tr("已退出操作，可修改调试参数")
              : tr("等待连接后可修改调试参数"),
    );
    if (el("debug-edit-state"))
      el("debug-edit-state").dataset.state = editState;
    el("debug-fields").disabled = !ready || busy || Boolean(warsEntry);
    let invalid = false;
    try {
      if (debugModel) validateDebugDraft();
    } catch (_) {
      invalid = true;
    }
    const dirty =
      Boolean(debugModel) &&
      (!sameTuning(debugDraft, debugModel.requested) || invalid);
    el("debug-apply").disabled =
      !ready || busy || !dirty || invalid || Boolean(warsEntry);
    el("debug-reset").disabled = !ready || busy || Boolean(warsEntry);
    write(
      "debug-dirty",
      !debugModel ? tr("参数待载入") : dirty ? tr("有未应用修改") : tr("参数已保存"),
    );
    el("debug-dirty").dataset.state = !debugModel
      ? "pending"
      : dirty
        ? "dirty"
        : "saved";
    const actual = debugActual;
    const actualMatches =
      actual &&
      actual.robot_id === selectedID &&
      actual.selection_revision === selectionRevision;
    const applied =
      actualMatches &&
      debugModel &&
      actual.tuning_revision === debugModel.tuning_revision &&
      actual.tuning_id === debugModel.tuning_id &&
      sameTuning(actual.values, debugModel.requested);
    el("debug-status").dataset.state =
      debugError || (!dirty && actualMatches && actual.error)
        ? "error"
        : busy || dirty || !applied
          ? "pending"
          : "applied";
    write(
      "debug-status",
      busy
        ? tr("正在读取或保存参数…")
        : debugError
          ? debugMessage
          : dirty
            ? tr("修改后点击“应用参数”保存")
            : actualMatches && actual.error
              ? tr("Unity 参数未生效：") + actual.error
              : applied
                ? tr("参数已生效")
                : debugMessage || tr("等待 Unity 确认参数"),
    );
    const summary =
      actualMatches && actual.values
        ? tr("Unity 已应用上限 · 驾驶 ") +
          actual.values.drive_speed_m_s +
          tr(" m/s · 转向 ") +
          actual.values.turn_speed_deg_s +
          "°/s"
        : tr("等待 Unity 上限设定确认");
    write("debug-applied", summary);
    write(
      "debug-measured-speed",
      actualMatches && Number.isFinite(actual.bodySpeed)
        ? tr("实测行驶速度：") +
            actual.bodySpeed.toFixed(2) +
            " m/s" +
            (typeof actual.grounded === "boolean"
              ? actual.grounded
                ? tr(" · 接地")
                : tr(" · 离地")
              : "")
        : tr("实测行驶速度：—"),
    );
    write(
      "debug-grip-actual",
      gripSlots().length && actualMatches
        ? tr("已应用夹力上限 ") +
            gripSlots()
              .map(
                (slot) =>
                  slot.key +
                  " " +
                  Number(actual.values.weapon_grip_force_n[slot.slot]).toFixed(
                    0,
                  ) +
                  " N",
              )
              .join(" · ")
        : tr("夹力上限待确认"),
    );
    for (const row of debugRows) {
      const slot = Number(row.dataset.debugSlot),
        config = slotConfig(slot);
      if (!config?.installed) continue;
      const output = row.querySelector("[data-tuning-actual]"),
        duration = row.querySelector("[data-cycle-duration]");
      if (output)
        output.textContent = !actualMatches
          ? tr("设定值待确认")
          : config.mode === "toggle"
            ? tr("设定 ") +
              Number(actual.values.weapon_rpm[slot]).toFixed(2) +
              tr(" RPM · 实测 ") +
              (Number.isFinite(actual.measuredRPM?.[slot])
                ? actual.measuredRPM[slot].toFixed(2) + " RPM"
                : "—")
            : tr("已应用速度 ×") +
              Number(actual.values.weapon_cycle_speed[slot]).toFixed(2);
      if (duration) {
        duration.hidden = config.mode !== "cycle";
        const seconds = actual?.durations?.[slot];
        duration.textContent = isGripSlot(slot)
          ? sceneReadyForOperation()
            ? tr("保持时无固定周期")
            : tr("夹持场景待就绪")
          : actualMatches && Number.isFinite(seconds) && seconds > 0
            ? tr("目标动作周期约 ") + seconds.toFixed(2) + tr(" 秒（受载荷影响）")
            : tr("目标动作周期待确认");
      }
    }
  }
  function debugInput(def, source) {
    if (warsEntry || !canEditDebug() || debugRequest || debugLoading) {
      source.value = String(debugValue(debugDraft, def));
      return;
    }
    const raw = String(source.value).trim(),
      value = Number(raw),
      bounds = debugModel.limits[def.key];
    def.invalid =
      !raw ||
      !Number.isFinite(value) ||
      value < bounds.min ||
      value > bounds.max;
    if (def.slot === undefined) debugDraft[def.key] = value;
    else debugDraft[def.key][def.slot] = value;
    if (!def.invalid)
      (source === def.range ? def.number : def.range).value = String(value);
    debugError = def.invalid;
    debugMessage = def.invalid
      ? def.label + tr("需为 ") + bounds.min + "–" + bounds.max + tr(" 之间的数值")
      : "";
    renderDebug();
  }
  function configureDebugFields() {
    debugDefinitions = [];
    const add = (key, label, range, number, slot) => {
      const def = { key, label, range, number, slot, invalid: false },
        bounds = debugModel.limits[key];
      for (const input of [range, number]) {
        input.dataset.activityParameter = key;
        if (slot !== undefined) input.dataset.activitySlot = String(slot);
        input.min = String(bounds.min);
        input.max = String(bounds.max);
        input.step = input === number ? "any" : String(bounds.step);
        input.oninput = () => debugInput(def, input);
      }
      debugDefinitions.push(def);
    };
    add(
      "drive_speed_m_s",
      tr("驾驶速度"),
      el("debug-drive-range"),
      el("debug-drive-number"),
    );
    add(
      "turn_speed_deg_s",
      tr("转向速度"),
      el("debug-turn-range"),
      el("debug-turn-number"),
    );
    if (el("debug-grip-group")) {
      const installedGrips = gripSlots();
      el("debug-grip-group").hidden = installedGrips.length === 0;
      const note = el("debug-grip-group").querySelector(".debug-grip-note");
      if (note)
        note.textContent =
          tr("操作时按 ") +
          installedGrips.map((slot) => slot.key).join(" / ") +
          tr(" 闭合并保持，再按对应键松开。能否夹住取决于实际接触。");
      const heading = el("debug-grip-group").querySelector(
        ".debug-control-heading label",
      );
      if (heading)
        heading.textContent =
          (installedGrips[0]?.key || "") + tr(" 夹力上限（仿真）");
      if (installedGrips.length) {
        el("debug-grip-range").setAttribute(
          "aria-label",
          installedGrips[0].key + tr(" 夹力上限"),
        );
        el("debug-grip-number").setAttribute(
          "aria-label",
          installedGrips[0].key + tr(" 夹力上限数值"),
        );
        add(
          "weapon_grip_force_n",
          installedGrips[0].key + tr(" 夹力上限"),
          el("debug-grip-range"),
          el("debug-grip-number"),
          installedGrips[0].slot,
        );
      }
      for (let slot = 0; slot < 4; slot++) {
        let wrapper = el("debug-grip-extra-" + slot);
        const extra = installedGrips
          .slice(1)
          .find((item) => item.slot === slot);
        if (!extra) {
          if (wrapper) wrapper.hidden = true;
          continue;
        }
        if (!wrapper) {
          wrapper = document.createElement("div");
          wrapper.id = "debug-grip-extra-" + slot;
          wrapper.className = "debug-control debug-grip-extra";
          const label = document.createElement("label");
          label.textContent = extra.key + tr(" 夹力上限（N）");
          const heading = document.createElement("div"),
            pair = document.createElement("div"),
            numberWrap = document.createElement("div");
          heading.className = "debug-control-heading";
          pair.className = "debug-input-pair";
          numberWrap.className = "debug-number-wrap";
          const range = document.createElement("input"),
            number = document.createElement("input");
          range.type = "range";
          number.type = "number";
          range.id = "debug-grip-extra-" + slot + "-range";
          number.id = "debug-grip-extra-" + slot + "-number";
          label.htmlFor = range.id;
          range.setAttribute("aria-label", extra.key + tr(" 夹力上限"));
          number.setAttribute("aria-label", extra.key + tr(" 夹力上限数值"));
          heading.appendChild(label);
          numberWrap.appendChild(number);
          pair.appendChild(range);
          pair.appendChild(numberWrap);
          wrapper.appendChild(heading);
          wrapper.appendChild(pair);
          el("debug-grip-group").appendChild(wrapper);
        }
        wrapper.hidden = false;
        add(
          "weapon_grip_force_n",
          extra.key + tr(" 夹力上限"),
          el("debug-grip-extra-" + slot + "-range"),
          el("debug-grip-extra-" + slot + "-number"),
          slot,
        );
      }
    }
    for (const row of debugRows) {
      const slot = Number(row.dataset.debugSlot),
        config = slotConfig(slot);
      row.hidden = !config?.installed;
      if (row.hidden) continue;
      const key =
          config.mode === "toggle" ? "weapon_rpm" : "weapon_cycle_speed",
        label = config.label + (config.mode === "toggle" ? tr("转速") : tr("动作速度"));
      row.querySelector("[data-tuning-label]").textContent =
        config.key + " · " + label;
      row.querySelector("[data-tuning-unit]").textContent =
        debugModel.limits[key].unit;
      add(
        key,
        label,
        row.querySelector("[data-tuning-range]"),
        row.querySelector("[data-tuning-number]"),
        slot,
      );
    }
    fillDebugInputs();
  }
  function acceptDebugSnapshot(
    value,
    preserveDraft = false,
    lockStarted = performance.now(),
  ) {
    if (
      value.robot_id !== selectedID ||
      value.selection_revision !== selectionRevision ||
      value.selected !== true ||
      !Number.isSafeInteger(value.tuning_revision) ||
      !value.requested ||
      !value.defaults ||
      !value.limits
    )
      throw Error(tr("参数响应不属于当前机器人"));
    acceptEditLock(value, lockStarted);
    const draft = preserveDraft ? debugDraft : null;
    debugModel = value;
    debugDraft =
      draft ||
      restoreClientDraft("tuning", value) ||
      copyTuning(value.requested);
    if (!isWars) configureDebugFields();
    if (value.actual)
      debugActual = {
        robot_id: selectedID,
        selection_revision: selectionRevision,
        tuning_revision: value.actual.tuning_revision,
        tuning_id: value.actual.tuning_id,
        error: value.actual.tuning_error,
        values: value.actual.values,
        receivedAt: lockStarted,
      };
    debugNeedsRefresh = false;
    debugAwaitingNative = !(
      debugActual &&
      debugActual.robot_id === selectedID &&
      debugActual.selection_revision === selectionRevision &&
      debugActual.tuning_revision === debugModel.tuning_revision &&
      debugActual.tuning_id === debugModel.tuning_id &&
      sameTuning(debugActual.values, debugModel.requested)
    );
  }
  async function loadDebugTuning(preserveDraft = false) {
    if (!isPlay || selectionRevision === null || debugLoading || disposed)
      return;
    const lockStarted = performance.now();
    const epoch = selectionEpoch,
      robotID = selectedID,
      controller = new AbortController();
    debugLoading = controller;
    lastDebugRefresh = performance.now();
    renderDebug();
    const timeout = setTimeout(() => controller.abort(), 3000);
    try {
      const response = await apiFetch(
        "/api/tuning?robot=" + encodeURIComponent(robotID),
        { cache: "no-store", signal: controller.signal },
      );
      const value = await response.json();
      if (!response.ok) throw Error(value.error || "HTTP " + response.status);
      if (epoch !== selectionEpoch || disposed || controller.signal.aborted)
        return;
      acceptDebugSnapshot(value, preserveDraft, lockStarted);
      debugError = false;
      debugMessage = preserveDraft
        ? tr("已刷新保存版本，修改仍保留；请确认后应用")
        : tr("参数已载入，可编辑后应用");
    } catch (error) {
      if (
        epoch === selectionEpoch &&
        !disposed &&
        debugLoading === controller
      ) {
        debugError = true;
        debugMessage = tr("参数读取失败：") + error.message;
      }
    } finally {
      clearTimeout(timeout);
      if (debugLoading === controller) debugLoading = null;
      renderDebug();
    }
  }
  async function applyDebugTuning() {
    if (
      !canEditDebug() ||
      (sceneResetPending() && sceneContext?.reset_seq > 0) ||
      debugRequest ||
      debugLoading ||
      selectionInvalid ||
      !debugModel ||
      disposed
    )
      return;
    if (debugNeedsRefresh) {
      await loadDebugTuning(true);
      return;
    }
    let values;
    try {
      values = validateDebugDraft();
    } catch (error) {
      debugError = true;
      debugMessage = error.message;
      renderDebug();
      return;
    }
    const lockStarted = performance.now();
    const epoch = selectionEpoch,
      robotID = selectedID,
      id = crypto.randomUUID(),
      controller = new AbortController();
    const body = {
      robot_id: robotID,
      selection_revision: selectionRevision,
      expected_tuning_revision: debugModel.tuning_revision,
      tuning_id: id,
      sent_at: sourceNow(),
      values,
    };
    debugRequest = controller;
    debugError = false;
    showControls();
    const timeout = setTimeout(() => controller.abort(), 3000);
    try {
      const response = await apiFetch("/api/tuning", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(body),
        signal: controller.signal,
      });
      const result = await response.json();
      if (!response.ok) throw Error(result.error || "HTTP " + response.status);
      if (epoch !== selectionEpoch || disposed || controller.signal.aborted)
        return;
      if (result.tuning_id !== id || !sameTuning(result.requested, values))
        throw Error(tr("参数保存响应不匹配"));
      acceptDebugSnapshot(result, false, lockStarted);
      debugAwaitingNative = true;
      debugMessage = tr("参数已保存，等待 Unity 生效");
      debugError = false;
    } catch (error) {
      if (epoch !== selectionEpoch || disposed) return;
      if (controller.signal.aborted) {
        try {
          const checkStarted = performance.now();
          const check = await apiFetch(
            "/api/tuning?robot=" + encodeURIComponent(robotID),
            { cache: "no-store", signal: AbortSignal.timeout(3000) },
          );
          const value = await check.json();
          if (
            check.ok &&
            epoch === selectionEpoch &&
            !disposed &&
            value.tuning_id === id &&
            sameTuning(value.requested, values)
          ) {
            acceptDebugSnapshot(value, false, checkStarted);
            debugAwaitingNative = true;
            debugMessage = tr("参数已保存，等待 Unity 生效");
            debugError = false;
            return;
          }
        } catch (_) {}
      }
      debugError = true;
      debugNeedsRefresh = true;
      debugMessage = tr("参数保存失败：") + error.message + tr("。修改仍保留。");
    } finally {
      clearTimeout(timeout);
      if (debugRequest === controller) debugRequest = null;
      showControls();
    }
  }
  function bindDebugPanel() {
    if (isWars || !el("debug-panel")) return;
    el("debug-panel").hidden = false;
    el("debug-apply").addEventListener("click", applyDebugTuning);
    el("debug-target-reset")?.addEventListener("click", resetDebugTarget);
    el("debug-reset").addEventListener("click", () => {
      if (
        warsEntry ||
        !canEditDebug() ||
        !debugModel ||
        debugRequest ||
        debugLoading ||
        (sceneResetPending() && sceneContext?.reset_seq > 0)
      )
        return;
      debugDraft = copyTuning(debugModel.defaults);
      fillDebugInputs();
      debugError = false;
      debugMessage = tr("已填入默认值，点击应用参数保存");
      renderDebug();
    });
    renderDebug();
  }
  function updateDebugActual(robot, telemetryLive) {
    if (
      !telemetryLive ||
      !Number.isSafeInteger(robot.tuning_revision) ||
      !robot.applied_tuning
    ) {
      debugActual = null;
      renderDebug();
      return;
    }
    const values = robot.applied_tuning;
    if (!sameTuning(values, values)) {
      debugActual = null;
      renderDebug();
      return;
    }
    debugActual = {
      robot_id: robot.robot_id,
      selection_revision: robot.selection_revision,
      tuning_revision: robot.tuning_revision,
      tuning_id: robot.tuning_id,
      error: robot.tuning_error,
      values,
      receivedAt: performance.now(),
      durations: robot.weapon_effective_cycle_duration_s,
      progress: robot.weapon_progress_by_slot,
      measuredRPM: robot.weapon_measured_rpm,
      bodySpeed: robot.body_speed_m_s,
      grounded: robot.body_grounded,
    };
    if (debugModel)
      debugAwaitingNative = !(
        debugActual.tuning_revision === debugModel.tuning_revision &&
        debugActual.tuning_id === debugModel.tuning_id &&
        sameTuning(debugActual.values, debugModel.requested)
      );
    renderDebug();
  }

  let roundModel = null,
    roundRequest = null,
    roundLoading = null,
    roundReadback = null,
    roundNeedsRefresh = true,
    roundAwaitingNative = false,
    roundError = false,
    roundMessage = tr("正在确认模拟状态"),
    roundPendingID = null,
    lastRoundRefresh = -Infinity,
    lastRoundSnapshotStarted = -Infinity;
  function roundReadyForOperation() {
    const actual = roundModel?.applied;
    const exactRoster = (ids) =>
      Array.isArray(ids) &&
      ids.length === robots.length &&
      new Set(ids).size === robots.length &&
      robots.every((robot) => ids.includes(robot.id));
    return Boolean(
      roundModel &&
        !roundNeedsRefresh &&
        !roundModel.error &&
        actual &&
        actual.round_revision === roundModel.round_revision &&
        actual.round_id === roundModel.round_id &&
        robots.length > 0 &&
        actual.robot_count === robots.length &&
        exactRoster(actual.robot_ids) &&
        (!roundModel.physics_reset_required ||
          (actual.reset_version === 1 &&
            actual.physics_reset_complete === true &&
            exactRoster(actual.reset_robot_ids) &&
            actual.target_reset_complete === true)) &&
        Number.isFinite(actual.updated_at),
    );
  }
  function retireRoundScene() {
    stopDebugScene(tr("新局复位中，确认后将重新加入测试目标"));
    sceneActual = null;
    sceneRetryAt = performance.now();
    frame.available = false;
    frame.updatedAt = null;
    cancelFrameWork(true);
    actualBusy = [null, null, null, null];
    actualActive = [null, null, null, null];
    debugActual = null;
    for (const id of [
      "robot-position",
      "robot-heading",
      "drive-forward",
      "drive-turn",
      "motor-speed",
    ])
      write(id, "—");
    write("weapon-state", tr("等待本局遥测"));
    write("capture-fps", "— FPS");
    write("frame-state", tr("等待新局画面"));
    write("view-message", tr("新局复位中，等待新的实时画面"));
  }
  function roundTelemetryMatches(robot) {
    return Boolean(
      !roundRequest &&
        roundReadyForOperation() &&
        (!roundModel.physics_reset_required ||
          (robot.round_revision === roundModel.round_revision &&
            robot.round_id === roundModel.round_id)),
    );
  }
  function canStartRound() {
    if (isWars)
      return Boolean(
        warsActualMatches() &&
          warsActual.terminal &&
          !active &&
          !closingControl &&
          connected() &&
          pageFocused &&
          !document.hidden &&
          !disposed &&
          batteryModel &&
          !roundRequest &&
          !roundLoading &&
          roundReadyForOperation(),
      );
    return Boolean(
      operationPhase() === "idle" &&
        !serverEditLock?.locked &&
        connected() &&
        selectionConfirmed &&
        !selectionInvalid &&
        !runtimeError &&
        !document.hidden &&
        !disposed &&
        pageFocused &&
        batteryModel &&
        !batteryRequest &&
        !batteryLoading &&
        !batteryNeedsRefresh &&
        (!batteryAwaitingNative || roundModel?.error) &&
        !debugRequest &&
        !debugLoading &&
        !debugNeedsRefresh &&
        !debugAwaitingNative &&
        !sceneLoading &&
        !(sceneResetPending() && sceneContext?.reset_seq > 0) &&
        !(sceneContext && !sceneContext.accepted) &&
        !roundRequest &&
        !roundLoading &&
        !roundNeedsRefresh &&
        roundModel &&
        (roundReadyForOperation() || roundModel.error),
    );
  }
  function renderRound() {
    if (!isPlay || isWars) return;
    write("round-number", tr("模拟准备"));
    const pendingRound = Boolean(
      roundRequest || roundLoading || roundAwaitingNative || roundNeedsRefresh,
    );
    el("round-card").dataset.state =
      roundError || roundModel?.error
        ? "error"
        : pendingRound
          ? "pending"
          : "ready";
    el("round-start").disabled = Boolean(warsEntry) || !canStartRound();
    const status = roundRequest
      ? tr("正在提交新一局，请等待确认…")
      : roundModel?.error
        ? tr("本局开始失败：") + roundModel.error + tr("。退出操作后可重新开始新一局。")
        : roundError
          ? roundMessage
          : roundLoading || roundNeedsRefresh
            ? tr("正在确认当前场次…")
            : roundAwaitingNative
              ? roundModel?.physics_reset_required
                ? tr("等待全场位置、速度、武器与目标复位，以及 HP 和电量确认…")
                : tr("等待 ") + robots.length + tr(" 台机器人完成本局持久确认…")
              : roundMessage;
    if (el("round-state").textContent !== status) write("round-state", status);
  }
  function acceptRoundSnapshot(value, started) {
    if (
      !value ||
      value.robot_id !== selectedID ||
      value.selection_revision !== selectionRevision ||
      value.selected !== true ||
      !Number.isSafeInteger(value.round_revision) ||
      value.round_revision < 0 ||
      value.round_number !== value.round_revision + 1 ||
      typeof value.round_id !== "string" ||
      !value.round_id ||
      typeof value.error !== "string" ||
      !Number.isFinite(value.updated_at) ||
      ((value.physics_reset_required !== undefined ||
        value.reset_version !== undefined) &&
        (value.physics_reset_required !== true || value.reset_version !== 1))
    )
      throw Error(tr("场次响应不属于当前机器人或数据无效"));
    if (roundModel && value.round_revision < roundModel.round_revision)
      return false;
    if (roundModel && value.round_revision === roundModel.round_revision) {
      if (value.round_id !== roundModel.round_id)
        throw Error(tr("场次标识与当前版本不匹配"));
      if (started < lastRoundSnapshotStarted) return false;
    }
    const changed =
      roundModel && value.round_revision > roundModel.round_revision;
    if (changed) {
      if (active) stopControls(tr("其他页面已开始新一局，操作已退出；请重新启用"));
      retireRoundScene();
    }
    acceptEditLock(value, started);
    roundModel = value;
    lastRoundSnapshotStarted = Math.max(lastRoundSnapshotStarted, started);
    roundNeedsRefresh = false;
    roundAwaitingNative = !roundReadyForOperation();
    roundError = false;
    if (roundPendingID === value.round_id && !roundAwaitingNative) {
      roundPendingID = null;
      roundMessage = value.physics_reset_required
        ? tr("新一局复位已完成，请再次点击启用操作")
        : tr("新一局已就绪，请再次点击启用操作");
      stopReason = roundMessage;
    } else if (changed && roundPendingID !== value.round_id) {
      roundPendingID = null;
      roundMessage = tr("场次已更新；请确认状态后启用操作");
    } else if (!roundAwaitingNative && !roundPendingID)
      roundMessage = tr("本局状态已确认");
    return true;
  }
  async function loadRound() {
    if (
      !isPlay ||
      selectionRevision === null ||
      roundLoading ||
      roundRequest ||
      selectionInvalid ||
      disposed ||
      document.hidden
    )
      return;
    const epoch = selectionEpoch,
      robotID = selectedID,
      controller = new AbortController(),
      started = performance.now();
    roundLoading = controller;
    lastRoundRefresh = started;
    showControls();
    const timeout = setTimeout(() => controller.abort(), 3000);
    try {
      const response = await apiFetch(
        "/api/round?robot=" + encodeURIComponent(robotID),
        { cache: "no-store", signal: controller.signal },
      );
      const value = await response.json();
      if (!response.ok) throw Error(value.error || "HTTP " + response.status);
      if (epoch !== selectionEpoch || disposed || controller.signal.aborted)
        return;
      acceptRoundSnapshot(value, started);
    } catch (error) {
      if (
        roundLoading === controller &&
        epoch === selectionEpoch &&
        !disposed &&
        started >= lastRoundSnapshotStarted
      ) {
        roundNeedsRefresh = true;
        roundError = true;
        roundMessage = tr("场次读取失败：") + error.message;
      }
    } finally {
      clearTimeout(timeout);
      if (roundLoading === controller) roundLoading = null;
      showControls();
    }
  }
  async function startRound(onRequest) {
    if (warsEntry && typeof onRequest !== "function") return;
    if (!canStartRound()) return;
    window.DGActivity?.record?.("start", "round", { action: "start" });
    clearHeld();
    pending = null;
    armingWeapons = [null, null, null, null];
    awaitingWeapons = [0, 0, 0, 0];
    weaponNotice = "";
    command.forward = command.turn = 0;
    revision++;
    session++;
    retireRoundScene();
    const epoch = selectionEpoch,
      robotID = selectedID,
      id = crypto.randomUUID(),
      controller = new AbortController(),
      started = performance.now(),
      body = {
        robot_id: robotID,
        selection_revision: selectionRevision,
        expected_round_revision: roundModel.round_revision,
        expected_battery_revision: batteryModel.battery_revision,
        round_id: id,
        sent_at: sourceNow(),
      };
    if (typeof onRequest === "function") onRequest(body);
    roundPendingID = id;
    roundRequest = controller;
    roundError = false;
    stopReason = tr("新一局提交中，请等待确认");
    showControls();
    const timeout = setTimeout(() => controller.abort(), 3000);
    try {
      const response = await apiFetch("/api/round", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(body),
        signal: controller.signal,
      });
      const value = await response.json();
      if (!response.ok) throw Error(value.error || "HTTP " + response.status);
      if (epoch !== selectionEpoch || disposed || controller.signal.aborted)
        return;
      if (
        value.round_id !== id ||
        value.round_revision !== body.expected_round_revision + 1
      )
        throw Error(tr("新一局响应不匹配"));
      acceptRoundSnapshot(value, started);
      if (roundAwaitingNative)
        roundMessage = tr("新一局请求已保存，等待全场复位确认");
    } catch (error) {
      if (epoch !== selectionEpoch || disposed) return;
      if (controller.signal.aborted) {
        const readback = new AbortController(),
          checkStarted = performance.now(),
          readTimeout = setTimeout(() => readback.abort(), 3000);
        roundReadback = readback;
        try {
          const response = await apiFetch(
            "/api/round?robot=" + encodeURIComponent(robotID),
            { cache: "no-store", signal: readback.signal },
          );
          const value = await response.json();
          if (
            response.ok &&
            epoch === selectionEpoch &&
            !disposed &&
            !readback.signal.aborted &&
            value.round_id === id &&
            value.round_revision === body.expected_round_revision + 1
          ) {
            acceptRoundSnapshot(value, checkStarted);
            return;
          }
        } catch (_) {
          /* Read-only recovery never starts another round. */
        } finally {
          clearTimeout(readTimeout);
          if (roundReadback === readback) roundReadback = null;
        }
      }
      if (roundModel?.round_id === id && roundReadyForOperation()) return;
      roundNeedsRefresh = true;
      roundError = true;
      roundMessage =
        tr("新一局尚未确认：") + error.message + tr("。正在只读核对场次。");
    } finally {
      clearTimeout(timeout);
      if (roundRequest === controller) roundRequest = null;
      lastStatusRequest = -Infinity;
      showControls();
    }
  }

  const batteryFields = [
    { key: "voltage_v", id: "battery-voltage", label: tr("额定电压") },
    { key: "capacity_ah", id: "battery-capacity", label: tr("电池容量") },
    { key: "mass_kg", id: "battery-weight", label: tr("电池重量") },
  ];
  let batteryModel = null,
    batteryDraft = null,
    batteryActual = null,
    batteryRequest = null,
    batteryLoading = null,
    batteryReadback = null,
    batteryNeedsRefresh = true,
    batteryAwaitingNative = false,
    batteryMessage = tr("正在读取电池配置"),
    batteryError = false,
    lastBatteryRefresh = -Infinity;
  const copyBattery = (value) => ({
    voltage_v: value.voltage_v,
    capacity_ah: value.capacity_ah,
    mass_kg: value.mass_kg,
  });
  function sameBattery(a, b, tolerance = 0.000001) {
    return Boolean(
      a &&
        b &&
        batteryFields.every(
          ({ key }) =>
            Number.isFinite(a[key]) &&
            Number.isFinite(b[key]) &&
            Math.abs(a[key] - b[key]) < tolerance,
        ),
    );
  }
  function validBattery(value) {
    if (
      !value ||
      value.model !== "estimated_electrical_v1" ||
      value.simulated !== true ||
      !Number.isSafeInteger(value.config_revision) ||
      value.config_revision < 0 ||
      !Number.isSafeInteger(value.round_revision) ||
      value.round_revision < 0 ||
      typeof value.round_id !== "string" ||
      !value.round_id ||
      typeof value.battery_id !== "string" ||
      typeof value.error !== "string" ||
      !["powered", "can_start", "depleted"].every(
        (key) => typeof value[key] === "boolean",
      )
    )
      return false;
    const positive = [
        "voltage_v",
        "capacity_ah",
        "battery_mass_kg",
        "total_mass_kg",
        "capacity_wh",
      ],
      nonnegative = [
        "remaining_wh",
        "percent",
        "power_w",
        "idle_power_w",
        "drive_power_w",
        "startup_energy_wh",
      ];
    return (
      positive.every((key) => Number.isFinite(value[key]) && value[key] > 0) &&
      nonnegative.every(
        (key) => Number.isFinite(value[key]) && value[key] >= 0,
      ) &&
      value.remaining_wh <= value.capacity_wh + 0.0001 &&
      value.percent <= 100.0001 &&
      value.total_mass_kg >= value.battery_mass_kg &&
      Number.isFinite(value.estimated_seconds_remaining) &&
      value.estimated_seconds_remaining >= -1 &&
      Array.isArray(value.weapon_power_w) &&
      value.weapon_power_w.length === 4 &&
      value.weapon_power_w.every((n) => Number.isFinite(n) && n >= 0)
    );
  }
  function batteryConfigAppliedMatches() {
    const actual = batteryActual;
    return Boolean(
      actual &&
        batteryModel &&
        actual.robot_id === selectedID &&
        actual.selection_revision === selectionRevision &&
        performance.now() - actual.receivedAt <= 2000 &&
        actual.value.config_revision === batteryModel.battery_revision &&
        actual.value.battery_id === batteryModel.battery_id &&
        Math.abs(
          actual.value.capacity_wh -
            actual.value.voltage_v * actual.value.capacity_ah,
        ) <= 0.005 &&
        Math.abs(
          actual.value.total_mass_kg -
            (batteryModel.reference_total_mass_kg -
              batteryModel.reference_battery_mass_kg +
              actual.value.battery_mass_kg),
        ) <= 0.005 &&
        Math.abs(
          actual.value.startup_energy_wh - batteryModel.startup_energy_wh,
        ) <= 0.005 &&
        sameBattery(
          {
            voltage_v: actual.value.voltage_v,
            capacity_ah: actual.value.capacity_ah,
            mass_kg: actual.value.battery_mass_kg,
          },
          batteryModel.requested,
          0.005,
        ),
    );
  }
  function batteryAppliedMatches() {
    return (
      batteryConfigAppliedMatches() &&
      roundReadyForOperation() &&
      batteryActual.value.round_revision === roundModel.round_revision &&
      batteryActual.value.round_id === roundModel.round_id
    );
  }
  function batteryReadyForOperation() {
    if (isWars) {
      const battery = warsParticipant("blue")?.battery;
      return Boolean(
        battery &&
          !battery.error &&
          !battery.depleted &&
          (warsConfig.started ? battery.powered : battery.can_start),
      );
    }
    return (
      batteryAppliedMatches() &&
      !batteryActual.value.error &&
      !batteryActual.value.depleted &&
      batteryActual.value.can_start === true
    );
  }
  function batteryCanRun() {
    if (isWars) {
      const p = warsParticipant("blue");
      return Boolean(
        p &&
          warsActual.phase === "running" &&
          p.alive &&
          !p.hp.error &&
          p.powered &&
          p.battery.powered &&
          !p.battery.error &&
          !p.battery.depleted &&
          warsConnectionFresh(),
      );
    }
    return (
      batteryAppliedMatches() &&
      !batteryActual.value.error &&
      !batteryActual.value.depleted &&
      batteryActual.value.powered === true
    );
  }
  function validateBatteryDraft() {
    if (!batteryModel || !batteryDraft) throw Error(tr("电池配置尚未载入"));
    for (const field of batteryFields) {
      const n = batteryDraft[field.key],
        bounds = batteryModel.limits[field.key];
      if (
        field.invalid ||
        !Number.isFinite(n) ||
        n < bounds.min ||
        n > bounds.max
      )
        throw Error(
          field.label + tr("需为 ") + bounds.min + "–" + bounds.max + tr(" 之间的数值"),
        );
    }
    return copyBattery(batteryDraft);
  }
  function fillBatteryInputs() {
    for (const field of batteryFields) {
      field.invalid = false;
      const input = el(field.id),
        bounds = batteryModel.limits[field.key];
      input.min = String(bounds.min);
      input.max = String(bounds.max);
      input.step = "any";
      input.value = String(batteryDraft[field.key]);
    }
  }
  function renderBattery() {
    if (!isPlay || isWars) return;
    const actual = batteryAppliedMatches() ? batteryActual.value : null,
      busy = Boolean(batteryRequest || batteryLoading),
      ready =
        Boolean(batteryModel) &&
        canEditDebug() &&
        !batteryNeedsRefresh &&
        !debugRequest &&
        !debugLoading &&
        !debugAwaitingNative &&
        !(sceneResetPending() && sceneContext?.reset_seq > 0);
    let invalid = false;
    try {
      if (batteryModel) validateBatteryDraft();
    } catch (_) {
      invalid = true;
    }
    const dirty =
        Boolean(batteryModel) &&
        (!sameBattery(batteryDraft, batteryModel.requested) || invalid),
      state = !actual
        ? "unknown"
        : actual.error
          ? "error"
          : actual.depleted
            ? "empty"
            : actual.percent <= 15
              ? "low"
              : "ready";
    el("battery-card").dataset.state = state;
    const meter = el("battery-level");
    meter.value = actual ? actual.percent : 0;
    meter.setAttribute(
      "aria-valuetext",
      actual ? actual.percent.toFixed(1) + "%" : tr("等待电池确认"),
    );
    if (actual) meter.setAttribute("aria-valuenow", String(actual.percent));
    else meter.removeAttribute("aria-valuenow");
    write("battery-percent", actual ? actual.percent.toFixed(1) + "%" : "—");
    write(
      "battery-energy",
      actual
        ? actual.remaining_wh.toFixed(2) +
            " / " +
            actual.capacity_wh.toFixed(2) +
            " Wh"
        : "— Wh",
    );
    write("battery-power", actual ? actual.power_w.toFixed(1) + " W" : "— W");
    write(
      "battery-total-mass",
      actual ? actual.total_mass_kg.toFixed(2) + " kg" : "— kg",
    );
    write(
      "battery-mass",
      actual ? actual.battery_mass_kg.toFixed(2) + " kg" : "— kg",
    );
    const eta = actual?.estimated_seconds_remaining;
    write(
      "battery-runtime",
      Number.isFinite(eta) && eta >= 0
        ? Math.floor(eta / 60) + tr(" 分 ") + Math.floor(eta % 60) + tr(" 秒")
        : "—",
    );
    const stateText = !actual
      ? batteryActual && performance.now() - batteryActual.receivedAt > 2000
        ? tr("电池遥测已陈旧，等待刷新")
        : tr("等待电池状态与配置确认")
      : actual.error
        ? tr("电池状态异常：") + actual.error
        : actual.depleted
          ? tr("电量已耗尽，机器人保持停机")
          : !actual.can_start && !active
            ? tr("剩余能量不足启动，机器人保持停机")
            : actual.percent <= 15
              ? tr("电量较低")
              : tr("电池状态正常");
    if (el("battery-state").textContent !== stateText)
      write("battery-state", stateText);
    el("battery-fields").disabled = !ready || busy || Boolean(warsEntry);
    el("battery-install").disabled =
      !ready || busy || invalid || Boolean(warsEntry);
    write(
      "battery-dirty",
      !batteryModel
        ? tr("电池配置待载入")
        : dirty
          ? tr("电池参数尚未应用；调整参数不会增加剩余能量")
          : tr("电池参数已保存；调整参数不会增加剩余能量"),
    );
    el("battery-dirty").dataset.state = dirty ? "dirty" : "saved";
    write(
      "battery-applied",
      actual
        ? tr("已应用 ") +
            actual.voltage_v +
            " V · " +
            actual.capacity_ah +
            " Ah · " +
            actual.battery_mass_kg +
            tr(" kg（仿真配置）")
        : tr("等待电池参数生效确认"),
    );
    el("battery-config-state").dataset.state =
      batteryError || actual?.error
        ? "error"
        : busy || batteryAwaitingNative || !actual
          ? "pending"
          : "applied";
    write(
      "battery-config-state",
      busy
        ? tr("正在读取或应用电池参数…")
        : batteryError
          ? batteryMessage
          : batteryAwaitingNative
            ? tr("等待电池参数生效，暂不可接管")
            : actual?.error
              ? tr("电池状态异常：") + actual.error
              : batteryMessage,
    );
  }
  function acceptBatterySnapshot(value, preserveDraft, started) {
    if (
      value.robot_id !== selectedID ||
      value.selection_revision !== selectionRevision ||
      value.selected !== true ||
      !Number.isSafeInteger(value.battery_revision) ||
      value.battery_revision < 0 ||
      typeof value.battery_id !== "string" ||
      !value.requested ||
      !value.defaults ||
      !value.limits ||
      !Number.isFinite(value.reference_total_mass_kg) ||
      !Number.isFinite(value.reference_battery_mass_kg) ||
      value.reference_total_mass_kg < value.reference_battery_mass_kg ||
      !Number.isFinite(value.startup_energy_wh) ||
      value.startup_energy_wh < 0 ||
      (batteryModel && value.battery_revision < batteryModel.battery_revision)
    )
      throw Error(tr("电池响应不属于当前机器人或版本已过期"));
    for (const { key } of batteryFields) {
      const bounds = value.limits[key],
        n = value.requested[key];
      if (
        !bounds ||
        !Number.isFinite(bounds.min) ||
        !Number.isFinite(bounds.max) ||
        !Number.isFinite(n) ||
        n < bounds.min ||
        n > bounds.max
      )
        throw Error(tr("电池配置数据无效"));
    }
    acceptEditLock(value, started);
    const draft = preserveDraft ? batteryDraft : null;
    batteryModel = value;
    batteryDraft =
      draft ||
      restoreClientDraft("battery", value) ||
      copyBattery(value.requested);
    if (!isWars) fillBatteryInputs();
    batteryNeedsRefresh = false;
    batteryAwaitingNative = !batteryConfigAppliedMatches();
  }
  async function loadBattery(preserveDraft = false) {
    if (
      !isPlay ||
      selectionRevision === null ||
      batteryLoading ||
      batteryRequest ||
      selectionInvalid ||
      disposed ||
      document.hidden
    )
      return;
    const epoch = selectionEpoch,
      robotID = selectedID,
      controller = new AbortController(),
      started = performance.now();
    batteryLoading = controller;
    lastBatteryRefresh = started;
    renderBattery();
    const timeout = setTimeout(() => controller.abort(), 3000);
    try {
      const response = await apiFetch(
        "/api/battery?robot=" + encodeURIComponent(robotID),
        { cache: "no-store", signal: controller.signal },
      );
      const value = await response.json();
      if (!response.ok) throw Error(value.error || "HTTP " + response.status);
      if (epoch !== selectionEpoch || disposed || controller.signal.aborted)
        return;
      acceptBatterySnapshot(value, preserveDraft, started);
      batteryError = false;
      batteryMessage =
        preserveDraft && !sameBattery(batteryDraft, batteryModel.requested)
          ? tr("已刷新电池参数版本，未应用修改仍保留")
          : tr("电池配置已载入");
    } catch (error) {
      if (
        epoch === selectionEpoch &&
        !disposed &&
        batteryLoading === controller
      ) {
        batteryNeedsRefresh = true;
        batteryError = true;
        batteryMessage = tr("电池读取失败：") + error.message;
      }
    } finally {
      clearTimeout(timeout);
      if (batteryLoading === controller) batteryLoading = null;
      showControls();
    }
  }
  async function applyBatteryParameters() {
    if (
      !canEditDebug() ||
      !batteryModel ||
      batteryRequest ||
      batteryLoading ||
      debugRequest ||
      debugLoading ||
      debugAwaitingNative ||
      (sceneResetPending() && sceneContext?.reset_seq > 0)
    )
      return;
    if (batteryNeedsRefresh) {
      await loadBattery(true);
      return;
    }
    let values;
    try {
      values = validateBatteryDraft();
    } catch (error) {
      batteryError = true;
      batteryMessage = error.message;
      renderBattery();
      return;
    }
    const epoch = selectionEpoch,
      robotID = selectedID,
      id = crypto.randomUUID(),
      controller = new AbortController(),
      started = performance.now(),
      body = {
        robot_id: robotID,
        selection_revision: selectionRevision,
        expected_battery_revision: batteryModel.battery_revision,
        battery_id: id,
        sent_at: sourceNow(),
        values,
      };
    batteryRequest = controller;
    batteryError = false;
    showControls();
    const timeout = setTimeout(() => controller.abort(), 3000);
    try {
      const response = await apiFetch("/api/battery", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(body),
        signal: controller.signal,
      });
      const result = await response.json();
      if (!response.ok) throw Error(result.error || "HTTP " + response.status);
      if (epoch !== selectionEpoch || disposed || controller.signal.aborted)
        return;
      if (result.battery_id !== id || !sameBattery(result.requested, values))
        throw Error(tr("电池参数响应不匹配"));
      acceptBatterySnapshot(result, false, started);
      batteryMessage = tr("电池参数已保存，等待实际生效");
    } catch (error) {
      if (epoch !== selectionEpoch || disposed) return;
      if (controller.signal.aborted) {
        const readback = new AbortController(),
          checkStarted = performance.now(),
          readTimeout = setTimeout(() => readback.abort(), 3000);
        batteryReadback = readback;
        try {
          const check = await apiFetch(
            "/api/battery?robot=" + encodeURIComponent(robotID),
            { cache: "no-store", signal: readback.signal },
          );
          const value = await check.json();
          if (
            check.ok &&
            epoch === selectionEpoch &&
            !disposed &&
            !readback.signal.aborted &&
            value.battery_id === id &&
            sameBattery(value.requested, values)
          ) {
            acceptBatterySnapshot(value, false, checkStarted);
            batteryError = false;
            batteryMessage = tr("电池参数已保存，等待实际生效");
            return;
          }
        } catch (_) {
          /* Readback never resends a configuration transaction. */
        } finally {
          clearTimeout(readTimeout);
          if (batteryReadback === readback) batteryReadback = null;
        }
      }
      batteryNeedsRefresh = true;
      batteryError = true;
      batteryMessage =
        tr("电池参数应用未确认：") + error.message + tr("。修改仍保留。");
    } finally {
      clearTimeout(timeout);
      if (batteryRequest === controller) batteryRequest = null;
      showControls();
    }
  }
  function bindBattery() {
    if (isWars) return;
    for (const field of batteryFields) {
      el(field.id).dataset.activityParameter = field.key;
      el(field.id).oninput = () => {
        const input = el(field.id);
        if (
          warsEntry ||
          !canEditDebug() ||
          batteryRequest ||
          batteryLoading ||
          !batteryModel
        ) {
          if (batteryDraft) input.value = String(batteryDraft[field.key]);
          return;
        }
        const raw = String(input.value).trim(),
          value = Number(raw),
          bounds = batteryModel.limits[field.key];
        field.invalid =
          !raw ||
          !Number.isFinite(value) ||
          value < bounds.min ||
          value > bounds.max;
        batteryDraft[field.key] = value;
        batteryError = field.invalid;
        batteryMessage = field.invalid
          ? field.label +
            tr("需为 ") +
            bounds.min +
            "–" +
            bounds.max +
            tr(" 之间的数值")
          : tr("电池参数尚未应用；调整参数不会增加剩余能量");
        renderBattery();
      };
    }
    el("battery-install").addEventListener("click", applyBatteryParameters);
    renderBattery();
  }
  function updateBatteryActual(robot, telemetryLive, sampleStarted) {
    if (telemetryLive && validBattery(robot.battery)) {
      batteryActual = {
        robot_id: robot.robot_id,
        selection_revision: robot.selection_revision,
        receivedAt: sampleStarted,
        value: robot.battery,
      };
      if (
        batteryModel &&
        (robot.battery.config_revision !== batteryModel.battery_revision ||
          robot.battery.battery_id !== batteryModel.battery_id)
      )
        batteryNeedsRefresh = true;
      if (batteryConfigAppliedMatches()) batteryAwaitingNative = false;
    } else batteryActual = null;
    if (active && telemetryLive) {
      const actual = batteryAppliedMatches() ? batteryActual.value : null;
      if (!actual) stopControls(tr("电池状态尚未确认，操作已退出"));
      else if (actual.error)
        stopControls(tr("电池状态异常，操作已退出：") + actual.error);
      else if (actual.depleted)
        stopControls(tr("电池电量已耗尽，操作已退出并保持停机"));
    }
    renderBattery();
  }

  let sceneWanted = false,
    sceneFailed = false,
    sceneContext = null,
    sceneLoading = null,
    sceneRequest = null,
    scenePending = null;
  let sceneActual = null,
    sceneMessage = tr("测试场景未开启"),
    lastSceneSend = 0,
    sceneRetryAt = 0;
  function sceneActualMatches() {
    return Boolean(
      sceneActual &&
        sceneActual.robot_id === selectedID &&
        sceneActual.selection_revision === selectionRevision,
    );
  }
  function gripSceneActive(slot = gripSlots()[0]?.slot) {
    if (!isGripSlot(slot)) return false;
    if (isWars) return warsActualMatches();
    return sceneActualMatches() && sceneActual.enabled === true;
  }
  function gripSceneTransitioning(slot) {
    return isGripSlot(slot) && !sceneReadyForOperation();
  }
  function renderScene() {
    if (!isPlay || !el("debug-target-status")) return;
    if (isWars) return;
    const actual = sceneActualMatches() ? sceneActual : null;
    const matching =
      actual &&
      actual.enabled === true &&
      sceneContext &&
      actual.scene_id === sceneContext.scene_id;
    const ready =
      matching &&
      actual.target_robot_id === "pussycat" &&
      actual.target_passive === true &&
      Number.isFinite(actual.target_mass_kg) &&
      actual.target_mass_kg > 0;
    const contactKnown =
      ready &&
      typeof actual.is_gripped === "boolean" &&
      Number.isInteger(actual.grip_contact_count) &&
      actual.grip_contact_count >= 0;
    write(
      "debug-target-status",
      sceneFailed
        ? sceneMessage
        : sceneWanted
          ? ready
            ? tr("Pussycat 被动测试目标已就绪")
            : tr("正在等待测试目标…")
          : actual?.enabled
            ? tr("正在移除测试目标…")
            : sceneMessage,
    );
    el("debug-target-status").dataset.state = sceneFailed
      ? "error"
      : ready
        ? "ready"
        : "pending";
    write(
      "debug-target-mass",
      ready ? actual.target_mass_kg.toFixed(1) + tr(" kg（仿真默认）") : "—",
    );
    write(
      "debug-target-contact",
      !contactKnown
        ? tr("等待实际接触状态")
        : actual.is_gripped === true
          ? tr("已形成相向接触夹持")
          : actual.grip_contact_count > 0
            ? tr("接触中，尚未确认夹持")
            : tr("尚无夹持接触"),
    );
    write(
      "debug-target-force",
      ready && Number.isFinite(actual.grip_force_actual_n)
        ? actual.grip_force_actual_n.toFixed(1) + " N"
        : "—",
    );
    const resetPending =
      sceneContext &&
      sceneContext.reset_seq > (actual?.target_reset_seq_applied ?? -1);
    el("debug-target-reset").disabled =
      !canEditDebug() ||
      Boolean(debugRequest) ||
      Boolean(debugLoading) ||
      !sceneWanted ||
      !ready ||
      resetPending ||
      Boolean(sceneLoading) ||
      selectionInvalid ||
      disposed;
  }
  function expectedMaxHP(robotID) {
    const robot = robots.find((item) => item.id === robotID);
    if (!robot) return null;
    const value = robot.max_hp === undefined ? 1000 : robot.max_hp;
    return Number.isFinite(value) && value > 0 && value <= 25000 ? value : null;
  }
  function validTargetHealth(value, robotID) {
    const expected = expectedMaxHP(robotID);
    if (
      !value ||
      value.model !== "estimated_weapon_damage_v1" ||
      value.version !== 1 ||
      value.simulated !== true ||
      !Number.isSafeInteger(value.round_revision) ||
      typeof value.round_id !== "string" ||
      !Number.isFinite(value.hp) ||
      !Number.isFinite(value.max_hp) ||
      expected === null ||
      Math.abs(value.max_hp - expected) > 0.000001 ||
      value.hp < 0 ||
      value.hp > value.max_hp ||
      !Number.isFinite(value.percent) ||
      value.percent < 0 ||
      value.percent > 100 ||
      Math.abs(value.percent - (100 * value.hp) / value.max_hp) > 0.01 ||
      typeof value.destroyed !== "boolean" ||
      value.destroyed !== (value.hp === 0) ||
      typeof value.error !== "string" ||
      !Number.isSafeInteger(value.hit_seq) ||
      value.hit_seq < 0 ||
      !Number.isFinite(value.updated_at)
    )
      return false;
    const hit = value.last_hit,
      metrics = [
        "damage_hp",
        "contact_energy_j",
        "contact_force_n",
        "relative_tip_speed_m_s",
        "actual_rpm",
      ];
    if (
      !hit ||
      hit.hit_seq !== value.hit_seq ||
      !Number.isFinite(hit.updated_at) ||
      hit.updated_at < 0 ||
      hit.updated_at > value.updated_at + 0.25 ||
      !metrics.every((key) => Number.isFinite(hit[key]) && hit[key] >= 0)
    )
      return false;
    if (value.hit_seq === 0)
      return (
        hit.source_robot_id === "" &&
        hit.weapon_slot === -1 &&
        hit.weapon_kind === "none" &&
        hit.updated_at === 0 &&
        metrics.every((key) => hit[key] === 0)
      );
    const source = robots.find((robot) => robot.id === hit.source_robot_id),
      slot = source?.weapon_slots.find(
        (weapon) => weapon.slot === hit.weapon_slot,
      );
    return Boolean(
      hit.damage_hp > 0 &&
        hit.updated_at > 0 &&
        Number.isInteger(hit.weapon_slot) &&
        slot?.installed &&
        ((hit.weapon_kind === "spin" &&
          slot.damage_kind === "spin" &&
          slot.mode === "toggle" &&
          hit.contact_energy_j > 0 &&
          hit.relative_tip_speed_m_s > 0) ||
          (hit.weapon_kind === "swing" &&
            slot.damage_kind === "swing" &&
            hit.contact_energy_j > 0 &&
            hit.relative_tip_speed_m_s > 0) ||
          (hit.weapon_kind === "grip" &&
            slot.damage_kind === "grip" &&
            hit.contact_force_n > 0)),
    );
  }
  function renderTargetHealth() {
    if (!isPlay) return;
    if (isWars) return;
    const scene = sceneActualMatches() ? sceneActual : null,
      value = scene?.target_health,
      scoped =
        scene?.enabled === true &&
        sceneContext &&
        scene.scene_id === sceneContext.scene_id &&
        scene.round_revision === roundModel?.round_revision &&
        scene.round_id === roundModel?.round_id &&
        scene.target_robot_id === "pussycat" &&
        scene.target_passive === true &&
        roundReadyForOperation() &&
        value?.round_revision === roundModel.round_revision &&
        value?.round_id === roundModel.round_id,
      valid = scoped && validTargetHealth(value, "pussycat"),
      age = valid
        ? scene._serverTime -
          value.updated_at +
          (performance.now() - scene._sampleStarted) / 1000
        : Infinity,
      fresh = valid && age >= -0.25 && age <= 2,
      health = fresh && !value.error ? value : null,
      state = !valid
        ? "unknown"
        : !fresh
          ? "stale"
          : value.error
            ? "error"
            : value.destroyed
              ? "destroyed"
              : value.percent <= 25
                ? "low"
                : "ready",
      status = !valid
        ? tr("目标 HP 数据待确认")
        : !fresh
          ? tr("目标 HP 遥测已陈旧")
          : value.error
            ? tr("目标 HP 同步异常：") + value.error
            : value.destroyed
              ? tr("目标已击毁，物理残骸保留")
              : value.percent <= 25
                ? tr("目标 HP 较低")
                : tr("目标 HP 已同步");
    const format = (n) =>
      n > 0 && n < 0.1 ? "<0.1" : n.toFixed(1).replace(/\.0$/, "");
    el("target-hp-panel").dataset.state = state;
    write(
      "target-hp-value",
      health
        ? format(health.hp) + " / " + format(health.max_hp) + " HP"
        : "— / — HP",
    );
    const bar = el("target-hp-bar");
    bar.value = health ? health.percent : 0;
    bar.setAttribute(
      "aria-valuetext",
      health
        ? format(health.hp) + " / " + format(health.max_hp) + " HP"
        : status,
    );
    if (health) bar.setAttribute("aria-valuenow", String(health.percent));
    else bar.removeAttribute("aria-valuenow");
    if (el("target-hp-state").textContent !== status)
      write("target-hp-state", status);
    const sync = health ? tr("目标 HP 已同步") : status;
    if (el("debug-target-hp-state").textContent !== sync)
      write("debug-target-hp-state", sync);
    let last = tr("本局命中信息待确认");
    if (health?.hit_seq === 0) last = tr("本局尚无武器命中");
    else if (health) {
      const hit = health.last_hit,
        source = robots.find((robot) => robot.id === hit.source_robot_id),
        slot = source.weapon_slots.find(
          (weapon) => weapon.slot === hit.weapon_slot,
        ),
        performance =
          hit.weapon_kind === "spin"
            ? tr("实测转速 ") + format(hit.actual_rpm) + " RPM"
            : hit.weapon_kind === "swing"
              ? tr("接触能量估算 ") + format(hit.contact_energy_j) + " J"
              : tr("接触力估计 ") + format(hit.contact_force_n) + " N";
      last =
        tr("上次命中：") +
        source.name +
        " · " +
        slot.key +
        " " +
        slot.label +
        " · −" +
        format(hit.damage_hp) +
        " HP · " +
        performance;
    }
    if (el("target-hit-last").textContent !== last)
      write("target-hit-last", last);
  }
  function stopDebugScene(message = tr("测试场景已关闭，退出操作后将自动恢复")) {
    if (isWars) return;
    sceneWanted = false;
    scenePending = null;
    sceneLoading?.abort();
    sceneLoading = null;
    const context = sceneContext;
    sceneContext = null;
    const previous = sceneRequest;
    sceneRequest = null;
    previous?.controller.abort();
    if (context && serverOffset !== null) {
      const body = {
        robot_id: context.robot_id,
        selection_revision: context.selection_revision,
        round_revision: context.round_revision,
        round_id: context.round_id,
        expected_scene_revision: context.revision,
        scene_id: context.scene_id,
        seq: ++context.seq,
        enabled: false,
        target_reset_seq: context.reset_seq,
        sent_at: sourceNow(),
      };
      apiFetch("/api/debug-scene", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(body),
        keepalive: true,
      }).catch(() => {});
    }
    sceneMessage = message;
    sceneRetryAt = performance.now() + 1000;
    showControls();
  }
  async function startDebugScene() {
    if (isWars) return;
    if (
      !sceneWanted ||
      sceneContext ||
      sceneLoading ||
      sceneFailed ||
      !canPrepareScene() ||
      !selectionConfirmed ||
      selectionRevision === null ||
      selectionInvalid ||
      document.hidden ||
      disposed
    )
      return;
    const epoch = selectionEpoch,
      robotID = selectedID,
      selectedRevision = selectionRevision,
      roundRevision = roundModel.round_revision,
      roundID = roundModel.round_id,
      controller = new AbortController();
    sceneLoading = controller;
    renderScene();
    const timeout = setTimeout(() => controller.abort(), 3000);
    try {
      const response = await apiFetch(
        "/api/debug-scene?robot=" + encodeURIComponent(robotID),
        { cache: "no-store", signal: controller.signal },
      );
      const value = await response.json();
      if (!response.ok) throw Error(value.error || "HTTP " + response.status);
      if (
        !sceneWanted ||
        epoch !== selectionEpoch ||
        roundModel.round_revision !== roundRevision ||
        roundModel.round_id !== roundID ||
        disposed ||
        controller.signal.aborted
      )
        return;
      if (
        value.robot_id !== robotID ||
        value.selection_revision !== selectedRevision ||
        !value.selected ||
        !Number.isSafeInteger(value.scene_revision)
      )
        throw Error(tr("测试场景不属于当前选择"));
      sceneContext = {
        robot_id: robotID,
        selection_revision: selectedRevision,
        round_revision: roundRevision,
        round_id: roundID,
        scene_id: crypto.randomUUID(),
        revision: value.scene_revision + 1,
        opening_revision: value.scene_revision,
        seq: 0,
        reset_seq: 0,
        ack_reset: 0,
        reset_at: 0,
        accepted: false,
        epoch,
      };
      queueScene();
    } catch (error) {
      if (sceneWanted && epoch === selectionEpoch && !disposed) {
        sceneFailed = true;
        sceneMessage = tr("测试场景读取失败：") + error.message;
        sceneWanted = false;
      }
    } finally {
      clearTimeout(timeout);
      if (sceneLoading === controller) sceneLoading = null;
      showControls();
    }
  }
  function queueScene() {
    if (!sceneWanted || !sceneContext || document.hidden || disposed) return;
    scenePending = {
      context: sceneContext,
      reset_seq: sceneContext.reset_seq,
      reset_at: sceneContext.reset_at,
    };
    lastSceneSend = performance.now();
    flushScene();
  }
  async function flushScene() {
    if (sceneRequest || !scenePending || !sceneWanted) return;
    const value = scenePending;
    scenePending = null;
    const context = value.context;
    const body = {
      robot_id: context.robot_id,
      selection_revision: context.selection_revision,
      round_revision: context.round_revision,
      round_id: context.round_id,
      scene_id: context.scene_id,
      seq: ++context.seq,
      expected_scene_revision: context.accepted
        ? context.revision
        : context.opening_revision,
      enabled: true,
      target_reset_seq: value.reset_seq,
      sent_at:
        value.reset_seq > context.ack_reset ? value.reset_at : sourceNow(),
    };
    const task = {
      context,
      controller: new AbortController(),
      isReset: value.reset_seq > context.ack_reset,
    };
    sceneRequest = task;
    const timeout = setTimeout(() => task.controller.abort(), 1500);
    try {
      const response = await apiFetch("/api/debug-scene", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(body),
        signal: task.controller.signal,
      });
      const result = await response.json();
      if (
        !response.ok &&
        result.code === "control_active" &&
        task.isReset &&
        sceneContext === context
      ) {
        context.reset_seq = context.ack_reset;
        context.reset_at = 0;
        scenePending = null;
        serverEditLock = { locked: true, phase: "live" };
        lastStatusRequest = -Infinity;
        debugError = true;
        debugMessage = tr("请先退出操作，再重置测试目标");
        return;
      }
      if (!response.ok) throw Error(result.error || "HTTP " + response.status);
      if (
        !sceneWanted ||
        sceneContext !== context ||
        context.epoch !== selectionEpoch ||
        task.controller.signal.aborted ||
        disposed
      )
        return;
      if (
        result.robot_id !== context.robot_id ||
        result.selection_revision !== context.selection_revision ||
        result.scene_revision !== context.revision ||
        result.requested?.scene_id !== context.scene_id
      )
        throw Error(tr("测试场景确认不匹配"));
      context.accepted = true;
      context.ack_reset = Math.max(
        context.ack_reset,
        result.requested.target_reset_seq,
      );
    } catch (error) {
      if (
        sceneWanted &&
        sceneContext === context &&
        context.epoch === selectionEpoch &&
        !disposed
      ) {
        sceneFailed = true;
        stopDebugScene(
          tr("测试场景连接失败：") + error.message + tr("。退出操作后将自动恢复。"),
        );
      }
    } finally {
      clearTimeout(timeout);
      if (sceneRequest === task) sceneRequest = null;
      if (sceneWanted && scenePending) flushScene();
      showControls();
    }
  }
  function sceneNetworkTick() {
    if (isWars || warsEntry) return;
    if (
      document.hidden ||
      disposed ||
      !pageFocused ||
      selectionInvalid ||
      runtimeError
    )
      return;
    if (!sceneWanted || sceneFailed) {
      if (
        !canPrepareScene() ||
        !selectionConfirmed ||
        performance.now() < sceneRetryAt
      )
        return;
      sceneFailed = false;
      sceneWanted = true;
      sceneMessage = tr("正在恢复被动测试目标…");
    }
    if (!sceneContext) {
      if (canPrepareScene()) startDebugScene();
      return;
    }
    if (performance.now() - lastSceneSend >= 500) queueScene();
  }
  function resetDebugTarget() {
    const actual = sceneActualMatches() ? sceneActual : null;
    if (
      !canEditDebug() ||
      debugRequest ||
      debugLoading ||
      !sceneWanted ||
      !sceneContext ||
      !actual?.enabled ||
      actual.scene_id !== sceneContext.scene_id ||
      sceneContext.reset_seq > (actual.target_reset_seq_applied ?? -1)
    )
      return;
    sceneContext.reset_seq++;
    sceneContext.reset_at = sourceNow();
    queueScene();
    showControls();
  }
  function updateSceneActual(robot, telemetryLive, sampleStarted, serverTime) {
    sceneActual =
      telemetryLive &&
      robot.debug_scene &&
      typeof robot.debug_scene.enabled === "boolean"
        ? {
            ...robot.debug_scene,
            robot_id: robot.robot_id,
            selection_revision: robot.selection_revision,
            _sampleStarted: sampleStarted,
            _serverTime: serverTime,
          }
        : null;
    showControls();
  }

  function abortedFrame() {
    const error = new Error(tr("帧读取已取消"));
    error.name = "AbortError";
    return error;
  }
  function decodeImage(src) {
    return new Promise((resolve, reject) => {
      const loader = new Image();
      let done = false;
      const finish = (error) => {
        if (done) return;
        done = true;
        loader.onload = loader.onerror = null;
        if (frame.cancelDecode === cancel) frame.cancelDecode = null;
        if (error) {
          loader.removeAttribute("src");
          reject(error);
        } else
          resolve({ width: loader.naturalWidth, height: loader.naturalHeight });
      };
      const cancel = () => finish(abortedFrame());
      frame.cancelDecode = cancel;
      loader.onload = () =>
        Promise.resolve(loader.decode ? loader.decode() : undefined).then(
          () => finish(),
          finish,
        );
      loader.onerror = () => finish(Error(tr("图像解码失败")));
      loader.src = src;
    });
  }
  function nextPaint() {
    return new Promise((resolve, reject) => {
      const id = requestAnimationFrame(() => {
        frame.cancelPaint = null;
        resolve();
      });
      frame.cancelPaint = () => {
        cancelAnimationFrame(id);
        frame.cancelPaint = null;
        reject(abortedFrame());
      };
    });
  }
  function commitFrame(src, version, url, dimensions) {
    const previousURL = frame.url;
    const width = dimensions?.width,
      height = dimensions?.height;
    const validDimensions =
      Number.isFinite(width) &&
      Number.isFinite(height) &&
      width > 0 &&
      height > 0 &&
      Number.isFinite(width / height);
    if (validDimensions && width / height !== frame.aspectRatio) {
      frame.aspectRatio = width / height;
      view.style.setProperty("--stream-aspect", width + " / " + height);
    }
    image.src = src;
    image.hidden = false;
    frame.url = url;
    frame.loadingURL = null;
    frame.displayedSrc = src;
    view.classList.add("has-frame");
    if (previousURL && previousURL !== url) URL.revokeObjectURL(previousURL);
    if (version !== frame.version) {
      frame.version = version;
      frame.count++;
      frame.times.push(performance.now());
    }
    image.dataset.robotId = selectedID;
    image.dataset.selectionRevision = String(selectionRevision);
    image.dataset.roundRevision = String(roundModel.round_revision);
    image.dataset.roundId = roundModel.round_id;
    image.dataset.frameSequence = version;
    image.dataset.frameCount = String(frame.count);
    image.dataset.frameUpdatedAt = version;
    image.dataset.frameError = "";
    image.dataset.frameTransport = frame.streaming ? "stream" : frame.transport;
    showMetrics();
  }
  function showMetrics() {
    if (!isPlay) return;
    const now = performance.now();
    frame.times = frame.times.filter((time) => now - time <= 2000);
    const fps =
      frame.times.length > 1 && now > frame.times[0]
        ? ((frame.times.length - 1) * 1000) / (now - frame.times[0])
        : 0;
    write("frame-fps", fps.toFixed(1) + " FPS");
    lastMetrics = now;
  }
  function cancelFrameWork(clearDisplay = false, failed = false) {
    frame.epoch++;
    frame.controller?.abort();
    frame.cancelDecode?.();
    frame.cancelPaint?.();
    frame.reader?.cancel().catch(() => {});
    frame.reader = null;
    frame.controller = null;
    frame.streaming = false;
    frame.busy = false;
    frame.pending = null;
    frame.presenting = false;
    frame.next = 0;
    if (failed) frame.streamRetryAt = performance.now() + 30000;
    if (frame.loadingURL) URL.revokeObjectURL(frame.loadingURL);
    frame.loadingURL = null;
    if (clearDisplay) {
      if (frame.url) URL.revokeObjectURL(frame.url);
      frame.url = null;
      frame.displayedSrc = null;
      frame.version = null;
      frame.times = [];
      image.removeAttribute("src");
      image.hidden = true;
      view.classList.remove("has-frame");
    }
    showMetrics();
  }
  function createFrameParser(onFrame) {
    let buffer = new Uint8Array(0),
      length = null,
      version = "",
      type = "";
    const decoder = new TextDecoder("ascii");
    return (chunk) => {
      if (buffer.length + chunk.length > 4 * 1024 * 1024)
        throw Error(tr("帧流缓冲过大"));
      const joined = new Uint8Array(buffer.length + chunk.length);
      joined.set(buffer);
      joined.set(chunk, buffer.length);
      buffer = joined;
      while (true) {
        if (length === null) {
          let end = -1;
          for (let i = 0; i + 3 < buffer.length; i++) {
            if (
              buffer[i] === 13 &&
              buffer[i + 1] === 10 &&
              buffer[i + 2] === 13 &&
              buffer[i + 3] === 10
            ) {
              end = i;
              break;
            }
          }
          if (end < 0) {
            if (buffer.length > 16384) throw Error(tr("帧流头部无效"));
            return;
          }
          if (end > 16384) throw Error(tr("帧流头部过大"));
          const header = decoder.decode(buffer.subarray(0, end));
          if (!header.startsWith("--robot-frame\r\n"))
            throw Error(tr("帧流边界无效"));
          const size = /^Content-Length:\s*(\d+)\s*$/im.exec(header);
          const stamp = /^X-Frame-Updated-At:\s*([^\r\n]+)$/im.exec(header);
          const kind = /^Content-Type:\s*(image\/(?:jpeg|png))\s*$/im.exec(
            header,
          );
          length = size ? Number(size[1]) : 0;
          if (length < 1 || length > 2 * 1024 * 1024 || !stamp || !kind)
            throw Error(tr("帧流元数据无效"));
          version = stamp[1].trim();
          type = kind[1].toLowerCase();
          buffer = buffer.subarray(end + 4);
        }
        if (buffer.length < length + 2) return;
        if (buffer[length] !== 13 || buffer[length + 1] !== 10)
          throw Error(tr("帧流长度无效"));
        const bytes = buffer.slice(0, length);
        buffer = buffer.subarray(length + 2);
        length = null;
        onFrame({ bytes, version, type });
      }
    };
  }
  function wantsStream() {
    return (
      isPlay &&
      active &&
      selectionConfirmed &&
      typeof ReadableStream === "function" &&
      typeof TextDecoder === "function" &&
      performance.now() >= frame.streamRetryAt
    );
  }
  async function presentStreamFrames(epoch) {
    if (frame.presenting) return;
    frame.presenting = true;
    let url = null;
    try {
      while (
        frame.pending &&
        !document.hidden &&
        epoch === frame.epoch &&
        frame.streaming
      ) {
        const incoming = frame.pending;
        frame.pending = null;
        if (incoming.version === frame.version) continue;
        url = URL.createObjectURL(
          new Blob([incoming.bytes], { type: incoming.type }),
        );
        frame.loadingURL = url;
        frame.decodeStarted = performance.now();
        const dimensions = await decodeImage(url);
        await nextPaint();
        if (document.hidden || epoch !== frame.epoch || !frame.streaming)
          throw abortedFrame();
        commitFrame(url, incoming.version, url, dimensions);
        url = null;
      }
    } catch (error) {
      if (epoch === frame.epoch && frame.streaming) {
        image.dataset.frameError = error.message;
        frame.controller?.abort();
      }
    } finally {
      if (url) URL.revokeObjectURL(url);
      if (frame.loadingURL === url) frame.loadingURL = null;
      if (epoch === frame.epoch) frame.presenting = false;
    }
  }
  async function startFrameStream() {
    if (document.hidden || frame.busy || !frame.available) return;
    frame.streaming = frame.busy = true;
    const epoch = frame.epoch,
      controller = new AbortController();
    frame.controller = controller;
    frame.lastStreamFrame = performance.now();
    let receivedVersion = null;
    controller.signal.addEventListener(
      "abort",
      () => {
        if (epoch === frame.epoch) {
          frame.cancelDecode?.();
          frame.cancelPaint?.();
        }
      },
      { once: true },
    );
    const watchdog = setInterval(() => {
      if (
        performance.now() - frame.lastStreamFrame > 3000 ||
        (frame.presenting && performance.now() - frame.decodeStarted > 3000)
      )
        controller.abort();
    }, 250);
    try {
      const robotID = selectedID,
        selectedRevision = selectionRevision;
      const response = await apiFetch(
        "/stream/" +
          encodeURIComponent(robotID) +
          "?fps=30&selection_revision=" +
          selectedRevision,
        {
          cache: "no-store",
          signal: controller.signal,
        },
      );
      if (
        !response.ok ||
        !response.headers
          .get("Content-Type")
          ?.startsWith("multipart/x-mixed-replace") ||
        !response.body?.getReader ||
        response.headers.get("X-Robot-ID") !== robotID ||
        Number(response.headers.get("X-Selection-Revision")) !==
          selectedRevision
      )
        throw Error(tr("连续帧流不可用"));
      if (document.hidden || epoch !== frame.epoch || controller.signal.aborted)
        throw abortedFrame();
      const reader = response.body.getReader();
      frame.reader = reader;
      const push = createFrameParser((incoming) => {
        if (
          document.hidden ||
          epoch !== frame.epoch ||
          !frame.streaming ||
          incoming.version === receivedVersion
        )
          return;
        receivedVersion = incoming.version;
        frame.lastStreamFrame = performance.now();
        frame.pending = incoming;
        presentStreamFrames(epoch);
      });
      while (!controller.signal.aborted) {
        const { value, done } = await reader.read();
        if (done) throw Error(tr("连续帧流已结束"));
        if (document.hidden || epoch !== frame.epoch) throw abortedFrame();
        push(value);
      }
    } catch (error) {
      if (epoch === frame.epoch && !document.hidden)
        image.dataset.frameError = error.message;
    } finally {
      clearInterval(watchdog);
      if (epoch === frame.epoch) cancelFrameWork(false, true);
    }
  }
  async function fetchFrame() {
    if (document.hidden || !frame.available || frame.busy) return;
    frame.busy = true;
    const robotID = selectedID,
      selectedRevision = selectionRevision;
    const epoch = frame.epoch,
      started = performance.now(),
      controller = new AbortController();
    frame.controller = controller;
    const timeout = setTimeout(() => controller.abort(), 5000);
    controller.signal.addEventListener(
      "abort",
      () => {
        if (epoch === frame.epoch) {
          frame.cancelDecode?.();
          frame.cancelPaint?.();
        }
      },
      { once: true },
    );
    let failed = false,
      url = null;
    try {
      let src, version;
      if (
        frame.transport === "base64" &&
        performance.now() >= frame.jpegRetryAt
      )
        frame.transport = "jpeg";
      if (frame.transport === "jpeg") {
        try {
          const response = await apiFetch(
            "/frame/" +
              encodeURIComponent(robotID) +
              "?t=" +
              started +
              "&selection_revision=" +
              selectedRevision,
            {
              cache: "no-store",
              signal: controller.signal,
            },
          );
          if (!response.ok) throw Error("HTTP " + response.status);
          if (
            response.headers.get("X-Robot-ID") !== robotID ||
            Number(response.headers.get("X-Selection-Revision")) !==
              selectedRevision
          )
            throw Error("Frame selection mismatch");
          const blob = await response.blob();
          if (!blob.size || !blob.type.startsWith("image/"))
            throw Error(tr("未收到图像数据"));
          version =
            response.headers.get("X-Frame-Updated-At") ||
            String(frame.updatedAt ?? "");
          if (
            document.hidden ||
            epoch !== frame.epoch ||
            controller.signal.aborted
          )
            throw abortedFrame();
          if (version && version === frame.version) return;
          url = URL.createObjectURL(blob);
          frame.loadingURL = url;
          src = url;
        } catch (error) {
          if (
            document.hidden ||
            epoch !== frame.epoch ||
            controller.signal.aborted
          )
            throw error;
          frame.transport = "base64";
          frame.jpegRetryAt = performance.now() + 30000;
        }
      }
      if (frame.transport === "base64") {
        const response = await apiFetch(
          "/api/status?frames=1&robot=" + encodeURIComponent(robotID),
          {
            cache: "no-store",
            signal: controller.signal,
          },
        );
        if (!response.ok) throw Error("HTTP " + response.status);
        const fallback = await response.json();
        if (
          fallback.robot_id !== robotID ||
          fallback.selection?.revision !== selectedRevision ||
          fallback.selection?.robot_id !== robotID
        )
          throw Error("Frame selection mismatch");
        const value = fallback.streams?.[robotID];
        if (!value || !roundTelemetryMatches(value))
          throw Error("Frame round mismatch");
        if (
          value?.robot_id !== robotID ||
          value?.selection_revision !== selectedRevision
        )
          throw Error("Frame telemetry mismatch");
        src = value?.image_url;
        version = String(value?.updated_at ?? "");
        if (!src?.startsWith("data:image/")) throw Error(tr("尚无兼容图像数据"));
        if (version && version === frame.version) return;
      }
      if (document.hidden || epoch !== frame.epoch || controller.signal.aborted)
        throw abortedFrame();
      const dimensions = await decodeImage(src);
      await nextPaint();
      if (document.hidden || epoch !== frame.epoch || controller.signal.aborted)
        throw abortedFrame();
      commitFrame(src, version, url, dimensions);
      url = null;
    } catch (error) {
      if (!document.hidden && epoch === frame.epoch) {
        failed = true;
        if (frame.transport === "jpeg") {
          frame.transport = "base64";
          frame.jpegRetryAt = performance.now() + 30000;
        }
        image.dataset.frameError = error.message;
        if (!frame.displayedSrc)
          write("view-message", tr("画面读取失败，正在重试"));
      }
    } finally {
      clearTimeout(timeout);
      if (url) URL.revokeObjectURL(url);
      if (frame.loadingURL === url) frame.loadingURL = null;
      if (epoch === frame.epoch) {
        frame.busy = false;
        frame.controller = null;
        frame.next = Math.max(
          started + (active ? 1000 / 30 : 250),
          performance.now() + (failed ? 1000 : 0),
        );
      }
    }
  }
  async function refreshStatus() {
    if (
      !isPlay ||
      statusRequest ||
      document.hidden ||
      disposed ||
      selectionRevision === null
    )
      return;
    const epoch = selectionEpoch,
      robotID = selectedID,
      expectedRevision = selectionRevision,
      controller = new AbortController();
    statusRequest = controller;
    const started = performance.now();
    lastStatusRequest = started;
    const timeout = setTimeout(() => controller.abort(), 3000);
    try {
      const response = await apiFetch(
        "/api/status?robot=" + encodeURIComponent(robotID),
        { cache: "no-store", signal: controller.signal },
      );
      if (!response.ok) throw Error("HTTP " + response.status);
      const status = await response.json();
      if (
        controller.signal.aborted ||
        document.hidden ||
        disposed ||
        epoch !== selectionEpoch
      )
        return;
      if (
        status.robot_id !== robotID ||
        !status.streams?.[robotID] ||
        !status.control ||
        !Number.isFinite(status.server_time)
      )
        throw Error(tr("机器人状态数据不匹配"));
      const now = performance.now();
      // A delayed status cannot renew an expired powered ACK or shift the source clock.
      if (now - started > 2000) return;
      acceptEditLock(status, started);
      if (
        closingControl &&
        started >= closingControl.started &&
        status.debug_edit_lock?.locked === false &&
        ((status.control.session_id === closingControl.lease.session_id &&
          status.control.stopped === true) ||
          status.server_time >= closingControl.cutoff)
      )
        finishClosing(closingControl);
      serverOffset = status.server_time * 1000 - (started + now) / 2;
      lastContact = now;
      const rosterAck = status.round?.applied;
      if (
        Array.isArray(rosterAck?.robot_ids) &&
        (rosterAck.robot_ids.length !== robots.length ||
          robots.some((robot) => !rosterAck.robot_ids.includes(robot.id)))
      ) {
        refreshRobotCatalogue().catch(() =>
          write("health", tr("机器人列表更新中，正在重试")),
        );
      }
      el("health").dataset.state = "online";
      write("health", tr("服务已连接"));
      const current = status.selection;
      if (
        current?.robot_id !== robotID ||
        current?.revision !== expectedRevision
      ) {
        selectionInvalid = true;
        selectionConfirmed = false;
        stopDebugScene(tr("机器人选择已更改，测试场景已关闭"));
        stopControls(tr("其他页面已切换机器人，请返回选择页"));
        cancelFrameWork(true);
        debugRequest?.abort();
        debugLoading?.abort();
        batteryRequest?.abort();
        batteryLoading?.abort();
        batteryReadback?.abort();
        roundRequest?.abort();
        roundLoading?.abort();
        roundReadback?.abort();
        renderDebug();
        write("selection-status", tr("机器人选择已更改，请返回选择页重新进入。"));
        return;
      }
      const robot = status.streams[robotID];
      try {
        acceptRoundSnapshot(status.round, started);
      } catch (error) {
        roundNeedsRefresh = true;
        roundError = true;
        roundMessage = tr("场次状态待确认：") + error.message;
        if (active) stopControls(tr("场次状态尚未确认，操作已退出"));
      }
      const matchingSelection =
        robot.robot_id === robotID &&
        robot.selection_revision === expectedRevision;
      const matching = matchingSelection && roundTelemetryMatches(robot);
      runtimeError = matching
        ? (typeof robot.physics_error === "string"
            ? robot.physics_error.trim()
            : "") ||
          (robot.state === "error" ? robot.message || tr("物理运行异常") : "")
        : "";
      if (runtimeError) {
        if (sceneWanted || sceneContext || sceneLoading)
          stopDebugScene(tr("运行状态异常，测试场景已关闭：") + runtimeError);
        if (active) {
          stopControls(tr("运行状态异常，操作已退出"));
          write("control-result", tr("操作已停止：") + runtimeError);
        }
        el("health").dataset.state = "offline";
        write("health", tr("运行状态异常"));
      }
      const telemetryLive =
        matching &&
        !runtimeError &&
        robot.fresh === true &&
        robot.running === true &&
        robot.state === "running";
      selectionConfirmed = Boolean(
        matchingSelection &&
          !runtimeError &&
          robot.fresh === true &&
          robot.running === true &&
          robot.state === "running",
      );
      updateBatteryActual(robot, telemetryLive, started);
      updateSceneActual(robot, telemetryLive, started, status.server_time);
      updateDebugActual(robot, telemetryLive);
      const equipped = selectedRobot.weapon_slots.filter((s) => s.installed);
      const weaponKnown =
        telemetryLive &&
        equipped.every(
          (s) =>
            typeof robot.weapon_busy?.[s.slot] === "boolean" &&
            typeof robot.weapon_active?.[s.slot] === "boolean",
        );
      actualBusy = [0, 1, 2, 3].map((i) =>
        weaponKnown ? robot.weapon_busy[i] : null,
      );
      actualActive = [0, 1, 2, 3].map((i) =>
        weaponKnown ? robot.weapon_active[i] : null,
      );
      if (weaponKnown && Array.isArray(robot.weapon_seq))
        awaitingWeapons = awaitingWeapons.map((n, i) =>
          robot.weapon_seq[i] >= n ? 0 : n,
        );
      if (!active && Array.isArray(status.control.weapon_seq))
        command.weapon_seq = [...status.control.weapon_seq];
      const wasRuntimeReady = runtimeReady;
      runtimeReady = Boolean(
        active &&
          serverReady &&
          weaponKnown &&
          robot.session_id === activeLease?.session_id &&
          robot.command_fresh === true &&
          batteryCanRun(),
      );
      if (runtimeReady !== wasRuntimeReady) updateDrive();
      flushArmingWeapons();
      write(
        "selection-status",
        runtimeError
          ? tr("运行状态异常：") + runtimeError
          : telemetryLive
            ? selectedRobot.name + tr(" 模型已就绪")
            : tr("正在等待 ") + selectedRobot.name + tr(" 对应的实时画面…"),
      );
      if (!frame.available && matching && robot.available) frame.next = 0;
      frame.available = matching && Boolean(robot.available);
      frame.updatedAt = matching ? robot.updated_at : null;
      write(
        "capture-fps",
        telemetryLive && Number.isFinite(robot.capture_fps)
          ? robot.capture_fps.toFixed(1) + " FPS"
          : "— FPS",
      );
      write(
        "drive-forward",
        telemetryLive && Number.isFinite(robot.forward)
          ? robot.forward.toFixed(1)
          : "—",
      );
      write(
        "drive-turn",
        telemetryLive && Number.isFinite(robot.turn)
          ? robot.turn.toFixed(1)
          : "—",
      );
      write(
        "robot-position",
        telemetryLive &&
          Number.isFinite(robot.position_x) &&
          Number.isFinite(robot.position_z)
          ? "x " +
              robot.position_x.toFixed(2) +
              " / z " +
              robot.position_z.toFixed(2) +
              " m"
          : "—",
      );
      write(
        "robot-heading",
        telemetryLive && Number.isFinite(robot.heading_deg)
          ? robot.heading_deg.toFixed(1) + "°"
          : "—",
      );
      write(
        "weapon-state",
        !weaponKnown
          ? tr("等待遥测")
          : equipped
              .map(
                (s) =>
                  s.key +
                  " " +
                  s.label +
                  " · " +
                  (gripSceneActive(s.slot)
                    ? actualActive[s.slot]
                      ? sceneActual?.is_gripped
                        ? tr("已夹持")
                        : tr("闭合保持")
                      : tr("已松开")
                    : actualBusy[s.slot]
                      ? tr("动作中")
                      : s.mode === "toggle"
                        ? actualActive[s.slot]
                          ? tr("运行中")
                          : tr("关闭")
                        : tr("就绪")),
              )
              .join(" / "),
      );
      if (el("weapon-state"))
        el("weapon-state").dataset.state = !weaponKnown
          ? "unknown"
          : actualBusy.some((v) => v === true)
            ? "busy"
            : actualActive.some((v) => v === true)
              ? "active"
              : "ready";
      const motor = robot.motor_profile;
      write(
        "motor-speed",
        telemetryLive &&
          Number.isFinite(motor?.maximum_linear_speed_m_s) &&
          Number.isFinite(motor?.maximum_turn_speed_deg_s)
          ? Number(motor.maximum_linear_speed_m_s.toFixed(2)) +
              " m/s · " +
              Number(motor.maximum_turn_speed_deg_s.toFixed(2)) +
              "°/s"
          : "—",
      );
      write(
        "frame-state",
        runtimeError
          ? tr("运行状态异常")
          : !frame.available
            ? tr("等待匹配画面")
            : !robot.fresh
              ? tr("画面已过期")
              : !telemetryLive
                ? tr("等待运行遥测")
                : selectedRobot.name + tr(" 实时画面"),
      );
      write(
        "view-message",
        runtimeError
          ? tr("运行状态异常：") + runtimeError
          : !frame.available
            ? tr("等待 ") + selectedRobot.name + tr(" 对应的Unity 实时画面")
            : !robot.fresh
              ? tr("最近一次相机画面 · 超过 5 秒未更新")
              : robot.message || selectedRobot.name + tr(" Unity 实时画面"),
      );
      if (!frame.available && frame.busy) cancelFrameWork();
      showControls();
    } catch (error) {
      if (
        controller.signal.aborted &&
        (statusRequest !== controller || document.hidden || disposed)
      )
        return;
      if (epoch !== selectionEpoch) return;
      if (!connected()) {
        connectionLost(tr("服务暂不可达，操作已退出"));
        write("health", tr("服务暂不可达 · 正在重试"));
      } else write("health", tr("连接波动 · 正在重试"));
    } finally {
      clearTimeout(timeout);
      if (statusRequest === controller) statusRequest = null;
    }
  }
  function networkTick() {
    if (
      !isPlay ||
      window.DGFactoryReset?.blocked ||
      clientReloading ||
      !selectedRobot ||
      selectionRevision === null ||
      selectionInvalid ||
      document.hidden ||
      disposed
    )
      return;
    const now = performance.now();
    warsNetworkTick(now);
    if (
      !active &&
      !closingControl &&
      !roundRequest &&
      !roundLoading &&
      (roundNeedsRefresh || !roundModel) &&
      now - lastRoundRefresh >= 1000
    )
      loadRound();
    if (
      !active &&
      !closingControl &&
      !batteryRequest &&
      !batteryLoading &&
      (batteryNeedsRefresh || batteryAwaitingNative || !batteryModel) &&
      now - lastBatteryRefresh >= 1000
    )
      loadBattery(true);
    if (
      !active &&
      !closingControl &&
      debugNeedsRefresh &&
      !debugRequest &&
      !debugLoading &&
      now - lastDebugRefresh >= 1000
    )
      loadDebugTuning(true);
    if (active && !connected())
      connectionLost(tr("20 秒未收到服务响应，操作已退出"));
    if (runtimeReady && !batteryCanRun()) {
      runtimeReady = false;
      updateDrive();
    }
    sceneNetworkTick();
    flushArmingWeapons();
    if (active && serverReady && now - lastHeartbeat >= 100) queueCommand();
    if (!statusRequest && now - lastStatusRequest >= (active ? 250 : 500))
      refreshStatus();
    const stream = wantsStream();
    if (frame.streaming && !stream) cancelFrameWork();
    if (frame.available && !frame.busy && now >= frame.next) {
      if (stream) startFrameStream();
      else fetchFrame();
    }
    if (now - lastMetrics >= 250) {
      showMetrics();
      showControls();
    }
  }
  window.addEventListener("blur", () => {
    pageFocused = false;
    if (isPlay) {
      if (isWars) pauseWars(tr("窗口已失焦，双方暂停；返回后自动继续"));
      stopDebugScene(tr("窗口已失焦，测试场景已关闭"));
      stopControls(tr("窗口已失焦，请松开武器键后重新启用"));
    }
  });
  document.addEventListener("visibilitychange", () => {
    if (document.hidden && isPlay) {
      pageFocused = false;
      if (isWars) pauseWars(tr("页面在后台，双方暂停；返回后自动继续"));
      stopDebugScene(tr("页面已切到后台，测试场景已关闭"));
      stopControls(tr("页面已切到后台，请松开武器键后重新启用"));
      statusRequest?.abort();
      cancelFrameWork(true);
    } else if (!document.hidden) {
      pageFocused =
        typeof document.hasFocus === "function" ? document.hasFocus() : true;
      lastStatusRequest = -Infinity;
      networkTick();
    }
  });
  window.addEventListener("focus", () => {
    pageFocused = true;
    lastStatusRequest = -Infinity;
    networkTick();
  });
  window.addEventListener("pagehide", () => {
    persistClientDrafts();
    cancelGlobalStateReads();
    globalRefreshRequest = null;
    disposed = true;
    selectionEpoch++;
    selectionRequest?.abort();
    debugRequest?.abort();
    debugLoading?.abort();
    batteryRequest?.abort();
    batteryLoading?.abort();
    batteryReadback?.abort();
    roundRequest?.abort();
    roundLoading?.abort();
    roundReadback?.abort();
    if (isPlay) {
      if (isWars) pauseWars(tr("页面已离开，双方暂停"));
      stopDebugScene(tr("页面已离开，测试场景已关闭"));
      stopControls(tr("页面已离开，操作已退出"));
      statusRequest?.abort();
      cancelFrameWork(true);
    }
  });
  window.addEventListener("pageshow", (event) => {
    if (window.DGFactoryReset?.blocked) return;
    disposed = false;
    if (event.persisted) clientReloading = false;
    if (event.persisted && isPlay) {
      if (isWars) {
        warsReadAt = -Infinity;
        warsOwned = null;
        warsFenced = false;
        pageFocused =
          typeof document.hasFocus === "function" ? document.hasFocus() : true;
      } else {
        pageRestoring = true;
        selectionInvalid = true;
        selectionConfirmed = false;
        write("selection-status", tr("请返回选择页，重新载入模型。"));
      }
      showControls();
    }
    lastStatusRequest = -Infinity;
    networkTick();
  });
  window.DGClientSync?.register("robot-state", {
    refresh: refreshGlobalState,
    canReload: canReloadClient,
    persistDrafts: persistClientDrafts,
    beforeReload: prepareClientReload,
  });
  window.DGFactoryReset?.register("robot-state", () => {
    disposed = true; clientReloading = true; selectionEpoch++;
    selectionInvalid = true; selectionConfirmed = false;
    for (const controller of [selectionRequest, debugRequest, debugLoading, batteryRequest, batteryLoading, batteryReadback,
      roundRequest, roundLoading, roundReadback, visibilityRequest, warsRequest, warsLeaseRequest, warsReadRequest, sceneLoading]) controller?.abort();
    sceneRequest?.controller.abort();
    stopDebugScene(tr("应用正在恢复初始状态，测试场景已退出"));
    stopControls(tr("应用正在恢复初始状态，旧页面操作已关闭"));
    closingControl = null; warsOwned = null;
    cancelGlobalStateReads(); cancelFrameWork(true);
    write("selection-status", tr("正在恢复初始状态，当前对局与键盘操作已结束，请等待确认。"));
  });
  window.DGActivity?.context?.(() => ({
    robot_id: selectedID,
    selection_revision: selectionRevision,
    round_id: roundModel?.round_id,
    round_revision: roundModel?.round_revision,
    match_id: isWars ? warsConfig?.match_id : undefined,
    algorithm: isWars ? warsConfig?.algorithm : undefined,
  }));
  el("health").dataset.state = "connecting";
  if (!isPlay) {
    for (const fieldset of document.querySelectorAll("fieldset.robot-selector"))
      fieldset.disabled = true;
    for (const link of document.querySelectorAll("[data-robot-link]")) {
      if (!operationPages.has(link.dataset.robotLink)) continue;
      link.removeAttribute("href");
      link.setAttribute("aria-disabled", "true");
    }
  }
  initialize();
  setInterval(networkTick, 16);
})();
