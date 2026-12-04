#!/usr/bin/env python3
"""Stdio tools for a single browserless DG Robot War design run."""
import argparse
import base64
import hashlib
import json
import math
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import time
from uuid import uuid4

from assembly_api import PART_KINDS
from robot_session import Session

HERE = Path(__file__).resolve().parent
BASE_URL = "http://127.0.0.1:8766"


def schema(kind, **keywords):
    return {"type": kind, **keywords}


STRING = schema("string")
INTEGER = schema("integer")
NUMBER = schema("number")
BOOL = schema("boolean")
REVISION = schema("integer", minimum=1)


def tool(tool_name, description, required=(), **properties):
    return {"name": tool_name, "description": description, "inputSchema": {
        "type": "object", "properties": properties, "required": list(required),
        "additionalProperties": False}}


TOOLS = [
    tool("rules", "Read the current project RULE.md in full."),
    tool("robots", "List the running Unity roster and its current selection."),
    tool("catalogue", "Summarize the live catalogue and armor material IDs. Use group for options or part for an exact part or option ID.",
         group=schema("string", enum=["chassis", "wheels", "weapons", "armor", "tires"]), part=STRING),
    tool("assemble", "Use the official assembly layout for the chosen option IDs. Writes recipe.json and validates it.",
         ("name", "chassis", "wheels", "weapons", "battery_count"), name=STRING, chassis=STRING, wheels=STRING, weapons=STRING,
         armor=STRING, armor_material=STRING, battery_count=schema("integer", minimum=1, maximum=5)),
    tool("read_file", "Read a text file in your run directory.", ("path",), path=STRING),
    tool("write_file", "Write a run-local notes file (.md or .txt) or editable recipe JSON (recipe*.json).",
         ("path", "contents"), path=STRING, contents=STRING),
    tool("validate", "Validate an edited recipe using the official workshop validator.", recipe=STRING),
    tool("save", "Save a validated recipe to this run's design, producing its next revision.", recipe=STRING),
    tool("preview", "Render and inspect actual Unity part geometry from an exact saved design.", revision=REVISION),
    tool("registration_window", "Check when native Unity is idle and available for registration and PLAY.",
         wait_seconds=schema("number", minimum=0, maximum=30)),
    tool("publish", "Publish one exact saved revision and verify native Unity registration.", revision=REVISION),
    tool("practice", "Select, drive, or inspect your exact registered revision in native PLAY. Actuate returns measured telemetry, and frame returns a native JPEG.",
         ("action", "revision"), action=schema("string", enum=["status", "prepare", "actuate", "frame"]),
         revision=REVISION, new_round=BOOL, forward=schema("number", minimum=-1, maximum=1),
         turn=schema("number", minimum=-1, maximum=1), seconds=schema("number", minimum=0.15, maximum=5),
         weapon=schema("string", enum=list("QWER"))),
    tool("finalize", "Export one exact, natively verified revision and the run's design notes.", revision=REVISION),
    tool("export_draft", "Export a legal saved revision when native registration cannot complete.", revision=REVISION),
]
PARTS_DIRECT_DISABLED_TOOLS = {"assemble", "robots"}
PARTS_DIRECT_CATALOGUE = tool(
    "catalogue", "List individual parts, optionally by kind, or inspect an exact P- ID for part-local geometry.",
    kind=schema("string", enum=list(PART_KINDS)), part=STRING,
)
PRACTICE_TEXT = re.compile(
    r"practice-actuate-[0-9a-f]{10}/(before|after|during|cleanup|command-trace)\.json"
)
OWN_JSON = re.compile(
    r"recipe[^/]*\.json|saved(?:_design|-r[1-9][0-9]*)\.json|"
    r"validation\.json|(?:registration|publication)(?:-r[1-9][0-9]*)?\.json"
)


def model_tools(parts_direct):
    if not parts_direct:
        return TOOLS
    return [PARTS_DIRECT_CATALOGUE if item["name"] == "catalogue" else item
            for item in TOOLS if item["name"] not in PARTS_DIRECT_DISABLED_TOOLS]


def own_play_status(status, robot_id):
    selection = status.get("selection") or {}
    if selection.get("robot_id") != robot_id:
        return {"selected": False}
    streams = status.get("streams") or {}
    return {"selected": True, "selection": selection,
            "round": {key: (status.get("round") or {}).get(key)
                      for key in ("round_id", "round_revision", "selection_revision", "selected", "updated_at")},
            "streams": {robot_id: streams[robot_id]} if robot_id in streams else {}}


def json_read(path):
    return json.loads(path.read_text(encoding="utf-8"))


def json_write(path, value):
    write_text(path, json.dumps(value, ensure_ascii=False, indent=2, allow_nan=False) + "\n")


