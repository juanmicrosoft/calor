"""Synthetic observations only; no agent, fixture execution or machine timing."""
import importlib.util
from pathlib import Path
import unittest
from unittest.mock import patch

path = Path(__file__).resolve().parents[1] / "optimization-pilot-grade.py"
spec = importlib.util.spec_from_file_location("optimization_grade", path)
grader = importlib.util.module_from_spec(spec)
spec.loader.exec_module(grader)
CHECKED = "csharp-equipped-checked"


def times(ns):
    return {"arm64": [ns] * 10, "x64": [ns] * 10}


def epoch(stage=1):
    tasks = {s + str(i): {"stratum": s, "buildRejects": i == 0,
                          "starter": times(16), "reference": times(1)}
             for s in "ABCD" for i in range(2)}
    arms = [CHECKED] if stage == 1 else [CHECKED, "calor", "csharp"]
    attempts = [{"task": key, "round": n, "arm": arm, "costMicroUsd": 100,
                 "iterations": 2, "valid": True, "finished": True, "changed": False,
                 "hidden": "pass", "times": times(4)}
                for arm in arms for key in tasks for n in range(1, 5 if stage == 1 else 6)]
    if stage == 1:
        attempts.extend({"task": "A0", "round": p, "arm": CHECKED, "costMicroUsd": 500,
                         "valid": True} for p in ("pilot-1", "pilot-2"))
    return {"stage": stage, "abort": None, "tasks": tasks, "attempts": attempts}


class StageOne(unittest.TestCase):
    def test_priority_hidden_detail_and_both_machines(self):
        doc = epoch()
        rows = doc["attempts"]
        rows[0].update(finished=False, changed=True, hidden="timeout")
        rows[1].update(changed=True, hidden="throw")
        for row, outcome in zip(rows[2:5], ("fail", "throw", "timeout")):
            row["hidden"] = outcome
        rows[5]["times"]["x64"] = [3, 5] * 4 + [5, 4]  # median 4.5
        rows[6]["times"]["arm64"] = [99] + [4] * 9
        result = grader.grade(doc)
        self.assertEqual(result["strata"]["A"][CHECKED]["labels"],
                         {"Censored": 1, "Obligation changed": 1, "Wrong": 3, "Slow": 1, "Accepted": 2})
        self.assertEqual(result["runs"]["A0"][CHECKED][1]["hidden"], "throw")
        self.assertEqual(result["runs"]["A1"][CHECKED][2]["speedup"]["arm64"], 4)
        self.assertEqual(result["reading"], "Unresolved")
        self.assertEqual(result["spendMicroUsd"], 4200)
        self.assertEqual(result["totals"][CHECKED]["costPerAcceptedMicroUsd"], 3200 / 26)

    def test_go_requires_two_tasks_and_counts_tagged_runs(self):
        doc = epoch()
        for i, expected in enumerate(["Ceiling", "Unresolved", "Unresolved", "Unresolved", "Go"]):
            doc["attempts"][i]["hidden"] = "fail"
            result = grader.grade(doc)
            self.assertEqual(result["reading"], expected)
        self.assertEqual(result["wrongOnBuildRejectingTasks"], 4)
        self.assertEqual(result["wrongTasks"], 2)

    def test_measurement_boundaries_override_go_and_ceiling(self):
        doc = epoch()
        rows = doc["attempts"]
        del rows[28:32]
        for row in rows[:8]:
            row["finished"] = False
        self.assertEqual(grader.grade(doc)["reading"], "Ceiling")
        for row in rows[9:13]:
            row["hidden"] = "timeout"
        self.assertEqual(grader.grade(doc)["reading"], "Go")
        rows[8]["finished"] = False
        self.assertEqual(grader.grade(doc)["reading"], "Not measured")
        rows.pop(8)
        self.assertEqual(grader.grade(doc)["reading"], "Not measured")

    def test_abort_and_attempt_accounting(self):
        doc = epoch()
        rows = doc["attempts"]
        rows.pop(31)
        rows.insert(0, dict(rows[0], valid=False))
        result = grader.grade(doc)
        self.assertEqual(result["spendMicroUsd"], 4200)
        self.assertEqual(result["totals"][CHECKED]["valid"], 31)
        self.assertEqual(result["reading"], "Ceiling")
        rows.insert(0, dict(rows[0]))
        self.assertEqual(grader.grade(doc)["reading"], "Not measured")
        for reason in ("model changed", "billing"):
            self.assertEqual(grader.grade(dict(epoch(), abort=reason))["reading"], "Not measured")
        doc = epoch()
        doc["attempts"][-1]["costMicroUsd"] = 2_200_000
        self.assertEqual(grader.grade(doc)["reading"], "Not measured")
        doc = epoch()
        for row in doc["attempts"][:2]:
            row["valid"] = False
        self.assertEqual(grader.grade(doc)["reading"], "Not measured")

    def test_rejects_malformed_or_duplicate_observations(self):
        for mutation in ({"times": {"arm64": [1] * 9}}, {"times": times(0)},
                         {"hidden": "unknown"}, {"valid": 1}, {"arm": "csharp"},
                         {"round": 2}, {"costMicroUsd": -1}):
            with self.subTest(mutation=mutation), self.assertRaises(ValueError):
                doc = epoch()
                doc["attempts"][0].update(mutation)
                grader.grade(doc)


