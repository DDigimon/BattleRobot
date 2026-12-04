"""Bounded asynchronous business-event JSONL storage; never owns game state."""

import base64
from collections import OrderedDict
import datetime as dt
import hashlib
import json
import math
import os
from pathlib import Path
import queue
import re
import threading
import time
import uuid

MAX_BODY_BYTES = 64 * 1024
MAX_BATCH = 32
MAX_SAFE = 9007199254740991
CATEGORIES = frozenset({"clicks", "selections", "operations", "requests", "trajectories"})
CLIENT_EVENTS = frozenset({"click", "select", "change", "view", "key_down", "key_up", "pointer_down", "pointer_up", "start", "stop", "pause", "resume"})
CLIENT_TARGETS = frozenset({"robot_card", "assembly_part", "assembly_option", "assembly_battery", "assembly_scale", "armor_material", "assembly_save", "assembly_publish", "assembly_clear", "assembly_remove", "assembly_confirm", "assembly_step", "assembly_view", "navigation", "drive", "weapon", "power", "round", "debug_parameter", "battery_parameter", "opponent", "algorithm", "battle_start", "battle_pause", "battle_resume", "control_surface"})
CLIENT_DATA_FIELDS = frozenset({"robot_id", "red_robot_id", "part_id", "option_id", "design_id", "instance_id", "selection_revision", "round_id", "round_revision", "match_id", "algorithm", "battery_count", "scale", "material_id", "key", "slot", "enabled", "selected", "forward", "turn", "speed_m_s", "turn_speed_deg_s", "rpm", "grip_force_n", "cycle_speed", "group", "value", "action"})
CLIENT_DATA_FIELDS = CLIENT_DATA_FIELDS | {"parameter", "destination"}
CLIENT_DATA_FIELDS = CLIENT_DATA_FIELDS | {"generation", "data_generation", "phase"}
CLIENT_TARGETS = CLIENT_TARGETS | {"factory_reset"}
REQUEST_ROUTES = frozenset({"/api/control", "/api/select", "/api/tuning", "/api/debug-scene", "/api/battery", "/api/round", "/api/wars", "/api/assembly/designs", "/api/assembly/publish"})
REQUEST_ROUTES = REQUEST_ROUTES | {"/api/assembly/robots/visibility"}
REQUEST_ROUTES = REQUEST_ROUTES | {"/api/reset"}
TRAJECTORY_FIELDS = frozenset({"schema_version", "event", "recorded_at", "updated_at", "native_updated_at", "native_pid", "match_id", "algorithm", "side", "robot_id", "selection_revision", "round_revision", "round_id", "phase", "manual_paused", "terminal", "position", "heading_deg", "hp", "max_hp", "remaining_wh", "capacity_wh", "ai_running", "ai_intent", "ai_state", "source", "measured", "previous_phase", "previous_manual_paused", "velocity_m_s", "speed_m_s", "delta_seconds", "yaw_rate_deg_s", "velocity_source"})
TRAJECTORY_FIELDS = TRAJECTORY_FIELDS | {"generation", "data_generation"}
_ENUMS = {
    "phase": {"idle", "running", "complete", "error"},
    "parameter": {"drive_speed_m_s", "turn_speed_deg_s", "weapon_rpm", "weapon_cycle_speed", "weapon_grip_force_n", "voltage_v", "capacity_ah", "mass_kg", "position_x", "position_y", "position_z", "rotation_x", "rotation_y", "rotation_z"},
    "destination": {"setting", "play", "wars"},
    "algorithm": {"hybrid", "goap", "hfsm"},
    "material_id": {"aluminum_6061", "steel", "titanium_6_4"},
    "key": {"Q", "W", "E", "R", "ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight", "Escape"},
    "group": {"chassis", "wheels", "weaponQ", "weaponW", "armor", "accessory"},
    "action": {"configure", "start", "manual_pause", "resume", "connect", "pause", "heartbeat", "enable", "disable", "trigger", "remove", "delete", "restore", "clear", "save", "publish", "confirm", "next", "back"},
}


def canonical_uuid(value):
    try:
        return isinstance(value, str) and str(uuid.UUID(value)) == value
    except (ValueError, TypeError, AttributeError):
        return False


