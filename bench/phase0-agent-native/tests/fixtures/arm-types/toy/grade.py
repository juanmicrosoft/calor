#!/usr/bin/env python3
"""Stub grader of the toy arm type (#1827 test fixture).

    grade.py grade --task DIR --src DIR --work DIR --out FILE
    grade.py count --task DIR
    grade.py preflight

Cases are <task>/tests/cases.json: [{"id", "function", "args", "expect"}]. Each case
runs in a fresh python3 process with a fresh working directory under --work. The
result is {"total", "passed", "failed", "failedCases": [ids], "cases": [...]}.
"""
import argparse
import json
import subprocess
import sys
import tempfile
from pathlib import Path

RUNNER = (
    "import importlib.util,json,sys\n"
    "src,function,args=sys.argv[1],sys.argv[2],json.loads(sys.argv[3])\n"
    "spec=importlib.util.spec_from_file_location('calc',src+'/calc.py')\n"
    "module=importlib.util.module_from_spec(spec); spec.loader.exec_module(module)\n"
    "print(json.dumps(getattr(module,function)(*args)))\n")


def cases(task):
    return json.loads((Path(task) / "tests" / "cases.json").read_text(encoding="utf-8"))


def grade(args):
    results = []
    Path(args.work).mkdir(parents=True, exist_ok=True)
    for case in cases(args.task):
        with tempfile.TemporaryDirectory(dir=args.work) as cwd:
            try:
                run = subprocess.run([sys.executable, "-c", RUNNER, str(Path(args.src).resolve()),
                                      case["function"], json.dumps(case["args"])],
                                     cwd=cwd, capture_output=True, text=True, timeout=30)
                if run.returncode:
                    status, detail = "crash", run.stderr.strip().splitlines()[-1:] or [""]
                    detail = detail[0]
                else:
                    actual = json.loads(run.stdout)
                    status = "pass" if actual == case["expect"] else "fail"
                    detail = None if status == "pass" else "got %r" % (actual,)
            except subprocess.TimeoutExpired:
                status, detail = "timeout", None
            except ValueError:
                status, detail = "malformed", None
        results.append({"id": case["id"], "status": status, "detail": detail})
    failed = [r["id"] for r in results if r["status"] != "pass"]
    Path(args.out).write_text(json.dumps({
        "total": len(results), "passed": len(results) - len(failed), "failed": len(failed),
        "failedCases": failed, "cases": results}) + "\n", encoding="utf-8")
    return 0


def main(argv=None):
    parser = argparse.ArgumentParser()
    sub = parser.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("grade")
    for name in ("--task", "--src", "--work", "--out"):
        p.add_argument(name, required=True)
    p = sub.add_parser("count"); p.add_argument("--task", required=True)
    sub.add_parser("preflight")
    args = parser.parse_args(argv)
    if args.cmd == "grade":
        return grade(args)
    if args.cmd == "count":
        print(len(cases(args.task)))
        return 0
    return 0 if sys.version_info >= (3, 9) else 3


if __name__ == "__main__":
    sys.exit(main())
