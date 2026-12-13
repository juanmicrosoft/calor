"""`calor` stand-in placed first on PATH for the #1820 resource-read check.

`client_resource_check.py prepare` copies this file to `<session>/bin/calor`
next to `calor-wrapper.json`. Every invocation appends a `start` line to the
journal, with the parent process. For `calor mcp ...` it adds `--verbose`, copies the client's stdin
(JSON-RPC requests, one per line) and the server's stderr (`[MCP]` log) to the
journal, and passes stdout through untouched. The real compiler runs with the
session's disposable HOME, so a session never touches the operator's ~/.calor.
"""
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import threading
import time

CONFIG = Path(__file__).resolve().with_name("calor-wrapper.json")


def _journal(path, lock, kind, **fields):
    entry = {"time": time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime()) + "Z",
             "pid": os.getpid(), "kind": kind}
    entry.update(fields)
    data = (json.dumps(entry, sort_keys=True) + "\n").encode("utf-8")
    with lock:
        fd = os.open(path, os.O_WRONLY | os.O_APPEND | os.O_CREAT, 0o644)
        try:
            os.write(fd, data)
        finally:
            os.close(fd)


def _parent():
    """The process that started this wrapper, so a shell-driven `calor mcp` is told apart."""
    ppid = os.getppid()
    try:
        command = subprocess.run(["ps", "-o", "comm=", "-p", str(ppid)], capture_output=True,
                                 text=True, timeout=5).stdout.strip()
    except (OSError, subprocess.SubprocessError):
        command = ""
    return {"pid": ppid, "command": os.path.basename(command)}


def _text(raw):
    return raw.decode("utf-8", errors="replace").rstrip("\r\n")


def main():
    config = json.loads(CONFIG.read_text(encoding="utf-8"))
    journal, lock = config["journal"], threading.Lock()
    argv = sys.argv[1:]
    is_mcp = argv[:1] == ["mcp"]
    effective = list(argv)
    if is_mcp and "--verbose" not in effective and "-v" not in effective:
        effective.append("--verbose")
    _journal(journal, lock, "start", argv=argv, effectiveArgv=effective, cwd=os.getcwd(),
             parent=_parent())
    env = dict(os.environ, HOME=config["home"], USERPROFILE=config["home"],
               DOTNET_CLI_HOME=config["home"], CALOR_TELEMETRY_OPTOUT="1",
               DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1")
    command = config["command"] + effective
    if not is_mcp:
        code = subprocess.call(command, env=env)
        _journal(journal, lock, "exit", code=code)
        return code

    child = subprocess.Popen(command, env=env, stdin=subprocess.PIPE, stderr=subprocess.PIPE)

    def forward(signum, _frame):
        if child.poll() is None:
            child.send_signal(signum)

    for signum in (signal.SIGTERM, signal.SIGINT, signal.SIGHUP):
        signal.signal(signum, forward)

    def pump_requests():
        try:
            for raw in sys.stdin.buffer:
                _journal(journal, lock, "request", line=_text(raw))
                child.stdin.write(raw)
                child.stdin.flush()
        except (BrokenPipeError, ValueError, OSError):
            pass
        finally:
            _journal(journal, lock, "stdin-eof")
            try:
                child.stdin.close()
            except OSError:
                pass

    def pump_log():
        for raw in child.stderr:
            _journal(journal, lock, "log", line=_text(raw))
            try:
                sys.stderr.buffer.write(raw)
                sys.stderr.buffer.flush()
            except (BrokenPipeError, ValueError, OSError):
                pass

    threading.Thread(target=pump_requests, daemon=True).start()
    log_thread = threading.Thread(target=pump_log, daemon=True)
    log_thread.start()
    code = child.wait()
    log_thread.join(timeout=5)
    _journal(journal, lock, "exit", code=code)
    return code


if __name__ == "__main__":
    sys.exit(main())