def write_text(path, contents):
    pending = path.with_name(f".{path.name}.{uuid4().hex}.tmp")
    try:
        with pending.open("x", encoding="utf-8") as handle:
            handle.write(contents)
            handle.flush()
            os.fsync(handle.fileno())
        if path.exists():
            pending.chmod(stat.S_IMODE(path.stat().st_mode))
        pending.replace(path)
    finally:
        pending.unlink(missing_ok=True)


class Run:
    def __init__(self, args):
        self.root = Path(args.project).resolve()
        self.directory = Path(args.run_dir).resolve()
        self.export = Path(args.export_dir).resolve()
        self.practice = args.practice
        self.parts_direct = getattr(args, "parts_direct", False)
        self.tool_schemas = {item["name"]: item["inputSchema"] for item in model_tools(self.parts_direct)}
        self.session = Session(BASE_URL, self.directory)
        self.env = dict(os.environ, ROBOT_LLM_RUN_DIR=str(self.directory),
                        ROBOT_LLM_PRACTICE="1" if self.practice else "0")

    def inside(self, filename):
        path = (self.directory / filename).resolve()
        if path.parent != self.directory or not filename or filename != Path(filename).name:
            raise ValueError("Use a filename inside this run directory")
        return path

    def registration_window(self, seconds):
        deadline = time.monotonic() + seconds
        while True:
            status = self.session.window()
            remaining = deadline - time.monotonic()
            if status["registration_ready"] or remaining <= 0:
                if self.parts_direct:
                    status = {key: status[key] for key in ("registration_ready", "practice_ready", "blockers")}
                return {**status, "play_enabled_for_run": self.practice}
            time.sleep(min(2, remaining))

    def practice_image(self, result):
        current = next((item for item in result.get("frames", []) if item.get("label") == "current"), None)
        if not current:
            return None
        relative = Path(current["path"])
        path = (self.directory / relative).resolve()
        if relative.is_absolute() or not path.is_relative_to(self.directory) or path.suffix.lower() not in {".jpeg", ".jpg"}:
            raise ValueError("Invalid frame path in PLAY evidence")
        if not 0 < path.stat().st_size <= 750_000:
            raise ValueError("Saved PLAY frame is outside the MCP image size limit")
        return path

    def command(self, args, stdin=None, timeout=70):
        result = subprocess.run(args, input=stdin, capture_output=True, text=True, encoding="utf-8",
                                cwd=self.directory, env=self.env, timeout=timeout)
        if result.returncode:
            raise ValueError((result.stderr.strip() or result.stdout.strip())[-6000:])
        return json.loads(result.stdout)

    def assembly(self, action, **arguments):
        cmd = [sys.executable, "-B", str(HERE / "assembly_api.py"), "--run-dir", str(self.directory),
               "--project-root", str(self.root), action]
        if self.parts_direct:
            cmd.append("--parts-direct")
        for key, value in arguments.items():
            if value is not None:
                cmd.extend(["--" + key.replace("_", "-"), str(value)])
        return self.command(cmd)["result"]

    def saved(self, revision):
        if revision is None:
            revision = json_read(self.inside("saved_design.json"))["revision"]
        return revision, self.inside(f"saved-r{revision}.json")

    def preview(self, revision):
        revision, saved = self.saved(revision)
        path = self.inside(f"preview-r{revision}.png")
        report = self.command([sys.executable, "-B", str(HERE / "render_preview.py"),
                               "--design", str(saved), "--project-root", str(self.root),
                               "--output", str(path)])
        return report, path

    def finalize(self, revision):
        revision, saved = self.saved(revision)
        receipt = self.assembly("wait", revision=revision, timeout=8)
        if not receipt.get("verified"):
            raise ValueError("Native registration must be verified before finalizing. Call publish first.")
        design = json_read(saved)
        tracked = json.dumps(design["design"], sort_keys=True,
                             separators=(",", ":"), allow_nan=False).encode()
        if hashlib.sha256(tracked).hexdigest() != receipt.get("recipe_sha256"):
            raise ValueError("Saved recipe does not match native registration evidence")
        notes = self.inside("design-notes.md").read_text(encoding="utf-8")
        if not notes.strip():
            raise ValueError("Write design-notes.md first")
        preview = self.inside(f"preview-r{revision}.png")
        if not preview.is_file():
            _, preview = self.preview(revision)
        result = {"design_id": receipt["design_id"], "revision": revision, "robot_id": receipt["robot_id"],
                  "design": str(self.export / "final_design.json"), "notes": str(self.export / "design-notes.md"),
                  "registration": str(self.export / "registration.json"), "preview": str(self.export / "preview.png"),
                  "run_dir": str(self.directory)}
        previous = self.export / "result.json"
        if previous.is_file():
            if json_read(previous) != result:
                raise ValueError("This run already exported a different revision")
            return result
        self.export.mkdir(parents=True, exist_ok=True)
        json_write(Path(result["design"]), design)
        json_write(Path(result["registration"]), receipt)
        write_text(Path(result["notes"]), notes)
        Path(result["preview"]).write_bytes(preview.read_bytes())
        json_write(previous, result)
        return result

    def export_draft(self, revision):
        revision, saved = self.saved(revision)
        design = json_read(saved)
        validation = design.get("validation") or {}
        if not validation.get("valid") or validation.get("total_mass_kg", float("inf")) > 120:
            raise ValueError("The saved revision must pass validation and the 120 kg limit")
        notes = self.inside("design-notes.md").read_text(encoding="utf-8")
        if not notes.strip():
            raise ValueError("Write design-notes.md first")
        _, preview = self.preview(revision)
        self.export.mkdir(parents=True, exist_ok=True)
        result = {"status": "awaiting_registration", "design_id": design["design_id"], "revision": revision,
                  "design": str(self.export / "candidate_design.json"), "notes": str(self.export / "design-notes.md"),
                  "preview": str(self.export / "candidate_preview.png"), "run_dir": str(self.directory)}
        json_write(Path(result["design"]), design)
        write_text(Path(result["notes"]), notes)
        Path(result["preview"]).write_bytes(preview.read_bytes())
        json_write(self.export / "draft.json", result)
        return result

    def handle(self, name, args):
        if name not in self.tool_schemas:
            raise ValueError(f"The {name} tool is unavailable in this run")
        if name == "rules":
            return (self.root / "RULE.md").read_text(encoding="utf-8"), None
        if name == "robots":
            return self.assembly(name), None
        if name == "registration_window":
            return self.registration_window(args.get("wait_seconds", 0)), None
        if name == "catalogue":
            if self.parts_direct:
                return self.assembly(name, **args), None
            if "part" in args:
                base = self.assembly(name)
                snapshot = json_read(self.inside("catalogue.json"))
                part_id = args["part"]
                if part_id in snapshot["parts"]:
                    return {"part_id": part_id, "part": snapshot["parts"][part_id],
                            "artifact": base["artifact"]}, None
                for group, options in snapshot["options"].items():
                    for option in options:
                        if option["id"] == part_id:
                            return {"group": group, "option": option, "artifact": base["artifact"]}, None
                raise ValueError(f"Unknown catalogue ID {part_id}. Call catalogue without arguments for exact option IDs.")
            result = self.assembly(name, **args)
            if "group" in args:
                result["options"] = [{k: v for k, v in row.items() if k != "instances"}
                                     for row in result["options"]]
            if not args:
                snapshot = json_read(self.inside("catalogue.json"))
                result["option_ids"] = {group: [row["id"] for row in entries]
                                        for group, entries in snapshot["options"].items() if group != "tires"}
            if not args or args.get("group") == "armor":
                policy = json_read(self.inside("catalogue.json"))["armor_policy"]
                result["armor_materials"] = [{"id": row["id"], "density_kg_m3": row["density_kg_m3"]}
                                             for row in policy["materials"]]
                result["default_armor_material"] = policy["default_material_id"]
            return result, None
        if name == "assemble":
            self.assembly("catalogue")
            if not self.inside("own_design.json").is_file():
                self.assembly("new", name=args["name"])
            result = self.command(["node", str(HERE / "seed_recipe.cjs"), str(self.root),
                                   str(self.inside("catalogue.json"))], stdin=json.dumps(args))
            recipe = self.inside("recipe.json")
            json_write(recipe, result["recipe"])
            validation = self.assembly("validate", recipe=str(recipe))
            return {"recipe": str(recipe), "layout": result["layout"], "validation": validation}, None
        if name == "read_file":
            requested = args["path"]
            if PRACTICE_TEXT.fullmatch(requested):
                path = self.directory / requested
                if path.resolve() != path:
                    raise ValueError("Use a trial evidence file inside this run directory")
            else:
                path = self.inside(requested)
                if self.parts_direct:
                    if requested == "catalogue.json":
                        self.assembly("catalogue")
                    elif path.suffix not in {".md", ".txt"} and not OWN_JSON.fullmatch(requested):
                        raise ValueError("Only this run's individual parts, notes, recipes and evidence are available")
            if path.stat().st_size > 250_000:
                raise ValueError("File exceeds the text tool limit")
            if self.parts_direct and PRACTICE_TEXT.fullmatch(requested) and path.name in {"before.json", "after.json"}:
                status = json_read(path)
                selected = (status.get("selection") or {}).get("robot_id")
                owned = (json_read(receipt).get("robot_id") for receipt in self.directory.glob("registration-r*.json"))
                if not selected or selected not in owned:
                    raise ValueError("Trial sample does not match a robot registered by this run")
                return own_play_status(status, selected), None
            return path.read_text(encoding="utf-8"), None
        if name == "write_file":
            path = self.inside(args["path"])
            if path.suffix == ".json" and path.name.startswith("recipe"):
                json.loads(args["contents"])
            elif path.suffix not in {".md", ".txt"}:
                raise ValueError("Only notes and editable recipes can be written")
            if len(args["contents"].encode()) > 250_000:
                raise ValueError("File exceeds the text tool limit")
            write_text(path, args["contents"])
            return {"file": str(path)}, None
        if name in {"validate", "save"}:
            return self.assembly(name, recipe=str(self.inside(args.get("recipe", "recipe.json")))), None
        if name == "preview":
            return self.preview(args.get("revision"))
        if name == "publish":
            revision, _ = self.saved(args.get("revision"))
            _, preview = self.preview(revision)
            return self.assembly("publish", revision=revision, thumbnail=str(preview)), None
        if name == "practice":
            action = args["action"]
            if not self.practice and action in {"prepare", "actuate"}:
                raise ValueError("PLAY mutations are disabled for this run")
            cmd = [sys.executable, "-B", str(HERE / "practice_api.py"), "--run-dir", str(self.directory),
                   "--base-url", BASE_URL, "--revision", str(args["revision"]), action]
            for key in ("forward", "turn", "seconds", "weapon"):
                if action == "actuate" and key in args:
                    cmd.extend(["--" + key, str(args[key])])
            if action == "prepare" and args.get("new_round"):
                cmd.append("--new-round")
            result = self.command(cmd)
            if self.parts_direct and action == "status":
                robot_id = result["robot"]["id"]
                result = {"ok": True, "robot_id": robot_id,
                          **own_play_status(result["status"], robot_id)}
            return result, self.practice_image(result) if action == "frame" else None
        if name == "finalize":
            return self.finalize(args.get("revision")), None
        if name == "export_draft":
            return self.export_draft(args.get("revision")), None
        raise ValueError("Unknown tool")


