"""Apply test-bout timeout rules and record human judges' scorecards."""
import argparse
from datetime import datetime, timezone
import hashlib
import json
import math
import os
from pathlib import Path
import tempfile


CRITERIA = ("A", "D", "C")
WEIGHTS = {"A": 3, "D": 2, "C": 1}
TIEBREAK = ("A", "C", "D")
SIDES = ("blue", "red")


def require(condition, message):
    if not condition:
        raise ValueError(message)


def read_object(path):
    raw = path.read_bytes()
    value = json.loads(raw)
    require(isinstance(value, dict), f"Expected a JSON object in {path.name}")
    return value, raw


def validate_terminal(result):
    require(result.get("terminal") is True, "The recorded bout must be terminal")
    require(result.get("end_reason") == "time_limit", "Judging applies only to time_limit bouts")
    require(result.get("status") == "pending_judging", "The recorded bout must be pending_judging")
    require(result.get("winner_side") in (None, "", "draw"), "A time-limit result must not already name a winner")
    for key in ("match_id", "round_id"):
        require(isinstance(result.get(key), str) and result[key].strip(), f"Missing {key}")
    native = result.get("native")
    require(isinstance(native, dict), "The result must contain its native terminal snapshot")
    require(native.get("terminal") is True and native.get("end_reason") == "time_limit",
            "The native snapshot must confirm terminal time_limit")
    for key in ("match_id", "round_id"):
        require(native.get(key) == result[key], f"The native snapshot has a different {key}")
    return native


def apply_timeout_adjudication(result):
    """Finalize a test bout at the time limit using recorded remaining HP."""
    if result.get("status") != "pending_judging" or result.get("fault") or result.get("adjudication"):
        return result
    try:
        native = validate_terminal(result)
    except ValueError:
        return result
    if native.get("phase") == "error" or native.get("error") or native.get("winner_side") != "":
        return result
    participants = native.get("participants")
    if not isinstance(participants, dict):
        return result
    evidence = {}
    for side in SIDES:
        participant = participants.get(side)
        health = participant.get("hp") if isinstance(participant, dict) else None
        if not isinstance(health, dict) or health.get("error"):
            return result
        battery = participant.get("battery")
        if isinstance(battery, dict) and battery.get("error"):
            return result
        hp, maximum, hits = health.get("hp"), health.get("max_hp"), health.get("hit_seq")
        if (type(hp) not in (int, float) or type(maximum) not in (int, float)
                or not 0 < hp <= maximum < math.inf
                or type(hits) is not int or hits < 0):
            return result
        evidence[side] = {"hp": hp, "max_hp": maximum, "hit_seq": hits}
    undamaged = all(row["hp"] == row["max_hp"] and row["hit_seq"] == 0 for row in evidence.values())
    blue_hp, red_hp = evidence["blue"]["hp"], evidence["red"]["hp"]
    winner = "draw"
    if not undamaged and blue_hp != red_hp:
        winner = "blue" if blue_hp > red_hp else "red"
    return {
        **result,
        "status": "finished",
        "winner_side": winner,
        "adjudication": {
            "rule": "undamaged_time_limit" if undamaged else "remaining_hp_time_limit",
            "participants": evidence,
        },
    }


def validate_scores(value, label):
    require(isinstance(value, dict) and set(value) == set(CRITERIA),
            f"{label} requires exactly A, D and C")
    for criterion, score in value.items():
        require(type(score) is int and 1 <= score <= 5,
                f"{label}.{criterion} must be an integer from 1 to 5")
    return dict(value)


def judge_vote(blue, red):
    totals = {side: sum(scores[key] * WEIGHTS[key] for key in CRITERIA)
              for side, scores in (("blue", blue), ("red", red))}
    if totals["blue"] != totals["red"]:
        return totals, max(totals, key=totals.get), "weighted_total"
    for criterion in TIEBREAK:
        if blue[criterion] != red[criterion]:
            return totals, "blue" if blue[criterion] > red[criterion] else "red", criterion
    return totals, "draw", "equal_scores"


