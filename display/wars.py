"""Durable battle intent and fenced browser presence; Unity owns HP and Wh."""

import hashlib
import json
import math
import uuid
from pathlib import Path

ALGORITHMS = frozenset({"hybrid", "goap", "hfsm"})
CONNECTION_TTL = 2.0
NAMESPACE = uuid.UUID("e3e2128d-0330-4fac-874f-a2c704d0475b")
CONTEXT = {"robot_id", "selection_revision", "round_revision", "round_id"}
INTENT_ACTION_FIELDS = {
    "configure": {"red_robot_id", "algorithm"},
    "start": {"match_id", "start_id", "expected_tuning_revision", "expected_tuning_id",
              "expected_battery_revision", "expected_battery_id"},
    "manual_pause": {"match_id"},
    "resume": {"match_id"},
}


def finite(value):
    return type(value) in (int, float) and math.isfinite(value)


def identity(value):
    try:
        return isinstance(value, str) and str(uuid.UUID(value)) == value
    except (ValueError, TypeError, AttributeError):
        return False


def read(path):
    if not path.exists():
        return None
    try:
        value = json.loads(path.read_text())
        if not isinstance(value, dict):
            raise ValueError("Expected an object")
        return value
    except (OSError, ValueError) as error:
        raise ValueError("Cannot read WARS state: " + str(error)) from error


def matches_context(value, selected, current):
    return (value.get("blue_robot_id") == selected["robot_id"]
            and value.get("selection_revision") == selected["revision"]
            and value.get("round_revision") == current["revision"]
            and value.get("round_id") == current["round_id"])


def config(root, b):
    """A first GET is pure and has a deterministic identity, never an energy grant."""
    selected, current = b.selection(root), b.rounds.current(root)
    value = read(Path(root) / "roster_wars.json")
    if value is None and (Path(root) / "wars" / "match_checkpoint.json").exists():
        raise ValueError("WARS intent is missing while a Native match checkpoint exists")
    if value is not None:
        if (type(value.get("version")) is not int or value["version"] != 1 or not b.integer(value.get("revision"))
                or not identity(value.get("match_id"))
                or type(value.get("started")) is not bool
                or type(value.get("manual_paused", False)) is not bool
                or value.get("manual_paused", False) and not value["started"]
                or value.get("algorithm") not in ALGORITHMS
                or not b.integer(value.get("selection_revision"))
                or not b.integer(value.get("round_revision"))
                or not b.rounds.valid_id(value["round_revision"], value.get("round_id"))
                or not finite(value.get("updated_at"))
                or (value["started"] and not identity(value.get("start_id")))):
            raise ValueError("Invalid durable WARS intent; refusing to clear its start latch")
        b.robot_config(value.get("blue_robot_id"))
        b.robot_config(value.get("red_robot_id"))
        if matches_context(value, selected, current):
            checkpoint = read(Path(root) / "wars" / "match_checkpoint.json")
            if (checkpoint is not None and checkpoint.get("match_id") == value["match_id"]
                    and checkpoint.get("started") is True):
                if (not b.integer(checkpoint.get("revision"))
                        or type(checkpoint.get("manual_paused", False)) is not bool
                        or checkpoint["revision"] > value["revision"]
                        or checkpoint["revision"] == value["revision"]
                        and checkpoint.get("manual_paused", False) != value.get("manual_paused", False)):
                    raise ValueError("WARS intent conflicts with its durable Native pause checkpoint")
            return dict(value, manual_paused=value.get("manual_paused", False))
        if value["round_revision"] >= current["revision"]:
            raise ValueError("WARS context changed without a new round")
    key = ":".join(map(str, (selected["robot_id"], selected["revision"],
                                current["revision"], current["round_id"])))
    return dict(version=1, revision=0, match_id=str(uuid.uuid5(NAMESPACE, key)),
                blue_robot_id=selected["robot_id"], red_robot_id="pussycat",
                algorithm="hybrid", selection_revision=selected["revision"],
                round_revision=current["revision"], round_id=current["round_id"],
                started=False, start_id="", manual_paused=False, updated_at=0, requests=[])


