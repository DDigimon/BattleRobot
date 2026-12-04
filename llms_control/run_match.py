"""Run the selected custom robots against Unity HFSM."""

import argparse
import asyncio
from collections import deque
from contextlib import nullcontext
from datetime import datetime, timezone
import json
import math
import os
from pathlib import Path
import statistics
import sys
import time
import uuid

from isolated import (DEFAULT_PLAYER, LEGACY_PLAYER, experiment_results_root, resolve_arena_settings,
                      validate_weapon_damage_scale)
from judging import apply_timeout_adjudication
from providers import (
    CodexReasoningProvider, GeminiCliReasoningProvider, LunaProvider,
    ProviderError, ResponsesReasoningProvider,
)
from steering import STEERING_VERSION, TARGET_ACTIONS, calibrated_axes, heading_delta, relative_target
from unity_wars import SLOTS, UnityError, UnityTransportError, UnityWars, confirm_weapon_damage_scale


HERE = Path(__file__).resolve().parent
OPPONENTS = ("chaos2", "razer", "minotaur")
FACTORY_OPPONENTS = (
    "chaos2", "behemoth", "huge", "hypno_disc", "minotaur",
    "pussycat", "razer", "sawblaze", "shatter", "tombstone",
)
ROSTER = json.loads((HERE / "entrants.json").read_text())
CONTROL_PERIOD = 0.10
PRESENCE_PERIOD = 0.40
SAMPLE_PERIOD = 0.10
RAW_HEADING_DRIFT_DEG = 25.0
RAW_BEARING_DRIFT_DEG = 35.0


def write_json(path, value):
    temp = path.with_suffix(".tmp")
    temp.write_text(json.dumps(value, ensure_ascii=False, indent=2, allow_nan=False) + "\n")
    temp.replace(path)


def make_reasoner(entry, args):
    model = entry["model"]
    if entry["provider"] == "codex" and not args.sol_responses:
        return CodexReasoningProvider(model=model, executable=args.codex,
                                      cwd=HERE, timeout=args.reasoning_timeout)
    if entry["provider"] == "gemini":
        return GeminiCliReasoningProvider(
            model=model, executable=args.gemini, cwd=HERE, timeout=args.reasoning_timeout,
            base_url=args.gemini_url, api_key=os.environ.get("GEMINI_API_KEY"),
        )
    return ResponsesReasoningProvider(
        base_url=args.proxy_url, model=model, api_key=os.environ.get("COPILOT_PROXY_API_KEY"),
        timeout=args.reasoning_timeout,
    )


def game_view(actual):
    result = {}
    for side, row in actual["participants"].items():
        result[side] = {
            "robot_id": row["robot_id"], "position": row["position"], "heading_deg": row["heading_deg"],
            "hp": row["hp"]["hp"], "max_hp": row["hp"]["max_hp"],
            "remaining_wh": row["battery"]["remaining_wh"], "capacity_wh": row["battery"]["capacity_wh"],
            "powered": row["powered"],
        }
    return result


def native_fault(actual):
    if actual["phase"] == "error" or actual.get("error"):
        return actual.get("error") or "Unity reported a WARS error"
    for side, row in actual["participants"].items():
        reason = row["hp"].get("error") or row["battery"].get("error")
        if reason:
            return f"{side}: {reason}"
    return ""


def result_for(entry, opponent, actual, fault):
    terminal = bool(actual and actual["terminal"])
    reason = actual["end_reason"] if terminal else ""
    if fault:
        status = "technical_interruption"
    elif reason == "time_limit":
        status = "pending_judging"
    elif terminal:
        status = "finished"
    else:
        status = "technical_interruption"
    return apply_timeout_adjudication({
        "blue_model": entry["model"], "blue_robot_id": entry["robot_id"], "opponent": opponent,
        "match_id": actual["match_id"] if actual else None, "round_id": actual["round_id"] if actual else None,
        "status": status, "terminal": terminal, "end_reason": reason, "fault": fault,
        "winner_side": actual["winner_side"] if status == "finished" else "",
        "native": actual, "steering_calibration": STEERING_VERSION,
        "weapon_damage_scale": actual.get("weapon_damage_scale", 1.0) if actual else None,
    })