def number(value):
    return type(value) in (int, float) and math.isfinite(value)


def integer(value, minimum=0):
    return type(value) is int and minimum <= value <= MAX_SAFE


def token(value, pattern=r"[A-Za-z0-9_-]{1,100}"):
    return isinstance(value, str) and re.fullmatch(pattern, value) is not None


def data_value(key, value):
    if key in _ENUMS:
        return isinstance(value, str) and value in _ENUMS[key]
    if key in {"enabled", "selected", "stop"}:
        return type(value) is bool
    if key in {"design_id", "match_id", "session_id", "request_id", "start_id", "tuning_id", "battery_id", "selection_id", "scene_id", "battle_id", "battle_connection_id"}:
        return canonical_uuid(value)
    if key == "round_id":
        return value == "initial" or canonical_uuid(value)
    if key in {"robot_id", "red_robot_id"}:
        return token(value, r"[a-z][a-z0-9_]{0,100}")
    if key == "part_id":
        return token(value, r"P-[0-9]{4}")
    if key == "option_id":
        return token(value, r"[CWGAT]-[0-9]{3}|weapon:none")
    if key == "instance_id":
        return token(value)
    if key == "sent_at":
        return number(value) and 0 <= value <= MAX_SAFE
    if key.endswith("revision") or key in {"seq", "slot", "battery_count", "count", "reset_seq", "generation", "data_generation", "expected_generation"}:
        return integer(value)
    return number(value) and abs(value) <= 1000000


def encode(value):
    return json.dumps(value, ensure_ascii=False, allow_nan=False, separators=(",", ":")).encode()


def validate_batch(body):
    if (not isinstance(body, dict) or set(body) != {"schema_version", "session_id", "events"}
            or type(body["schema_version"]) is not int or body["schema_version"] != 1
            or not canonical_uuid(body["session_id"]) or not isinstance(body["events"], list)
            or not 1 <= len(body["events"]) <= MAX_BATCH):
        raise ValueError("Invalid activity batch")
    for event in body["events"]:
        if (not isinstance(event, dict) or set(event) != {"event_id", "page_id", "seq", "client_at", "page", "event", "target", "data"}
                or not canonical_uuid(event["event_id"]) or not canonical_uuid(event["page_id"])
                or not integer(event["seq"], 1) or not number(event["client_at"]) or event["client_at"] <= 0
                or not isinstance(event["page"], str) or event["page"] not in {"setting", "play", "wars"}
                or not isinstance(event["event"], str) or event["event"] not in CLIENT_EVENTS
                or not isinstance(event["target"], str) or event["target"] not in CLIENT_TARGETS or not isinstance(event["data"], dict)
                or not set(event["data"]) <= CLIENT_DATA_FIELDS
                or any(not data_value(k, v) for k, v in event["data"].items())):
            raise ValueError("Invalid activity event fields")
    if len(encode(body)) > MAX_BODY_BYTES:
        raise ValueError("Activity batch is too large")
    return body


def request_fields(change):
    """Retain business identifiers and numeric settings, never text or images."""
    if not isinstance(change, dict):
        return {}
    fields = {}
    allowed = CLIENT_DATA_FIELDS | {"seq", "session_id", "request_id", "start_id", "selection_id", "tuning_id", "battery_id", "scene_id", "battle_id", "battle_connection_id", "stop", "reset_seq", "expected_revision", "expected_generation", "expected_connection_revision", "expected_tuning_revision", "expected_battery_revision", "design_revision", "sent_at"}
    for key in allowed & set(change):
        if data_value(key, change[key]):
            fields[key] = change[key]
    for key in ("weapon_seq",):
        value = change.get(key)
        if isinstance(value, list) and len(value) == 4 and all(integer(v) for v in value):
            fields[key] = list(value)
    values = change.get("values")
    if isinstance(values, dict):
        settings = {}
        for key in {"voltage_v", "capacity_ah", "mass_kg", "drive_speed_m_s", "turn_speed_deg_s"} & set(values):
            if number(values[key]) and abs(values[key]) <= 1000000:
                settings[key] = values[key]
        for key in {"weapon_rpm", "weapon_cycle_speed", "weapon_grip_force_n"} & set(values):
            value = values[key]
            if isinstance(value, list) and len(value) == 4 and all(number(v) and abs(v) <= 1000000 for v in value):
                settings[key] = list(value)
        fields["values"] = settings
    design = change.get("design")
    if isinstance(design, dict):
        parts = []
        for row in design.get("instances", [])[:128] if isinstance(design.get("instances"), list) else []:
            if isinstance(row, dict) and data_value("part_id", row.get("part_id")):
                clean = {"part_id": row["part_id"]}
                if data_value("scale", row.get("scale")):
                    clean["scale"] = row["scale"]
                if data_value("material_id", row.get("armor_material")):
                    clean["armor_material"] = row["armor_material"]
                parts.append(clean)
        fields["parts"] = parts
        if isinstance(design.get("battery"), dict) and integer(design["battery"].get("count"), 1):
            fields["battery_count"] = design["battery"]["count"]
    return fields


