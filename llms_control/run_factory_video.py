"""Durably schedule the five selected entrants against all ten factory robots."""

import argparse
from collections import Counter
from datetime import datetime, timezone
import fcntl
import hashlib
import json
import math
import os
from pathlib import Path
import shutil
import signal
import subprocess
import sys
import time
import uuid

import run_match
from isolated import (DEFAULT_PLAYER, LEGACY_PLAYER, LEGACY_WEAPON_DAMAGE_SCALE,
                      resolve_arena_settings, validate_weapon_damage_scale)
from unity_wars import UnityError, confirm_weapon_damage_scale


HERE = Path(__file__).resolve().parent
MAX_ATTEMPTS = 3
LAUNCH_STAGGER = 7.0


def now():
    return datetime.now(timezone.utc).isoformat()


def read_json(path):
    try:
        def invalid_constant(value):
            raise ValueError("Nonfinite JSON number: " + value)
        value = json.loads(path.read_text(), parse_constant=invalid_constant)
        return value if isinstance(value, dict) else {}
    except (OSError, ValueError):
        return {}


def write_json(path, value):
    pending = path.with_name(f".{path.name}.{uuid.uuid4().hex}.tmp")
    try:
        with pending.open("x") as handle:
            json.dump(value, handle, ensure_ascii=False, allow_nan=False, indent=2)
            handle.write("\n")
            handle.flush()
            os.fsync(handle.fileno())
        pending.replace(path)
    finally:
        pending.unlink(missing_ok=True)


def digest(value):
    return hashlib.sha256(json.dumps(value, sort_keys=True, ensure_ascii=False).encode()).hexdigest()


def same_roster(saved, current):
    if saved.get("roster_sha256") == digest(current):
        return True
    archived = saved.get("roster")
    if not isinstance(archived, dict) or archived.keys() != current.keys() or digest(archived) != saved.get("roster_sha256"):
        return False
    # These two locators document the original design evidence.
    locators = {"notes_source", "design_run_dir"}
    return all(isinstance(archived[name], dict)
               and {k: v for k, v in archived[name].items() if k not in locators}
               == {k: v for k, v in entry.items() if k not in locators}
               for name, entry in current.items())


def process_identity(pid):
    """Linux start time and argv prevent adopting a recycled PID."""
    try:
        root = Path("/proc") / str(pid)
        fields = root.joinpath("stat").read_text().rsplit(")", 1)[1].split()
        if fields[0] == "Z":
            return None
        argv = [x.decode(errors="replace") for x in root.joinpath("cmdline").read_bytes().split(b"\0") if x]
        return fields[19], argv
    except (OSError, ValueError, IndexError):
        return None


def owns_process(attempt):
    identity = process_identity(attempt.get("pid", -1))
    if not identity:
        return False
    started, argv = identity
    if attempt.get("pid_start") and started != attempt["pid_start"]:
        return False
    try:
        output = argv[argv.index("--output") + 1]
    except (ValueError, IndexError):
        return False
    try:
        cwd = (Path("/proc") / str(attempt["pid"]) / "cwd").resolve(strict=True)
        script_matches = any(Path(a).name == "run_match.py"
                             and (cwd / a).resolve() == HERE / "run_match.py" for a in argv)
        actual_output = (cwd / output).resolve()
    except OSError:
        return False
    return script_matches and actual_output == Path(attempt["output"])


def find_controller(output, preferred_pid=None):
    pids = ([preferred_pid] if preferred_pid else []) + [int(p.name) for p in Path("/proc").glob("[0-9]*")]
    for pid in dict.fromkeys(pids):
        attempt = {"pid": pid, "output": str(output)}
        if owns_process(attempt):
            identity = process_identity(pid)
            return pid, identity[0], identity[1]
    return -1, None, None


def owned_arena_processes(output):
    """Report an interrupted attempt's private arena, never stop unrelated services."""
    found = []
    for path in Path("/proc").glob("[0-9]*/cmdline"):
        identity = process_identity(int(path.parent.name))
        if not identity:
            continue
        _, argv = identity
        for flag in ("--data-root", "--roster-data-dir", "-auth"):
            if flag in argv:
                at = argv.index(flag) + 1
                if at < len(argv) and argv[at].startswith(output + os.sep):
                    found.append(int(path.parent.name))
                    break
    return found


