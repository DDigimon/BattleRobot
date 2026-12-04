"""Match-scoped Red control and camera in the private Unity data root."""

import asyncio
from hashlib import sha256
import json
import math
import time
import uuid

from battle_video import BattleVideo, MAX_FRAME_GAP, VideoError
from unity_wars import UnityError, UnityTransportError


IDENTITY = ("match_id", "round_id", "selection_revision", "round_revision")
FRAME_FILES = {"llm_red_frame_0.jpg", "llm_red_frame_1.jpg"}


class RedPort:
    def __init__(self, blue_port, data):
        self.blue = blue_port
        self.robot_id = blue_port.opponent
        self.base_url = blue_port.base_url
        self.data = data
        self.arena = {}
        self.reset_controls()

    @property
    def config(self):
        return self.blue.config

    def sent_at(self):
        return self.blue.sent_at()

    async def actual(self):
        return await self.blue.actual()

    def reset_controls(self):
        self.control_session = str(uuid.uuid4())
        self.control_seq = 0
        self.weapon_seq = [0] * 4
        self.initial_packet = None

    def check_scope(self, packet, maximum_age=0.8):
        if (packet.get("version") != 1 or packet.get("side") != "red"
                or packet.get("robot_id") != self.robot_id
                or any(packet.get(key) != self.config[key] for key in IDENTITY)):
            raise UnityError("Red snapshot does not match the current round and publication")
        stamp = packet.get("updated_at")
        if type(stamp) not in (int, float) or not math.isfinite(stamp) or not -0.25 <= self.sent_at() - stamp <= maximum_age:
            raise UnityError("Red snapshot is outside the freshness window")
        return stamp

    async def status(self):
        try:
            packet = json.loads((self.data / "llm_red_status.json").read_bytes())
        except (OSError, ValueError) as error:
            raise UnityTransportError("Red controller is awaiting its native acknowledgement") from error
        self.check_scope(packet)
        if packet.get("external_agent") is not True:
            raise UnityError("Unity did not confirm exclusive external Red control")
        packet["telemetry_fresh"] = True
        packet["weapon_measured_rpm"] = packet.get("weapon_rpm")
        packet["arena"] = self.arena
        return packet

    def camera(self, maximum_age=0.8, require_current_revision=False):
        metadata = self.data / "llm_red_frame.json"
        try:
            raw = metadata.read_bytes()
            note = json.loads(raw)
            stamp = self.check_scope(note, maximum_age)
            if require_current_revision and note.get("revision") != self.config["revision"]:
                raise UnityTransportError("Red camera has not reached the current WARS revision")
            if (note.get("jpeg_file") not in FRAME_FILES or type(note.get("sequence")) is not int
                    or note["sequence"] < 1 or (note.get("width"), note.get("height")) != (640, 400)):
                raise UnityError("Unexpected Red camera metadata")
            with (self.data / note["jpeg_file"]).open("rb") as frame:
                body = frame.read(2 * 1024 * 1024 + 1)
            if (not body.startswith(b"\xff\xd8") or not body.endswith(b"\xff\xd9")
                    or len(body) != note.get("jpeg_bytes") or sha256(body).hexdigest() != note.get("jpeg_sha256")
                    or raw != metadata.read_bytes()):
                raise UnityTransportError("Red camera buffer advanced during the read")
            return body, stamp
        except (OSError, ValueError) as error:
            raise UnityTransportError("Red native camera is awaiting a frame") from error

    async def frame(self):
        return await asyncio.to_thread(self.camera, 0.8, True)

    async def controls(self, forward=0.0, turn=0.0):
        if self.initial_packet and not self.control_seq and self.sent_at() - self.initial_packet["sent_at"] >= 0.4:
            self.reset_controls()
        session = self.control_session
        first = self.control_seq == 0
        seq = self.control_seq + 1
        command = {key: self.config[key] for key in IDENTITY} | {
            "version": 1, "robot_id": self.robot_id, "session_id": session, "seq": seq, "sent_at": self.sent_at(),
            "forward": 0.0 if first else forward, "turn": 0.0 if first else turn,
            "weapon_seq": [0] * 4 if first else list(self.weapon_seq),
        }
        if first:
            if self.initial_packet is None:
                self.initial_packet = command
            command = self.initial_packet
        path = self.data / "llm_red_control.json"
        temp = path.with_suffix(".tmp")
        temp.write_text(json.dumps(command, allow_nan=False))
        temp.replace(path)
        if not first:
            self.control_seq = seq
        deadline = time.monotonic() + 0.075
        status = {}
        while True:
            try:
                status = await self.status()
            except UnityError:
                if time.monotonic() >= deadline:
                    break
            else:
                if status.get("session_id") == session and status.get("command_fresh"):
                    if status.get("seq", 0) >= seq:
                        if first and session == self.control_session:
                            self.control_seq = seq
                            self.weapon_seq = list(status["weapon_event_consumed"])
                            self.initial_packet = None
                        return command, status
                if time.monotonic() >= deadline:
                    break
            await asyncio.sleep(0.01)
        if not first and status.get("can_control") and status.get("session_id") != session:
            raise UnityTransportError("Red control session expired; sending a new neutral handshake")
        return command, {"command_fresh": False, "seq": status.get("seq")}


class RedBattleVideo(BattleVideo):
    async def _native_frames(self):
        last = -1.0
        deadline = time.monotonic() + MAX_FRAME_GAP
        while True:
            try:
                jpeg, stamp = await asyncio.to_thread(self.unity.camera, MAX_FRAME_GAP)
            except UnityError:
                pass
            else:
                if stamp > last:
                    deadline = time.monotonic() + MAX_FRAME_GAP
                    last = stamp
                    yield jpeg, stamp
            if time.monotonic() >= deadline:
                raise VideoError("Unity Red camera stopped advancing")
            await asyncio.sleep(0.025)
