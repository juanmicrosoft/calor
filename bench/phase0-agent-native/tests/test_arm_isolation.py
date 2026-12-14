"""Disposable, zero-provider checks for the ordinary benchmark boundary."""
import importlib.util
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
from unittest.mock import patch
import urllib.error
import urllib.request
import xml.etree.ElementTree as ET

BENCH = Path(__file__).resolve().parents[1]
REPO = BENCH.parents[1]
SPEC = importlib.util.spec_from_file_location("arm_isolation", BENCH / "arm-isolation.py")
isolation = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(isolation)
DLL = REPO / "src/Calor.Compiler/bin/Release/net10.0/calor.dll"
HAVE_PRODUCT = DLL.is_file() and (REPO / "src/Calor.Tasks/bin/Release/net10.0/Calor.Tasks.dll").is_file()


class PathScrubTests(unittest.TestCase):
    def test_scrub_covers_harness_and_selected_product_checkouts(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            ws, shim = root / "workspace", root / "shim"
            ws.mkdir()
            shim.mkdir()
            prompt, environment = root / "prompt", root / "environment"
            prompt.write_text("synthetic task")
            environment.write_text("{}")
            checkouts = [root / "harness", root / "arm-a"]
            for checkout in checkouts:
                with self.subTest(checkout=checkout.name):
                    (ws / "output.dll").write_bytes(str(checkout).encode("utf-16le"))
                    self.assertEqual(isolation.scrub(ws, shim, prompt, environment, checkouts)["hits"],
                                     ["workspace/output.dll"])

    def test_staging_rejects_a_foreign_or_mismatched_cli_before_publishing(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            product = root / "product"
            compiler = product / "src/Calor.Compiler/bin/Release/net10.0/calor.dll"
            tasks = product / "src/Calor.Tasks/bin/Release/net10.0/calor.dll"
            compiler.parent.mkdir(parents=True)
            tasks.parent.mkdir(parents=True)
            compiler.write_bytes(b"selected CLI")
            tasks.write_bytes(b"different Tasks compiler")
            with self.assertRaisesRegex(ValueError, "must belong to the selected arm product"):
                isolation.stage_product(product, root / "foreign/calor.dll", root / "stage")
            with self.assertRaisesRegex(ValueError, "CLI and Tasks compiler images differ"):
                isolation.stage_product(product, compiler, root / "stage")
            self.assertFalse((root / "stage").exists())

    def test_failed_observer_records_a_bounded_stderr_tail(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            script, ready, errors = root / "observe.sh", root / "ready", root / "errors"
            script.write_text("printf 'x%.0s' $(seq 3000) >&2\necho >&2\necho 'cause: envelope missing' >&2\nexit 3\n")
            server = subprocess.Popen(
                ["python3", str(BENCH / "arm-isolation.py"), "observe", str(script), str(ready), str(errors)])
            try:
                for _ in range(100):
                    if ready.is_file() and ready.read_text():
                        break
                    time.sleep(0.1)
                body = json.dumps({"cmd": "build", "exit": 1, "latency": 5, "timestamp": "t"}).encode()
                request = urllib.request.Request(
                    "http://127.0.0.1:" + ready.read_text() + "/observe", data=body, method="POST")
                with self.assertRaises(urllib.error.HTTPError) as raised:
                    urllib.request.urlopen(request, timeout=30)
                with raised.exception as response:
                    self.assertEqual(response.code, 500)
                    self.assertNotIn(b"cause", response.read())
            finally:
                server.terminate()
                server.wait(timeout=30)
            lines = errors.read_text().splitlines()
            self.assertEqual(lines[0], "CalledProcessError: observer failed")
            self.assertEqual(lines[-1], "cause: envelope missing")
            self.assertEqual(len("\n".join(lines[1:])), isolation.OBSERVER_STDERR_TAIL - 1)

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
            outside.write_text("synthetic")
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
            self.assertTrue(all(x["exists"] for x in attempts), attempts)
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

    def test_heuristic_outside_read_flag_mode_keeps_only_existing_reads_invalid(self):
        probe = {"path": "/AGENTS.md", "failed": False, "exists": None}
        absent = {"path": "/.calor", "failed": False, "exists": False}
        denied = {"path": "/etc/shells", "failed": True, "exists": True}
        real = {"path": "/Users/x/checkout/reference.cs", "failed": False, "exists": True}
        verdict = isolation.outside_verdict
        self.assertEqual(verdict([probe, absent, denied], "invalidate"), {"invalid": True, "flagged": []})
        self.assertEqual(verdict([probe, absent, denied], "flag"), {"invalid": False, "flagged": [probe]})
        self.assertEqual(verdict([probe, real], "flag"), {"invalid": True, "flagged": []})
        self.assertEqual(verdict([absent, denied], "invalidate"), {"invalid": False, "flagged": []})
        # A bare temp root is flagged in flag mode; a path under it, or a denial, still invalidates.
        tmp_root = {"path": "/private/tmp", "failed": False, "exists": True}
        tmp_file = {"path": "/private/tmp/other-user/secret", "failed": False, "exists": True}
        self.assertEqual(verdict([tmp_root, probe], "flag"), {"invalid": False, "flagged": [tmp_root, probe]})
        self.assertTrue(verdict([tmp_root], "invalidate")["invalid"])
        self.assertTrue(verdict([tmp_file], "flag")["invalid"])
        self.assertTrue(verdict([tmp_root], "flag", [{"path": "/x"}])["invalid"])
        # A recorded Seatbelt denial invalidates in flag mode whatever the heuristic says.
        denial = [{"operation": "file-read-data", "path": "/private/etc/shells"}]
        self.assertEqual(verdict([], "flag", denial), {"invalid": True, "reason": "sandbox-denial", "flagged": []})
        self.assertEqual(verdict([probe], "flag", denial)["reason"], "sandbox-denial")
        with self.assertRaises(ValueError):
            verdict([], "ignore")

    def test_short_words_do_not_mangle_paths_and_missing_literals_are_marked(self):
        # Stage 1 c2 (#1770): heredoc words such as `n` and `c` were deleted
        # from every path, and a quoted sed script was read as a path.
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            ws = root / "calor-ws"
            (ws / "src").mkdir(parents=True)
            context = {"workspace": str(ws), "trees": [str(ws)], "files": ["/dev/null"],
                       "forbidden": [], "home": str(ws), "aliases": {}}
            command = ("cd %s/src; cat >> CsvRow.calr <<'EOF'\n  func n c (int:i) → int\n    1\n0\nEOF\n"
                       "sed -i '' -e :a -e '/^\\n*$/{$d;N;ba' -e '}' CsvRow.calr 2>/dev/null; "
                       "dotnet build 2>&1 | tail -15") % ws
            tool = {"type": "tool_use", "id": "c2", "name": "Bash", "input": {"command": command}}
            self.assertEqual([name for _, name in isolation.named_paths(tool, context)],
                             ["/^\\n*$/{$d;N;ba"])
            transcript = root / "transcript.jsonl"
            transcript.write_text("\n".join(map(json.dumps, (
                {"message": {"content": [tool]}},
                {"message": {"content": [{"type": "tool_result", "tool_use_id": "c2",
                                          "content": "Build succeeded."}]}}))))
            attempts = isolation.outside_attempts(transcript, context)
            self.assertEqual([(x["failed"], x["exists"]) for x in attempts], [(False, False)], attempts)

    def test_operators_glued_to_relative_words_do_not_make_absolute_paths(self):
        # Stage 1 c5 (#1770): shlex left `;` on `../.shim;`, so the word was not removed and the
        # absolute-path scan read `/.shim` out of the workspace's own `../.shim`.
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            ws, out = root / "calor-ws", root / "outside"
            (ws / "src").mkdir(parents=True)
            (ws / ".shim").mkdir()
            out.mkdir()
            (out / "secret.txt").write_text("synthetic")
            context = {"workspace": str(ws), "trees": [str(ws)], "files": ["/dev/null"],
                       "forbidden": [], "home": str(ws), "aliases": {}}
            c5 = ('dotnet build 2>&1 | grep -E "error|warn|Build succeeded" | head -20; '
                  "ls ../.shim; cat ../.shim/* 2>/dev/null | head -30")
            for command in (c5, "ls ../.shim; true", "ls ..;ls ../.shim&&true", "(ls ../.shim)"):
                self.assertEqual(isolation.path_spellings({"name": "Bash", "input": {"command": command}}, context),
                                 {}, command)
            cases = [(c5, []),
                     ("cat ../../outside/secret.txt;", [True]),
                     ("(cat ../../outside/secret.txt)", [True]),
                     ("cat ../../outside/nothing.txt&&true", [False]),
                     ("cat %s/secret.txt;" % out, [True]),
                     ("cat </dev/null >%s/secret.txt" % out, [True]),
                     ("cat %s/secret.txt 2>/dev/null|head -1" % out, [True])]
            events = []
            for index, (command, _) in enumerate(cases):
                events.append({"message": {"content": [{"type": "tool_use", "id": str(index), "name": "Bash",
                                                        "input": {"command": command}}]}})
                events.append({"message": {"content": [{"type": "tool_result", "tool_use_id": str(index),
                                                        "content": "ok"}]}})
            transcript = root / "transcript.jsonl"
            transcript.write_text("\n".join(map(json.dumps, events)))
            attempts = isolation.outside_attempts(transcript, context)
            self.assertEqual([[x["exists"] for x in attempts if x["toolUseId"] == str(i)] for i in range(len(cases))],
                             [case[1] for case in cases], attempts)

    def test_quoted_literals_need_paired_quote_marks(self):
        # Stage 1 c3 (#1770): in a quoted here-document of XML documentation, the closing
        # quote of name="units" and the opening quote of name="cap" were read as one literal.
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            ws, out = root / "calor-ws", root / "outside"
            (ws / "src").mkdir(parents=True)
            out.mkdir()
            (out / "secret file.txt").write_text("synthetic")
            secret = out / "secret file.txt"
            # Live contexts allow the root directory itself, which `///` resolves to.
            context = {"workspace": str(ws), "trees": [str(ws)], "files": ["/", "/dev/null"],
                       "forbidden": [], "home": str(ws), "aliases": {}}
            c3 = ("cd %s/src; cat > Billing.cs <<'EOF'\n"
                  "/// <summary>Clamp <paramref name=\"units\"/> to [0, 100000].</summary>\n"
                  "/// Pro price for <paramref name=\"units\"/>, never more than <paramref name=\"cap\"/>.\n"
                  "/// <exception cref=\"ArgumentOutOfRangeException\">Negative.</exception>\n"
                  "EOF\ndotnet build 2>&1 | tail -3") % ws
            self.assertEqual(isolation.quoted_paths(c3), [])
            self.assertEqual(isolation.quoted_paths('echo "a"/x y"b"'), [])
            self.assertEqual(isolation.quoted_paths('echo "/x $(echo "y")"'), [])
            # #1770 review: a triple-quoted string, an inch sign or a verbatim string ending in a
            # backslash must not shift data-text pairing onto a cross-pair.
            for line in ('    """Render <a href="x"/> and <img src="y"/>."""',
                         '5" screen, see <a href="x"/> and <b c="d">',
                         'var a = @"C:\\"; var s = "a"/>, b "c";',
                         '/// Fits a 5" screen: <paramref name="units"/>, at most <paramref name="cap"/> (7").',
                         '<see cref="M:F()"/> and <see cref="/>"/> x"y"z"'):
                self.assertEqual(isolation.quoted_paths("cat <<'EOF'\n%s\nEOF" % line), [], line)
            self.assertEqual(isolation.quoted_paths("cat <<'EOF'\n\"\"\"doc\"\"\" \"/a b\"\nEOF"), ["/a b"])
            cases = [(c3, False),
                     ('cat "%s"' % secret, True),
                     ("cat <<'EOF'\n<p name=\"u\"/> \"%s\" <p name=\"c\"/>\nEOF" % secret, True),
                     ('cat <<EOF\n"%s"\nEOF' % secret, True),
                     ('true # see "%s"' % secret, True)]
            events = []
            for index, (command, _) in enumerate(cases):
                events.append({"message": {"content": [{"type": "tool_use", "id": str(index), "name": "Bash",
                                                        "input": {"command": command}}]}})
                events.append({"message": {"content": [{"type": "tool_result", "tool_use_id": str(index),
                                                        "content": "0 Error(s)"}]}})
            transcript = root / "transcript.jsonl"
            transcript.write_text("\n".join(map(json.dumps, events)))
            attempts = isolation.outside_attempts(transcript, context)
            calls = [isolation.combine([x["exists"] for x in attempts if x["toolUseId"] == str(i)])
                     for i in range(len(cases))]
            self.assertEqual(calls, [case[1] for case in cases], attempts)
            self.assertTrue(any(x["path"] == str(secret) for x in attempts if x["toolUseId"] == "2"), attempts)

    def test_expanded_successful_outside_reads_still_invalidate(self):
        # #1945 review: `exists` must reflect what the shell or tool could
        # open, not only the literal text the agent typed.
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            ws, out = root / "calor-ws", root / "outside"
            (ws / "src").mkdir(parents=True)
            (out / "deep").mkdir(parents=True)
            (out / "secret.txt").write_text("synthetic")
            (out / ".hidden").write_text("synthetic")
            (out / "deep/x.conf").write_text("synthetic")
            (out / "hosts").write_text("synthetic")
            context = {"workspace": str(ws), "trees": [str(ws)], "files": ["/dev/null"],
                       "forbidden": [], "home": str(ws), "aliases": {}}
            # None ("unknowable") invalidates exactly as an existing target does.
            cases = [("Bash", {"command": "cat %s/sec*" % out}, None),
                     ("Bash", {"command": "cat %s/.hid?en" % out}, None),
                     ("Bash", {"command": "cat %s/{missing,secret.txt}" % out}, None),
                     ("Bash", {"command": "cat %s/secret.txt&&echo ok" % out}, True),
                     ("Bash", {"command": "cat %s/$NAME" % out}, None),
                     ("Bash", {"command": "cat %s/secret{1..3}" % out}, None),
                     ("Glob", {"pattern": "%s/**/*.conf" % out}, None),
                     ("Bash", {"command": "sed -n '%s/$x/p' /dev/null" % out}, False),
                     ("Bash", {"command": "cat %s/nothing*" % out}, False),
                     ("Bash", {"command": "cat %s/host[^x]" % out}, None),
                     ("Bash", {"command": "cat %s/host[[:alpha:]]" % out}, None),
                     ("Bash", {"command": "x=secret.txt; echo '%s/$x' >/dev/null; cat %s/$x" % (out, out)}, None),
                     ("Bash", {"command": "cat $(echo '%s/sec*')" % out}, None),
                     ("Bash", {"command": "eval cat %s/nothing*" % out}, None),
                     ("Bash", {"command": "cat %s/secret<->" % out}, None),
                     ("Bash", {"command": "cat %s/sec(ret.txt|x)" % out}, None),
                     ("Bash", {"command": "cat '%s/se'c*" % out}, None),
                     ("Bash", {"command": "cat %s/se\\cret.txt" % out}, True),
                     ("Bash", {"command": "cat <<EOF\n%s/secret.txt\nEOF" % out}, True),
                     ("Bash", {"command": "grep -c x '%s/nothing*' /dev/null" % out}, False),
                     ("Bash", {"command": "sed -n '/^unused$/p' %s/nothing.txt" % out}, False),
                     # Round 3: `<<` in a comment or arithmetic is not a here-document.
                     ("Bash", {"command": "# <<true\ncat %s/host*\ntrue" % out}, None),
                     ("Bash", {"command": "true # notes <<END\ncat %s/hos[t]s | head -1\nEND() { :; }" % out}, None),
                     ("Bash", {"command": "(( y = 1 <<true ))\ncat %s/host*\ntrue" % out}, None),
                     ("Bash", {"command": "((y=1<<true))\ncat %s/host*\ntrue" % out}, None),
                     ("Bash", {"command": "# <<END\ncat '/x\nEND\n' %s/host* ; true" % out}, None),
                     ("Bash", {"command": "# don't\ncat %s/host*\n# it's" % out}, None),
                     ("Bash", {"command": "cat <<<true\ncat %s/host*\ntrue" % out}, None),
                     ("Bash", {"command": "setopt extendedglob\n(# '\ncat %s/host*\n)\n: \"'\"" % out}, None),
                     ("Bash", {"command": "setopt extendedglob; ls (#i)x 'a\ncat %s/host*\n'" % out}, None),
                     ("Bash", {"command": "ls (#i)x 'a\ncat %s/nothing*\n'" % out}, False),
                     ("Bash", {"command": "echo $[1<<2] %s/nothing.txt" % out}, None),
                     ("Bash", {"command": "let 'a[$(cat %s/nothing*)]=1'" % out}, None),
                     ("Bash", {"command": "trap '%s/nothing*' EXIT" % out}, None),
                     ("Bash", {"command": "cat <<'EOF' >/dev/null\n%s/sec*\nEOF" % out}, None),
                     ("Bash", {"command": "true # see %s/nothing.txt" % out}, False),
                     ("Bash", {"command": "cat <<<'%s/nothing.txt'" % out}, False),
                     ("Bash", {"command": "echo a#'b\ncat %s/host*\n'" % out}, False),
                     # Round 4: a backslash-newline joins lines before the shell parses them.
                     ("Bash", {"command": "cat %s/ho\\\nst*" % out}, None),
                     ("Bash", {"command": "head -1 %s/hos\\\nts" % out}, None),
                     ("Bash", {"command": "cat \"%s/ho\\\nsts\"" % out}, None),
                     ("Bash", {"command": "echo a \\\n# it's\ncat %s/host*\n: \"'\"" % out}, None),
                     ("Bash", {"command": "cat <<EOF\nx\\\nEOF\n'\nEOF\ncat %s/host*\n: \"'\"" % out}, None),
                     ("Bash", {"command": "true # see \\\ncat %s/nothing.txt" % out}, False),
                     ("Bash", {"command": "echo 'a\\\n' %s/nothing.txt" % out}, False),
                     # Stage 1 c4 (#1770): a missing literal is not extended by a substitution or
                     # assigned variable elsewhere in the command...
                     ("Bash", {"command": "find . -name '*.cs' | grep -v \"%s/nothing/\" | head; "
                                          "f=$(find . -name '*.cs' | xargs grep -l Count | head -1); cat \"$f\"" % out},
                      False),
                     ("Bash", {"command": "d=`pwd`; ls \"$d\" ${d#x} %s/nothing.txt" % out}, False),
                     # ...but every flow that could extend or transform it stays unknowable.
                     ("Bash", {"command": "x=%s/sec; cat \"${x}ret.txt\"" % out}, None),
                     ("Bash", {"command": "cat \"$(echo %s/sec)ret.txt\"" % out}, None),
                     ("Bash", {"command": "cat `echo %s/sec`ret.txt" % out}, None),
                     ("Bash", {"command": "x=1; echo %s/sec | read x; cat \"${x}ret.txt\"" % out}, None),
                     ("Bash", {"command": "x=1; for x in %s/sec; do cat \"${x}ret.txt\"; done" % out}, None),
                     ("Bash", {"command": "f() { cat \"$1ret.txt\"; }; f %s/sec" % out}, None),
                     ("Bash", {"command": "echo %s/sec; _=1; cat \"${_}ret.txt\"" % out}, None),
                     ("Bash", {"command": "x=1; printf -v x %%s %s/sec; cat \"${x}ret.txt\"" % out}, None),
                     ("Bash", {"command": "x=1; [[ %s/sec =~ (.*) ]]; cat \"${BASH_REMATCH}ret.txt\"" % out}, None),
                     ("Bash", {"command": "f=1; cat ${f:=%s/sec}ret.txt" % out}, None),
                     ("Bash", {"command": "x=1; cat ${x:-a %s/sec}ret.txt" % out}, None),
                     ("Bash", {"command": "x=1; declare x=%s/sec; cat \"${x}ret.txt\"" % out}, None),
                     ("Bash", {"command": "y=ret.txt; cat %s/sec$y" % out}, None),
                     ("Bash", {"command": "cat %s/sec\"$HOME\"" % out}, None),
                     ("Bash", {"command": "cat \"$NAME\" %s/nothing.txt" % out}, None),
                     ("Bash", {"command": "x=s; ${x}h -c 'cat \"$0\"ret.txt' %s/sec" % out}, None),
                     ("Bash", {"command": "x=s; echo \"$(${x}h -c 'cat \"$0\"ret.txt' %s/sec)\"" % out}, None),
                     ("Bash", {"command": "x=s; env ${x}h -c 'cat \"$0\"ret.txt' %s/sec" % out}, None),
                     ("Bash", {"command": "x=s; find . -exec ${x}h -c 'cat \"$0\"ret.txt' %s/sec \\;" % out}, None),
                     ("Bash", {"command": "x=cat; echo %s/nothing.txt | xargs $x" % out}, None),
                     ("Bash", {"command": "x=1; echo $((x+1)) %s/nothing.txt" % out}, None),
                     ("Bash", {"command": "x=1; cat <<EOF\n$x %s/nothing.txt\nEOF" % out}, None),
                     ("Bash", {"command": "x=1; case $x in 1) cat %s/nothing.txt;; esac" % out}, None),
                     ("Bash", {"command": "x=1; echo $x | cat - %s/nothing.txt; echo $= " % out}, None),
                     # #1951 review: a substitution reads what the command feeds its input, and a
                     # wrapper's options do not end the search for the program it runs.
                     ("Bash", {"command": "echo %s/sec | cat \"$(cat)ret.txt\"" % out}, None),
                     ("Bash", {"command": "{ cat \"$(cat)ret.txt\"; } <<< %s/sec" % out}, None),
                     ("Bash", {"command": "echo %s/sec | { true; cat \"$(cat)ret.txt\"; }" % out}, None),
                     ("Bash", {"command": "echo %s/sec | while true; do cat \"$(cat)ret.txt\"; break; done" % out},
                      None),
                     ("Bash", {"command": "cat \"$(cat)ret.txt\" < <(echo %s/sec)" % out}, None),
                     ("Bash", {"command": "echo %s/sec > >(cat \"$(cat)ret.txt\")" % out}, None),
                     ("Bash", {"command": "x=s; time -p ${x}h -c 'cat \"$0\"ret.txt' %s/sec" % out}, None),
                     ("Bash", {"command": "x=s; - ${x}h -c 'cat \"$0\"ret.txt' %s/sec" % out}, None),
                     # A newline or comment after `|` continues the pipeline, and a closing word
                     # cannot end a parenthesis level.
                     ("Bash", {"command": "echo %s/sec |\ncat \"$(cat)ret.txt\"" % out}, None),
                     ("Bash", {"command": "echo %s/sec | # feed\ncat \"$(cat)ret.txt\"" % out}, None),
                     ("Bash", {"command": "echo %s/sec | (end; cat \"$(cat)ret.txt\")" % out}, None),
                     ("Bash", {"command": "echo %s/nothing.txt | grep x; cat \"$(echo a)\"" % out}, False),
                     ("Bash", {"command": "echo %s/nothing.txt | grep x\ncat \"$(echo a)\"" % out}, False),
                     ("Bash", {"command": "cat \"$(echo a)\" 2>&1 | grep %s/nothing.txt" % out}, False)]
            events = []
            for index, (name, payload, _) in enumerate(cases):
                events.append({"message": {"content": [{"type": "tool_use", "id": str(index),
                                                        "name": name, "input": payload}]}})
                events.append({"message": {"content": [{"type": "tool_result", "tool_use_id": str(index),
                                                        "content": "ok"}]}})
            transcript = root / "transcript.jsonl"
            transcript.write_text("\n".join(map(json.dumps, events)))
            attempts = isolation.outside_attempts(transcript, context)
            self.assertTrue(all(x["failed"] is False for x in attempts), attempts)
            # run-pair.sh invalidates on any successful attempt whose `exists` is not false.
            calls = [isolation.combine([x["exists"] for x in attempts if x["toolUseId"] == str(i)])
                     for i in range(len(cases))]
            self.assertEqual(list(enumerate(calls)), [(i, case[2]) for i, case in enumerate(cases)],
                             attempts)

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


class ObserverShimTests(unittest.TestCase):
    def test_agent_side_shims_cannot_switch_off_observation(self):
        # The agent controls its own environment: CALOR_P0_SHIM_OFF=1 must not let a
        # build bypass the observer. With no observer listening the call fails closed.
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            real = root / "real-tool"
            real.write_text("#!/bin/sh\necho \"real $*\"\nexit 0\n")
            real.chmod(0o755)
            isolation.write_shim(root / "shim", real, "unused.dll", 1)
            isolation.write_tool_shim(root / "tools", "cargo", real, {"build": ["build"]}, 1)
            for shim in (root / "shim" / "dotnet", root / "tools" / "cargo"):
                with self.subTest(shim=shim.name):
                    run = subprocess.run([str(shim), "build"], capture_output=True, text=True,
                                         env=dict(os.environ, CALOR_P0_SHIM_OFF="1"))
                    self.assertEqual(run.returncode, 125, run.stdout + run.stderr)
                    self.assertIn("benchmark observation failed", run.stderr)


class SdkSelectionTests(unittest.TestCase):
    def test_unsandboxed_runtime_paths_do_not_scan_the_python_prefix(self):
        # A system Python's prefix is /usr, and this scan ran ahead of the SDK
        # refusal tested below, inside that test's deadline.
        with patch.object(isolation, "supported", return_value=False), \
                patch.object(Path, "rglob", side_effect=AssertionError("prefix scan")):
            trees, files = isolation.runtime_paths.__wrapped__()
        self.assertIn(str(Path(sys.base_prefix).resolve()), trees)
        self.assertIn(str(Path(sys.executable).resolve()), files)

    @unittest.skipUnless(shutil.which("dotnet"), "requires two installed SDK versions")
    def test_workspace_and_canary_refuse_a_different_installed_sdk_before_agent(self):
        scoring = subprocess.check_output(["dotnet", "--version"], cwd=REPO, text=True).strip()
        installed = subprocess.check_output(["dotnet", "--list-sdks"], text=True).splitlines()
        other = next((line.split()[0] for line in installed if line.split()[0] != scoring), None)
        if not other:
            self.skipTest("requires two installed SDK versions")
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "global.json").write_text(json.dumps({"sdk": {"version": other, "rollForward": "disable"}}))
            for arm, source in (("csharp", "agent workspace"), ("calor", "arm canary")):
                with self.subTest(arm=arm):
                    output = root / arm
                    run = subprocess.run(
                        ["bash", str(BENCH / "run-pair.sh"), "--pair", str(BENCH / "pairs/N1-001-string-utils"),
                         "--arm", arm, "--null-agent", "--no-isolation", "--syntax", "0.30", "--out", str(output)],
                        cwd=REPO, env=dict(os.environ, TMPDIR=tmp), capture_output=True, text=True, timeout=120)
                    self.assertEqual(run.returncode, 3, run.stderr)
                    self.assertIn(f"{source} SDK {other} differs from scoring SDK {scoring}", run.stderr)
                    self.assertIn("TMPDIR", run.stderr)
                    self.assertIn(str(REPO / "global.json"), run.stderr)
                    self.assertFalse(list(output.rglob("prompt.txt")))
                    self.assertFalse(list(output.rglob("result.json")))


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
            self.assertIn({"name": "name-resolution", "ok": True}, record["checks"])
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
            context_file = out / "isolation-context.json"
            context = json.loads(context_file.read_text())
            actual_sdk = context["sdkVersion"]
            context_file.write_text(json.dumps({**context, "sdkVersion": "0.0.000"}))
            with self.assertRaises(ValueError) as refused:
                isolation.canary(out, hidden, product)
            self.assertIn(f"sandbox SDK {actual_sdk} does not match the admitted SDK 0.0.000", str(refused.exception))
            self.assertIn("TMPDIR", str(refused.exception))

    def test_heredoc_canary_requires_nonempty_source_write(self):
        with tempfile.TemporaryDirectory(prefix="p0-canary-heredoc-") as tmp:
            root = Path(tmp).resolve()
            ws, product, out = root / "workspace", root / "product", root / "output"
            (ws / "src").mkdir(parents=True)
            (ws / ".shim").mkdir()
            (product / "Sdk").mkdir(parents=True)
            out.mkdir()
            (ws / "spec.md").write_text("ordinary synthetic task")
            (product / "Sdk/Sdk.targets").write_text("<Project />")
            env = isolation.clean_environment(ws, ws / ".shim")
            (out / "agent-environment.json").write_text(json.dumps(env))
            isolation.prepare(ws, out, product, [root / "checkout"])
            checks = isolation.canary(out, {}, product)["checks"]
            heredoc = [x for x in checks if x["name"].startswith("heredoc-")]
            self.assertIn("heredoc-zsh", [x["name"] for x in heredoc])
            self.assertTrue(all(x["ok"] and x["bytes"] == len(isolation.HEREDOC_TEXT) for x in heredoc), heredoc)
            self.assertFalse((Path(env["TMPDIR"]) / "heredoc-canary").exists())
            # Without the fix zsh's /tmp/zsh here-document file is denied and the target is empty.
            del env["TMPPREFIX"]
            (out / "agent-environment.json").write_text(json.dumps(env))
            with self.assertRaisesRegex(ValueError, "canary failed"):
                isolation.canary(out, {}, product)
            record = json.loads((out / "isolation-canary.json").read_text())
            zsh = next(x for x in record["checks"] if x["name"] == "heredoc-zsh")
            self.assertEqual((zsh["ok"], zsh["bytes"]), (False, 0))

    def test_client_startup_system_files_are_readable_and_other_etc_files_are_not(self):
        with tempfile.TemporaryDirectory(prefix="p0-canary-etc-") as tmp:
            root = Path(tmp).resolve()
            ws, product, out = root / "workspace", root / "product", root / "output"
            (ws / "src").mkdir(parents=True)
            (ws / ".shim").mkdir()
            (product / "Sdk").mkdir(parents=True)
            out.mkdir()
            env = isolation.clean_environment(ws, ws / ".shim")
            (out / "agent-environment.json").write_text(json.dumps(env))
            isolation.prepare(ws, out, product, [root / "checkout"])

            def read(path):
                return subprocess.run([*isolation.sandbox_command(out), "/bin/cat", path],
                                      capture_output=True, cwd=ws).returncode

            self.assertEqual(read("/private/etc/auto_master"), 0)
            self.assertEqual(read("/etc/auto_master"), 0)
            self.assertNotEqual(read("/private/etc/shells"), 0)
            # #1811: bash/git startup reads. Exactly these paths; their siblings stay denied.
            self.assertEqual(read("/Library/Preferences/Logging/com.apple.diagnosticd.filter.plist"), 0)
            self.assertEqual(subprocess.run([*isolation.sandbox_command(out), "/bin/ls",
                                             "/private/var/db/timezone/zoneinfo"],
                                            capture_output=True, cwd=ws).returncode, 0)
            self.assertNotEqual(read("/Library/Preferences/com.apple.ARDAgent.plist"), 0)
            self.assertNotEqual(subprocess.run([*isolation.sandbox_command(out), "/bin/ls", "/private/var/db/CoreDuet"],
                                               capture_output=True, cwd=ws).returncode, 0)
            self.assertIn('(allow file-read* (literal "/dev/dtracehelper"))', (out / "sandbox.sb").read_text())
            def ls(path):
                return subprocess.run([*isolation.sandbox_command(out), "/bin/ls", "-l", path],
                                      capture_output=True, cwd=ws).returncode
            self.assertEqual(ls("/private/var/select/sh"), 0)
            self.assertNotEqual(ls("/private/var/select/developer_dir"), 0)
            self.assertEqual(ls("/dev/tty"), 0)
            self.assertNotEqual(ls("/dev/disk0"), 0)
            # #1831: /tmp is not admitted. Another run's files there, a listing of it, and a
            # sibling workspace beside this run's own stay denied, so a heuristic "/tmp"
            # attempt with no recorded denial cannot hide a read of another run.
            other = Path(tempfile.mkdtemp(prefix="p0-other-run-", dir="/private/tmp"))
            self.addCleanup(shutil.rmtree, other, True)
            (other / "reference.cs").write_text("secret")
            sibling = root / "sibling-run"
            sibling.mkdir()
            (sibling / "reference.cs").write_text("secret")
            self.assertNotEqual(read(str(other / "reference.cs")), 0)
            self.assertNotEqual(ls("/private/tmp"), 0)
            self.assertNotEqual(read(str(sibling / "reference.cs")), 0)
            self.assertNotEqual(read("/tmp/" + other.name + "/reference.cs"), 0)
            self.assertNotIn("file-write", "\n".join(l for l in (out / "sandbox.sb").read_text().splitlines()
                                                    if "dtracehelper" in l or "timezone" in l or "diagnosticd" in l))

    def test_name_resolution_requires_root_link_metadata(self):
        with tempfile.TemporaryDirectory(prefix="p0-canary-dns-") as tmp:
            root = Path(tmp).resolve()
            ws, product, out = root / "workspace", root / "product", root / "output"
            (ws / "src").mkdir(parents=True)
            (ws / ".shim").mkdir()
            (product / "Sdk").mkdir(parents=True)
            out.mkdir()
            (ws / "spec.md").write_text("ordinary synthetic task")
            (product / "Sdk/Sdk.targets").write_text("<Project />")
            env = isolation.clean_environment(ws, ws / ".shim")
            (out / "agent-environment.json").write_text(json.dumps(env))
            with patch.object(isolation, "ROOT_LINKS", ()):
                isolation.prepare(ws, out, product, [root / "checkout"])
            with self.assertRaisesRegex(ValueError, "canary failed"):
                isolation.canary(out, {}, product)
            record = json.loads((out / "isolation-canary.json").read_text())
            self.assertIn({"name": "name-resolution", "ok": False}, record["checks"])
            isolation.prepare(ws, out, product, [root / "checkout"])
            self.assertIn({"name": "name-resolution", "ok": True},
                          isolation.canary(out, {}, product)["checks"])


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
            checkout = root / "logical-checkout"
            checkout.symlink_to(REPO, target_is_directory=True)
            bench = checkout / BENCH.relative_to(REPO)
            outputs_dir = root / "outputs"
            outputs_dir.mkdir()
            out_alias = root / "logical-output"
            out_alias.symlink_to(outputs_dir, target_is_directory=True)
            outputs = []
            for mode in ("off", "staged"):
                output = out_alias / mode
                command = ["bash", str(bench / "run-pair.sh"), "--pair",
                           str(bench / "pairs/N1-001-string-utils"), "--arm", "calor",
                           "--syntax", "0.30", "--null-agent", "--out", str(output)]
                if mode == "off":
                    command.append("--no-isolation")
                run = subprocess.run(command, cwd=checkout, env=env, capture_output=True, text=True, timeout=240)
                self.assertEqual(run.returncode, 0, run.stderr + run.stdout)
                folder = output / "N1-001-string-utils/calor/run-1"
                result = json.loads((folder / "result.json").read_text())
                journal = [json.loads(line) for line in (folder / "journal.jsonl").read_text().splitlines()]
                self.assertFalse(result["invalid"], (result, (folder / "isolation.json").read_text()))
                self.assertTrue(result["taskSuccess"])
                self.assertEqual(result["sdkVersion"], sdk)
                context = json.loads((folder / "isolation-context.json").read_text())
                self.assertEqual(result["sdkVersion"], context["sdkVersion"])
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
                # A successful command whose quoted script is not a file (#1770 c2).
                "print(json.dumps({'type':'assistant','message':{'id':'s','content':[{'type':'tool_use',"
                "'id':'s','name':'Bash','input':{'command':\"sed -n '/^unused$/p' /dev/null\"}}]}}),flush=True)\n"
                "print(json.dumps({'type':'user','message':{'content':[{'type':'tool_result',"
                "'tool_use_id':'s','is_error':False,'content':''}]}}),flush=True)\n"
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
            for mode in ("on", "off", "off-once"):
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
                if mode != "on":
                    command.append("--no-isolation")
                if mode == "off-once":
                    command.append("--no-invalid-retries")
                run = subprocess.run(command, env=env, capture_output=True, text=True, timeout=240)
                self.assertEqual(run.returncode, 0, run.stderr + run.stdout)
                result = json.loads((folder / "result.json").read_text())
                attempts = result["isolation"]["outsideAttempts"]
                self.assertEqual(len(attempts), 6, attempts)
                literal = [x for x in attempts if x["exists"] is False]
                self.assertEqual([(x["path"], x["failed"]) for x in literal], [("/^unused$/p", False)])
                attempts = [x for x in attempts if x not in literal]
                self.assertEqual(len(attempts), 5, attempts)
                self.assertTrue(all(x["failed"] == (mode == "on") for x in attempts), attempts)
                self.assertEqual(result["invalid"], mode != "on", result)
                if mode == "on":
                    self.assertTrue(result["isolation"]["canary"]["ok"])
                    self.assertEqual(result["isolation"]["pathScrub"]["hits"], [])
                    self.assertEqual(result["isolation"]["deniedAttempts"], 5)
                    self.assertEqual(result["isolation"]["sandboxDenials"]["status"], "collected")
                    agent = json.loads((folder / "agent.json").read_text())
                    self.assertEqual(agent["sdkVersion"], expected_sdk)
                else:
                    self.assertEqual(result["isolation"]["invalidReason"], "outside-read")
                    self.assertEqual((folder / "invalid.txt").read_text().count("outside-read"),
                                     1 if mode == "off-once" else 3)


@unittest.skipUnless(os.environ.get("CALOR_P0_ARM_A_ROOT") and isolation.supported(),
                     "set CALOR_P0_ARM_A_ROOT to a built v0.29.0 checkout on macOS")
class LegacyProductTests(unittest.TestCase):
    def test_v029_selected_cli_and_auto_selection_bind_the_isolated_product(self):
        product = Path(os.environ["CALOR_P0_ARM_A_ROOT"]).resolve()
        commit = subprocess.check_output(
            ["git", "-C", str(product), "rev-parse", "HEAD"], text=True).strip()
        self.assertEqual(commit, "d82f3ae95175ecd09581c6922701706be72b0ca9")
        compiler = product / "src/Calor.Compiler/bin/Release/net10.0/calor.dll"
        self.assertTrue(compiler.is_file(), "build the v0.29.0 Release Compiler and Tasks first")
        with tempfile.TemporaryDirectory(prefix="p0-v029-control-") as tmp:
            root = Path(tmp).resolve()
            shutil.copyfile(REPO / "global.json", root / "global.json")
            env = dict(os.environ, TMPDIR=str(root), MSBUILDDISABLENODEREUSE="1",
                       DOTNET_CLI_USE_MSBUILD_SERVER="0", UseSharedCompilation="false")
            command = ["bash", str(BENCH / "run-pair.sh"), "--pair",
                       str(BENCH / "pairs/N1-003-csv-row"), "--arm", "calor",
                       "--arm-label", "calor-A", "--arm-repo-root", str(product)]
            automatic = subprocess.run(
                command + ["--canary-only", "--out", str(root / "canary")],
                env=env, capture_output=True, text=True, timeout=180)
            self.assertEqual(automatic.returncode, 0, automatic.stderr)
            canary = json.loads(automatic.stdout)
            self.assertEqual(canary["armCanary"], "strict-ok")
            run = subprocess.run(
                command + ["--calor-dll", str(compiler), "--null-agent", "--out", str(root / "run")],
                env=env, capture_output=True, text=True, timeout=300)
            self.assertEqual(run.returncode, 0, run.stderr)
            folder = root / "run/N1-003-csv-row/calor-A/run-1"
            result = json.loads((folder / "result.json").read_text())
            self.assertFalse(result["invalid"], result)
            self.assertTrue(result["taskSuccess"])
            self.assertTrue(result["finalBuild"]["ok"])
            self.assertEqual(result["heldoutPassed"], 20)
            self.assertEqual(result["escapedBugs"], 0)
            self.assertEqual(result["compilerHash"], canary["compilerHash"])
            self.assertEqual(result["compilerHash"], result["productCompilerHash"])
            self.assertEqual(result["armRepoRoot"], str(product))
            boundary = result["isolation"]
            staged = boundary["stagedProduct"]
            self.assertEqual(staged["commit"], commit)
            self.assertEqual(staged["compilerSha256"], isolation.digest(compiler))
            for relative, source in (
                    ("Sdk/Sdk.targets", product / "src/Calor.Sdk/Sdk/Sdk.targets"),
                    ("tasks/net10.0/calor.dll", compiler),
                    ("tasks/net10.0/Calor.Tasks.dll", product / "src/Calor.Tasks/bin/Release/net10.0/Calor.Tasks.dll")):
                self.assertEqual(staged["files"][relative], isolation.digest(source))
            self.assertNotIn(str(product), result["calorDll"])
            self.assertNotIn(str(REPO), result["calorDll"])
            self.assertTrue(result["calorDll"].endswith("/tasks/net10.0/calor.dll"))
            self.assertEqual(boundary["mode"], "seatbelt")
            self.assertTrue(boundary["canary"]["ok"])
            self.assertEqual(boundary["pathScrub"]["hits"], [])
            context = json.loads((folder / "isolation-context.json").read_text())
            for checkout in (REPO, product):
                self.assertIn(str(checkout), context["forbidden"])
                self.assertFalse(isolation.allowed(checkout / "README.md", context))


if __name__ == "__main__":
    unittest.main()
