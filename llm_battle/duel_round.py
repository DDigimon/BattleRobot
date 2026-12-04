"""One native round with a separate agent, camera and input owner on each side."""

import asyncio
import json
import time
import uuid

from agents import SideController
from battle_video import BattleVideo
from duel_wars import ACTIVE_LIMIT, DuelWars
from red_port import RedBattleVideo, RedPort
from run_match import PRESENCE_PERIOD, SAMPLE_PERIOD, SLOTS, game_view, native_fault, result_for, write_json
from steering import STEERING_VERSION, calibrated_axes, heading_delta, relative_target
from unity_wars import UnityError, UnityTransportError, confirm_weapon_damage_scale


class DuelRound:
    def __init__(self, base, data, blue, red, directory, media, args):
        self.entries = {"blue": blue, "red": red}
        self.args, self.directory, self.media = args, directory, media
        self.blue = DuelWars(base, blue["robot_id"], red["robot_id"])
        self.red = RedPort(self.blue, data)
        self.sides = {}
        self.latest = None

    def record(self, actual):
        self.latest = actual
        row = dict(match_id=actual["match_id"], round_id=actual["round_id"], phase=actual["phase"],
                   observed_at=actual["updated_at"], active_seconds=actual["active_seconds"],
                   participants=game_view(actual))
        for side in self.sides.values():
            side.latest = actual
            side.recent.append(row)
        with (self.directory / "trajectory.jsonl").open("a") as trace:
            trace.write(json.dumps(row, allow_nan=False) + "\n")

    async def heartbeat(self):
        failed = None
        while True:
            try:
                await self.blue.presence("connect" if failed is not None else "heartbeat")
            except UnityTransportError:
                if failed is None:
                    failed = time.monotonic()
                    for side in self.sides.values():
                        side.lease_ready = False
                        side.reset_control_session()
                if time.monotonic() - failed >= 8:
                    raise
            else:
                failed = None
                for side in self.sides.values():
                    side.lease_ready = True
            await asyncio.sleep(PRESENCE_PERIOD)

    async def sample(self):
        while True:
            try:
                actual = await self.blue.actual()
                if actual and actual["updated_at"] > self.latest["updated_at"]:
                    self.record(actual)
                    fault = native_fault(actual)
                    if fault and not actual["terminal"]:
                        raise UnityError(fault)
            except UnityTransportError:
                pass
            await asyncio.sleep(SAMPLE_PERIOD)

    async def run(self):
        tasks, recorders = [], {}
        fault = ""

        def start(coroutine):
            task = asyncio.create_task(coroutine)
            tasks.append(task)
            return task

        def check_tasks():
            for task in tasks:
                if task.done():
                    task.result()

        try:
            blue, red, ready, settings = await self.blue.prepare()
            confirm_weapon_damage_scale(ready, self.args.weapon_damage_scale)
            if not ready.get("external_agent") or not ready["participants"]["red"].get("external_agent"):
                raise UnityError("The Player did not confirm external Red control")
            await self.blue.wait(self.red.status, lambda note: note["ready"], "native Red participant ready")
            self.red.arena = (await self.blue.status()).get("arena") or {}
            for color, port, observed in (("blue", self.blue, red), ("red", self.red, blue)):
                self.sides[color] = SideController(color, port, self.entries[color], observed,
                                                   self.directory / color, self.args)
            self.record(ready)
            write_json(self.directory / "manifest.json", {
                "match_id": ready["match_id"], "round_id": ready["round_id"],
                "entrants": self.entries, "luna_model": self.args.luna_model,
                "control": {"blue": "agent + Luna", "red": "agent + Luna"},
                "robots": {"blue": blue, "red": red}, "camera_sides": ["blue", "red"],
                "active_limit_seconds": ready["active_limit_seconds"], "steering_calibration": STEERING_VERSION,
                "weapon_damage_scale": self.args.weapon_damage_scale,
            })
            start(self.heartbeat())
            await asyncio.gather(*(start(side.revise_tactics("pre-bout planning")) for side in self.sides.values()))
            check_tasks()
            recorders = {
                "blue": BattleVideo(self.blue, self.media / "blue.mp4", self.directory / "blue" / "video.log"),
                "red": RedBattleVideo(self.red, self.media / "red.mp4", self.directory / "red" / "video.log"),
            }
            await asyncio.gather(*(start(recorder.start()) for recorder in recorders.values()))
            began = self.blue.sent_at()
            for side in self.sides.values():
                side.started_at = began
            await self.blue.intent("start", match_id=ready["match_id"], start_id=str(uuid.uuid4()), **settings)
            start(self.sample())
            for side in self.sides.values():
                start(side.pump_control())
            deadline = time.monotonic() + self.args.wall_timeout
            neutral_deadline = time.monotonic() + 12
            while not self.latest["terminal"] and not all(side.control_ready for side in self.sides.values()):
                check_tasks()
                if time.monotonic() > neutral_deadline:
                    raise UnityError("Unity did not acknowledge both neutral control sessions")
                await asyncio.sleep(0.05)
            if not self.latest["terminal"]:
                for color, robot in (("blue", blue), ("red", red)):
                    side = self.sides[color]
                    slots = {SLOTS[i]: slot for i, slot in enumerate(robot["weapon_slots"]) if slot["installed"]}
                    start(side.decide(slots))
                    start(side.evolve_tactics())
            while not self.latest["terminal"]:
                check_tasks()
                if time.monotonic() > deadline or self.blue.sent_at() - max(began, self.latest["updated_at"]) > 5:
                    raise UnityError("Unity duel telemetry or wall-clock watchdog expired")
                await asyncio.sleep(0.05)
            fault = native_fault(self.latest)
        except (OSError, ValueError, RuntimeError, KeyError) as error:
            fault = str(error)
        finally:
            for task in tasks:
                if not task.done():
                    task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)
            if self.blue.lease:
                try:
                    now = await self.blue.actual()
                    if now and now["terminal"] and (not self.latest or not self.latest["terminal"]):
                        self.record(now)
                        fault = native_fault(now)
                except UnityError:
                    pass

            if (self.latest and self.latest["end_reason"] == "time_limit"
                    and self.latest["active_seconds"] != ACTIVE_LIMIT):
                fault = "Native expiry did not reach the configured duel clock"
            result = result_for(self.entries["blue"], self.entries["red"]["robot_id"], self.latest, fault)
            result.update(red_model=self.entries["red"]["model"], red_robot_id=self.entries["red"]["robot_id"],
                          controllers={color: {"decision_requests": side.decision_count,
                                               "accepted_actions": len(side.applied_actions)}
                                       for color, side in self.sides.items()}, videos={})
            if result["status"] == "finished" and recorders:
                reports = await asyncio.gather(*(recorder.finish(self.latest["updated_at"])
                                                  for recorder in recorders.values()), return_exceptions=True)
                result["video_errors"] = {}
                for color, report in zip(recorders, reports):
                    if isinstance(report, BaseException):
                        result["video_errors"][color] = str(report)
                    else:
                        result["videos"][color] = report
            else:
                await asyncio.gather(*(recorder.abort() for recorder in recorders.values()), return_exceptions=True)
            if self.blue.lease:
                try:
                    await self.blue.presence("pause")
                except UnityError:
                    pass
            write_json(self.directory / "result.json", result)
        return result


