"""Run a dedicated Unity and HTTP pair with a fresh, private data root."""

from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import secrets
import shutil
import signal
import socket
import subprocess
import sys
import time

from unity_wars import UnityError


PROJECT = Path(__file__).resolve().parent.parent
RUNTIME = PROJECT / "display" / "roster_runtime"
DEFAULT_PLAYER = RUNTIME / "player" / "Roster.x86_64"
LEGACY_PLAYER = Path(__file__).resolve().parent / ".rules-player-180" / "Roster.x86_64"
DAMAGE_DEFAULTS = PROJECT / "display" / "damage_defaults.json"
LEGACY_WEAPON_DAMAGE_SCALE = 1.0


def experiment_results_root():
    configured = os.environ.get("DG_ROBOT_WAR_RESULTS_ROOT")
    return Path(configured).expanduser().resolve() if configured else PROJECT.parent / "results"


def validate_weapon_damage_scale(value):
    if type(value) not in (int, float) or not 0 < value <= 1:
        raise ValueError("Weapon damage scale must be a finite number in (0, 1]")
    return float(value)


def environment_weapon_damage_scale():
    try:
        value = json.loads(DAMAGE_DEFAULTS.read_text())["weapon_damage_scale"]
        return validate_weapon_damage_scale(value)
    except (OSError, KeyError, TypeError, ValueError) as error:
        raise ValueError(f"Invalid or missing weapon damage scale in {DAMAGE_DEFAULTS}") from error


def resolve_arena_settings(player, weapon_damage_scale, *, default_player, legacy_player, saved=None):
    """Resolve new defaults or retain the exact settings of a saved batch."""
    requested_player = Path(player).resolve() if player is not None else None
    requested_scale = (validate_weapon_damage_scale(weapon_damage_scale)
                       if weapon_damage_scale is not None else None)
    if saved is None:
        scale = environment_weapon_damage_scale() if requested_scale is None else requested_scale
        return requested_player or default_player.resolve(), scale

    if not isinstance(saved, dict):
        raise ValueError("Saved arena settings must be a JSON object")
    saved_player = saved.get("player", str(legacy_player))
    if not isinstance(saved_player, str) or not saved_player:
        raise ValueError("Saved Unity Player path is invalid")
    saved_player = Path(saved_player).resolve()
    saved_scale = validate_weapon_damage_scale(saved.get("weapon_damage_scale", LEGACY_WEAPON_DAMAGE_SCALE))
    if ((requested_player is not None and requested_player != saved_player)
            or (requested_scale is not None and requested_scale != saved_scale)):
        raise ValueError("Resume requires the saved Unity Player and weapon damage scale")
    return saved_player, saved_scale


def weapon_damage_arguments(player, scale, *, default_player, legacy_player):
    """Use the embedded setting on current builds and preserve legacy launches."""
    if player == legacy_player.resolve() and scale == LEGACY_WEAPON_DAMAGE_SCALE:
        return []
    if player == default_player.resolve():
        # A resumed batch or explicit override already has a validated scale.
        # If the current config is unavailable, send that scale to the Player.
        try:
            embedded_scale = environment_weapon_damage_scale()
        except ValueError:
            embedded_scale = None
        if scale == embedded_scale:
            return []
    return ["--weapon-damage-scale", str(scale)]


def seed_data(source, destination, robot, opponent):
    destination.mkdir(mode=0o700)
    if not robot.startswith("custom_"):
        raise UnityError("The isolated bout requires an existing registered custom publication")
    src = source / "custom_robots"
    dst = destination / "custom_robots"
    registry = json.loads((src / "registry.json").read_text())
    entry = next((row for row in registry["robots"] if row["robot_id"] == robot), None)
    if not entry:
        raise UnityError(f"{robot} is absent from {src / 'registry.json'}")
    visibility = src / "visibility.json"
    if visibility.exists() and robot in json.loads(visibility.read_text())["deleted_robot_ids"]:
        raise UnityError(f"{robot} was deleted from the source roster")
    source_snapshot = src / f"{robot}.json"
    publication = source_snapshot.read_bytes()
    if hashlib.sha256(publication).hexdigest() != entry["publication_sha256"]:
        raise UnityError(f"Publication digest disagrees for {robot}")
    dst.mkdir()
    (dst / source_snapshot.name).write_bytes(publication)
    (dst / "registry.json").write_text(json.dumps(dict(schema_version=1, revision=1, robots=[entry])))
    for identity in (robot, opponent):
        for suffix in ("_tuning.json", "_battery.json"):
            config = source / (identity + suffix)
            if config.is_file():
                shutil.copyfile(config, destination / config.name)


def free_port():
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        port = listener.getsockname()[1]
    if port == 8766:
        return free_port()
    return port


def terminate(process):
    if process.poll() is not None:
        return
    try:
        os.killpg(process.pid, signal.SIGTERM)
        process.wait(timeout=8)
    except ProcessLookupError:
        pass
    except subprocess.TimeoutExpired:
        os.killpg(process.pid, signal.SIGKILL)
        process.wait()


