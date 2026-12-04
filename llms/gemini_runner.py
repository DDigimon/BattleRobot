"""Run the installed Gemini CLI with a private profile and the local Copilot adapter."""
from contextlib import contextmanager, suppress
import fcntl
from http.client import HTTPConnection, HTTPException
from importlib.util import module_from_spec, spec_from_file_location
import json
import os
from pathlib import Path
import re
from secrets import token_urlsafe
import shutil
import signal
import subprocess
import sys
from threading import Thread
from time import sleep
from uuid import UUID

from robot_tools import model_tools, write_text


LOOPBACK = "127.0.0.1"
GATEWAY_PORT = 4142
COPILOT_PORT = 4141


def get_json(port, path):
    connection = HTTPConnection(LOOPBACK, port, timeout=5)
    try:
        connection.request("GET", path)
        response = connection.getresponse()
        if response.status != 200:
            raise ValueError(f"Model gateway returned HTTP {response.status} for {path}")
        return json.loads(response.read(2 * 1024 * 1024))
    finally:
        connection.close()


@contextmanager
def gateway(model, installed):
    try:
        health = get_json(GATEWAY_PORT, "/health")
    except (OSError, HTTPException, ValueError):
        health = {}
    if model in health.get("models", []):
        key = (installed / "local-key").read_text().strip()
        if not key:
            raise ValueError("The existing Gemini adapter key is empty")
        yield GATEWAY_PORT, key
        return

    roster = get_json(COPILOT_PORT, "/models")
    if not model.startswith("gemini-") or not any(row.get("id") == model for row in roster.get("data", [])):
        raise ValueError(f"Copilot does not list Gemini model {model}")
    path = installed / "adapter.py"
    spec = spec_from_file_location("dg_run_gemini_adapter", path)
    adapter = module_from_spec(spec)
    spec.loader.exec_module(adapter)
    adapter.MODELS = (model,)
    # Gemini CLI also uses model aliases for internal helper requests.
    adapter.MODEL_ALIASES = {alias: model for alias in adapter.MODEL_ALIASES} | {"auto": model}
    key = token_urlsafe(32)
    with adapter.ThreadingHTTPServer((LOOPBACK, 0), adapter.GatewayHandler) as server:
        server.shared_key = key.encode("ascii")
        server.default_model = model
        worker = Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            yield server.server_port, key
        finally:
            server.shutdown()
            worker.join()


@contextmanager
def gemini_session(model, run_dir, python, mcp_args, *, profile_name="gemini-home"):
    executable = shutil.which("gemini")
    if not executable:
        installed_cli = Path.home() / ".local/node/bin/gemini"
        if not os.access(installed_cli, os.X_OK):
            raise ValueError("Gemini CLI is missing from PATH and ~/.local/node/bin")
        executable = str(installed_cli)
    if Path(profile_name).name != profile_name or profile_name in {"", ".", ".."}:
        raise ValueError("Invalid Gemini profile folder name")
    profile = run_dir / profile_name
    profile.mkdir(mode=0o700, exist_ok=True)
    settings_dir = profile / ".gemini"
    settings_dir.mkdir(mode=0o700, exist_ok=True)
    settings = {
        "security": {"auth": {"selectedType": "gemini-api-key"}},
        "general": {"enableAutoUpdate": False, "sessionRetention": {"enabled": False}},
        "telemetry": {"enabled": False},
        "ide": {"enabled": False},
        "tools": {"core": [f"mcp_robot_design_{tool['name']}"
                           for tool in model_tools("--parts-direct" in mcp_args)]},
        "mcp": {"allowed": ["robot_design"]},
        "mcpServers": {"robot_design": {"command": python, "args": mcp_args, "cwd": str(run_dir),
                                        "timeout": 80_000, "trust": True}},
    }
    write_text(settings_dir / "settings.json", json.dumps(settings, indent=2) + "\n")
    env = dict(os.environ)
    for name in ("GOOGLE_GENAI_USE_VERTEXAI", "GOOGLE_GENAI_USE_GCA", "GOOGLE_GENAI_USE_GEMMA",
                 "GOOGLE_API_KEY", "GEMINI_CLI_CUSTOM_HEADERS", "GEMINI_MODEL",
                 "GEMINI_CLI_SYSTEM_SETTINGS_PATH", "GEMINI_CLI_SYSTEM_DEFAULTS_PATH"):
        env.pop(name, None)
    env["NO_PROXY"] = ",".join(filter(None, (LOOPBACK, "localhost", env.get("NO_PROXY"))))
    env["no_proxy"] = env["NO_PROXY"]
    env["PATH"] = os.pathsep.join((str(Path(executable).parent), env.get("PATH", os.defpath)))
    installed = Path.home() / ".local/share/gemini-copilot"
    with gateway(model, installed) as (port, key):
        env.update(GEMINI_CLI_HOME=str(profile), GEMINI_API_KEY=key, GOOGLE_GENAI_API_VERSION="v1beta",
                   GOOGLE_GEMINI_BASE_URL=f"http://{LOOPBACK}:{port}")
        cmd = [executable, "--model", model, "--approval-mode", "default", "--skip-trust",
               "--output-format", "stream-json"]
        yield cmd, env


