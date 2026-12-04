#!/usr/bin/env python3
"""Scoped client for the existing DG assembly API; it never starts the game.

Set ROBOT_LLM_RUN_DIR to the absolute run directory, then use --output DIR
(--run-dir is an alias). All generated files stay there. Mutations target only
the UUID created by `new`; the API is fixed to http://127.0.0.1:8766.
"""
import argparse
import base64
import fcntl
import hashlib
import importlib.util
import json
import os
import re
from pathlib import Path
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

sys.dont_write_bytecode = True
from robot_session import Session

BASE_URL = "http://127.0.0.1:8766"
MAX_RESPONSE = 8 * 1024 * 1024
PART_KINDS = ("chassis", "wheel", "tire", "weapon", "accessory")


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, request, response, code, message, headers, url):
        raise ValueError("API redirects are not allowed")


def compact(value):
    return json.dumps(value, ensure_ascii=False, allow_nan=False, separators=(",", ":"))


def digest(value):
    return hashlib.sha256(json.dumps(value, sort_keys=True, allow_nan=False,
                                     separators=(",", ":")).encode()).hexdigest()


def load(path):
    path = Path(path)
    if path.stat().st_size > MAX_RESPONSE:
        raise ValueError("JSON artifact is too large")
    return json.loads(path.read_text())


def pick(row, *keys):
    return {key: row[key] for key in keys if key in row}


def individual_catalogue(catalogue, source, runtime):
    revision = catalogue["catalogue_revision"]
    if source["catalogue_revision"] != revision or runtime["catalogue_revision"] != revision:
        raise ValueError("Individual part data does not match the live catalogue revision")
    runtime_parts = {row["part_id"]: row for row in runtime["parts"]}
    policy = catalogue["armor_policy"]
    armor_ids = {row["part_id"] for row in policy["armor_parts"]}
    parts = {}
    for part_id, part in sorted(catalogue["parts"].items()):
        native = runtime_parts[part_id]
        entry = {"id": part_id, **pick(part, "kind", "subcategory", "mass_kg",
                                     "selectable_as_primary_chassis", "geometry_variant",
                                     "compatible_tire_part_ids", "compatible_rim_part_ids")}
        entry["local_bounds_m"] = pick(part["geometry"]["local_bounds_m"], "min", "max", "size")
        if part_id in armor_ids:
            entry["armor_material_required"] = True
        if part.get("included_in"):
            entry["geometry_overlaps_with"] = part["included_in"]
        if part["kind"] == "chassis":
            original = source["parts"][part_id]
            entry["drive"] = pick(original.get("motor_profile", {}),
                                  "maximum_linear_speed_m_s", "maximum_turn_speed_deg_s")
            profile = source["family_profiles"].get(original.get("family_id"), {})
            entry["internal_mass_kg"] = profile.get("other_unmodeled_internal_mass_kg", 0)
        if native["wheel"]["enabled"]:
            entry["wheel"] = pick(native["wheel"], "driven", "pivot", "axis", "radius_m")
        if part["kind"] == "weapon":
            entry["motion"] = pick(native["motion"], "kind", "mode", "pivot", "axis", "continuous",
                                  "amplitude_deg", "duration_s", "default_rpm", "default_grip_force_n",
                                  "required_fixed_part_ids")
            entry["damage_rule"] = pick(native["damage_rule"], "kind", "hp_per_joule", "hp_per_n_s")
        parts[part_id] = entry
    return {
        "catalogue_revision": revision,
        "part_namespace": catalogue["part_namespace"],
        "recipe_schema_version": 4,
        "coordinates": pick(catalogue["coordinates"], "forward", "up", "left", "rotation_order", "rotation_unit"),
        "units": catalogue["units"],
        "battery": {"count_min": 1, "count_max": 5, "per_unit": pick(catalogue["battery"]["defaults"],
                   "voltage_v", "capacity_ah", "mass_kg")},
        "armor_materials": [pick(row, "id", "density_kg_m3", "protection_factor") for row in policy["materials"]],
        "parts": parts,
    }


