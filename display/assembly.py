"""Independent assembly drafts and a file-checked, read-only parts inventory.

This module never imports the game backend or writes its selection, round,
battery, health or control files. A saved recipe is not a playable robot.
"""

import contextlib
import fcntl
import hashlib
import json
import math
import os
from pathlib import Path
import re
import tempfile
import threading
import time
import uuid


BASE = Path(__file__).resolve().parent
CATALOGUE_PATH = BASE / "assembly_catalogue.json"
MATERIALS_PATH = BASE / "assembly_materials.json"
ELEMENTS_ROOT = BASE.parent / "data" / "elements"
MAX_BODY_BYTES = 64 * 1024
MAX_INSTANCES = 128
MAX_REVISIONS = 1000
MAX_DESIGNS = 256
MAX_REVISION = 9007199254740991
BATTERY_UNIT = {"voltage_v": 24, "capacity_ah": 5, "mass_kg": 6}
MAX_BATTERY_COUNT = 5
MIN_PART_SCALE = .5
MAX_PART_SCALE = 2
_LOCK = threading.RLock()
_ASSET_HASHES = {}


class ConflictError(ValueError):
    """The caller must reload rather than overwrite another saved version."""


class MissingError(ValueError):
    """A requested design or allowlisted asset does not exist."""


def _number(value):
    return type(value) in (int, float) and math.isfinite(value)


def _integer(value, minimum=0):
    return type(value) is int and minimum <= value <= MAX_REVISION


def _uuid(value):
    if not isinstance(value, str):
        raise ValueError("Expected a canonical UUID")
    try:
        valid = str(uuid.UUID(value)) == value
    except (ValueError, AttributeError):
        valid = False
    if not valid:
        raise ValueError("Expected a canonical UUID")
    return value


def _keys(value, expected, label):
    if not isinstance(value, dict) or set(value) != set(expected):
        raise ValueError("Invalid " + label + " fields")


def _vector(value, bound, label):
    if (not isinstance(value, list) or len(value) != 3
            or any(not _number(v) or abs(v) > bound for v in value)):
        raise ValueError("Invalid " + label)
    return list(value)


def _json_bytes(value):
    return json.dumps(value, allow_nan=False, sort_keys=True, separators=(",", ":")).encode()


def _read(path):
    try:
        if Path(path).stat().st_size > 4 * 1024 * 1024:
            raise ValueError("Assembly document is too large")
        value = json.loads(Path(path).read_text())
    except (OSError, ValueError) as error:
        raise ValueError("Cannot read assembly data") from error
    if not isinstance(value, dict):
        raise ValueError("Invalid assembly document")
    return value


