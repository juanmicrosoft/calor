import json
from pathlib import Path
import subprocess
import tempfile
import unittest

from check_legacy_dialects import check, REGISTRY


class LegacyDialectTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)
        self.git("init", "--quiet")
        self.write("old/input.calr", "§M")
        self.write("no-copy.calr", "§/M")
        self.write("future.calr", "module Future\n// See §4.5 or bare §.")
        metadata = {"dialect": "pre-0.30", "class": "frozen-evidence", "reason": "Fixture."}
        self.write(REGISTRY, json.dumps({
            "originalPaths": ["old/input.calr"], "legacyDialects": [
                {**metadata, "originalPrefix": "old/"},
                {**metadata, "paths": ["no-copy.calr"]},
                {**metadata, "dialect": "0.30", "paths": ["future.calr"]},
            ]}))
        self.git("add", ".")

    def git(self, *args):
        subprocess.run(["git", *args], cwd=self.root, check=True, capture_output=True)

    def write(self, name, text):
        path = self.root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")

    def test_explicit_current_dialect_accepts_marker_free_frozen_source(self):
        self.write("untracked.calr", "§M")
        self.assertIn("2 of 3 tracked", check(self.root))

    def test_unlisted_file_is_rejected_even_beside_a_registered_original(self):
        self.write("old/new.calr", "§É")
        self.git("add", "old/new.calr")
        with self.assertRaisesRegex(ValueError, "unlisted retired marker: old/new.calr"):
            check(self.root)

    def test_deleted_listed_file_is_rejected(self):
        self.git("rm", "--cached", "--quiet", "no-copy.calr")
        (self.root / "no-copy.calr").unlink()
        with self.assertRaisesRegex(ValueError, "missing legacy path: no-copy.calr"):
            check(self.root)

    def test_converting_an_original_in_place_is_rejected(self):
        self.write("old/input.calr", "module Rewritten")
        with self.assertRaisesRegex(ValueError, "marker disagrees with pre-0.30: old/input.calr"):
            check(self.root)


if __name__ == "__main__":
    unittest.main()
