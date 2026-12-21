"""Use the unchanged compiler/counter and a real final assembly; no pilot claims."""

import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

import artifact_evidence as evidence


ROOT = Path(__file__).resolve().parents[1]
HOST = ROOT / "tools/Calor.ProofInventory/bin/Release/net10.0"
SOURCE = """module Evidence Control
  func Identity public (int:x) → int
    !
    => result == x
    return x
  func Increment public (int:x) → int
    !
    return x + 1
  func Length public (string:value) → int
    !
    => result == value.Length
    return value.Length
"""


class RealArtifactTests(unittest.TestCase):
    def test_real_build_inventory_packet_and_artifact_pair(self):
        self.assertTrue((HOST / "Calor.ProofInventory.dll").is_file(), "Build the Release inventory host first")
        with tempfile.TemporaryDirectory(prefix="calor-artifact-control-") as directory:
            root = Path(directory).resolve()
            shutil.copytree(HOST, root / "toolchain")
            for name in ("source", "spec", "acceptance", ".calor"):
                (root / name).mkdir()
            (root / "source/identity.calr").write_text(SOURCE)
            (root / "spec/requirements.txt").write_text("Identity returns its argument, including integer bounds.\n")
            (root / ".calor/obligations.json").write_text(
                json.dumps(dict(protectedPaths=["spec/", "acceptance/"], trustRoots="unlocked")))
            (root / "control.csproj").write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
                '<TargetFramework>net10.0</TargetFramework><EnableDefaultCompileItems>false</EnableDefaultCompileItems>'
                '<OutputType>Exe</OutputType></PropertyGroup><ItemGroup><Compile Include="source/*.g.cs"/>'
                '<Compile Include="acceptance/Runner.cs"/>'
                '<Reference Include="Calor.Runtime"><HintPath>toolchain/Calor.Runtime.dll</HintPath></Reference>'
                '</ItemGroup></Project>')
            (root / "acceptance/cases.json").write_text(json.dumps([-2147483648, -1, 0, 1, 2147483647]))
            (root / "acceptance/Runner.cs").write_text("""
using System;
using System.Linq;
using System.Reflection;
class Runner
{
    static object Call(string name, object value) => typeof(Runner).Assembly.GetTypes()
        .SelectMany(t => t.GetMethods()).Single(m => m.Name == name).Invoke(null, new[] { value });
    static void Main()
    {
        foreach (var value in new[] { int.MinValue, -1, 0, 1, int.MaxValue })
            if ((int)Call("Identity", value) != value) throw new Exception("integer translation");
        if ((int)Call("Increment", int.MaxValue - 1) != int.MaxValue) throw new Exception("addition");
        try { Call("Increment", int.MaxValue); throw new Exception("overflow was unchecked"); }
        catch (TargetInvocationException e) when (e.InnerException is OverflowException) { }
        foreach (var value in new[] { "", "a", "\\U0001F600", "e\\u0301", "\\0" })
            if ((int)Call("Length", value) != value.Length) throw new Exception("UTF-16 library semantics");
    }
}
""")

            def run(*command):
                result = subprocess.run(command, cwd=root, text=True, capture_output=True, timeout=120)
                self.assertEqual(0, result.returncode, result.stdout + result.stderr)
                return result.stdout.strip()

            run("git", "init", "--quiet")
            run("git", "add", "source", "spec", "acceptance", ".calor", "control.csproj")
            run("git", "-c", "user.name=Control", "-c", "user.email=control@example.invalid",
                "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "engineering fixture")
            revision = run("git", "rev-parse", "HEAD")
            run("dotnet", "toolchain/calor.dll", "-i", "source/identity.calr", "--verify", "--cache")
            run("dotnet", "build", "control.csproj", "-c", "Release", "-o", "published",
                "-v", "quiet", "-nodeReuse:false", "-p:UseSharedCompilation=false")
            run("dotnet", "published/control.dll")
            state_path = root / "source/.calor-build-state.json"
            state = json.loads(state_path.read_text())
            self.assertTrue(state["files"] or state.get("validatedOutputs"), state)
            source_key = next(iter(state["files"] or state["validatedOutputs"]))
            config = dict(schemaVersion=1, sourceRevision=revision, baselineRef=revision,
                          compiler="toolchain/calor.dll", counter="toolchain/Calor.ProofInventory.dll",
                          inputs=[
                              dict(role="source", path="source/identity.calr"),
                              dict(role="spec", path="spec"),
                              dict(role="spec", path=".calor/obligations.json"),
                              dict(role="validation-input", path="acceptance"),
                              dict(role="build", path="control.csproj"),
                              dict(role="dependency", path="obj/project.assets.json"),
                              dict(role="toolchain", path="toolchain"),
                              dict(role="generated", path="source/identity.g.cs"),
                              dict(role="build-state", path="source/.calor-build-state.json"),
                              dict(role="artifact", path="published")],
                          outputs=[dict(source="source/identity.calr", generated="source/identity.g.cs",
                                        state="source/.calor-build-state.json", key=source_key)],
                          buildOptions=dict(configuration="Release", contractMode="debug", verify=True),
                          target=dict(tfm="net10.0", runtime="local-control"),
                          assumptions=[".NET integer semantics; trusted compiler/runtime/controlled build host"])
            path = root / "capture.json"
            path.write_text(json.dumps(config))
            record = evidence.capture(root, path, root / "evidence")
            report = evidence.check_identity(root, root / "evidence", record["candidate"])
            self.assertEqual("unlocked", report["trustRoots"]["state"])
            self.assertGreater(report["counts"]["status"]["proven"], 0)
            self.assertTrue((root / "published/control.dll").is_file())
            (root / "published/control.dll").write_bytes(b"mismatched installed assembly")
            with self.assertRaisesRegex(ValueError, "Stale input"):
                evidence.check_identity(root, root / "evidence", record["candidate"])


if __name__ == "__main__":
    unittest.main()
