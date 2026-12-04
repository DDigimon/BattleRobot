"""Run and resume the family-first, color-swapped Unity tournament."""

import argparse
import asyncio
import fcntl
import json
import math
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import time

HERE = Path(__file__).resolve().parent
PROJECT = HERE.parent
sys.path.insert(0, str(PROJECT / "llms_control"))

from arena import DEFAULT_DUEL_PLAYER, LEGACY_DUEL_PLAYER, duel_arena
from duel_round import DuelRound, smoke
from isolated import experiment_results_root, resolve_arena_settings, validate_weapon_damage_scale
from run_match import ROSTER, write_json
from series import load, new_tournament, next_game, record_result, save, schedule, summary


MAX_TECHNICAL_ATTEMPTS = 3


def read(path):
    return json.loads(path.read_text())


def configure_arena(args, saved=None):
    args.player, args.weapon_damage_scale = resolve_arena_settings(
        args.player, args.weapon_damage_scale, default_player=DEFAULT_DUEL_PLAYER,
        legacy_player=LEGACY_DUEL_PLAYER, saved=saved)


def run_job(job_path, args):
    job = read(job_path)
    out, video = Path(job["out"]), Path(job["video"])
    blue, red = job["entrants"]["blue"], job["entrants"]["red"]
    try:
        with duel_arena(args.player, args.seed, blue["robot_id"], red["robot_id"], out,
                        args.weapon_damage_scale) as (base, data):
            result = asyncio.run(DuelRound(base, data, blue, red, out, video, args).run())
    except (OSError, RuntimeError, ValueError, subprocess.SubprocessError) as error:
        out.mkdir(parents=True, exist_ok=True)
        result = {"status": "technical_interruption", "terminal": False, "fault": str(error)}
        write_json(out / "result.json", result)
    print(job["game"]["game_id"], result["status"], result.get("winner_side"), result.get("fault"), flush=True)
    return 0 if result["status"] == "finished" and set(result["videos"]) == {"blue", "red"} else 1


def live_worker(pid, job):
    try:
        directory = Path("/proc") / str(pid)
        fields = (directory / "stat").read_text().rsplit(")", 1)[1].split()
        command = (directory / "cmdline").read_bytes().split(b"\0")
        return fields[0] != "Z" and os.fsencode(job) in command and b"--worker" in command
    except (OSError, ValueError, IndexError):
        return False


def running_worker(attempt):
    job = attempt / "job.json"
    pid = attempt / "worker.pid"
    if pid.is_file() and live_worker(int(pid.read_text()), job):
        return True
    # A restart may land between child spawn and writing its PID file.
    return any(live_worker(int(proc.name), job) for proc in Path("/proc").glob("[0-9]*"))


def result_for_game(attempts, game, entrants, video_dir, weapon_damage_scale):
    for attempt in attempts:
        path = attempt / "round" / "result.json"
        if not path.exists():
            continue
        result = read(path)
        if not result.get("terminal"):
            continue
        identity = (result["match_id"], result["round_id"])
        actual = result["native"]
        blue, red = (entrants[game[side]] for side in ("blue", "red"))
        if (result["status"] != "finished" or result["winner_side"] not in ("blue", "red", "draw")
                or not all(identity) or identity != (actual["match_id"], actual["round_id"])
                or not actual.get("external_agent")
                or actual.get("weapon_damage_scale", 1.0) != weapon_damage_scale
                or result["blue_robot_id"] != blue["robot_id"] or result["red_robot_id"] != red["robot_id"]):
            raise ValueError(f"Terminal result needs review: {path}")
        videos = result.get("videos") or {}
        for side in ("blue", "red"):
            if side not in videos:
                raise ValueError(f"Terminal game is missing its {side} video: {path}")
            clip = videos[side]
            file = video_dir / f"{side}.mp4"
            if (Path(clip["path"]) != file or not file.is_file() or file.stat().st_size != clip["bytes"]
                    or (clip["match_id"], clip["round_id"]) != identity
                    or clip["first_frame_at"] >= clip["terminal_at"]
                    or clip["terminal_at"] != actual["updated_at"] or clip["last_frame_at"] < clip["terminal_at"]):
                raise ValueError(f"Video provenance needs review: {file}")
        return result, path
    return None, None


