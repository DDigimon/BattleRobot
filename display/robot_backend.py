"""Robot selection, fenced control leases, and bounded native camera transport."""

import base64
import contextlib
import functools
import importlib.util
import json
import math
import os
import re
import tempfile
import threading
import time
import uuid
from http.server import BaseHTTPRequestHandler
from pathlib import Path
from types import SimpleNamespace
from urllib.parse import parse_qs, urlsplit

BASE = Path(__file__).resolve().parent
DATA_ROOT = BASE / "data"
CATALOGUE_PATH = BASE / "robot_catalogue.json"
CONTROL_TTL = 0.5
FRAME_LIMIT = 2 * 1024 * 1024
CONTROL_LOCK = threading.RLock()
BUSINESS_GATE = None
_tuning_spec = importlib.util.spec_from_file_location(
    "robot_tuning_policy", BASE / "tuning.py"
)
tuning = importlib.util.module_from_spec(_tuning_spec)
_tuning_spec.loader.exec_module(tuning)
_scene_spec = importlib.util.spec_from_file_location(
    "robot_debug_scene", BASE / "debug_scene.py"
)
debug_scene = importlib.util.module_from_spec(_scene_spec)
_scene_spec.loader.exec_module(debug_scene)
_battery_spec = importlib.util.spec_from_file_location(
    "robot_battery_policy", BASE / "battery.py"
)
battery = importlib.util.module_from_spec(_battery_spec)
_battery_spec.loader.exec_module(battery)
_round_spec = importlib.util.spec_from_file_location(
    "robot_round_policy", BASE / "rounds.py"
)
rounds = importlib.util.module_from_spec(_round_spec)
_round_spec.loader.exec_module(rounds)
_damage_spec = importlib.util.spec_from_file_location(
    "robot_damage_policy", BASE / "damage.py"
)
damage = importlib.util.module_from_spec(_damage_spec)
_damage_spec.loader.exec_module(damage)
_wars_spec = importlib.util.spec_from_file_location("robot_wars_policy", BASE / "wars.py")
wars = importlib.util.module_from_spec(_wars_spec)
_wars_spec.loader.exec_module(wars)
_publication_spec = importlib.util.spec_from_file_location("robot_custom_publications", BASE / "publications.py")
publications = importlib.util.module_from_spec(_publication_spec)
_publication_spec.loader.exec_module(publications)
_presentation_spec = importlib.util.spec_from_file_location("robot_part_presentation", BASE / "part_presentation.py")
part_presentation = importlib.util.module_from_spec(_presentation_spec)
_presentation_spec.loader.exec_module(part_presentation)
_locale_spec = importlib.util.spec_from_file_location("robot_ui_locale", BASE / "ui_locale.py")
ui_locale = importlib.util.module_from_spec(_locale_spec)
_locale_spec.loader.exec_module(ui_locale)
# These policies use the same source and data root. Share their API-local
# publication view instead of independently parsing the same Native documents.
battery._custom = publications


def api_view(function):
    @functools.wraps(function)
    def call(root, *args, **kwargs):
        # Acquire the operation fence before lazily reading any Native state.
        # Scope ends before the HTTP handler serializes/sends the response.
        with CONTROL_LOCK, publications.read_scope(root):
            if BUSINESS_GATE is not None:
                BUSINESS_GATE()
            return function(root, *args, **kwargs)
    return call


def _wars_backend():
    # Also supports the independent file-loader used by the server and fixtures.
    return SimpleNamespace(**globals())


@api_view
def wars_snapshot(root, robot_id, now=None):
    with CONTROL_LOCK:
        return wars.snapshot(root, robot_id, _wars_backend(), time.time() if now is None else now)


@api_view
def update_wars(root, change, now=None):
    with CONTROL_LOCK:
        if isinstance(change, dict) and change.get("action") in {"configure", "start"}:
            if change["action"] == "configure":
                publications.require_visible(root, change.get("red_robot_id"))
            else:
                intent = wars.config(root, _wars_backend())
                for side in ("blue", "red"):
                    publications.require_visible(root, intent[side + "_robot_id"])
        return wars.update(root, change, _wars_backend(), time.time() if now is None else now)


@api_view
def update_robot_visibility(root, change, store, now=None):
    def guard(identity, action):
        if action != "delete":
            return
        if selection(root)["robot_id"] == identity:
            raise ControlActiveError("Choose another robot before deleting the selected robot")
        checkpoint = wars.read(Path(root) / "wars" / "match_checkpoint.json")
        if checkpoint is not None and (
                type(checkpoint.get("version")) is not int or checkpoint.get("version") != 1
                or type(checkpoint.get("started")) is not bool
                or type(checkpoint.get("terminal")) is not bool or not wars.identity(checkpoint.get("match_id"))
                or checkpoint["terminal"] and not checkpoint["started"]
                or not integer(checkpoint.get("revision"))
                or not integer(checkpoint.get("round_revision"))
                or not rounds.valid_id(checkpoint["round_revision"], checkpoint.get("round_id"))
                or not isinstance(checkpoint.get("blue_robot_id"), str)
                or not isinstance(checkpoint.get("red_robot_id"), str)):
            raise ValueError("Invalid WARS checkpoint; cannot delete robots")
        if ((Path(root) / "roster_wars.json").exists() or checkpoint is not None):
            intent = wars.config(root, _wars_backend())
            if (intent["started"] and identity in {intent["blue_robot_id"], intent["red_robot_id"]}):
                native = wars.actual(root, intent, _wars_backend(), time.time() if now is None else now)
                if native is None or not native["terminal"]:
                    raise ControlActiveError("Cannot delete a participant of the unfinished WARS match")
            if (checkpoint is not None and checkpoint["started"] and not checkpoint["terminal"]
                    and checkpoint["round_revision"] == intent["round_revision"]
                    and checkpoint["round_id"] == intent["round_id"] and not intent["started"]):
                raise ValueError("WARS intent conflicts with its started checkpoint; cannot delete robots")
    return store.set_visibility(change, guard, now)


class ControlActiveError(ValueError):
    """An active operation lease prevents a debug-setting mutation."""


