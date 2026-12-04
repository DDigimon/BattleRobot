"""Read-only validation of native target health; never calculates or writes HP."""

import json
import math
from pathlib import Path


DEFAULTS_PATH = Path(__file__).resolve().parent / "damage_defaults.json"
_DEFAULTS = json.loads(DEFAULTS_PATH.read_text())
_WEAPONS = {(row["robot_id"], row["slot"]): row for row in _DEFAULTS["weapons"]}
HEALTH_KEYS = frozenset({
    "model", "version", "simulated", "round_revision", "round_id", "hp", "max_hp",
    "percent", "destroyed", "error", "hit_seq", "updated_at", "last_hit",
})
HIT_KEYS = frozenset({
    "hit_seq", "source_robot_id", "weapon_slot", "weapon_kind", "damage_hp", "updated_at",
    "contact_energy_j", "contact_force_n", "relative_tip_speed_m_s", "actual_rpm",
})
HIT_NUMBERS = ("damage_hp", "updated_at", "contact_energy_j", "contact_force_n",
               "relative_tip_speed_m_s", "actual_rpm")


def defaults_document():
    return _DEFAULTS


def finite(value):
    return type(value) in (int, float) and math.isfinite(value)


def integer(value):
    return type(value) is int and 0 <= value <= 9007199254740991


def validate_snapshot(value, current_round, robot_ids, now, *, robot_configs=None, target_robot_id=None):
    """A bad health packet is absent, not a full-health fallback or control lock."""
    if (not isinstance(value, dict) or set(value) != HEALTH_KEYS
            or value["model"] != _DEFAULTS["model"]
            or type(value["version"]) is not int or value["version"] != 1
            or value["simulated"] is not True
            or not integer(value["round_revision"])
            or value["round_revision"] != current_round["revision"]
            or value["round_id"] != current_round["round_id"]
            or not integer(value["hit_seq"])
            or type(value["destroyed"]) is not bool or not isinstance(value["error"], str)
            or any(not finite(value[key]) for key in ("hp", "max_hp", "percent", "updated_at"))):
        return None
    maximum = _DEFAULTS["max_hp"]
    if target_robot_id is not None:
        if (not isinstance(target_robot_id, str) or not isinstance(robot_configs, dict)
                or target_robot_id not in robot_ids or not isinstance(robot_configs.get(target_robot_id), dict)):
            return None
        maximum = robot_configs[target_robot_id].get("max_hp", maximum)
        if not finite(maximum) or not 600 <= maximum <= 25000:
            return None
    if (value["max_hp"] != maximum or not 0 <= value["hp"] <= maximum
            or not 0 <= value["percent"] <= 100
            or abs(value["percent"] - 100 * value["hp"] / maximum) > .001
            or value["destroyed"] != (value["hp"] == 0)
            or not -.25 <= now - value["updated_at"] < 2):
        return None
    hit = value["last_hit"]
    if (not isinstance(hit, dict) or set(hit) != HIT_KEYS or not integer(hit["hit_seq"])
            or hit["hit_seq"] != value["hit_seq"]
            or any(not finite(hit[key]) for key in HIT_NUMBERS)):
        return None
    if value["hit_seq"] == 0:
        if (hit["source_robot_id"] != "" or type(hit["weapon_slot"]) is not int
                or hit["weapon_slot"] != -1 or hit["weapon_kind"] != "none"
                or any(hit[key] != 0 for key in HIT_NUMBERS)):
            return None
    else:
        if (not isinstance(hit["source_robot_id"], str) or hit["source_robot_id"] not in robot_ids
                or type(hit["weapon_slot"]) is not int or not 0 <= hit["weapon_slot"] < 4
                or any(hit[key] < 0 for key in HIT_NUMBERS)
                or not 0 < hit["damage_hp"] <= maximum
                or hit["updated_at"] <= 0 or hit["updated_at"] > value["updated_at"] + .25
                or hit["updated_at"] < current_round["updated_at"] - .25):
            return None
        weapon = _WEAPONS.get((hit["source_robot_id"], hit["weapon_slot"]))
        if weapon is None and robot_configs:
            config = robot_configs.get(hit["source_robot_id"], {})
            slots = config.get("weapon_slots", [])
            if len(slots) == 4:
                slot = slots[hit["weapon_slot"]]
                if slot.get("installed") is True:
                    weapon = {"kind": slot.get("damage_kind")}
        if not weapon or weapon["kind"] == "none" or hit["weapon_kind"] != weapon["kind"]:
            return None
        if hit["weapon_kind"] == "grip":
            if hit["contact_force_n"] <= 0:
                return None
        elif hit["contact_energy_j"] <= 0 or hit["relative_tip_speed_m_s"] <= 0:
            return None
    return dict(value, last_hit=dict(hit))
