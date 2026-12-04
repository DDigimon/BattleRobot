"""Independent, read-only sampling of measured Native WARS AI trajectories."""

import collections
import json
import math
import os
from pathlib import Path
import re
import stat
import threading
import time
import uuid

ALGORITHMS = frozenset({"hybrid", "goap", "hfsm"})
PHASES = frozenset({"ready", "starting", "running", "paused", "finished", "error"})
LIMITS = {"roster_selection.json": 16384, "roster_round.json": 16384,
          "roster_round_ack.json": 65536, "roster_wars.json": 65536,
          "roster_wars_runtime.json": 262144}
ROBOT_ID = re.compile(r"[a-z][a-z0-9_]{0,95}\Z")


class Rejected(ValueError):
    pass


def _finite(value):
    return type(value) in (int, float) and math.isfinite(value)


def _integer(value, minimum=0):
    return type(value) is int and minimum <= value <= 9007199254740991


def _uuid(value):
    try:
        return isinstance(value, str) and str(uuid.UUID(value)) == value
    except (ValueError, AttributeError, TypeError):
        return False


def _round_id(revision, identity):
    return identity == "initial" if revision == 0 else _uuid(identity)


def _require(condition, reason):
    if not condition:
        raise Rejected(reason)


def _signature(value):
    return value.st_dev, value.st_ino, value.st_size, value.st_mtime_ns


def _read(root, name, *, optional=False):
    path = root / name
    flags = os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0)
    try:
        descriptor = os.open(path, flags)
    except FileNotFoundError:
        if optional:
            return None, None
        raise Rejected("missing:" + name) from None
    with os.fdopen(descriptor, "rb") as stream:
        before = os.fstat(stream.fileno())
        _require(stat.S_ISREG(before.st_mode), "not_regular:" + name)
        _require(before.st_size <= LIMITS[name], "oversize:" + name)
        body = stream.read(LIMITS[name] + 1)
        _require(len(body) <= LIMITS[name], "oversize:" + name)
        _require(_signature(before) == _signature(os.fstat(stream.fileno())), "changed:" + name)
    try:
        value = json.loads(body, parse_constant=lambda value: (_ for _ in ()).throw(ValueError(value)))
    except (ValueError, UnicodeError, RecursionError):
        raise Rejected("invalid_json:" + name) from None
    _require(isinstance(value, dict), "not_object:" + name)
    return value, _signature(before)


