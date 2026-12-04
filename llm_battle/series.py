"""Pure family-series scheduling, plus explicit validated JSON persistence.

``count`` draws consume one of five games. A series without three wins then
closes tied or inconclusive and cannot advance anybody. ``replay`` draws do not
consume the five decisive-game quota; every actual game still swaps sides.
Final standings use series wins only. Equal standings have equal ranks and no
automatic game-win, head-to-head, or other tie-break is invented.
"""

from copy import deepcopy
from itertools import combinations
import json
from pathlib import Path
import re


ENTRANTS = ("sol", "astra", "argon", "carbon", "grok")
FAMILIES = {"gpt": ("sol", "astra"), "gemini": ("argon", "carbon"), "grok": ("grok",)}
DRAW_POLICIES = ("count", "replay")
WINS_REQUIRED = 3
GAME_LIMIT = 5


def _require(condition, message):
    if not condition:
        raise ValueError(message)


def _series(identity, stage, entrants, policy, family=None):
    value = {"series_id": identity, "stage": stage, "entrants": list(entrants),
             "first_blue": entrants[0], "draw_policy": policy, "games": []}
    if family:
        value["family"] = family
    return value


def new_tournament(entrants=None, *, tournament_id="llm-family-series", draw_policy="count"):
    """Return a JSON-safe state; entrant metadata is copied, never interpreted."""
    if entrants is None:
        entrants = {key: {"name": key} for key in ENTRANTS}
    state = {"schema_version": 1, "tournament_id": tournament_id, "revision": 0,
             "draw_policy": draw_policy, "entrants": deepcopy(entrants), "series": [
                 _series("family-gpt", "family", FAMILIES["gpt"], draw_policy, "gpt"),
                 _series("family-gemini", "family", FAMILIES["gemini"], draw_policy, "gemini"),
             ]}
    validate(state)
    return state


def _outcome(series, games=None):
    games = series["games"] if games is None else games
    wins = {key: 0 for key in series["entrants"]}
    draws = 0
    for game in games:
        if game["outcome"] == "draw":
            draws += 1
        else:
            wins[game[game["outcome"]]] += 1
    victor = next((key for key, count in wins.items() if count >= WINS_REQUIRED), None)
    status = "complete" if victor else "pending"
    if not victor and series["draw_policy"] == "count" and len(games) >= GAME_LIMIT:
        status = "tied" if len(set(wins.values())) == 1 else "inconclusive"
    return {"status": status, "winner": victor, "wins": wins, "draws": draws,
            "played": len(games), "decisive": len(games) - draws,
            "closed": status != "pending"}


def _game(state, series):
    if _outcome(series)["closed"]:
        return None
    number = len(series["games"]) + 1
    first = series["first_blue"]
    other = next(x for x in series["entrants"] if x != first)
    blue, red = (first, other) if number % 2 else (other, first)
    return {"game_id": f"{state['tournament_id']}:{series['series_id']}:g{number:03d}",
            "series_id": series["series_id"], "number": number,
            "blue": blue, "red": red, "draw_policy": series["draw_policy"],
            "decisive_games_completed": _outcome(series)["decisive"]}


def _family_winners(state):
    found = {row["family"]: _outcome(row)["winner"] for row in state["series"] if row["stage"] == "family"}
    return {"gpt": found.get("gpt"), "gemini": found.get("gemini"), "grok": "grok"}