@contextmanager
def isolated_arena(args, robot, opponent, bout_dir):
    player = (args.player or DEFAULT_PLAYER).resolve()
    if not player.is_file() or not os.access(player, os.X_OK):
        raise UnityError(f"Missing executable Unity Player: {player}. Supply the updated executable with --player.")
    damage_options = weapon_damage_arguments(player, args.weapon_damage_scale,
                                            default_player=DEFAULT_PLAYER, legacy_player=LEGACY_PLAYER)
    bout_dir.mkdir(parents=True)
    seed = args.seed_data.resolve()
    data = bout_dir / "unity-data"
    seed_data(seed, data, robot, opponent)
    # The Native factory resolves these resources relative to the data directory's parent.
    for resource in ("assembly_runtime_catalogue.json", "assembly_parts_runtime.json", "assembly_materials.json"):
        shutil.copyfile(PROJECT / "display" / resource, bout_dir / resource)
    env = os.environ.copy()
    env["PYTHONDONTWRITEBYTECODE"] = "1"
    port = free_port()
    logs = bout_dir / "logs"
    logs.mkdir()
    processes = []

    def start(command, tag):
        with (logs / (tag + ".log")).open("wb") as log:
            process = subprocess.Popen(
                [str(item) for item in command], start_new_session=True, env=env,
                stdout=log, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL,
            )
        processes.append(process)
        return process

    try:
        graphics = []
        if sys.platform.startswith("linux"):
            deps = RUNTIME / "deps" / "root"
            env["PATH"] = str(deps / "usr/bin") + os.pathsep + env.get("PATH", "")
            libraries = (deps / "usr/lib/x86_64-linux-gnu", deps / "lib/x86_64-linux-gnu",
                         player.parent, player.parent / "Roster_Data" / "Plugins" / "x86_64")
            env["LD_LIBRARY_PATH"] = os.pathsep.join(
                [str(path) for path in libraries if path.is_dir()]
                + ([env["LD_LIBRARY_PATH"]] if env.get("LD_LIBRARY_PATH") else [])
            )
            env["LIBGL_ALWAYS_SOFTWARE"] = "1"
            xdg = data / "xdg"
            xdg.mkdir(mode=0o700)
            env["XDG_RUNTIME_DIR"] = str(xdg)
            xvfb = shutil.which("Xvfb", path=env["PATH"])
            xauth = shutil.which("xauth", path=env["PATH"])
            if not xvfb or not xauth:
                raise UnityError("The isolated Linux Player needs Xvfb and xauth")
            number = next((n for n in range(227, 280) if not Path(f"/tmp/.X{n}-lock").exists()
                           and not Path(f"/tmp/.X11-unix/X{n}").exists()), None)
            if number is None:
                raise UnityError("No free Xvfb display")
            display = f":{number}"
            authority = data / "Xauthority"
            authority.touch(mode=0o600)
            subprocess.run(
                [xauth, "-f", str(authority), "add", display, ".", secrets.token_hex(16)],
                env=env, check=True, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, timeout=5,
            )
            env["DISPLAY"], env["XAUTHORITY"] = display, str(authority)
            xvfb_process = start([xvfb, display, "-screen", "0", "960x600x24", "-nolisten", "tcp",
                                  "-auth", authority], "xvfb")
            for _ in range(60):
                if xvfb_process.poll() is not None:
                    break
                if Path(f"/tmp/.X11-unix/X{number}").exists():
                    break
                time.sleep(0.1)
            else:
                raise UnityError(f"Xvfb startup timed out, see {logs}")
            if xvfb_process.poll() is not None:
                raise UnityError(f"Xvfb startup failed, see {logs}")
            graphics = ["-force-glcore"]
        http = start([sys.executable, PROJECT / "display" / "server.py", "--port", port,
                      "--data-root", data, "--no-recording"], "server")
        native = start([player, "-batchmode", *graphics, *damage_options, "-screen-width", 960, "-screen-height", 600,
                        "--roster-data-dir", data, "--preview-fps", 10, "--preview-width", 640,
                        "--preview-height", 400, "--preview-jpeg-quality", 82,
                        "-logFile", logs / "unity.log"], "player")
        for _ in range(80):
            if http.poll() is not None or native.poll() is not None:
                raise UnityError(f"Isolated WARS process exited during startup, see {logs}")
            try:
                with socket.create_connection(("127.0.0.1", port), timeout=0.2):
                    break
            except OSError:
                time.sleep(0.1)
        else:
            raise UnityError(f"Display service startup timed out, see {logs}")
        yield f"http://127.0.0.1:{port}"
    except subprocess.SubprocessError as error:
        raise UnityError(f"Isolated graphics startup failed, see {logs}: {error}") from error
    finally:
        for process in reversed(processes):
            terminate(process)
