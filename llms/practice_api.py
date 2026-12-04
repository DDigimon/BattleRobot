#!/usr/bin/env python3
"""Bounded PLAY practice for the verified custom robot in a single run directory."""

import argparse
from contextlib import contextmanager
import fcntl
import hashlib
import http.client
import json
import math
import os
from pathlib import Path
import re
import signal
import stat
import sys
import tempfile
import time
from urllib.parse import urlencode, urlsplit
import uuid

from robot_session import Session


DEFAULT_BASE = "http://127.0.0.1:8766"
POLL = 0.08
MAX_DURATION = 5.0
NATIVE_TIMEOUT = 12.0
ROBOT_ID = re.compile(r"custom_[a-f0-9]{32}_v[1-9][0-9]*")


class PracticeError(Exception):
    pass


def require(condition, message):
    if not condition:
        raise PracticeError(message)


def now_id():
    return str(uuid.uuid4())


def atomic_write(path, value):
    if not isinstance(value, bytes):
        value = (json.dumps(value, indent=2, ensure_ascii=False, allow_nan=False) + "\n").encode()
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as file:
        temporary = Path(file.name)
        file.write(value)
    temporary.replace(path)


def read_artifact(path):
    require(path.is_file() and not path.is_symlink() and path.stat().st_size <= 1024 * 1024,
            f"expected a regular JSON artifact inside the run directory: {path.name}")
    return json.loads(path.read_text())


def selected_fields(source, fields):
    return {key: source[key] for key in fields if key in source}


def native_measurements(stream):
    values = selected_fields(stream, (
        "simulation_seconds", "position_x", "position_z", "heading_deg", "body_speed_m_s",
        "body_grounded", "forward", "turn", "weapon_seq", "weapon_active", "weapon_busy",
        "weapon_measured_rpm", "weapon_actual_angle_deg",
    ))
    values["battery"] = selected_fields(stream.get("battery") or {}, (
        "remaining_wh", "powered", "can_start",
    ))
    scene = stream.get("debug_scene") or {}
    values["passive_target"] = selected_fields(scene, (
        "enabled", "target_passive", "target_position", "is_gripped", "grip_contact_count",
    ))
    health = scene.get("target_health")
    if health:
        values["passive_target"]["health"] = selected_fields(health, ("hp", "max_hp", "hit_seq"))
    return values


def measurement_delta(before, after):
    def difference(key, start=before, end=after):
        left, right = start.get(key), end.get(key)
        if type(left) in (int, float) and type(right) in (int, float):
            return right - left
        return None

    dx, dz = difference("position_x"), difference("position_z")
    heading = difference("heading_deg")
    return {
        "x_m": dx,
        "z_m": dz,
        "displacement_m": math.hypot(dx, dz) if dx is not None and dz is not None else None,
        "heading_deg": (heading + 180) % 360 - 180 if heading is not None else None,
        "simulation_seconds": difference("simulation_seconds"),
        "battery_remaining_wh": difference("remaining_wh", before["battery"], after["battery"]),
    }


def observed_axes(stream, forward, turn):
    return all(type(stream.get(axis)) in (int, float)
               and math.isclose(stream[axis], requested, abs_tol=1e-4)
               for axis, requested in (("forward", forward), ("turn", turn)))


@contextmanager
def exclusive_client(port):
    path = f"/tmp/dg-robot-llm-practice-{os.getuid()}-{port}.lock"
    fd = os.open(path, os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW | os.O_NONBLOCK, 0o600)
    try:
        info = os.fstat(fd)
        require(stat.S_ISREG(info.st_mode) and info.st_uid == os.getuid() and info.st_nlink == 1
                and stat.S_IMODE(info.st_mode) == 0o600, "invalid local practice lock")
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError as exc:
            raise PracticeError("another practice client is operating") from exc
        yield
    finally:
        os.close(fd)


