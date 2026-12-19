"""Check enumeration only: never compile or execute a generated mutant."""

from collections import Counter
from hashlib import sha256
import json
from pathlib import Path
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]
PROJECT = ROOT / "tools/Calor.KernelMutations"
HOST = PROJECT / "bin/Release/net10.0/Calor.KernelMutations.dll"
BENCH = ROOT / "bench/proof-yield"


def generate(*args, status=0):
    result = subprocess.run(["dotnet", HOST, *args], cwd=ROOT, capture_output=True)
    if result.returncode != status:
        raise AssertionError((result.returncode, result.stderr, result.stdout[:400]))
    return result.stdout


def replay(source, row):
    e = row["edit"]
    assert sha256(source).hexdigest() == e["sourceSha256"]
    assert source[e["callableStart"]:].startswith(b"func " + e["function"].encode())
    assert e["callableStart"] < e["start"] < e["end"] <= len(source)
    result = source[:e["start"]] + e["replacement"].encode() + source[e["end"]:]
    assert sha256(result).hexdigest() == row["mutantSha256"]
    return result


class KernelMutations(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        subprocess.run(["dotnet", "build", PROJECT, "-c", "Release", "--nologo",
                        "-p:RestoreLockedMode=true"], cwd=ROOT, check=True)

    def fixture(self, text, status=0):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "fixture.calr.txt"
            source = text.encode()
            path.write_bytes(source)
            data = json.loads(generate("--source", path, status=status))
            self.assertEqual(source, path.read_bytes())
            self.assertFalse(data["seeded"])
            for row in data["generated"]:
                if row["edit"]["reason"] is None:
                    replay(source, row)
            return data

    def test_frozen_reproducible_replay(self):
        inputs = {i["logicalPath"]: i for i in json.loads((BENCH / "manifest.json").read_bytes())["files"]
                  if i["layer"] == "hand" and i["stratum"] == "kernel"}
        originals = {name: (BENCH / i["path"]).read_bytes() for name, i in inputs.items()}
        raw = generate()
        self.assertEqual(raw, generate())
        data = json.loads(raw)
        self.assertEqual(len(inputs), 11)
        self.assertEqual([f["logicalPath"] for f in data["files"]], sorted(inputs))
        self.assertEqual(sum(f["functionCount"] for f in data["files"]), 73)
        for name, i in inputs.items():
            self.assertEqual(sha256(originals[name]).hexdigest(), i["sha256"])
            self.assertEqual(originals[name], (BENCH / i["path"]).read_bytes())
        self.assertEqual(data["unproduced"], 0)
        self.assertEqual(data["produced"], len(data["generated"]))
        edits = [r["edit"] for r in data["generated"]]
        keys = [(e["logicalPath"], e["callableStart"], e["start"], e["end"],
                 e["family"], e["replacement"], e["variant"]) for e in edits]
        self.assertEqual(keys, sorted(set(keys)))
        self.assertEqual(Counter(e["family"] for e in edits),
                         dict(integer=352, boundary=80, arithmetic=420, swap=109, branch=124))
        for row in data["generated"]:
            e = row["edit"]
            self.assertIsNone(e["provenance"])
            replay(originals[e["logicalPath"]], row)
        expected = {"QuoteWithSurcharge": ("total > cap", "total > (cap + 10)"),
                    "AwardWithFloor": ("total < minPoints", "(total + 10) < minPoints"),
                    "GrantRequests": ("requested > maxAllowed", "requested > (maxAllowed + 5)")}
        self.assertEqual(len(data["seeded"]), 3)
        for row in data["seeded"]:
            e = row["edit"]
            old, new = expected.pop(e["function"])
            original = originals[e["logicalPath"]]
            self.assertEqual(replay(original, row), original.replace(old.encode(), new.encode(), 1))
            p = e["provenance"]
            starter = (ROOT / p["path"]).read_bytes()
            self.assertEqual(sha256(starter).hexdigest(), p["sha256"])
            self.assertIn(p["predicate"].encode(), starter)

    def test_changed_source_fails_before_emitting_any_rows(self):
        with tempfile.TemporaryDirectory() as directory:
            bench = Path(directory) / "bench/proof-yield"
            bench.mkdir(parents=True)
            manifest = (BENCH / "manifest.json").read_bytes()
            (bench / "manifest.json").write_bytes(manifest)
            first = min(i["path"] for i in json.loads(manifest)["files"]
                        if i["layer"] == "hand" and i["stratum"] == "kernel")
            (bench / first).parent.mkdir(parents=True)
            (bench / first).write_bytes((BENCH / first).read_bytes() + b"\n")
            result = subprocess.run(["dotnet", HOST], cwd=directory, capture_output=True)
            self.assertEqual(result.returncode, 1)
            self.assertIn(b"Source hash mismatch", result.stderr)
            self.assertFalse(result.stdout)

    def test_body_only_signed_literals_and_complete_operands(self):
        data = self.fixture("""module Example
  func Helper private (int:x, int:y, int:z) → int
    return ((x - y) / (z - -1))
  func Shift public (int:x | (# > 123)) → int
    !
    => result >= 99
    return x << -(2)
  func Limit private () → long
    return -9223372036854775808L
  func Loop private () → void
    for i from 0 to 4
      invariant i >= 0
      let int:k = i
""")
        edits = [r["edit"] for r in data["generated"]]
        self.assertEqual(Counter(e["replacement"] for e in edits if e["family"] == "integer"),
                         Counter(["0", "-2", "-1", "-3", "-9223372036854775809L",
                                  "-9223372036854775807L", "-1", "1", "3", "5"]))
        self.assertFalse(any(e["family"] == "boundary" for e in edits))
        self.assertEqual({e["replacement"] for e in edits if e["family"] == "swap"},
                         {"y - x", "-1 - z", "(z - -1) / (x - y)", "-(2) << x"})

    def test_typed_addition_and_invalid_replacements(self):
        data = self.fixture("""module Example
  func Join private (string:a, string:b) → string
    return a + b
  func Difference private (int:a, int:b, int:c) → int
    return a - b - c
  func Sum private (int:a, int:b) → int
    return a + b
""")
        edits = [r["edit"] for r in data["generated"]]
        self.assertEqual({e["replacement"] for e in edits if e["family"] == "swap"},
                         {"b + a", "b - a", "c - (a - b)"})
        self.assertEqual({e["replacement"] for e in edits if e["function"] == "Join"
                          and e["family"] == "arithmetic"}, {"-", "*", "/", "%"})

    def test_branch_arms_duplicates_and_byte_offsets(self):
        source = """\ufeffmodule Example
  func Choose private (int:n) → string
    if n < 0
      return "é"
    else if n > 1
      return "é"
    else
      if n == 1
        return "one"
      return "zero"
""".replace("\n", "\r\n")
        data = self.fixture(source)
        branches = [r for r in data["generated"] if r["edit"]["family"] == "branch"]
        self.assertEqual(len(branches), 6)
        outer = {r["edit"]["variant"]: r for r in branches[:4]}
        self.assertEqual(outer["arm-2"]["duplicateOf"], outer["arm-1"]["id"])
        self.assertEqual(outer["arm-1"]["edit"]["replacement"], '    return "é"\r\n')
        self.assertEqual(outer["arm-3"]["edit"]["replacement"],
                         '    if n == 1\r\n      return "one"\r\n    return "zero"\r\n')
        self.assertEqual(replay(source.encode(), outer["remove"]), source.split("    if")[0].encode())

    def test_ambiguous_addition_is_not_silently_excluded(self):
        data = self.fixture("""module Example
  func Unknown private (object:a, object:b) → object
    return a + b
""", status=2)
        self.assertEqual((data["produced"], data["unproduced"]), (4, 1))
        row, = [r for r in data["generated"] if r["edit"]["reason"]]
        self.assertIn("Unresolved addition type", row["edit"]["reason"])
        self.assertIsNone(row["mutantSha256"])


if __name__ == "__main__":
    unittest.main()