def read_json(path):
    try:
        value = json.loads(Path(path).read_text())
        return value if isinstance(value, dict) else {}
    except (OSError, ValueError):
        return {}


def catalogue():
    return publications.scope_value(DATA_ROOT, "backend_catalogue", _catalogue)


def _catalogue():
    value = read_json(CATALOGUE_PATH)
    if isinstance(value.get("robots"), list):
        kinds = {(row["robot_id"], row["slot"]): row["kind"]
                 for row in damage.defaults_document()["weapons"]}
        for robot in value["robots"]:
            for index, slot in enumerate(robot.get("weapon_slots", [])):
                kind = kinds.get((robot["id"], index), "none")
                slot.update(grip=kind == "grip", damage_kind=kind)
        value["robots"] = value["robots"] + publications.ready_robots(DATA_ROOT)
    robots = value.get("robots", [])
    if not robots or any(
        not re.fullmatch(r"[a-z0-9_]+", r.get("id", "")) for r in robots
    ):
        raise ValueError("Robot catalogue unavailable")
    if value.get("default_robot") not in {r["id"] for r in robots}:
        raise ValueError("Invalid default robot")
    return value


def robot_config(robot_id):
    for robot in catalogue()["robots"]:
        if robot["id"] == robot_id:
            return robot
    raise ValueError("Unknown robot: " + str(robot_id))


def number(value):
    return value if type(value) in (int, float) and math.isfinite(value) else None


def telemetry_value(value):
    """Keep fault messages readable even if a diagnostic contains a NaN."""
    if type(value) is float and not math.isfinite(value):
        return None
    if isinstance(value, list):
        return [telemetry_value(item) for item in value]
    if isinstance(value, dict):
        return {key: telemetry_value(item) for key, item in value.items()}
    return value


def integer(value, minimum=0):
    return type(value) is int and minimum <= value <= 9007199254740991


def source_time(change, now):
    sent = number(change.get("sent_at"))
    if sent is None or not -0.25 <= now - sent <= CONTROL_TTL:
        raise ValueError("Expired command timestamp")
    return sent


def atomic_json(path, value):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile("w", dir=path.parent, delete=False) as output:
        json.dump(value, output, allow_nan=False)
        name = output.name
    os.replace(name, path)


def _stored_selection(root):
    return dict(
        robot_id=catalogue()["default_robot"], revision=0, updated_at=0
    ) | read_json(Path(root) / "roster_selection.json")


def _complete_selection_reset(root):
    """Roll a committed switch forward, publishing its input fence first.

    Unity reads the round and selection independently. The durable journal is
    the switch commit point; the new round is published before the selection,
    so an interrupted publication cannot admit commands from the old round.
    Recovery reuses this exact intent, never a second energy grant.
    """
    root = Path(root)
    path = root / "roster_selection_reset.json"
    if not path.exists():
        return
    try:
        transaction = json.loads(path.read_text())
        if (not isinstance(transaction, dict) or transaction.get("version") != 1
                or transaction.get("phase") not in ("committed", "complete")):
            raise ValueError("Invalid selection reset journal")
        if transaction["phase"] == "complete":
            return
        before = transaction["previous_selection"]
        after = transaction["selection"]
        intent = transaction["round"]
        previous_round = transaction["previous_round"]
        if (not isinstance(before, dict) or not isinstance(after, dict)
                or not isinstance(intent, dict) or not isinstance(previous_round, dict)
                or not integer(before.get("revision"))
                or after.get("revision") != before["revision"] + 1
                or after.get("robot_id") == before.get("robot_id")
                or intent.get("revision") != previous_round.get("revision", -1) + 1
                or intent.get("selection_revision") != after["revision"]
                or intent.get("robot_id") != after.get("robot_id")
                or not rounds.valid_id(intent["revision"], intent.get("round_id"))
                or intent.get("reset_version") != 1
                or intent.get("physics_reset_required") is not True):
            raise ValueError("Invalid committed selection reset")
        robot_config(after["robot_id"])
        selected = _stored_selection(root)
        if selected not in (before, after):
            raise ValueError("Selection changed during reset publication")
        current_round = rounds.current(root)
        if current_round == previous_round:
            atomic_json(root / "roster_round.json", intent)
        elif current_round != intent:
            raise ValueError("Round changed during reset publication")
        if selected != after:
            atomic_json(root / "roster_selection.json", after)
        atomic_json(path, transaction | {"phase": "complete"})
    except (OSError, KeyError, TypeError, ValueError) as error:
        raise ValueError("Cannot finish robot selection reset: " + str(error)) from error


def selection(root):
    with CONTROL_LOCK:
        _complete_selection_reset(root)
        return _stored_selection(root)


def stored_control(root, robot_id):
    robot_config(robot_id)
    return dict(
        robot_id=robot_id,
        selection_revision=-1,
        forward=0,
        turn=0,
        weapon_seq=[0, 0, 0, 0],
        weapon_updated_at=[0, 0, 0, 0],
        updated_at=0,
        session_id="",
        seq=0,
        stopped=True,
        round_revision=0,
        round_id="initial",
        sent_at=0,
        session_started_at=0,
        valid_until=0,
    ) | read_json(Path(root) / (robot_id + "_control.json"))


def owner(root):
    return read_json(Path(root) / "roster_control_lease.json")


def retired(root):
    return read_json(Path(root) / "roster_retired_sessions.json").get("sessions", [])


def retire(root, session_id):
    if session_id:
        atomic_json(
            Path(root) / "roster_retired_sessions.json",
            {"sessions": (retired(root) + [session_id])[-512:]},
        )


def close_owner(root, now):
    lease = owner(root)
    if lease.get("robot_id"):
        robot_id = lease["robot_id"]
        current = stored_control(root, robot_id)
        current.update(
            forward=0,
            turn=0,
            stopped=True,
            seq=current["seq"] + 1,
            valid_until=now,
            updated_at=now,
        )
        atomic_json(Path(root) / (robot_id + "_control.json"), current)
        retire(root, lease.get("session_id"))
    atomic_json(Path(root) / "roster_control_lease.json", lease | {"stopped": True})