class Bout:
    def __init__(self, unity, reasoner, luna, entry, opponent, out, args, video_output=None, *, side="blue"):
        self.unity, self.reasoner, self.luna = unity, reasoner, luna
        self.entry, self.opponent, self.out, self.args = entry, opponent, out, args
        self.side = side
        self.opposing_side = {"blue": "red", "red": "blue"}[side]
        self.latest = None
        self.recent = deque(maxlen=60)
        self.tactic = None
        self.action = None
        self.action_deadline = 0.0
        self.pending_weapon = None
        self.applied_actions = set()
        self.latencies = []
        self.decision_count = 0
        self.last_frame = 0.0
        self.fault = ""
        self.video_output = video_output
        self.control_epoch = 0
        self.control_ready = False
        self.lease_ready = True
        self.out.mkdir(parents=True, exist_ok=True)
        (out / "frames").mkdir()

    def log(self, name, **record):
        with (self.out / (name + ".jsonl")).open("a", encoding="utf-8") as output:
            output.write(json.dumps({"logged_at": time.time(), **record}, ensure_ascii=False, allow_nan=False) + "\n")

    async def revise_tactics(self, trigger):
        history = list(self.recent)
        context = {
            "blue_design": self.entry, "red_robot_id": self.opponent, "red_control": "Unity HFSM",
            "current_tactics": self.tactic, "trigger": trigger, "recent_observations": history[::5],
            "current_observation": history[-1] if history else None,
            "active_limit_seconds": self.latest["active_limit_seconds"],
            "weapon_damage_scale": self.latest.get("weapon_damage_scale", 1.0),
        }
        self.log("tactics", event="requested", context=context)
        proposed = await self.reasoner.update_tactics(context)
        self.tactic = {"tactic_version": (self.tactic["tactic_version"] if self.tactic else 0) + 1, **proposed}
        self.log("tactics", event="accepted", tactics=self.tactic)

    def reset_control_session(self):
        self.control_epoch += 1
        self.control_ready = False
        self.action = None
        self.pending_weapon = None
        self.unity.reset_controls()

    async def heartbeat(self):
        failed_at = None

        async def keep_alive():
            nonlocal failed_at
            try:
                await self.unity.presence("heartbeat" if self.lease_ready else "connect")
            except UnityTransportError as error:
                if self.lease_ready:
                    self.lease_ready = False
                    self.reset_control_session()
                if failed_at is None:
                    failed_at = time.monotonic()
                if time.monotonic() - failed_at >= 8:
                    raise
                self.log("controls", event="lease_reconnecting", error=str(error))
            else:
                self.lease_ready = True
                failed_at = None

        await self.periodic(PRESENCE_PERIOD, keep_alive)

    async def periodic(self, period, fn):
        deadline = time.monotonic()
        while True:
            await fn()
            deadline += period
            delay = deadline - time.monotonic()
            if delay < 0:
                deadline = time.monotonic()
            await asyncio.sleep(max(0, delay))

    async def pump_control(self):
        failed_at = None

        async def send():
            nonlocal failed_at
            if not self.lease_ready:
                return
            epoch = self.control_epoch
            try:
                await send_packet()
            except UnityError as error:
                recoverable = isinstance(error, UnityTransportError) or any(
                    detail in str(error) for detail in ("Expired", "current connected battle owner",
                                                       "Stale or closed control session")
                )
                if not recoverable:
                    raise
                if epoch == self.control_epoch:
                    self.reset_control_session()
                if failed_at is None:
                    failed_at = time.monotonic()
                if time.monotonic() - failed_at >= 8:
                    raise
                self.log("controls", event="control_reconnecting", error=str(error))
            else:
                failed_at = None

        async def send_packet():
            epoch = self.control_epoch
            current = self.action
            snapshot = self.latest
            running = (snapshot and snapshot["phase"] == "running"
                       and -0.25 <= self.unity.sent_at() - snapshot["updated_at"] <= self.args.frame_age)
            if not (self.control_ready and running and current and time.monotonic() < self.action_deadline):
                current = None
            target = relative_target(snapshot["participants"], self.side) if current else None
            forward, turn = calibrated_axes(current, target) if current else (0.0, 0.0)
            event = self.pending_weapon
            self.pending_weapon = None
            if current is not None and event == current.get("weapon") and event:
                self.unity.weapon_seq[SLOTS.index(event)] += 1
            packet, receipt = await self.unity.controls(forward, turn)
            if current and receipt.get("command_fresh"):
                self.applied_actions.add(current["observation_id"])
            self.log("controls", observation_id=current["observation_id"] if current else None,
                     packet=packet, accepted=receipt.get("command_fresh"), receipt_seq=receipt.get("seq"),
                     weapon_edge=event if current else None,
                     target_steering=target if current and current["action"] in TARGET_ACTIONS else None)
            if not self.control_ready and epoch == self.control_epoch:
                status = await self.unity.status()
                if (epoch == self.control_epoch and status.get("session_id") == self.unity.control_session
                        and status.get("command_fresh")):
                    self.control_ready = True

        await self.periodic(CONTROL_PERIOD, send)

    async def sample(self):
        async def get():
            try:
                actual = await self.unity.actual()
            except UnityTransportError as error:
                self.log("controls", event="trajectory_read_interrupted", error=str(error))
                return
            if actual is None or self.latest and actual["updated_at"] <= self.latest["updated_at"]:
                return
            self.record_actual(actual)
            fault = native_fault(actual)
            if fault and not actual["terminal"]:
                raise UnityError(fault)

        await self.periodic(SAMPLE_PERIOD, get)

    def record_actual(self, actual):
        self.latest = actual
        row = dict(
            match_id=actual["match_id"], round_id=actual["round_id"], observed_at=actual["updated_at"],
            active_seconds=actual["active_seconds"], phase=actual["phase"], participants=game_view(actual),
        )
        self.recent.append(row)
        self.log("trajectory", **row)

    async def evolve_tactics(self):
        prior = None
        next_due = time.monotonic() + self.args.tactic_period
        while True:
            await asyncio.sleep(0.5)
            if not self.recent or self.recent[-1]["phase"] != "running":
                continue
            blue = self.recent[-1]["participants"]["blue"]
            hp_fraction = blue["hp"] / max(blue["max_hp"], 1)
            if prior is None:
                prior = hp_fraction
            due = time.monotonic() >= next_due
            hit = prior - hp_fraction >= 0.15
            if not (due or hit):
                continue
            try:
                await self.revise_tactics("blue lost at least 15% of maximum HP" if hit else "periodic review")
            except ProviderError as error:
                self.log("tactics", event="provider_error", error=str(error))
            next_due = time.monotonic() + self.args.tactic_period
            prior = hp_fraction

    async def decide(self, weapon_slots):
        failures = 0
        while True:
            began = time.monotonic()
            try:
                await self.decide_once(weapon_slots)
                failures = 0
            except (ProviderError, UnityError) as error:
                failures += 1
                self.log("decisions", event="error", error=str(error))
                if failures >= 8:
                    raise UnityError(f"Eight consecutive Luna/observation failures: {error}") from error
            await asyncio.sleep(max(0.05, self.args.decision_period - (time.monotonic() - began)))

    async def decide_once(self, weapon_slots):
        before = self.latest
        if not self.control_ready or not before or before["phase"] != "running":
            return
        epoch = self.control_epoch
        (image, captured), telemetry = await asyncio.gather(self.unity.frame(), self.unity.status())
        after = await self.unity.actual()
        if not after or after["phase"] != "running":
            return
        if (captured <= self.last_frame or captured < self.started_at
                or not -0.25 <= self.unity.sent_at() - captured <= self.args.frame_age
                or abs(after["updated_at"] - captured) > self.args.frame_age
                or telemetry.get("round_id") != after["round_id"]
                or not telemetry.get("telemetry_fresh")):
            raise UnityError("Missing fresh, round-matched camera or weapon telemetry")
        self.last_frame = captured
        self.decision_count += 1
        identity = f"obs-{self.decision_count:04d}"
        frame_path = self.out / "frames" / f"{identity}.jpg"
        frame_path.write_bytes(image)
        arena = telemetry.get("arena") or {}
        participants = game_view(after)
        obs = {
            "observation_id": identity, "match_id": after["match_id"], "round_id": after["round_id"],
            "captured_at": captured, "telemetry_at": after["updated_at"],
            "active_seconds": after["active_seconds"], "active_limit_seconds": after["active_limit_seconds"],
            "weapon_damage_scale": after.get("weapon_damage_scale", 1.0),
            "controlled_side": self.side, "camera_side": self.side,
            "participants": participants, "target": relative_target(participants, self.side), "weapons": weapon_slots,
            "weapon_busy": telemetry.get("weapon_busy"), "weapon_active": telemetry.get("weapon_active"),
            "weapon_rpm": telemetry.get("weapon_measured_rpm"),
            "arena": {key: arena[key] for key in ("bounds_center", "bounds_size", "fence_height_m") if key in arena},
            "recent_positions": [
                {side: row["participants"][side]["position"] for side in ("blue", "red")}
                for row in list(self.recent)[-11:-1:5]
            ],
        }
        self.log("decisions", event="requested", observation=obs, frame=str(frame_path.relative_to(self.out)),
                 tactic_version=self.tactic["tactic_version"],
                 native_weapons={k: telemetry.get(k) for k in ("weapon_event_consumed",
                     "weapon_cycle_count_by_slot", "weapon_settling")})
        tactic = self.tactic
        start = time.monotonic()
        proposed = await self.luna.decide(obs, tactic, image)
        latency = time.monotonic() - start
        self.latencies.append(latency)
        rejected = await self.rejection_reason(proposed, obs)
        if not rejected and (epoch != self.control_epoch or not self.control_ready):
            rejected = "controller reconnected since this observation"
        if not rejected:
            self.action = proposed
            self.pending_weapon = proposed["weapon"]
            self.action_deadline = time.monotonic() + proposed["duration_ms"] / 1000
        self.log("decisions", event="rejected" if rejected else "queued", observation_id=identity,
                 action=proposed, latency_s=latency, reason=rejected)

    async def rejection_reason(self, proposal, obs):
        if (proposal["observation_id"] != obs["observation_id"]
                or proposal["tactic_version"] != self.tactic["tactic_version"]):
            return "wrong observation or superseded tactical version"
        if self.unity.sent_at() - obs["captured_at"] > self.args.action_age:
            return "observation too old after inference"
        current = self.latest
        if (not current or current["phase"] != "running" or current["match_id"] != obs["match_id"]
                or current["round_id"] != obs["round_id"]
                or self.unity.sent_at() - current["updated_at"] > self.args.frame_age):
            return "same running round is no longer confirmed"
        for side, maximum in ((self.side, 1.6), (self.opposing_side, 2.5)):
            old = obs["participants"][side]["position"]
            new = current["participants"][side]["position"]
            drift = math.dist((old["x"], old["z"]), (new["x"], new["z"]))
            if drift > maximum:
                return f"{side} moved {drift:.2f} m since this observation"
        if proposal["action"] in ("drive", "reverse_turn"):
            seen = obs["participants"][self.side]["heading_deg"]
            live = current["participants"][self.side]["heading_deg"]
            if abs(heading_delta(live, seen)) > RAW_HEADING_DRIFT_DEG:
                return "own heading moved too far for an explicit maneuver"
            bearing = relative_target(current["participants"], self.side)["target_heading_deg"]
            if abs(heading_delta(bearing, obs["target"]["target_heading_deg"])) > RAW_BEARING_DRIFT_DEG:
                return "opponent bearing moved too far for an explicit maneuver"
        if proposal["action"] == "hold" and (proposal["forward"] or proposal["turn"]):
            return "hold requires neutral movement"
        slot = proposal["weapon"]
        if slot:
            if slot not in obs["weapons"]:
                return "weapon not installed"
            status = await self.unity.status()
            idx = SLOTS.index(slot)
            busy = status.get("weapon_busy")
            events = status.get("weapon_event_consumed")
            if (status.get("round_id") != obs["round_id"] or status.get("session_id") != self.unity.control_session
                    or not status.get("telemetry_fresh") or not isinstance(busy, list) or len(busy) <= idx or busy[idx]
                    or not isinstance(events, list) or len(events) <= idx or events[idx] != self.unity.weapon_seq[idx]):
                return "weapon busy or native event baseline unconfirmed"
            if self.tactic["tactic_version"] != proposal["tactic_version"]:
                return "tactics changed during weapon validation"
        return ""

    async def run(self):
        tasks = []
        packet_args = None
        video = None
        try:
            blue, red, ready, packet_args = await self.unity.prepare()
            self.latest = ready
            confirm_weapon_damage_scale(ready, self.args.weapon_damage_scale)
            weapon_slots = {SLOTS[i]: slot for i, slot in enumerate(blue["weapon_slots"]) if slot["installed"]}
            write_json(self.out / "manifest.json", dict(
                blue_model=self.entry["model"], luna_model=self.args.luna_model, opponent=self.opponent,
                blue=blue, red=red, algorithm="hfsm", match_id=ready["match_id"], round_id=ready["round_id"],
                ready=ready, drive_hz=1 / CONTROL_PERIOD, decision_period_s=self.args.decision_period,
                rule_active_limit_s=ready["active_limit_seconds"], steering_calibration=STEERING_VERSION,
                weapon_damage_scale=self.args.weapon_damage_scale,
            ))
            self.record_actual(ready)
            tasks.append(asyncio.create_task(self.heartbeat(), name="heartbeat"))
            await self.revise_tactics("pre-bout planning")
            if tasks[0].done():
                await tasks[0]
            if self.video_output is not None:
                from battle_video import BattleVideo
                video = BattleVideo(self.unity, self.video_output, self.out / "video.log")
                await video.start()
            self.started_at = self.unity.sent_at()
            await self.unity.intent("start", match_id=ready["match_id"], start_id=str(uuid.uuid4()), **packet_args)
            tasks += [asyncio.create_task(self.pump_control(), name="control"),
                      asyncio.create_task(self.sample(), name="trajectory")]
            await self.unity.wait(
                self.unity.status,
                lambda status: status.get("session_id") == self.unity.control_session
                and status.get("command_fresh") and (status.get("battery") or {}).get("powered"),
                "neutral controller acknowledged by Unity", timeout=12,
            )
            tasks += [asyncio.create_task(self.decide(weapon_slots), name="luna"),
                      asyncio.create_task(self.evolve_tactics(), name="reasoning")]
            watchdog = time.monotonic() + self.args.wall_timeout
            while not self.latest["terminal"]:
                if time.monotonic() > watchdog:
                    raise UnityError("Wall-clock watchdog expired before Unity terminal")
                stale = self.unity.sent_at() - max(self.started_at, self.latest["updated_at"])
                if stale > 5:
                    raise UnityError("Native telemetry stopped updating")
                for task in tasks:
                    if task.done():
                        await task
                await asyncio.sleep(0.05)
            self.fault = native_fault(self.latest)
        except (ProviderError, UnityError, KeyError, OSError, ValueError, RuntimeError) as error:
            self.fault = str(error)
        finally:
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)
            if self.unity.lease:
                try:
                    actual = await self.unity.actual()
                    if actual and actual["terminal"]:
                        if not self.latest or not self.latest["terminal"]:
                            self.record_actual(actual)
                        self.fault = native_fault(actual)
                except UnityError:
                    pass
                try:
                    await self.unity.presence("pause")
                except UnityError as error:
                    self.log("controls", event="lease_close_failed", error=str(error))
            result = result_for(self.entry, self.opponent, self.latest, self.fault)
            if video is not None:
                try:
                    if result["status"] == "finished":
                        result["video"] = await video.finish(self.latest["updated_at"])
                    else:
                        await video.abort()
                except (OSError, RuntimeError, UnityError, ValueError) as error:
                    result["video_error"] = str(error)
            latencies = sorted(self.latencies)
            result.update(decisions=self.decision_count, actions_sent=len(self.applied_actions),
                          luna_latency_median_s=statistics.median(latencies) if latencies else None,
                          luna_latency_p95_s=latencies[math.ceil(0.95 * len(latencies)) - 1] if latencies else None)
            write_json(self.out / "result.json", result)
        return result