def terminal_proof(result, entry, opponent, weapon_damage_scale=LEGACY_WEAPON_DAMAGE_SCALE):
    native = result.get("native")
    if not isinstance(native, dict):
        return False
    try:
        confirm_weapon_damage_scale(native, weapon_damage_scale)
    except UnityError:
        return False
    ids = (result.get("match_id"), result.get("round_id"))
    participants = native.get("participants") or {}
    seconds = native.get("active_seconds")
    if (not isinstance(participants, dict)
            or not all(isinstance(participants.get(side), dict) for side in ("blue", "red"))
            or type(seconds) not in (int, float) or not math.isfinite(seconds) or seconds < 0):
        return False
    return bool(
        result.get("blue_robot_id") == entry["robot_id"]
        and result.get("blue_model") == entry["model"] and result.get("opponent") == opponent
        and result.get("terminal") is True and native.get("terminal") is True
        and native.get("phase") == "finished" and all(isinstance(x, str) and x for x in ids)
        and (native.get("match_id"), native.get("round_id")) == ids
        and result.get("end_reason") == native.get("end_reason") and bool(native.get("end_reason"))
        and participants.get("blue", {}).get("robot_id") == entry["robot_id"]
        and participants.get("red", {}).get("robot_id") == opponent
    )


def video_health(path, result, previous=None):
    try:
        info = path.stat()
    except OSError:
        return {"verified": False, "path": str(path), "error": "missing MP4"}
    if path.is_symlink() or not path.is_file() or info.st_size <= 0:
        return {"verified": False, "path": str(path), "error": "MP4 must be a nonempty regular file"}
    metadata = result.get("video") or {}
    native = result.get("native") or {}
    valid_times = isinstance(metadata, dict) and all(
        type(metadata.get(k)) in (int, float) and math.isfinite(metadata[k])
        for k in ("first_frame_at", "last_frame_at", "terminal_at")
    )
    if (not isinstance(metadata, dict) or metadata.get("path") != str(path)
            or metadata.get("match_id") != result.get("match_id")
            or metadata.get("round_id") != result.get("round_id")
            or metadata.get("bytes") != info.st_size
            or type(metadata.get("frames")) is not int or metadata["frames"] <= 0
            or not valid_times or metadata.get("terminal_at") != native.get("updated_at")
            or not metadata["first_frame_at"] <= metadata["terminal_at"] <= metadata["last_frame_at"]):
        return {"verified": False, "path": str(path), "bytes": info.st_size,
                "error": "missing or mismatched native video provenance"}
    signature = [info.st_size, info.st_mtime_ns, result.get("match_id"), result.get("round_id")]
    if isinstance(previous, dict) and previous.get("verified") and previous.get("file_signature") == signature:
        return previous
    ffprobe = shutil.which("ffprobe")
    if not ffprobe:
        return {"verified": False, "path": str(path), "error": "ffprobe unavailable"}
    try:
        probe = subprocess.run([
            ffprobe, "-v", "error", "-select_streams", "v:0", "-show_entries",
            "stream=codec_name,width,height,duration", "-of", "json", str(path),
        ], capture_output=True, text=True, timeout=20, check=True)
        stream, = json.loads(probe.stdout)["streams"]
        duration = float(stream["duration"])
        if not (stream.get("codec_name") == "h264" and stream.get("width", 0) > 0
                and stream.get("height", 0) > 0 and math.isfinite(duration) and duration > 0):
            raise ValueError("invalid video stream")
    except (OSError, subprocess.SubprocessError, ValueError, KeyError, TypeError) as exc:
        return {"verified": False, "path": str(path), "bytes": info.st_size,
                "error": "ffprobe verification failed: " + type(exc).__name__}
    return {"verified": True, "path": str(path), "bytes": info.st_size,
            "duration_seconds": duration, "width": stream["width"], "height": stream["height"],
            "file_signature": signature, "match_id": result["match_id"], "round_id": result["round_id"]}


