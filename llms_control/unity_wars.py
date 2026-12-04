"""Drive one Unity WARS bout through the existing HTTP API."""

import asyncio
import json
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid


SLOTS = "QWER"


class UnityError(RuntimeError):
    pass


class UnityTransportError(UnityError):
    pass


def confirm_weapon_damage_scale(actual, expected):
    observed = actual.get("weapon_damage_scale", 1.0)
    if type(observed) not in (float, int) or observed != expected:
        raise UnityError(f"Native weapon HP scale is {observed!r}; expected {expected:g}")


class UnityWars:
    def __init__(self, base_url, robot_id, opponent):
        self.base_url = base_url.rstrip("/")
        self.robot_id = robot_id
        self.opponent = opponent
        self.config = None
        self.lease = None
        self.lease_seq = 0
        self.control_session = str(uuid.uuid4())
        self.control_seq = 0
        self.weapon_seq = [0] * 4
        self.clock_offset = 0.0

    def _request(self, path, payload, **query):
        if query:
            path += "?" + urllib.parse.urlencode(query)
        request = urllib.request.Request(
            self.base_url + path,
            data=json.dumps(payload).encode() if payload is not None else None,
            headers={"Content-Type": "application/json"} if payload is not None else {},
        )
        try:
            with urllib.request.urlopen(request, timeout=1.5) as response:
                return response.read(), response.headers
        except urllib.error.HTTPError as error:
            body = error.read(1024).decode("utf-8", errors="replace")
            try:
                body = json.loads(body).get("error", body)
            except (ValueError, AttributeError):
                pass
            raise UnityError(f"{path}: HTTP {error.code}: {body}") from error
        except OSError as error:
            raise UnityTransportError(f"{path}: {error}") from error

    async def request(self, path, payload=None, **query):
        body, _ = await asyncio.to_thread(self._request, path, payload, **query)
        try:
            return json.loads(body)
        except ValueError as error:
            raise UnityError(f"{path}: expected a JSON response") from error

    async def selected(self, path):
        return await self.request(path, robot=self.robot_id)

    def sent_at(self):
        return time.time() + self.clock_offset

    def context(self):
        return {
            "robot_id": self.robot_id,
            "selection_revision": self.config["selection_revision"],
            "round_revision": self.config["round_revision"],
            "round_id": self.config["round_id"],
            "sent_at": self.sent_at(),
        }

    async def wait(self, operation, predicate, description, timeout=45):
        deadline = time.monotonic() + timeout
        last_error = None
        while time.monotonic() < deadline:
            try:
                value = await operation()
            except UnityError as error:
                value = None
                last_error = error
            else:
                last_error = None
            if value is not None and predicate(value):
                return value
            await asyncio.sleep(0.12)
        detail = f" ({last_error})" if last_error else ""
        raise UnityError(f"Timed out waiting for {description}{detail}")

    async def prepare(self, timeout=60):
        def entry_is_ready(value):
            return any(robot["id"] == self.robot_id and not robot.get("deleted") for robot in value["robots"])

        def clock(value):
            self.clock_offset = value["server_time"] - time.time()

        roster = await self.wait(lambda: self.request("/api/robots", lang="en"), entry_is_ready,
                                 f"registered {self.robot_id}", timeout)
        clock(roster)
        robots = {value["id"]: value for value in roster["robots"]}
        if self.opponent not in robots:
            raise UnityError(f"Missing registered opponent {self.opponent}")
        selection = roster["selection"]
        if selection["robot_id"] != self.robot_id:
            selection = await self.request("/api/select", {
                "robot_id": self.robot_id,
                "expected_revision": selection["revision"],
                "selection_id": str(uuid.uuid4()),
                "sent_at": self.sent_at(),
            })

        async def round_ready():
            return await self.selected("/api/round")

        def acknowledged(value):
            return (value["selection_revision"] == selection["revision"]
                    and value.get("applied") and not value.get("error"))

        round_state = await self.wait(round_ready, acknowledged, "Unity round acknowledgement", timeout)
        profile = await self.selected("/api/battery")
        fresh_id = str(uuid.uuid4())
        await self.request("/api/round", {
            "robot_id": self.robot_id,
            "selection_revision": selection["revision"],
            "expected_round_revision": round_state["round_revision"],
            "expected_battery_revision": profile["battery_revision"],
            "round_id": fresh_id,
            "sent_at": self.sent_at(),
        })
        await self.wait(round_ready, lambda value: value["round_id"] == fresh_id and acknowledged(value),
                        "fresh bout acknowledgement", timeout)
        wars = await self.selected("/api/wars")
        clock(wars)
        self.config = wars["config"]
        await self.intent("configure", red_robot_id=self.opponent, algorithm="hfsm")
        tuning, battery = await asyncio.gather(self.selected("/api/tuning"), self.selected("/api/battery"))

        await self.presence("connect")

        async def readiness():
            await self.presence("heartbeat")
            await asyncio.sleep(0.1)
            return await self.actual()

        def is_ready(value):
            if value["error"]:
                raise UnityError(value["error"])
            if value["phase"] != "ready":
                return False
            blue = value["participants"]["blue"]
            return (blue["tuning_revision"] == tuning["tuning_revision"]
                    and blue["tuning_id"] == tuning["tuning_id"]
                    and blue["applied_tuning"] == tuning["requested"]
                    and blue["battery"]["config_revision"] == battery["battery_revision"]
                    and blue["battery"]["battery_id"] == battery["battery_id"]
                    and all(not row["tuning_error"] and not row["battery"]["error"]
                            and row["battery"]["can_start"] and not row["battery"]["depleted"]
                            for row in value["participants"].values()))

        ready = await self.wait(readiness, is_ready, "Unity WARS ready with confirmed parameters", timeout)
        if ready.get("active_limit_seconds") != 180:
            raise UnityError("Unity Player does not expose the 180-second rules clock. Build the updated Player.")
        return robots[self.robot_id], robots[self.opponent], ready, {
            "expected_tuning_revision": tuning["tuning_revision"],
            "expected_tuning_id": tuning["tuning_id"],
            "expected_battery_revision": battery["battery_revision"],
            "expected_battery_id": battery["battery_id"],
        }

    async def intent(self, action, **fields):
        response = await self.request("/api/wars", {
            **self.context(),
            "action": action,
            "expected_revision": self.config["revision"],
            "request_id": str(uuid.uuid4()),
            **fields,
        })
        self.config = response["config"]

    async def presence(self, action):
        fields = self.context() | {"action": action, "match_id": self.config["match_id"]}
        if action == "connect":
            self.lease_seq = 1
            fields.update(session_id=str(uuid.uuid4()), seq=1)
        else:
            self.lease_seq += 1
            fields.update(session_id=self.lease["session_id"], seq=self.lease_seq,
                          expected_connection_revision=self.lease["revision"])
        response = await self.request("/api/wars", fields)
        self.lease = response["connection"]

    def reset_controls(self):
        self.control_session = str(uuid.uuid4())
        self.control_seq = 0
        self.weapon_seq = [0] * 4

    async def controls(self, forward=0.0, turn=0.0):
        self.control_seq += 1
        packet = self.context() | {
            "session_id": self.control_session, "seq": self.control_seq,
            "forward": forward, "turn": turn, "weapon_seq": list(self.weapon_seq),
            "stop": False, "battle_id": self.config["match_id"],
            "battle_connection_id": self.lease["session_id"],
        }
        receipt = await self.request("/api/control", packet)
        if packet["seq"] == 1 and packet["session_id"] == self.control_session:
            self.weapon_seq = list(receipt["weapon_seq"])
        return packet, receipt

    async def actual(self):
        actual = (await self.selected("/api/wars")).get("actual")
        if actual and all(actual[k] == self.config[k] for k in ("match_id", "round_id", "revision")):
            return actual
        return None

    async def status(self):
        return (await self.selected("/api/status"))["streams"][self.robot_id]

    async def frame(self):
        body, headers = await asyncio.to_thread(
            self._request, f"/frame/{self.robot_id}", None,
            selection_revision=self.config["selection_revision"],
        )
        if (headers.get("X-Robot-ID") != self.robot_id
                or headers.get("X-Selection-Revision") != str(self.config["selection_revision"])
                or not body.startswith(b"\xff\xd8")):
            raise UnityError("JPEG does not match the active selection")
        return body, float(headers["X-Frame-Updated-At"])