def actual(root, intent, b, now):
    """Expose only a complete, current two-sided Native packet."""
    try:
        note = read(Path(root) / "roster_wars_runtime.json")
        if (note is None or type(note.get("version")) is not int or note["version"] != 1
                or not finite(note.get("updated_at"))
                or not -.25 <= now - note["updated_at"] < 2
                or not b.integer(note.get("pid"), 1)
                or any(note.get(k) != intent[k] for k in (
                    "match_id", "revision", "selection_revision", "round_revision",
                    "round_id", "blue_robot_id", "red_robot_id", "algorithm", "started"))
                or note.get("phase") not in {"ready", "starting", "running", "paused", "finished", "error"}
                or any(type(note.get(k)) is not bool for k in ("started", "paused", "terminal"))
                or note.get("manual_stop_allowed") is not False
                or type(note.get("manual_paused", False)) is not bool
                or note.get("manual_paused", False) != intent["manual_paused"]
                or (note.get("manual_paused", False) and note.get("phase") in {"ready", "starting", "running"})
                or note.get("winner_side") not in {"", "blue", "red", "draw"}
                or any(not isinstance(note.get(k), str) for k in ("end_reason", "error"))
                or note["terminal"] != (note["phase"] == "finished")
                or note["paused"] != (note["phase"] == "paused")):
            return None
        participants = note.get("participants")
        if not isinstance(participants, dict) or set(participants) != {"blue", "red"}:
            return None
        current = b.rounds.current(root)
        robots = b.catalogue()["robots"]
        robot_ids = [robot["id"] for robot in robots]
        robot_configs = {robot["id"]: robot for robot in robots}
        if b.rounds.pending(root, robot_ids=robot_ids):
            return None
        clean = dict(note, manual_paused=note.get("manual_paused", False), participants={})
        for side, control in (("blue", "human"), ("red", "actions_ai")):
            row = participants[side]
            robot_id = intent[side + "_robot_id"]
            if (not isinstance(row, dict) or row.get("side") != side
                    or row.get("robot_id") != robot_id or row.get("control") != control
                    or any(type(row.get(k)) is not bool for k in ("powered", "power_latched", "alive"))
                    or not finite(row.get("heading_deg"))):
                return None
            pos = row.get("position")
            if isinstance(pos, dict):
                pos_values = [pos.get(k) for k in ("x", "y", "z")]
            elif isinstance(pos, list) and len(pos) == 3:
                pos_values = pos
            else:
                return None
            if any(not finite(v) for v in pos_values):
                return None
            hp = b.damage.validate_snapshot(row.get("hp"), current, robot_ids, now,
                                           robot_configs=robot_configs,
                                           target_robot_id=robot_id)
            energy = b.battery.validate_snapshot(row.get("battery"), b.battery.read_profile(root, robot_id))
            if (not b.integer(row.get("tuning_revision"))
                    or not isinstance(row.get("tuning_id"), str) or not 0 < len(row["tuning_id"]) <= 128
                    or not isinstance(row.get("tuning_error"), str)):
                return None
            applied_tuning = b.tuning.validate_values(b.robot_config(robot_id), row.get("applied_tuning"))
            if (hp is None or energy is None or not b.rounds.matches_battery(root, energy)
                    or row["powered"] != energy["powered"]):
                return None
            if side == "red":
                ai = row.get("ai")
                if (not isinstance(ai, dict) or ai.get("algorithm") != intent["algorithm"]
                        or type(ai.get("running")) is not bool
                        or any(not isinstance(ai.get(k), str) for k in ("intent", "state", "error"))):
                    return None
            clean["participants"][side] = dict(row, hp=hp, battery=energy, applied_tuning=applied_tuning)
        return clean
    except (ValueError, TypeError, KeyError):
        return None


def locked(root, b, now):
    if not (Path(root) / "roster_wars.json").exists() and not (Path(root) / "wars" / "match_checkpoint.json").exists():
        return False
    intent = config(root, b)
    if not intent["started"]:
        return False
    note = actual(root, intent, b, now)
    return note is None or not note["terminal"]


def connection(root, intent):
    value = read(Path(root) / "roster_wars_connection.json")
    if value is None or value.get("match_id") != intent["match_id"]:
        return dict(match_id=intent["match_id"], session_id="", revision=0, seq=0,
                    connected=False, updated_at=0, sent_at=0, valid_until=0,
                    session_started_at=0, retired_sessions=[])
    if (not identity(value.get("session_id"))
            or type(value.get("connected")) is not bool
            or type(value.get("revision")) is not int or value["revision"] < 1
            or type(value.get("seq")) is not int or value["seq"] < 1
            or any(not finite(value.get(k)) for k in ("updated_at", "sent_at", "valid_until", "session_started_at"))
            or not isinstance(value.get("retired_sessions"), list)
            or len(value["retired_sessions"]) > 512
            or any(not identity(v) for v in value["retired_sessions"])):
        raise ValueError("Invalid WARS connection fence")
    return value


def snapshot(root, robot_id, b, now):
    b.robot_config(robot_id)
    intent = config(root, b)
    return dict(robot_id=robot_id, selection_revision=intent["selection_revision"],
                selected=robot_id == intent["blue_robot_id"], server_time=now,
                config=intent, connection=connection(root, intent),
                actual=actual(root, intent, b, now))