@api_view
def select_robot(root, change, now=None):
    if not isinstance(change, dict) or set(change) != {
        "robot_id",
        "expected_revision",
        "selection_id",
        "sent_at",
    }:
        raise ValueError("Invalid selection fields")
    robot_config(change["robot_id"])
    if (
        not integer(change["expected_revision"])
        or not isinstance(change["selection_id"], str)
        or not re.fullmatch(r"[A-Za-z0-9_-]{8,100}", change["selection_id"])
    ):
        raise ValueError("Invalid selection transaction")
    now = time.time() if now is None else now
    source_time(change, now)
    root = Path(root)
    with CONTROL_LOCK:
        publications.require_visible(root, change["robot_id"])
        current = selection(root)
        if (
            change["selection_id"] == current.get("selection_id")
            and change["robot_id"] == current["robot_id"]
        ):
            return current
        if change["expected_revision"] != current["revision"]:
            raise ValueError("Selection changed; reload before choosing again")
        previous_ids = current.get("previous_selection_ids", [])
        if (not isinstance(previous_ids, list) or len(previous_ids) > 512
                or any(not isinstance(value, str) for value in previous_ids)):
            raise ValueError("Invalid selection transaction history")
        if change["selection_id"] in previous_ids:
            raise ValueError("A retired selection transaction cannot be reused")
        # Loading the page, returning to PLAY, or choosing the current card is
        # read-only. Only a genuine robot change authorizes a fresh simulation.
        if change["robot_id"] == current["robot_id"]:
            return current
        if wars.locked(root, _wars_backend(), now):
            raise ControlActiveError("A started WARS match must finish before changing robot")
        if current["revision"] >= 9007199254740991:
            raise ValueError("Selection revision limit reached")
        current_round = rounds.current(root)
        if current_round["revision"] >= 9007199254740991:
            raise ValueError("Round revision limit reached")
        profile = battery.read_profile(root, change["robot_id"])
        debug_scene.invalidate(root, now)
        close_owner(root, now)
        # Close legacy/default commands too, even before a global lease exists.
        previous = stored_control(root, current["robot_id"])
        previous.update(
            forward=0, turn=0, stopped=True, valid_until=now, updated_at=now
        )
        atomic_json(root / (current["robot_id"] + "_control.json"), previous)
        retire(root, previous.get("session_id"))
        value = dict(
            robot_id=change["robot_id"],
            revision=current["revision"] + 1,
            updated_at=now,
            selection_id=change["selection_id"],
            previous_selection_ids=(previous_ids + (
                [current["selection_id"]] if current.get("selection_id") else []
            ))[-512:],
        )
        intent = dict(
            revision=current_round["revision"] + 1, round_id=str(uuid.uuid4()),
            updated_at=now, robot_id=value["robot_id"],
            selection_revision=value["revision"], battery_revision=profile["revision"],
            reset_version=1, physics_reset_required=True,
            previous_round_ids=(current_round.get("previous_round_ids", [])
                                + ([current_round["round_id"]]
                                   if current_round["revision"] else []))[-256:],
        )
        atomic_json(root / "roster_selection_reset.json", dict(
            version=1, phase="committed", previous_selection=current,
            selection=value, previous_round=current_round, round=intent,
        ))
        _complete_selection_reset(root)
        return value


def control(root, robot_id, now=None):
    value = stored_control(root, robot_id)
    now = time.time() if now is None else now
    selected, lease = selection(root), owner(root)
    age = now - value["updated_at"]
    fresh = (
        0 <= age <= CONTROL_TTL
        and now <= value["valid_until"]
        and not value["stopped"]
        and selected["robot_id"] == robot_id
        and value["selection_revision"] == selected["revision"]
        and lease.get("robot_id") == robot_id
        and lease.get("selection_revision") == selected["revision"]
        and lease.get("session_id") == value["session_id"]
        and not lease.get("stopped", True)
    )
    return value | dict(
        forward=value["forward"] if fresh else 0,
        turn=value["turn"] if fresh else 0,
        command_fresh=fresh,
        ttl_seconds=CONTROL_TTL,
    )


def debug_edit_lock(root, now=None):
    """Read the authoritative operation lease without modifying stored state."""
    with CONTROL_LOCK:
        now = time.time() if now is None else now
        selected, lease = selection(root), owner(root)
        current = control(root, selected["robot_id"], now)
        battle_locked = wars.locked(root, _wars_backend(), now)
        locked = current["command_fresh"] or battle_locked
        return dict(
            locked=locked,
            robot_id=selected["robot_id"],
            selection_revision=selected["revision"],
            session_id=lease.get("session_id", ""),
            phase="battle" if battle_locked else "live" if locked else "closed" if lease.get("stopped", True) else "expired",
            valid_until=current["valid_until"],
        )


def require_debug_editable(root, now):
    # Called under the same lock as control acquisition and the eventual write.
    # A neutral handshake is already live; a native acknowledgement is irrelevant.
    if debug_edit_lock(root, now)["locked"]:
        raise ControlActiveError("Finish the started WARS match or exit PLAY operation before changing settings")


def fence_expired_operation(root, now):
    # Only a successful mutation retires an expired operation. Reads and rejected
    # CAS/validation requests remain pure; a later heartbeat cannot resume it.
    if debug_edit_lock(root, now)["phase"] == "expired":
        close_owner(root, now)


