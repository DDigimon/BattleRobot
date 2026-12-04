import copy
import json
from pathlib import Path
import tempfile
import unittest

import judging


class JudgingTests(unittest.TestCase):
    def setUp(self):
        self.result = {"match_id": "match-test", "round_id": "round-test", "terminal": True,
                       "end_reason": "time_limit", "winner_side": "", "status": "pending_judging",
                       "blue_model": "gpt-6-luna", "blue_robot_id": "custom-test", "opponent": "Rival",
                       "native": {"match_id": "match-test", "round_id": "round-test", "terminal": True,
                                  "end_reason": "time_limit", "winner_side": "", "extra": [1, 2]}}

    def cards(self, pairs):
        return {"match_id": self.result["match_id"], "round_id": self.result["round_id"],
                "judges": [{"name": f"Judge {i}", "blue": dict(zip(judging.CRITERIA, blue)),
                            "red": dict(zip(judging.CRITERIA, red))}
                           for i, (blue, red) in enumerate(pairs, 1)]}

    def test_majority_uses_votes_instead_of_combined_scores(self):
        cards = self.cards([((2, 1, 1), (1, 1, 1)), ((2, 1, 1), (1, 1, 1)),
                            ((1, 1, 1), (5, 5, 5))])
        result = judging.adjudicate(self.result, cards)
        self.assertEqual(result["winner_side"], "blue")
        self.assertEqual(result["votes"], {"blue": 2, "red": 1, "draw": 0})
        self.assertEqual(result["judges"][2]["totals"], {"blue": 6, "red": 30})
        self.assertEqual(result["native_terminal"], self.result["native"])

    def test_tie_break_uses_aggression_then_control(self):
        totals, winner, reason = judging.judge_vote(dict(A=3, D=1, C=1), dict(A=2, D=2, C=2))
        self.assertEqual(totals["blue"], totals["red"])
        self.assertEqual((winner, reason), ("blue", "A"))
        totals, winner, reason = judging.judge_vote(dict(A=3, D=1, C=3), dict(A=3, D=2, C=1))
        self.assertEqual(totals["blue"], totals["red"])
        self.assertEqual((winner, reason), ("blue", "C"))

    def test_no_majority_is_draw(self):
        cards = self.cards([((5, 1, 1), (1, 1, 1)), ((1, 1, 1), (5, 1, 1)),
                            ((3, 3, 3), (3, 3, 3))])
        result = judging.adjudicate(self.result, cards)
        self.assertEqual(result["winner_side"], "draw")
        self.assertEqual(result["judges"][2]["decided_by"], "equal_scores")

    def test_terminal_scope_and_scorecards_are_checked(self):
        cards = self.cards([((3, 3, 3), (2, 2, 2))] * 3)
        for key, value in (("terminal", False), ("end_reason", "structural_ko"),
                           ("status", "running"), ("winner_side", "red")):
            wrong = copy.deepcopy(self.result)
            wrong[key] = value
            with self.subTest(key=key), self.assertRaises(ValueError):
                judging.adjudicate(wrong, cards)
        wrong = copy.deepcopy(self.result)
        wrong["native"]["round_id"] = "other"
        with self.assertRaises(ValueError):
            judging.adjudicate(wrong, cards)
        for value in (0, 6, True, 3.0):
            wrong = copy.deepcopy(cards)
            wrong["judges"][0]["blue"]["A"] = value
            with self.subTest(value=value), self.assertRaises(ValueError):
                judging.adjudicate(self.result, wrong)
        wrong = copy.deepcopy(cards)
        wrong["judges"][1]["name"] = wrong["judges"][0]["name"]
        with self.assertRaises(ValueError):
            judging.adjudicate(self.result, wrong)
        wrong = copy.deepcopy(cards)
        wrong["match_id"] = "different"
        with self.assertRaises(ValueError):
            judging.adjudicate(self.result, wrong)

    def test_atomic_attachment_preserves_native_result_and_rejects_duplicate(self):
        cards = self.cards([((3, 3, 3), (2, 2, 2))] * 3)
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            original = root / "result.json"
            scorecards = root / "scores.json"
            original.write_text(json.dumps(self.result))
            scorecards.write_text(json.dumps(cards))
            before = original.read_bytes()
            decision = judging.attach_judging(original, scorecards)
            self.assertEqual(original.read_bytes(), before)
            self.assertEqual(json.loads((root / "judging.json").read_text()), decision)
            with self.assertRaises(FileExistsError):
                judging.attach_judging(original, scorecards)
            self.assertEqual(json.loads((root / "judging.json").read_text()), decision)
            self.assertEqual(list(root.glob(".judging-*.tmp")), [])