def refresh_job(job, entry, weapon_damage_scale=LEGACY_WEAPON_DAMAGE_SCALE):
    """Valid terminal results are never retried, including encoder failures."""
    video = Path(job["video_path"])
    terminal = []
    for attempt in job["attempts"]:
        results = sorted(Path(attempt["output"]).glob(f"*/{job['opponent']}/{job['entrant']}/result.json"))
        for path in results:
            result = read_json(path)
            verified = terminal_proof(result, entry, job["opponent"], weapon_damage_scale)
            if verified:
                terminal.append((attempt, path, result))
            attempt["result_path"] = str(path)
            attempt["result_status"] = result.get("status", "invalid")
            attempt["fault"] = result.get("fault", "")
            native = result.get("native")
            if not verified and result.get("terminal") is True and isinstance(native, dict):
                try:
                    confirm_weapon_damage_scale(native, weapon_damage_scale)
                except UnityError as error:
                    attempt["fault"] = str(error)
    if terminal:
        attempt, path, result = terminal[0]
        health = video_health(video, result, job.get("video"))
        healthy_result = (result.get("status") == "finished" and not result.get("fault")
                          and result.get("winner_side") in ("blue", "red", "draw"))
        if healthy_result:
            state = "complete" if health["verified"] else "needs_encode"
        else:
            state = "terminal_needs_review"
        native = result["native"]
        job.update(
            state=state, result_path=str(path), terminal=True, status=result.get("status"),
            winner_side=result.get("winner_side"), end_reason=result.get("end_reason"),
            fault=result.get("fault"), match_id=result["match_id"], round_id=result["round_id"],
            active_seconds=native.get("active_seconds"),
            weapon_damage_scale=native.get("weapon_damage_scale", LEGACY_WEAPON_DAMAGE_SCALE), video=health,
            video_error=result.get("video_error"),
            source_mjpeg=str(path.parent / "video-source.mjpeg")
                if (path.parent / "video-source.mjpeg").is_file() else None,
            luna_latency_median_s=result.get("luna_latency_median_s"),
            luna_latency_p95_s=result.get("luna_latency_p95_s"),
            selected_attempt=attempt["number"],
        )
        return
    if any(owns_process(a) for a in job["attempts"]):
        job["state"] = "running"
        return
    if job["attempts"]:
        latest = job["attempts"][-1]
        orphans = owned_arena_processes(latest["output"])
        job["orphan_pids"] = orphans
        job["state"] = "needs_cleanup" if orphans else (
            "technical_exhausted" if len(job["attempts"]) >= MAX_ATTEMPTS else "technical_interruption")
        job["fault"] = latest.get("fault") or "Controller exited without a verified terminal result"
    elif video.exists() or video.is_symlink():
        job["state"] = "unattributed_video"
    else:
        job["state"] = "queued"