class Client:
    def __init__(self, run_dir, base_url, requested_robot, requested_revision=None):
        require(Path(run_dir).is_absolute(), "--run-dir or ROBOT_LLM_RUN_DIR must be an absolute path")
        self.run_dir = Path(run_dir).expanduser().resolve(strict=True)
        require(self.run_dir.is_dir(), "the run directory must already exist")
        parsed = urlsplit(base_url)
        require(
            parsed.scheme == "http" and parsed.hostname == "127.0.0.1"
            and parsed.port is not None and parsed.netloc == f"127.0.0.1:{parsed.port}"
            and parsed.path in ("", "/") and not parsed.query and not parsed.fragment,
            "the API must be a fixed, plain HTTP loopback origin",
        )
        self.port = parsed.port
        self.base_url = f"http://127.0.0.1:{self.port}"
        self.offset = 0.0
        self.session = None
        self.live_headers = None

        require(requested_revision is None or 1 <= requested_revision <= 1000,
                "--revision must be between 1 and 1000")
        filename = "registration.json" if requested_revision is None else f"registration-r{requested_revision}.json"
        receipt = read_artifact(self.run_dir / filename)
        require(isinstance(receipt, dict), "registration must be an object")
        self.robot = receipt.get("robot_id", "")
        design_id, revision = receipt.get("design_id"), receipt.get("design_revision")
        require(
            isinstance(self.robot, str) and ROBOT_ID.fullmatch(self.robot)
            and receipt.get("verified") is True and receipt.get("state") == "ready"
            and isinstance(design_id, str) and type(revision) is int and 1 <= revision <= 1000
            and re.fullmatch("[a-f0-9]{64}", str(receipt.get("publication_sha256", ""))),
            "the run directory must contain a verified, ready custom robot registration",
        )
        require(self.robot == f"custom_{uuid.UUID(design_id).hex}_v{revision}",
                "registration robot ID does not belong to its design revision")
        require(requested_robot in (None, self.robot), "robot ID differs from this run's registration")
        require(requested_revision in (None, revision), "registration differs from the requested revision")
        self.receipt = receipt
        if requested_revision is not None:
            self.check_saved_revision(design_id, revision)

    def check_saved_revision(self, design_id, revision):
        own = read_artifact(self.run_dir / "own_design.json")
        require(isinstance(own, dict) and own.get("client") == "dg-assembly-client-v1"
                and own.get("run_dir") == str(self.run_dir)
                and own.get("base_url") == self.base_url and own.get("design_id") == design_id,
                "the saved design receipt does not belong to this run and API")
        saved = read_artifact(self.run_dir / f"saved-r{revision}.json")
        require(isinstance(saved, dict), "the saved revision artifact must be an object")
        recipe = saved.get("design")
        require(saved.get("design_id") == design_id and saved.get("revision") == revision
                and isinstance(recipe, dict), "the saved artifact differs from the requested revision")
        expected = own.get("saved_revisions", {}).get(str(revision), {}).get("recipe_sha256")
        actual = hashlib.sha256(json.dumps(recipe, sort_keys=True, allow_nan=False,
                                           separators=(",", ":")).encode()).hexdigest()
        require(actual == expected == self.receipt.get("recipe_sha256"),
                "the saved recipe and registration do not match the run's revision receipt")

    def prepared_identity(self, context):
        return context | {
            "base_url": self.base_url,
            "design_revision": self.receipt["design_revision"],
            "publication_sha256": self.receipt["publication_sha256"],
            "reset_generation": self.live_headers["X-DG-Reset-Generation"],
        }

    def enable_mutations(self):
        self.session = Session(self.base_url, self.run_dir)
        self.live_headers = self.session.mutation_headers()

    def request(self, route, body=None, *, timeout=1.5, frame=False):
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=timeout)
        method = "GET" if body is None else "POST"
        begin = time.time()
        try:
            headers = {}
            if body is not None:
                require(self.live_headers is not None, "PLAY mutation session is unavailable")
                # The server checks this pinned generation atomically with every mutation.
                headers = {"Content-Type": "application/json"} | self.live_headers
            connection.request(
                method, route, None if body is None else json.dumps(body, allow_nan=False), headers,
            )
            response = connection.getresponse()
            limit = 2 * 1024 * 1024 if frame else 6 * 1024 * 1024
            data = response.read(limit + 1)
            require(len(data) <= limit, f"oversized {route} response")
            if response.status != 200:
                try:
                    detail = json.loads(data).get("error", "")
                except (ValueError, AttributeError):
                    detail = data.decode("utf-8", "replace")
                raise PracticeError(f"{method} {route} returned HTTP {response.status}: {detail[:300]}")
            if frame:
                return data, response.headers
            value = json.loads(data)
            require(isinstance(value, dict), f"invalid {route} response")
            stamp = value.get("server_time")
            if type(stamp) in (int, float) and math.isfinite(stamp):
                self.offset = stamp - (begin + time.time()) / 2
            return value
        except (OSError, http.client.HTTPException, ValueError) as exc:
            raise PracticeError(f"{method} {route}: {exc}") from exc
        finally:
            connection.close()

    def robot_request(self, route, *, timeout=1.5):
        return self.request(route + "?" + urlencode({"robot": self.robot}), timeout=timeout)

    def timestamp(self):
        return time.time() + self.offset

    def roster(self):
        roster = self.request("/api/robots")
        entry = next((item for item in roster["robots"] if item.get("id") == self.robot), None)
        require(entry is not None and entry.get("deleted") is not True,
                "registered robot is absent from the live Unity roster")
        require(entry.get("custom") is True, "the live roster does not identify this as a custom robot")
        fields = ("design_id", "design_revision")
        require(all(entry.get(field) == self.receipt[field] for field in fields),
                "the live roster design identity changed")
        query = urlencode({field: self.receipt[field] for field in fields})
        publication = self.request("/api/assembly/publications?" + query).get("publication")
        require(isinstance(publication, dict) and publication.get("state") == "ready"
                and all(publication.get(field) == self.receipt[field]
                        for field in (*fields, "robot_id", "publication_sha256")),
                "the live native registration differs from this run's receipt")
        return roster, entry

    def status(self, *, timeout=1.5):
        return self.robot_request("/api/status", timeout=timeout)

    def scene_status(self, robot=None):
        return self.request("/api/debug-scene?" + urlencode({"robot": robot or self.robot}))

    def assert_idle(self, status):
        lock = status.get("debug_edit_lock")
        require(isinstance(lock, dict) and lock.get("locked") is False,
                "PLAY is blocked by a live control lease or active WARS match")

    def assert_wars_clear(self, *, allow_terminal=False):
        wars = self.robot_request("/api/wars")
        config, actual = wars.get("config"), wars.get("actual")
        require(isinstance(config, dict) and type(config.get("started")) is bool and "actual" in wars,
                "could not verify WARS state")
        if config["started"]:
            terminal = (isinstance(actual, dict) and actual.get("started") is True
                        and actual.get("terminal") is True and actual.get("phase") == "finished")
            require(terminal, "WARS is active or its result has not been confirmed")
            require(allow_terminal, "a completed WARS match requires prepare --new-round before PLAY")
        elif actual is not None:
            require(isinstance(actual, dict) and actual.get("phase") == "ready"
                    and actual.get("started") is False and actual.get("terminal") is False,
                    "native WARS state does not confirm a match is idle")
        self.assert_idle(self.status())
        return wars

    def check_foreign_scene(self, robot=None):
        require(self.scene_status(robot).get("effective_enabled") is False,
                "an existing PLAY practice scene belongs to another operator")

    def context(self, status):
        selection, round_info = status["selection"], status["round"]
        require(selection["robot_id"] == self.robot and round_info["selected"] is True,
                "the registered robot is not currently selected")
        require(round_info["selection_revision"] == selection["revision"],
                "selection revision disagrees with the current round")
        return {
            "robot_id": self.robot,
            "selection_revision": selection["revision"],
            "round_revision": round_info["round_revision"],
            "round_id": round_info["round_id"],
        }

    def telemetry(self, status, context):
        require(self.context(status) == context, "selection or round changed during PLAY")
        stream = status.get("streams", {}).get(self.robot, {})
        require(not stream.get("physics_error"), f"Unity physics error: {stream.get('physics_error')}")
        if any(stream.get(key) != value for key, value in context.items()):
            return None
        if all(stream.get(key) is True for key in ("running", "fresh", "telemetry_fresh")):
            return stream
        return None

    def wait_native(self, *, selection_revision, round_id=None):
        cutoff = time.monotonic() + NATIVE_TIMEOUT
        while time.monotonic() < cutoff:
            status = self.status()
            context = self.context(status)
            require(context["selection_revision"] == selection_revision,
                    "another operator changed the robot selection")
            require(round_id is None or context["round_id"] == round_id,
                    "another operator changed the practice round")
            round_info = status["round"]
            require(not round_info.get("error"), f"Unity round error: {round_info.get('error')}")
            stream = self.telemetry(status, context)
            acknowledgment = round_info.get("applied") or {}
            fully_reset = (
                not round_info.get("physics_reset_required")
                or acknowledgment.get("physics_reset_complete") is True
                and acknowledgment.get("target_reset_complete") is True
                and self.robot in acknowledgment.get("reset_robot_ids", [])
            )
            battery = (stream or {}).get("battery") or {}
            if (
                stream and fully_reset and acknowledgment.get("round_id") == context["round_id"]
                and acknowledgment.get("round_revision") == context["round_revision"]
                and self.robot in acknowledgment.get("robot_ids", [])
                and battery.get("can_start") is True and not battery.get("depleted")
                and not battery.get("error")
            ):
                self.assert_idle(status)
                return status, context
            time.sleep(POLL)
        raise PracticeError("matching Unity round, frames and ready battery were not acknowledged in time")

    def prepare(self, new_round):
        roster, _ = self.roster()
        initial = roster["selection"]
        self.assert_idle(self.status())
        self.check_foreign_scene(initial["robot_id"])
        self.assert_wars_clear(allow_terminal=new_round or initial["robot_id"] != self.robot)
        if initial["robot_id"] != self.robot:
            selection_id = now_id()
            selected = self.request("/api/select", {
                "robot_id": self.robot, "expected_revision": initial["revision"],
                "selection_id": selection_id, "sent_at": self.timestamp(),
            })
            require(selected.get("robot_id") == self.robot and selected.get("selection_id") == selection_id
                    and selected.get("revision") == initial["revision"] + 1,
                    "selection transaction did not match")
            status, context = self.wait_native(selection_revision=selected["revision"])
        elif new_round:
            status = self.status()
            context = self.context(status)
            battery = self.robot_request("/api/battery")
            require(battery.get("selection_revision") == context["selection_revision"]
                    and battery.get("selected") is True, "battery configuration is stale")
            self.check_foreign_scene()
            self.assert_idle(self.status())
            round_id = now_id()
            result = self.request("/api/round", {
                "robot_id": self.robot, "selection_revision": context["selection_revision"],
                "expected_round_revision": context["round_revision"],
                "expected_battery_revision": battery["battery_revision"], "round_id": round_id,
                "sent_at": self.timestamp(),
            })
            require(result.get("round_id") == round_id
                    and result.get("round_revision") == context["round_revision"] + 1,
                    "new-round transaction did not match")
            status, context = self.wait_native(selection_revision=context["selection_revision"], round_id=round_id)
        else:
            status, context = self.wait_native(selection_revision=initial["revision"])
        self.assert_wars_clear()
        evidence = self.output_dir("prepare")
        frame = self.save_frame(evidence / "ready.jpg", status, context, label="ready")
        atomic_write(evidence / "ready.json", status)
        self.session.mutation_headers()
        atomic_write(self.run_dir / "practice_prepared.json", self.prepared_identity(context))
        return {"ok": True, "context": context, "evidence": str(evidence), "frames": [frame],
                "measurements": native_measurements(self.telemetry(status, context))}

    def output_dir(self, name):
        path = self.run_dir / f"practice-{name}-{uuid.uuid4().hex[:10]}"
        path.mkdir(mode=0o700)
        return path

    def save_frame(self, path, status, context, *, label, newer_than=None):
        stream = self.telemetry(status, context)
        require(stream, "no current native frame is available")
        route = f"/frame/{self.robot}?" + urlencode({"selection_revision": context["selection_revision"]})
        cutoff = time.monotonic() + 2.0
        while True:
            data, headers = self.request(route, frame=True)
            stamp = float(headers.get("X-Frame-Updated-At", "0"))
            require(headers.get("Content-Type", "").startswith("image/jpeg")
                    and headers.get("X-Robot-ID") == self.robot
                    and headers.get("X-Selection-Revision") == str(context["selection_revision"])
                    and math.isfinite(stamp) and stamp >= status["round"]["updated_at"]
                    and data.startswith(b"\xff\xd8"), "camera response did not match the current Unity round")
            require(self.context(self.status()) == context, "round changed while collecting the frame")
            if newer_than is None or stamp > newer_than:
                atomic_write(path, data)
                return {"label": label, "path": str(path.relative_to(self.run_dir)),
                        "mime_type": "image/jpeg", "bytes": len(data), "native_frame_updated_at": stamp}
            require(time.monotonic() < cutoff, "Unity did not produce a newer camera frame")
            time.sleep(POLL)

    def aligned_status(self, status, context):
        cutoff = time.monotonic() + 0.35
        while self.telemetry(status, context) is None:
            require(time.monotonic() < cutoff, "No matching fresh Unity telemetry")
            time.sleep(0.025)
            status = self.status(timeout=0.15)
        return status

    def frame(self):
        self.roster()
        status = self.status()
        context = self.context(status)
        status = self.aligned_status(status, context)
        evidence = self.output_dir("frame")
        frame = self.save_frame(evidence / "frame.jpg", status, context, label="current")
        atomic_write(evidence / "telemetry.json", status)
        return {"ok": True, "context": context, "frame": str(evidence / "frame.jpg"), "evidence": str(evidence),
                "frames": [frame], "measurements": native_measurements(self.telemetry(status, context))}

    def actuate(self, forward, turn, seconds, weapon):
        require(all(math.isfinite(v) and -1 <= v <= 1 for v in (forward, turn)),
                "forward and turn axes must each be finite and between -1 and 1")
        require(math.isfinite(seconds) and 0.15 <= seconds <= MAX_DURATION,
                f"duration must be between 0.15 and {MAX_DURATION:g} seconds")
        _, entry = self.roster()
        slots = entry.get("weapon_slots", [])
        index = None if weapon is None else "QWER".index(weapon)
        if index is not None:
            require(len(slots) == 4 and slots[index].get("installed") is True,
                    f"weapon slot {weapon} is not installed")
        saved = read_artifact(self.run_dir / "practice_prepared.json")
        status = self.status()
        context = self.context(status)
        require(saved == self.prepared_identity(context), "prepare this robot in the current round first")
        self.assert_idle(status)
        self.assert_wars_clear()
        self.check_foreign_scene()
        status = self.aligned_status(status, context)
        initial = self.telemetry(status, context)
        require(initial and (initial.get("battery") or {}).get("can_start") is True,
                "fresh native telemetry and a ready battery are required")
        evidence = self.output_dir("actuate")
        before_frame = self.save_frame(evidence / "before.jpg", status, context, label="before")
        atomic_write(evidence / "before.json", status)
        lease = PracticeLease(self, context)
        trace, failure = [], None
        try:
            lease.begin()
            powered = lease.wait_powered()
            if index is not None:
                busy = powered.get("weapon_busy")
                require(isinstance(busy, list) and len(busy) == 4 and busy[index] is False,
                        f"weapon slot {weapon} has no idle native acknowledgment")
                lease.weapons[index] += 1
            deadline = time.monotonic() + seconds
            while time.monotonic() < deadline:
                tick = time.monotonic()
                lease.refresh_scene()
                sample = lease.read_owned(require_powered=True)
                if time.monotonic() >= deadline:
                    break
                command = lease.control(forward, turn)
                trace.append({"command": command, "native": sample})
                time.sleep(max(0.0, min(POLL, deadline - time.monotonic(), tick + POLL - time.monotonic())))
            require(trace, "the requested duration expired before any actuation was sent")
            # Remove the axes immediately, then cover native consumption of a weapon edge.
            lease.control(0, 0)
            during = lease.read_owned(require_powered=True)
            if index is not None:
                cutoff = time.monotonic() + 0.6
                while time.monotonic() < cutoff and (during.get("weapon_seq") or [0] * 4)[index] < lease.weapons[index]:
                    lease.control(0, 0)
                    time.sleep(POLL)
                    during = lease.read_owned(require_powered=True)
                require((during.get("weapon_seq") or [0] * 4)[index] >= lease.weapons[index],
                        f"Unity did not acknowledge the single {weapon} event")
            atomic_write(evidence / "during.json", during)
        except (PracticeError, KeyboardInterrupt) as exc:
            failure = str(exc) or "interrupted"
        finally:
            cleanup = lease.release()
            atomic_write(evidence / "command-trace.json", trace)
            atomic_write(evidence / "cleanup.json", cleanup)
        require(not failure, f"{failure}; evidence: {evidence}")
        require(cleanup.get("confirmed") is True, f"PLAY stop was not verified; evidence: {evidence}")
        status = self.aligned_status(self.status(), context)
        after_frame = self.save_frame(evidence / "after.jpg", status, context, label="after",
                                      newer_than=before_frame["native_frame_updated_at"])
        atomic_write(evidence / "after.json", status)
        before = native_measurements(initial)
        after = native_measurements(self.telemetry(status, context))
        control_samples = [row["native"] for row in trace[1:]] + [during]
        speeds = [stream["body_speed_m_s"] for stream in control_samples
                  if type(stream.get("body_speed_m_s")) in (int, float)]
        return {"ok": True, "context": context, "evidence": str(evidence),
                "frames": [before_frame, after_frame],
                "measurements": {"before": before, "powered_baseline": native_measurements(powered),
                                 "during": native_measurements(during), "after": after,
                                 "observed_delta": measurement_delta(before, after),
                                 "motion_evidence": {
                                     "requested_forward": forward, "requested_turn": turn,
                                     "native_requested_axes_observed": any(
                                         observed_axes(stream, forward, turn) for stream in control_samples),
                                     "max_sampled_body_speed_m_s": max(speeds, default=None),
                                 }},
                "samples": len(trace), "weapon": weapon, "native_release_confirmed": True}


