"""Exercise the actual utility MSBuild emergency guard without rewriting source."""

import hashlib
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]
UTILITY = Path("tools/calor-allowlist-audit")


class EmergencyGenerationTests(unittest.TestCase):
    def test_compile_and_clean_refuse_active_fork_without_touching_generated_source(self):
        with tempfile.TemporaryDirectory(prefix="allowlist-emergency-") as directory:
            root = Path(directory)
            project = root / UTILITY
            project.mkdir(parents=True)
            shutil.copyfile(ROOT / UTILITY / "CalorAllowlistAudit.csproj",
                            project / "CalorAllowlistAudit.csproj")
            shutil.copyfile(ROOT / UTILITY / "allowlist-audit.calr",
                            project / "allowlist-audit.calr")
            sdk = root / "src/Calor.Sdk/Sdk"
            sdk.mkdir(parents=True)
            shutil.copyfile(ROOT / "src/Calor.Sdk/Sdk/Sdk.targets", sdk / "Sdk.targets")
            marker = project / ".calor/emergency-csharp.json"
            marker.parent.mkdir()
            marker.write_text('{"authority":"emergency-fork"}\n')
            generated = project / "obj/calor/allowlist-audit.g.cs"
            generated.parent.mkdir(parents=True)
            generated.write_bytes(b"// preserved emergency diagnostic repair\n")
            expected = hashlib.sha256(generated.read_bytes()).hexdigest()

            for target in ("CompileCalorFiles", "CleanCalorFiles"):
                with self.subTest(target=target):
                    result = subprocess.run(
                        ["dotnet", "msbuild", "CalorAllowlistAudit.csproj",
                         f"-target:{target}", "-nologo", "-verbosity:quiet",
                         "-property:_CalorCompileCalorDependsOn=",
                         "-nodeReuse:false"],
                        cwd=project, text=True, capture_output=True, timeout=60)
                    self.assertNotEqual(0, result.returncode, result.stdout + result.stderr)
                    self.assertIn("Emergency C# authority is active.",
                                  result.stdout + result.stderr)
                    self.assertEqual(expected, hashlib.sha256(generated.read_bytes()).hexdigest())

            marker.unlink()
            result = subprocess.run(
                ["dotnet", "msbuild", "CalorAllowlistAudit.csproj",
                 "-target:RejectEmergencyCSharpRegeneration", "-nologo",
                 "-verbosity:quiet", "-nodeReuse:false"],
                cwd=project, text=True, capture_output=True, timeout=60)
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
