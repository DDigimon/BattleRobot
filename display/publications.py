"""Immutable, file-checked custom robots; Native alone confirms playability.

Publishing never selects a robot, starts a round, writes HP, or credits energy.
The registry is append-only. A saved revision receives a distinct robot ID, so
editing a recipe cannot replace a machine already participating in a match.
"""

import base64
import contextlib
import fcntl
import hashlib
import json
import math
import os
from pathlib import Path
import re
import stat
import struct
import tempfile
import threading
import time
import uuid
import zlib


BASE = Path(__file__).resolve().parent
RUNTIME_CATALOGUE_PATH = BASE / "assembly_runtime_catalogue.json"
GEOMETRY_PATH = BASE / "assembly_parts_runtime.json"
MAX_BODY_BYTES = 1024 * 1024
MAX_THUMBNAIL_BYTES = 512 * 1024
MAX_ROBOTS = 96
MAX_VISIBILITY_REQUESTS = 256
_LOCK = threading.RLock()
_CACHE = {}
_ARTIFACT_CACHE = {}
_ARTIFACT_LOCK = threading.Lock()
_READ_SCOPE = threading.local()
_IDENTITY = re.compile(r"custom_([0-9a-f]{32})_v([1-9][0-9]{0,3})")
_SHA = re.compile(r"[0-9a-f]{64}")


class ConflictError(ValueError):
    pass


class MissingError(ValueError):
    pass


@contextlib.contextmanager
def read_scope(root):
    """One lazy, consistent view for a short API call, never a stream lifetime."""
    previous = getattr(_READ_SCOPE, "view", None)
    absolute = str(Path(root).absolute())
    if previous is not None and absolute in previous["aliases"]:
        yield
        return
    resolved = str(Path(root).resolve())
    if previous is not None and previous["root"] == resolved:
        previous["aliases"].add(absolute)
        yield
        return
    _READ_SCOPE.view = {"root": resolved, "aliases": {absolute, resolved}, "values": {}}
    try:
        yield
    finally:
        _READ_SCOPE.view = previous


def scope_value(root, key, load):
    view = getattr(_READ_SCOPE, "view", None)
    if view is None or str(Path(root).absolute()) not in view["aliases"]:
        return load()
    if key not in view["values"]:
        view["values"][key] = load()
    return view["values"][key]


def _number(value):
    return type(value) in (int, float) and math.isfinite(value)


def _uuid(value):
    try:
        if not isinstance(value, str) or str(uuid.UUID(value)) != value:
            raise ValueError()
    except (ValueError, TypeError, AttributeError):
        raise ValueError("Invalid design or publication UUID") from None
    return value


def robot_id(design_id, revision):
    _uuid(design_id)
    if type(revision) is not int or not 1 <= revision <= 1000:
        raise ValueError("Invalid saved design revision")
    return "custom_" + uuid.UUID(design_id).hex + "_v" + str(revision)


def _bytes(value):
    return json.dumps(value, ensure_ascii=False, allow_nan=False, sort_keys=True,
                      separators=(",", ":")).encode()


def _read(path, maximum=1024 * 1024):
    path = Path(path)
    if path.is_symlink() or path.stat().st_size > maximum:
        raise ValueError("Invalid custom robot data path or size")
    value = json.loads(path.read_text())
    if not isinstance(value, dict):
        raise ValueError("Invalid custom robot document")
    return value


def _atomic(path, body, immutable=False):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = None
    try:
        with tempfile.NamedTemporaryFile("wb", dir=path.parent, prefix=".pending-", delete=False) as out:
            temporary = Path(out.name)
            out.write(body)
            out.flush()
            os.fsync(out.fileno())
        if immutable:
            os.link(temporary, path)
        else:
            temporary.replace(path)
        fd = os.open(path.parent, os.O_RDONLY)
        try:
            os.fsync(fd)
        finally:
            os.close(fd)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def _directory(root):
    result = Path(root).resolve() / "custom_robots"
    if result.is_symlink():
        raise ValueError("Invalid custom robot directory")
    return result


