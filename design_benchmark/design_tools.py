"""Expose the shipped workshop and native PLAY clients to a parts-direct agent."""

from __future__ import annotations

import hashlib
import json
import os
import re
import subprocess
import sys
from pathlib import Path
from uuid import uuid4

SIM_URL = "http://127.0.0.1:8766"
CANDIDATES = ("A", "B", "C")
PART_KINDS = ["chassis", "wheel", "tire", "weapon", "accessory"]
# The shipped catalogue assigns individual IDs to these preassembled options.
BUNDLED_PART_IDS = {"P-0015", "P-0020"}
STRING = {"type": "string"}
CANDIDATE = {"type": "string", "enum": list(CANDIDATES)}
REVISION = {"type": "integer", "minimum": 1}
AXIS = {"type": "number", "minimum": -1, "maximum": 1}
VECTOR = {"type": "array", "items": {"type": "number"}, "minItems": 3, "maxItems": 3}
NULLABLE_STRING = {"type": ["string", "null"]}


def object_schema(required=(), **properties):
    return {"type": "object", "properties": properties, "required": list(required),
            "additionalProperties": False}


def tool(name, description, required=(), **properties):
    return {"type": "function", "function": {
        "name": name, "description": description, "parameters": object_schema(required, **properties),
    }}


INSTANCE = object_schema(
    ("instance_id", "part_id", "parent_instance_id", "position_m", "rotation_deg", "mount_id", "scale"),
    instance_id=STRING, part_id=STRING, parent_instance_id=NULLABLE_STRING, position_m=VECTOR,
    rotation_deg=VECTOR, mount_id=NULLABLE_STRING, scale={"type": "number"}, armor_material=STRING,
)
RECIPE = object_schema(
    ("schema_version", "catalogue_revision", "name", "instances", "weapon_bindings", "battery"),
    schema_version={"type": "integer", "enum": [4]}, catalogue_revision=STRING, name=STRING,
    instances={"type": "array", "items": INSTANCE},
    weapon_bindings={"type": "array", "items": object_schema(
        ("slot", "instance_id"), slot={"type": "integer", "minimum": 0, "maximum": 3},
        instance_id=STRING)},
    battery=object_schema(("count",), count={"type": "integer", "minimum": 1, "maximum": 5}),
)

TOOLS = [
    tool("read_rules", "Read the complete bundled simulation rules first."),
    tool("list_parts", "List individual parts, the catalogue revision, coordinates, batteries and materials.",
         kind={"type": "string", "enum": PART_KINDS}),
    tool("get_part", "Read local geometry, mechanics and compatibility for one exact numbered part.",
         ("part_id",), part_id=STRING),
    tool("register_design", "Validate, archive, render and register a complete hand-authored recipe. "
         "Use the same candidate letter to save another revision. Specify transforms for every part.",
         ("candidate", "recipe"), candidate=CANDIDATE, recipe=RECIPE),
    tool("start_trial", "Prepare a fresh native Unity PLAY round for an exact registered revision.",
         ("candidate", "revision"), candidate=CANDIDATE, revision=REVISION),
    tool("send_controls", "Run a bounded native control burst for the active trial. "
         "Axes are in [-1, 1], with +forward driving ahead. An optional Q/W/E/R sends one weapon edge. "
         "Returns measured motion and saves the native trajectory.",
         ("forward", "turn", "seconds"), forward=AXIS, turn=AXIS,
         seconds={"type": "number", "minimum": 0.15, "maximum": 5},
         weapon={"type": "string", "enum": list("QWER")}),
    tool("observe_trial", "Capture the active robot's latest native telemetry and save a frame locally."),
    tool("finish_trial", "Archive the current trial after its bounded control bursts have released control."),
    tool("save_note", "Save an original outcome, reason to win, and operating strategy for this revision. "
         "After every trial, including an interruption, call this before the next trial.",
         ("candidate", "revision", "outcome", "why_it_can_win", "usage_strategy"),
         candidate=CANDIDATE, revision=REVISION, outcome=STRING, why_it_can_win=STRING, usage_strategy=STRING),
    tool("select_design", "Record the exact chosen revision, case for choosing it, and operating strategy.",
         ("candidate", "revision", "reason", "usage_strategy"),
         candidate=CANDIDATE, revision=REVISION, reason=STRING, usage_strategy=STRING),
]


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8"))


