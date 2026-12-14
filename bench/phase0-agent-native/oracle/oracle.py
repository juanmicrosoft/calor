#!/usr/bin/env python3
"""Language-neutral, process-level held-out oracle (#1830).

One arm-neutral vectors.json per task holds the held-out cases as data. For
each case the runner starts the arm's fixed, harness-owned adapter in a fresh
process and a fresh temporary directory, sends the steps over the
oracle-wire/1 protocol (WIRE.md), and makes every comparison itself. The
adapter holds no expected value. A crash, a timeout or malformed output fails
the case.

Subcommands:

    grade --task DIR --arm ARM --src DIR --work DIR --out FILE
          [--case-timeout SECONDS] [--build-timeout SECONDS]
        Builds the task's adapter for ARM (adapters/<ARM>/adapter.json) into
        WORK against the arm's built workspace SRC, grades every case and
        writes an oracle-result/1 document to FILE. Exit 0 whenever a result
        was written (failed cases included), 2 on usage errors, 3 when the
        task, its vectors or its adapter definition is invalid. A failed
        adapter build fails every case.
    count --task DIR
        Prints the number of held-out cases.
    validate --task DIR
        Checks vectors.json and mapping.json; prints the case count.

adapter.json (per task, per arm type):
    files    optional list of paths copied into WORK/adapter, relative to the
             adapter directory, or to this file's directory when prefixed
             "oracle:"; a name ending in ".template" is rendered and written
             without that suffix
    build    optional argv run once in WORK/adapter
    run      argv started once per case, cwd = the case's temporary directory
    Placeholders, in argv and templates: __SRC__ (the workspace source
    directory), __WORK__ (WORK/adapter), __TASK__ (the task directory),
    __ORACLE__ (this file's directory), __DOTNET__ ($ORACLE_DOTNET or
    "dotnet"), __CARGO__ ($ORACLE_CARGO or "cargo").

Python 3.9 compatible; standard library only.
"""

import argparse
import json
import os
import selectors
import shutil
import signal
import subprocess
import sys
import tempfile
import time
from pathlib import Path

ORACLE_DIR = Path(__file__).resolve().parent
VECTORS_SCHEMA = "oracle-vectors/1"
RESULT_SCHEMA = "oracle-result/1"
MAPPING_SCHEMA = "oracle-mapping/1"
WIRE_HEADER = b"oracle-wire/1\n"
RECORD = b"\x1eoracle-wire/1 "
MAX_HEADER = 64
MAX_BUFFER = 1 << 24
VALUE_KINDS = ("s", "i", "b", "null", "l", "void")


class TaskError(Exception):
    """The task, its vectors or its adapter definition is invalid (exit 3)."""


class CaseFailure(Exception):
    def __init__(self, status, detail):
        super().__init__(detail)
        self.status = status
        self.detail = detail


# ---------------------------------------------------------------------------
# vectors
# ---------------------------------------------------------------------------
def _check_value(value, where):
    if not isinstance(value, dict) or len(value) != 1:
        raise TaskError("%s: a value is an object with exactly one of %s" % (where, ", ".join(VALUE_KINDS)))
    (kind, payload), = value.items()
    if kind == "s" and isinstance(payload, str):
        return
    if kind == "i" and isinstance(payload, int) and not isinstance(payload, bool):
        return
    if kind == "b" and isinstance(payload, bool):
        return
    if kind in ("null", "void") and payload is True:
        return
    if kind == "l" and isinstance(payload, list) and all(isinstance(x, str) for x in payload):
        return
    raise TaskError("%s: invalid %r value" % (where, kind))


def _check_path(path, where):
    if not isinstance(path, str) or not path or os.path.isabs(path) or ".." in Path(path).parts:
        raise TaskError("%s: file paths are relative to the case directory" % where)