def registry(root):
    path = _directory(root) / "registry.json"
    if not path.exists():
        return dict(schema_version=1, revision=0, robots=[])
    value = _read(path)
    rows = value.get("robots")
    if (set(value) != {"schema_version", "revision", "robots"}
            or value["schema_version"] != 1 or type(value["revision"]) is not int
            or not isinstance(rows, list) or len(rows) > MAX_ROBOTS or value["revision"] != len(rows)):
        raise ValueError("Invalid custom robot registry")
    ids, requests = set(), set()
    for row in rows:
        if (not isinstance(row, dict) or set(row) != {"robot_id", "design_id", "design_revision", "publication_sha256", "request_id"}
                or row["robot_id"] != robot_id(row["design_id"], row["design_revision"])
                or not _SHA.fullmatch(row["publication_sha256"] or "") or row["robot_id"] in ids):
            raise ValueError("Invalid registered custom robot")
        _uuid(row["request_id"])
        if row["request_id"] in requests:
            raise ValueError("Duplicate publication request identity")
        ids.add(row["robot_id"])
        requests.add(row["request_id"])
    return value


def visibility(root):
    """Selection visibility is independent of append-only Native membership."""
    path = _directory(root) / "visibility.json"
    if path.is_symlink():
        raise ValueError("Invalid custom robot visibility path")
    if not path.exists():
        return dict(schema_version=1, revision=0, deleted_robot_ids=[], requests=[], updated_at=0)
    value = _read(path)
    if (set(value) != {"schema_version", "revision", "deleted_robot_ids", "requests", "updated_at"}
            or type(value["schema_version"]) is not int or value["schema_version"] != 1
            or type(value["revision"]) is not int or not 0 <= value["revision"] <= 9007199254740991
            or not _number(value["updated_at"]) or value["updated_at"] < 0
            or not isinstance(value["deleted_robot_ids"], list)
            or not isinstance(value["requests"], list) or len(value["requests"]) > MAX_VISIBILITY_REQUESTS):
        raise ValueError("Invalid custom robot visibility state")
    known = {row["robot_id"] for row in registry(root)["robots"]}
    deleted, requests = value["deleted_robot_ids"], value["requests"]
    if (any(not isinstance(identity, str) or identity not in known for identity in deleted)
            or len(deleted) != len(set(deleted))):
        raise ValueError("Invalid deleted custom robot identity")
    request_ids = set()
    for row in requests:
        if (not isinstance(row, dict) or set(row) != {"request_id", "fingerprint"}
                or not isinstance(row.get("fingerprint"), str) or not _SHA.fullmatch(row["fingerprint"])):
            raise ValueError("Invalid custom robot visibility journal")
        _uuid(row["request_id"])
        if row["request_id"] in request_ids:
            raise ValueError("Duplicate visibility request identity")
        request_ids.add(row["request_id"])
    return value


def public_visibility(root):
    value = visibility(root)
    return {key: value[key] for key in ("revision", "deleted_robot_ids")}


def require_visible(root, identity):
    if not isinstance(identity, str) or not _IDENTITY.fullmatch(identity):
        return
    if identity in visibility(root)["deleted_robot_ids"]:
        raise ConflictError("This custom robot was deleted; restore it before choosing it")


def artifact(root, entry):
    identity = entry.get("robot_id", "")
    if not isinstance(identity, str) or not _IDENTITY.fullmatch(identity):
        raise ValueError("Invalid custom robot identity")
    path = _directory(root) / (identity + ".json")
    metadata = path.lstat()
    if not stat.S_ISREG(metadata.st_mode) or metadata.st_size > 256 * 1024:
        raise ValueError("Invalid custom robot snapshot")
    expected = entry["publication_sha256"]
    if not isinstance(expected, str) or not _SHA.fullmatch(expected):
        raise ValueError("Invalid custom robot snapshot digest")
    def key(info):
        return (str(path), info.st_dev, info.st_ino, info.st_mtime_ns,
                info.st_ctime_ns, info.st_size, expected)
    cache_key = key(metadata)
    with _ARTIFACT_LOCK:
        body = _ARTIFACT_CACHE.get(cache_key)
    if body is None:
        body = path.read_bytes()
        if hashlib.sha256(body).hexdigest() != expected or key(path.lstat()) != cache_key:
            raise ValueError("Custom robot snapshot changed")
    # Parsing verified immutable bytes gives every caller an isolated object;
    # no mutable nested dictionary is shared with another request or cache hit.
    value = json.loads(body)
    if (not isinstance(value, dict) or value.get("schema_version") != 1
            or value.get("robot_id") != identity
            or value.get("design_id") != entry["design_id"]
            or value.get("design_revision") != entry["design_revision"]
            or not isinstance(value.get("robot"), dict) or value["robot"].get("id") != identity
            or not _SHA.fullmatch(value.get("parts_revision", ""))):
        raise ValueError("Invalid custom robot snapshot identity")
    with _ARTIFACT_LOCK:
        if cache_key not in _ARTIFACT_CACHE:
            # Only immutable, verified snapshots are cached. Mutable registry,
            # Native ACK and running PID documents are always read afresh.
            if len(_ARTIFACT_CACHE) >= MAX_ROBOTS * 4:
                _ARTIFACT_CACHE.clear()
            for previous in [k for k in _ARTIFACT_CACHE if k[0] == str(path) and k != cache_key]:
                del _ARTIFACT_CACHE[previous]
            _ARTIFACT_CACHE[cache_key] = body
    return value


