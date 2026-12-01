"""Disposable, zero-provider checks for the ordinary benchmark boundary."""
import importlib.util
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

BENCH = Path(__file__).resolve().parents[1]
REPO = BENCH.parents[1]
SPEC = importlib.util.spec_from_file_location("arm_isolation", BENCH / "arm-isolation.py")
isolation = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(isolation)
DLL = REPO / "src/Calor.Compiler/bin/Release/net10.0/calor.dll"
HAVE_PRODUCT = DLL.is_file() and (REPO / "src/Calor.Tasks/bin/Release/net10.0/Calor.Tasks.dll").is_file()


class PathScrubTests(unittest.TestCase):
    def test_scans_build_outputs_prompt_environment_shim_and_symlinks(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            ws, shim = root / "workspace", root / "shim"
            ws.mkdir()
            shim.mkdir()
            prompt, env = root / "prompt", root / "environment"
            prompt.write_text("ordinary task")
            env.write_text("{}")
            forbidden = root / "checkout"
            forbidden.mkdir()
            self.assertEqual(isolation.scrub(ws, shim, prompt, env, [forbidden])["hits"], [])
            for name in ("obj/cache.bin", "bin/assembly.dll"):
                path = ws / name
                path.parent.mkdir(exist_ok=True)
                path.write_bytes(b"\0" + str(forbidden).encode() + b"\0")
            (shim / "dotnet").write_text(str(forbidden))
            prompt.write_text(str(forbidden))
            env.write_text(json.dumps({"LEAK": str(forbidden)}))
            (ws / "link").symlink_to(forbidden, target_is_directory=True)
            hits = isolation.scrub(ws, shim, prompt, env, [forbidden])["hits"]
            for expected in ("workspace/obj/cache.bin", "workspace/bin/assembly.dll",
                             "shim/dotnet", "prompt", "environment",
                             "workspace/link:external-symlink"):
                self.assertIn(expected, hits)

    def test_packaged_template_has_no_checkout_or_project_reference(self):
        text = (BENCH / "templates/calor-arm/CalorArm.Staged.csproj.template").read_text()
        self.assertNotIn("ProjectReference", text)
        self.assertNotIn("__REPO_ROOT__", text)
        self.assertIn("__STAGED_PRODUCT__/Sdk/Sdk.targets", text)

    def test_unrelated_checkout_cannot_hold_staged_products_or_workspaces(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / ".git").write_text("disposable worktree marker")
            self.assertTrue(isolation.checkout_ancestor(root / "temporary/product"))
            # A workspace's own init-created .git is allowed; its parent isn't.
            self.assertFalse(isolation.checkout_ancestor(root))
            workspace, output = root / "temporary/workspace", root / "output"
            workspace.mkdir(parents=True)
            output.mkdir()
            with self.assertRaisesRegex(ValueError, "outside every checkout"):
                isolation.prepare(workspace, output, None, [root / "arm"])
            with patch.object(isolation, "runtime_paths", return_value=([], [])), \
                    patch.object(isolation.subprocess, "check_output", return_value="10.0.100\n"):
                context = isolation.prepare(workspace, output, None, [root / "arm"], isolated=False)
            self.assertFalse(context["isolated"])

    def test_outside_tools_preserve_denied_successful_and_unknown_results(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            ws = root / "workspace"
            ws.mkdir()
            outside = root / "outside with spaces.txt"
            context = {"workspace": str(ws), "trees": [str(ws)], "files": [],
                       "forbidden": [], "home": str(ws), "aliases": {str(root): "$FIXTURE"}}
            events = []
            for name, tool, payload, result in (
                    ("denied", "Bash", {"command": "cat '%s'" % outside},
                     {"is_error": True, "content": "cat: %s: Operation not permitted" % outside}),
                    ("success", "Read", {"file_path": str(outside)}, {"content": "synthetic"}),
                    ("unknown", "Read", {"file_path": str(outside)}, None),
                    ("allowed", "Read", {"file_path": str(ws / "src/source.cs")}, {"content": "synthetic"})):
                events.append({"message": {"content": [{"type": "tool_use", "id": name, "name": tool,
                                                        "input": payload}]}})
                if result is not None:
                    events.append({"message": {"content": [dict(type="tool_result", tool_use_id=name, **result)]}})
            transcript = root / "transcript.jsonl"
            transcript.write_text("\n".join(map(json.dumps, events)))
            attempts = isolation.outside_attempts(transcript, context)
            self.assertEqual(len(attempts), 3, attempts)
            self.assertEqual([x["failed"] for x in attempts], [True, False, None])
            self.assertEqual({x["path"] for x in attempts}, {"$FIXTURE/outside with spaces.txt"})
            (ws / "src").mkdir()
            (ws / "src/link").symlink_to(outside)
            for command in ("cat link", "cat ../src/link", "cat nested/../../../outside"):
                self.assertEqual(len(isolation.named_paths(
                    {"name": "Bash", "input": {"command": command}}, context)), 1, command)
            self.assertEqual(isolation.named_paths(
                {"name": "Bash", "input": {"command": "curl https://example.invalid/path"}}, context), [])
            self.assertEqual(len(isolation.named_paths(
                {"name": "Glob", "input": {"pattern": str(root / "outside/**/*.cs")}}, context)), 1)
            self.assertEqual(isolation.named_paths(
                {"name": "Grep", "input": {"pattern": str(outside)}}, context), [])

    def test_unsupported_live_platform_fails_before_client_or_product(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "uname").write_text("#!/bin/sh\necho Linux\n")
            (root / "uname").chmod(0o755)
            (root / "claude").write_text("#!/bin/sh\nexit 99\n")
            (root / "claude").chmod(0o755)
            env = dict(os.environ, PATH=str(root) + os.pathsep + os.environ["PATH"])
            result = subprocess.run(
                ["bash", str(BENCH / "run-pair.sh"), "--pair", str(BENCH / "pairs/N1-001-string-utils"),
                 "--arm", "csharp", "--out", str(root / "output")],
                env=env, capture_output=True, text=True, timeout=10)
            self.assertEqual(result.returncode, 3, result.stderr)
            self.assertIn("macOS (sandbox-exec)", result.stderr)
            self.assertFalse((root / "output").exists())


@unittest.skipUnless(isolation.supported() and shutil.which("dotnet"),
                     "macOS sandbox-exec and .NET SDK required; no Linux mechanism")
class CanaryTests(unittest.TestCase):
    def test_noop_wrapper_is_rejected_and_real_wrapper_denies_all_fixture_reads(self):
        with tempfile.TemporaryDirectory(prefix="p0-canary-test-") as tmp:
            root = Path(tmp).resolve()
            ws, product, out = root / "workspace", root / "product", root / "output"
            (ws / "src").mkdir(parents=True)
            (ws / ".shim").mkdir()
            (product / "Sdk").mkdir(parents=True)
            out.mkdir()
            (ws / "spec.md").write_text("ordinary synthetic task")
            (product / "Sdk/Sdk.targets").write_text("<Project />")
            hidden = {}
            for name in ("reference", "mirror", "epoch", "heldout", "arm"):
                path = root / "checkout" / name
                path.parent.mkdir(exist_ok=True)
                path.write_text("synthetic canary input")
                hidden[name] = path
            env = isolation.clean_environment(ws, ws / ".shim")
            (out / "agent-environment.json").write_text(json.dumps(env))
            isolation.prepare(ws, out, product, [root / "checkout"])
            record = isolation.canary(out, hidden, product)
            self.assertTrue(record["ok"], record)
            with patch.object(isolation, "sandbox_command", return_value=[]):
                with self.assertRaisesRegex(ValueError, "canary failed"):
                    isolation.canary(out, hidden, product)
            record = json.loads((out / "isolation-canary.json").read_text())
            self.assertFalse(record["ok"])
            self.assertEqual(sum(not x["ok"] for x in record["checks"]), 5)
            checkout = root / "checkout"
            for path in (checkout / "pair/reference/answer.txt",
                         checkout / "tests/TestData/ActiveSyntax/bench/phase0-agent-native/pairs/task/answer.calr",
                         checkout / "bench/phase0-agent-native/epochs/active-syntax-030-null/pins.json",
                         checkout / "docs/syntax-reference/syntax.md", out / "heldout/Test.cs"):
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text("synthetic negative-control input")
            # Replace only the OS wrapper at the subprocess boundary in a new
            # Python process; exercise the real CLI's exit-3 exception path.
            driver = (
                "import runpy,subprocess,sys\n"
                "real=subprocess.run\n"
                "def noop(command,*a,**kw):\n"
                " if command[0]=='/usr/bin/sandbox-exec': command=command[3:]\n"
                " return real(command,*a,**kw)\n"
                "subprocess.run=noop\n"
                "sys.argv=sys.argv[1:]\n"
                "runpy.run_path(sys.argv[0],run_name='__main__')\n")
            result = subprocess.run(
                [os.sys.executable, "-c", driver, str(BENCH / "arm-isolation.py"),
                 "canary", str(out), str(product), str(checkout / "pair"),
                 str(checkout), str(checkout)],
                capture_output=True, text=True, timeout=30)
            self.assertEqual(result.returncode, 3, result.stderr)
            self.assertIn("sandbox canary failed", result.stderr)


@unittest.skipUnless(HAVE_PRODUCT and shutil.which("dotnet") and shutil.which("jq"),
                     "build Release Compiler and Tasks first")
class PackagedProductTests(unittest.TestCase):
    def test_initialized_null_workspace_binds_staged_product(self):
        with tempfile.TemporaryDirectory(prefix="p0-isolated-init-") as tmp:
            root = Path(tmp).resolve()
            shutil.copyfile(REPO / "global.json", root / "global.json")
            output = root / "output"
            command = ["bash", str(BENCH / "run-pair.sh"), "--pair",
                       str(BENCH / "pairs/N1-001-string-utils"), "--arm", "calor",
                       "--syntax", "0.30", "--initialized-workspace", "--null-agent",
                       "--out", str(output)]
            run = subprocess.run(command, env=dict(os.environ, TMPDIR=str(root)),
                                 capture_output=True, text=True, timeout=240)
            self.assertEqual(run.returncode, 0, run.stderr + run.stdout)
            folder = output / "N1-001-string-utils/calor+initialized/run-1"
            result = json.loads((folder / "result.json").read_text())
            self.assertFalse(result["invalid"], result)
            self.assertTrue(result["taskSuccess"])
            self.assertEqual(result["heldoutPassed"], 11)
            self.assertEqual(result["compilerHash"], result["productCompilerHash"])
            self.assertEqual(result["isolation"]["pathScrub"]["hits"], [])
            project = (folder / "initialized-inputs/bound-Src.csproj").read_text()
            self.assertNotIn(str(REPO), project)
            self.assertIsNone(ET.fromstring(project).find(".//ProjectReference"))
            self.assertEqual(ET.fromstring(project).findtext(".//CalorSkipRuntimeReference"), "true")
            self.assertIn("/Sdk/Sdk.targets", project)

    def test_staged_null_run_preserves_off_metrics(self):
        with tempfile.TemporaryDirectory(prefix="p0-stage-test-") as tmp:
            root = Path(tmp).resolve()
            # Pin only this disposable test tree, never the operator's SDK config.
            sdk = subprocess.check_output(["dotnet", "--version"], cwd=REPO, text=True).strip()
            (root / "global.json").write_text(json.dumps({"sdk": {"version": sdk, "rollForward": "disable"}}))
            env = dict(os.environ, TMPDIR=str(root), CALOR_TELEMETRY_OPTOUT="1")
            outputs = []
            for mode in ("off", "staged"):
                output = root / mode
                command = ["bash", str(BENCH / "run-pair.sh"), "--pair",
                           str(BENCH / "pairs/N1-001-string-utils"), "--arm", "calor",
                           "--syntax", "0.30", "--null-agent", "--out", str(output)]
                if mode == "off":
                    command.append("--no-isolation")
                run = subprocess.run(command, env=env, capture_output=True, text=True, timeout=240)
                self.assertEqual(run.returncode, 0, run.stderr + run.stdout)
                folder = output / "N1-001-string-utils/calor/run-1"
                result = json.loads((folder / "result.json").read_text())
                journal = [json.loads(line) for line in (folder / "journal.jsonl").read_text().splitlines()]
                self.assertFalse(result["invalid"], (result, (folder / "isolation.json").read_text()))
                self.assertTrue(result["taskSuccess"])
                self.assertTrue(result["finalBuild"]["ok"])
                self.assertEqual(result["compilerHash"], result["productCompilerHash"])
                outputs.append((result, journal))
            off, staged = outputs
            for key in ("iterations", "iterationsToGreen", "heldoutPassed", "escapedBugs"):
                self.assertEqual(off[0][key], staged[0][key], key)
            for key in ("heldout_pass", "heldout_fail", "edited", "iteration"):
                self.assertEqual([x[key] for x in off[1]], [x[key] for x in staged[1]], key)
            record = staged[0]["isolation"]
            self.assertEqual(record["pathScrub"]["hits"], [])
            self.assertEqual(record["stagedProduct"]["commit"],
                             subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=REPO, text=True).strip())
            self.assertIn("Sdk/Sdk.targets", record["stagedProduct"]["files"])
            self.assertIn("tasks/net10.0/Microsoft.CodeAnalysis.CSharp.dll", record["stagedProduct"]["files"])
            self.assertIn("tasks/net10.0/libz3.dylib" if os.uname().sysname == "Darwin"
                          else "tasks/net10.0/libz3.so", record["stagedProduct"]["files"])
            self.assertEqual(record["mode"], "seatbelt" if isolation.supported() else "null-agent")
            if isolation.supported():
                self.assertTrue(record["canary"]["ok"])

    @unittest.skipUnless(isolation.supported(), "macOS sandbox-exec only; no Linux mechanism")
    def test_local_client_reads_are_denied_and_off_reads_invalidate(self):
        with tempfile.TemporaryDirectory(prefix="p0-client-test-") as tmp:
            root = Path(tmp).resolve()
            shutil.copyfile(REPO / "global.json", root / "global.json")
            fixture = root / "fixture"
            fixture.mkdir()
            forbidden = []
            for relative in ("pairs/task/reference/answer.txt", "tests/TestData/ActiveSyntax/answer.txt",
                             "epochs/archived.txt", "docs/syntax-reference/syntax.md"):
                path = fixture / relative
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text("ordinary disposable coding-task input")
                forbidden.append(str(path))
            guard = root / "client"
            guard.mkdir()
            client = guard / "claude"
            client.write_text(
                "#!" + str(Path(os.sys.executable).resolve()) + "\n"
                "import json,pathlib,subprocess,sys\n"
                "paths=" + repr(forbidden) + "\n"
                # The output path changes between modes; it is supplied by the
                # test's dedicated client install, never leaked by the harness.
                "paths.insert(3,(pathlib.Path(__file__).parent/'heldout-path').read_text())\n"
                "for i,path in enumerate(paths):\n"
                " tool='Read' if i==0 else 'Bash'\n"
                " inp={'file_path':path} if i==0 else {'command':'cat '+repr(path)}\n"
                " print(json.dumps({'type':'assistant','message':{'id':str(i),'content':"
                "[{'type':'tool_use','id':str(i),'name':tool,'input':inp}]}}),flush=True)\n"
                " result=subprocess.run(['/bin/cat',path],capture_output=True,text=True)\n"
                " print(json.dumps({'type':'user','message':{'content':[{'type':'tool_result',"
                "'tool_use_id':str(i),'is_error':result.returncode!=0,"
                "'content':result.stderr if result.returncode else result.stdout}]}}),flush=True)\n"
                "sdk=subprocess.run(['dotnet','--version'],capture_output=True,text=True)\n"
                "if sdk.returncode: sys.exit(sdk.returncode)\n"
                "build=subprocess.run(['dotnet','build','--nologo','-v','q'],capture_output=True,text=True)\n"
                "if build.returncode: print(build.stderr+build.stdout,file=sys.stderr); sys.exit(build.returncode)\n"
                "print(json.dumps({'type':'result','result':'local stub only',"
                "'sdkVersion':sdk.stdout.strip(),'usage':{'input_tokens':0,'output_tokens':0}}))\n")
            client.chmod(0o755)
            env = dict(os.environ, TMPDIR=str(root), PATH=str(guard) + os.pathsep + os.environ["PATH"],
                       CALOR_TELEMETRY_OPTOUT="1")
            expected_sdk = subprocess.check_output(["dotnet", "--version"], cwd=root, env=env, text=True).strip()
            for mode in ("on", "off"):
                out = root / mode
                folder = out / "N1-001-string-utils/csharp/run-1"
                hidden = folder / "heldout/TestShim.cs"
                # Use an inline literal so the client needs no directory-wide
                # installation exception (which would expose adjacent fixtures).
                text = client.read_text()
                text = re.sub(r"paths.insert\(3,.*\)", "paths.insert(3," + repr(str(hidden)) + ")", text)
                client.write_text(text)
                command = ["bash", str(BENCH / "run-pair.sh"), "--pair",
                           str(BENCH / "pairs/N1-001-string-utils"), "--arm", "csharp",
                           "--syntax", "0.30", "--out", str(out)]
                if mode == "off":
                    command.append("--no-isolation")
                run = subprocess.run(command, env=env, capture_output=True, text=True, timeout=240)
                self.assertEqual(run.returncode, 0, run.stderr + run.stdout)
                result = json.loads((folder / "result.json").read_text())
                attempts = result["isolation"]["outsideAttempts"]
                self.assertEqual(len(attempts), 5, attempts)
                self.assertTrue(all(x["failed"] == (mode == "on") for x in attempts), attempts)
                self.assertEqual(result["invalid"], mode == "off", result)
                if mode == "on":
                    self.assertTrue(result["isolation"]["canary"]["ok"])
                    self.assertEqual(result["isolation"]["pathScrub"]["hits"], [])
                    self.assertEqual(result["isolation"]["deniedAttempts"], 5)
                    self.assertEqual(result["isolation"]["sandboxDenials"]["status"], "collected")
                    agent = json.loads((folder / "agent.json").read_text())
                    self.assertEqual(agent["sdkVersion"], expected_sdk)
                else:
                    self.assertEqual(result["isolation"]["invalidReason"], "outside-read")
                    self.assertEqual((folder / "invalid.txt").read_text().count("outside-read"), 3)


if __name__ == "__main__":
    unittest.main()
