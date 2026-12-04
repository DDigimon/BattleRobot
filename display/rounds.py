"""Persistent round identity; only an explicit round transaction grants energy."""

import json
import math
from pathlib import Path
import uuid


def integer(value):
    return type(value) is int and 0 <= value <= 9007199254740991


def valid_id(revision, value):
    if revision == 0:
        return value == "initial"
    try:
        return isinstance(value, str) and bool(uuid.UUID(value))
    except (ValueError, TypeError, AttributeError):
        return False


def reset_required(value):
    return value.get("physics_reset_required") is True


def validate_context(value, change, sent_at):
    """Fence inputs created before a physical-reset round, without re-dating them."""
    present = {key for key in ("round_revision", "round_id") if key in change}
    if present or reset_required(value):
        if (present != {"round_revision", "round_id"}
                or not integer(change.get("round_revision"))
                or change["round_revision"] != value["revision"]
                or change.get("round_id") != value["round_id"]):
            raise ValueError("Input belongs to another round")
    if reset_required(value) and (
        type(sent_at) not in (int, float) or not math.isfinite(sent_at)
        or sent_at < value["updated_at"]
    ):
        raise ValueError("Input predates the current round")


def current(root):
    path = Path(root) / "roster_round.json"
    if not path.exists():
        return dict(revision=0, round_id="initial", updated_at=0,
                    robot_id="", selection_revision=-1, battery_revision=-1)
    try:
        value = json.loads(path.read_text())
        if (not isinstance(value, dict) or not integer(value.get("revision"))
                or not valid_id(value["revision"], value.get("round_id"))
                or type(value.get("updated_at")) not in (int, float)
                or not math.isfinite(value["updated_at"])):
            raise ValueError("Invalid round metadata")
        previous = value.get("previous_round_ids", [])
        if (not isinstance(previous, list) or len(previous) > 256
                or any(not isinstance(identity, str) for identity in previous)):
            raise ValueError("Invalid round transaction history")
        if ("reset_version" in value or "physics_reset_required" in value) and (
            type(value.get("reset_version")) is not int or value["reset_version"] != 1
            or value.get("physics_reset_required") is not True
        ):
            raise ValueError("Invalid physical reset protocol")
        return value
    except (OSError, ValueError, TypeError) as error:
        raise ValueError("Cannot read current round: " + str(error)) from error


def acknowledgment(root, value=None, *, robot_ids):
    expected = set(robot_ids)
    if (not expected or len(expected) != len(robot_ids)
            or any(not isinstance(identity, str) for identity in expected)):
        raise ValueError("Invalid expected robot identities")
    value = current(root) if value is None else value
    try:
        ack = json.loads((Path(root) / "roster_round_ack.json").read_text())
        if (not isinstance(ack, dict) or not integer(ack.get("round_revision"))
                or ack["round_revision"] != value["revision"]
                or ack.get("round_id") != value["round_id"]
                or type(ack.get("robot_count")) is not int or ack["robot_count"] != len(expected)
                or not isinstance(ack.get("robot_ids"), list)
                or any(not isinstance(identity, str) for identity in ack["robot_ids"])
                or len(ack["robot_ids"]) != len(expected) or set(ack["robot_ids"]) != expected
                or type(ack.get("updated_at")) not in (int, float)
                or not math.isfinite(ack["updated_at"])):
            return None
        result = {key: ack[key] for key in (
            "round_revision", "round_id", "updated_at", "robot_count", "robot_ids"
        )}
        if reset_required(value):
            members = ack.get("reset_robot_ids")
            if (type(ack.get("reset_version")) is not int or ack["reset_version"] != 1
                    or ack.get("physics_reset_complete") is not True
                    or ack.get("target_reset_complete") is not True
                    or not isinstance(members, list) or len(members) != len(expected)
                    or any(not isinstance(identity, str) for identity in members)
                    or set(members) != expected or ack["updated_at"] < value["updated_at"]):
                return None
            result.update({key: ack[key] for key in (
                "reset_version", "physics_reset_complete", "reset_robot_ids", "target_reset_complete"
            )})
        return result
    except (OSError, ValueError, TypeError):
        return None


def pending(root, *, robot_ids):
    value = current(root)
    # The initial pre-feature round is a read-only migration, not a reset event.
    return value["revision"] > 0 and acknowledgment(
        root, value, robot_ids=robot_ids
    ) is None


def matches_battery(root, value):
    if not isinstance(value, dict):
        return False
    expected = current(root)
    revision = value.get("round_revision", 0)
    identity = value.get("round_id", "initial")
    return integer(revision) and revision == expected["revision"] and identity == expected["round_id"]