class PracticeLease:
    def __init__(self, client, context):
        self.client, self.context = client, context
        self.session, self.scene = now_id(), now_id()
        self.seq = self.scene_seq = self.scene_revision = 0
        self.weapons = [0] * 4
        self.ping_at = 0.0

    def begin(self):
        scene = self.client.scene_status()
        require(scene.get("effective_enabled") is False, "a foreign PLAY target lease appeared")
        self.scene_revision = scene["scene_revision"]
        self.client.assert_idle(self.client.status())
        self.update_scene(True)
        cutoff = time.monotonic() + NATIVE_TIMEOUT
        while time.monotonic() < cutoff:
            self.refresh_scene()
            status = self.client.status()
            self.client.assert_idle(status)
            stream = self.client.telemetry(status, self.context)
            actual = (stream or {}).get("debug_scene") or {}
            if (actual.get("scene_id") == self.scene and actual.get("enabled") is True
                    and actual.get("target_passive") is True):
                self.control(0, 0)
                return
            time.sleep(POLL)
        raise PracticeError("Unity did not acknowledge the passive practice target")

    def update_scene(self, enabled):
        self.scene_seq += 1
        value = self.client.request("/api/debug-scene", self.context | {
            "expected_scene_revision": self.scene_revision, "scene_id": self.scene,
            "seq": self.scene_seq, "enabled": enabled, "target_reset_seq": 0,
            "sent_at": self.client.timestamp(),
        }, timeout=0.3 if enabled else 1.5)
        if enabled:
            require(value.get("effective_enabled") is True
                    and value.get("requested", {}).get("scene_id") == self.scene,
                    "passive target lease was not acknowledged")
            self.scene_revision = value["scene_revision"]
            self.ping_at = time.monotonic() + 0.45
        return value

    def refresh_scene(self):
        if time.monotonic() >= self.ping_at:
            self.update_scene(True)

    def control(self, forward, turn, *, stop=False):
        self.seq += 1
        body = self.context | {
            "session_id": self.session, "seq": self.seq, "forward": forward, "turn": turn,
            "sent_at": self.client.timestamp(), "stop": stop,
        }
        if not stop:
            body["weapon_seq"] = self.weapons
        value = self.client.request("/api/control", body, timeout=0.22 if not stop else 0.8)
        require(value.get("session_id") == self.session and value.get("seq") == self.seq
                and value.get("stopped") is stop
                and all(value.get(key) == val for key, val in self.context.items()),
                "control response did not match this session and round")
        if not stop:
            require(value.get("command_fresh") is True, "control packet was not accepted as fresh")
            if self.seq == 1:
                weapons = value.get("weapon_seq")
                require(isinstance(weapons, list) and len(weapons) == 4
                        and all(type(v) is int and v >= 0 for v in weapons),
                        "neutral acknowledgment had no valid weapon counters")
                self.weapons = list(weapons)
        return value

    def read_owned(self, *, require_powered):
        # The frame index can advance before Unity writes the matching telemetry.
        # Wait briefly within the same lease. Never reacquire or mask a foreign lease.
        cutoff = time.monotonic() + 0.17
        while True:
            status = self.client.status(timeout=0.15)
            lock = status.get("debug_edit_lock") or {}
            require(lock.get("phase") == "live" and lock.get("session_id") == self.session,
                    "lost the original PLAY control lease; no reacquisition")
            stream = self.client.telemetry(status, self.context)
            if not require_powered or self.powered(stream):
                return stream
            require(stream is None and time.monotonic() < cutoff,
                    "Unity control or battery acknowledgment was lost")
            time.sleep(0.025)

    def powered(self, stream):
        if not stream:
            return False
        battery, scene = stream.get("battery") or {}, stream.get("debug_scene") or {}
        return (
            stream.get("session_id") == self.session and stream.get("command_fresh") is True
            and battery.get("powered") is True and not battery.get("error") and not battery.get("depleted")
            and scene.get("scene_id") == self.scene and scene.get("enabled") is True
            and scene.get("target_passive") is True
        )

    def wait_powered(self):
        cutoff = time.monotonic() + 2.5
        while time.monotonic() < cutoff:
            self.refresh_scene()
            stream = self.read_owned(require_powered=False)
            if self.powered(stream):
                return stream
            self.control(0, 0)
            time.sleep(POLL)
        raise PracticeError("Unity did not acknowledge the neutral powered control session")

    def release(self):
        failures = []
        if self.seq:
            try:
                self.control(0, 0, stop=True)
            except PracticeError as exc:
                failures.append(str(exc))
        if self.scene_seq:
            try:
                self.update_scene(False)
            except PracticeError as exc:
                failures.append(str(exc))
        try:
            cutoff = time.monotonic() + 3.0
            while time.monotonic() < cutoff:
                status = self.client.status()
                stream = self.client.telemetry(status, self.context)
                lock = status.get("debug_edit_lock") or {}
                scene = (stream or {}).get("debug_scene") or {}
                battery = (stream or {}).get("battery") or {}
                if (
                    stream and lock.get("locked") is False
                    and stream.get("command_fresh") is False
                    and battery.get("powered") is False and not any(stream.get("weapon_active") or [])
                    and not scene.get("enabled")
                ):
                    return {"confirmed": True, "cleanup_api_errors": failures,
                            "stopped": status["control"], "native": stream}
                time.sleep(POLL)
        except PracticeError as exc:
            failures.append(str(exc))
        return {"confirmed": False, "cleanup_api_errors": failures,
                "fallback_expiry": "PLAY control 0.5s; passive target 2s"}