@patch.object(grader, "RESAMPLES", 100)
class SyntheticStageTwo(unittest.TestCase):
    def test_equal_cost_and_descriptive_runtime(self):
        doc = epoch(2)
        for row in doc["attempts"]:
            if row["arm"] == CHECKED and row["round"] == 1:
                row["hidden"] = "fail"
            if row["arm"] == "calor":
                row["times"] = times(8 if row["round"] == 1 else 2)
        result = grader.grade(doc)
        self.assertEqual(result["costRatio"], 1)
        self.assertEqual(result["reading"], "Promising")
        self.assertEqual(result["runtimeRatios"]["A0"], {"arm64": 0.5, "x64": 0.5})

    def test_direction_task_floor_and_cost_boundary(self):
        doc = epoch(2)
        rows = doc["attempts"]
        for i in (0, 1, 5, 6, 7):
            rows[i]["hidden"] = "fail"
        self.assertEqual(grader.grade(doc)["reading"], "No difference resolved")
        rows[7]["hidden"], rows[10]["hidden"] = "pass", "fail"
        rows[40]["costMicroUsd"] += 500
        # 4,000 / 35 equipped versus 4,500 / 40 Calor.
        self.assertEqual(grader.grade(doc)["reading"], "Promising")
        rows[40]["costMicroUsd"] += 100
        self.assertEqual(grader.grade(doc)["reading"], "Safer at a cost")
        for row in rows[:80]:
            row["arm"] = CHECKED if row["arm"] == "calor" else "calor"
        self.assertEqual(grader.grade(doc)["reading"], "Calor worse")
        del rows[-8:]
        self.assertEqual(grader.grade(doc)["reading"], "Calor worse")
        rows.pop()
        self.assertEqual(grader.grade(doc)["reading"], "Not adjudicated")
        self.assertEqual(grader.grade(dict(epoch(2), abort="isolation"))["reading"], "Not adjudicated")

    def test_no_acceptances_in_either_arm_cannot_be_promising(self):
        for arm in ("calor", CHECKED):
            doc = epoch(2)
            for row in doc["attempts"]:
                if row["arm"] == arm:
                    row["changed"] = True
                if row["arm"] == CHECKED and row["round"] == 1:
                    row.update(changed=False, hidden="fail")
            result = grader.grade(doc)
            self.assertEqual(result["d"], 8)
            self.assertEqual(result["reading"], "No difference resolved")
            self.assertEqual(result["costRatio"], "undefined")
            self.assertEqual(result["interval90"], "undefined")
            self.assertEqual(result["undefinedReplicas"], 100)
            self.assertEqual(result["totals"][arm]["costPerAcceptedMicroUsd"], "undefined")

    def test_bootstrap_retains_paired_tasks_and_reports_undefined_draws(self):
        doc = epoch(2)
        for i, row in enumerate(doc["attempts"]):
            row["costMicroUsd"] = 1 + (i % 40) // 5
        self.assertEqual(grader.grade(doc)["interval90"], [1, 1])
        for row in doc["attempts"][1:40]:
            row["changed"] = True
        result = grader.grade(doc)
        self.assertTrue(0 < result["undefinedReplicas"] < 100)
        self.assertEqual(result, grader.grade(doc))