def saved_practice_setting(run_dir):
    settings_path = run_dir / "gemini-home" / ".gemini" / "settings.json"
    if not settings_path.is_file():
        raise ValueError(f"No saved Gemini profile in {run_dir}")
    saved = json.loads(settings_path.read_text(encoding="utf-8"))
    return "--practice" in saved["mcpServers"]["robot_design"]["args"]


def _read_events(path, offset=0):
    """Read the exact session ID and last provider error from the append-only log."""
    session_id, error = None, ""
    if not path.is_file():
        return session_id, error
    with path.open("rb") as events:
        events.seek(offset)
        for line in events:
            try:
                event = json.loads(line)
            except (UnicodeError, ValueError):
                continue
            if not isinstance(event, dict):
                continue
            if event.get("type") == "init":
                try:
                    observed = str(UUID(event["session_id"]))
                except (KeyError, TypeError, ValueError, AttributeError):
                    continue
                if session_id is not None and observed != session_id:
                    raise ValueError(f"Multiple Gemini session IDs in {path}")
                session_id, error = observed, ""
            if event.get("type") == "error" and event.get("severity") != "warning":
                error = str(event.get("message") or event.get("error") or "")
            if event.get("type") == "result" and event.get("status") == "error" and not error:
                error = str(event.get("error") or event.get("message") or "")
    return session_id, error


def _provider_blocked(message):
    return bool(re.search(r"policy|content.filter|blocked|prohibited|safety", message, re.I))


def _transient_failure(message):
    return bool(re.search(
        r"\b(429|502|503|504|ETIMEDOUT|ECONNRESET|ECONNREFUSED|UNAVAILABLE|DEADLINE_EXCEEDED)\b"
        r"|too many requests|temporarily unavailable|network error|fetch failed|socket hang up",
        message, re.I))


def _stop_group(child):
    # Gemini CLI can exit while its MCP subprocess is still handling a request.
    with suppress(ProcessLookupError):
        os.killpg(child.pid, signal.SIGTERM)
    with suppress(subprocess.TimeoutExpired):
        child.wait(timeout=5)
    with suppress(ProcessLookupError):
        os.killpg(child.pid, signal.SIGKILL)
    child.wait()


def _attempt(cmd, env, run_dir, prompt, timeout, lock_fd):
    log = run_dir / "gemini.jsonl"
    with log.open("a+b", buffering=0) as events, (run_dir / "gemini.stderr.log").open("ab") as errors:
        if events.tell():
            events.seek(-1, os.SEEK_END)
            if events.read(1) != b"\n":
                events.write(b"\n")
        offset = events.tell()
        with subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=events, stderr=errors,
                              cwd=run_dir, env=env, start_new_session=True, pass_fds=(lock_fd,)) as child:
            try:
                child.communicate(input=prompt.encode("utf-8"), timeout=timeout)
                returncode = child.returncode
            except subprocess.TimeoutExpired:
                returncode = 124
            finally:
                _stop_group(child)
    return returncode, *_read_events(log, offset)