def _scope(root, now):
    packets, signatures = {}, {}
    for name in LIMITS:
        packets[name], signatures[name] = _read(root, name, optional=name == "roster_round.json")
    for name, signature in signatures.items():
        try:
            current = os.stat(root / name, follow_symlinks=False)
        except FileNotFoundError:
            _require(signature is None, "changed:" + name)
        else:
            _require(signature is not None and stat.S_ISREG(current.st_mode)
                     and _signature(current) == signature, "changed:" + name)
    selected, intent, note, ack = (packets[name] for name in (
        "roster_selection.json", "roster_wars.json", "roster_wars_runtime.json", "roster_round_ack.json"))
    current = packets["roster_round.json"] or {"revision": 0, "round_id": "initial", "updated_at": 0}
    _require(_integer(selected.get("revision")) and isinstance(selected.get("robot_id"), str)
             and ROBOT_ID.fullmatch(selected["robot_id"]) and _finite(selected.get("updated_at")), "invalid_selection")
    _require(_integer(current.get("revision")) and _round_id(current["revision"], current.get("round_id"))
             and _finite(current.get("updated_at")), "invalid_round")
    _require(type(intent.get("version")) is int and intent["version"] == 1
             and _integer(intent.get("revision")) and _uuid(intent.get("match_id"))
             and intent.get("algorithm") in ALGORITHMS and type(intent.get("started")) is bool
             and type(intent.get("manual_paused", False)) is bool and _finite(intent.get("updated_at"))
             and (not intent["started"] or _uuid(intent.get("start_id"))), "invalid_intent")
    _require(intent.get("blue_robot_id") == selected["robot_id"]
             and intent.get("selection_revision") == selected["revision"]
             and type(intent.get("selection_revision")) is int
             and intent.get("round_revision") == current["revision"]
             and type(intent.get("round_revision")) is int and intent.get("round_id") == current["round_id"], "scope_mismatch")
    ids = ack.get("robot_ids")
    _require(isinstance(ids, list) and 0 < len(ids) <= 256 and all(isinstance(value, str) for value in ids)
             and len(set(ids)) == len(ids) and ack.get("robot_count") == len(ids)
             and type(ack.get("robot_count")) is int and ack.get("round_revision") == current["revision"]
             and type(ack.get("round_revision")) is int and ack.get("round_id") == current["round_id"]
             and _finite(ack.get("updated_at"))
             and all(intent.get(side + "_robot_id") in ids for side in ("blue", "red")), "round_unconfirmed")
    if current.get("physics_reset_required") is True or current["revision"] > 0:
        _require(current.get("reset_version") == 1 and type(current.get("reset_version")) is int
                 and current.get("physics_reset_required") is True and ack.get("reset_version") == 1
                 and ack.get("physics_reset_complete") is True and ack.get("target_reset_complete") is True
                 and isinstance(ack.get("reset_robot_ids"), list) and len(ack["reset_robot_ids"]) == len(ids)
                 and set(ack["reset_robot_ids"]) == set(ids) and ack["updated_at"] >= current["updated_at"], "round_unconfirmed")
    _require(type(note.get("version")) is int and note["version"] == 1 and _integer(note.get("pid"), 1)
             and _finite(note.get("updated_at")) and note["updated_at"] > 0 and -.25 <= now - note["updated_at"] < 2, "stale_native")
    _require(all(note.get(key) == intent[key] and type(note.get(key)) is type(intent[key]) for key in (
        "match_id", "revision", "selection_revision", "round_revision", "round_id", "blue_robot_id", "red_robot_id", "algorithm", "started"))
        and type(note.get("manual_paused", False)) is bool
        and note.get("manual_paused", False) == intent.get("manual_paused", False), "native_scope_mismatch")
    _require(note["updated_at"] >= max(selected["updated_at"], current["updated_at"], intent["updated_at"]), "native_predates_scope")
    phase = note.get("phase")
    _require(phase in PHASES and type(note.get("paused")) is bool and type(note.get("terminal")) is bool
             and note["paused"] == (phase == "paused") and note["terminal"] == (phase == "finished")
             and (not note.get("manual_paused", False) or phase in {"paused", "finished", "error"}), "invalid_phase")
    _require(note.get("error") == "" and phase != "error", "native_error")
    _require(intent["started"], "not_started")
    _require(phase != "ready", "invalid_phase")
    participants = note.get("participants")
    _require(isinstance(participants, dict) and set(participants) == {"blue", "red"}, "invalid_participants")
    for side, control in (("blue", "human"), ("red", "actions_ai")):
        row = participants[side]
        _require(isinstance(row, dict) and row.get("side") == side and row.get("control") == control
                 and row.get("robot_id") == intent[side + "_robot_id"] and ROBOT_ID.fullmatch(row["robot_id"])
                 and type(row.get("powered")) is bool and type(row.get("alive")) is bool
                 and row.get("tuning_error") == "", "invalid_participant")
        hp, energy = row.get("hp"), row.get("battery")
        _require(isinstance(hp, dict) and hp.get("model") == "estimated_weapon_damage_v1" and hp.get("version") == 1 and type(hp.get("version")) is int
                 and hp.get("simulated") is True and hp.get("error") == ""
                 and all(_finite(hp.get(key)) for key in ("hp", "max_hp", "percent"))
                 and 0 < hp["max_hp"] <= 25000 and 0 <= hp["hp"] <= hp["max_hp"] and 0 <= hp["percent"] <= 100
                 and abs(hp["percent"] - 100 * (hp["hp"] / hp["max_hp"])) <= .01
                 and _finite(hp.get("updated_at")) and -.25 <= now - hp["updated_at"] < 2
                 and type(hp.get("round_revision")) is int and hp.get("round_revision") == current["revision"] and hp.get("round_id") == current["round_id"], "invalid_hp")
        _require(isinstance(energy, dict) and energy.get("model") == "estimated_electrical_v1" and energy.get("simulated") is True
                 and energy.get("error") == "" and all(_finite(energy.get(key)) for key in ("remaining_wh", "capacity_wh", "percent"))
                 and energy["capacity_wh"] > 0 and 0 <= energy["remaining_wh"] <= energy["capacity_wh"]
                 and 0 <= energy["percent"] <= 100 and type(energy.get("powered")) is bool and energy["powered"] == row["powered"]
                 and type(energy.get("round_revision")) is int and energy.get("round_revision") == current["revision"] and energy.get("round_id") == current["round_id"], "invalid_battery")
        _require(phase not in {"paused", "finished"} or not row["powered"], "invalid_paused_state")
    red = participants["red"]
    position, ai = red.get("position"), red.get("ai")
    _require(isinstance(position, dict) and set(position) == {"x", "y", "z"}
             and all(_finite(value) and abs(value) <= 1000000 for value in position.values())
             and _finite(red.get("heading_deg")), "invalid_position")
    _require(isinstance(ai, dict) and ai.get("algorithm") == intent["algorithm"] and type(ai.get("running")) is bool
             and all(isinstance(ai.get(key), str) and len(ai[key]) <= 512 for key in ("intent", "state", "error"))
             and ai["error"] == "", "invalid_ai")
    _require(phase != "running" or red["powered"], "unpowered_running")
    _require(phase not in {"paused", "finished"} or not red["powered"] and not ai["running"], "invalid_paused_state")
    return note, red


