"""Run Grok Build against the existing loopback Copilot Responses proxy."""

from contextlib import closing, contextmanager
import hmac
from http.client import HTTPConnection, HTTPException
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import secrets
import shutil
from threading import Thread

LOOPBACK = "127.0.0.1"
COPILOT_PORT = 4141
RELAY_KEY = "DG_ROBOT_GROK_RELAY_KEY"
MODEL_ALIAS = "copilot-grok"


class ResponsesRelay(BaseHTTPRequestHandler):
    def log_message(self, format, *args):
        pass

    def do_POST(self):
        if self.path not in {"/responses", "/v1/responses"}:
            self.send_error(404)
            return
        expected = f"Bearer {self.server.relay_key}"
        if not hmac.compare_digest(self.headers.get("Authorization", "").encode(), expected.encode()):
            self.send_error(401)
            return
        try:
            length = int(self.headers["Content-Length"])
            if length < 0:
                raise ValueError("Invalid content length")
            body = self.rfile.read(length)
            payload = json.loads(body)
        except (TypeError, ValueError):
            self.send_error(400, "Expected a JSON Responses request")
            return
        if not isinstance(payload, dict) or payload.get("model") != self.server.model:
            self.send_error(400, "Wrong model for this relay")
            return
        with closing(HTTPConnection(LOOPBACK, COPILOT_PORT)) as upstream:
            try:
                upstream.request("POST", "/v1/responses", body=body, headers={
                    "Content-Type": "application/json",
                    "Accept": self.headers.get("Accept", "text/event-stream, application/json"),
                })
                response = upstream.getresponse()
            except (OSError, HTTPException):
                self.send_error(502, "Copilot Responses proxy unavailable")
                return
            self.send_response(response.status)
            for name in ("Content-Type", "Content-Length", "Content-Encoding"):
                value = response.getheader(name)
                if value is not None:
                    self.send_header(name, value)
            self.send_header("Connection", "close")
            self.end_headers()
            self.close_connection = True
            try:
                while chunk := response.read1(65536):
                    self.wfile.write(chunk)
                    self.wfile.flush()
            except (OSError, HTTPException):
                return


@contextmanager
def copilot_relay(model):
    with ThreadingHTTPServer((LOOPBACK, 0), ResponsesRelay) as server:
        server.model = model
        server.relay_key = secrets.token_urlsafe(32)
        worker = Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            yield f"http://{LOOPBACK}:{server.server_port}/v1", server.relay_key
        finally:
            server.shutdown()
            worker.join()


def grok_executable():
    found = shutil.which("grok")
    installed = Path.home() / ".local/bin/grok"
    if not found and not os.access(installed, os.X_OK):
        raise ValueError("Grok Build is missing from PATH and ~/.local/bin/grok")
    return found or str(installed)


@contextmanager
def grok_session(model, run_dir, python, mcp_args):
    profile = run_dir / ".grok-build"
    profile.mkdir(mode=0o700)
    with copilot_relay(model) as (base_url, relay_key):
        config = [
            "[models]", f"default = {json.dumps(MODEL_ALIAS)}",
            "[cli]", "auto_update = false",
            f"[model.{MODEL_ALIAS}]", f"model = {json.dumps(model)}",
            f"base_url = {json.dumps(base_url)}", f"env_key = {json.dumps(RELAY_KEY)}",
            'api_backend = "responses"', 'reasoning_summary = "none"',
            "supports_backend_search = false",
            "[compat.claude]", "mcps = false", "[compat.cursor]", "mcps = false",
            "[mcp_servers.robot_design]", f"command = {json.dumps(python)}",
            f"args = {json.dumps(mcp_args)}", "enabled = true", "tool_timeout_sec = 80",
        ]
        (profile / "config.toml").write_text("\n".join(config) + "\n", encoding="utf-8")
        env = dict(os.environ)
        for name in ("XAI_API_KEY", "XAI_BASE_URL", "GROK_MODELS_BASE_URL", "GROK_MODELS_LIST_URL", "GROK_MODEL"):
            env.pop(name, None)
        no_proxy = ",".join(filter(None, (LOOPBACK, "localhost", env.get("NO_PROXY"))))
        env.update(GROK_HOME=str(profile), NO_PROXY=no_proxy, no_proxy=no_proxy)
        env[RELAY_KEY] = relay_key
        cmd = [
            grok_executable(), "--no-auto-update", "--cwd", str(run_dir),
            "--prompt-file", str(run_dir / "prompt.md"), "--model", MODEL_ALIAS,
            "--output-format", "streaming-json", "--tools", "search_tool,use_tool",
            "--permission-mode", "dontAsk",
            "--allow", "MCPTool(robot_design__*)", "--no-plan", "--no-subagents", "--no-memory",
            "--disable-web-search",
        ]
        yield cmd, env