@api_view
def update_control(root, change, now=None):
    fixed_now = now
    if not isinstance(change, dict) or set(change) - {
        "robot_id",
        "selection_revision",
        "session_id",
        "seq",
        "forward",
        "turn",
        "weapon_seq",
        "stop",
        "sent_at",
        "round_revision",
        "round_id",
        "battle_id",
        "battle_connection_id",
    }:
        raise ValueError("Unknown control fields")
    robot = robot_config(change.get("robot_id"))
    robot_id = robot["id"]
    if not integer(change.get("selection_revision")):
        raise ValueError("Invalid selection revision")
    session, seq = change.get("session_id"), change.get("seq")
    if (
        not isinstance(session, str)
        or not re.fullmatch(r"[A-Za-z0-9_-]{8,100}", session)
        or not integer(seq, 1)
    ):
        raise ValueError("Invalid control session or sequence")
    for axis in ("forward", "turn"):
        if number(change.get(axis)) is None or not -1 <= change[axis] <= 1:
            raise ValueError("Invalid " + axis)
    stop = change.get("stop", False)
    if type(stop) is not bool or (stop and (change["forward"] or change["turn"])):
        raise ValueError("Stop requires zero drive")
    weapons = change.get("weapon_seq")
    if not stop and (
        not isinstance(weapons, list)
        or len(weapons) != 4
        or not all(integer(v) for v in weapons)
    ):
        raise ValueError("Invalid weapon sequence")
    root = Path(root)
    with CONTROL_LOCK:
        now = time.time() if now is None else now
        sent_at = source_time(change, now)
        selected, lease = selection(root), owner(root)
        if (
            selected["robot_id"] != robot_id
            or selected["revision"] != change["selection_revision"]
        ):
            raise ValueError("Robot selection is no longer current")
        wars.authorize_control(root, change, _wars_backend(), now)
        current = stored_control(root, robot_id)
        same = (
            lease.get("robot_id"),
            lease.get("selection_revision"),
            lease.get("session_id"),
        ) == (robot_id, selected["revision"], session)
        if not stop:
            current_round = rounds.current(root)
            rounds.validate_context(current_round, change, sent_at)
            if rounds.pending(
                root, robot_ids=[robot["id"] for robot in catalogue()["robots"]]
            ):
                raise ValueError("The new round is awaiting native confirmation")
            profile = battery.read_profile(root, robot_id)
            if ((root / (robot_id + "_battery.json")).exists()
                    and not battery.checkpoint_applied(root, profile)):
                raise ValueError("Battery configuration is awaiting native confirmation")
            _, note, match = matching_telemetry(root, robot_id)
            actual = matching_battery(root, note.get("battery"), profile)
            if (match and actual is not None
                    and 0 <= now - note.get("updated_at", 0) < 2
                    and (actual["error"] or actual["depleted"]
                         or (not same and not change.get("battle_id") and not actual["can_start"]))):
                raise ValueError("Battery is unavailable; operation is disabled")
        if session in retired(root) or (
            same
            and (
                lease.get("stopped") or current.get("stopped") or seq <= current["seq"]
            )
        ):
            raise ValueError("Stale or closed control session")
        if not same:
            if stop or seq != 1 or change["forward"] or change["turn"]:
                raise ValueError("A new session must begin with a neutral handshake")
            if sent_at <= lease.get("session_started_at", 0):
                raise ValueError("Stale session handshake")
        elif not stop:
            for slot, (new, old) in enumerate(zip(weapons, current["weapon_seq"])):
                if (
                    new < old
                    or new > old + 1
                    or (new != old and not robot["weapon_slots"][slot]["installed"])
                ):
                    raise ValueError("Invalid or empty weapon slot")
        # Validation and lock wait must not turn a fresh source timestamp into
        # an expired command which is nonetheless written/acknowledged fresh.
        now = time.time() if fixed_now is None else fixed_now
        source_time(change, now)
        if not same:
            close_owner(root, now)
            weapons = current["weapon_seq"]
            lease = dict(
                robot_id=robot_id,
                selection_revision=selected["revision"],
                session_id=session,
                session_started_at=sent_at,
                stopped=False,
            )
        elif stop:
            weapons = current["weapon_seq"]
            lease["stopped"] = True
            retire(root, session)
        weapon_times = list(current["weapon_updated_at"])
        for slot, (new, old) in enumerate(zip(weapons, current["weapon_seq"])):
            if new != old:
                weapon_times[slot] = sent_at
        value = dict(
            robot_id=robot_id,
            selection_revision=selected["revision"],
            forward=change["forward"],
            turn=change["turn"],
            weapon_seq=weapons,
            weapon_updated_at=weapon_times,
            updated_at=now,
            sent_at=sent_at,
            valid_until=min(now + CONTROL_TTL, sent_at + CONTROL_TTL),
            session_started_at=lease["session_started_at"],
            session_id=session,
            seq=seq,
            stopped=stop,
            round_revision=current.get("round_revision", 0) if stop else current_round["revision"],
            round_id=current.get("round_id", "initial") if stop else current_round["round_id"],
            battle_id=change.get("battle_id", ""),
            battle_connection_id=change.get("battle_connection_id", ""),
        )
        atomic_json(root / "roster_control_lease.json", lease)
        atomic_json(root / (robot_id + "_control.json"), value)
    return control(root, robot_id, time.time() if fixed_now is None else fixed_now)


def matching_telemetry(root, robot_id, revision=None, round_context=None):
    robot_config(robot_id)
    selected = selection(root)
    note = publications.scope_value(root, ("native_telemetry", robot_id),
                                    lambda: read_json(Path(root) / (robot_id + ".json")))
    match = (
        selected["robot_id"] == robot_id
        and note.get("robot_id") == robot_id
        and note.get("selection_revision") == selected["revision"]
        and (revision is None or revision == selected["revision"])
    )
    current_round = rounds.current(root) if round_context is None else round_context
    if rounds.reset_required(current_round):
        match = (match and integer(note.get("round_revision"))
                 and note["round_revision"] == current_round["revision"]
                 and note.get("round_id") == current_round["round_id"])
    return selected, note, match


def matching_battery(root, value, profile):
    actual = battery.validate_snapshot(value, profile)
    return actual if rounds.matches_battery(root, actual) else None


@api_view
def round_snapshot(root, robot_id, now=None):
    robot_config(robot_id)
    with CONTROL_LOCK:
        now = time.time() if now is None else now
        # Recovery can publish a newer round. Finish it before taking the
        # snapshot's round context so an old ACK cannot accompany a new robot.
        selection(root)
        current = rounds.current(root)
        selected, note, match = matching_telemetry(root, robot_id, round_context=current)
        error = ""
        if (match and number(note.get("updated_at")) is not None
                and 0 <= now - note["updated_at"] < 2
                and type(note.get("round_revision")) is int
                and note.get("round_revision") == current["revision"]
                and note.get("round_id") == current["round_id"]
                and isinstance(note.get("round_error"), str)):
            error = note["round_error"]
        value = dict(
            robot_id=robot_id, selection_revision=selected["revision"],
            selected=selected["robot_id"] == robot_id,
            round_revision=current["revision"], round_id=current["round_id"],
            round_number=current["revision"] + 1, updated_at=current["updated_at"],
            applied=rounds.acknowledgment(
                root, current, robot_ids=[robot["id"] for robot in catalogue()["robots"]]
            ), error=error,
            debug_edit_lock=debug_edit_lock(root, now),
        )
        if rounds.reset_required(current):
            value.update(reset_version=1, physics_reset_required=True)
        return value