def write(path, data):
    temporary = path.with_name(f".{path.name}.{uuid4().hex}.tmp")
    try:
        temporary.write_text(data, encoding="utf-8")
        temporary.replace(path)
    finally:
        temporary.unlink(missing_ok=True)


def write_json(path, value):
    write(path, json.dumps(value, ensure_ascii=False, indent=2, allow_nan=False) + "\n")


def note_text(text):
    if not isinstance(text, str) or not text.strip() or len(text) > 12_000:
        raise ValueError("Provide non-empty text of at most 12,000 characters for every note field.")
    return text.strip()


class DesignTools:
    tool_definitions = TOOLS

    def __init__(self, base_url: str, output_dir: Path, runtime_dir: Path):
        if base_url.rstrip("/") != SIM_URL:
            raise ValueError(f"The bundled workshop uses {SIM_URL}. Start it on this machine at port 8766.")
        self.runtime = runtime_dir.resolve()
        self.output = output_dir.resolve()
        if self.output.is_relative_to(self.runtime):
            raise ValueError("Choose an output directory outside the extracted simulator.")
        required = ["RULE.md", "llms/assembly_api.py", "llms/render_preview.py",
                    "llms/practice_api.py", "display/assembly_runtime_catalogue.json"]
        if any(not (self.runtime / filename).is_file() for filename in required):
            raise ValueError("Point --runtime-dir to the extracted BattleRobot Linux runtime root.")
        self.output.mkdir(parents=True, exist_ok=True)
        self.rules_read = False
        self.catalogue_revision = None
        self.rules_sha256 = hashlib.sha256((self.runtime / "RULE.md").read_bytes()).hexdigest()
        self.trial = None
        self.pending_note = None
        self.complete = False
        self.signatures = {entry["function"]["name"]: entry["function"]["parameters"] for entry in TOOLS}

    def call(self, name, args):
        schema = self.signatures.get(name)
        if not schema or not isinstance(args, dict):
            raise ValueError("Unknown tool or invalid arguments.")
        if set(args) - schema["properties"].keys() or set(schema["required"]) - args.keys():
            raise ValueError(f"Use the declared fields for {name}.")
        if not self.rules_read and name != "read_rules":
            raise ValueError("Call read_rules first.")
        if self.complete and name != "read_rules":
            raise ValueError("The final selection is already saved.")
        return getattr(self, name)(**args)

    def candidate_dir(self, candidate):
        if candidate not in CANDIDATES:
            raise ValueError("Choose candidate A, B, or C.")
        directory = self.output / candidate
        directory.mkdir(exist_ok=True)
        return directory

    def relative(self, filename):
        return str(Path(filename).resolve().relative_to(self.output))

    def command(self, directory, script, args, timeout=90):
        env = {key: value for key, value in os.environ.items()
               if key in {"PATH", "HOME", "TMPDIR", "LANG", "LC_ALL"}}
        env.update(ROBOT_LLM_RUN_DIR=str(directory), ROBOT_LLM_PRACTICE="1")
        try:
            process = subprocess.run(
                [sys.executable, "-B", str(self.runtime / "llms" / script), *args],
                cwd=directory, env=env, text=True, encoding="utf-8", capture_output=True,
                timeout=timeout, check=False,
            )
        except subprocess.TimeoutExpired as exc:
            raise ValueError(f"{script} timed out; see the candidate directory for any recorded evidence.") from exc
        try:
            result = json.loads(process.stdout or process.stderr)
        except json.JSONDecodeError:
            raise ValueError(f"{script} exited without a JSON response (code {process.returncode}).") from None
        if process.returncode not in (0, 2) or result.get("ok") is False:
            error = str(result.get("error", "The simulator operation failed."))
            raise ValueError(error.replace(str(self.output) + "/", "").replace(str(self.runtime), "<runtime>"))
        return result.get("result", result)

    def assembly(self, directory, action, **args):
        flags = ["--run-dir", str(directory), "--project-root", str(self.runtime), action, "--parts-direct"]
        for key, value in args.items():
            flags.extend((f"--{key}", str(value)))
        return self.command(directory, "assembly_api.py", flags)

    def read_rules(self):
        self.rules_read = True
        return {"rules": (self.runtime / "RULE.md").read_text(encoding="utf-8"),
                "sha256": self.rules_sha256}

    def list_parts(self, kind=None):
        if kind is not None and kind not in PART_KINDS:
            raise ValueError("Unknown part kind.")
        data = self.assembly(self.output, "catalogue", **({"kind": kind} if kind else {}))
        self.catalogue_revision = data["catalogue_revision"]
        del data["artifact"]
        data["parts"] = [part for part in data["parts"] if part["id"] not in BUNDLED_PART_IDS]
        return data

    def get_part(self, part_id):
        if not isinstance(part_id, str) or not re.fullmatch(r"P-\d{4}", part_id, flags=re.ASCII):
            raise ValueError("Use an exact individual part ID of the form P-0000.")
        if part_id in BUNDLED_PART_IDS:
            raise ValueError("This entry is a preassembled option. Use an individual part from list_parts.")
        part = self.assembly(self.output, "catalogue", part=part_id)["part"]
        if "geometry_overlaps_with" in part:
            part["geometry_overlaps_with"] = [p for p in part["geometry_overlaps_with"] if p not in BUNDLED_PART_IDS]
        return part

    def register_design(self, candidate, recipe):
        if self.trial or self.pending_note:
            raise ValueError("Finish the active trial and save its note before registering a revision.")
        if not self.catalogue_revision:
            raise ValueError("Call list_parts for the current catalogue revision first.")
        if not isinstance(recipe, dict) or recipe.get("catalogue_revision") != self.catalogue_revision:
            raise ValueError("Use the current catalogue revision returned by list_parts.")
        instances = recipe.get("instances")
        if not isinstance(instances, list) or any(not isinstance(row, dict) for row in instances):
            raise ValueError("Provide each part instance as an object in the instances list.")
        for instance in instances:
            if not isinstance(instance.get("part_id"), str):
                raise ValueError("Each instance must have an individual part ID.")
            if instance["part_id"] in BUNDLED_PART_IDS or instance.get("mount_id") is not None:
                raise ValueError("Use individual parts with explicit transforms and a null mount_id.")
        directory = self.candidate_dir(candidate)
        file = directory / "recipe.json"
        write_json(file, recipe)
        validation = self.assembly(directory, "validate", recipe=file)
        if not validation.get("valid") or not validation.get("competition_mass_120kg"):
            return {"candidate": candidate, "valid": False, "validation": validation}
        saved = self.assembly(directory, "save", recipe=file)
        revision = saved["revision"]
        recipe_version = directory / f"recipe-r{revision}.json"
        write_json(recipe_version, recipe)
        preview = directory / f"preview-r{revision}.png"
        result = {"candidate": candidate, "name": recipe["name"], "revision": revision,
                  "design_id": saved["design_id"], "validation": validation,
                  "recipe": self.relative(recipe_version),
                  "saved_design": self.relative(directory / f"saved-r{revision}.json"), "registered": False}
        try:
            if not preview.is_file():
                self.command(directory, "render_preview.py", [
                    "--project-root", str(self.runtime), "--design", str(directory / f"saved-r{revision}.json"),
                    "--output", str(preview),
                ])
            result["preview"] = self.relative(preview)
            receipt = self.assembly(directory, "publish", revision=revision, thumbnail=preview, timeout=45)
            result["registered"] = receipt.get("verified") is True
            result["registration_state"] = receipt.get("state")
            if result["registered"]:
                result["robot_id"] = receipt["robot_id"]
                result["receipt"] = self.relative(directory / f"registration-r{revision}.json")
        except ValueError as error:
            result["registration_error"] = str(error)
        write_json(directory / f"candidate-r{revision}.json", result)
        return result

    def saved(self, candidate, revision):
        if type(revision) is not int or revision < 1:
            raise ValueError("Use a saved positive integer revision.")
        path = self.candidate_dir(candidate) / f"candidate-r{revision}.json"
        if not path.is_file():
            raise ValueError("That candidate revision has not been saved in this run.")
        return read_json(path)

    def practice(self, trial, action, flags=()):
        directory = self.candidate_dir(trial["candidate"])
        return self.command(directory, "practice_api.py", [
            "--run-dir", str(directory), "--base-url", SIM_URL, "--revision", str(trial["revision"]),
            action, *flags,
        ], timeout=30)

    def trial_file(self, trial):
        return self.candidate_dir(trial["candidate"]) / f"trial-{trial['trial_id']}.json"

    def start_trial(self, candidate, revision):
        if self.trial or self.pending_note:
            raise ValueError("Finish the current trial and save its note before starting another.")
        saved = self.saved(candidate, revision)
        if not saved["registered"]:
            raise ValueError("This saved revision needs verified native registration before PLAY.")
        trial = {"trial_id": uuid4().hex[:12], "candidate": candidate, "revision": revision,
                 "robot_id": saved["robot_id"], "status": "preparing", "bursts": []}
        try:
            prepared = self.practice(trial, "prepare", ("--new-round",))
        except ValueError as error:
            trial.update(status="interrupted", error=str(error))
            write_json(self.trial_file(trial), trial)
            self.pending_note = trial
            return trial
        trial.update(status="active", context=prepared.get("context"))
        self.trial = trial
        write_json(self.trial_file(trial), trial)
        return {**trial, "record": self.relative(self.trial_file(trial))}

    def require_trial(self):
        if self.trial is None:
            raise ValueError("Start a registered candidate's native trial first.")
        return self.trial

    def send_controls(self, forward, turn, seconds, weapon=None):
        trial = self.require_trial()
        if any(type(axis) not in {int, float} or not -1 <= axis <= 1 for axis in (forward, turn)):
            raise ValueError("Both control axes must be numbers in [-1, 1].")
        if type(seconds) not in {int, float} or not 0.15 <= seconds <= 5:
            raise ValueError("A control burst must last 0.15 to 5 seconds.")
        if weapon is not None and weapon not in ("Q", "W", "E", "R"):
            raise ValueError("Choose one equipped Q/W/E/R weapon, or omit the weapon field.")
        flags = ["--forward", str(forward), "--turn", str(turn), "--seconds", str(seconds)]
        if weapon is not None:
            flags.extend(("--weapon", weapon))
        inputs = {"forward": forward, "turn": turn, "seconds": seconds, "weapon": weapon}
        directory = self.candidate_dir(trial["candidate"])
        prior_traces = set(directory.glob("practice-actuate-*/command-trace.json"))
        try:
            result = self.practice(trial, "actuate", flags)
            burst = {key: result[key] for key in ("frames", "measurements", "samples", "native_release_confirmed")}
            burst["frames"] = [dict(frame, path=self.relative(directory / frame["path"])) for frame in burst["frames"]]
            burst["trajectory"] = self.relative(Path(result["evidence"]) / "command-trace.json")
        except ValueError as error:
            burst = {"native_release_confirmed": False, "error": str(error)}
            new_traces = set(directory.glob("practice-actuate-*/command-trace.json")) - prior_traces
            if len(new_traces) == 1:
                burst["trajectory"] = self.relative(new_traces.pop())
        burst["controls"] = inputs
        trial["bursts"].append(burst)
        write_json(self.trial_file(trial), trial)
        return burst

    def observe_trial(self):
        trial = self.require_trial()
        result = self.practice(trial, "frame")
        observation = {"frame": self.relative(result["frame"]), "measurements": result["measurements"]}
        trial.setdefault("observations", []).append(observation)
        write_json(self.trial_file(trial), trial)
        return observation

    def finish_trial(self):
        trial = self.require_trial()
        trial["status"] = "tested" if any(row["native_release_confirmed"] for row in trial["bursts"]) else "interrupted"
        write_json(self.trial_file(trial), trial)
        self.trial = None
        self.pending_note = trial
        return {"status": trial["status"], "candidate": trial["candidate"], "revision": trial["revision"],
                "trial_id": trial["trial_id"], "record": self.relative(self.trial_file(trial))}

    def save_note(self, candidate, revision, outcome, why_it_can_win, usage_strategy):
        self.saved(candidate, revision)
        if self.trial:
            raise ValueError("Finish the active trial first.")
        trial = self.pending_note
        if trial and (candidate, revision) != (trial["candidate"], trial["revision"]):
            raise ValueError("Save the note for the exact revision of the trial just finished.")
        body = (f"# Candidate {candidate} · revision {revision}\n\n"
                f"## Outcome\n\n{note_text(outcome)}\n\n"
                f"## Why it can win\n\n{note_text(why_it_can_win)}\n\n"
                f"## Usage strategy\n\n{note_text(usage_strategy)}\n")
        directory = self.candidate_dir(candidate)
        path = directory / f"notes-r{revision}.md"
        if trial:
            archive = directory / f"notes-trial-{trial['trial_id']}.md"
            write(archive, body)
            trial["note"] = self.relative(archive)
            write_json(self.trial_file(trial), trial)
        write(path, body)
        self.pending_note = None
        return {"note": self.relative(path), "trial_id": trial["trial_id"] if trial else None}

    def select_design(self, candidate, revision, reason, usage_strategy):
        if self.trial or self.pending_note:
            raise ValueError("Finish and annotate the active or most recent trial first.")
        chosen = self.saved(candidate, revision)
        summaries = {}
        for letter in CANDIDATES:
            directory = self.output / letter
            versions = [read_json(path) for path in directory.glob("candidate-r*.json")]
            versions.sort(key=lambda entry: entry["revision"])
            trials = [read_json(path) for path in sorted(directory.glob("trial-*.json"))]
            latest = versions[-1] if versions else None
            checked_revision = revision if letter == candidate else (latest or {}).get("revision")
            checked = next((entry for entry in versions if entry["revision"] == checked_revision), {})
            tested = checked.get("registered") and any(
                row["revision"] == checked_revision and row["status"] == "tested" and row.get("note")
                for row in trials
            )
            summaries[letter] = {
                "revisions": versions, "compared_revision": checked_revision, "tested": bool(tested),
                "trials": [dict(trial, record=self.relative(self.trial_file(trial))) for trial in trials],
            }
        complete = all(entry["tested"] for entry in summaries.values())
        result = {"status": "complete" if complete else "incomplete",
                  "rules_sha256": self.rules_sha256, "catalogue_revision": self.catalogue_revision,
                  "selected": chosen, "reason": note_text(reason), "usage_strategy": note_text(usage_strategy),
                  "candidates": summaries}
        write_json(self.output / "result.json", result)
        self.write_report(result)
        self.complete = True
        return {"result": "result.json", "status": result["status"], "candidate": candidate,
                "revision": revision, "name": chosen["name"],
                "tested_candidates": [letter for letter, entry in summaries.items() if entry["tested"]]}

    def write_report(self, result):
        selected = result["selected"]
        lines = ["# BattleRobot design report", "",
                 f"Run status: **{result['status']}**", "",
                 f"Selected **{selected['candidate']} · {selected['name']} · r{selected['revision']}**", "",
                 "## Why the model chose it", "", result["reason"], "",
                 "## Usage strategy", "", result["usage_strategy"], ""]
        for letter, summary in result["candidates"].items():
            lines.extend([f"## Candidate {letter}", ""])
            if not summary["revisions"]:
                lines.extend(["No saved design.", ""])
            for version in summary["revisions"]:
                revision = version["revision"]
                state = "registered" if version["registered"] else "saved, registration unverified"
                lines.extend([f"### {version['name']} · r{revision}", "",
                              f"{state.capitalize()} · [Recipe]({version['recipe']})", ""])
                if version.get("preview"):
                    lines.extend([f"![Candidate {letter} revision {revision}]({version['preview']})", ""])
                for trial in summary["trials"]:
                    if trial["revision"] != revision:
                        continue
                    links = [f"[Native trace {index}]({burst['trajectory']})"
                             for index, burst in enumerate(trial["bursts"], 1) if burst.get("trajectory")]
                    if trial.get("note"):
                        links.append(f"[Model note]({trial['note']})")
                    lines.append(f"- [{trial['status'].capitalize()} trial]({trial['record']})"
                                 + (" · " + " · ".join(links) if links else ""))
                lines.append("")
        write(self.output / "REPORT.md", "\n".join(lines))