def adjudicate(result, scorecards):
    native = validate_terminal(result)
    for key in ("match_id", "round_id"):
        require(scorecards.get(key) == result[key], f"Scorecards have a different {key}")
    submitted = scorecards.get("judges")
    require(isinstance(submitted, list) and len(submitted) == 3,
            "Exactly three human judges' scorecards are required")
    judges, identities = [], set()
    for index, card in enumerate(submitted, 1):
        require(isinstance(card, dict) and set(card) == {"name", "blue", "red"},
                f"Judge {index} requires name, blue and red")
        name = card.get("name")
        require(isinstance(name, str) and name.strip() and not any(ord(c) < 32 for c in name),
                f"Judge {index} requires a human judge's name")
        name = name.strip()
        identity = name.casefold()
        require(identity not in identities, "The three judges must have distinct names")
        identities.add(identity)
        blue = validate_scores(card["blue"], f"Judge {name} blue")
        red = validate_scores(card["red"], f"Judge {name} red")
        totals, winner, decided_by = judge_vote(blue, red)
        judges.append({"name": name, "blue": blue, "red": red, "totals": totals,
                       "vote": winner, "decided_by": decided_by})
    votes = {side: sum(judge["vote"] == side for judge in judges) for side in (*SIDES, "draw")}
    winner = next((side for side in SIDES if votes[side] >= 2), "draw")
    participants = {key: result[key] for key in ("blue_model", "blue_robot_id", "opponent") if key in result}
    return {"schema_version": 1, "method": "three_human_judges", "rules": "RULE.md Article 7",
            "match_id": result["match_id"], "round_id": result["round_id"],
            **participants, "status": "judged", "winner_side": winner,
            "weights": dict(WEIGHTS), "tiebreak_order": list(TIEBREAK),
            "judges": judges, "votes": votes, "native_terminal": native}


def write_exclusive(path, value):
    """Publish a complete file atomically, refusing an existing destination."""
    descriptor, temporary = tempfile.mkstemp(prefix=".judging-", suffix=".tmp", dir=path.parent)
    pending = Path(temporary)
    try:
        with os.fdopen(descriptor, "w", encoding="utf-8") as handle:
            json.dump(value, handle, ensure_ascii=False, allow_nan=False, indent=2)
            handle.write("\n")
            handle.flush()
            os.fsync(handle.fileno())
        os.link(pending, path)
    finally:
        pending.unlink(missing_ok=True)


def attach_judging(result_path, scorecards_path, output_path=None):
    result_path = Path(result_path).resolve()
    scorecards_path = Path(scorecards_path).resolve()
    output_path = Path(output_path).resolve() if output_path else result_path.with_name("judging.json")
    require(output_path not in (result_path, scorecards_path), "Judging must use a separate output file")
    if output_path.exists():
        raise FileExistsError(f"Judging already exists: {output_path}")
    result, original = read_object(result_path)
    cards, cards_raw = read_object(scorecards_path)
    decision = adjudicate(result, cards)
    decision["source_result"] = {"path": str(result_path), "sha256": hashlib.sha256(original).hexdigest()}
    decision["source_scorecards"] = {"path": str(scorecards_path), "sha256": hashlib.sha256(cards_raw).hexdigest()}
    decision["recorded_at"] = datetime.now(timezone.utc).isoformat()
    require(result_path.read_bytes() == original and scorecards_path.read_bytes() == cards_raw,
            "The result or scorecards changed while judging was prepared")
    write_exclusive(output_path, decision)
    return decision


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--result", type=Path, required=True, help="Terminal result.json awaiting manual judging")
    parser.add_argument("--scorecards", type=Path, required=True,
                        help="JSON with match_id, round_id and three {name, blue:{A,D,C}, red:{A,D,C}} human scorecards")
    parser.add_argument("--output", type=Path, help="Separate new output, defaulting to result's sibling judging.json")
    args = parser.parse_args()
    try:
        decision = attach_judging(args.result, args.scorecards, args.output)
    except (OSError, ValueError, TypeError) as error:
        parser.exit(1, f"{error}\n")
    print(json.dumps({"match_id": decision["match_id"], "round_id": decision["round_id"],
                      "winner_side": decision["winner_side"], "votes": decision["votes"]}))


if __name__ == "__main__":
    main()
