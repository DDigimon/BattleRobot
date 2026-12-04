#!/usr/bin/env python3
"""Manage this deployment's Linux Unity Player and private virtual display."""
import argparse
import fcntl
import importlib.util
import json
import math
import os
from pathlib import Path
import secrets
import shutil
import signal
import subprocess
import sys
import time

ROOT = Path(__file__).resolve().parent
DATA = ROOT / "data"
REGISTRY = DATA / "processes.json"
PLAYER = ROOT / "player" / "Roster.x86_64"
PREVIEW = ROOT.parent / "data"
DEPS = ROOT / "deps" / "root"
ROBOT_IDS = frozenset(
    robot["id"]
    for robot in json.loads((ROOT.parent / "robot_catalogue.json").read_text())["robots"]
)
CAPTURE_CONFIG = PREVIEW / "roster_preview_config.json"
_custom_spec = importlib.util.spec_from_file_location("managed_custom_robots", ROOT.parent / "publications.py")
_custom = importlib.util.module_from_spec(_custom_spec)
_custom_spec.loader.exec_module(_custom)


def runtime_robot_ids():
    """Include only immutable custom snapshots acknowledged by this Native."""
    return ROBOT_IDS | frozenset(row["id"] for row in _custom.ready_robots(PREVIEW))


def read_json(path):
    try:
        value = json.loads(path.read_text())
        return value if isinstance(value, dict) else {}
    except (OSError, ValueError):
        return {}


def save_registry(value):
    temporary = REGISTRY.with_suffix(".tmp")
    temporary.write_text(json.dumps(value, indent=2) + "\n")
    temporary.replace(REGISTRY)


def identity(pid):
    try:
        proc = Path("/proc") / str(int(pid))
        if proc.stat().st_uid != os.getuid():
            return None
        stat = (proc / "stat").read_text().rsplit(")", 1)[1].split()
        if stat[0] == "Z":
            return None
        return {
            "pid": int(pid),
            "start_ticks": stat[19],
            "exe": str((proc / "exe").resolve(strict=True)),
            "cwd": str((proc / "cwd").resolve(strict=True)),
            "argv": [
                v.decode(errors="replace")
                for v in (proc / "cmdline").read_bytes().split(b"\0")
                if v
            ],
        }
    except (OSError, ValueError, TypeError, IndexError):
        return None


def matches(record):
    expected = record.get("identity")
    if not isinstance(expected, dict) or expected.get("cwd") != str(ROOT):
        return False
    if record.get("kind") == "unity":
        if expected.get("exe") != str(PLAYER.resolve()):
            return False
        argv = expected.get("argv", [])
        if (
            "--roster-data-dir" not in argv
            or str(PREVIEW) not in argv
            or str(PLAYER) not in argv
        ):
            return False
    elif record.get("kind") == "display":
        if Path(expected.get("exe", "")).name != "Xvfb":
            return False
        if "-nolisten" not in expected.get("argv", []):
            return False
        authority = record.get("authority", "")
        if not authority.startswith(
            str(DATA) + os.sep
        ) or authority not in expected.get("argv", []):
            return False
    else:
        return False
    return identity(expected.get("pid")) == expected


def terminate(record):
    if not matches(record):
        return False
    pid = record["identity"]["pid"]
    try:
        os.kill(pid, signal.SIGTERM)
    except ProcessLookupError:
        return True
    deadline = time.monotonic() + 3
    while matches(record) and time.monotonic() < deadline:
        time.sleep(0.1)
    if matches(record):
        os.kill(pid, signal.SIGKILL)
    return True


def stop_registry(registry):
    for kind in ("unity", "display"):
        for record in registry.get("processes", []):
            if record.get("kind") == kind:
                changed = terminate(record)
                print(("Stopped " if changed else "Skipped absent or changed ") + kind)
    save_registry({"state": "stopped", "processes": [], "updated_at": time.time()})


def environment(software):
    env = os.environ.copy()
    libraries = [
        DEPS / "usr/lib/x86_64-linux-gnu",
        DEPS / "lib/x86_64-linux-gnu",
        PLAYER.parent,
        PLAYER.parent / "Roster_Data/Plugins/x86_64",
    ]
    env["LD_LIBRARY_PATH"] = ":".join(str(p) for p in libraries if p.is_dir())
    if os.environ.get("LD_LIBRARY_PATH"):
        env["LD_LIBRARY_PATH"] += ":" + os.environ["LD_LIBRARY_PATH"]
    env["PATH"] = str(DEPS / "usr/bin") + ":" + env.get("PATH", "")
    if software:
        env["LIBGL_ALWAYS_SOFTWARE"] = "1"
    # Per-user runtime files, separate from an existing desktop session.
    runtime = DATA / "xdg-runtime"
    runtime.mkdir(mode=0o700, exist_ok=True)
    runtime.chmod(0o700)
    env["XDG_RUNTIME_DIR"] = str(runtime)
    return env


def register(process, kind, **extra):
    for _ in range(20):
        value = identity(process.pid)
        if value:
            return {"kind": kind, "identity": value, **extra}
        if process.poll() is not None:
            break
        time.sleep(0.025)
    raise RuntimeError(kind + " exited before its process identity could be recorded")


