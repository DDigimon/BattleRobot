"""Launch one private two-agent Unity arena."""

from contextlib import ExitStack, contextmanager
import fcntl
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import subprocess
import sys
import time

from isolated import RUNTIME, free_port, resolve_arena_settings, seed_data, terminate, weapon_damage_arguments
from unity_wars import UnityError


PROJECT = Path(__file__).resolve().parent.parent
DEFAULT_DUEL_PLAYER = Path(__file__).resolve().parent / "player-environment" / "Roster.x86_64"
LEGACY_DUEL_PLAYER = Path(__file__).resolve().parent / "player" / "Roster.x86_64"
RESOURCES = ("assembly_runtime_catalogue.json", "assembly_parts_runtime.json", "assembly_materials.json")


@contextmanager
def display_slot():
    # Xvfb's own display lock is created after the child starts.
    for number in range(227, 280):
        with Path(f"/tmp/dg-llm-duel-x{number}.lock").open("a") as lock:
            try:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError:
                continue
            if not Path(f"/tmp/.X{number}-lock").exists() and not Path(f"/tmp/.X11-unix/X{number}").exists():
                yield number
                return
    raise UnityError("No available arena display")


def seed_pair(source, data, blue, red, scratch):
    if blue == red:
        raise UnityError("A duel requires two distinct publications")
    seed_data(source, data, blue, red)
    seed_data(source, scratch, red, blue)
    target = data / "custom_robots"
    source_registry = scratch / "custom_robots"
    registry_file = target / "registry.json"
    registry = json.loads(registry_file.read_text())
    registry["robots"].extend(json.loads((source_registry / "registry.json").read_text())["robots"])
    registry["revision"] = len(registry["robots"])
    shutil.copyfile(source_registry / f"{red}.json", target / f"{red}.json")
    registry_file.write_text(json.dumps(registry))
    shutil.rmtree(scratch)


@contextmanager
def duel_arena(player, seed, blue, red, directory, weapon_damage_scale=None):
    player, weapon_damage_scale = resolve_arena_settings(
        player, weapon_damage_scale, default_player=DEFAULT_DUEL_PLAYER, legacy_player=LEGACY_DUEL_PLAYER)
    player = player.resolve(strict=True)
    if not player.is_file() or not os.access(player, os.X_OK):
        raise UnityError(f"Missing executable dual-agent Unity Player: {player}")
    directory.mkdir(parents=True)
    data, logs = directory / "unity-data", directory / "logs"
    logs.mkdir()
    seed_pair(seed, data, blue, red, directory / ".red-seed")
    for name in RESOURCES:
        shutil.copyfile(PROJECT / "display" / name, directory / name)
    deps = RUNTIME / "deps" / "root"
    lib = [deps / "usr/lib/x86_64-linux-gnu", deps / "lib/x86_64-linux-gnu",
           player.parent, player.parent / "Roster_Data/Plugins/x86_64"]
    env = os.environ.copy()
    env["PATH"] = f"{deps / 'usr/bin'}:{env.get('PATH', '')}"
    env["LD_LIBRARY_PATH"] = os.pathsep.join([str(p) for p in lib if p.is_dir()] +
                                            ([env["LD_LIBRARY_PATH"]] if env.get("LD_LIBRARY_PATH") else []))
    env.update(LIBGL_ALWAYS_SOFTWARE="1", XDG_RUNTIME_DIR=str(data / "xdg"), PYTHONDONTWRITEBYTECODE="1")
    (data / "xdg").mkdir(mode=0o700)
    xvfb, xauth = (shutil.which(name, path=env["PATH"]) for name in ("Xvfb", "xauth"))
    if not xvfb or not xauth:
        raise UnityError("Xvfb and xauth are required by the private duel arena")

    with ExitStack() as stack:
        def start(command, name):
            with (logs / f"{name}.log").open("wb") as log:
                process = subprocess.Popen([str(x) for x in command], env=env, start_new_session=True,
                                           stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT)
            stack.callback(terminate, process)
            return process

        number = stack.enter_context(display_slot())
        authority = data / "Xauthority"
        authority.touch(mode=0o600)
        env.update(DISPLAY=f":{number}", XAUTHORITY=str(authority))
        subprocess.run([xauth, "-f", str(authority), "add", env["DISPLAY"], ".", secrets.token_hex(16)],
                       env=env, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, check=True, timeout=5)
        x = start([xvfb, env["DISPLAY"], "-screen", "0", "960x600x24", "-nolisten", "tcp", "-auth", authority], "xvfb")
        for _ in range(60):
            if x.poll() is not None:
                raise UnityError(f"Xvfb exited during startup: {logs}")
            if Path(f"/tmp/.X11-unix/X{number}").exists():
                break
            time.sleep(0.1)
        else:
            raise UnityError(f"Xvfb startup timed out: {logs}")

        port = free_port()
        http = start([sys.executable, PROJECT / "display/server.py", "--port", port,
                      "--data-root", data, "--no-recording"], "server")
        damage_args = weapon_damage_arguments(player, weapon_damage_scale,
                                             default_player=DEFAULT_DUEL_PLAYER, legacy_player=LEGACY_DUEL_PLAYER)
        unity = start([player, "-batchmode", "-force-glcore", "-screen-width", 960, "-screen-height", 600,
                       "--roster-data-dir", data, "--llm-duel", *damage_args, "--preview-fps", 10,
                       "--preview-width", 640, "--preview-height", 400, "--preview-jpeg-quality", 82,
                       "-logFile", logs / "unity.log"], "player")
        for _ in range(100):
            if http.poll() is not None or unity.poll() is not None:
                raise UnityError(f"Private duel server or Player exited: {logs}")
            try:
                with socket.create_connection(("127.0.0.1", port), timeout=0.2):
                    break
            except OSError:
                time.sleep(0.1)
        else:
            raise UnityError(f"Private duel service startup timed out: {logs}")
        yield f"http://127.0.0.1:{port}", data