@api_view
def start_round(root, change, now=None):
    fields = {"robot_id", "selection_revision", "expected_round_revision",
              "expected_battery_revision", "round_id", "sent_at"}
    if not isinstance(change, dict) or set(change) != fields:
        raise ValueError("Unknown or missing new-round fields")
    robot = robot_config(change["robot_id"])
    if any(not integer(change[key]) for key in (
        "selection_revision", "expected_round_revision", "expected_battery_revision"
    )):
        raise ValueError("Invalid new-round revision")
    try:
        if not isinstance(change["round_id"], str):
            raise ValueError()
        uuid.UUID(change["round_id"])
    except (ValueError, TypeError, AttributeError) as error:
        raise ValueError("Invalid new-round transaction UUID") from error
    with CONTROL_LOCK:
        now = time.time() if now is None else now
        sent = number(change["sent_at"])
        if sent is None or not -.25 <= now - sent <= 3:
            raise ValueError("Expired new-round timestamp")
        selected = selection(root)
        if (selected["robot_id"] != robot["id"]
                or selected["revision"] != change["selection_revision"]):
            raise ValueError("Robot selection is no longer current")
        require_debug_editable(root, now)
        current = rounds.current(root)
        if current["round_id"] == change["round_id"]:
            if any(current.get(key) != expected for key, expected in (
                ("robot_id", robot["id"]),
                ("selection_revision", change["selection_revision"]),
                ("battery_revision", change["expected_battery_revision"]),
            )):
                raise ValueError("New-round UUID was reused with different context")
            return round_snapshot(root, robot["id"], now)
        if change["round_id"] in current.get("previous_round_ids", []):
            raise ValueError("A retired round transaction UUID cannot be reused")
        if current["revision"] != change["expected_round_revision"]:
            raise ValueError("Round changed; reload before starting another round")
        profile = battery.read_profile(root, robot["id"])
        if profile["revision"] != change["expected_battery_revision"]:
            raise ValueError("Battery parameters changed; reload before starting a round")
        if current["revision"] >= 9007199254740991:
            raise ValueError("Round revision limit reached")
        close_owner(root, now)
        debug_scene.invalidate(root, now)
        atomic_json(Path(root) / "roster_round.json", dict(
            revision=current["revision"] + 1, round_id=change["round_id"],
            updated_at=now, robot_id=robot["id"],
            selection_revision=selected["revision"], battery_revision=profile["revision"],
            reset_version=1, physics_reset_required=True,
            previous_round_ids=(current.get("previous_round_ids", [])
                                + ([current["round_id"]] if current["revision"] else []))[-256:],
        ))
        return round_snapshot(root, robot["id"], now)


@api_view
def battery_snapshot(root, robot_id, now=None):
    robot_config(robot_id)
    with CONTROL_LOCK:
        now = time.time() if now is None else now
        profile = battery.read_profile(root, robot_id)
        selected, note, match = matching_telemetry(root, robot_id)
        applied = None
        if (match and note.get("state") == "running" and not note.get("physics_error")
                and number(note.get("updated_at")) is not None
                and 0 <= now - note["updated_at"] < 2):
            applied = matching_battery(root, note.get("battery"), profile)
        document = battery.defaults_document()
        reference = profile.get("mass_reference") or document["robots"][robot_id]
        return dict(
            robot_id=robot_id, selection_revision=selected["revision"],
            selected=selected["robot_id"] == robot_id,
            battery_revision=profile["revision"], battery_id=profile["battery_id"],
            updated_at=profile["updated_at"], requested=profile["values"],
            defaults=profile.get("default_values", document["defaults"]), limits=document["limits"],
            startup_energy_wh=document["startup_energy_wh"],
            reference_total_mass_kg=reference["reference_total_mass_kg"],
            reference_battery_mass_kg=reference["reference_battery_mass_kg"],
            applied=applied, debug_edit_lock=debug_edit_lock(root, now),
        )


@api_view
def update_battery(root, change, now=None):
    """Apply battery parameters without changing native-owned stored charge."""
    fields = {"robot_id", "selection_revision", "expected_battery_revision",
              "battery_id", "sent_at", "values"}
    if not isinstance(change, dict) or set(change) != fields:
        raise ValueError("Unknown or missing battery fields")
    robot = robot_config(change["robot_id"])
    if not integer(change["selection_revision"]) or not integer(change["expected_battery_revision"]):
        raise ValueError("Invalid battery revision")
    try:
        if not isinstance(change["battery_id"], str):
            raise ValueError()
        uuid.UUID(change["battery_id"])
    except (ValueError, AttributeError, TypeError) as error:
        raise ValueError("Invalid battery transaction UUID") from error
    values = battery.validate_values(change["values"])
    with CONTROL_LOCK:
        now = time.time() if now is None else now
        sent = number(change["sent_at"])
        if sent is None or not -.25 <= now - sent <= 3:
            raise ValueError("Expired battery timestamp")
        selected = selection(root)
        if (robot["id"] != selected["robot_id"]
                or change["selection_revision"] != selected["revision"]):
            raise ValueError("Robot selection is no longer current")
        require_debug_editable(root, now)
        if rounds.pending(
            root, robot_ids=[robot["id"] for robot in catalogue()["robots"]]
        ):
            raise ValueError("Wait for the new round before changing battery parameters")
        current = battery.read_profile(root, robot["id"])
        if current["battery_id"] == change["battery_id"]:
            if current["values"] != values:
                raise ValueError("Battery transaction UUID was reused with different values")
            return battery_snapshot(root, robot["id"], now)
        if current["revision"] != change["expected_battery_revision"]:
            raise ValueError("Battery changed; reload before applying parameters")
        if current["revision"] >= 9007199254740991:
            raise ValueError("Battery revision limit reached")
        fence_expired_operation(root, now)
        atomic_json(Path(root) / (robot["id"] + "_battery.json"), dict(
            robot_id=robot["id"], revision=current["revision"] + 1,
            battery_id=change["battery_id"], updated_at=now, values=values,
        ))
        return battery_snapshot(root, robot["id"], now)