class TimeoutAdjudicationTests(unittest.TestCase):
    def setUp(self):
        self.result = {
            "match_id": "match-undamaged", "round_id": "round-undamaged",
            "terminal": True, "end_reason": "time_limit", "status": "pending_judging",
            "winner_side": "", "fault": "", "blue_model": "gpt-6-luna",
            "blue_robot_id": "custom-blue", "opponent": "custom-red",
            "native": {
                "match_id": "match-undamaged", "round_id": "round-undamaged",
                "terminal": True, "end_reason": "time_limit", "phase": "finished",
                "winner_side": "", "error": "",
                "participants": {
                    "blue": {"hp": {"hp": 1000.0, "max_hp": 1000.0, "hit_seq": 0, "error": ""},
                             "battery": {"error": ""}},
                    "red": {"hp": {"hp": 1400.0, "max_hp": 1400.0, "hit_seq": 0, "error": ""},
                            "battery": {"error": ""}},
                },
            },
        }

    def assert_unchanged(self, result):
        before = json.dumps(result, sort_keys=True)
        returned = judging.apply_timeout_adjudication(result)
        self.assertEqual(json.dumps(result, sort_keys=True), before)
        self.assertEqual(json.dumps(returned, sort_keys=True), before)

    def test_both_at_own_maximum_and_zero_hits_produce_draw_without_mutation(self):
        before = copy.deepcopy(self.result)
        decision = judging.apply_timeout_adjudication(self.result)
        self.assertIsNot(decision, self.result)
        self.assertEqual(self.result, before)
        self.assertEqual(decision["status"], "finished")
        self.assertEqual(decision["winner_side"], "draw")
        self.assertEqual(decision["end_reason"], "time_limit")
        self.assertEqual(decision["adjudication"]["rule"], "undamaged_time_limit")
        self.assertEqual(decision["native"], before["native"])
        for key in ("match_id", "round_id", "blue_model", "blue_robot_id", "opponent"):
            self.assertEqual(decision[key], before[key])
        self.assert_unchanged(decision)

    def test_damage_compares_absolute_remaining_hp(self):
        for blue_hp, red_hp, winner in ((900.0, 800.0, "blue"),
                                       (1000.0, 1100.0, "red"),
                                       (700.0, 700.0, "draw"),
                                       (1000.0, 1400.0 - 1e-9, "red")):
            with self.subTest(blue_hp=blue_hp, red_hp=red_hp):
                result = copy.deepcopy(self.result)
                result["native"]["participants"]["blue"]["hp"]["hp"] = blue_hp
                result["native"]["participants"]["red"]["hp"]["hp"] = red_hp
                before = copy.deepcopy(result)
                decision = judging.apply_timeout_adjudication(result)
                self.assertEqual(result, before)
                self.assertEqual(decision["status"], "finished")
                self.assertEqual(decision["winner_side"], winner)
                self.assertEqual(decision["adjudication"]["rule"], "remaining_hp_time_limit")
                self.assertEqual(decision["native"], before["native"])
                self.assert_unchanged(decision)

    def test_recorded_hit_at_full_health_uses_remaining_hp_rule(self):
        for side in ("blue", "red"):
            with self.subTest(side=side):
                result = copy.deepcopy(self.result)
                result["native"]["participants"][side]["hp"]["hit_seq"] = 1
                before = copy.deepcopy(result)
                decision = judging.apply_timeout_adjudication(result)
                self.assertEqual(result, before)
                self.assertEqual(decision["winner_side"], "red")
                self.assertEqual(decision["adjudication"]["rule"], "remaining_hp_time_limit")
                self.assertEqual(decision["native"], before["native"])

    def test_invalid_hit_history_remains_unchanged(self):
        for side in ("blue", "red"):
            for value in (-1, True, 0.0, None, "0"):
                with self.subTest(side=side, value=value):
                    result = copy.deepcopy(self.result)
                    result["native"]["participants"][side]["hp"]["hit_seq"] = value
                    self.assert_unchanged(result)

    def test_invalid_or_missing_health_does_not_infer_draw(self):
        for side in ("blue", "red"):
            for field in ("hp", "max_hp"):
                for value in (None, "1000", True, 0, -1, float("nan"), float("inf"), -float("inf")):
                    with self.subTest(side=side, field=field, value=value):
                        result = copy.deepcopy(self.result)
                        result["native"]["participants"][side]["hp"][field] = value
                        self.assert_unchanged(result)
            for missing in ("hp", "max_hp", "hit_seq"):
                with self.subTest(side=side, missing=missing):
                    result = copy.deepcopy(self.result)
                    del result["native"]["participants"][side]["hp"][missing]
                    self.assert_unchanged(result)
            with self.subTest(side=side, field="hp_above_maximum"):
                result = copy.deepcopy(self.result)
                result["native"]["participants"][side]["hp"]["hp"] += 1
                self.assert_unchanged(result)
        for missing in ("native", "participants", "red"):
            with self.subTest(missing=missing):
                result = copy.deepcopy(self.result)
                if missing == "native":
                    del result["native"]
                elif missing == "participants":
                    del result["native"]["participants"]
                else:
                    del result["native"]["participants"]["red"]
                self.assert_unchanged(result)

    def test_faults_and_unmatched_terminals_remain_unchanged(self):
        cases = []
        for key, value in (("fault", "transport interrupted"), ("status", "technical_interruption"),
                           ("terminal", False), ("end_reason", "structural_ko"),
                           ("winner_side", "blue"), ("status", "finished"),
                           ("adjudication", {"rule": "existing_record"})):
            result = copy.deepcopy(self.result)
            result[key] = value
            cases.append((key, result))
        for key, value in (("error", "physics failure"), ("phase", "error"),
                           ("terminal", False), ("end_reason", "energy_ko"),
                           ("winner_side", "red"), ("match_id", "another-match"),
                           ("round_id", "another-round")):
            result = copy.deepcopy(self.result)
            result["native"][key] = value
            cases.append(("native." + key, result))
        for side in ("blue", "red"):
            for component in ("hp", "battery"):
                result = copy.deepcopy(self.result)
                result["native"]["participants"][side][component]["error"] = "native fault"
                cases.append((side + "." + component, result))
        for label, result in cases:
            with self.subTest(label=label):
                self.assert_unchanged(result)


if __name__ == "__main__":
    unittest.main()
