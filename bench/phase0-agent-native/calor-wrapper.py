#!/usr/bin/env python3
"""The `calor` wrapper on an initialized Calor arm's PATH (#1651).

run-pair.sh (unisolated) and arm-isolation.py (isolated) copy this file to
`<shim>/calor` with `calor-wrapper.json` beside it. It runs the arm's compiler
(`dotnet <calor.dll> ...`) and, whichever agent called it:

- `calor check ...` is observed as one iteration with journal cmd "check": the
  wrapper times the command, then hands (cmd, exit, latency, timestamp) to the
  harness observation, the same one `dotnet build` goes through, so the record
  carries edit detection, the silent held-out run and the diagnostics.
- `calor mcp ...` copies every JSON-RPC request line the client sends to the
  journal (stdout passes through untouched), so a `resources/read` of
  calor://primer or a `calor_help` call is a server-side primer-read event.
- `calor primer` is journaled as a primer read.

calor-wrapper.json: {"dotnet", "compiler", "journal",
                     "observe": {"exec": <dotnet shim>} | {"url": <observer>}}
The file holds no harness or checkout path. Standard library only.
"""
import datetime
import json
import os
from pathlib import Path
import subprocess
import sys
import threading
import time
import urllib.request

CONFIG = json.loads(Path(__file__).resolve().with_name("calor-wrapper.json").read_text(encoding="utf-8"))
LOCK = threading.Lock()


def journal(kind, **fields):
    entry = dict(fields, time=datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%fZ"),
                 pid=os.getpid(), kind=kind)
    data = (json.dumps(entry, sort_keys=True) + "\n").encode("utf-8")
    with LOCK:
        fd = os.open(CONFIG["journal"], os.O_WRONLY | os.O_APPEND | os.O_CREAT, 0o644)
        try:
            os.write(fd, data)
        finally:
            os.close(fd)


def observe(rc, latency, stamp):
    target = CONFIG.get("observe") or {}
    if "url" in target:
        data = json.dumps(dict(cmd="check", exit=rc, latency=latency, timestamp=stamp)).encode()
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        with opener.open(urllib.request.Request(target["url"], data=data), timeout=190) as response:
            response.read()
    elif "exec" in target:
        subprocess.run([target["exec"], "check", str(rc), str(latency), stamp], check=True,
                       env=dict(os.environ, CALOR_P0_OBSERVED="1"))


def main(argv):
    command = [CONFIG["dotnet"], CONFIG["compiler"], *argv]
    sub = argv[0] if argv else ""
    journal("start", argv=argv)
    if sub == "check" and os.environ.get("CALOR_P0_SHIM_OFF") != "1":
        stamp = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
        start = time.monotonic_ns()
        # Builds the check starts are part of this observation, not agent iterations.
        rc = subprocess.call(command, env=dict(os.environ, CALOR_P0_SHIM_OFF="1"))
        latency = max(0, (time.monotonic_ns() - start) // 1000000)
        try:
            observe(rc, latency, stamp)
        except (OSError, ValueError, subprocess.SubprocessError):
            Path(__file__).with_name("observation-failed").write_text("observer unavailable")
            print("benchmark observation failed", file=sys.stderr)
            return 125
        return rc
    if sub != "mcp":
        return subprocess.call(command)
    process = subprocess.Popen(command, stdin=subprocess.PIPE)

    def pump():
        try:
            for raw in iter(sys.stdin.buffer.readline, b""):
                journal("request", line=raw.decode("utf-8", errors="replace").rstrip("\r\n"))
                process.stdin.write(raw)
                process.stdin.flush()
        except (BrokenPipeError, OSError):
            pass
        finally:
            try:
                process.stdin.close()
            except OSError:
                pass

    threading.Thread(target=pump, daemon=True).start()
    return process.wait()


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
