"""A temporary, fenced debug-target lease; independent of saved robot tuning."""

import json
import math
import os
from pathlib import Path
import tempfile
import uuid

TTL = 2.0
SOURCE_WINDOW = 3.0


def read_json(path):
    try:
        value = json.loads(Path(path).read_text())
        return value if isinstance(value, dict) else {}
    except (OSError, ValueError):
        return {}


def write_json(path, value):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile("w", dir=path.parent, delete=False) as stream:
        json.dump(value, stream, allow_nan=False)
        name = stream.name
    os.replace(name, path)


def read_scene(root):
    return dict(
        robot_id="",
        selection_revision=-1,
        revision=0,
        scene_id="",
        seq=0,
        enabled=False,
        target_reset_seq=0,
        target_reset_updated_at=0,
        updated_at=0,
        sent_at=0,
        valid_until=0,
        closed=True,
        round_revision=0,
        round_id="initial",
    ) | read_json(Path(root) / "roster_debug_scene.json")


def retired_ids(root):
    return read_json(Path(root) / "roster_retired_scene_ids.json").get("ids", [])


def retire(root, scene_id):
    if scene_id and scene_id not in retired_ids(root):
        write_json(
            Path(root) / "roster_retired_scene_ids.json",
            {"ids": (retired_ids(root) + [scene_id])[-512:]},
        )


def invalidate(root, now):
    current = read_scene(root)
    retire(root, current["scene_id"])
    current.update(
        enabled=False,
        closed=True,
        seq=current["seq"] + 1,
        revision=current["revision"] + 1,
        updated_at=now,
        valid_until=now,
    )
    write_json(Path(root) / "roster_debug_scene.json", current)


def snapshot(root, selected, robot_id, now):
    current = read_scene(root)
    effective = bool(
        current["enabled"]
        and not current["closed"]
        and current["robot_id"] == selected["robot_id"] == robot_id
        and current["selection_revision"] == selected["revision"]
        and 0 <= now - current["updated_at"] <= TTL
        and now <= current["valid_until"]
    )
    return dict(
        robot_id=robot_id,
        selection_revision=selected["revision"],
        selected=selected["robot_id"] == robot_id,
        scene_revision=current["revision"],
        requested=current,
        effective_enabled=effective,
        ttl_seconds=TTL,
    )


def update(root, change, selected, now, ensure_change_allowed=None, before_change=None):
    fields = {
        "robot_id",
        "selection_revision",
        "expected_scene_revision",
        "scene_id",
        "seq",
        "enabled",
        "target_reset_seq",
        "sent_at",
    }
    if (not isinstance(change, dict) or not fields.issubset(change)
            or set(change) - fields - {"round_revision", "round_id"}):
        raise ValueError("Unknown or missing debug scene fields")
    for key in (
        "selection_revision",
        "expected_scene_revision",
        "seq",
        "target_reset_seq",
    ):
        if (
            type(change[key]) is not int
            or not (1 if key == "seq" else 0) <= change[key] <= 9007199254740991
        ):
            raise ValueError("Invalid debug scene " + key)
    if type(change["enabled"]) is not bool:
        raise ValueError("Debug scene enabled must be boolean")
    try:
        if not isinstance(change["scene_id"], str):
            raise ValueError()
        uuid.UUID(change["scene_id"])
    except (ValueError, TypeError, AttributeError) as error:
        raise ValueError("Invalid debug scene UUID") from error
    sent = change["sent_at"]
    if (
        type(sent) not in (int, float)
        or not math.isfinite(sent)
        or not -0.25 <= now - sent <= SOURCE_WINDOW
    ):
        raise ValueError("Expired debug scene timestamp")
    if change["enabled"] and now > sent + TTL:
        raise ValueError("Debug scene source lease is already expired")
    if (
        change["robot_id"] != selected["robot_id"]
        or change["selection_revision"] != selected["revision"]
    ):
        raise ValueError("Robot selection is no longer current")
    current = read_scene(root)
    same = current["scene_id"] == change["scene_id"]
    # The backend holds its control lock across this callback and the write.
    # Heartbeats and cancellation remain available while operating. New scene
    # UUIDs also spawn/reposition the target and therefore count as a change.
    changes_target = change["enabled"] and (
        not same or change["target_reset_seq"] > current["target_reset_seq"]
    )
    if changes_target and ensure_change_allowed is not None:
        ensure_change_allowed()
    # Cancellation may arrive before the first enable request. Retire only that
    # UUID; a late close from another page must never remove the current target.
    if not change["enabled"] and not same:
        retire(root, change["scene_id"])
        return snapshot(root, selected, change["robot_id"], now)
    if change["scene_id"] in retired_ids(root) or (same and current["closed"]):
        if same and not change["enabled"]:
            return snapshot(root, selected, change["robot_id"], now)
        raise ValueError("Debug scene session is closed")
    if (
        same
        and change["enabled"]
        and (now > current["valid_until"] or now - current["updated_at"] > TTL)
    ):
        retire(root, change["scene_id"])
        current.update(enabled=False, closed=True, valid_until=now, updated_at=now)
        write_json(Path(root) / "roster_debug_scene.json", current)
        raise ValueError("Debug scene expired; refresh the debug scene")
    if change["expected_scene_revision"] != current["revision"]:
        raise ValueError("Debug scene changed; refresh the debug scene")
    if same:
        if change["seq"] <= current["seq"]:
            raise ValueError("Stale debug scene sequence")
        if (
            change["enabled"]
            and not current["target_reset_seq"]
            <= change["target_reset_seq"]
            <= current["target_reset_seq"] + 1
        ):
            raise ValueError("Invalid target reset sequence")
        if not change["enabled"]:
            change = change | {"target_reset_seq": current["target_reset_seq"]}
        revision = current["revision"]
        reset_at = (
            sent
            if change["target_reset_seq"] != current["target_reset_seq"]
            else current["target_reset_updated_at"]
        )
    else:
        if (
            change["seq"] != 1
            or not change["enabled"]
            or change["target_reset_seq"] != 0
        ):
            raise ValueError("A new debug scene must begin without a reset event")
        retire(root, current["scene_id"])
        revision = current["revision"] + 1
        reset_at = 0
    value = dict(
        robot_id=change["robot_id"],
        selection_revision=change["selection_revision"],
        revision=revision,
        scene_id=change["scene_id"],
        seq=change["seq"],
        enabled=change["enabled"],
        target_reset_seq=change["target_reset_seq"],
        target_reset_updated_at=reset_at,
        updated_at=now,
        sent_at=sent,
        valid_until=min(now + TTL, sent + TTL) if change["enabled"] else now,
        closed=not change["enabled"],
        round_revision=change.get("round_revision", 0),
        round_id=change.get("round_id", "initial"),
    )
    if changes_target and before_change is not None:
        before_change()
    write_json(Path(root) / "roster_debug_scene.json", value)
    if not change["enabled"]:
        retire(root, change["scene_id"])
    return snapshot(root, selected, change["robot_id"], now)