def validate_context(root, change, intent, b, now):
    if (change.get("robot_id") != intent["blue_robot_id"]
            or not b.integer(change.get("selection_revision"))
            or not b.integer(change.get("round_revision"))
            or change["selection_revision"] != intent["selection_revision"]
            or change["round_revision"] != intent["round_revision"]
            or change.get("round_id") != intent["round_id"]):
        raise ValueError("WARS command belongs to another selection or round")
    sent = change.get("sent_at")
    if not finite(sent) or not -.25 <= now - sent <= 3:
        raise ValueError("Expired WARS command timestamp")
    b.rounds.validate_context(b.rounds.current(root), change, sent)
    return sent


def update(root, change, b, now):
    if not isinstance(change, dict):
        raise ValueError("Invalid WARS request")
    action = change.get("action")
    intent = config(root, b)
    sent = validate_context(root, change, intent, b, now)
    common = CONTEXT | {"action", "sent_at"}
    if action in INTENT_ACTION_FIELDS:
        fields = common | {"expected_revision", "request_id"} | INTENT_ACTION_FIELDS[action]
        if set(change) != fields or not b.integer(change.get("expected_revision")) or not identity(change.get("request_id")):
            raise ValueError("Invalid WARS intent fields")
        fingerprint = hashlib.sha256(json.dumps({k: v for k, v in change.items()
            if k not in {"sent_at", "expected_revision", "request_id"}}, sort_keys=True).encode()).hexdigest()
        requests = intent.get("requests", [])
        if (not isinstance(requests, list) or len(requests) > 64
                or any(not isinstance(v, dict) or not identity(v.get("request_id"))
                       or not isinstance(v.get("fingerprint"), str) or len(v["fingerprint"]) != 64
                       for v in requests)):
            raise ValueError("Invalid WARS request journal")
        previous = next((v for v in requests if v.get("request_id") == change["request_id"]), None)
        if previous:
            if previous.get("fingerprint") != fingerprint:
                raise ValueError("WARS request UUID reused with different values")
            return snapshot(root, change["robot_id"], b, now)
        if action == "start" and intent["started"] and change.get("start_id") == intent["start_id"] and change.get("match_id") == intent["match_id"]:
            return snapshot(root, change["robot_id"], b, now)
        if change["expected_revision"] != intent["revision"]:
            raise ValueError("WARS configuration changed; reload before retrying")
        if intent["started"] and action in {"configure", "start"}:
            raise b.ControlActiveError("This match already started; only an explicit new round can replace it")
        if intent["revision"] >= 9007199254740991:
            raise ValueError("WARS revision limit reached")
        if action in {"manual_pause", "resume"}:
            if not intent["started"] or change["match_id"] != intent["match_id"]:
                raise ValueError("Manual pause requires the current started battle")
            native = actual(root, intent, b, now)
            checkpoint = read(Path(root) / "wars" / "match_checkpoint.json")
            if ((native is not None and native["terminal"])
                    or checkpoint is not None and checkpoint.get("match_id") == intent["match_id"]
                    and checkpoint.get("terminal") is True):
                raise ValueError("Battle finished; start a new round")
            if action == "resume":
                if (not intent["manual_paused"] or native is None or native["phase"] != "paused"
                        or not native["manual_paused"] or native["error"]):
                    raise ValueError("Waiting for Unity to confirm the manual pause before resuming")
            elif intent["manual_paused"]:
                raise ValueError("Battle is already manually paused")
            intent = dict(intent, manual_paused=action == "manual_pause")
        elif action == "configure":
            b.require_debug_editable(root, now)
            b.robot_config(change["red_robot_id"])
            if change["algorithm"] not in ALGORITHMS:
                raise ValueError("Unknown combat algorithm")
            intent = dict(intent, red_robot_id=change["red_robot_id"], algorithm=change["algorithm"])
        else:
            b.require_debug_editable(root, now)
            if change["match_id"] != intent["match_id"] or not identity(change["start_id"]):
                raise ValueError("Invalid match or startup transaction")
            if b.rounds.pending(root, robot_ids=[r["id"] for r in b.catalogue()["robots"]]):
                raise ValueError("New round is awaiting Native confirmation")
            robot = b.robot_config(intent["blue_robot_id"])
            saved_tuning = b.tuning.read_tuning(root, robot)
            saved_battery = b.battery.read_profile(root, robot["id"])
            if (not b.integer(change["expected_tuning_revision"])
                    or not b.integer(change["expected_battery_revision"])
                    or change["expected_tuning_revision"] != saved_tuning["revision"]
                    or change["expected_tuning_id"] != saved_tuning["tuning_id"]
                    or change["expected_battery_revision"] != saved_battery["revision"]
                    or change["expected_battery_id"] != saved_battery["battery_id"]):
                raise ValueError("PLAY parameters changed; refresh their confirmation before starting WARS")
            native = actual(root, intent, b, now)
            blue = native["participants"]["blue"] if native is not None else None
            if (blue is None or native["phase"] != "ready" or native["error"]
                    or blue["tuning_error"] or blue["tuning_revision"] != saved_tuning["revision"]
                    or blue["tuning_id"] != saved_tuning["tuning_id"]
                    or blue["applied_tuning"] != saved_tuning["values"]
                    or blue["battery"]["error"] or blue["battery"]["depleted"]
                    or not blue["battery"]["can_start"]):
                raise ValueError("Waiting for Unity to confirm the inherited PLAY parameters")
            intent = dict(intent, started=True, start_id=change["start_id"],
                          blue_tuning_revision=saved_tuning["revision"], blue_tuning_id=saved_tuning["tuning_id"],
                          blue_battery_revision=saved_battery["revision"], blue_battery_id=saved_battery["battery_id"])
        b.close_owner(root, now)
        if action in {"configure", "start"}:
            b.debug_scene.invalidate(root, now)
        intent = dict(intent, revision=intent["revision"] + 1, updated_at=now,
                      requests=(requests + [dict(request_id=change["request_id"], fingerprint=fingerprint)])[-64:])
        b.atomic_json(Path(root) / "roster_wars.json", intent)
    elif action in {"connect", "heartbeat", "pause"}:
        fields = common | {"match_id", "session_id", "seq"} | (
            set() if action == "connect" else {"expected_connection_revision"})
        if (set(change) != fields or change.get("match_id") != intent["match_id"]
                or not identity(change.get("session_id")) or not b.integer(change.get("seq"), 1)):
            raise ValueError("Invalid WARS connection fields")
        lease = connection(root, intent)
        same = lease["session_id"] == change["session_id"]
        if change["session_id"] in lease["retired_sessions"]:
            raise ValueError("Retired WARS connection")
        if action == "connect":
            if same:
                if not lease["connected"] or change["seq"] != 1:
                    raise ValueError("WARS connection is already closed")
                return snapshot(root, change["robot_id"], b, now)
            if change["seq"] != 1 or sent <= lease["session_started_at"]:
                raise ValueError("Stale WARS connection handshake")
            b.close_owner(root, now)
            lease = dict(lease, session_id=change["session_id"], revision=lease["revision"] + 1,
                         session_started_at=sent, retired_sessions=(lease["retired_sessions"] +
                         ([lease["session_id"]] if lease["session_id"] else []))[-512:])
        elif (not same or not b.integer(change.get("expected_connection_revision"), 1)
                or change["expected_connection_revision"] != lease["revision"]
                or change["seq"] <= lease["seq"] or not lease["connected"]
                or sent < lease["sent_at"]):
            raise ValueError("Stale WARS connection owner or sequence")
        if action == "pause":
            b.close_owner(root, now)
        lease = dict(lease, seq=change["seq"], connected=action != "pause", updated_at=now,
                     sent_at=sent, valid_until=min(now, sent) + (0 if action == "pause" else CONNECTION_TTL))
        b.atomic_json(Path(root) / "roster_wars_connection.json", lease)
    else:
        raise ValueError("Unknown WARS action")
    return snapshot(root, change["robot_id"], b, now)


def authorize_control(root, change, b, now):
    supplied = {k for k in ("battle_id", "battle_connection_id") if k in change}
    if not supplied and not (Path(root) / "roster_wars.json").exists() and not (Path(root) / "wars" / "match_checkpoint.json").exists():
        return
    intent = config(root, b)
    if not intent["started"]:
        if supplied:
            raise ValueError("Battle has not started")
        return
    # A finished battle also requires an explicit new round before legacy PLAY.
    lease = connection(root, intent)
    if (supplied != {"battle_id", "battle_connection_id"}
            or change["battle_id"] != intent["match_id"]
            or change["battle_connection_id"] != lease["session_id"]
            or not lease["connected"] or not 0 <= now - lease["updated_at"] <= CONNECTION_TTL
            or now > lease["valid_until"]):
        raise ValueError("WARS control requires the current connected battle owner")
    note = actual(root, intent, b, now)
    if note is not None and note["terminal"]:
        raise ValueError("Battle finished; start a new round")
    if intent["manual_paused"] and not change.get("stop", False):
        raise ValueError("Battle is manually paused; resume it before controlling")
