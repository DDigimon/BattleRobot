"""Side-specific tactics and decisions using the existing model transports."""

import asyncio
import importlib.util
import os
import time

import providers as shared
from run_match import Bout


# Use a private transport module for the duel tactics prompt.
spec = importlib.util.spec_from_file_location("_duel_providers", shared.__file__)
transport = importlib.util.module_from_spec(spec)
spec.loader.exec_module(transport)
transport.ProviderError = shared.ProviderError
transport._TACTIC_PROMPT = shared._TACTIC_PROMPT.replace("the blue robot", "your assigned robot") + """
The controlled_side field identifies your physical team, and opposing_side identifies the other agent.
Use your own robot's design and the rival's public robot information to plan a head-to-head bout."""


def reasoner(entry, args):
    if entry["provider"] == "codex":
        return transport.CodexReasoningProvider(entry["model"], args.codex, timeout=args.reasoning_timeout)
    if entry["provider"] == "gemini":
        return transport.GeminiCliReasoningProvider(entry["model"], args.gemini, timeout=args.reasoning_timeout)
    return transport.ResponsesReasoningProvider(args.proxy_url, entry["model"],
                                                api_key=os.environ.get("COPILOT_PROXY_API_KEY"),
                                                timeout=args.reasoning_timeout)


class SideController(Bout):
    def __init__(self, side, unity, entry, rival, out, args):
        luna = shared.LunaProvider(args.proxy_url, args.luna_model,
                                   api_key=os.environ.get("COPILOT_PROXY_API_KEY"), timeout=args.luna_timeout)
        super().__init__(unity, reasoner(entry, args), luna, entry, rival["id"], out, args, side=side)
        self.opponent_public = rival

    def log(self, name, **record):
        super().log(name, controlled_side=self.side, **record)

    async def revise_tactics(self, trigger):
        rows = list(self.recent)
        context = {
            "controlled_side": self.side, "opposing_side": self.opposing_side,
            "own_design": self.entry, "opponent_robot": self.opponent_public, "opponent_control": "agent + Luna",
            "current_tactics": self.tactic, "trigger": trigger, "recent_observations": rows[::5],
            "current_observation": rows[-1] if rows else None,
            "active_limit_seconds": self.latest["active_limit_seconds"],
            "weapon_damage_scale": self.latest.get("weapon_damage_scale", 1.0),
        }
        self.log("tactics", event="requested", context=context)
        new = await self.reasoner.update_tactics(context)
        self.tactic = dict(new, tactic_version=self.tactic["tactic_version"] + 1 if self.tactic else 1)
        self.log("tactics", event="accepted", tactics=self.tactic)

    async def evolve_tactics(self):
        previous = None
        next_due = time.monotonic() + self.args.tactic_period
        while True:
            await asyncio.sleep(0.5)
            if not self.recent or self.recent[-1]["phase"] != "running":
                continue
            self_view = self.recent[-1]["participants"][self.side]
            fraction = self_view["hp"] / max(self_view["max_hp"], 1)
            lost = previous is not None and previous - fraction >= 0.15
            if not lost and time.monotonic() < next_due:
                if previous is None:
                    previous = fraction
                continue
            try:
                await self.revise_tactics("lost 15% of maximum HP" if lost else "periodic review")
            except shared.ProviderError as error:
                self.log("tactics", event="provider_error", error=str(error))
            previous = fraction
            next_due = time.monotonic() + self.args.tactic_period