def parser():
    arg = argparse.ArgumentParser(description=__doc__)
    arg.add_argument("--run-dir", "--output", default=os.environ.get("ROBOT_LLM_RUN_DIR"))
    arg.add_argument("--base-url", default=os.environ.get("DG_ROBOT_API_BASE", DEFAULT_BASE))
    arg.add_argument("--robot-id", help="optional assertion against the verified registration")
    arg.add_argument("--revision", type=int, help="use the exact verified registration for this design revision")
    commands = arg.add_subparsers(dest="command", required=True)
    commands.add_parser("status", help="read current roster, match and native PLAY state")
    prep = commands.add_parser("prepare", help="select registered robot through official PLAY and wait for native ACK")
    prep.add_argument("--new-round", action="store_true", help="explicitly reset the round for an already-selected robot")
    act = commands.add_parser("actuate", help="one bounded PLAY operation with native evidence and release")
    act.add_argument("--forward", type=float, default=0)
    act.add_argument("--turn", type=float, default=0)
    act.add_argument("--seconds", type=float, default=0.6)
    act.add_argument("--weapon", choices=list("QWER"), help="at most one edge on one equipped slot")
    commands.add_parser("frame", help="capture a matching native JPEG and telemetry")
    return arg


def interrupted(signum, frame):
    raise PracticeError(f"interrupted by signal {signum}")