def telemetry():
    info = read_json(PREVIEW / "roster_runtime.json")
    robot_id = info.get("robot_id")
    frame = PREVIEW / (robot_id + ".jpg") if robot_id in runtime_robot_ids() else None
    try:
        age = max(0, time.time() - frame.stat().st_mtime) if frame else None
    except (OSError, AttributeError):
        age = None
    return info, age


def capture_settings(fps=None, width=None, height=None, jpeg_quality=None):
    current = read_json(CAPTURE_CONFIG)
    settings = {}
    for key, requested, fallback, minimum, maximum in (
        ("fps", fps, 30, 1, 30),
        ("width", width, 1280, 320, 1920),
        ("height", height, 800, 200, 1200),
        ("jpeg_quality", jpeg_quality, 85, 25, 95),
    ):
        value = requested if requested is not None else current.get(key, fallback)
        if (
            type(value) not in (int, float)
            or not math.isfinite(value)
            or not minimum <= value <= maximum
        ):
            raise ValueError(f"{key} must be between {minimum} and {maximum}")
        settings[key] = float(value) if key == "fps" else int(value)
    return settings


def write_capture_settings(settings):
    PREVIEW.mkdir(parents=True, exist_ok=True)
    temporary = CAPTURE_CONFIG.with_suffix(".tmp")
    temporary.write_text(json.dumps(settings, indent=2) + "\n")
    temporary.replace(CAPTURE_CONFIG)


def status():
    registry = read_json(REGISTRY)
    processes = [
        {
            "kind": p.get("kind"),
            "pid": p.get("identity", {}).get("pid"),
            "identified_running": matches(p),
        }
        for p in registry.get("processes", [])
    ]
    info, age = telemetry()
    print(
        json.dumps(
            {
                "processes": processes,
                "frame_age_seconds": age,
                "capture_config": read_json(CAPTURE_CONFIG),
                "runtime": {
                    k: info.get(k)
                    for k in (
                        "state",
                        "robot_id",
                        "platform",
                        "pid",
                        "unity_version",
                        "simulation_seconds",
                        "selection_revision",
                        "world_x",
                        "world_z",
                        "heading_deg",
                        "forward",
                        "turn",
                        "weapon_busy",
                        "weapon_cycle_count",
                        "message",
                        "capture_target_fps",
                        "capture_fps",
                        "width",
                        "height",
                        "jpeg_quality",
                        "jpeg_bytes",
                        "readback_ms",
                        "encode_ms",
                        "capture_latency_ms",
                        "capture_pipeline",
                    )
                },
            },
            ensure_ascii=False,
            indent=2,
        )
    )