def validate(state):
    """Reject corrupt lineage, changed sides, extra games, and reused native matches."""
    _require(isinstance(state, dict), "Tournament state must be an object")
    try:
        json.dumps(state, allow_nan=False)
    except (TypeError, ValueError) as exc:
        raise ValueError("Tournament state must be finite JSON data") from exc
    _require(type(state.get("schema_version")) is int and state["schema_version"] == 1, "Unsupported schema version")
    identity = state.get("tournament_id")
    _require(isinstance(identity, str) and re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._-]{0,79}", identity),
             "Use a nonempty filename-safe tournament ID")
    policy = state.get("draw_policy")
    _require(policy in DRAW_POLICIES, "draw_policy must be count or replay")
    _require(isinstance(state.get("entrants"), dict) and set(state["entrants"]) == set(ENTRANTS),
             "Exactly sol, astra, argon, carbon and grok entrant metadata is required")
    series = state.get("series")
    _require(isinstance(series, list) and len(series) in (2, 5), "Expected two family series and, when ready, three finals")
    _require(all(isinstance(row, dict) for row in series), "Series must be objects")
    expected_family = [("family-gpt", "gpt"), ("family-gemini", "gemini")]
    for row, (sid, family) in zip(series[:2], expected_family):
        _require(row.get("series_id") == sid and row.get("stage") == "family"
                 and row.get("family") == family and row.get("entrants") == list(FAMILIES[family]),
                 "Family-series membership or order changed")
    _require(all(row.get("stage") == "final" for row in series[2:]), "Unexpected final-series stage")
    seen_ids, match_ids = set(), set()
    total_games = 0
    for row in series:
        sid = row.get("series_id")
        _require(isinstance(sid, str) and sid not in seen_ids, "Duplicate or missing series ID")
        seen_ids.add(sid)
        pair = row.get("entrants")
        _require(isinstance(pair, list) and len(pair) == 2
                 and all(isinstance(x, str) and x in ENTRANTS for x in pair) and len(set(pair)) == 2,
                 "Each series needs two different known entrants")
        _require(row.get("first_blue") in pair and row.get("draw_policy") == policy, "Invalid sides or inconsistent draw policy")
        games = row.get("games")
        _require(isinstance(games, list), "Series games must be a list")
        prefix = []
        for index, game in enumerate(games, 1):
            _require(isinstance(game, dict) and not _outcome(row, prefix)["closed"],
                     "A series contains a game after it was already closed")
            spec = _game(state, dict(row, games=prefix))
            _require(all(game.get(k) == spec[k] for k in ("game_id", "number", "blue", "red")),
                     "Game identity, sequence or alternating sides changed")
            _require(type(game.get("number")) is int, "Game number must be an integer")
            _require(game.get("outcome") in ("blue", "red", "draw"), "Game outcome must be blue, red or draw")
            evidence = game.get("evidence")
            _require(isinstance(evidence, dict), "Each game's evidence must be an object")
            for key in ("match_id", "round_id"):
                if key in evidence:
                    _require(isinstance(evidence[key], str) and evidence[key].strip(), f"Invalid evidence {key}")
            if evidence.get("match_id"):
                _require(evidence["match_id"] not in match_ids, "A native match cannot count as two games")
                match_ids.add(evidence["match_id"])
            prefix.append(game)
        total_games += len(games)
    _require(type(state.get("revision")) is int and state["revision"] == total_games,
             "State revision must equal the number of recorded games")
    if len(series) == 5:
        winners = _family_winners(state)
        _require(all(winners.values()), "A final cannot contain an unresolved family advancer")
        for row, (left, right) in zip(series[2:], combinations(FAMILIES, 2)):
            _require(row.get("series_id") == f"final-{left}-{right}" and row.get("stage") == "final"
                     and row.get("entrants") == [winners[left], winners[right]],
                     "Final-series membership does not match the recorded family winners")


def schedule(state):
    """Return a copy, adding all three final series only after real family winners exist."""
    validate(state)
    result = deepcopy(state)
    winners = _family_winners(result)
    if len(result["series"]) == 2 and all(winners.values()):
        for left, right in combinations(FAMILIES, 2):
            result["series"].append(_series(f"final-{left}-{right}", "final",
                                             (winners[left], winners[right]), result["draw_policy"]))
    validate(result)
    return result


def next_game(state, series_id=None):
    """Return a game specification or None; no played result or advancer is created."""
    ready = schedule(state)
    if series_id is not None:
        selected = [row for row in ready["series"] if row["series_id"] == series_id]
        _require(len(selected) == 1, "The requested series is absent or not yet eligible")
    else:
        selected = ready["series"]
    return next((game for row in selected if (game := _game(ready, row)) is not None), None)


def record_result(state, game_id, outcome, *, evidence=None):
    """Return the extended state. Identical submissions are idempotent; changes are rejected."""
    _require(outcome in ("blue", "red", "draw"), "Outcome must be blue, red or draw")
    evidence = {} if evidence is None else deepcopy(evidence)
    _require(isinstance(evidence, dict), "Evidence must be an object")
    result = schedule(state)
    for row in result["series"]:
        for game in row["games"]:
            if game["game_id"] == game_id:
                _require(game["outcome"] == outcome and game["evidence"] == evidence,
                         "A recorded game's outcome or evidence cannot be replaced")
                return result
    eligible = [(row, _game(result, row)) for row in result["series"]]
    found = [(row, spec) for row, spec in eligible if spec and spec["game_id"] == game_id]
    _require(len(found) == 1, "Game ID is not the next eligible game in its series")
    row, spec = found[0]
    row["games"].append({k: spec[k] for k in ("game_id", "number", "blue", "red")} |
                        {"outcome": outcome, "evidence": evidence})
    result["revision"] += 1
    validate(result)
    return schedule(result)


def series_outcome(state, series_id):
    ready = schedule(state)
    selected = [row for row in ready["series"] if row["series_id"] == series_id]
    _require(len(selected) == 1, "Unknown or ineligible series")
    return _outcome(selected[0])


