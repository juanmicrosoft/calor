#!/usr/bin/env python3
"""Tests for scripts/manifest_counts.py: fragment loading, exact sums, and folding."""

from __future__ import annotations

import json
import shutil
import tempfile
import unittest
from pathlib import Path

import manifest_counts

REPO_ROOT = Path(__file__).resolve().parent.parent
A = "tests/A.Tests/A.Tests.csproj"
B = "tests/B.Tests/B.Tests.csproj"


class ManifestCountsTests(unittest.TestCase):
    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp())
        self.addCleanup(shutil.rmtree, self.root)
        self.manifest = self.root / "test-manifest.json"
        self.manifest.write_text(
            json.dumps({"projects": [
                {"path": A, "expectedTotal": 10, "expectedSkipped": 0, "note": "A — keeps its bytes"},
                {"path": B, "expectedTotal": 10, "expectedSkipped": 1},
            ]}, indent=2, ensure_ascii=False),
            encoding="utf-8",
        )
        self.fragments = manifest_counts.fragment_dir(self.manifest)

    def fragment(self, name: str, value: object) -> Path:
        self.fragments.mkdir(exist_ok=True)
        path = self.fragments / name
        path.write_text(value if isinstance(value, str) else json.dumps(value), encoding="utf-8")
        return path

    def test_no_fragment_directory_means_the_manifest_totals(self) -> None:
        self.assertEqual(manifest_counts.effective_totals(self.manifest), ({A: 10, B: 10}, []))

    def test_fragments_sum_per_project_and_the_readme_is_not_a_fragment(self) -> None:
        self.fragment("README.md", "about\n")
        self.fragment("one.json", {"project": A, "totalDelta": 3, "note": "three more"})
        self.fragment("two.json", {"project": A, "totalDelta": -1, "note": "one removed"})
        self.fragment("three.json", {"project": B, "totalDelta": 5, "note": "five more"})
        self.assertEqual(manifest_counts.effective_totals(self.manifest), ({A: 12, B: 15}, []))
        self.assertEqual(manifest_counts.expected_total(self.manifest, B), 15)

    def test_every_malformed_fragment_is_an_error(self) -> None:
        cases = {
            "not-json.json": "{",
            "extra-key.json": {"project": A, "totalDelta": 1, "note": "n", "expectedSkipped": 1},
            "missing-note.json": {"project": A, "totalDelta": 1},
            "empty-note.json": {"project": A, "totalDelta": 1, "note": " "},
            "zero.json": {"project": A, "totalDelta": 0, "note": "n"},
            "bool.json": {"project": A, "totalDelta": True, "note": "n"},
            "text.json": {"project": A, "totalDelta": "1", "note": "n"},
            "unknown.json": {"project": "tests/C/C.csproj", "totalDelta": 1, "note": "n"},
            "list.json": [1],
            "stray.txt": "not a fragment",
        }
        for name, value in cases.items():
            with self.subTest(name):
                path = self.fragment(name, value)
                totals, errors = manifest_counts.effective_totals(self.manifest)
                self.assertEqual(len(errors), 1, errors)
                self.assertEqual(totals, {A: 10, B: 10})
                with self.assertRaises(ValueError):
                    manifest_counts.expected_total(self.manifest, A)
                path.unlink()

    def test_fold_moves_the_sum_into_the_manifest_and_changes_nothing_else(self) -> None:
        before = self.manifest.read_text(encoding="utf-8")
        self.fragment("README.md", "about\n")
        self.fragment("one.json", {"project": A, "totalDelta": 3, "note": "three more"})
        self.fragment("two.json", {"project": B, "totalDelta": -2, "note": "two removed"})
        self.assertEqual(manifest_counts.fold(self.manifest), [f"{A}: 10 -> 13", f"{B}: 10 -> 8"])
        after = self.manifest.read_text(encoding="utf-8")
        self.assertEqual(after, before.replace('"expectedTotal": 10', '"expectedTotal": 13', 1)
                         .replace('"expectedTotal": 10', '"expectedTotal": 8', 1))
        self.assertEqual(sorted(p.name for p in self.fragments.iterdir()), ["README.md"])
        self.assertEqual(manifest_counts.effective_totals(self.manifest), ({A: 13, B: 8}, []))

    def test_fold_refuses_malformed_fragments_and_writes_nothing(self) -> None:
        before = self.manifest.read_text(encoding="utf-8")
        good = self.fragment("one.json", {"project": A, "totalDelta": 3, "note": "three more"})
        self.fragment("bad.json", "{")
        with self.assertRaises(ValueError):
            manifest_counts.fold(self.manifest)
        self.assertEqual(self.manifest.read_text(encoding="utf-8"), before)
        self.assertTrue(good.is_file())

    def test_the_repository_fragments_are_well_formed(self) -> None:
        manifest = REPO_ROOT / "eng" / "test-manifest.json"
        totals, errors = manifest_counts.effective_totals(manifest)
        self.assertEqual(errors, [])
        self.assertTrue(all(isinstance(total, int) and total > 0 for total in totals.values()))

    def test_fold_keeps_every_other_byte_of_the_repository_manifest(self) -> None:
        source = REPO_ROOT / "eng" / "test-manifest.json"
        copy = self.root / "repo-manifest.json"
        shutil.copyfile(source, copy)
        data = json.loads(source.read_text(encoding="utf-8"))
        fragments = manifest_counts.fragment_dir(copy)
        fragments.mkdir()
        for index, item in enumerate(data["projects"]):
            (fragments / f"{index}.json").write_text(
                json.dumps({"project": item["path"], "totalDelta": index + 1, "note": "fold test"}), encoding="utf-8")
        manifest_counts.fold(copy)
        folded = json.loads(copy.read_text(encoding="utf-8"))
        for index, (old, new) in enumerate(zip(data["projects"], folded["projects"])):
            self.assertEqual(new["expectedTotal"], old["expectedTotal"] + index + 1)
            new["expectedTotal"] = old["expectedTotal"]
        self.assertEqual(folded, data)


if __name__ == "__main__":
    unittest.main()
