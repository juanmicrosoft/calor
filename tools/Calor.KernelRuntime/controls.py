"""Synthetic controls only. Never read a registered kernel or suite."""

from pathlib import Path
import sys
import tempfile

from observe import observe, summarize

SOURCE = """module Example Example block
  module ExampleModule partial
    func Echo (int:value | (# >= 0)) → int
      !
      => (result == value)
      if value == 5
        return 6
      return value

    func Count (int:stride) → int
      !
      var int:n = 0
      for i from 1 to 3 step stride
        set n n + 1
      return n
"""


def controls(stage, root):
    source = root / "Example.calr"
    source.write_text(SOURCE)
    tests = root / "tests"
    (tests / "shims").mkdir(parents=True)
    (tests / "shims/TestShim.calor.cs").write_text("global using static Example.ExampleModule;")
    for body, guard, alone, failed in [
        ("Assert.Equal(4, Echo(4));", False, False, 0),
        ("Assert.Throws<ArgumentOutOfRangeException>(() => Echo(-1));", True, None, 0),
        ("Assert.Throws<Calor.Runtime.ContractViolationException>(() => Echo(5));", True, None, 0),
        ("Echo(5);", True, None, 1),
        ("Count(0);", False, True, 1),
    ]:
        (tests / "Control.cs").write_text(
            "using Xunit; public class Control { [Fact] public void Run() { " + body + " } }")
        row = observe(stage, source, tests, 1)
        assert row["status"] == "complete" and row["runtimeGuard"] is guard, row
        assert row["testAlone"] is alone and row["failed"] == failed, row

    source.write_text("not a module")
    row = observe(stage, source, tests, 1)
    assert row["status"] == "compiler-errors" and row["runtimeGuard"] is row["testAlone"] is None, row
    (root / "signal").write_bytes(b"LG")
    assert summarize(root, None, 1) == {"status": "timeout", "runtimeGuard": True, "testAlone": None}
    (root / "results").mkdir()
    (root / "results/run.trx").write_text(
        '<TestRun><ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0"/>'
        '</ResultSummary></TestRun>')
    (root / "signal").write_bytes(b"L")
    assert summarize(root, 0, 2)["runtimeGuard"] is None
    assert summarize(root, 1, 1)["testAlone"] is None
    (root / "signal").unlink()
    assert summarize(root, 0, 1)["runtimeGuard"] is None


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as directory:
        controls(Path(sys.argv[1]), Path(directory))
    print("Synthetic controls passed")