def start(software=True, settings=None):
    if not PLAYER.is_file() or not os.access(PLAYER, os.X_OK):
        raise RuntimeError("Missing executable Player: " + str(PLAYER))
    settings = settings or capture_settings()
    write_capture_settings(settings)
    existing = read_json(REGISTRY)
    live = [p for p in existing.get("processes", []) if matches(p)]
    native = next((p for p in live if p["kind"] == "unity"), None)
    if native:
        info, age = telemetry()
        updated_at = info.get("updated_at")
        healthy = (
            any(p["kind"] == "display" for p in live)
            and info.get("pid") == native["identity"]["pid"]
            and info.get("state") == "running"
            and info.get("robot_id") in runtime_robot_ids()
            and age is not None
            and age < 5
            and type(updated_at) in (int, float)
            and 0 <= time.time() - updated_at < 5
        )
        if healthy:
            print(
                "This deployment's Unity Player is healthy; capture settings were written for hot reload."
            )
            status()
            return
        print("Restarting this deployment's stale Player or virtual display.")
    if live:
        stop_registry(existing)
    xvfb = DEPS / "usr/bin/Xvfb"
    if not xvfb.is_file():
        found = shutil.which("Xvfb")
        if not found:
            raise RuntimeError(
                "Xvfb is missing; restore the bundled Xvfb under deps/root"
            )
        xvfb = Path(found)
    bundled_xauth = DEPS / "usr/bin/xauth"
    xauth = str(bundled_xauth) if bundled_xauth.is_file() else shutil.which("xauth")
    if not xauth:
        raise RuntimeError(
            "xauth is missing; download and unpack its Ubuntu package under deps/root"
        )
    PREVIEW.mkdir(parents=True, exist_ok=True)
    env = environment(software)
    registry = {"state": "starting", "started_at": time.time(), "processes": []}
    save_registry(registry)
    deadline = time.monotonic() + 30
    try:
        # Respect other local displays; TCP is disabled and the cookie stays private.
        display = next(
            (
                n
                for n in range(177, 227)
                if not Path(f"/tmp/.X{n}-lock").exists()
                and not Path(f"/tmp/.X11-unix/X{n}").exists()
            ),
            None,
        )
        if display is None:
            raise RuntimeError("No free display in :177 through :226")
        authority = DATA / ("Xauthority-" + str(display))
        authority.touch(mode=0o600, exist_ok=True)
        authority.chmod(0o600)
        subprocess.run(
            [
                xauth,
                "-f",
                str(authority),
                "add",
                ":" + str(display),
                ".",
                secrets.token_hex(16),
            ],
            env=env,
            check=True,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.PIPE,
        )
        env["DISPLAY"] = ":" + str(display)
        env["XAUTHORITY"] = str(authority)
        with (DATA / "xvfb.log").open("ab") as log:
            process = subprocess.Popen(
                [
                    str(xvfb),
                    env["DISPLAY"],
                    "-screen",
                    "0",
                    "960x600x24",
                    "-nolisten",
                    "tcp",
                    "-auth",
                    str(authority),
                ],
                cwd=ROOT,
                env=env,
                stdin=subprocess.DEVNULL,
                stdout=log,
                stderr=log,
                start_new_session=True,
            )
        registry["processes"].append(
            register(process, "display", authority=str(authority))
        )
        save_registry(registry)
        ready = time.monotonic() + 7
        while not Path(f"/tmp/.X11-unix/X{display}").exists():
            if process.poll() is not None or time.monotonic() >= ready:
                raise RuntimeError("Xvfb failed to become ready; inspect data/xvfb.log")
            time.sleep(0.1)
        command = [
            str(PLAYER),
            "-batchmode",
            "-force-glcore",
            "-screen-width",
            "960",
            "-screen-height",
            "600",
            "--roster-data-dir",
            str(PREVIEW),
            "--preview-fps",
            str(settings["fps"]),
            "--preview-width",
            str(settings["width"]),
            "--preview-height",
            str(settings["height"]),
            "--preview-jpeg-quality",
            str(settings["jpeg_quality"]),
            "-logFile",
            str(DATA / "unity-player.log"),
        ]
        with (DATA / "unity-launcher.log").open("ab") as log:
            unity = subprocess.Popen(
                command,
                cwd=ROOT,
                env=env,
                stdin=subprocess.DEVNULL,
                stdout=log,
                stderr=log,
                start_new_session=True,
            )
        registry["processes"].append(register(unity, "unity"))
        save_registry(registry)
        while time.monotonic() < deadline:
            if unity.poll() is not None:
                raise RuntimeError(
                    "Unity Player exited; inspect data/unity-player.log and data/unity-launcher.log"
                )
            info, age = telemetry()
            position = [
                info.get("world_x"),
                info.get("world_z"),
                info.get("heading_deg"),
            ]
            if info.get("pid") == unity.pid:
                if info.get("state") == "error":
                    raise RuntimeError("Unity reported: " + str(info.get("message")))
                if info.get("state") == "running" and "capture_target_fps" not in info:
                    raise RuntimeError(
                        "The Player does not support configurable capture; deploy the updated Linux build first"
                    )
                if (
                    info.get("state") == "running"
                    and info.get("platform") == "LinuxPlayer"
                    and info.get("capture_target_fps") == settings["fps"]
                    and age is not None
                    and age < 5
                    and info.get("robot_id") in runtime_robot_ids()
                    and (PREVIEW / (info["robot_id"] + ".jpg")).stat().st_mtime
                    >= registry["started_at"]
                    and all(
                        type(v) in (int, float) and math.isfinite(v) for v in position
                    )
                ):
                    registry["state"] = "running"
                    registry["display"] = env["DISPLAY"]
                    registry["software_gl"] = software
                    save_registry(registry)
                    print(
                        "Started remote Unity Player and received a fresh camera frame."
                    )
                    status()
                    return
            time.sleep(0.2)
        raise RuntimeError(
            "No verified Unity robot roster camera telemetry within 30 seconds; inspect data/*.log"
        )
    except BaseException:
        stop_registry(registry)
        raise


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("start", "status", "stop", "configure"))
    parser.add_argument(
        "--hardware-gl",
        action="store_true",
        help="Try the host GL driver instead of Mesa software GL",
    )
    parser.add_argument(
        "--fps",
        type=float,
        help="Capture target, 1-30 FPS (default 30 when not configured)",
    )
    parser.add_argument(
        "--width", type=int, help="Capture width, 320-1920 (default 1280)"
    )
    parser.add_argument(
        "--height", type=int, help="Capture height, 200-1200 (default 800)"
    )
    parser.add_argument(
        "--jpeg-quality", type=int, help="JPEG quality, 25-95 (default 85)"
    )
    args = parser.parse_args()
    if sys.platform != "linux":
        parser.error("Run this manager on the remote Linux server, not on macOS")
    DATA.mkdir(parents=True, exist_ok=True)
    with (DATA / "manager.lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        if args.action == "start":
            start(
                not args.hardware_gl,
                capture_settings(args.fps, args.width, args.height, args.jpeg_quality),
            )
        elif args.action == "configure":
            settings = capture_settings(
                args.fps, args.width, args.height, args.jpeg_quality
            )
            write_capture_settings(settings)
            print(
                "Capture settings written; an updated running Player checks this file every second."
            )
            status()
        elif args.action == "stop":
            stop_registry(read_json(REGISTRY))
        else:
            status()


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
        print("Unity remote: " + str(error), file=sys.stderr)
        raise SystemExit(1)