def leaderboard(state, *, stage="final"):
    """Return standings with shared ranks; game wins are displayed, never used as a tie-break."""
    _require(stage in ("family", "final"), "Stage must be family or final")
    ready = schedule(state)
    series = [row for row in ready["series"] if row["stage"] == stage]
    entrants = sorted({key for row in series for key in row["entrants"]})
    table = {key: {"entrant": key, "series_played": 0, "series_wins": 0, "series_losses": 0,
                   "series_ties": 0, "series_inconclusive": 0, "series_pending": 0,
                   "game_wins": 0, "game_losses": 0, "game_draws": 0} for key in entrants}
    for row in series:
        outcome = _outcome(row)
        for key in row["entrants"]:
            other = next(x for x in row["entrants"] if x != key)
            entry = table[key]
            entry["game_wins"] += outcome["wins"][key]
            entry["game_losses"] += outcome["wins"][other]
            entry["game_draws"] += outcome["draws"]
            if not outcome["closed"]:
                entry["series_pending"] += 1
                continue
            entry["series_played"] += 1
            if outcome["winner"]:
                entry["series_wins" if outcome["winner"] == key else "series_losses"] += 1
            else:
                entry["series_ties" if outcome["status"] == "tied" else "series_inconclusive"] += 1
    rows = sorted(table.values(), key=lambda row: (-row["series_wins"], row["entrant"]))
    prior_wins, rank = None, 0
    for index, row in enumerate(rows, 1):
        if row["series_wins"] != prior_wins:
            rank = index
        row["rank"], prior_wins = rank, row["series_wins"]
    return rows


def winner(state, series_id=None):
    """Return an entrant key or None, including cyclic/unfinished/inconclusive final tables."""
    if series_id is not None:
        return series_outcome(state, series_id)["winner"]
    ready = schedule(state)
    finals = [row for row in ready["series"] if row["stage"] == "final"]
    if len(finals) != 3 or not all(_outcome(row)["winner"] for row in finals):
        return None
    leaders = [row["entrant"] for row in leaderboard(ready) if row["rank"] == 1]
    return leaders[0] if len(leaders) == 1 else None


def summary(state):
    ready = schedule(state)
    outcomes = {row["series_id"]: _outcome(row) for row in ready["series"]}
    blocked = [sid for sid, result in outcomes.items() if result["closed"] and not result["winner"]]
    pending = [sid for sid, result in outcomes.items() if not result["closed"]]
    champion = winner(ready)
    status = "blocked" if blocked else "pending" if pending else "complete" if champion else "tied"
    return {"status": status, "family_winners": _family_winners(ready),
            "bypasses": {"grok": "grok"}, "series": outcomes,
            "blocked_series": blocked, "pending_series": pending,
            "leaderboard": leaderboard(ready), "winner": champion}


def _extends(previous, current):
    _require(all(previous[key] == current[key] for key in ("tournament_id", "draw_policy", "entrants")),
             "Cannot replace an existing tournament's identity, policy or entrants")
    by_id = {row["series_id"]: row for row in current["series"]}
    for old in previous["series"]:
        new = by_id.get(old["series_id"])
        _require(new is not None and all(old[k] == new.get(k) for k in old if k != "games")
                 and new["games"][:len(old["games"])] == old["games"],
                 "Durable state must extend the existing game history without changing it")


def save(path, state, *, expected_revision=None):
    """Explicit I/O: atomically save an extending state under an exclusive file lock."""
    import fcntl
    import os
    import tempfile

    validate(state)
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.with_name(path.name + ".lock").open("a+") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        if path.exists():
            old = load(path)
            if expected_revision is not None:
                _require(old["revision"] == expected_revision, "Stored state revision changed; reload before recording")
            _extends(old, state)
        elif expected_revision not in (None, -1):
            raise ValueError("Expected an existing tournament state")
        fd, temporary = tempfile.mkstemp(prefix="." + path.name + "-", dir=path.parent)
        try:
            with os.fdopen(fd, "w") as output:
                json.dump(state, output, ensure_ascii=False, allow_nan=False, indent=2)
                output.write("\n")
                output.flush()
                os.fsync(output.fileno())
            os.replace(temporary, path)
            directory = os.open(str(path.parent), os.O_RDONLY)
            try:
                os.fsync(directory)
            finally:
                os.close(directory)
        finally:
            Path(temporary).unlink(missing_ok=True)


def load(path):
    """Explicit I/O: load and fully validate a previously saved state."""
    state = json.loads(Path(path).read_text())
    validate(state)
    return state
