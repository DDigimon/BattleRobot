"""Planar steering geometry for Unity Robot Wars telemetry."""

import math


FACE_DEADBAND_DEG = 5.0
FULL_TURN_ERROR_DEG = 45.0
APPROACH_STOP_ERROR_DEG = 60.0
STEERING_VERSION = "signed-bearing-v1"
TARGET_ACTIONS = frozenset(("face_target", "approach"))


def heading_delta(new: float, old: float) -> float:
    """Return the shortest signed turn from old to new in [-180, 180)."""
    return (new - old + 180.0) % 360.0 - 180.0


def relative_target(participants: dict, side: str) -> dict:
    """Locate the opponent in Unity's X/Z plane using 0° = -X and 90° = +Z."""
    own = participants[side]
    opponent = participants[{"blue": "red", "red": "blue"}[side]]
    dx = opponent["position"]["x"] - own["position"]["x"]
    dz = opponent["position"]["z"] - own["position"]["z"]
    distance = math.hypot(dx, dz)
    heading = own["heading_deg"]
    target_heading = math.degrees(math.atan2(dz, -dx)) % 360.0 if distance else heading % 360.0
    return {
        "distance_m": distance,
        "target_heading_deg": target_heading,
        "bearing_error_deg": heading_delta(target_heading, heading),
    }


def face_turn(bearing_error_deg: float) -> float:
    """Map signed target bearing to normalized yaw, positive to the right."""
    if abs(bearing_error_deg) <= FACE_DEADBAND_DEG:
        return 0.0
    return max(-1.0, min(1.0, bearing_error_deg / FULL_TURN_ERROR_DEG))


def calibrated_axes(action: dict, target: dict) -> tuple[float, float]:
    """Keep explicit maneuvers local; aim target actions from the live bearing."""
    kind = action["action"]
    if kind not in TARGET_ACTIONS:
        return action["forward"], action["turn"]
    error = target["bearing_error_deg"]
    turn = face_turn(error)
    if kind == "face_target":
        return 0.0, turn
    span = APPROACH_STOP_ERROR_DEG - FACE_DEADBAND_DEG
    scale = max(0.0, min(1.0, (APPROACH_STOP_ERROR_DEG - abs(error)) / span))
    return max(0.0, action["forward"]) * scale, turn