def worker_command(job, args):
    command = [sys.executable, "-B", str(Path(__file__).resolve()), "--worker", str(job)]
    for name in ("player", "seed", "proxy_url", "luna_model", "codex", "gemini", "reasoning_timeout", "weapon_damage_scale",
                 "luna_timeout", "decision_period", "tactic_period", "frame_age", "action_age", "wall_timeout"):
        command.extend((f"--{name.replace('_', '-')}", str(getattr(args, name))))
    return command


def start_game(game, entrants, attempt, video, args):
    attempt.mkdir(parents=True)
    job = attempt / "job.json"
    write_json(job, {"game": game, "out": str(attempt / "round"), "video": str(video),
                     "entrants": {side: entrants[game[side]] for side in ("blue", "red")}})
    env = os.environ.copy()
    for name in ("GOOGLE_GEMINI_BASE_URL", "GEMINI_API_KEY"):
        env.pop(name, None)
    env.update(PYTHONUNBUFFERED="1", LP_NUM_THREADS="4")
    with (attempt / "worker.log").open("wb") as log:
        child = subprocess.Popen(worker_command(job, args), cwd=PROJECT, env=env, start_new_session=True,
                                 stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT)
    (attempt / "worker.pid").write_text(str(child.pid) + "\n")
    print("START", game["game_id"], f"blue={game['blue']}", f"red={game['red']}", child.pid, flush=True)
    return child


