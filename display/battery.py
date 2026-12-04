"""Battery configuration policy; Unity alone owns stored charge and power."""

import importlib.util
import json
import math
from pathlib import Path

DEFAULTS_PATH = Path(__file__).resolve().parent / "battery_defaults.json"
VALUE_KEYS = frozenset({"voltage_v", "capacity_ah", "mass_kg"})
_DEFAULTS = json.loads(DEFAULTS_PATH.read_text())
_custom_spec = importlib.util.spec_from_file_location("battery_custom_robots", DEFAULTS_PATH.parent / "publications.py")
_custom = importlib.util.module_from_spec(_custom_spec)
_custom_spec.loader.exec_module(_custom)


def defaults_document():
    # This versioned policy is deployed together with the embedded Unity copy.
    return _DEFAULTS


def finite(value):
    return type(value) in (int, float) and math.isfinite(value)


def validate_values(values):
    if not isinstance(values, dict) or set(values) != VALUE_KEYS:
        raise ValueError("Battery requires voltage_v, capacity_ah and mass_kg")
    limits = defaults_document()["limits"]
    for key in VALUE_KEYS:
        if not finite(values[key]) or not limits[key]["min"] <= values[key] <= limits[key]["max"]:
            raise ValueError("Invalid battery " + key)
    return {key: values[key] for key in ("voltage_v", "capacity_ah", "mass_kg")}


def read_profile(root, robot_id):
    document = defaults_document()
    custom = None
    if robot_id not in document["robots"]:
        custom = _custom.ready_document(root, robot_id)
    path = Path(root) / (robot_id + "_battery.json")
    if not path.exists():
        value = dict(robot_id=robot_id, revision=0, battery_id="default", updated_at=0,
                     values=validate_values(custom["default_battery"] if custom else document["defaults"]))
        if custom:
            value["mass_reference"] = custom["runtime_entry"]["mass"]
            value["default_values"] = validate_values(custom["default_battery"])
        return value
    try:
        value = json.loads(path.read_text())
        if (not isinstance(value, dict) or value.get("robot_id") != robot_id
                or type(value.get("revision")) is not int
                or not 1 <= value["revision"] <= 9007199254740991
                or not isinstance(value.get("battery_id"), str)
                or not value["battery_id"] or not finite(value.get("updated_at"))):
            raise ValueError("Invalid battery configuration metadata")
        value["values"] = validate_values(value.get("values"))
        if custom:
            value["mass_reference"] = custom["runtime_entry"]["mass"]
            value["default_values"] = validate_values(custom["default_battery"])
        return value
    except (OSError, ValueError, TypeError, KeyError) as error:
        raise ValueError("Cannot read battery configuration: " + str(error)) from error


def validate_snapshot(value, profile):
    """Accept a matching native estimate, never substitute a full-charge guess."""
    if not isinstance(value, dict):
        return None
    values = profile["values"]
    reference = profile.get("mass_reference") or defaults_document()["robots"][profile["robot_id"]]
    if (value.get("model") != "estimated_electrical_v1"
            or value.get("simulated") is not True
            or type(value.get("config_revision")) is not int
            or value["config_revision"] != profile["revision"]
            or value.get("battery_id") != profile["battery_id"]):
        return None
    numeric = ("voltage_v", "capacity_ah", "battery_mass_kg", "total_mass_kg",
               "capacity_wh", "remaining_wh", "percent", "power_w", "idle_power_w",
               "drive_power_w", "startup_energy_wh", "estimated_seconds_remaining")
    if any(not finite(value.get(key)) for key in numeric):
        return None
    if any(type(value.get(key)) is not bool for key in ("powered", "can_start", "depleted")):
        return None
    if not isinstance(value.get("error"), str):
        return None
    powers = value.get("weapon_power_w")
    if not isinstance(powers, list) or len(powers) != 4 or any(not finite(p) or p < 0 for p in powers):
        return None
    expected = dict(voltage_v=values["voltage_v"], capacity_ah=values["capacity_ah"],
                    battery_mass_kg=values["mass_kg"],
                    total_mass_kg=reference["reference_total_mass_kg"]
                    - reference["reference_battery_mass_kg"] + values["mass_kg"],
                    capacity_wh=values["voltage_v"] * values["capacity_ah"],
                    startup_energy_wh=defaults_document()["startup_energy_wh"])
    if any(abs(value[key] - expected_value) > .005 for key, expected_value in expected.items()):
        return None
    if (not 0 <= value["remaining_wh"] <= value["capacity_wh"] + .0001
            or not 0 <= value["percent"] <= 100.0001
            or any(value[key] < 0 for key in ("power_w", "idle_power_w", "drive_power_w"))
            or value["estimated_seconds_remaining"] < -1):
        return None
    return value


def checkpoint_applied(root, profile):
    """A native atomic checkpoint acknowledges configuration before takeover."""
    try:
        state = json.loads((Path(root) / (profile["robot_id"] + "_battery_state.json")).read_text())
        return bool(isinstance(state, dict) and state.get("robot_id") == profile["robot_id"]
                    and type(state.get("config_revision")) is int
                    and state["config_revision"] == profile["revision"]
                    and state.get("battery_id") == profile["battery_id"]
                    and finite(state.get("remaining_wh")) and state["remaining_wh"] >= 0
                    and state.get("error", "") == "")
    except (OSError, ValueError, TypeError):
        return False
