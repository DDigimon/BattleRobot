"""Readiness checks for the isolated 360-second WARS Player."""

import asyncio
import time
import uuid

from unity_wars import UnityError, UnityWars


ACTIVE_LIMIT = 360


class DuelWars(UnityWars):
    async def prepare(self, timeout=60):
        roster = await self.wait(
            lambda: self.request("/api/robots", lang="en"),
            lambda packet: any(r["id"] == self.robot_id and not r.get("deleted") for r in packet["robots"]),
            f"registered {self.robot_id}", timeout,
        )
        self.clock_offset = roster["server_time"] - time.time()
        robots = {r["id"]: r for r in roster["robots"] if not r.get("deleted")}
        if self.opponent not in robots:
            raise UnityError(f"Missing registered Red participant {self.opponent}")
        selection = roster["selection"]
        if selection["robot_id"] != self.robot_id:
            selection = await self.request("/api/select", {
                "robot_id": self.robot_id, "expected_revision": selection["revision"],
                "selection_id": str(uuid.uuid4()), "sent_at": self.sent_at(),
            })

        def ack(packet):
            return packet["selection_revision"] == selection["revision"] and packet.get("applied") and not packet.get("error")

        async def round_status():
            return await self.selected("/api/round")

        old = await self.wait(round_status, ack, "native selection acknowledgement", timeout)
        battery = await self.selected("/api/battery")
        round_id = str(uuid.uuid4())
        await self.request("/api/round", {
            "robot_id": self.robot_id, "selection_revision": selection["revision"],
            "expected_round_revision": old["round_revision"], "expected_battery_revision": battery["battery_revision"],
            "round_id": round_id, "sent_at": self.sent_at(),
        })
        await self.wait(round_status, lambda packet: packet["round_id"] == round_id and ack(packet),
                        "fresh two-player round acknowledgement", timeout)
        wars = await self.selected("/api/wars")
        self.clock_offset = wars["server_time"] - time.time()
        self.config = wars["config"]
        # The transport accepts this algorithm tag. The isolated Player
        # disables its AI writer and explicitly acknowledges external Red.
        await self.intent("configure", red_robot_id=self.opponent, algorithm="hfsm")
        tuning, battery = await asyncio.gather(self.selected("/api/tuning"), self.selected("/api/battery"))
        await self.presence("connect")

        async def readiness():
            await self.presence("heartbeat")
            await asyncio.sleep(0.1)
            return await self.actual()

        def confirmed(value):
            if value["error"]:
                raise UnityError(value["error"])
            if value["phase"] != "ready":
                return False
            sides = value["participants"]
            b = sides["blue"]
            return (b["tuning_revision"] == tuning["tuning_revision"]
                    and b["tuning_id"] == tuning["tuning_id"] and b["applied_tuning"] == tuning["requested"]
                    and b["battery"]["config_revision"] == battery["battery_revision"]
                    and b["battery"]["battery_id"] == battery["battery_id"]
                    and all(not x["tuning_error"] and not x["battery"]["error"]
                            and x["battery"]["can_start"] and not x["battery"]["depleted"] for x in sides.values()))

        ready = await self.wait(readiness, confirmed, "Unity duel ready with confirmed parameters", timeout)
        if ready.get("active_limit_seconds") != ACTIVE_LIMIT or not ready.get("external_agent"):
            raise UnityError(f"Native Player did not confirm the external Red and {ACTIVE_LIMIT}-second duel rules")
        return robots[self.robot_id], robots[self.opponent], ready, {
            "expected_tuning_revision": tuning["tuning_revision"], "expected_tuning_id": tuning["tuning_id"],
            "expected_battery_revision": battery["battery_revision"], "expected_battery_id": battery["battery_id"],
        }