class TrajectoryRecorder:
    """One stoppable sampler thread; callback only enqueues log records."""

    def __init__(self, data_root, record, *, clock=time.time, interval=.1):
        if not callable(record) or not callable(clock) or not _finite(interval) or interval <= 0:
            raise ValueError("Invalid trajectory recorder configuration")
        self.data_root, self.record, self.clock = Path(data_root).resolve(), record, clock
        self.interval = max(.1, float(interval))
        self._lock, self._stop, self._thread = threading.Lock(), threading.Event(), None
        self._groups = collections.OrderedDict()
        self._stats = dict(polls=0, motion_records=0, phase_records=0, duplicates=0, rejected_polls=0,
                           dropped_records=0, read_errors=0, callback_errors=0, last_error="", last_rejection="",
                           last_source_at=None, last_recorded_at=None)

    def start(self):
        with self._lock:
            if self._thread is not None and self._thread.is_alive():
                return False
            self._stop.clear()
            for value in self._groups.values():
                value["motion"] = None
            self._thread = threading.Thread(target=self._run, name="robot-ai-trajectory", daemon=True)
            self._thread.start()
        return True

    def stop(self, timeout=3):
        self._stop.set()
        with self._lock:
            worker = self._thread
        if worker is not None and worker is not threading.current_thread():
            worker.join(timeout=max(0, timeout))
        return worker is None or not worker.is_alive()

    def status(self):
        with self._lock:
            return dict(self._stats, running=self._thread is not None and self._thread.is_alive(), interval_s=self.interval)

    def _run(self):
        while not self._stop.is_set():
            began = time.monotonic()
            self._sample_once()
            # Never catch up missed ticks after a scheduler/IO delay.
            self._stop.wait(max(0, self.interval - (time.monotonic() - began)))

    def _emit(self, value):
        try:
            accepted = self.record("trajectories", value) is True
        except Exception as error:
            with self._lock:
                self._stats["callback_errors"] += 1
                self._stats["last_error"] = "callback:" + str(error)[:200]
            accepted = False
        with self._lock:
            if accepted:
                self._stats["motion_records" if value["event"] == "motion" else "phase_records"] += 1
                self._stats["last_recorded_at"] = value["recorded_at"]
            else:
                self._stats["dropped_records"] += 1
        return accepted

    def _sample_once(self):
        with self._lock:
            self._stats["polls"] += 1
        try:
            now = self.clock()
            _require(_finite(now), "invalid_clock")
            note, red = _scope(self.data_root, now)
            # A restarted Player may recover the same match and phase. Treat
            # its observations as a new source, with no cross-process velocity.
            key = note["match_id"], "red", red["robot_id"], note["algorithm"], note["pid"]
            state = self._groups.setdefault(key, dict(timestamp=None, phase=None, motion=None, scope=None))
            self._groups.move_to_end(key)
            while len(self._groups) > 128:
                self._groups.popitem(last=False)
            timestamp = note["updated_at"]
            if state["timestamp"] is not None and timestamp <= state["timestamp"]:
                if timestamp < state["timestamp"]:
                    raise Rejected("native_time_regression")
                with self._lock:
                    self._stats["duplicates"] += 1
                return
            with self._lock:
                self._stats.update(last_source_at=timestamp, last_error="", last_rejection="")
            scope = note["round_revision"], note["round_id"], note["selection_revision"]
            if scope != state["scope"]:
                state["motion"], state["phase"] = None, None
                state["scope"] = scope
            phase = note["phase"], note.get("manual_paused", False)
            base = dict(schema_version=1, recorded_at=now, updated_at=timestamp, native_pid=note["pid"],
                        native_updated_at=timestamp, match_id=note["match_id"], side="red", robot_id=red["robot_id"], algorithm=note["algorithm"],
                        selection_revision=note["selection_revision"], round_revision=note["round_revision"], round_id=note["round_id"],
                        phase=note["phase"], manual_paused=phase[1], terminal=note["terminal"],
                        position=dict(red["position"]), heading_deg=red["heading_deg"], hp=red["hp"]["hp"], max_hp=red["hp"]["max_hp"],
                        remaining_wh=red["battery"]["remaining_wh"], capacity_wh=red["battery"]["capacity_wh"],
                        ai_running=red["ai"]["running"], ai_intent=red["ai"]["intent"], ai_state=red["ai"]["state"],
                        source="native_wars_runtime", measured=True)
            if phase != state["phase"]:
                self._emit(dict(base, event="phase_transition", previous_phase=None if state["phase"] is None else state["phase"][0],
                                previous_manual_paused=None if state["phase"] is None else state["phase"][1]))
                state["motion"] = None
            if note["phase"] == "running":
                previous = state["motion"]
                velocity = speed = delta = yaw_rate = None
                if previous and previous["native_pid"] == note["pid"] and 1e-6 <= timestamp - previous["updated_at"] <= 2:
                    delta = timestamp - previous["updated_at"]
                    velocity = {axis: (red["position"][axis] - previous["position"][axis]) / delta for axis in ("x", "y", "z")}
                    speed = math.sqrt(sum(value * value for value in velocity.values()))
                    yaw_rate = ((red["heading_deg"] - previous["heading_deg"] + 180) % 360 - 180) / delta
                self._emit(dict(base, event="motion", velocity_m_s=velocity, speed_m_s=speed,
                                delta_seconds=delta, yaw_rate_deg_s=yaw_rate, velocity_source="finite_difference" if velocity else None))
                state["motion"] = base
            else:
                state["motion"] = None
            state["phase"], state["timestamp"] = phase, timestamp
        except Exception as error:
            for value in self._groups.values():
                value["motion"] = None
            reason = str(error)[:240] if isinstance(error, Rejected) else type(error).__name__ + ":" + str(error)[:200]
            with self._lock:
                self._stats["rejected_polls"] += 1
                if isinstance(error, OSError):
                    self._stats["read_errors"] += 1
                self._stats["last_error"] = reason
                self._stats["last_rejection"] = reason