class ActivityStore:
    def __init__(self, root=None, *, queue_size=4096, recent_size=8192, clock=time.time):
        self.root = Path(root).absolute() if root is not None else None
        self.clock = clock
        self.session_id = str(uuid.uuid4())
        self._queue = queue.Queue(maxsize=queue_size)
        self._recent_size = recent_size
        self._recent = OrderedDict()
        self._pending = set()
        self._lock = threading.Lock()
        self._stop = threading.Event()
        self._thread = None
        self._written = self._dropped = self._duplicates = 0
        self._error = ""
        self._ready = False

    def start(self):
        if self.root is not None and self._thread is None:
            self._thread = threading.Thread(target=self._run, name="activity-jsonl-writer", daemon=True)
            self._thread.start()
        return self

    def close(self, timeout=3):
        self._stop.set()
        if self._thread is not None:
            self._thread.join(timeout)
            if self._thread.is_alive():
                self.note_error("Activity writer did not stop within timeout")
                return False
        return True

    def note_error(self, error):
        with self._lock:
            self._dropped += 1
            self._error = str(error)

    def status(self):
        with self._lock:
            return dict(enabled=self.root is not None, root=str(self.root) if self.root is not None else None,
                        ready=self._ready, queue_depth=self._queue.qsize(), written=self._written,
                        dropped=self._dropped, duplicates=self._duplicates, error=self._error,
                        writer_running=self._thread is not None and self._thread.is_alive(),
                        delivery="best_effort_async_bounded_event_id_dedup")

    def _safe(self, relative):
        path = self.root
        if path.is_symlink():
            raise OSError("Activity root is a symlink")
        for name in Path(relative).parts:
            if name in {"..", "."} or Path(name).is_absolute():
                raise ValueError("Invalid activity path")
            path = path / name
            if path.is_symlink():
                raise OSError("Activity path is a symlink")
        return path

    def record(self, category, payload, session_id=None):
        if self.root is None or self._stop.is_set():
            return False
        if category not in CATEGORIES or not isinstance(payload, dict):
            return False
        if category == "trajectories":
            payload = {k: v for k, v in payload.items() if k in TRAJECTORY_FIELDS}
            for key in ("ai_intent", "ai_state"):
                if key in payload and not token(payload[key], r"[A-Za-z0-9_:/.-]{0,96}"):
                    payload.pop(key)
        now = self.clock()
        session = session_id or self.session_id
        if not canonical_uuid(session):
            return False
        record = dict(schema_version=1, record_id=str(uuid.uuid4()), recorded_at=now,
                      category=category, session_id=session, data=payload)
        event_id = payload.get("event_id") if category in {"clicks", "selections", "operations"} else None
        try:
            body = encode(record)
            if len(body) >= MAX_BODY_BYTES:
                raise ValueError("Activity record is too large")
            record = json.loads(body)
            # The queue owns a serialized copy; callers may reuse their objects.
            with self._lock:
                if event_id and (event_id in self._pending or event_id in self._recent):
                    self._duplicates += 1
                    return "duplicate"
                self._queue.put_nowait((record, body, event_id))
                if event_id:
                    self._pending.add(event_id)
            return True
        except (ValueError, TypeError, queue.Full):
            with self._lock:
                self._dropped += 1
            return False

    def enqueue_batch(self, body):
        validate_batch(body)
        accepted = duplicates = dropped = 0
        for event in body["events"]:
            category = "clicks" if event["event"] == "click" else "selections" if event["event"] in {"select", "change"} else "operations"
            result = self.record(category, event, body["session_id"])
            accepted += result is True
            duplicates += result == "duplicate"
            dropped += result is False
        return dict(accepted=accepted, duplicates=duplicates, dropped=dropped,
                    queued=bool(accepted), recording=self.root is not None)

    def record_request(self, route, change, status, epochs=None):
        if self.root is None or route not in REQUEST_ROUTES:
            return
        fields = request_fields(change)
        context = {key:value for key,value in (epochs or {}).items()
                   if key in {"generation", "data_generation"} and integer(value)}
        self.record("requests", dict(operation_id=str(uuid.uuid4()), route=route, accepted=200 <= status < 300,
                    http_status=status, fields=fields, **context), fields.get("session_id") or fields.get("request_id"))

    def _relative(self, record):
        date = dt.datetime.fromtimestamp(record["recorded_at"], dt.timezone.utc).date().isoformat()
        if record["category"] != "trajectories":
            return Path(record["category"]) / date / (record["session_id"] + ".jsonl")
        data = record["data"]
        if (not canonical_uuid(data.get("match_id")) or data.get("algorithm") not in _ENUMS["algorithm"]
                or data.get("side") not in {"blue", "red"} or not data_value("robot_id", data.get("robot_id"))):
            raise ValueError("Invalid trajectory identity")
        return Path("trajectories") / date / data["match_id"] / data["algorithm"] / (data["side"] + "_" + data["robot_id"] + ".jsonl")

    def _remember(self, event_id):
        self._recent[event_id] = None
        self._recent.move_to_end(event_id)
        while len(self._recent) > self._recent_size:
            self._recent.popitem(last=False)

    def _recover(self):
        # Bounded recent-tail recovery helps normal keepalive retries after a
        # restart. Older retries may be written again beyond this window.
        recovered = []
        for category in ("clicks", "selections", "operations"):
            for path in sorted(self.root.glob(category + "/*/*.jsonl"), reverse=True)[:32]:
                path = self._safe(path.relative_to(self.root))
                with path.open("rb") as stream:
                    stream.seek(max(0, path.stat().st_size - 65536))
                    for line in stream.read(65536).splitlines():
                        try:
                            event_id = json.loads(line).get("data", {}).get("event_id")
                            if canonical_uuid(event_id):
                                recovered.append(event_id)
                        except (ValueError, AttributeError):
                            continue
        return recovered[-self._recent_size:]

    def _run(self):
        try:
            self._safe("").mkdir(parents=True, exist_ok=True)
            recovered = self._recover()
            with self._lock:
                for event_id in recovered:
                    self._remember(event_id)
                self._ready = True
        except (OSError, ValueError) as error:
            with self._lock:
                self._error = str(error)
        while not self._stop.is_set() or not self._queue.empty():
            try:
                record, body, event_id = self._queue.get(timeout=.1)
            except queue.Empty:
                continue
            try:
                with self._lock:
                    duplicate = bool(event_id and event_id in self._recent)
                if duplicate:
                    with self._lock:
                        self._duplicates += 1
                else:
                    path = self._safe(self._relative(record))
                    path.parent.mkdir(parents=True, exist_ok=True)
                    with path.open("ab") as stream:
                        stream.write(body + b"\n")
                        stream.flush()
                    with self._lock:
                        self._written += 1
                        if event_id:
                            self._remember(event_id)
            except (OSError, ValueError, OverflowError) as error:
                with self._lock:
                    self._dropped += 1
                    self._error = str(error)
            finally:
                with self._lock:
                    self._pending.discard(event_id)
                self._queue.task_done()

    def records(self, query):
        if set(query) - {"category", "date", "session_id", "match_id", "limit", "cursor"} or any(len(v) != 1 for v in query.values()):
            raise ValueError("Invalid activity record filters")
        args = {k: v[0] for k, v in query.items()}
        category = args.get("category")
        date = args.get("date", dt.datetime.fromtimestamp(self.clock(), dt.timezone.utc).date().isoformat())
        if category not in CATEGORIES or not re.fullmatch(r"\d{4}-\d{2}-\d{2}", date):
            raise ValueError("Invalid activity category or date")
        dt.date.fromisoformat(date)
        for key in ("session_id", "match_id"):
            if key in args and not canonical_uuid(args[key]):
                raise ValueError("Invalid activity record identity")
        limit = int(args.get("limit", "100"))
        if not 1 <= limit <= 200:
            raise ValueError("Activity record limit must be 1–200")
        if self.root is None:
            return dict(records=[], next_cursor=None, scan_limited=False)
        directory = self._safe(Path(category) / date)
        files = []
        visited = 0
        def collect(parent, depth):
            nonlocal visited
            if not parent.exists():
                return
            with os.scandir(parent) as entries:
                for entry in entries:
                    visited += 1
                    if visited > 4096 or len(files) >= 2048:
                        break
                    if entry.is_symlink():
                        continue
                    if entry.is_file(follow_symlinks=False) and entry.name.endswith(".jsonl"):
                        files.append(Path(entry.path))
                    elif depth and entry.is_dir(follow_symlinks=False):
                        collect(Path(entry.path), depth - 1)
        if category != "trajectories" and "session_id" in args:
            path = self._safe(Path(category) / date / (args["session_id"] + ".jsonl"))
            if path.is_file():
                files.append(path)
        else:
            if category == "trajectories" and "match_id" in args:
                directory = self._safe(Path(category) / date / args["match_id"])
            collect(directory, (1 if "match_id" in args else 2) if category == "trajectories" else 0)
        files.sort()
        scope = hashlib.sha256(encode({k: v for k, v in args.items() if k not in {"cursor", "limit"}})).hexdigest()
        file_index = offset = 0
        if "cursor" in args:
            if len(args["cursor"]) > 2048:
                raise ValueError("Invalid activity cursor")
            try:
                cursor = json.loads(base64.urlsafe_b64decode(args["cursor"].encode()))
                if set(cursor) != {"scope", "file", "offset"} or cursor["scope"] != scope or not integer(cursor["offset"]):
                    raise ValueError("Invalid activity cursor")
                file_index = [p.relative_to(self.root).as_posix() for p in files].index(cursor["file"])
                offset = cursor["offset"]
            except (ValueError, TypeError, KeyError):
                raise ValueError("Invalid activity cursor") from None
        rows = []
        scanned = count = 0
        while file_index < len(files):
            path = self._safe(files[file_index].relative_to(self.root))
            with path.open("rb") as stream:
                stream.seek(offset)
                while count < 4096 and scanned < 2 * 1024 * 1024 and len(rows) < limit:
                    line = stream.readline(MAX_BODY_BYTES + 1)
                    if not line:
                        break
                    offset = stream.tell()
                    scanned += len(line)
                    count += 1
                    if len(line) > MAX_BODY_BYTES:
                        continue
                    try:
                        row = json.loads(line)
                        payload = row.get("data", {})
                        matches = {payload.get("match_id"), payload.get("data", {}).get("match_id"),
                                   payload.get("fields", {}).get("match_id"), payload.get("fields", {}).get("battle_id")}
                        if ("session_id" not in args or row.get("session_id") == args["session_id"]) and ("match_id" not in args or args["match_id"] in matches):
                            rows.append(row)
                    except (ValueError, AttributeError):
                        continue
                more = bool(stream.read(1))
            if more:
                break
            file_index += 1
            offset = 0
            if len(rows) >= limit or count >= 4096 or scanned >= 2 * 1024 * 1024:
                break
        cursor = None
        if file_index < len(files):
            cursor = base64.urlsafe_b64encode(encode(dict(scope=scope, file=files[file_index].relative_to(self.root).as_posix(), offset=offset))).decode()
        return dict(records=rows, next_cursor=cursor, scan_limited=visited > 4096 or len(files) >= 2048 or count >= 4096 or scanned >= 2 * 1024 * 1024)