def run_tournament(args):
    data, media = (args.storage.resolve() / name / args.run for name in ("data", "video"))
    data.mkdir(parents=True, exist_ok=True)
    media.mkdir(parents=True, exist_ok=True)
    state_file = data / "tournament.json"
    with (data / ".director.lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        settings_path = data / "settings.json"
        resuming = state_file.exists()
        saved_settings = {} if resuming else None
        if settings_path.exists():
            saved_settings = read(settings_path)
            if not isinstance(saved_settings, dict):
                raise ValueError(f"Invalid tournament settings: {settings_path}")
        configure_arena(args, saved_settings)
        if not args.player.is_file():
            raise ValueError(f"Missing duel Player: {args.player}")
        settings = {"weapon_damage_scale": args.weapon_damage_scale, "player": str(args.player)}
        if not settings_path.exists():
            write_json(settings_path, settings)
        if resuming:
            state = load(state_file)
        else:
            state = new_tournament(ROSTER, tournament_id=args.run, draw_policy="replay")
            save(state_file, state, expected_revision=-1)
        processes = []
        last_launch = 0.0
        while True:
            processes = [child for child in processes if child.poll() is None]
            state = schedule(state)
            view = summary(state)
            write_json(media / "index.json", {"summary": view, "series": state["series"], "settings": settings})
            games = [game for row in state["series"] if (game := next_game(state, row["series_id"]))]
            if not games:
                print("TOURNAMENT_FINISHED", json.dumps(view, ensure_ascii=False), flush=True)
                return 0
            queue = []
            busy = set()
            recorded = False
            for game in games:
                suffix = Path(game["series_id"]) / f"g{game['number']:03d}"
                game_data, game_video = data / suffix, media / suffix
                attempts = sorted(game_data.glob("attempt-*"))
                result, path = result_for_game(attempts, game, state["entrants"], game_video, args.weapon_damage_scale)
                if result:
                    previous = state["revision"]
                    state = record_result(state, game["game_id"], result["winner_side"], evidence={
                        "match_id": result["match_id"], "round_id": result["round_id"], "result_path": str(path),
                        "end_reason": result["end_reason"], "videos": result["videos"],
                    })
                    save(state_file, state, expected_revision=previous)
                    print("RESULT", game["game_id"], result["winner_side"], result["end_reason"], flush=True)
                    recorded = True
                elif attempts and running_worker(attempts[-1]):
                    busy.update((game["blue"], game["red"]))
                elif len(attempts) >= MAX_TECHNICAL_ATTEMPTS:
                    raise ValueError(f"Technical attempt limit reached for {game['game_id']}: {attempts[-1]}")
                else:
                    queue.append((game, game_data / f"attempt-{len(attempts) + 1:02d}", game_video))
            if recorded:
                continue
            for game, attempt, video in queue:
                sides = {game["blue"], game["red"]}
                if not sides & busy and time.monotonic() - last_launch >= 7:
                    processes.append(start_game(game, state["entrants"], attempt, video, args))
                    last_launch = time.monotonic()
                    break
            time.sleep(2)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--run", help="Unique run ID; repeat to resume")
    mode.add_argument("--worker", type=Path, help=argparse.SUPPRESS)
    mode.add_argument("--smoke", type=Path, help="Native two-input/two-camera test without model inference")
    parser.add_argument("--storage", type=Path, default=experiment_results_root() / "llm_battle",
                        metavar="TOURNAMENT_PATH", help="Path for tournament data and video. Defaults to llm_battle "
                                                        "under DG_ROBOT_WAR_RESULTS_ROOT or results beside the project.")
    parser.add_argument("--player", type=Path)
    parser.add_argument("--seed", type=Path, default=PROJECT / "display/data")
    parser.add_argument("--proxy-url", default="http://127.0.0.1:4141/v1")
    parser.add_argument("--luna-model", default="gpt-6-luna")
    parser.add_argument("--weapon-damage-scale", type=float, help="Override the arena environment's damage scale")
    parser.add_argument("--codex", default="codex")
    parser.add_argument("--gemini", default="gemini")
    parser.add_argument("--reasoning-timeout", type=float, default=150)
    parser.add_argument("--luna-timeout", type=float, default=7)
    parser.add_argument("--decision-period", type=float, default=1.4)
    parser.add_argument("--tactic-period", type=float, default=12.0)
    parser.add_argument("--frame-age", type=float, default=0.8)
    parser.add_argument("--action-age", type=float, default=7.5)
    parser.add_argument("--wall-timeout", type=float, default=600)
    args = parser.parse_args(argv)
    if args.weapon_damage_scale is not None:
        try:
            validate_weapon_damage_scale(args.weapon_damage_scale)
        except ValueError as error:
            parser.error(str(error))
    for key, value in vars(args).items():
        if type(value) is float and not (math.isfinite(value) and value > 0):
            parser.error(f"{key} must be positive and finite")
        if isinstance(value, Path):
            setattr(args, key, value.expanduser().resolve())
    if args.worker or args.smoke:
        try:
            configure_arena(args)
        except ValueError as error:
            parser.error(str(error))
    if args.worker:
        return run_job(args.worker, args)
    if args.smoke:
        blue, red = (ROSTER[color]["robot_id"] for color in ("sol", "astra"))
        with duel_arena(args.player, args.seed, blue, red, args.smoke, args.weapon_damage_scale) as (base, data):
            asyncio.run(smoke(base, data, blue, red, args.smoke, args.weapon_damage_scale))
        print("DUEL_NATIVE_SMOKE_OK", args.smoke, flush=True)
        return 0
    if not re.fullmatch(r"[a-z0-9][a-z0-9-]{0,100}", args.run):
        parser.error("run ID must use lower-case letters, digits and hyphens")
    if not all(shutil.which(program) for program in ("ffmpeg", "ffprobe")):
        parser.error("ffmpeg and ffprobe are required")
    return run_tournament(args)


if __name__ == "__main__":
    raise SystemExit(main())