def _ack_context(root, registered=None):
    try:
        registered = registry(root) if registered is None else registered
        note = _read(_directory(root) / "native.json")
        running = _read(Path(root) / "roster_runtime.json", 2 * 1024 * 1024)
        if (note.get("schema_version") != 1 or type(note.get("pid")) is not int
                or note["pid"] <= 0 or type(running.get("pid")) is not int
                or note["pid"] != running.get("pid")
                or type(note.get("registry_revision")) is not int
                or not 0 <= note["registry_revision"] <= registered["revision"]
                or not isinstance(note.get("robots"), list)):
            return None
        revisions = {row["robot_id"]: i + 1 for i, row in enumerate(registered["robots"])}
        acknowledgments = {}
        for row in note["robots"]:
            if (isinstance(row, dict) and isinstance(row.get("robot_id"), str)
                    and isinstance(row.get("publication_sha256"), str)):
                acknowledgments.setdefault((row["robot_id"], row["publication_sha256"]), []).append(row)
        return note, revisions, acknowledgments
    except (OSError, ValueError, KeyError, TypeError):
        return None


def _acknowledged(root, document, entry, context=None):
    try:
        context = _ack_context(root) if context is None else context
        if context is None:
            return None
        note, revisions, acknowledgments = context
        if (note.get("parts_revision") != document["parts_revision"]
                or not revisions[entry["robot_id"]] <= note["registry_revision"]):
            return None
        matches = acknowledgments.get((entry["robot_id"], entry["publication_sha256"]), [])
        return matches[0] if len(matches) == 1 and isinstance(matches[0].get("error"), str) else None
    except (OSError, ValueError, KeyError, TypeError):
        return None


def _registration_context(root):
    def load():
        registered = registry(root)
        return registered, _ack_context(root, registered) if registered["robots"] else None
    return scope_value(root, "registration_context", load)


def ready_documents(root):
    result = []
    try:
        registered, context = _registration_context(root)
        entries = registered["robots"]
    except (OSError, ValueError, KeyError, TypeError):
        return result
    if not entries:
        return result
    if context is None:
        return result
    for entry in entries:
        try:
            document = artifact(root, entry)
            ack = _acknowledged(root, document, entry, context)
            if ack is not None and ack.get("state") == "ready" and not ack.get("error"):
                result.append(document)
        except (OSError, ValueError, KeyError, TypeError):
            # A damaged or unfinished custom snapshot cannot remove builtins
            # or turn every other registered machine into an invalid roster.
            continue
    return result


def ready_robots(root):
    return [document["robot"] for document in ready_documents(root)]


def ready_document(root, identity):
    try:
        registered, context = _registration_context(root)
        entry = next((row for row in registered["robots"] if row["robot_id"] == identity), None)
        if entry is not None:
            if context is not None:
                document = artifact(root, entry)
                ack = _acknowledged(root, document, entry, context)
                if ack is not None and ack.get("state") == "ready" and not ack.get("error"):
                    return document
    except (OSError, ValueError, KeyError, TypeError):
        pass
    raise MissingError("Custom robot is not registered by Unity yet")