def _resume_prompt(run_dir):
    revision = None
    for saved in run_dir.glob("saved-r*.json"):
        match = re.fullmatch(r"saved-r([1-9]\d*)\.json", saved.name)
        if match:
            candidate = int(match[1])
            with suppress(UnicodeError, ValueError):
                data = json.loads(saved.read_text(encoding="utf-8"))
                if isinstance(data, dict) and data.get("revision") == candidate:
                    revision = max(revision or 0, candidate)
    notes = "design-notes.md" if (run_dir / "design-notes.md").is_file() else "none yet"
    trials = sorted(run_dir.glob("practice-actuate-*"), key=lambda path: path.stat().st_mtime)
    recent = ", ".join(path.name for path in trials[-4:]) or "none yet"
    return (
        "Resume the same robot design run using the previous instructions and existing artifacts. "
        f"Latest saved revision: {revision}. Notes file: {notes}. "
        f"Recorded trial directories: {len(trials)}. Most recent: {recent}. "
        "Use read_file to reconcile existing notes and relevant evidence before changing anything. "
        "For trial details, read after.json or command-trace.json in its evidence directory. "
        "Check for an existing registration-r<revision>.json receipt before publishing. "
        "If a trial was interrupted, use its actual evidence and update design-notes.md; "
        "an interruption alone does not call for another trial. "
        "If you choose a new trial, prepare the exact registered revision again first. "
        "Continue from the saved state and decide when the design is ready."
    )


def _interrupted(signum, frame):
    raise KeyboardInterrupt


def run_gemini(model, run_dir, export_dir, python, mcp_args, prompt, *,
               timeout, resume, recovery_wait, recovery_attempts):
    log = run_dir / "gemini.jsonl"
    with (run_dir / ".gemini-launch.lock").open("ab") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise ValueError(f"Gemini already has an active process for {run_dir}") from None

        exported = (export_dir / "result.json", export_dir / "draft.json")
        if any(path.is_file() for path in exported):
            return 0

        session_id, error = _read_events(log) if resume else (None, "")
        if _provider_blocked(error):
            raise ValueError("Gemini stopped at a provider policy block")
        if resume and not session_id:
            raise ValueError(f"No recorded Gemini session ID in {log}")
        previous = signal.signal(signal.SIGTERM, _interrupted)
        try:
            for attempt in range(recovery_attempts + 1):
                text = _resume_prompt(run_dir) if session_id else prompt
                gateway_unavailable = False
                try:
                    with gemini_session(model, run_dir, python, mcp_args) as (cmd, env):
                        if session_id:
                            cmd = [*cmd, "--resume", session_id]
                        returncode, observed, error = _attempt(cmd, env, run_dir, text, timeout, lock.fileno())
                except (ConnectionError, TimeoutError):
                    gateway_unavailable = True
                    returncode, observed, error = 1, None, "Gemini gateway temporarily unavailable"
                if session_id and observed and observed != session_id:
                    raise ValueError(f"Gemini resumed a different session in {run_dir}")
                session_id = session_id or observed
                if any(path.is_file() for path in exported):
                    return 0
                signaled = returncode in (-signal.SIGHUP, -signal.SIGKILL, -signal.SIGTERM, 129, 137, 143)
                recoverable = returncode == 124 or signaled or _transient_failure(error)
                if _provider_blocked(error) or not recoverable or not (session_id or gateway_unavailable):
                    return returncode
                if attempt == recovery_attempts:
                    if session_id:
                        print(f"Gemini interrupted. To continue, use --resume-run {run_dir.name}.", file=sys.stderr)
                    else:
                        print(error, file=sys.stderr)
                    return returncode or 1
                print(f"Gemini interrupted; waiting {recovery_wait:g}s before resuming {run_dir.name}.",
                      file=sys.stderr, flush=True)
                sleep(recovery_wait)
        except KeyboardInterrupt:
            print(f"Gemini interrupted. To continue, use --resume-run {run_dir.name}.", file=sys.stderr)
            return 130
        finally:
            signal.signal(signal.SIGTERM, previous)
