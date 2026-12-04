#!/usr/bin/env python3
"""Run the DG Robot War design prompt with a selectable CLI and model."""
import argparse
from contextlib import nullcontext
from ipaddress import ip_address
import json
import os
from pathlib import Path
import re
import shutil
from string import Template
import subprocess
import sys
from datetime import datetime, timezone
from urllib.parse import urlsplit
from uuid import uuid4

HERE = Path(__file__).resolve().parent
PROJECT = HERE.parent
PROVIDER = "copilot_api"
PARTS_DIRECT = "parts-direct"
FACTORY_PARAMS_FIRST = "factory-params-first"
STRICT_PROMPT_MARKER = "\n## Start with the rules and individual parts\n"
RUN_ID = r"[0-9]{8}T[0-9]{6}Z-[0-9a-f]{8}"
FACTORY_PARAMETERS_FILE = "factory_robot_parameters.json"
FACTORY_PARAMETER_SOURCES = (
    "robot_catalogue.json",
    "battery_defaults.json",
    "tuning_defaults.json",
    "damage_defaults.json",
)
STRICT_CODEX_DISABLED_FEATURES = (
    "shell_tool",
    "unified_exec",
    "in_app_browser",
    "view_image",
    "image_generation",
)


def model_name(value):
    name = "gpt-6.2-sol" if value == "gpt6.2-sol" else value
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._-]{0,79}", name):
        raise argparse.ArgumentTypeError("Model name must contain only letters, digits, dots, underscores or hyphens")
    return name


def paths(model, runner="codex", design_mode=None, *, project, results_root):
    slug = "gpt6.2-sol" if model == "gpt-6.2-sol" else model
    run_id = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ") + "-" + uuid4().hex[:8]
    work = results_root / "LLMs" / {"codex": "Codex", "gemini": "Gemini", "grok": "GrokBuild"}[runner] / model
    exports = project / "llms_creates" / slug
    if design_mode is not None:
        work /= design_mode
        exports /= design_mode
    return work, work / "runs" / run_id, exports / run_id


def config(key, value):
    return ["-c", key + "=" + json.dumps(value)]


def loopback_url(value):
    if not isinstance(value, str) or any(character.isspace() for character in value):
        return False
    try:
        url = urlsplit(value)
        if (url.scheme not in ("http", "https") or not url.hostname or url.username is not None
                or url.password is not None or url.query or url.fragment):
            return False
        if url.port is not None and url.port == 0:
            return False
        return url.hostname == "localhost" or ip_address(url.hostname).is_loopback
    except ValueError:
        return False


def copilot_provider():
    import tomllib

    directory = Path(os.environ.get("CODEX_HOME") or Path.home() / ".codex").expanduser()
    try:
        with (directory / "config.toml").open("rb") as handle:
            providers = tomllib.load(handle).get("model_providers", {})
    except (OSError, UnicodeError, tomllib.TOMLDecodeError):
        raise ValueError("Cannot read the Codex Copilot provider configuration") from None
    provider = providers.get(PROVIDER) if isinstance(providers, dict) else None
    if (not isinstance(provider, dict) or not isinstance(provider.get("name"), str)
            or not provider["name"].strip() or provider.get("wire_api") != "responses"):
        raise ValueError("Codex Copilot must have a named Responses provider")
    if not loopback_url(provider.get("base_url")) or (
        "model_catalog_url" in provider and not loopback_url(provider["model_catalog_url"])
    ):
        raise ValueError("Codex Copilot URLs must be loopback HTTP(S) endpoints without credentials")
    allowed = ("name", "base_url", "model_catalog_url", "wire_api", "requires_openai_auth", "supports_websockets")
    for key in ("requires_openai_auth", "supports_websockets"):
        if key in provider and type(provider[key]) is not bool:
            raise ValueError(f"Codex Copilot {key} must be a Boolean")
    return {key: provider[key] for key in allowed if key in provider}