class Scheduler:
    def __init__(self, args):
        self.args = args
        self.video = args.video_batch.resolve()
        self.evidence = args.evidence_batch.resolve()
        self.roster = run_match.ROSTER
        self.opponents = tuple(run_match.FACTORY_OPPONENTS)
        if len(self.roster) != 5 or len(self.opponents) != 10 or len(set(self.opponents)) != 10:
            raise ValueError("Expected five entrants and ten unique factory opponents")
        self.roster_hash = digest(self.roster)
        preferred = ("sol", "argon", "astra", "carbon", "grok")
        entrants = [x for x in preferred if x in self.roster] + [x for x in self.roster if x not in preferred]
        self.pairs = [(entrant, opponent) for opponent in self.opponents for entrant in entrants]
        self.processes = {}
        self.stop_requested = False
        self.locks = []
        self.last_launch = 0.0
        self.ready = False

    def open(self):
        for root in sorted({self.video, self.evidence}):
            root.mkdir(parents=True, exist_ok=True)
            handle = (root / ".scheduler.lock").open("a+")
            try:
                fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError:
                handle.close()
                raise ValueError(f"Another scheduler owns {root}") from None
            self.locks.append(handle)
        progress = self.evidence / "progress.json"
        resuming = progress.exists()
        if resuming:
            self.data = read_json(progress)
            if (not same_roster(self.data, self.roster)
                    or self.data.get("factory_opponents") != list(self.opponents)
                    or self.data.get("video_batch") != str(self.video)
                    or self.data.get("evidence_batch") != str(self.evidence)
                    or [(j.get("entrant"), j.get("opponent")) for j in self.data.get("jobs", [])] != self.pairs):
                raise ValueError("Saved batch configuration does not match the exact current 50-bout matrix")
        else:
            self.data = {
                "schema_version": 1, "created_at": now(), "roster_sha256": self.roster_hash,
                "roster": self.roster, "factory_opponents": list(self.opponents),
                "video_batch": str(self.video), "evidence_batch": str(self.evidence),
                "jobs": [{
                    "entrant": entrant, "opponent": opponent,
                    "model": self.roster[entrant]["model"], "robot_id": self.roster[entrant]["robot_id"],
                    "video_path": str(self.video / entrant / (opponent + ".mp4")),
                    "state": "queued", "attempts": [],
                } for entrant, opponent in self.pairs],
            }
        self.player, self.weapon_damage_scale = resolve_arena_settings(
            self.args.player, self.args.weapon_damage_scale, default_player=DEFAULT_PLAYER,
            legacy_player=LEGACY_PLAYER, saved=self.data if resuming else None)
        self.data["scheduler_pid"] = os.getpid()
        self.data["workers"] = self.args.workers
        self.data["max_attempts"] = MAX_ATTEMPTS
        self.data["player"] = str(self.player)
        self.data["weapon_damage_scale"] = self.weapon_damage_scale
        # Adopt manually started pilots and recover the spawn/persist crash window.
        for job in self.data["jobs"]:
            pair_root = self.evidence / job["entrant"] / job["opponent"]
            known = {a["number"]: a for a in job["attempts"]}
            for root in sorted(pair_root.glob("attempt-[0-9][0-9]")):
                if not root.is_dir():
                    continue
                number = int(root.name.rsplit("-", 1)[1])
                attempt = known.get(number)
                if attempt is None:
                    attempt = {"number": number, "output": str(root / "evidence"),
                               "log": str(root / "controller.log"),
                               "started_at": datetime.fromtimestamp(root.stat().st_mtime, timezone.utc).isoformat(),
                               "discovered_at": now(),
                               "pid": -1, "returncode": None, "discovered": True}
                    job["attempts"].append(attempt)
                if not owns_process(attempt):
                    try:
                        preferred = int((root / "pilot.pid").read_text().strip())
                    except (OSError, ValueError):
                        preferred = None
                    pid, start, command = find_controller(Path(attempt["output"]), preferred)
                    if pid > 0:
                        attempt.update(pid=pid, pid_start=start, command=command, adopted=True)
                        attempt.pop("finished_at", None)
                job["attempts"].sort(key=lambda a: a["number"])
        if not self.data.get("pilot_pairs"):
            seeded = [j for j in self.data["jobs"] if j["attempts"]]
            pilots = seeded[:2] if seeded else self.data["jobs"][:2]
            self.data["pilot_pairs"] = [[j["entrant"], j["opponent"]] for j in pilots]
        self.ready = True
        (self.evidence / "scheduler.pid").write_text(str(os.getpid()) + "\n")

    def save(self, state="running"):
        self.data.update(updated_at=now(), scheduler_state=state)
        self.data["counts"] = dict(Counter(j["state"] for j in self.data["jobs"]))
        self.data["complete"] = self.data["counts"].get("complete", 0)
        self.data["total"] = len(self.pairs)
        write_json(self.evidence / "progress.json", self.data)
        write_json(self.video / "index.json", {
            k: self.data[k] for k in ("schema_version", "created_at", "updated_at", "scheduler_state",
                                      "video_batch", "evidence_batch", "roster_sha256", "player", "weapon_damage_scale",
                                      "counts", "complete", "total", "jobs")
        })

    def poll(self):
        for job in self.data["jobs"]:
            for attempt in job["attempts"]:
                process = self.processes.get(attempt["pid"])
                if process is not None:
                    rc = process.poll()
                    if rc is not None:
                        attempt.update(returncode=rc, finished_at=now())
                        del self.processes[attempt["pid"]]
                        print(now(), "EXIT", job["entrant"], job["opponent"], rc, flush=True)
                elif not attempt.get("finished_at") and not owns_process(attempt):
                    attempt.update(finished_at=now(), returncode=None, resumed_exit_unknown=True)
            refresh_job(job, self.roster[job["entrant"]], self.weapon_damage_scale)

    def launch(self, job):
        if digest(read_json(HERE / "entrants.json")) != self.roster_hash:
            raise ValueError("Entrants changed during the batch; refusing to mix selected robot revisions")
        number = max((a["number"] for a in job["attempts"]), default=0) + 1
        root = self.evidence / job["entrant"] / job["opponent"] / f"attempt-{number:02d}"
        root.mkdir(parents=True, exist_ok=False)
        video = Path(job["video_path"])
        if video.exists() or video.is_symlink():
            if video.is_symlink():
                raise ValueError("Refusing to archive a linked video")
            # A technical attempt's output is retained; completed bouts never reach launch.
            archived = root / "previous-incomplete-video.mp4"
            shutil.move(str(video), str(archived))
        output = root / "evidence"
        command = [sys.executable, "-B", str(HERE / "run_match.py"),
                   "--entrant", job["entrant"], "--opponent", job["opponent"],
                   "--reasoning-timeout", "150", "--video-output", str(self.video), "--output", str(output),
                   "--weapon-damage-scale", str(self.weapon_damage_scale), "--player", str(self.player)]
        environment = dict(os.environ, LP_NUM_THREADS="4", PYTHONUNBUFFERED="1", PYTHONDONTWRITEBYTECODE="1")
        environment.pop("GOOGLE_GEMINI_BASE_URL", None)
        environment.pop("GEMINI_API_KEY", None)
        attempt = {"number": number, "output": str(output), "log": str(root / "controller.log"),
                   "started_at": now(), "command": command, "returncode": None}
        # Persist intent before spawning, so an interrupted scheduler retains the attempt boundary.
        attempt["pid"] = -1
        job["attempts"].append(attempt)
        job["state"] = "starting"
        self.save()
        with Path(attempt["log"]).open("xb") as log:
            process = subprocess.Popen(command, cwd=HERE.parent, env=environment,
                                       stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT,
                                       start_new_session=True)
        attempt["pid"] = process.pid
        identity = process_identity(process.pid)
        attempt["pid_start"] = identity[0] if identity else None
        self.processes[process.pid] = process
        job["state"] = "running"
        self.last_launch = time.monotonic()
        self.save()
        print(now(), "START", job["entrant"], job["opponent"], "attempt", number, "pid", process.pid, flush=True)

    def run(self):
        try:
            self.open()
            last_save = 0.0
            last_signature = None
            while True:
                self.poll()
                active = [j for j in self.data["jobs"] if any(
                    a["pid"] in self.processes or owns_process(a) for a in j["attempts"])]
                busy = {j["entrant"] for j in active}
                passed_pilot = any(j["state"] == "complete" for j in self.data["jobs"])
                pilots = {tuple(x) for x in self.data["pilot_pairs"]}
                candidates = self.data["jobs"] if passed_pilot else [
                    j for j in self.data["jobs"] if (j["entrant"], j["opponent"]) in pilots]
                eligible = [j for j in candidates if j["entrant"] not in busy
                            and j["state"] in ("queued", "technical_interruption")
                            and len(j["attempts"]) < MAX_ATTEMPTS]
                limit = self.args.workers if passed_pilot else min(2, self.args.workers)
                if (not self.stop_requested and eligible and len(active) < limit
                        and time.monotonic() - self.last_launch >= LAUNCH_STAGGER):
                    self.launch(eligible[0])
                    continue
                if not active and (self.stop_requested or not eligible):
                    state = "complete" if all(j["state"] == "complete" for j in self.data["jobs"]) else (
                        "stopped" if self.stop_requested else "pilot_blocked" if not passed_pilot else "incomplete")
                    self.save(state)
                    print(now(), state.upper(), self.data["complete"], "/", len(self.pairs), self.data["counts"], flush=True)
                    return 0 if state == "complete" else 2
                signature = digest({"jobs": self.data["jobs"], "stop": self.stop_requested})
                if signature != last_signature or time.monotonic() - last_save >= 15:
                    self.save("draining" if self.stop_requested else "running")
                    last_signature, last_save = signature, time.monotonic()
                time.sleep(1)
        except (OSError, ValueError, RuntimeError) as exc:
            if self.ready:
                self.data["scheduler_error"] = str(exc)
                self.save("error")
            raise
        finally:
            for lock in self.locks:
                lock.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--video-batch", type=Path, required=True)
    parser.add_argument("--evidence-batch", type=Path, required=True)
    parser.add_argument("--workers", type=int, default=4)
    parser.add_argument("--player", type=Path, help="Unity Player executable for all bouts in this batch")
    parser.add_argument("--weapon-damage-scale", type=float, help="Override the arena environment's damage scale")
    args = parser.parse_args()
    if not 1 <= args.workers <= 4:
        parser.error("--workers must be between 1 and 4")
    if args.weapon_damage_scale is not None:
        try:
            validate_weapon_damage_scale(args.weapon_damage_scale)
        except ValueError as error:
            parser.error(str(error))
    scheduler = Scheduler(args)

    def drain(*_):
        scheduler.stop_requested = True
        print(now(), "Stopping new launches; active bouts continue to completion.", flush=True)

    signal.signal(signal.SIGTERM, drain)
    signal.signal(signal.SIGINT, drain)
    try:
        return scheduler.run()
    except (OSError, ValueError, RuntimeError) as exc:
        print("Scheduler stopped: " + str(exc), file=sys.stderr, flush=True)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