def main():
    arg = parser()
    args = arg.parse_args()
    if not args.run_dir:
        arg.error("--run-dir or ROBOT_LLM_RUN_DIR is required")
    signal.signal(signal.SIGTERM, interrupted)
    try:
        client = Client(args.run_dir, args.base_url, args.robot_id, args.revision)
        if args.command == "status":
            roster, entry = client.roster()
            outcome = {"ok": True, "selection": roster["selection"], "robot": entry,
                       "wars": client.robot_request("/api/wars"), "status": client.status()}
        elif args.command == "frame":
            outcome = client.frame()
        else:
            require(os.environ.get("ROBOT_LLM_PRACTICE") == "1",
                    "live PLAY operations require an explicitly authorized practice window")
            configured = os.environ.get("ROBOT_LLM_RUN_DIR")
            require(configured and Path(configured).resolve() == client.run_dir,
                    "live PLAY operations require ROBOT_LLM_RUN_DIR matching --run-dir")
            with exclusive_client(client.port):
                client.enable_mutations()
                outcome = client.prepare(args.new_round) if args.command == "prepare" else (
                    client.actuate(args.forward, args.turn, args.seconds, args.weapon)
                )
        print(json.dumps(outcome, ensure_ascii=False, allow_nan=False))
        return 0
    except (PracticeError, OSError, ValueError, KeyError, TypeError, KeyboardInterrupt) as exc:
        print(json.dumps({"ok": False, "error": str(exc) or "interrupted"}, ensure_ascii=False), file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