def robot_tool_args(args, run_dir, export_dir, *, parts_direct=False):
    mcp_args = ["-B", str(HERE / "robot_tools.py"), "--project", str(args.project_root),
                "--run-dir", str(run_dir), "--export-dir", str(export_dir)]
    if parts_direct:
        mcp_args.append("--parts-direct")
    if args.practice:
        mcp_args.append("--practice")
    return mcp_args


def codex_command(args, run_dir, mcp_args, *, parts_direct=False):
    executable = shutil.which("codex")
    if not executable:
        raise ValueError("Codex CLI is missing from PATH")
    cmd = [executable, "--ask-for-approval", "never", "exec"]
    if parts_direct:
        cmd.append("--ignore-user-config")
        for feature in STRICT_CODEX_DISABLED_FEATURES:
            cmd.extend(["--disable", feature])
        for key, value in copilot_provider().items():
            cmd.extend(config(f"model_providers.{PROVIDER}.{key}", value))
    cmd.extend(["--ephemeral", "--skip-git-repo-check",
                "--sandbox", "read-only", "--model", args.model, "--cd", str(run_dir), "--json"])
    for key, value in {
        "model_provider": PROVIDER,
        "model_reasoning_effort": "medium",
        "web_search": "disabled",
        "mcp_servers.robot_design.command": sys.executable,
        "mcp_servers.robot_design.args": mcp_args,
        "mcp_servers.robot_design.tool_timeout_sec": 80,
        "mcp_servers.robot_design.default_tools_approval_mode": "approve",
    }.items():
        cmd.extend(config(key, value))
    return cmd + ["-"]


def report_result(runner, directory, export, returncode):
    result = export / "result.json"
    if result.is_file():
        print(result.read_text(encoding="utf-8"), end="")
    if returncode:
        print(f"{runner} exited with status {returncode}. Logs are in {directory}", file=sys.stderr)
        return 130 if returncode == 130 else 1
    if not result.is_file():
        draft = export / "draft.json"
        if draft.is_file():
            print(draft.read_text(encoding="utf-8"), end="")
            return 2
        print(f"{runner} finished without finalizing a design. Logs are in {directory}", file=sys.stderr)
        return 1
    return 0


def launch_gemini(args, directory, export, prompt, *, parts_direct, resume):
    from gemini_runner import run_gemini

    mcp_args = robot_tool_args(args, directory, export, parts_direct=parts_direct)
    return run_gemini(args.model, directory, export, sys.executable, mcp_args, prompt,
                      timeout=args.timeout, resume=resume, recovery_wait=args.gemini_recovery_wait,
                      recovery_attempts=args.gemini_recovery_attempts)