@api_view
def tuning_snapshot(root, robot_id):
    robot = robot_config(robot_id)
    saved = tuning.read_tuning(root, robot)
    selected, note, match = matching_telemetry(root, robot_id)
    actual = None
    try:
        telemetry_fresh = (
            0 <= time.time() - (Path(root) / (robot_id + ".json")).stat().st_mtime < 5
        )
        if (
            match
            and telemetry_fresh
            and note.get("state") == "running"
            and not note.get("physics_error")
            and integer(note.get("tuning_revision"))
        ):
            actual = dict(
                tuning_revision=note["tuning_revision"],
                tuning_id=str(note.get("tuning_id", "")),
                tuning_error=str(note.get("tuning_error") or ""),
                values=tuning.validate_values(robot, note.get("applied_tuning")),
            )
    except (OSError, ValueError):
        pass
    return dict(
        robot_id=robot_id,
        selection_revision=selected["revision"],
        selected=selected["robot_id"] == robot_id,
        tuning_revision=saved["revision"],
        tuning_id=saved["tuning_id"],
        updated_at=saved["updated_at"],
        requested=saved["values"],
        defaults=tuning.defaults_for(robot),
        limits=tuning.LIMITS,
        actual=actual,
        debug_edit_lock=debug_edit_lock(root),
    )


def validated_debug_scene(root, value, now):
    if not isinstance(value, dict):
        return telemetry_value(value)
    result = telemetry_value(value)
    health = result.pop("target_health", None)
    if health is not None:
        try:
            current = rounds.current(root)
            identities = [robot["id"] for robot in catalogue()["robots"]]
            actual = damage.validate_snapshot(health, current, identities, now,
                                             robot_configs={r["id"]: r for r in catalogue()["robots"]},
                                             target_robot_id="pussycat")
            if actual is not None and rounds.acknowledgment(root, current, robot_ids=identities) is not None:
                result["target_health"] = actual
        except ValueError:
            pass
    return result


@api_view
def scene_snapshot(root, robot_id, now=None):
    robot_config(robot_id)
    now = time.time() if now is None else now
    selected, note, match = matching_telemetry(root, robot_id)
    value = debug_scene.snapshot(root, selected, robot_id, now)
    try:
        fresh = 0 <= now - (Path(root) / (robot_id + ".json")).stat().st_mtime < 5
    except OSError:
        fresh = False
    value["actual"] = (
        validated_debug_scene(root, note.get("debug_scene"), now)
        if match
        and fresh
        and note.get("state") == "running"
        and not note.get("physics_error")
        else None
    )
    return value


@api_view
def update_scene(root, change, now=None):
    if not isinstance(change, dict):
        raise ValueError("Invalid debug scene request")
    robot_config(change.get("robot_id"))
    with CONTROL_LOCK:
        now = time.time() if now is None else now
        selected = selection(root)
        if change.get("enabled") is True:
            current_round = rounds.current(root)
            rounds.validate_context(current_round, change, change.get("sent_at"))
            if rounds.pending(root, robot_ids=[robot["id"] for robot in catalogue()["robots"]]):
                raise ValueError("Wait for the new round before enabling the test scene")
            change = change | {"round_revision": current_round["revision"], "round_id": current_round["round_id"]}
        else:
            current_scene = debug_scene.read_scene(root)
            change = change | {"round_revision": current_scene["round_revision"], "round_id": current_scene["round_id"]}
        debug_scene.update(
            root, change, selected, now,
            ensure_change_allowed=lambda: require_debug_editable(root, now),
            before_change=lambda: fence_expired_operation(root, now),
        )
        return scene_snapshot(root, change["robot_id"], now)


@api_view
def update_tuning(root, change, now=None):
    if not isinstance(change, dict) or set(change) != {
        "robot_id",
        "selection_revision",
        "expected_tuning_revision",
        "tuning_id",
        "sent_at",
        "values",
    }:
        raise ValueError("Unknown or missing tuning fields")
    robot = robot_config(change["robot_id"])
    if not integer(change["selection_revision"]) or not integer(
        change["expected_tuning_revision"]
    ):
        raise ValueError("Invalid tuning revision")
    try:
        if not isinstance(change["tuning_id"], str):
            raise ValueError()
        uuid.UUID(change["tuning_id"])
    except (ValueError, TypeError, AttributeError) as error:
        raise ValueError("Invalid tuning transaction UUID") from error
    sent = number(change["sent_at"])
    values = tuning.validate_values(robot, change["values"])
    with CONTROL_LOCK:
        now = time.time() if now is None else now
        if sent is None or not -0.25 <= now - sent <= 3:
            raise ValueError("Expired tuning timestamp")
        selected = selection(root)
        if (
            selected["robot_id"] != robot["id"]
            or selected["revision"] != change["selection_revision"]
        ):
            raise ValueError("Robot selection is no longer current")
        require_debug_editable(root, now)
        current = tuning.read_tuning(root, robot)
        if current["tuning_id"] == change["tuning_id"]:
            if current["values"] != values:
                raise ValueError(
                    "Tuning transaction UUID already used for different values"
                )
            fence_expired_operation(root, now)
            return tuning_snapshot(root, robot["id"])
        if current["revision"] != change["expected_tuning_revision"]:
            raise ValueError(
                "Tuning changed; refresh the saved parameters before applying"
            )
        fence_expired_operation(root, now)
        atomic_json(
            Path(root) / (robot["id"] + "_tuning.json"),
            dict(
                robot_id=robot["id"],
                revision=current["revision"] + 1,
                updated_at=now,
                tuning_id=change["tuning_id"],
                values=values,
            ),
        )
    return tuning_snapshot(root, robot["id"])