async def smoke(base, data, blue_id, red_id, directory, weapon_damage_scale=1.0):
    """Exercise both native input owners and store the two unmodified viewing frames."""
    blue = DuelWars(base, blue_id, red_id)
    red = RedPort(blue, data)
    _, _, ready, settings = await blue.prepare()
    confirm_weapon_damage_scale(ready, weapon_damage_scale)
    assert ready["external_agent"] and ready["participants"]["red"]["external_agent"]
    assert not ready["participants"]["red"]["ai"]["running"]
    await blue.wait(red.status, lambda note: note["ready"], "Red controller")
    first, second = await asyncio.gather(
        blue.wait(blue.frame, lambda value: bool(value[0]), "Blue camera"),
        blue.wait(red.frame, lambda value: bool(value[0]), "Red camera"),
    )
    assert first[0] != second[0]
    (directory / "blue.jpg").write_bytes(first[0])
    (directory / "red.jpg").write_bytes(second[0])
    await blue.intent("start", match_id=ready["match_id"], start_id=str(uuid.uuid4()), **settings)
    acknowledged = {"blue": False, "red": False}
    for cycle in range(15):
        await blue.presence("heartbeat")
        # Both use the same forward direction in their local coordinates.
        power = 0.35 if cycle >= 3 else 0.0
        for color, (_, reply) in zip(("blue", "red"), await asyncio.gather(blue.controls(power, 0), red.controls(power, 0))):
            if power and reply.get("command_fresh"):
                acknowledged[color] = True
        await asyncio.sleep(0.09)
    current = await blue.actual()
    assert current and current["phase"] == "running" and all(acknowledged.values())
    assert not current["participants"]["red"]["ai"]["running"]
    positions = {}
    for side in ("blue", "red"):
        before, after = (value["participants"][side]["position"] for value in (ready, current))
        assert abs(after["x"] - before["x"]) + abs(after["z"] - before["z"]) > 0.05
        positions[side] = {"before": before, "after": after}

    for _ in range(8):
        await blue.presence("heartbeat")
        await asyncio.gather(blue.controls(0.0, 0.8), red.controls(0.0, -0.8))
        await asyncio.sleep(0.09)
    turned = await blue.actual()
    assert turned and turned["phase"] == "running"
    commanded_yaw = {}
    for side, direction in (("blue", 1), ("red", -1)):
        old = current["participants"][side]["heading_deg"]
        new = turned["participants"][side]["heading_deg"]
        commanded_yaw[side] = heading_delta(new, old)
        assert commanded_yaw[side] * direction > 8, commanded_yaw

    face = {"action": "face_target", "forward": 0.0, "turn": 0.0}
    turned_error = {side: relative_target(turned["participants"], side)["bearing_error_deg"]
                    for side in ("blue", "red")}
    now = turned
    for _ in range(22):
        await blue.presence("heartbeat")
        now = await blue.actual() or now
        assert now["phase"] == "running"
        await asyncio.gather(*(port.controls(*calibrated_axes(face, relative_target(now["participants"], side)))
                               for side, port in (("blue", blue), ("red", red))))
        await asyncio.sleep(0.09)
    now = await blue.actual()
    assert now and now["phase"] == "running"
    corrected_error = {side: relative_target(now["participants"], side)["bearing_error_deg"]
                       for side in ("blue", "red")}
    assert all(abs(corrected_error[s]) < 0.5 * abs(turned_error[s]) for s in corrected_error), corrected_error
    await blue.presence("pause")
    write_json(directory / "smoke.json", {"match_id": current["match_id"], "round_id": current["round_id"],
                                          "active_limit_seconds": current["active_limit_seconds"],
                                          "weapon_damage_scale": current.get("weapon_damage_scale", 1.0),
                                          "acknowledged_motion": acknowledged, "positions": positions,
                                          "steering_calibration": STEERING_VERSION, "commanded_yaw_deg": commanded_yaw,
                                          "bearing_before_calibration_deg": turned_error,
                                          "bearing_after_calibration_deg": corrected_error})