def call(run, params):
    name, args = params["name"], params.get("arguments", {})
    if name not in run.tool_schemas:
        raise ValueError(f"The {name} tool is unavailable in this run")
    spec = run.tool_schemas[name]
    if not isinstance(args, dict) or set(args) - spec["properties"].keys() or set(spec["required"]) - set(args):
        raise ValueError("Invalid tool arguments")
    kinds = {"string": (str,), "integer": (int,), "number": (int, float), "boolean": (bool,)}
    for key, value in args.items():
        prop = spec["properties"][key]
        if (type(value) not in kinds[prop["type"]]
                or (type(value) is float and not math.isfinite(value))
                or ("enum" in prop and value not in prop["enum"])
                or ("minimum" in prop and value < prop["minimum"])
                or ("maximum" in prop and value > prop["maximum"])):
            raise ValueError(f"Invalid argument {key}")
    value, image = run.handle(name, args)
    content = [{"type": "text", "text": value if isinstance(value, str) else json.dumps(value, ensure_ascii=False)}]
    if image:
        mime = "image/jpeg" if image.suffix.lower() in {".jpg", ".jpeg"} else "image/png"
        content.append({"type": "image", "mimeType": mime,
                        "data": base64.b64encode(image.read_bytes()).decode("ascii")})
    return {"content": content}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--project", required=True)
    parser.add_argument("--run-dir", required=True)
    parser.add_argument("--export-dir", required=True)
    parser.add_argument("--practice", action="store_true")
    parser.add_argument("--parts-direct", action="store_true")
    run = Run(parser.parse_args())
    for line in sys.stdin:
        request = json.loads(line)
        if "id" not in request:
            continue
        method = request.get("method")
        params = request.get("params", {})
        response = {"jsonrpc": "2.0", "id": request["id"]}
        if method == "initialize":
            supported = {"2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25"}
            version = params.get("protocolVersion")
            response["result"] = {"protocolVersion": version if version in supported else "2025-11-25",
                                  "capabilities": {"tools": {}},
                                  "serverInfo": {"name": "robot_design", "version": "1.0.0"}}
        elif method == "ping":
            response["result"] = {}
        elif method == "tools/list":
            response["result"] = {"tools": model_tools(run.parts_direct)}
        elif method == "tools/call":
            try:
                response["result"] = call(run, params)
            except (ValueError, KeyError, OSError, TypeError, subprocess.SubprocessError) as exc:
                response["result"] = {"isError": True, "content": [{"type": "text", "text": str(exc)}]}
        else:
            response["error"] = {"code": -32601, "message": "Method not found"}
        print(json.dumps(response, ensure_ascii=False, allow_nan=False), flush=True)


if __name__ == "__main__":
    main()