class AssemblyStore:
    def __init__(self, data_root, catalogue_path=CATALOGUE_PATH, elements_root=ELEMENTS_ROOT,
                 materials_path=MATERIALS_PATH):
        self.root = Path(data_root).resolve() / "custom_designs"
        self.catalogue_path = Path(catalogue_path)
        self.elements_root = Path(elements_root).resolve()
        self.materials_path = Path(materials_path)

    def catalogue(self):
        value = _read(self.catalogue_path)
        if (value.get("schema_version") != 1
                or not isinstance(value.get("catalogue_revision"), str)
                or not re.fullmatch(r"[0-9a-f]{64}", value["catalogue_revision"])
                or not isinstance(value.get("parts"), dict) or not value["parts"]):
            raise ValueError("Assembly catalogue unavailable")
        assets = set()
        for part_id, part in value["parts"].items():
            if (not isinstance(part_id, str) or not re.fullmatch(r"P-[0-9]{4}|[a-z0-9_]+(?:/[a-z0-9_]+){1,2}", part_id)
                    or not isinstance(part, dict) or not _number(part.get("mass_kg"))
                    or not 0 < part["mass_kg"] <= 1000
                    or not isinstance(part.get("asset_id"), str)
                    or not re.fullmatch(r"[A-Za-z0-9_-]{1,64}", part["asset_id"])
                    or part["asset_id"] in assets
                    or part.get("kind") not in {"chassis", "wheel", "tire", "weapon", "accessory"}):
                raise ValueError("Invalid assembly part")
            assets.add(part["asset_id"])
            self._asset_path(part)
        policy = self._armor_policy(value)
        if policy is not None:
            value["armor_policy"] = policy
        return value

    def _armor_policy(self, catalogue):
        """Expose the pinned game policy without rewriting the asset inventory."""
        value = _read(self.materials_path)
        if value.get("catalogue_revision") != catalogue["catalogue_revision"]:
            return None
        _keys(value, {"schema_version", "model", "catalogue_revision", "default_material_id",
                      "reference_density_kg_m3", "core_hp", "hp_per_reference_armor_kg", "max_hp_limit",
                      "materials", "armor_parts", "internal_mass_budgets", "scope", "sources"}, "armor material policy")
        if (type(value["schema_version"]) is not int or value["schema_version"] != 1
                or value["model"] != "armor_materials_v1"
                or not isinstance(value["scope"], str) or not isinstance(value["sources"], list)
                or any(not _number(value[key]) or value[key] <= 0 for key in
                       ("reference_density_kg_m3", "core_hp", "hp_per_reference_armor_kg", "max_hp_limit"))
                or not value["core_hp"] <= value["max_hp_limit"] <= 25000
                or not isinstance(value["materials"], list) or not isinstance(value["armor_parts"], list)
                or not isinstance(value["internal_mass_budgets"], list)):
            raise ValueError("Invalid armor material policy")
        materials = {}
        for material in value["materials"]:
            _keys(material, {"id", "label", "density_kg_m3", "protection_factor"}, "armor material")
            if (not isinstance(material["id"], str) or material["id"] in materials
                    or not isinstance(material["label"], str)
                    or any(not _number(material[key]) or material[key] <= 0 for key in
                           ("density_kg_m3", "protection_factor"))):
                raise ValueError("Invalid armor material")
            materials[material["id"]] = material
        if (set(materials) != {"aluminum_6061", "steel", "titanium_6_4"}
                or value["default_material_id"] not in materials):
            raise ValueError("Invalid armor material choices")
        eligible = {identity for identity, part in catalogue["parts"].items()
                    if part["kind"] == "accessory" and part.get("category") == "armor"}
        armor = {}
        for row in value["armor_parts"]:
            _keys(row, {"part_id", "reference_mass_kg"}, "armor part policy")
            identity = row["part_id"]
            if (not isinstance(identity, str) or identity in armor or identity not in eligible
                    or not _number(row["reference_mass_kg"]) or row["reference_mass_kg"] <= 0
                    or abs(row["reference_mass_kg"] - catalogue["parts"][identity]["mass_kg"]) > 1e-6):
                raise ValueError("Armor material policy does not match the parts inventory")
            armor[identity] = row
        if set(armor) != eligible:
            raise ValueError("Armor material policy does not cover the exact armor inventory")
        profiles = catalogue.get("family_profiles", {})
        budgets = {}
        for row in value["internal_mass_budgets"]:
            _keys(row, {"family_id", "mass_kg"}, "internal mass policy")
            robot = row["family_id"]
            if (not isinstance(robot, str) or robot in budgets or robot not in profiles
                    or not _number(row["mass_kg"]) or row["mass_kg"] < 0
                    or abs(row["mass_kg"] - profiles[robot].get("other_unmodeled_internal_mass_kg", -1)) > 1e-6):
                raise ValueError("Internal mass policy does not match the source chassis budget")
            budgets[robot] = row["mass_kg"]
        if set(budgets) != set(profiles):
            raise ValueError("Internal mass policy does not cover the exact source chassis inventory")
        return value

    def _asset_path(self, part):
        source = part.get("asset_path")
        if not isinstance(source, str) or not source.startswith("data/elements/"):
            raise ValueError("Invalid assembly asset source")
        relative = Path(source.removeprefix("data/elements/"))
        if relative.is_absolute() or ".." in relative.parts:
            raise ValueError("Invalid assembly asset source")
        path = (self.elements_root / relative).resolve()
        if not path.is_relative_to(self.elements_root) or path.suffix != ".glb" or not path.is_file():
            raise ValueError("Assembly asset unavailable")
        digest = part.get("sha256")
        if not isinstance(digest, str) or not re.fullmatch(r"[0-9a-f]{64}", digest):
            raise ValueError("Invalid assembly asset digest")
        stat = path.stat()
        key = (str(path), stat.st_ino, stat.st_mtime_ns, stat.st_ctime_ns, stat.st_size)
        actual = _ASSET_HASHES.get(key)
        if actual is None:
            actual = hashlib.sha256(path.read_bytes()).hexdigest()
            _ASSET_HASHES[key] = actual
        if actual != digest:
            raise ValueError("Assembly asset changed; refresh its catalogue")
        return path

    def asset(self, asset_id):
        if not re.fullmatch(r"[A-Za-z0-9_-]{1,64}", asset_id):
            raise MissingError("Unknown assembly asset")
        for part in self.catalogue()["parts"].values():
            if part["asset_id"] == asset_id:
                return self._asset_path(part)
        raise MissingError("Unknown assembly asset")

    @staticmethod
    def battery_values(design):
        """Resolve a recipe's battery without changing saved recipe bytes."""
        battery = design["battery"]
        version = design.get("schema_version")
        if type(version) is not int or version not in {1, 2, 3, 4}:
            raise ValueError("Unsupported assembly schema")
        if version >= 2:
            _keys(battery, {"count"}, "simulation battery count")
            count = battery["count"]
            if type(count) is not int or not 1 <= count <= MAX_BATTERY_COUNT:
                raise ValueError("Choose between 1 and 5 default batteries")
            return dict(voltage_v=BATTERY_UNIT["voltage_v"],
                        capacity_ah=BATTERY_UNIT["capacity_ah"] * count,
                        mass_kg=BATTERY_UNIT["mass_kg"] * count)
        _keys(battery, {"voltage_v", "capacity_ah", "mass_kg"}, "simulation battery")
        for key, minimum, maximum in (("voltage_v", 6, 72), ("capacity_ah", .1, 50), ("mass_kg", .1, 30)):
            if not _number(battery[key]) or not minimum <= battery[key] <= maximum:
                raise ValueError("Invalid simulation battery " + key)
        return dict(battery)

    def validate(self, design):
        _keys(design, {"schema_version", "catalogue_revision", "name", "instances", "weapon_bindings", "battery"}, "design")
        catalogue = self.catalogue()
        version = design["schema_version"]
        if type(version) is not int or version not in {1, 2, 3, 4}:
            raise ValueError("Unsupported assembly schema")
        policy = catalogue.get("armor_policy") if version == 4 else None
        if version == 4 and policy is None:
            raise ConflictError("Armor material policy changed; reload the parts inventory")
        armor_parts = {row["part_id"]: row for row in policy["armor_parts"]} if policy else {}
        materials = {row["id"]: row for row in policy["materials"]} if policy else {}
        if design["catalogue_revision"] != catalogue["catalogue_revision"]:
            raise ConflictError("Parts inventory changed; reload before saving")
        name = design["name"]
        if (not isinstance(name, str) or not 1 <= len(name.strip()) <= 80
                or any(ord(c) < 32 for c in name)):
            raise ValueError("Invalid design name")
        rows = design["instances"]
        if not isinstance(rows, list) or not 1 <= len(rows) <= MAX_INSTANCES:
            raise ValueError("A design requires between 1 and 128 part instances")
        instances = {}
        mass = 0
        armor_mass = armor_hp = 0
        for row in rows:
            fields = {"instance_id", "part_id", "parent_instance_id", "position_m", "rotation_deg", "mount_id"}
            is_armor = (version == 4 and isinstance(row, dict) and isinstance(row.get("part_id"), str)
                        and row["part_id"] in armor_parts)
            _keys(row, fields | ({"scale"} if version >= 2 else set())
                  | ({"armor_material"} if is_armor else set()), "part instance")
            identity = row["instance_id"]
            if (not isinstance(identity, str) or not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_-]{0,63}", identity)
                    or identity in instances):
                raise ValueError("Invalid or duplicate part instance identity")
            if not isinstance(row["part_id"], str) or row["part_id"] not in catalogue["parts"]:
                raise ValueError("Unknown assembly part")
            if is_armor and (not isinstance(row["armor_material"], str) or row["armor_material"] not in materials):
                raise ValueError("Unknown armor material")
            if version >= 2:
                scale = row["scale"]
                if not _number(scale) or not MIN_PART_SCALE <= scale <= MAX_PART_SCALE:
                    raise ValueError("Part size must be between 50% and 200%")
                if version == 2 and catalogue["parts"][row["part_id"]]["kind"] not in {"weapon", "accessory"} and scale != 1:
                    raise ValueError("Only weapons and armor can change size")
            if row["parent_instance_id"] is not None and not isinstance(row["parent_instance_id"], str):
                raise ValueError("Invalid parent instance")
            _vector(row["position_m"], 5, "mount position: use metres within ±5")
            _vector(row["rotation_deg"], 360, "mount rotation: use degrees within ±360")
            if row["mount_id"] is not None and (not isinstance(row["mount_id"], str)
                    or not re.fullmatch(r"[a-zA-Z0-9_-]{1,64}", row["mount_id"])):
                raise ValueError("Invalid mounting interface")
            instances[identity] = row
        roots = [row for row in rows if row["parent_instance_id"] is None]
        if len(roots) != 1 or catalogue["parts"][roots[0]["part_id"]].get("kind") != "chassis":
            raise ValueError("A design requires one chassis root")
        if any(row["parent_instance_id"] is not None and row["parent_instance_id"] not in instances for row in rows):
            raise ValueError("Missing parent instance")
        for row in rows:
            parent_id = row["parent_instance_id"]
            if parent_id is not None and parent_id not in instances:
                raise ValueError("Missing parent instance")
            seen = {row["instance_id"]}
            # V2 stores local scale and inherits its ancestors. V3 stores the
            # actual target size of each part; parent sizing cannot resize it.
            scale = row["scale"] if version >= 2 else 1
            while parent_id is not None:
                if parent_id in seen:
                    raise ValueError("Assembly parent cycle")
                seen.add(parent_id)
                if version == 2:
                    scale *= instances[parent_id]["scale"]
                parent_id = instances[parent_id]["parent_instance_id"]
            if not MIN_PART_SCALE <= scale <= MAX_PART_SCALE:
                raise ValueError("Inherited part size must stay between 50% and 200%")
            part = catalogue["parts"][row["part_id"]]
            if version == 2 and part["kind"] not in {"weapon", "accessory"} and scale != 1:
                raise ValueError("Drive parts cannot inherit a size change")
            if version >= 3 and part["kind"] == "tire":
                parent = instances.get(row["parent_instance_id"])
                if (parent is None or catalogue["parts"][parent["part_id"]]["kind"] != "wheel"
                        or row["scale"] != parent["scale"]):
                    raise ValueError("A tire must match its parent wheel's actual size")
            sized_mass = part["mass_kg"] * scale ** 3
            if version == 4 and row["part_id"] in armor_parts:
                material = materials[row["armor_material"]]
                actual_mass = sized_mass * material["density_kg_m3"] / policy["reference_density_kg_m3"]
                armor_mass += actual_mass
                armor_hp += sized_mass * material["protection_factor"] * policy["hp_per_reference_armor_kg"]
            else:
                actual_mass = sized_mass
            mass += actual_mass
            if row["mount_id"] is not None:
                if row["parent_instance_id"] is None:
                    raise ValueError("The chassis root has no parent mount")
                parent = instances[row["parent_instance_id"]]
                mounts = catalogue["parts"][parent["part_id"]].get("mounts", [])
                if not isinstance(mounts, list) or row["mount_id"] not in {m.get("id") for m in mounts if isinstance(m, dict)}:
                    raise ValueError("Unknown mounting interface")
        bindings = design["weapon_bindings"]
        if not isinstance(bindings, list) or len(bindings) > 4:
            raise ValueError("At most four weapon bindings are available")
        slots, weapons = set(), set()
        for binding in bindings:
            _keys(binding, {"slot", "instance_id"}, "weapon binding")
            slot, identity = binding["slot"], binding["instance_id"]
            if (type(slot) is not int or not 0 <= slot < 4 or slot in slots
                    or not isinstance(identity, str) or identity not in instances or identity in weapons
                    or catalogue["parts"][instances[identity]["part_id"]].get("kind") != "weapon"):
                raise ValueError("Invalid weapon binding")
            slots.add(slot)
            weapons.add(identity)
        battery = self.battery_values(design)
        root_part = catalogue["parts"][roots[0]["part_id"]]
        profiles = catalogue.get("family_profiles", {})
        if not isinstance(profiles, dict):
            raise ValueError("Invalid assembly mass references")
        profile = profiles.get(root_part.get("family_id"), {})
        if not isinstance(profile, dict):
            raise ValueError("Invalid chassis mass reference")
        internal_mass = profile.get("other_unmodeled_internal_mass_kg", 0)
        if not _number(internal_mass) or not 0 <= internal_mass <= 1000:
            raise ValueError("Invalid simulation internal mass budget")
        parts_mass = mass
        mass += battery["mass_kg"] + internal_mass
        if mass > 1000:
            raise ValueError("Assembly total mass exceeds 1000 kg")
        warnings = ["方案已保存；加入机器人列表并完成注册后，即可进入 PLAY 或 WARS。"]
        errors = []
        selected_parts = {row["part_id"] for row in rows}
        for row in rows:
            part = catalogue["parts"][row["part_id"]]
            if selected_parts.intersection(part.get("included_in", [])):
                errors.append("Source geometry overlap: " + row["part_id"] + "; each added instance contributes its own mass.")
        stats = dict(instance_count=len(rows), parts_mass_kg=round(parts_mass, 6),
                     battery_mass_kg=battery["mass_kg"], internal_mass_kg=internal_mass,
                     total_mass_kg=round(mass, 6), capacity_wh=battery["voltage_v"] * battery["capacity_ah"])
        if version >= 2:
            stats["battery_count"] = design["battery"]["count"]
        if version == 4:
            maximum = round(policy["core_hp"] + armor_hp, 6)
            if maximum > policy["max_hp_limit"]:
                raise ValueError("Armor maximum HP exceeds the simulation policy limit")
            stats.update(armor_mass_kg=round(armor_mass, 6), armor_hp=round(armor_hp, 6),
                         base_hp=policy["core_hp"], max_hp=maximum)
        return dict(status="draft", valid=not errors, playable=False, errors=errors,
                    mass_basis="simulation_estimate", warnings=warnings, stats=stats,
                    internal_mass_basis="chassis simulation drive/controller budget; excludes battery", **stats)

    def _directory(self, design_id):
        directory = self.root / _uuid(design_id)
        if self.root.is_symlink() or directory.is_symlink():
            raise ValueError("Invalid assembly storage path")
        return directory

    def _revisions(self, design_id):
        directory = self._directory(design_id) / "revisions"
        if directory.is_symlink():
            raise ValueError("Invalid assembly storage path")
        if not directory.exists():
            return []
        paths = sorted(directory.glob("*.json"))
        if (len(paths) > MAX_REVISIONS
                or any(not re.fullmatch(r"[0-9]{10}\.json", p.name) or p.is_symlink() for p in paths)
                or [p.stem for p in paths] != [f"{i:010d}" for i in range(1, len(paths) + 1)]):
            raise ValueError("Invalid assembly revision history")
        return paths

    def _envelope(self, path, design_id):
        value = _read(path)
        _keys(value, {"design_id", "revision", "request_id", "design", "validation", "updated_at", "request_sha256"}, "stored revision")
        if (value.get("design_id") != design_id or not _integer(value.get("revision"), 1)
                or value["revision"] != int(path.stem) or not isinstance(value.get("design"), dict)
                or not _number(value.get("updated_at")) or not isinstance(value.get("validation"), dict)):
            raise ValueError("Invalid stored assembly revision")
        _uuid(value.get("request_id"))
        request = dict(design_id=design_id, expected_revision=value["revision"] - 1,
                       request_id=value["request_id"], design=value["design"])
        if value["request_sha256"] != hashlib.sha256(_json_bytes(request)).hexdigest():
            raise ValueError("Stored assembly revision content changed")
        return value

    @staticmethod
    def _public(value):
        return {key: item for key, item in value.items() if key != "request_sha256"}

    def get(self, design_id):
        paths = self._revisions(design_id)
        if not paths:
            raise MissingError("Unknown assembly design")
        return self._public(self._envelope(paths[-1], design_id))

    def get_revision(self, design_id, revision):
        if type(revision) is not int or not 1 <= revision <= MAX_REVISIONS:
            raise ValueError("Invalid saved design revision")
        paths = self._revisions(design_id)
        if len(paths) < revision:
            raise MissingError("Unknown saved design revision")
        return self._public(self._envelope(paths[revision - 1], design_id))

    def list(self):
        if self.root.is_symlink():
            raise ValueError("Invalid assembly storage path")
        if not self.root.exists():
            return {"designs": []}
        entries = []
        for directory in sorted(self.root.iterdir()):
            if directory.is_dir():
                try:
                    _uuid(directory.name)
                except ValueError:
                    continue
                try:
                    entries.append(self.get(directory.name))
                except MissingError:
                    # A process can stop after creating a revision directory
                    # and before its first immutable commit.
                    continue
        return {"designs": sorted(entries, key=lambda row: row["updated_at"], reverse=True)}

    @contextlib.contextmanager
    def _write_lock(self):
        with _LOCK:
            if self.root.is_symlink():
                raise ValueError("Invalid assembly storage path")
            self.root.mkdir(parents=True, exist_ok=True)
            with (self.root / ".write.lock").open("a") as lock:
                fcntl.flock(lock.fileno(), fcntl.LOCK_EX)
                try:
                    yield
                finally:
                    fcntl.flock(lock.fileno(), fcntl.LOCK_UN)

    def save(self, change, now=None):
        _keys(change, {"design_id", "expected_revision", "request_id", "design"}, "save request")
        design_id = _uuid(change["design_id"])
        _uuid(change["request_id"])
        if not _integer(change["expected_revision"]):
            raise ValueError("Invalid expected design revision")
        if len(_json_bytes(change)) > MAX_BODY_BYTES:
            raise ValueError("Assembly request exceeds 64 KB")
        request_digest = hashlib.sha256(_json_bytes(change)).hexdigest()
        with self._write_lock():
            paths = self._revisions(design_id)
            for path in paths:
                existing = self._envelope(path, design_id)
                if existing["request_id"] == change["request_id"]:
                    if existing.get("request_sha256") != request_digest:
                        raise ConflictError("A save request UUID cannot be reused with different content")
                    return self._public(existing)
            revision = int(paths[-1].stem) if paths else 0
            if change["expected_revision"] != revision:
                raise ConflictError("Design changed; reload before saving")
            if revision >= MAX_REVISIONS:
                raise ConflictError("Design revision limit reached")
            if not paths and len(self.list()["designs"]) >= MAX_DESIGNS:
                raise ConflictError("Saved design limit reached")
            validation = self.validate(change["design"])
            updated_at = time.time() if now is None else now
            if not _number(updated_at) or updated_at < 0:
                raise ValueError("Invalid save timestamp")
            envelope = dict(design_id=design_id, revision=revision + 1,
                            request_id=change["request_id"], design=change["design"],
                            validation=validation, updated_at=updated_at, request_sha256=request_digest)
            directory = self._directory(design_id) / "revisions"
            directory.mkdir(parents=True, exist_ok=True)
            target = directory / f"{revision + 1:010d}.json"
            temporary = None
            try:
                with tempfile.NamedTemporaryFile("wb", dir=directory, delete=False, prefix=".pending-") as output:
                    temporary = Path(output.name)
                    output.write(_json_bytes(envelope))
                    output.flush()
                    os.fsync(output.fileno())
                # An immutable revision is the only commit point. A lost HTTP
                # response can be replayed without depending on a separate head.
                os.link(temporary, target)
                descriptor = os.open(directory, os.O_RDONLY)
                try:
                    os.fsync(descriptor)
                finally:
                    os.close(descriptor)
            finally:
                if temporary is not None:
                    temporary.unlink(missing_ok=True)
            return self._public(envelope)
