#!/usr/bin/env python3
"""Shared loopback generation fence and short, cooperative operation window.

No game operation is sent here. A session only GETs diagnostics, creates its
run-local immutable generation receipt on mutation_headers(), and optionally
locks the same local file used by practice_api.exclusive_client().
"""
from contextlib import contextmanager
import errno
import fcntl
import http.client
import json
import os
from pathlib import Path
import stat
import time
from urllib.parse import urlencode, urlsplit


class SessionError(ValueError):
    """Unavailable, stale, busy, or unverifiable runtime session."""


class Session:
    def __init__(self, base_url, run_dir):
        parsed = urlsplit(base_url)
        try:
            port = parsed.port
        except ValueError as error:
            raise SessionError("Invalid loopback API port") from error
        if (parsed.scheme != "http" or parsed.hostname != "127.0.0.1"
                or port is None or not 1 <= port <= 65535
                or parsed.netloc != f"127.0.0.1:{port}"
                or parsed.path not in ("", "/") or parsed.query or parsed.fragment):
            raise SessionError("API must be one explicitly supplied http://127.0.0.1:<port> origin")
        if not Path(run_dir).is_absolute():
            raise SessionError("Run directory must be absolute")
        self.run_dir = Path(run_dir).resolve(strict=True)
        if not self.run_dir.is_dir():
            raise SessionError("Run directory must already exist")
        self.port = port
        self.base_url = f"http://127.0.0.1:{port}"
        self.receipt_path = self.run_dir / "runtime-generation.json"
        self._pinned = None

    def _get(self, route):
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=3)
        try:
            connection.request("GET", route)
            response = connection.getresponse()
            body = response.read(6 * 1024 * 1024 + 1)
            if len(body) > 6 * 1024 * 1024:
                raise SessionError("Oversized runtime diagnostic response")
            if response.status != 200:
                raise SessionError(f"GET {route} returned HTTP {response.status}")
            value = json.loads(body)
            if not isinstance(value, dict):
                raise SessionError("Runtime diagnostic is not a JSON object")
            return value
        except (OSError, http.client.HTTPException, ValueError) as error:
            raise SessionError(str(error)) from error
        finally:
            connection.close()

    @staticmethod
    def _reset(value):
        fields = {key: value.get(key) for key in
                  ("generation", "data_generation", "phase", "available")}
        generation, data = fields["generation"], fields["data_generation"]
        if (type(generation) is not int or type(data) is not int
                or not 0 <= data <= generation <= 9007199254740991
                or fields["phase"] not in {"idle", "running", "complete", "error"}
                or type(fields["available"]) is not bool):
            raise SessionError("Invalid factory-reset diagnostic contract")
        return fields

    @staticmethod
    def _available(reset):
        # A verified rollback is phase=error, available=true in the platform.
        if reset["available"] is not True or reset["phase"] not in {"idle", "complete", "error"}:
            raise SessionError("Runtime reset/recovery is not available")

    def _read_pin(self):
        # O_EXCL creates the receipt without overwriting. Another process may
        # observe its brief initial write; incomplete/crashed receipts fail closed.
        for attempt in range(20):
            try:
                fd = os.open(self.receipt_path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
            except FileNotFoundError:
                return None
            try:
                info = os.fstat(fd)
                if not stat.S_ISREG(info.st_mode) or info.st_size > 8192:
                    raise SessionError("Generation receipt must be a bounded regular file")
                with os.fdopen(fd, "rb") as source:
                    fd = None
                    value = json.loads(source.read(8193))
            except (json.JSONDecodeError, UnicodeDecodeError):
                if attempt == 19:
                    raise SessionError("Generation receipt is incomplete or corrupt; refusing to repin") from None
                time.sleep(.01)
                continue
            finally:
                if fd is not None:
                    os.close(fd)
            if (not isinstance(value, dict) or type(value.get("schema_version")) is not int
                    or value["schema_version"] != 1
                    or value.get("base_url") != self.base_url
                    or value.get("run_dir") != str(self.run_dir)
                    or type(value.get("generation")) is not int
                    or type(value.get("data_generation")) is not int
                    or not 0 <= value["data_generation"] <= value["generation"] <= 9007199254740991):
                raise SessionError("Generation receipt does not belong to this run and runtime")
            return value
        raise SessionError("Cannot verify generation receipt")

    def _check_pin(self, reset, pin):
        if pin is not None and any(pin[key] != reset[key] for key in ("generation", "data_generation")):
            raise SessionError("Runtime generation changed; this run must not mutate the new runtime")
        if self._pinned is not None and pin != self._pinned:
            raise SessionError("Generation receipt changed or disappeared during this session")

    def mutation_headers(self):
        reset = self._reset(self._get("/api/reset"))
        self._available(reset)
        pin = self._read_pin()
        self._check_pin(reset, pin)
        if pin is None:
            proposed = dict(schema_version=1, base_url=self.base_url, run_dir=str(self.run_dir),
                            generation=reset["generation"], data_generation=reset["data_generation"],
                            pinned_at=time.time())
            body = (json.dumps(proposed, sort_keys=True, allow_nan=False) + "\n").encode()
            try:
                fd = os.open(self.receipt_path, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600)
            except FileExistsError:
                pass
            else:
                with os.fdopen(fd, "wb") as output:
                    output.write(body)
                    output.flush()
                    try:
                        os.fsync(output.fileno())
                    except OSError as error:
                        if error.errno not in {errno.EINVAL, errno.ENOSYS, errno.EOPNOTSUPP}:
                            raise
            pin = self._read_pin()
            if pin is None:
                raise SessionError("Generation receipt disappeared before it was verified")
            self._check_pin(reset, pin)
        # A reset racing receipt creation must leave this run fenced, not repinned.
        latest = self._reset(self._get("/api/reset"))
        self._available(latest)
        self._check_pin(latest, pin)
        self._pinned = pin
        return {"X-DG-Reset-Generation": str(pin["generation"])}

    def window(self):
        result = dict(registration_ready=False, practice_ready=False, blockers=[],
                      selection=None, reset=None, debug_edit_lock=None, control=None,
                      wars=None, native=None, passive_scene=None)
        blockers = result["blockers"]
        try:
            reset = self._reset(self._get("/api/reset"))
            result["reset"] = reset
            self._available(reset)
            self._check_pin(reset, self._read_pin())
            roster = self._get("/api/robots")
            selected = roster.get("selection")
            if not isinstance(selected, dict) or not isinstance(selected.get("robot_id"), str):
                raise SessionError("Current selection is unavailable")
            result["selection"] = selected
            query = "?" + urlencode({"robot": selected["robot_id"]})
            status = self._get("/api/status" + query)
            # The native writer can update the image before its matching telemetry.
            for _ in range(5):
                sample = (status.get("streams") or {}).get(selected["robot_id"], {})
                if (status.get("selection") != selected or sample.get("physics_error")
                        or all(sample.get(key) is True for key in ("running", "fresh", "telemetry_fresh"))):
                    break
                time.sleep(0.06)
                status = self._get("/api/status" + query)
            if status.get("selection") != selected:
                blockers.append("selection_changed")
            lock, control = status.get("debug_edit_lock"), status.get("control")
            result.update(debug_edit_lock=lock, control=control)
            if not isinstance(lock, dict) or lock.get("locked") is not False:
                blockers.append("edit_locked_or_unconfirmed")
            if not isinstance(control, dict) or control.get("command_fresh") is not False:
                blockers.append("control_live_or_unconfirmed")
            wars = self._get("/api/wars" + query)
            config, actual = wars.get("config"), wars.get("actual")
            result["wars"] = {key: wars.get(key) for key in ("config", "connection", "actual")}
            if not isinstance(config, dict) or type(config.get("started")) is not bool:
                blockers.append("wars_state_unconfirmed")
            elif config["started"] and (not isinstance(actual, dict) or actual.get("terminal") is not True):
                blockers.append("wars_started_or_result_unconfirmed")
            # Initial, unstarted WARS with actual=null is an idle state.
            streams = status.get("streams")
            stream = streams.get(selected["robot_id"], {}) if isinstance(streams, dict) else {}
            if not isinstance(stream, dict):
                stream = {}
            battery = stream.get("battery") if isinstance(stream, dict) else None
            native = {key: stream.get(key) for key in
                      ("state", "running", "fresh", "telemetry_fresh", "command_fresh", "physics_error")}
            native["powered"] = battery.get("powered") if isinstance(battery, dict) else None
            native["ready"] = (all(stream.get(key) is True for key in ("running", "fresh", "telemetry_fresh"))
                               and not stream.get("physics_error") and isinstance(battery, dict)
                               and not battery.get("error"))
            result["native"] = native
            if not native["ready"]:
                blockers.append("native_unavailable_or_faulted")
            if native["powered"] is not False:
                blockers.append("native_powered_or_unconfirmed")
            if native["command_fresh"] is not False:
                blockers.append("native_control_live_or_unconfirmed")
            scene = self._get("/api/debug-scene" + query)
            result["passive_scene"] = {key: scene.get(key) for key in
                                       ("effective_enabled", "scene_revision", "selected")}
            if scene.get("effective_enabled") is not False:
                blockers.append("passive_scene_live_or_unconfirmed")
            latest = self._reset(self._get("/api/reset"))
            self._available(latest)
            if any(reset[key] != latest[key] for key in ("generation", "data_generation")):
                blockers.append("runtime_generation_changed_during_diagnostics")
            self._check_pin(latest, self._read_pin())
            result["registration_ready"] = not blockers
            result["practice_ready"] = not blockers
        except (OSError, ValueError, KeyError, TypeError) as error:
            blockers.append(str(error))
        return result

    @contextmanager
    def exclusive_window(self):
        # Identical path/protocol to practice_api.exclusive_client(). Do not nest
        # these two contexts: choose exactly one around an operation.
        path = f"/tmp/dg-robot-llm-practice-{os.getuid()}-{self.port}.lock"
        fd = os.open(path, os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW | os.O_NONBLOCK, 0o600)
        try:
            info = os.fstat(fd)
            if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid()
                    or info.st_nlink != 1 or stat.S_IMODE(info.st_mode) != 0o600):
                raise SessionError("Invalid local robot operation lock")
            try:
                fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError as error:
                raise SessionError("Another robot client holds the operation window") from error
            yield self.window()
        finally:
            os.close(fd)