class Client:
    def __init__(self, args):
        self.args = args
        supplied = args.output or os.environ.get("ROBOT_LLM_RUN_DIR")
        if not supplied or not Path(supplied).is_absolute():
            raise ValueError("Provide an absolute --output or ROBOT_LLM_RUN_DIR")
        self.root = Path(supplied).resolve()
        self.project = Path(args.project_root).expanduser().resolve()
        if self.root == self.project or self.root.is_relative_to(self.project):
            raise ValueError("Run output must be outside the platform project")
        self.root.mkdir(parents=True, exist_ok=True)
        self.receipt_path = self.root / "own_design.json"
        self.session = Session(BASE_URL, self.root)
        self.http = urllib.request.build_opener(urllib.request.ProxyHandler({}), NoRedirect())

    def owned_input(self, filename):
        path = Path(filename).resolve()
        if not path.is_relative_to(self.root) or not path.is_file():
            raise ValueError("Recipe/thumbnail must be an existing file inside the run directory")
        return path

    def write(self, name, value):
        path = self.root / name
        if path.resolve().parent != self.root:
            raise ValueError("Invalid artifact path")
        temporary = self.root / ("." + name + "." + uuid.uuid4().hex + ".tmp")
        try:
            temporary.write_text(compact(value) + "\n")
            temporary.replace(path)
        finally:
            temporary.unlink(missing_ok=True)
        return str(path)

    def mutation_scope(self):
        configured = os.environ.get("ROBOT_LLM_RUN_DIR")
        if not configured or Path(configured).resolve() != self.root:
            raise ValueError("Mutations require ROBOT_LLM_RUN_DIR matching --output")

    def new_receipt(self):
        self.mutation_scope()
        receipt = dict(client="dg-assembly-client-v1", run_dir=str(self.root),
                       base_url=BASE_URL, design_id=str(uuid.uuid4()),
                       created_at=time.time(), saved_revision=0, saved_revisions={})
        with (self.root / ".own-design-init.lock").open("ab") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX)
            if self.receipt_path.exists():
                raise FileExistsError("This run already owns a design; reuse its receipt")
            self.write(self.receipt_path.name, receipt)
        return receipt

    def own(self, *, initialize=False):
        self.mutation_scope()
        if initialize and not self.receipt_path.is_file():
            try:
                return self.new_receipt()
            except FileExistsError:
                pass
        receipt = load(self.receipt_path)
        if (receipt.get("client") != "dg-assembly-client-v1"
                or receipt.get("run_dir") != str(self.root)
                or receipt.get("base_url") != BASE_URL
                or str(uuid.UUID(receipt["design_id"])) != receipt["design_id"]):
            raise ValueError("Own-design receipt does not belong to this run")
        return receipt

    def api(self, path, payload=None):
        if not path.startswith("/") or path.startswith("//"):
            raise ValueError("Invalid API path")
        body = None if payload is None else compact(payload).encode()
        headers = {"Content-Type": "application/json"}
        if body is not None:
            headers.update(self.session.mutation_headers())
        request = urllib.request.Request(BASE_URL + path, data=body, headers=headers)
        try:
            with self.http.open(request, timeout=15) as response:
                if urllib.parse.urlsplit(response.url).netloc != "127.0.0.1:8766":
                    raise ValueError("Unexpected API redirect")
                data = response.read(MAX_RESPONSE + 1)
                if len(data) > MAX_RESPONSE:
                    raise ValueError("API response is too large")
                return json.loads(data)
        except urllib.error.HTTPError as error:
            detail = error.read(2000).decode(errors="replace")
            raise ValueError(f"API HTTP {error.code}: {detail}") from None

    def module(self, name):
        source = self.project / "display" / (name + ".py")
        spec = importlib.util.spec_from_file_location("scoped_assembly_" + name, source)
        if spec is None or spec.loader is None:
            raise ValueError("Platform validation module unavailable")
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        return module

    def validate(self, recipe):
        self.own(initialize=self.args.parts_direct)
        if not isinstance(recipe, dict) or recipe.get("schema_version") != 4:
            raise ValueError("New run recipes must use schema_version 4")
        remote = self.api("/api/assembly/catalogue")
        if recipe.get("catalogue_revision") != remote["catalogue_revision"]:
            raise ValueError("Recipe does not use the current API catalogue revision")
        result = self.module("assembly").AssemblyStore(self.root).validate(recipe)
        result["recipe_sha256"] = digest(recipe)
        result["competition_mass_120kg"] = result["total_mass_kg"] <= 120
        self.write("validation.json", result)
        return result

    def new(self):
        self.mutation_scope()
        if self.receipt_path.exists():
            raise ValueError("This run already owns a design; reuse its receipt")
        catalogue = self.api("/api/assembly/catalogue")
        recipe = dict(schema_version=4, catalogue_revision=catalogue["catalogue_revision"],
                      name=self.args.name, instances=[], weapon_bindings=[], battery={"count": 1})
        receipt = self.new_receipt()
        return dict(design_id=receipt["design_id"], recipe=self.write("recipe.json", recipe),
                    note="Fill the v4 recipe from catalogue parts, then validate and save")

    def save(self):
        recipe = load(self.owned_input(self.args.recipe))
        validation = self.validate(recipe)
        receipt = self.own()
        if not validation["valid"]:
            raise ValueError("Recipe validation failed; inspect validation.json")
        recipe_hash = digest(recipe)
        if receipt.get("saved_recipe_sha256") == recipe_hash and not receipt.get("pending_save"):
            return dict(unchanged=True, design_id=receipt["design_id"],
                        revision=receipt["saved_revision"], artifact=str(self.root / "saved_design.json"))
        pending = receipt.get("pending_save")
        if pending:
            if digest(pending["design"]) != recipe_hash:
                raise ValueError("Resolve the pending save with its original recipe before another save")
        else:
            pending = dict(design_id=receipt["design_id"], expected_revision=receipt["saved_revision"],
                           request_id=str(uuid.uuid4()), design=recipe)
            if len(compact(pending).encode()) > 64 * 1024:
                raise ValueError("Save request exceeds the platform's 64 KB limit")
            receipt["pending_save"] = pending
            self.write("own_design.json", receipt)
        # Reusing this exact request UUID safely recovers a lost save response.
        saved = self.api("/api/assembly/designs", pending)
        if (saved.get("design_id") != receipt["design_id"]
                or saved.get("request_id") != pending["request_id"]
                or digest(saved.get("design")) != recipe_hash):
            raise ValueError("Saved-design response does not match this run's request")
        revision = saved["revision"]
        self.write(f"saved-r{revision}.json", saved)
        self.write("saved_design.json", saved)
        receipt.update(saved_revision=revision, saved_recipe_sha256=recipe_hash)
        receipt.setdefault("saved_revisions", {})[str(revision)] = dict(recipe_sha256=recipe_hash)
        receipt.pop("pending_save", None)
        self.write("own_design.json", receipt)
        return dict(design_id=receipt["design_id"], revision=revision,
                    validation=saved["validation"], artifact=str(self.root / f"saved-r{revision}.json"))

    def saved(self):
        receipt = self.own()
        revision = self.args.revision or receipt["saved_revision"]
        expected = receipt.get("saved_revisions", {}).get(str(revision))
        if not expected:
            raise ValueError("Revision is not a saved revision owned by this run")
        saved = load(self.root / f"saved-r{revision}.json")
        if (saved.get("design_id") != receipt["design_id"] or saved.get("revision") != revision
                or digest(saved.get("design")) != expected["recipe_sha256"]):
            raise ValueError("Saved revision artifact differs from this run's receipt")
        return receipt, saved

    def publication(self, receipt, saved):
        query = urllib.parse.urlencode(dict(design_id=receipt["design_id"], design_revision=saved["revision"]))
        value = self.api("/api/assembly/publications?" + query)
        self.write("publication.json", value)
        self.write(f"publication-r{saved['revision']}.json", value)
        return value.get("publication")

    def wait(self, receipt=None, saved=None):
        if receipt is None:
            receipt, saved = self.saved()
        deadline = time.monotonic() + self.args.timeout
        while True:
            publication = self.publication(receipt, saved)
            identity = "custom_" + uuid.UUID(receipt["design_id"]).hex + "_v" + str(saved["revision"])
            if publication:
                if (publication.get("robot_id") != identity
                        or publication.get("design_id") != receipt["design_id"]
                        or publication.get("design_revision") != saved["revision"]):
                    raise ValueError("Publication identity does not match this run")
                if publication.get("deleted") is True:
                    raise ValueError("This registered revision is archived and cannot enter PLAY")
                if publication.get("state") == "error":
                    raise ValueError("Native registration failed: " + publication.get("error", ""))
                if publication.get("state") == "ready":
                    robots = self.api("/api/robots")
                    matched = [row for row in robots["robots"] if row.get("id") == identity
                               and row.get("custom") is True
                               and row.get("design_id") == receipt["design_id"]
                               and row.get("design_revision") == saved["revision"]]
                    if len(matched) == 1:
                        result = dict(publication, verified=True, verified_at=time.time(),
                                      recipe_sha256=digest(saved["design"]))
                        self.write(f"registration-r{saved['revision']}.json", result)
                        self.write("registration.json", result)
                        return result
            if time.monotonic() >= deadline:
                return dict(verified=False, state=(publication or {}).get("state", "not_published"),
                            design_id=receipt["design_id"], design_revision=saved["revision"])
            time.sleep(min(1, max(0, deadline - time.monotonic())))

    def publish(self):
        receipt, saved = self.saved()
        validation = self.validate(saved["design"])
        if not validation["valid"] or not validation["competition_mass_120kg"]:
            raise ValueError("Publication requires a valid v4 design with complete mass at most 120 kg")
        existing = self.publication(receipt, saved)
        if existing:
            return self.wait(receipt, saved)
        image = self.owned_input(self.args.thumbnail)
        if image.stat().st_size > 512 * 1024:
            raise ValueError("Rendered thumbnail exceeds the platform's 512 KB limit")
        encoded = base64.b64encode(image.read_bytes()).decode()
        # Reuse the platform's exact PNG checks without writing platform data.
        self.module("publications").PublicationStore._thumbnail(encoded)
        with self.session.exclusive_window() as window:
            if self.publication(receipt, saved):
                return self.wait(receipt, saved)
            if not window["registration_ready"]:
                raise ValueError("Registration window is closed: " + ", ".join(window["blockers"]))
            key = "publish_request_r" + str(saved["revision"])
            receipt.setdefault(key, str(uuid.uuid4()))
            self.write("own_design.json", receipt)
            result = self.api("/api/assembly/publish", dict(
                design_id=receipt["design_id"], design_revision=saved["revision"],
                request_id=receipt[key], thumbnail_png=encoded))
            self.write("publication.json", result)
            self.write(f"publication-r{saved['revision']}.json", result)
            return self.wait(receipt, saved)

    def list_individual_parts(self):
        args = self.args
        if args.group or (args.part and not re.fullmatch(r"P-[0-9]{4}", args.part)):
            raise ValueError("Use a part kind or an exact individual P- ID; assembly options are unavailable")
        if args.part and args.kind:
            raise ValueError("Choose either a single part ID or a part kind")
        display = self.project / "display"
        catalogue = individual_catalogue(self.api("/api/assembly/catalogue"),
                                         load(display / "assembly_catalogue.json"),
                                         load(display / "assembly_runtime_catalogue.json"))
        parts = catalogue["parts"]
        if args.part and args.part not in parts:
            raise ValueError(f"Unknown individual part ID {args.part}")
        artifact = self.write("catalogue.json", catalogue)
        if args.part:
            return {"part": parts[args.part], "part_id": args.part, "artifact": artifact}
        if args.full:
            return {"data": catalogue, "artifact": artifact}
        selected = [part for part in parts.values() if not args.kind or part["kind"] == args.kind]
        return {**{key: value for key, value in catalogue.items() if key != "parts"},
                "parts": [pick(part, "id", "kind", "subcategory", "mass_kg", "selectable_as_primary_chassis")
                          for part in selected], "artifact": artifact}

    def run(self):
        args = self.args
        if args.parts_direct:
            if args.command == "catalogue":
                return self.list_individual_parts()
            if args.command not in {"validate", "save", "publish", "wait"}:
                raise ValueError("This assembly operation is unavailable in parts-direct mode")
        if args.command in {"new", "save", "publish", "wait"}:
            return getattr(self, args.command)()
        if args.command == "validate":
            return self.validate(load(self.owned_input(args.recipe)))
        paths = {"robots": "/api/robots", "status": "/api/status?" + urllib.parse.urlencode({"robot": args.robot or "chaos2"}),
                 "catalogue": "/api/assembly/catalogue", "designs": "/api/assembly/designs"}
        if args.command == "design":
            identity = args.design_id or self.own()["design_id"]
            if str(uuid.UUID(identity)) != identity:
                raise ValueError("Design id must be a canonical UUID")
            path = "/api/assembly/designs/" + identity
        else:
            path = paths[args.command]
        result = self.api(path)
        artifact = self.write(args.command + ".json", result)
        if args.command == "catalogue" and not args.full:
            if args.part:
                return dict(part_id=args.part, part=result["parts"][args.part], artifact=artifact)
            if args.group:
                return dict(group=args.group, options=result["options"][args.group], artifact=artifact)
            return dict(catalogue_revision=result["catalogue_revision"], parts_count=len(result["parts"]),
                        groups={key: len(value) for key, value in result["options"].items()}, artifact=artifact)
        if args.command == "robots" and not args.full:
            return dict(selection=result["selection"], robots=[{key: row[key] for key in
                        ("id", "name", "custom", "design_id", "design_revision") if key in row}
                        for row in result["robots"] if not row.get("deleted")], artifact=artifact)
        return dict(data=result, artifact=artifact)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", "--run-dir", dest="output")
    parser.add_argument("--project-root", default=Path(__file__).resolve().parent.parent, metavar="PROJECT_PATH",
                        help="Project checkout containing display (defaults to this checkout).")
    parser.add_argument("--base-url", choices=[BASE_URL], default=BASE_URL)
    parser.add_argument("command", choices=["robots", "status", "catalogue", "designs", "design", "new", "validate", "save", "publish", "wait"])
    parser.add_argument("--robot")
    parser.add_argument("--design-id")
    parser.add_argument("--name", default="New robot")
    parser.add_argument("--recipe")
    parser.add_argument("--thumbnail")
    parser.add_argument("--revision", type=int)
    parser.add_argument("--timeout", type=float, default=45)
    parser.add_argument("--part")
    parser.add_argument("--kind", choices=PART_KINDS)
    parser.add_argument("--group", choices=["chassis", "wheels", "weapons", "armor", "tires"])
    parser.add_argument("--full", action="store_true")
    parser.add_argument("--parts-direct", action="store_true",
                        help="Only expose individual parts and user-authored recipes.")
    args = parser.parse_args()
    try:
        if args.command in {"validate", "save"} and not args.recipe:
            raise ValueError("--recipe is required")
        if args.command == "publish" and not args.thumbnail:
            raise ValueError("--thumbnail must name a real rendered PNG")
        if not 0 <= args.timeout <= 120:
            raise ValueError("--timeout must be between 0 and 120 seconds")
        result = Client(args).run()
        print(compact(dict(ok=True, command=args.command, result=result)))
        return 2 if result.get("valid") is False or result.get("verified") is False else 0
    except Exception as error:
        print(compact(dict(ok=False, command=args.command, error=str(error)[:2000])))
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