class PublicationStore:
    def __init__(self, assembly_store, runtime_catalogue_path=RUNTIME_CATALOGUE_PATH,
                 geometry_path=GEOMETRY_PATH):
        self.assembly = assembly_store
        self.data_root = assembly_store.root.parent
        self.root = _directory(self.data_root)
        self.runtime_catalogue_path = Path(runtime_catalogue_path)
        self.geometry_path = Path(geometry_path)

    @contextlib.contextmanager
    def _lock(self):
        with _LOCK:
            if self.root.is_symlink():
                raise ValueError("Invalid custom robot directory")
            self.root.mkdir(parents=True, exist_ok=True)
            with (self.root / ".publish.lock").open("a") as lock:
                fcntl.flock(lock.fileno(), fcntl.LOCK_EX)
                try:
                    yield
                finally:
                    fcntl.flock(lock.fileno(), fcntl.LOCK_UN)

    def metadata(self, catalogue):
        value = _read(self.runtime_catalogue_path, 4 * 1024 * 1024)
        if (value.get("schema_version") != 1 or value.get("catalogue_revision") != catalogue["catalogue_revision"]
                or not _SHA.fullmatch(value.get("parts_revision", ""))
                or not _SHA.fullmatch(value.get("geometry_sha256", ""))
                or not isinstance(value.get("parts"), list)):
            raise ValueError("Playable parts data is unavailable or out of date")
        stat = self.geometry_path.stat()
        key = (str(self.geometry_path), stat.st_ino, stat.st_mtime_ns, stat.st_ctime_ns, stat.st_size)
        digest = _CACHE.get(key)
        if digest is None:
            digest = hashlib.sha256(self.geometry_path.read_bytes()).hexdigest()
            _CACHE[key] = digest
        if digest != value["geometry_sha256"]:
            raise ValueError("Playable mesh data changed")
        parts = {part["part_id"]: part for part in value["parts"]}
        if len(parts) != len(value["parts"]) or set(parts) != set(catalogue["parts"]):
            raise ValueError("Playable parts inventory does not match the workshop")
        return value, parts

    @staticmethod
    def _thumbnail(encoded):
        if not isinstance(encoded, str) or len(encoded) > MAX_THUMBNAIL_BYTES * 4 // 3 + 8:
            raise ValueError("请生成有效的拼装缩略图后再加入列表。")
        try:
            body = base64.b64decode(encoded, validate=True)
        except (ValueError, TypeError):
            raise ValueError("Invalid thumbnail encoding") from None
        if not 45 <= len(body) <= MAX_THUMBNAIL_BYTES or body[:8] != b"\x89PNG\r\n\x1a\n":
            raise ValueError("Thumbnail must be a bounded PNG image")
        position, seen_data, seen_end = 8, False, False
        compressed = []
        width = height = channels = 0
        while position + 12 <= len(body):
            length = struct.unpack_from(">I", body, position)[0]
            kind = body[position + 4:position + 8]
            end = position + 12 + length
            if end > len(body):
                raise ValueError("Invalid PNG chunk size")
            data = body[position + 8:position + 8 + length]
            crc = struct.unpack_from(">I", body, position + 8 + length)[0]
            if zlib.crc32(kind + data) & 0xffffffff != crc:
                raise ValueError("Invalid PNG checksum")
            if position == 8:
                if kind != b"IHDR" or length != 13:
                    raise ValueError("Invalid PNG header")
                width, height = struct.unpack_from(">II", data)
                if not 128 <= width <= 1024 or not 128 <= height <= 768:
                    raise ValueError("Thumbnail dimensions are outside the supported range")
                depth, color, compression, filtering, interlace = data[8:]
                if depth != 8 or color not in {2, 6} or compression or filtering or interlace:
                    raise ValueError("Thumbnail must use non-interlaced 8-bit RGB or RGBA")
                channels = 3 if color == 2 else 4
            elif kind == b"IHDR":
                raise ValueError("Duplicate PNG image header")
            if kind == b"IDAT":
                seen_data = True
                compressed.append(data)
            if kind == b"IEND":
                seen_end = length == 0 and end == len(body)
                break
            position = end
        if not seen_data or not seen_end:
            raise ValueError("Incomplete PNG thumbnail")
        expected = height * (width * channels + 1)
        try:
            decoder = zlib.decompressobj()
            pixels = decoder.decompress(b"".join(compressed), expected + 1)
            if (len(pixels) != expected or not decoder.eof or decoder.unconsumed_tail
                    or decoder.unused_data
                    or any(pixels[y * (width * channels + 1)] > 4 for y in range(height))):
                raise ValueError("Invalid thumbnail pixel data")
        except zlib.error:
            raise ValueError("Invalid thumbnail compression") from None
        return body

    def _build(self, envelope, request_id, thumbnail):
        design = envelope["design"]
        validation = self.assembly.validate(design)
        if not validation["valid"]:
            raise ValueError("请先修复重复几何或无效安装，再加入机器人列表。")
        catalogue = self.assembly.catalogue()
        metadata, parts = self.metadata(catalogue)
        rows = {row["instance_id"]: row for row in design["instances"]}
        root = next(row for row in rows.values() if row["parent_instance_id"] is None)
        if sum(parts[row["part_id"]]["kind"] == "chassis" for row in rows.values()) != 1:
            raise ValueError("可驾驶机器人只能有一个底盘。")
        wheels = [row for row in rows.values() if parts[row["part_id"]]["kind"] == "wheel"]
        if len(wheels) < 2:
            raise ValueError("机器人至少需要两个驱动轮，才能进入 PLAY 或 WARS。")
        if any(row["parent_instance_id"] != root["instance_id"] for row in wheels):
            raise ValueError("驱动轮需要直接安装到底盘。")
        for row in rows.values():
            part = parts[row["part_id"]]
            if abs(part["mass_kg"] - catalogue["parts"][row["part_id"]]["mass_kg"]) > 1e-6:
                raise ValueError("Playable part mass does not match the parts inventory")
            if part["kind"] == "tire":
                parent = rows.get(row["parent_instance_id"])
                allowed = catalogue["parts"][row["part_id"]].get("compatible_rim_part_ids", [])
                if parent is None or parent["part_id"] not in allowed:
                    raise ValueError("轮胎需要安装在兼容轮毂上。")
                if design["schema_version"] >= 3 and row["scale"] != parent["scale"]:
                    raise ValueError("轮胎和轮毂需使用相同尺寸。")
        selected = {row["part_id"] for row in rows.values()}
        slots, rpm, cycles, grips = [], [0, 0, 0, 0], [1, 1, 1, 1], [0, 0, 0, 0]
        by_slot = {binding["slot"]: rows[binding["instance_id"]] for binding in design["weapon_bindings"]}
        bound_ids = {row["instance_id"] for row in by_slot.values()}
        for slot in range(4):
            info = dict(slot=slot, key="QWER"[slot], label="未装备", mode="empty", duration_s=None,
                        installed=False, grip=False, damage_kind="none")
            if slot in by_slot:
                row = by_slot[slot]
                part = parts[row["part_id"]]
                motion = part.get("motion") or {}
                kind = motion.get("kind")
                if kind not in {"spin", "cycle", "grip"}:
                    raise ValueError("该武器缺少可执行动作：" + catalogue["parts"][row["part_id"]]["label"])
                required = motion.get("required_fixed_part_ids", [])
                if not isinstance(required, list) or not set(required) <= selected:
                    raise ValueError("该武器缺少配套固定夹爪或安装组件。")
                for required_id in required:
                    def fixed(candidate):
                        while candidate is not None:
                            if candidate["instance_id"] in bound_ids:
                                return False
                            candidate = rows.get(candidate["parent_instance_id"])
                        return True
                    if not any(candidate["part_id"] == required_id and fixed(candidate) for candidate in rows.values()):
                        raise ValueError("配套下夹爪必须固定在底盘，不能随上夹爪运动。")
                rule = part.get("damage_rule")
                if (not isinstance(rule, dict) or set(rule) != {"kind", "hp_per_joule", "hp_per_n_s"}
                        or rule["kind"] not in {"none", "spin", "swing", "grip"}
                        or any(not _number(rule[key]) or rule[key] < 0 for key in ("hp_per_joule", "hp_per_n_s"))):
                    raise ValueError("Weapon performance policy is unavailable")
                mode = "toggle" if kind == "spin" else "cycle"
                duration = None if kind == "spin" else motion["duration_s"]
                info.update(label=catalogue["parts"][row["part_id"]]["label"], mode=mode,
                            duration_s=duration, installed=True, grip=kind == "grip", damage_kind=rule["kind"],
                            damage_rule=dict(rule))
                if kind == "spin":
                    rpm[slot] = motion["default_rpm"]
                    info["default_rpm"] = rpm[slot]
                if kind == "grip":
                    grips[slot] = motion["default_grip_force_n"]
            slots.append(info)
        drive = catalogue["parts"][root["part_id"]]["motor_profile"]
        identity = robot_id(envelope["design_id"], envelope["revision"])
        defaults = dict(drive_speed_m_s=drive["maximum_linear_speed_m_s"], turn_speed_deg_s=drive["maximum_turn_speed_deg_s"],
                        weapon_rpm=rpm, weapon_cycle_speed=cycles, weapon_grip_force_n=grips)
        battery = self.assembly.battery_values(design)
        entry = dict(id=identity, name=design["name"], role="自组装战斗机器人",
                     description=f"{len(rows)} 个零件 · {validation['total_mass_kg']:g} kg · 自定义装配",
                     competition="CUSTOM WORKSHOP", thumbnail="/api/assembly/robots/" + identity + "/thumbnail",
                     motor_profile=dict(drive), weapon_slots=slots, visual_demo=False, custom=True,
                     design_id=envelope["design_id"], design_revision=envelope["revision"], default_tuning=defaults)
        runtime = dict(id=identity, mass=dict(reference_total_mass_kg=validation["total_mass_kg"], reference_battery_mass_kg=battery["mass_kg"]),
                       drive_speed_m_s=defaults["drive_speed_m_s"], turn_speed_deg_s=defaults["turn_speed_deg_s"],
                       modes=[slot["mode"] for slot in slots], weapon_rpm=rpm, weapon_cycle_speed=cycles, weapon_grip_force_n=grips)
        if design["schema_version"] == 4:
            entry["max_hp"] = runtime["max_hp"] = validation["max_hp"]
        return dict(schema_version=1, robot_id=identity, design_id=envelope["design_id"], design_revision=envelope["revision"],
                    request_id=request_id, catalogue_revision=design["catalogue_revision"], parts_revision=metadata["parts_revision"],
                    design=design, design_sha256=hashlib.sha256(_bytes(design)).hexdigest(), runtime_entry=runtime,
                    default_battery=battery, robot=entry, thumbnail_sha256=hashlib.sha256(thumbnail).hexdigest(), published_at=time.time())

    def _public(self, entry):
        document = artifact(self.data_root, entry)
        ack = _acknowledged(self.data_root, document, entry)
        state = "ready" if ack and ack.get("state") == "ready" and not ack.get("error") else "registering"
        error = ""
        if ack and (ack.get("state") == "error" or (ack.get("state") == "ready" and ack.get("error"))):
            state, error = "error", str(ack.get("error") or "Unity could not register this assembly")[:500]
        shown = visibility(self.data_root)
        return dict(robot_id=entry["robot_id"], design_id=entry["design_id"], design_revision=entry["design_revision"],
                    request_id=entry["request_id"], state=state, error=error, thumbnail_url=document["robot"]["thumbnail"],
                    publication_sha256=entry["publication_sha256"],
                    deleted=entry["robot_id"] in shown["deleted_robot_ids"], visibility_revision=shown["revision"])

    def set_visibility(self, change, guard, now=None):
        if (not isinstance(change, dict) or set(change) != {"robot_id", "action", "expected_revision", "request_id", "sent_at"}
                or not isinstance(change["robot_id"], str) or not _IDENTITY.fullmatch(change["robot_id"])
                or not isinstance(change["action"], str) or change["action"] not in {"delete", "restore"}
                or type(change["expected_revision"]) is not int or not 0 <= change["expected_revision"] <= 9007199254740991):
            raise ValueError("Invalid custom robot visibility request")
        _uuid(change["request_id"])
        fixed_now = now
        def request_time():
            moment = time.time() if fixed_now is None else fixed_now
            if not _number(change["sent_at"]) or not -.25 <= moment - change["sent_at"] <= 3:
                raise ValueError("Expired custom robot visibility request timestamp")
            return moment
        request_time()
        fingerprint = hashlib.sha256(_bytes({key: change[key] for key in ("robot_id", "action")})).hexdigest()
        with self._lock():
            now = request_time()
            if not any(row["robot_id"] == change["robot_id"] for row in registry(self.data_root)["robots"]):
                raise MissingError("Unknown custom robot")
            value = visibility(self.data_root)
            previous = next((row for row in value["requests"] if row["request_id"] == change["request_id"]), None)
            if previous is not None:
                if previous["fingerprint"] != fingerprint:
                    raise ConflictError("Visibility request UUID reused with different values")
            else:
                if change["expected_revision"] != value["revision"]:
                    raise ConflictError("Custom robot visibility changed; reload before retrying")
                if value["revision"] >= 9007199254740991:
                    raise ValueError("Custom robot visibility revision limit reached")
                guard(change["robot_id"], change["action"])
                now = request_time()
                deleted = set(value["deleted_robot_ids"])
                if change["action"] == "delete":
                    deleted.add(change["robot_id"])
                else:
                    deleted.discard(change["robot_id"])
                value = dict(value, revision=value["revision"] + 1, deleted_robot_ids=sorted(deleted), updated_at=now,
                             requests=(value["requests"] + [dict(request_id=change["request_id"], fingerprint=fingerprint)])[-MAX_VISIBILITY_REQUESTS:])
                _atomic(self.root / "visibility.json", _bytes(value))
            return dict(robot_id=change["robot_id"], request_id=change["request_id"],
                        deleted=change["robot_id"] in value["deleted_robot_ids"],
                        visibility={key: value[key] for key in ("revision", "deleted_robot_ids")})

    def status(self, design_id, revision):
        identity = robot_id(design_id, revision)
        found = next((row for row in registry(self.data_root)["robots"] if row["robot_id"] == identity), None)
        return {"publication": self._public(found) if found else None}

    def publish(self, change):
        if (not isinstance(change, dict) or not {"design_id", "design_revision", "request_id"} <= set(change)
                or set(change) - {"design_id", "design_revision", "request_id", "thumbnail_png"}):
            raise ValueError("Invalid publication request fields")
        identity = robot_id(change["design_id"], change["design_revision"])
        _uuid(change["request_id"])
        with self._lock():
            document = registry(self.data_root)
            for row in document["robots"]:
                if row["request_id"] == change["request_id"] and row["robot_id"] != identity:
                    raise ConflictError("A publication request UUID cannot target another saved revision")
                if row["robot_id"] == identity:
                    return {"publication": self._public(row)}
            if len(document["robots"]) >= MAX_ROBOTS:
                raise ConflictError(f"最多可加入 {MAX_ROBOTS} 个自定义版本，请继续使用已加入的机器人。")
            envelope = self.assembly.get_revision(change["design_id"], change["design_revision"])
            thumbnail = self._thumbnail(change.get("thumbnail_png"))
            snapshot = self._build(envelope, change["request_id"], thumbnail)
            target = self.root / (identity + ".json")
            image = self.root / (identity + ".png")
            if target.exists():
                previous = _read(target, 256 * 1024)
                if any(previous.get(key) != snapshot[key] for key in ("robot_id", "design_id", "design_revision", "parts_revision", "design_sha256")):
                    raise ConflictError("An unfinished publication belongs to a different immutable snapshot")
                snapshot = previous
                if not image.is_file() or hashlib.sha256(image.read_bytes()).hexdigest() != snapshot["thumbnail_sha256"]:
                    raise ValueError("Unfinished publication thumbnail is missing or changed")
            else:
                # No artifact or registry entry references this upload yet.
                # A crash after the image write may be retried with a freshly
                # captured image without stranding the user's saved design.
                _atomic(image, thumbnail, immutable=not image.exists())
                _atomic(target, _bytes(snapshot), immutable=True)
            if any(row["request_id"] == snapshot["request_id"] for row in document["robots"]):
                raise ConflictError("An unfinished publication request was already used by another robot")
            entry = dict(robot_id=identity, design_id=change["design_id"], design_revision=change["design_revision"],
                         request_id=snapshot["request_id"], publication_sha256=hashlib.sha256(target.read_bytes()).hexdigest())
            document["robots"].append(entry)
            document["revision"] += 1
            _atomic(self.root / "registry.json", _bytes(document))
            return {"publication": self._public(entry)}

    def thumbnail(self, identity):
        if not isinstance(identity, str) or not _IDENTITY.fullmatch(identity):
            raise MissingError("Unknown custom robot thumbnail")
        entry = next((row for row in registry(self.data_root)["robots"] if row["robot_id"] == identity), None)
        if entry is None:
            raise MissingError("Unknown custom robot thumbnail")
        snapshot = artifact(self.data_root, entry)
        path = self.root / (identity + ".png")
        if path.is_symlink() or not path.is_file() or path.stat().st_size > MAX_THUMBNAIL_BYTES:
            raise MissingError("Custom robot thumbnail is unavailable")
        body = path.read_bytes()
        if hashlib.sha256(body).hexdigest() != snapshot["thumbnail_sha256"]:
            raise ValueError("Custom robot thumbnail changed")
        return body