def _check_step(step, where, snapshots, captures):
    if not isinstance(step, dict) or not isinstance(step.get("op"), str) or not step["op"].isidentifier():
        raise TaskError("%s: needs an identifier op" % where)
    if set(step) - {"op", "args", "expect", "files", "capture"}:
        raise TaskError("%s: unknown field" % where)
    args = step.get("args", [])
    if not isinstance(args, list):
        raise TaskError("%s: args is a list" % where)
    for arg in args:
        if isinstance(arg, dict) and set(arg) == {"var"}:
            if arg["var"] not in captures:
                raise TaskError("%s: var names an earlier capture" % where)
            continue
        _check_value(arg, where)
    if "capture" in step:
        if not isinstance(step["capture"], str) or not step["capture"]:
            raise TaskError("%s: capture is a name" % where)
        captures.add(step["capture"])
    if "expect" in step:
        _check_value(step["expect"], where)
    for check in step.get("files", []):
        if not isinstance(check, dict):
            raise TaskError("%s: invalid file check" % where)
        _check_path(check.get("path"), where)
        kinds = set(check) - {"path"}
        if len(kinds) != 1 or not kinds <= {"content", "exists", "snapshot", "equalsSnapshot"}:
            raise TaskError("%s: a file check has exactly one of content, exists, snapshot, equalsSnapshot" % where)
        if "content" in check and not isinstance(check["content"], str):
            raise TaskError("%s: content is a string" % where)
        if "exists" in check and not isinstance(check["exists"], bool):
            raise TaskError("%s: exists is a boolean" % where)
        if "snapshot" in check:
            snapshots.add(check["snapshot"])
        if "equalsSnapshot" in check and check["equalsSnapshot"] not in snapshots:
            raise TaskError("%s: equalsSnapshot names an earlier snapshot" % where)


def load_vectors(task_dir):
    path = Path(task_dir) / "vectors.json"
    try:
        doc = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as e:
        raise TaskError("cannot read %s: %s" % (path, e))
    if not isinstance(doc, dict) or doc.get("schema") != VECTORS_SCHEMA:
        raise TaskError("%s: schema must be %s" % (path, VECTORS_SCHEMA))
    cases = doc.get("cases")
    if not isinstance(cases, list) or not cases:
        raise TaskError("%s: no cases" % path)
    seen = set()
    for case in cases:
        cid = case.get("id") if isinstance(case, dict) else None
        if not isinstance(cid, str) or not cid or cid in seen:
            raise TaskError("%s: every case needs a unique id" % path)
        seen.add(cid)
        steps = case.get("steps")
        if not isinstance(steps, list) or not steps:
            raise TaskError("%s: case %s has no steps" % (path, cid))
        snapshots, captures = set(), set()
        for n, step in enumerate(steps, 1):
            _check_step(step, "%s step %d" % (cid, n), snapshots, captures)
    return doc


def load_mapping(task_dir, vectors):
    path = Path(task_dir) / "mapping.json"
    try:
        doc = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as e:
        raise TaskError("cannot read %s: %s" % (path, e))
    if doc.get("schema") != MAPPING_SCHEMA:
        raise TaskError("%s: schema must be %s" % (path, MAPPING_SCHEMA))
    tests = doc.get("tests")
    ids = [c["id"] for c in vectors["cases"]]
    if not isinstance(tests, dict) or sorted(tests.values()) != sorted(ids):
        raise TaskError("%s: every case maps from exactly one source test" % path)
    return doc


# ---------------------------------------------------------------------------
# wire encoding (WIRE.md)
# ---------------------------------------------------------------------------
def encode_value(value):
    (kind, payload), = value.items()
    if kind == "s":
        data = payload.encode("utf-8")
        return b"s %d\n" % len(data) + data + b"\n"
    if kind == "i":
        return b"i %d\n" % payload
    if kind == "b":
        return b"b 1\n" if payload else b"b 0\n"
    if kind == "null":
        return b"n\n"
    if kind == "void":
        return b"v\n"
    out = b"l %d\n" % len(payload)
    for item in payload:
        out += encode_value({"s": item})
    return out


def encode_call(step, captured=None):
    args = [captured[a["var"]] if "var" in a else a for a in step.get("args", [])]
    out = b"call " + step["op"].encode("ascii") + b" %d\n" % len(args)
    for arg in args:
        out += encode_value(arg)
    return out


def describe(value):
    (kind, payload), = value.items()
    return json.dumps({kind: payload}, ensure_ascii=False)


def _count(text):
    if not text.isdigit() or len(text) > 12:
        raise CaseFailure("malformed", "bad count %r" % text)
    return int(text)