def run():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--project-root", type=Path, default=PROJECT, metavar="PROJECT_PATH",
                        help="Project checkout containing RULE.md and display (defaults to this checkout).")
    parser.add_argument("--results-root", type=Path, metavar="RESULTS_PATH",
                        help="Directory outside the project for the LLMs workspace. Defaults to "
                             "DG_ROBOT_WAR_RESULTS_ROOT or a results directory beside the project.")
    parser.add_argument("--runner", choices=("codex", "gemini", "grok"),
                        help="Defaults to Gemini CLI for Gemini models and Codex otherwise. Select grok for Grok Build.")
    parser.add_argument("--model", type=model_name,
                        help="Copilot model ID. Defaults to grok-4.7 for Grok Build or gpt-6.2-sol otherwise.")
    parser.add_argument("--design-mode", choices=(PARTS_DIRECT, FACTORY_PARAMS_FIRST),
                        help="Design workflow and output subfolder (default: parts-direct).")
    parser.add_argument("--practice", action=argparse.BooleanOptionalAction, default=None,
                        help="Allow native PLAY tests while the session is idle (enabled for new runs).")
    parser.add_argument("--timeout", type=int,
                        help="Timeout in seconds. For Gemini, applies to each attempt and defaults to unlimited (0). "
                             "Other runners default to 1800.")
    parser.add_argument("--gemini-recovery-wait", type=int, default=30,
                        help="Seconds to wait before automatically resuming an interrupted Gemini session (default: 30).")
    parser.add_argument("--gemini-recovery-attempts", type=int, default=2,
                        help="Maximum automatic Gemini session recoveries per launch (default: 2).")
    parser.add_argument("--dry-run", action="store_true", help="Print the resolved English prompt without calling the model.")
    existing = parser.add_mutually_exclusive_group()
    existing.add_argument("--register-run", metavar="RUN_ID", help="Publish and finalize an existing candidate after Unity is available.")
    existing.add_argument("--resume-run", metavar="RUN_ID", help="Resume an interrupted Gemini CLI run using its saved session.")
    args = parser.parse_args()
    if args.model is None:
        args.model = "grok-4.7" if args.runner == "grok" else "gpt-6.2-sol"
    if args.runner is None:
        args.runner = "gemini" if args.model.startswith("gemini-") else "codex"
    if args.timeout is not None and (args.timeout < 0 or (args.timeout == 0 and args.runner != "gemini")):
        parser.error("--timeout must be positive (0 means unlimited for Gemini)")
    args.timeout = (args.timeout or None) if args.runner == "gemini" else (args.timeout or 1800)
    if args.gemini_recovery_wait < 0 or args.gemini_recovery_attempts < 0:
        parser.error("Gemini recovery settings must be non-negative")
    args.project_root = args.project_root.expanduser().resolve()
    results_root = args.results_root or Path(os.environ.get("DG_ROBOT_WAR_RESULTS_ROOT")
                                             or args.project_root.parent / "results")
    args.results_root = results_root.expanduser().resolve()
    path_options = dict(project=args.project_root, results_root=args.results_root)
    design_mode = args.design_mode or PARTS_DIRECT
    work, directory, export = paths(args.model, args.runner, design_mode, **path_options)
    if directory.resolve().is_relative_to(args.project_root):
        parser.error("Fill in --results-root with a path for the LLMs workspace outside the project.")
    if args.resume_run:
        if args.runner != "gemini" or args.dry_run or not re.fullmatch(RUN_ID, args.resume_run):
            parser.error("--resume-run requires Gemini and a valid run ID")
        from gemini_runner import saved_practice_setting

        directory = directory.parent / args.resume_run
        export = export.parent / args.resume_run
        if not directory.is_dir():
            raise ValueError(f"Gemini run directory was not found: {directory}")
        if design_mode == PARTS_DIRECT:
            try:
                stored_prompt = (directory / "prompt.md").read_text(encoding="utf-8")
            except (OSError, UnicodeError):
                raise ValueError(f"Cannot verify the saved parts-direct prompt for run {args.resume_run}") from None
            if STRICT_PROMPT_MARKER not in stored_prompt:
                raise ValueError("This Gemini run predates strict parts-direct. Start a new parts-direct run.")
        practice = saved_practice_setting(directory)
        if args.practice is not None and args.practice != practice:
            parser.error("A resumed run must use its original practice setting")
        args.practice = practice
        print(json.dumps({"runner": args.runner, "model": args.model, "design_mode": design_mode,
                          "run_dir": str(directory), "export_dir": str(export), "resume": True}), flush=True)
        returncode = launch_gemini(args, directory, export, None,
                                   parts_direct=design_mode == PARTS_DIRECT, resume=True)
        return report_result(args.runner, directory, export, returncode)
    if args.register_run:
        if args.dry_run or args.practice is True or not re.fullmatch(RUN_ID, args.register_run):
            parser.error("--register-run requires a valid run ID and is a registration-only operation")
        from robot_tools import Run, json_read

        directory = directory.parent / args.register_run
        export = export.parent / args.register_run
        if args.design_mode is None and not (export / "draft.json").is_file():
            _, legacy_directory, legacy_export = paths(args.model, args.runner, **path_options)
            directory = legacy_directory.parent / args.register_run
            export = legacy_export.parent / args.register_run
        draft = json_read(export / "draft.json")
        revision = draft["revision"]
        tools = Run(argparse.Namespace(project=args.project_root, run_dir=directory, export_dir=export, practice=False))
        registration, _ = tools.handle("publish", {"revision": revision})
        if not registration.get("verified"):
            print(f"Native registration is still pending for run {args.register_run}", file=sys.stderr)
            return 2
        print(json.dumps(tools.finalize(revision), ensure_ascii=False, indent=2))
        return 0
    if args.practice is None:
        args.practice = True
    parts_direct = design_mode == PARTS_DIRECT
    prompt_paths = dict(
        project=args.project_root, work_dir=work, run_dir=directory, export_dir=export,
        practice="enabled if the shared session is idle" if args.practice else "disabled for this run",
    )
    if parts_direct:
        prompt = Template((HERE / "design_prompt_parts_direct.md").read_text(encoding="utf-8")).substitute(**prompt_paths)
    else:
        project_references = (
            f"Reference {args.project_root}/display/README.md for runtime details, "
            f"{args.project_root}/display/assembly_catalogue.json and {args.project_root}/display/assembly_materials.json "
            f"for the tracked catalogue and materials, and {args.project_root}/data/elements/by_function/README.md "
            "for the parts index."
        )
        roster_route = "GET /api/robots, "
        workflow = Template((HERE / "design_prompt_factory_params_first.md").read_text(encoding="utf-8")).substitute(
            project=args.project_root,
        ).strip()
        prompt = Template((HERE / "design_prompt.md").read_text(encoding="utf-8")).substitute(
            design_workflow=workflow, project_references=project_references, roster_route=roster_route, **prompt_paths,
        )
    if parts_direct and args.runner == "grok":
        prompt = prompt.replace("First call robot_design.rules",
                                "First call robot_design__rules using Grok Build use_tool", 1)
    if args.dry_run:
        print(prompt, end="")
        return 0
    if not (args.project_root / "RULE.md").is_file():
        raise ValueError(f"Project rules are missing from {args.project_root}")
    factory_parameters = None
    if not parts_direct:
        sources = [args.project_root / "display" / name for name in FACTORY_PARAMETER_SOURCES]
        factory_parameters = json.dumps(
            {str(source): json.loads(source.read_text(encoding="utf-8")) for source in sources},
            ensure_ascii=False, indent=2,
        ) + "\n"
    directory.mkdir(parents=True, exist_ok=False)
    if factory_parameters is not None:
        (directory / FACTORY_PARAMETERS_FILE).write_text(factory_parameters, encoding="utf-8")
    (directory / "prompt.md").write_text(prompt, encoding="utf-8")
    print(json.dumps({"runner": args.runner, "model": args.model, "design_mode": design_mode, "run_dir": str(directory),
                      "export_dir": str(export)}), flush=True)
    if args.runner == "gemini":
        returncode = launch_gemini(args, directory, export, prompt, parts_direct=parts_direct, resume=False)
        return report_result(args.runner, directory, export, returncode)
    mcp_args = robot_tool_args(args, directory, export, parts_direct=parts_direct)
    if args.runner == "grok":
        from grok_runner import grok_session

        cli = grok_session(args.model, directory, sys.executable, mcp_args)
    else:
        cli = nullcontext((codex_command(args, directory, mcp_args, parts_direct=parts_direct), None))
    with cli as (cmd, env):
        with (directory / f"{args.runner}.jsonl").open("wb") as events, (directory / f"{args.runner}.stderr.log").open("wb") as errors:
            completed = subprocess.run(cmd, input=prompt.encode(), stdout=events, stderr=errors,
                                       cwd=directory, env=env, timeout=args.timeout)
    return report_result(args.runner, directory, export, completed.returncode)


if __name__ == "__main__":
    try:
        sys.exit(run())
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print(str(error), file=sys.stderr)
        sys.exit(1)