@api_view
def read_frame(root, robot_id, revision=None):
    with CONTROL_LOCK:
        return _read_frame(root, robot_id, revision)


def _read_frame(root, robot_id, revision=None):
    selection(root)
    current_round = rounds.current(root)
    selected, _, match = matching_telemetry(root, robot_id, revision, round_context=current_round)
    if not match:
        raise ValueError("Waiting for matching robot selection")
    with (Path(root) / (robot_id + ".jpg")).open("rb") as image:
        body = image.read(FRAME_LIMIT + 1)
        updated = os.fstat(image.fileno()).st_mtime
    minimum_time = max(selected["updated_at"], current_round["updated_at"] if rounds.reset_required(current_round) else 0)
    if not 0 < len(body) <= FRAME_LIMIT or updated < minimum_time:
        raise ValueError("Camera frame belongs to an old selection")
    return body, f"{updated:.9f}", "image/jpeg"


@api_view
def status(root, robot_id, include_frames=False):
    with CONTROL_LOCK:
        return _status(root, robot_id, include_frames)


def _status(root, robot_id, include_frames=False):
    robot = robot_config(robot_id)
    root, now = Path(root), time.time()
    selection(root)
    current_round = rounds.current(root)
    selected, note, match = matching_telemetry(root, robot_id, round_context=current_round)
    minimum_time = max(selected["updated_at"], current_round["updated_at"] if rounds.reset_required(current_round) else 0)
    try:
        info = (root / (robot_id + ".jpg")).stat()
        updated = (
            info.st_mtime
            if match
            and 0 < info.st_size <= FRAME_LIMIT
            and info.st_mtime >= minimum_time
            else None
        )
    except OSError:
        updated = None
    try:
        telemetry_fresh = (
            match and 0 <= now - (root / (robot_id + ".json")).stat().st_mtime < 5
        )
    except OSError:
        telemetry_fresh = False
    fresh = updated is not None and 0 <= now - updated < 5
    stream = dict(
        robot_id=note.get("robot_id"),
        selection_revision=note.get("selection_revision"),
        available=updated is not None,
        updated_at=updated,
        fresh=fresh,
        telemetry_fresh=telemetry_fresh,
        age_seconds=max(0, now - updated) if updated else None,
        state=str(note.get("state", "waiting")) if match else "waiting",
        message=(
            str(note.get("message", "等待 " + robot["name"] + " 实时画面"))
            if match
            else "等待选择对应的模型"
        ),
        source=str(note.get("source", "")),
    )
    for key in (
        "forward",
        "turn",
        "position_x",
        "position_z",
        "heading_deg",
        "weapon_progress",
        "weapon_cycle_count",
        "simulation_seconds",
        "capture_fps",
        "capture_target_fps",
        "width",
        "height",
        "readback_ms",
        "encode_ms",
        "capture_latency_ms",
        "jpeg_bytes",
    ):
        stream[key] = number(note.get(key)) if match else None
    for key in (
        "weapon_busy",
        "weapon_active",
        "weapon_seq",
        "weapon_cycle_count_by_slot",
        "weapon_event_consumed",
        "motor_profile",
        "command_fresh",
        "session_id",
        "tuning_revision",
        "round_revision",
        "round_id",
        "tuning_id",
        "tuning_error",
        "applied_tuning",
        "weapon_base_duration_s",
        "weapon_effective_cycle_duration_s",
        "weapon_progress_by_slot",
        "debug_scene",
        "physics_mode",
        "physics_error",
        "unity_version",
        "collision_simulation",
        "simulation_defaults",
        "arena",
        "visual_demo",
        "physics_fixed_dt_s",
        "body_mass_kg",
        "body_linear_velocity_m_s",
        "body_angular_velocity_rad_s",
        "body_speed_m_s",
        "body_grounded",
        "drive_force_n",
        "drive_torque_nm",
        "weapon_measured_rpm",
        "weapon_actual_angle_deg",
        "weapon_requested_angle_deg",
        "weapon_settling",
    ):
        stream[key] = telemetry_value(note.get(key)) if match else None
    stream["running"] = (
        fresh
        and telemetry_fresh
        and note.get("state") == "running"
        and not note.get("physics_error")
    )
    stream["debug_scene"] = validated_debug_scene(root, stream["debug_scene"], now)
    stream["battery"] = None
    if match and number(note.get("updated_at")) is not None and 0 <= now - note["updated_at"] < 2:
        stream["battery"] = matching_battery(
            root, note.get("battery"), battery.read_profile(root, robot_id)
        )
    if include_frames and updated:
        try:
            body, _, kind = read_frame(root, robot_id, selected["revision"])
            stream["image_url"] = (
                "data:" + kind + ";base64," + base64.b64encode(body).decode("ascii")
            )
        except (OSError, ValueError):
            pass
    return dict(
        robot_id=robot_id,
        server_time=now,
        selection=selected,
        control=control(root, robot_id, now),
        debug_edit_lock=debug_edit_lock(root),
        streams={robot_id: stream},
        round=round_snapshot(root, robot_id, now),
    )


@api_view
def roster_snapshot(root, locale="zh"):
    value = catalogue()
    shown = publications.public_visibility(root)
    deleted = set(shown["deleted_robot_ids"])
    robots = [dict(robot, deleted=robot["id"] in deleted) if robot.get("custom") else robot for robot in value["robots"]]
    if any(robot.get("custom") for robot in robots):
        designs = {document["robot_id"]:document["design"] for document in publications.ready_documents(root)}
        robots = [part_presentation.present_robot(robot, designs[robot["id"]], locale=locale)
                  if robot.get("custom") and robot["id"] in designs else robot for robot in robots]
    if locale == "en":
        robots = [ui_locale.present_robot(robot, locale) for robot in robots]
    return value | {"robots": robots, "custom_visibility": shown,
                    "server_time": time.time(), "selection": selection(root)}


def requested_robot(query, allow_only=False):
    values = query.get("robot")
    if values is None and allow_only:
        values = query.get("only")
    return values[0] if values else catalogue()["default_robot"]