class Channel:
    """Reads the adapter's stdout under one deadline for the whole case."""

    def __init__(self, proc, deadline):
        self.proc = proc
        self.deadline = deadline
        self.buffer = b""
        self.sel = selectors.DefaultSelector()
        self.sel.register(proc.stdout, selectors.EVENT_READ)

    def _fill(self):
        remaining = self.deadline - time.monotonic()
        if remaining <= 0 or not self.sel.select(remaining):
            raise CaseFailure("timeout", "case exceeded its time limit")
        chunk = os.read(self.proc.stdout.fileno(), 65536)
        if not chunk:
            raise CaseFailure("crash", "adapter closed its output (exit %s)" % self.proc.poll())
        self.buffer += chunk
        if len(self.buffer) > MAX_BUFFER:
            raise CaseFailure("malformed", "adapter output too large")

    def read_exact(self, n):
        while len(self.buffer) < n:
            self._fill()
        data, self.buffer = self.buffer[:n], self.buffer[n:]
        return data

    def read_header(self):
        while b"\n" not in self.buffer:
            if len(self.buffer) > MAX_HEADER:
                raise CaseFailure("malformed", "header line too long")
            self._fill()
        line, _, self.buffer = self.buffer.partition(b"\n")
        if len(line) > MAX_HEADER:
            raise CaseFailure("malformed", "header line too long")
        try:
            return line.decode("ascii")
        except UnicodeDecodeError:
            raise CaseFailure("malformed", "non-ASCII header line")

    def next_record(self):
        # A record starts only at the record separator, so output the code
        # under test wrote to stdout before it is skipped.
        while RECORD not in self.buffer:
            keep = len(RECORD) - 1
            if len(self.buffer) > keep:
                self.buffer = self.buffer[-keep:]
            self._fill()
        self.buffer = self.buffer[self.buffer.index(RECORD) + len(RECORD):]
        return self.read_header()

    def read_value(self):
        text = self.read_header()
        kind, _, arg = text.partition(" ")
        if kind == "s":
            data = self.read_exact(_count(arg) + 1)
            if data[-1:] != b"\n":
                raise CaseFailure("malformed", "string not terminated")
            try:
                return {"s": data[:-1].decode("utf-8")}
            except UnicodeDecodeError:
                raise CaseFailure("malformed", "string is not UTF-8")
        if kind == "i":
            body = arg[1:] if arg.startswith("-") else arg
            if not body.isdigit():
                raise CaseFailure("malformed", "bad integer %r" % arg)
            return {"i": int(arg)}
        if kind == "b" and arg in ("0", "1"):
            return {"b": arg == "1"}
        if text == "n":
            return {"null": True}
        if text == "v":
            return {"void": True}
        if kind == "l":
            items = []
            for _ in range(_count(arg)):
                item = self.read_value()
                if "s" not in item:
                    raise CaseFailure("malformed", "list items are strings")
                items.append(item["s"])
            return {"l": items}
        raise CaseFailure("malformed", "unknown value header %r" % text)


# ---------------------------------------------------------------------------
# grading
# ---------------------------------------------------------------------------
def _check_files(step, case_dir, snapshots):
    for check in step.get("files", []):
        path = Path(case_dir) / check["path"]
        if "exists" in check:
            if path.exists() != check["exists"]:
                return "file %s: exists is %s, expected %s" % (check["path"], path.exists(), check["exists"])
            continue
        if not path.is_file():
            return "file %s does not exist" % check["path"]
        data = path.read_bytes()
        if "content" in check:
            if data != check["content"].encode("utf-8"):
                return "file %s: content %s, expected %s" % (
                    check["path"], json.dumps(data.decode("utf-8", "replace")), json.dumps(check["content"]))
        elif "snapshot" in check:
            snapshots[check["snapshot"]] = data
        elif data != snapshots[check["equalsSnapshot"]]:
            return "file %s differs from snapshot %s" % (check["path"], check["equalsSnapshot"])
    return None


def _stop(proc):
    if proc.poll() is None:
        try:
            os.killpg(proc.pid, signal.SIGKILL)
        except OSError:
            proc.kill()
    try:
        proc.wait(timeout=5)
    except subprocess.TimeoutExpired:
        pass
    for stream in (proc.stdin, proc.stdout):
        try:
            if stream:
                stream.close()
        except OSError:
            pass


