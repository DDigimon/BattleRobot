"""Strict, shared tuning defaults and validation; independent of motion leases."""

import json
import math
from pathlib import Path

DEFAULTS_PATH = Path(__file__).resolve().parent / "tuning_defaults.json"
LEGACY_VALUE_KEYS = frozenset(
    {"drive_speed_m_s", "turn_speed_deg_s", "weapon_rpm", "weapon_cycle_speed"}
)
VALUE_KEYS = LEGACY_VALUE_KEYS | {"weapon_grip_force_n"}
LIMITS = {
    "drive_speed_m_s": {"min": 0, "max": 5, "step": 0.1, "unit": "m/s"},
    "turn_speed_deg_s": {"min": 0, "max": 360, "step": 1, "unit": "°/s"},
    "weapon_rpm": {"min": 0, "max": 600, "step": 1, "unit": "RPM"},
    "weapon_cycle_speed": {"min": 0.25, "max": 4, "step": 0.05, "unit": "×"},
    "weapon_grip_force_n": {"min": 0, "max": 5000, "step": 50, "unit": "N"},
}


def validate_values(robot, values):
    if not isinstance(values, dict) or set(values) != VALUE_KEYS:
        raise ValueError("Tuning requires exactly the five supported parameter fields")

    def finite(value, key):
        bounds = LIMITS[key]
        if (
            type(value) not in (int, float)
            or not math.isfinite(value)
            or not bounds["min"] <= value <= bounds["max"]
        ):
            raise ValueError("Invalid tuning value: " + key)
        return value

    for key in ("drive_speed_m_s", "turn_speed_deg_s"):
        finite(values[key], key)
    for key in ("weapon_rpm", "weapon_cycle_speed", "weapon_grip_force_n"):
        if not isinstance(values[key], list) or len(values[key]) != 4:
            raise ValueError(key + " must contain exactly four values")
        for slot, value in enumerate(values[key]):
            finite(value, key)
            config = robot["weapon_slots"][slot]
            mode = config["mode"] if config["installed"] else "empty"
            if key == "weapon_rpm" and mode != "toggle" and value != 0:
                raise ValueError("RPM is available only for installed rotating weapons")
            if key == "weapon_cycle_speed" and mode != "cycle" and value != 1:
                raise ValueError(
                    "Cycle speed is available only for installed cycle weapons"
                )
            if (
                key == "weapon_grip_force_n"
                and not (config.get("grip", False) and config["installed"])
                and value != 0
            ):
                raise ValueError("Grip force is available only for an installed gripping weapon")
    return dict(
        drive_speed_m_s=values["drive_speed_m_s"],
        turn_speed_deg_s=values["turn_speed_deg_s"],
        weapon_rpm=list(values["weapon_rpm"]),
        weapon_cycle_speed=list(values["weapon_cycle_speed"]),
        weapon_grip_force_n=list(values["weapon_grip_force_n"]),
    )


def grip_defaults(robot):
    return [1000 if config.get("grip", False) and config["installed"] else 0
            for config in robot["weapon_slots"]]


def defaults_for(robot):
    if robot.get("custom"):
        return validate_values(robot, robot.get("default_tuning"))
    rpm = json.loads(DEFAULTS_PATH.read_text())["weapon_rpm"][robot["id"]]
    profile = robot["motor_profile"]
    return validate_values(
        robot,
        dict(
            drive_speed_m_s=profile["maximum_linear_speed_m_s"],
            turn_speed_deg_s=profile["maximum_turn_speed_deg_s"],
            weapon_rpm=rpm,
            weapon_cycle_speed=[1, 1, 1, 1],
            weapon_grip_force_n=grip_defaults(robot),
        ),
    )


def read_tuning(root, robot):
    path = Path(root) / (robot["id"] + "_tuning.json")
    if not path.exists():
        return dict(
            robot_id=robot["id"],
            revision=0,
            updated_at=0,
            tuning_id="default",
            values=defaults_for(robot),
        )
    try:
        value = json.loads(path.read_text())
        if (
            not isinstance(value, dict)
            or value.get("robot_id") != robot["id"]
            or type(value.get("revision")) is not int
            or value["revision"] < 0
        ):
            raise ValueError("Invalid stored tuning metadata")
        values = value.get("values")
        # Read-only migration: preserve the user's saved revision and all four
        # original fields. Only an explicit later save writes the fifth field.
        if isinstance(values, dict) and set(values) == LEGACY_VALUE_KEYS:
            values = values | {"weapon_grip_force_n": grip_defaults(robot)}
        value["values"] = validate_values(robot, values)
        return value
    except (OSError, TypeError, KeyError, ValueError) as error:
        raise ValueError("Cannot read saved tuning: " + str(error)) from error