async def run_batch(args, pairs):
    if args.unity_url:
        from urllib.parse import urlsplit
        location = urlsplit(args.unity_url)
        if (location.scheme != "http" or location.hostname not in {"localhost", "127.0.0.1", "::1"}
                or location.port in {None, 8766} or location.path not in {"", "/"}
                or location.query or location.fragment or location.username or location.password):
            raise ValueError("--unity-url must point to a dedicated loopback WARS instance")
    output = args.output / (datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ") + "-" + uuid.uuid4().hex[:8])
    output.mkdir(parents=True)
    luna = LunaProvider(base_url=args.proxy_url, model=args.luna_model,
                        api_key=os.environ.get("COPILOT_PROXY_API_KEY"), timeout=args.luna_timeout)
    outcomes = []
    for key, opponent in pairs:
        entry = ROSTER[key]
        output_bout = output / opponent / key
        video_output = args.video_output / key / f"{opponent}.mp4" if args.video_output else None
        reasoner = make_reasoner(entry, args)
        if args.unity_url:
            arena = nullcontext(args.unity_url)
        else:
            from isolated import isolated_arena
            arena = isolated_arena(args, entry["robot_id"], opponent, output_bout)
        try:
            with arena as base:
                engine = UnityWars(base, entry["robot_id"], opponent)
                bout = Bout(engine, reasoner, luna, entry, opponent, output_bout, args, video_output)
                result = await bout.run()
        except (UnityError, OSError, ValueError, RuntimeError) as error:
            output_bout.mkdir(parents=True, exist_ok=True)
            result = result_for(entry, opponent, None, str(error))
            write_json(output_bout / "result.json", result)
        outcome = {"entrant": key, "opponent": opponent, "status": result["status"],
                   "winner_side": result["winner_side"], "end_reason": result["end_reason"],
                   "fault": result["fault"], "result_path": str(output_bout.relative_to(output) / "result.json")}
        if video_output:
            outcome.update(video=result.get("video"), video_error=result.get("video_error"))
        outcomes.append(outcome)
        write_json(output / "summary.json", {"outcomes": outcomes})
        print(f"{key} vs {opponent}: {result['status']} {result['winner_side']} {result['fault']}", flush=True)
        if args.unity_url and not result["terminal"]:
            print("Stopping: the dedicated WARS instance still owns an unfinished bout.", file=sys.stderr)
            break
    print(output, flush=True)
    failed = any(row["status"] == "technical_interruption"
                 or (args.video_output and (row["status"] != "finished" or not row.get("video")))
                 for row in outcomes)
    return int(failed)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--entrant", choices=tuple(ROSTER) + ("all",), default="all")
    opponents_option = parser.add_mutually_exclusive_group()
    opponents_option.add_argument("--opponent", choices=FACTORY_OPPONENTS, action="append")
    opponents_option.add_argument("--all-factory", action="store_true", help="Run against all ten factory robots")
    parser.add_argument("--list", action="store_true", help="Print the planned pairs without launching a bout")
    parser.add_argument("--output", type=Path, default=experiment_results_root() / "llm_controlling",
                        metavar="EVIDENCE_PATH", help="Path for match evidence. Defaults to llm_controlling under "
                                                      "DG_ROBOT_WAR_RESULTS_ROOT or results beside the project.")
    parser.add_argument("--video-output", type=Path, help="Save complete Unity match MP4s in this directory")
    parser.add_argument("--seed-data", type=Path, default=HERE.parent / "display" / "data")
    parser.add_argument("--player", type=Path, help="Updated Unity Player executable")
    parser.add_argument("--unity-url", help="Use an already running dedicated loopback WARS instance")
    parser.add_argument("--proxy-url", default="http://127.0.0.1:4141/v1")
    parser.add_argument("--luna-model", default="gpt-6-luna")
    parser.add_argument("--weapon-damage-scale", type=float, help="Override the arena environment's damage scale")
    parser.add_argument("--codex", default="codex")
    parser.add_argument("--gemini", default=os.environ.get("GEMINI_CONTROL_CLI", "gemini"))
    parser.add_argument("--gemini-url", default=os.environ.get("GOOGLE_GEMINI_BASE_URL"))
    parser.add_argument("--sol-responses", action="store_true", help="Use the Responses relay for Codex models")
    parser.add_argument("--decision-period", type=float, default=1.4)
    parser.add_argument("--tactic-period", type=float, default=12.0)
    parser.add_argument("--action-age", type=float, default=7.5)
    parser.add_argument("--frame-age", type=float, default=0.8)
    parser.add_argument("--luna-timeout", type=float, default=7)
    parser.add_argument("--reasoning-timeout", type=float, default=45)
    parser.add_argument("--wall-timeout", type=float, default=600)
    args = parser.parse_args(argv)
    if args.weapon_damage_scale is not None:
        try:
            validate_weapon_damage_scale(args.weapon_damage_scale)
        except ValueError as error:
            parser.error(str(error))
    for name in ("decision_period", "tactic_period", "action_age", "frame_age", "luna_timeout",
                 "reasoning_timeout", "wall_timeout"):
        value = getattr(args, name)
        if not math.isfinite(value) or value <= 0:
            parser.error(f"--{name.replace('_', '-')} must be positive and finite")
    keys = ROSTER if args.entrant == "all" else [args.entrant]
    opponents = list(dict.fromkeys(args.opponent or (FACTORY_OPPONENTS if args.all_factory else OPPONENTS)))
    pairs = [(key, opponent) for key in keys for opponent in opponents]
    if args.list:
        for key, opponent in pairs:
            print(f"{key}\t{ROSTER[key]['robot_id']}\t{opponent}")
        return 0
    try:
        args.player, args.weapon_damage_scale = resolve_arena_settings(
            args.player, args.weapon_damage_scale, default_player=DEFAULT_PLAYER, legacy_player=LEGACY_PLAYER)
    except ValueError as error:
        parser.error(str(error))
    args.output = args.output.expanduser().resolve()
    return asyncio.run(run_batch(args, pairs))


if __name__ == "__main__":
    raise SystemExit(main())