@api_view
def _selected_revision(root):
    return selection(root)["revision"]


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    data_root = DATA_ROOT

    def respond(self, code, body, kind, headers=None):
        self.send_response(code)
        self.send_header("Content-Type", kind)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("X-Content-Type-Options", "nosniff")
        for key, value in (headers or {}).items():
            self.send_header(key, value)
        self.end_headers()
        try:
            self.wfile.write(body)
        except (BrokenPipeError, ConnectionResetError):
            pass

    def json_response(self, code, value):
        return self.respond(
            code, json.dumps(value, allow_nan=False).encode(), "application/json"
        )

    def stream_frames(self, robot_id, fps, revision):
        try:
            read_frame(self.data_root, robot_id, revision)
        except (OSError, ValueError):
            return self.respond(503, b"Matching camera unavailable", "text/plain")
        self.send_response(200)
        self.send_header(
            "Content-Type", "multipart/x-mixed-replace; boundary=robot-frame"
        )
        self.send_header("X-Robot-ID", robot_id)
        self.send_header("X-Selection-Revision", str(revision))
        self.send_header("Cache-Control", "no-store")
        self.send_header("Connection", "close")
        self.end_headers()
        self.close_connection = True
        previous, next_frame, last_change = None, 0, time.monotonic()
        try:
            while True:
                now = time.monotonic()
                if now < next_frame:
                    time.sleep(min(next_frame - now, 0.01))
                    continue
                next_frame = now + 1 / fps
                body, version, kind = read_frame(self.data_root, robot_id, revision)
                if version == previous:
                    if now - last_change > 10:
                        return
                    time.sleep(0.005)
                    continue
                previous, last_change = version, now
                header = (
                    "--robot-frame\r\nContent-Type: "
                    + kind
                    + "\r\nContent-Length: "
                    + str(len(body))
                    + "\r\nX-Frame-Updated-At: "
                    + version
                    + "\r\n\r\n"
                ).encode("ascii")
                self.wfile.write(header + body + b"\r\n")
                self.wfile.flush()
        except (OSError, ValueError):
            return

    def do_GET(self):
        parsed = urlsplit(self.path)
        query = parse_qs(parsed.query)
        try:
            if parsed.path == "/api/robots":
                return self.json_response(200, roster_snapshot(self.data_root))
            if parsed.path == "/api/status":
                robot_id = requested_robot(query, allow_only=True)
                return self.json_response(
                    200, status(self.data_root, robot_id, query.get("frames") == ["1"])
                )
            if parsed.path == "/api/tuning":
                robot_id = requested_robot(query)
                return self.json_response(
                    200, tuning_snapshot(self.data_root, robot_id)
                )
            if parsed.path == "/api/battery":
                robot_id = requested_robot(query)
                return self.json_response(200, battery_snapshot(self.data_root, robot_id))
            if parsed.path == "/api/round":
                robot_id = requested_robot(query)
                return self.json_response(200, round_snapshot(self.data_root, robot_id))
            if parsed.path == "/api/wars":
                robot_id = requested_robot(query)
                return self.json_response(200, wars_snapshot(self.data_root, robot_id))
            if parsed.path == "/api/debug-scene":
                robot_id = requested_robot(query)
                return self.json_response(200, scene_snapshot(self.data_root, robot_id))
            match = re.fullmatch(r"/(frame|stream)/([a-z0-9_]+)", parsed.path)
            if match:
                kind, robot_id = match.groups()
                robot_config(robot_id)
                revision = int(
                    query.get(
                        "selection_revision", [_selected_revision(self.data_root)]
                    )[0]
                )
                if kind == "frame":
                    try:
                        body, version, mime = read_frame(
                            self.data_root, robot_id, revision
                        )
                        return self.respond(
                            200,
                            body,
                            mime,
                            {
                                "X-Frame-Updated-At": version,
                                "X-Robot-ID": robot_id,
                                "X-Selection-Revision": str(revision),
                            },
                        )
                    except (OSError, ValueError):
                        return self.respond(
                            503, b"Matching camera unavailable", "text/plain"
                        )
                fps = float(query.get("fps", ["30"])[0])
                if not math.isfinite(fps) or not 1 <= fps <= 30:
                    raise ValueError("Invalid frame rate")
                return self.stream_frames(robot_id, fps, revision)
        except ControlActiveError as error:
            return self.json_response(503, {"error": str(error), "code": getattr(error, "code", "control_active")})
        except (ValueError, TypeError) as error:
            return self.json_response(400, {"error": str(error)})
        return self.respond(404, b"Not found", "text/plain")

    def do_POST(self):
        if self.path not in (
            "/api/control",
            "/api/select",
            "/api/tuning",
            "/api/debug-scene",
            "/api/battery",
            "/api/round",
            "/api/wars",
        ):
            return self.respond(404, b"Not found", "text/plain")
        if self.headers.get("Origin") and urlsplit(
            self.headers["Origin"]
        ).netloc != self.headers.get("Host"):
            return self.json_response(403, {"error": "Origin rejected"})
        try:
            size = int(self.headers.get("Content-Length", "0"))
            if not 0 < size <= 4096:
                raise ValueError("Invalid request size")
            change = json.loads(self.rfile.read(size))
            hook = getattr(self, "on_request_parsed", None)
            if hook is not None:
                try:
                    hook(change)
                except Exception:
                    pass  # Optional recording must never affect control acceptance.
            scope = getattr(self, "mutation_scope", contextlib.nullcontext)
            with scope():
                if self.path == "/api/select":
                    value = select_robot(self.data_root, change)
                elif self.path == "/api/tuning":
                    value = update_tuning(self.data_root, change)
                elif self.path == "/api/debug-scene":
                    value = update_scene(self.data_root, change)
                elif self.path == "/api/battery":
                    value = update_battery(self.data_root, change)
                elif self.path == "/api/round":
                    value = start_round(self.data_root, change)
                elif self.path == "/api/wars":
                    value = update_wars(self.data_root, change)
                else:
                    value = update_control(self.data_root, change)
            return self.json_response(200, value)
        except ControlActiveError as error:
            return self.json_response(409, {"error": str(error), "code": getattr(error, "code", "control_active")})
        except (ValueError, TypeError, OSError) as error:
            return self.json_response(400, {"error": str(error)})