def _converse(proc, case, case_dir, channel):
    snapshots, captured = {}, {}
    proc.stdin.write(WIRE_HEADER)
    for n, step in enumerate(case["steps"], 1):
        proc.stdin.write(encode_call(step, captured))
        proc.stdin.flush()
        record = channel.next_record()
        if record.startswith("err "):
            message = channel.read_exact(_count(record[4:]) + 1)[:-1].decode("utf-8", "replace")
            raise CaseFailure("fail", "step %d %s raised: %s" % (n, step["op"], message[:500]))
        if record != "ok":
            raise CaseFailure("malformed", "step %d: unknown record %r" % (n, record))
        actual = channel.read_value()
        if "capture" in step:
            if "void" in actual:
                raise CaseFailure("fail", "step %d %s returned no value to capture" % (n, step["op"]))
            captured[step["capture"]] = actual
        expected = step.get("expect")
        if expected is not None and actual != expected:
            raise CaseFailure("fail", "step %d %s returned %s, expected %s" % (
                n, step["op"], describe(actual), describe(expected)))
        problem = _check_files(step, case_dir, snapshots)
        if problem:
            raise CaseFailure("fail", "step %d %s: %s" % (n, step["op"], problem))
    proc.stdin.write(b"end\n")
    proc.stdin.close()


def run_case(case, argv, env, timeout):
    case_dir = tempfile.mkdtemp(prefix="oracle-case-")
    proc = None
    try:
        proc = subprocess.Popen(argv, cwd=case_dir, env=env, stdin=subprocess.PIPE,
                                stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                start_new_session=True)
        channel = Channel(proc, time.monotonic() + timeout)
        try:
            _converse(proc, case, case_dir, channel)
        except (BrokenPipeError, ConnectionResetError):
            raise CaseFailure("crash", "adapter stopped reading (exit %s)" % proc.poll())
        try:
            code = proc.wait(timeout=max(0.1, channel.deadline - time.monotonic()))
        except subprocess.TimeoutExpired:
            raise CaseFailure("timeout", "adapter did not exit after end")
        if code != 0:
            raise CaseFailure("crash", "adapter exited %d after end" % code)
        return {"id": case["id"], "status": "pass", "detail": None}
    except CaseFailure as f:
        return {"id": case["id"], "status": f.status, "detail": f.detail}
    except OSError as e:
        return {"id": case["id"], "status": "crash", "detail": "cannot run adapter: %s" % e}
    finally:
        if proc is not None:
            _stop(proc)
        shutil.rmtree(case_dir, ignore_errors=True)


def substitutions(task_dir, src_dir, adapter_work):
    return {
        "__SRC__": str(Path(src_dir).resolve()),
        "__WORK__": str(Path(adapter_work).resolve()),
        "__TASK__": str(Path(task_dir).resolve()),
        "__ORACLE__": str(ORACLE_DIR),
        "__DOTNET__": os.environ.get("ORACLE_DOTNET", "dotnet"),
        "__CARGO__": os.environ.get("ORACLE_CARGO", "cargo"),
    }


def _render(text, subs):
    for key, value in subs.items():
        text = text.replace(key, value)
    return text


def load_adapter(task_dir, arm):
    if not arm or not arm.replace("-", "").isalnum():
        raise TaskError("invalid arm name %r" % arm)
    adapter_dir = Path(task_dir) / "adapters" / arm
    path = adapter_dir / "adapter.json"
    try:
        spec = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as e:
        raise TaskError("no adapter for arm %r: %s" % (arm, e))
    run = spec.get("run")
    if not isinstance(run, list) or not run or not all(isinstance(a, str) for a in run):
        raise TaskError("%s: run is a non-empty argv" % path)
    build = spec.get("build", [])
    if not isinstance(build, list) or not all(isinstance(a, str) for a in build):
        raise TaskError("%s: build is an argv" % path)
    files = spec.get("files", [])
    if not isinstance(files, list):
        raise TaskError("%s: files is a list" % path)
    for name in files:
        relative = name[len("oracle:"):] if isinstance(name, str) and name.startswith("oracle:") else name
        if (not isinstance(relative, str) or not relative or os.path.isabs(relative)
                or ".." in Path(relative).parts or not _adapter_source(adapter_dir, name).is_file()):
            raise TaskError("%s: missing adapter file %r" % (path, name))
    return adapter_dir, spec


