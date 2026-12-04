"""Explicit, recoverable factory reset of this deployment's game data only.

The epoch/journal and archives live outside game data. Logs and program/assets
are never reset. A failed or interrupted transaction never lowers the epoch.
"""

import contextlib
import fcntl
import hashlib
import importlib.util
import json
import math
import os
from pathlib import Path
import signal
import threading
import time
import uuid

DEFAULT_CAPTURE = dict(fps=30, width=1280, height=800, jpeg_quality=85)
MAX_SAFE = 9007199254740991


class ResetError(ValueError):
    def __init__(self, message, code="reset_conflict"):
        super().__init__(message)
        self.code = code


def _uuid(value):
    try:
        return isinstance(value, str) and str(uuid.UUID(value)) == value
    except (ValueError, TypeError, AttributeError):
        return False


def _read(path):
    if path.is_symlink() or path.stat().st_size > 4 * 1024 * 1024:
        raise ResetError("Invalid factory reset state", "reset_recovery_required")
    value = json.loads(path.read_text())
    if not isinstance(value, dict):
        raise ResetError("Invalid factory reset state", "reset_recovery_required")
    return value


def _write(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_name(path.name + ".reset.tmp")
    with temporary.open("w") as stream:
        os.chmod(temporary, 0o600)
        json.dump(value, stream, ensure_ascii=False, allow_nan=False, sort_keys=True)
        stream.flush()
        os.fsync(stream.fileno())
    temporary.replace(path)
    descriptor = os.open(path.parent, os.O_RDONLY)
    try:
        os.fsync(descriptor)
    finally:
        os.close(descriptor)


def balances(directory):
    """Only observe Native checkpoints; never synthesize or credit a balance."""
    result = {}
    for pattern, key in (("*_battery_state.json", "remaining_wh"), ("wars/red/*_battery_state.json", "remaining_wh"),
                         ("*health.json", "hp"), ("wars/*health.json", "hp"), ("wars/health/*/*.json", "hp")):
        for path in directory.glob(pattern):
            if path.name.endswith(".guard.json"):
                continue
            value = _read(path)
            if key in value:
                result[path.relative_to(directory).as_posix()] = dict(value=value[key], identity={
                    name:value.get(name) for name in ("robot_id", "subject_robot_id", "participant_side", "round_revision", "round_id", "config_revision", "battery_id", "max_hp")})
    return result


class ManagedRuntime:
    """Adapter to the existing identity-fenced manager, under its own flock."""
    def __init__(self, runtime_root, data_root):
        path = runtime_root / "manage_runtime.py"
        spec = importlib.util.spec_from_file_location("factory_owned_manager", path)
        self.manager = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(self.manager)
        self.runtime_root, self.data_root = runtime_root, data_root
        if self.manager.ROOT != runtime_root or self.manager.PREVIEW != data_root:
            raise ResetError("Factory reset manager namespace mismatch")

    @contextlib.contextmanager
    def exclusive(self):
        with (self.runtime_root / "data/manager.lock").open("a") as stream:
            fcntl.flock(stream, fcntl.LOCK_EX)
            yield

    def snapshot(self):
        m = self.manager
        registry = m.read_json(m.REGISTRY)
        records = registry.get("processes", [])
        if (len(records) != 2 or {r.get("kind") for r in records} != {"unity", "display"}
                or not all(m.matches(record) for record in records)):
            raise ResetError("Cannot verify both owned Native/display identities")
        native = next(record for record in records if record["kind"] == "unity")
        threads = None
        raw = (Path("/proc")/str(native["identity"]["pid"])/"environ").read_bytes()
        for item in raw.split(b"\0"):
            if item.startswith(b"LP_NUM_THREADS="):
                value = item.split(b"=", 1)[1].decode("ascii")
                if value.isdigit() and 1 <= int(value) <= 64:
                    threads = value
        return dict(registry=registry, software=registry.get("software_gl", True),
                    capture=m.capture_settings(), lp_num_threads=threads)

    def stop(self, snapshot=None):
        m = self.manager
        registry = snapshot["registry"] if snapshot is not None else m.read_json(m.REGISTRY)
        records = registry.get("processes", [])
        for record in records:
            current = m.identity(record.get("identity", {}).get("pid"))
            if current is not None and not m.matches(record):
                raise ResetError("Owned process identity changed; refusing to signal it")
        original_terminate = m.terminate
        def graceful(record):
            expected = record["identity"]
            current = m.identity(expected["pid"])
            if current is None:
                return True
            if not m.matches(record):
                raise ResetError("Owned process changed before graceful shutdown")
            os.kill(expected["pid"], signal.SIGTERM)
            deadline = time.monotonic()+5
            while m.identity(expected["pid"]) == expected:
                if time.monotonic() >= deadline:
                    raise ResetError("Native/display did not flush and exit; refusing forced reset")
                time.sleep(.05)
            return True
        m.terminate = graceful
        try:
            m.stop_registry(registry)
        finally:
            m.terminate = original_terminate
        deadline = time.monotonic() + 5
        while any(m.identity(record["identity"]["pid"]) == record["identity"] for record in records):
            if time.monotonic() >= deadline:
                raise ResetError("Owned Native/display did not exit; data was not moved")
            time.sleep(.05)
        # The manager lock prevents a competing managed start. A standalone
        # writer in this exact namespace must also prevent any directory swap.
        for proc in Path("/proc").iterdir():
            if not proc.name.isdigit():
                continue
            current = m.identity(int(proc.name))
            if current and current["exe"] == str(m.PLAYER.resolve()) and str(self.data_root) in current["argv"]:
                raise ResetError("An unregistered Native still uses the game-data directory")

    def start(self, snapshot, factory):
        m = self.manager
        original = m.environment
        def environment(software):
            values = original(software)
            if snapshot.get("lp_num_threads"):
                values["LP_NUM_THREADS"] = snapshot["lp_num_threads"]
            else:
                values.pop("LP_NUM_THREADS", None)
            return values
        m.environment = environment
        try:
            m.start(snapshot["software"], DEFAULT_CAPTURE if factory else snapshot["capture"])
        finally:
            m.environment = original
        value = m.read_json(m.REGISTRY)
        if not all(m.matches(record) for record in value.get("processes", [])):
            raise ResetError("Restarted Native/display identities are not confirmed")
        return next(record["identity"] for record in value["processes"] if record["kind"] == "unity")

    def verify(self, identity, factory, before):
        m = self.manager
        deadline = time.monotonic() + 8
        while time.monotonic() < deadline:
            if m.identity(identity["pid"]) != identity:
                raise ResetError("Restarted Native exited during verification")
            ack = m.read_json(self.data_root/"roster_round_ack.json")
            value = balances(self.data_root)
            if factory:
                if (ack.get("robot_count") == 10 and set(ack.get("robot_ids", [])) == set(m.ROBOT_IDS)
                        and ack.get("round_revision") == 0 and ack.get("round_id") == "initial"
                        and len([k for k in value if k.endswith("_battery_state.json")]) == 20
                        and len([k for k in value if k.endswith("health.json")]) >= 3
                        and all(row["value"] == (120 if name.endswith("_battery_state.json") else 1000) for name, row in value.items())
                        and not (self.data_root/"custom_robots/registry.json").exists()
                        and not (self.data_root/"roster_wars.json").exists()):
                    return
            elif (set(before) <= set(value) and all(value[name]["identity"] == row["identity"]
                    and value[name]["value"] <= row["value"] + .000001 for name, row in before.items())):
                return
            time.sleep(.1)
        raise ResetError("Factory/rollback Native checkpoints did not verify")


class FactoryResetController:
    def __init__(self, data_root, runtime_root, *, control_lock, lifecycle=None, clock=time.time, settle_seconds=2.1):
        self.data_root, self.runtime_root = Path(data_root).absolute(), Path(runtime_root).absolute()
        self.control_lock, self.clock = control_lock, clock
        self.lifecycle, self.settle_seconds = lifecycle, settle_seconds
        self.meta = self.runtime_root/"data/factory_reset"
        self.meta.mkdir(parents=True, exist_ok=True)
        if self.meta.is_symlink() or self.data_root.is_symlink():
            raise ResetError("Factory reset directories must be physical directories")
        self._lock = threading.RLock()
        self._worker = None
        self._closed = False
        self._path = self.meta/"state.json"
        jobs = self.meta/"jobs"
        newest = None
        for path in jobs.glob("*.json"):
            job = _read(path)
            self._validate_state(job)
            if newest is None or job.get("generation", -1) > newest.get("generation", -1):
                newest = job
        if self._path.exists():
            self._state = _read(self._path)
            self._validate_state(self._state)
            if newest is not None and newest["generation"] > self._state["generation"]:
                self._state = newest
        else:
            if newest is not None:
                self._state = newest
            elif (self.data_root/"factory_generation.json").exists():
                raise ResetError("Reset generation journal is missing; verified recovery is required")
            else:
                self._state = dict(schema_version=1, generation=0, data_generation=0, phase="idle", stage="idle",
                    available=True, request_id=None, job_generation=None, counts={}, archive_id=None, error="",
                    confirmation_token=str(uuid.uuid4()), confirmation_expires_at=self.clock()+60)
                _write(self._path, self._state)
        if self._state["phase"] == "running":
            self._state.update(phase="error", stage="recovery_required", available=False,
                               error="An interrupted reset needs verified archive recovery")
            _write(self.meta/"jobs"/(self._state["request_id"]+".json"), self._state)
            _write(self._path, self._state)

    @staticmethod
    def _validate_state(value):
        if (type(value.get("schema_version")) is not int or value["schema_version"] != 1
                or type(value.get("generation")) is not int or type(value.get("data_generation")) is not int
                or not 0 <= value["data_generation"] <= value["generation"] <= MAX_SAFE
                or value.get("phase") not in {"idle", "running", "complete", "error"}
                or type(value.get("available")) is not bool
                or not isinstance(value.get("stage"), str) or not isinstance(value.get("error"), str)
                or not isinstance(value.get("counts"), dict)
                or value.get("request_id") is not None and not _uuid(value["request_id"])
                or value.get("confirmation_token") is not None and not _uuid(value["confirmation_token"])
                or type(value.get("confirmation_expires_at")) not in (int, float)
                or not math.isfinite(value["confirmation_expires_at"])):
            raise ResetError("Invalid reset generation; refusing to reset it to zero", "reset_recovery_required")

    @property
    def generation(self):
        with self._lock:
            return self._state["generation"]

    def epochs(self):
        with self._lock:
            return {key:self._state[key] for key in ("generation", "data_generation")}

    def assert_available(self, expected_generation=None):
        with self._lock:
            value = self._state
            if expected_generation is not None and expected_generation != value["generation"]:
                raise ResetError("This page belongs to an older factory-reset generation", "reset_generation_changed")
            if value["phase"] == "running":
                raise ResetError("Factory reset is in progress", "reset_in_progress")
            if not value["available"]:
                raise ResetError("Factory reset requires verified recovery", "reset_recovery_required")

    @contextlib.contextmanager
    def mutation_scope(self, header):
        try:
            expected = int(header) if isinstance(header, str) and header.isdigit() else None
        except ValueError:
            expected = None
        if expected is None:
            raise ResetError("Fetch the current factory-reset generation before making changes", "reset_generation_changed")
        self.assert_available(expected)
        with self.control_lock:
            self.assert_available(expected)
            yield

    def _counts(self):
        registry = self.data_root/"custom_robots/registry.json"
        try:
            customs = len(_read(registry).get("robots", [])) if registry.exists() else 0
        except (OSError, ValueError):
            customs = -1
        drafts = self.data_root/"custom_designs"
        return dict(custom_robots=customs, design_drafts=sum(p.is_dir() and not p.is_symlink() for p in drafts.iterdir()) if drafts.exists() else 0,
                    tuning_profiles=sum(1 for _ in self.data_root.glob("*_tuning.json")),
                    battery_profiles=sum(1 for _ in self.data_root.glob("*_battery.json")))

    def status(self, request_id=None):
        with self._lock:
            value = dict(self._state)
            if request_id is not None:
                if not _uuid(request_id):
                    raise ResetError("Invalid reset request UUID")
                path = self.meta/"jobs"/(request_id+".json")
                if not path.exists():
                    raise FileNotFoundError("Unknown reset request")
                job = _read(path)
                value.update({key:job[key] for key in ("phase", "stage", "request_id", "job_generation", "archive_id", "error")})
            elif value["phase"] != "running" and value["available"]:
                if self.clock() >= value["confirmation_expires_at"]:
                    value.update(confirmation_token=str(uuid.uuid4()), confirmation_expires_at=self.clock()+60)
                    self._state.update(value)
                    _write(self._path, self._state)
                value["counts"] = self._counts()
            value.pop("fingerprint", None)
            return dict(value, enabled=True, server_time=self.clock())

    def request(self, change):
        if (not isinstance(change, dict) or set(change) != {"request_id", "expected_generation", "confirmation_token", "confirmed", "sent_at"}
                or not _uuid(change["request_id"]) or not _uuid(change["confirmation_token"])
                or type(change["expected_generation"]) is not int or change["confirmed"] is not True):
            raise ResetError("Invalid factory reset confirmation")
        fingerprint = hashlib.sha256(json.dumps({k:v for k,v in change.items() if k != "sent_at"}, sort_keys=True).encode()).hexdigest()
        # Idempotent retries/status must stay responsive while the lifecycle
        # worker owns the long control lock during Native startup.
        with self._lock:
            path = self.meta/"jobs"/(change["request_id"]+".json")
            if path.exists():
                if _read(path)["fingerprint"] != fingerprint:
                    raise ResetError("Reset request UUID reused with different confirmation")
                return self.status(change["request_id"])
            self.assert_available(change["expected_generation"])
        with self.control_lock, self._lock:
            job_path = self.meta/"jobs"/(change["request_id"]+".json")
            if job_path.exists():
                if _read(job_path)["fingerprint"] != fingerprint:
                    raise ResetError("Reset request UUID reused with different confirmation")
                return self.status(change["request_id"])
            self.assert_available(change["expected_generation"])
            now = self.clock()
            if (type(change["sent_at"]) not in (int, float) or not -.25 <= now-change["sent_at"] <= 3
                    or now >= self._state["confirmation_expires_at"] or change["confirmation_token"] != self._state["confirmation_token"]):
                raise ResetError("Reset confirmation expired; preview again")
            if self._state["generation"] >= MAX_SAFE or self._closed:
                raise ResetError("Factory reset is unavailable")
            job = dict(self._state, generation=self._state["generation"]+1, phase="running", stage="accepted", available=False,
                request_id=change["request_id"], archive_id=change["request_id"], job_generation=self._state["generation"]+1,
                fingerprint=fingerprint, counts=self._counts(), error="", confirmation_token=None, confirmation_expires_at=0)
            try:
                _write(job_path, job)
                self._state = job
                _write(self._path, self._state)
            except OSError as error:
                self._state = dict(job, phase="error", stage="recovery_required", available=False,
                                   error="Reset journal could not be persisted; original data was not moved")
                try:
                    _write(job_path, self._state)
                    _write(self._path, self._state)
                except OSError:
                    pass
                raise ResetError(self._state["error"], "reset_recovery_required") from error
            self._worker = threading.Thread(target=self._run, args=(job,), name="factory-reset-worker", daemon=False)
            self._worker.start()
            return self.status(change["request_id"])

    def _stage(self, job, stage, **fields):
        with self._lock:
            candidate = dict(job, stage=stage, **fields)
            _write(self.meta/"jobs"/(job["request_id"]+".json"), candidate)
            _write(self._path, candidate)
            job.clear()
            job.update(candidate)
            self._state = dict(candidate)
        callback = getattr(self, "on_stage", None)
        if callback is not None:
            try:
                callback({key:job[key] for key in ("request_id", "phase", "stage", "generation", "data_generation")})
            except Exception:
                pass  # Recording failure must not change reset/recovery authority.

    def _run(self, job):
        original_data_generation = job["data_generation"]
        archive = self.meta/"archives"/job["archive_id"]/"data"
        failed = self.meta/"failed"/job["archive_id"]/"data"
        moved = False
        runtime = snapshot = None
        try:
            with self.control_lock:
                if not self.data_root.is_dir() or self.data_root.is_symlink():
                    raise ResetError("Original game data is not a physical directory")
                runtime = self.lifecycle or ManagedRuntime(self.runtime_root, self.data_root)
                with runtime.exclusive():
                    self._stage(job, "stopping")
                    snapshot = runtime.snapshot()
                    quiesce = getattr(self, "quiesce", None)
                    if quiesce is not None:
                        quiesce()
                    # Old presence/control leases expire without changing their
                    # latched match or granting a new startup session.
                    time.sleep(self.settle_seconds)
                    runtime.stop(snapshot)
                    before = balances(self.data_root)
                    archive.parent.mkdir(parents=True, exist_ok=False)
                    if self.data_root.parent.stat().st_dev != archive.parent.stat().st_dev:
                        raise ResetError("Data and recoverable archive must share a filesystem")
                    self._stage(job, "archiving")
                    self.data_root.rename(archive)
                    moved = True
                    self.data_root.mkdir()
                    _write(self.data_root/"factory_generation.json", dict(generation=job["job_generation"], request_id=job["request_id"]))
                    self._stage(job, "starting")
                    identity = runtime.start(snapshot, True)
                    self._stage(job, "verifying")
                    runtime.verify(identity, True, before)
                    self._stage(job, "complete", phase="complete", available=True,
                                data_generation=job["job_generation"], native_identity=identity)
                    return
        except Exception as error:
            original_error = str(error)
        try:
            if runtime is None or snapshot is None:
                raise ResetError(original_error)
            with self.control_lock, runtime.exclusive():
                self._stage(job, "rolling_back", phase="running", available=False,
                            data_generation=original_data_generation, error=original_error)
                runtime.stop()
                if moved:
                    failed.parent.mkdir(parents=True, exist_ok=True)
                    if self.data_root.exists():
                        self.data_root.rename(failed)
                    archive.rename(self.data_root)
                previous = balances(self.data_root)
                identity = runtime.start(snapshot, False)
                runtime.verify(identity, False, previous)
                self._stage(job, "rolled_back", phase="error", available=True,
                            data_generation=original_data_generation, native_identity=identity, error=original_error)
        except Exception as recovery_error:
            self._stage(job, "recovery_required", phase="error", available=False,
                        data_generation=original_data_generation,
                        error=original_error+"; recovery: "+str(recovery_error))

    def close(self, timeout=3):
        self._closed = True
        if self._worker is not None:
            self._worker.join(timeout)
        return self._worker is None or not self._worker.is_alive()