def _adapter_source(adapter_dir, name):
    if name.startswith("oracle:"):
        return ORACLE_DIR / name[len("oracle:"):]
    return adapter_dir / name


def build_adapter(task_dir, arm, src_dir, work_dir, timeout):
    adapter_dir, spec = load_adapter(task_dir, arm)
    adapter_work = Path(work_dir) / "adapter"
    if adapter_work.exists():
        shutil.rmtree(adapter_work)
    adapter_work.mkdir(parents=True)
    subs = substitutions(task_dir, src_dir, adapter_work)
    for name in spec.get("files", []):
        source = _adapter_source(adapter_dir, name)
        target = adapter_work / Path(name[len("oracle:"):] if name.startswith("oracle:") else name).name
        target.parent.mkdir(parents=True, exist_ok=True)
        if name.endswith(".template"):
            target = target.with_name(target.name[: -len(".template")])
            target.write_text(_render(source.read_text(encoding="utf-8"), subs), encoding="utf-8")
        else:
            shutil.copyfile(source, target)
    log = Path(work_dir) / "adapter-build.log"
    build = {"ok": True, "exit": 0, "log": str(log)}
    log.write_bytes(b"")
    if spec.get("build"):
        argv = [_render(a, subs) for a in spec["build"]]
        try:
            with open(log, "wb") as out:
                build["exit"] = subprocess.run(argv, cwd=adapter_work, stdout=out, stderr=subprocess.STDOUT,
                                               stdin=subprocess.DEVNULL, timeout=timeout).returncode
            build["ok"] = build["exit"] == 0
        except subprocess.TimeoutExpired:
            build.update(ok=False, exit=None, timedOut=True)
        except OSError as e:
            log.write_text("cannot start adapter build: %s\n" % e, encoding="utf-8")
            build.update(ok=False, exit=None)
    return build, [_render(a, subs) for a in spec["run"]]


def grade(task_dir, arm, src_dir, work_dir, case_timeout=10.0, build_timeout=600.0):
    vectors = load_vectors(task_dir)
    Path(work_dir).mkdir(parents=True, exist_ok=True)
    build, argv = build_adapter(task_dir, arm, src_dir, work_dir, build_timeout)
    cases = []
    for case in vectors["cases"]:
        if build["ok"]:
            cases.append(run_case(case, argv, dict(os.environ), case_timeout))
        else:
            cases.append({"id": case["id"], "status": "fail", "detail": "adapter build failed"})
    failed = [c["id"] for c in cases if c["status"] != "pass"]
    return {
        "schema": RESULT_SCHEMA,
        "task": vectors.get("task"),
        "arm": arm,
        "total": len(cases),
        "passed": len(cases) - len(failed),
        "failed": len(failed),
        "failedCases": failed,
        "cases": cases,
        "adapterBuild": build,
    }


def main(argv=None):
    parser = argparse.ArgumentParser(description="Language-neutral process-level held-out oracle")
    sub = parser.add_subparsers(dest="command", required=True)
    g = sub.add_parser("grade")
    for flag in ("--task", "--arm", "--src", "--work", "--out"):
        g.add_argument(flag, required=True)
    g.add_argument("--case-timeout", type=float, default=10.0)
    g.add_argument("--build-timeout", type=float, default=600.0)
    for name in ("count", "validate"):
        sub.add_parser(name).add_argument("--task", required=True)
    args = parser.parse_args(argv)
    try:
        if args.command == "grade":
            result = grade(args.task, args.arm, args.src, args.work, args.case_timeout, args.build_timeout)
            Path(args.out).write_text(json.dumps(result, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
            print("%s/%s: passed %d of %d" % (result["task"], args.arm, result["passed"], result["total"]))
            return 0
        vectors = load_vectors(args.task)
        if args.command == "validate":
            load_mapping(args.task, vectors)
        print(len(vectors["cases"]))
        return 0
    except TaskError as e:
        print("oracle: %s" % e, file=sys.stderr)
        return 3


if __name__ == "__main__":
    sys.exit(main())
