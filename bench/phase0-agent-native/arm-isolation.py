#!/usr/bin/env python3
"""Ordinary pair-runner isolation. No provider, registration or spending policy."""
import argparse
import functools
import hashlib
import http.server
import json
import os
from pathlib import Path
import platform
import re
import shlex
import shutil
import signal
import subprocess
import sys
import threading
import uuid


def digest(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def contained(path, root):
    return Path(path).resolve().is_relative_to(Path(root).resolve())


def checkout_ancestor(path):
    return any((parent / ".git").exists() for parent in Path(path).resolve().parents)


def stage_product(root, compiler, destination):
    root, compiler, destination = map(lambda p: Path(p).resolve(),
                                      (root, compiler, destination))
    if contained(destination, root) or checkout_ancestor(destination):
        raise ValueError("staged product must be outside every checkout")
    tasks = root / "src/Calor.Tasks/bin/Release/net10.0"
    if compiler.parent not in [
            root / "src/Calor.Compiler/bin" / cfg / "net10.0"
            for cfg in ("Release", "Debug")]:
        raise ValueError("CLI must belong to the selected arm product")
    if digest(compiler) != digest(tasks / "calor.dll"):
        raise ValueError("CLI and Tasks compiler images differ")
    commit = subprocess.check_output(
        ["git", "-C", str(root), "rev-parse", "HEAD"], text=True).strip()
    target = destination / "tasks/net10.0"
    target.mkdir(parents=True)
    # Match the SDK package's publish closure, not bin/: class-library builds
    # omit transitive NuGet assemblies that MSBuild's task loader must find.
    result = subprocess.run(
        ["dotnet", "publish", str(root / "src/Calor.Tasks/Calor.Tasks.csproj"),
         "-c", "Release", "--no-build", "--nologo", "-v", "q",
         "-p:ErrorOnDuplicatePublishOutputFiles=false", "-o", str(target)],
        capture_output=True, text=True, timeout=120)
    if result.returncode:
        raise ValueError("product closure publish failed:\n" + result.stdout + result.stderr)
    for path in target.rglob("*"):
        if path.is_file() and (path.suffix == ".pdb" or path.name in ("calor", "calor.exe")
                               or path.name.startswith("Microsoft.Build.")):
            path.unlink()
    for name in ("Calor.Tasks.dll", "calor.dll", "calor.deps.json",
                 "calor.runtimeconfig.json", "Calor.Runtime.dll", "Microsoft.Z3.dll",
                 "Microsoft.CodeAnalysis.CSharp.dll"):
        if not (target / name).is_file():
            raise ValueError("staged product is missing " + name)
    natives = list(tasks.glob("libz3.*"))
    if not natives:
        raise ValueError("staged Tasks closure is missing host libz3")
    for native in natives:
        shutil.copyfile(native, target / native.name)
    if digest(target / "calor.dll") != digest(compiler):
        raise ValueError("published compiler differs from selected CLI")
    (destination / "Sdk").mkdir()
    shutil.copyfile(root / "src/Calor.Sdk/Sdk/Sdk.targets", destination / "Sdk/Sdk.targets")
    files = {p.relative_to(destination).as_posix(): digest(p)
             for p in sorted(destination.rglob("*")) if p.is_file()}
    return {"commit": commit, "files": files, "compilerSha256": digest(compiler)}


def scrub(workspace, shim, prompt, environment, roots):
    """Scan bytes (including binaries), link targets and names; never print payloads."""
    needles = set()
    for root in roots:
        needles.update((str(Path(root).absolute()), str(Path(root).resolve())))
    hits = []
    def inspect(label, content):
        if any(value.encode() in content or value.encode("utf-16le") in content
               for value in needles):
            hits.append(label)
    for label, root in (("workspace", Path(workspace)), ("shim", Path(shim))):
        for directory, dirs, files in os.walk(root, followlinks=False):
            for name in dirs + files:
                path = Path(directory) / name
                relative = path.relative_to(root).as_posix()
                inspect(label + "/" + relative + ":name", relative.encode())
                if path.is_symlink():
                    inspect(label + "/" + relative + ":symlink", os.readlink(path).encode())
                    # Do not let a link hide files from the tree scan.
                    if not contained(path, root):
                        hits.append(label + "/" + relative + ":external-symlink")
                elif path.is_file():
                    inspect(label + "/" + relative, path.read_bytes())
    inspect("prompt", Path(prompt).read_bytes())
    inspect("environment", Path(environment).read_bytes())
    return {"hits": sorted(set(hits)), "includesBuildOutputs": True}


def serve_observer(script, ready, errors):
    """Only acknowledge completion; hidden tests and diagnostics never cross back."""
    lock = threading.Lock()
    active = set()
    def terminate(_signal, _frame):
        for process in list(active):
            terminate_group(process)
        raise SystemExit(0)
    signal.signal(signal.SIGTERM, terminate)
    class Handler(http.server.BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass

        def do_POST(self):
            try:
                size = int(self.headers.get("Content-Length", "0"))
                if self.path != "/observe" or not 0 < size <= 1024:
                    raise ValueError("invalid observer request")
                data = json.loads(self.rfile.read(size))
                if (set(data) != {"cmd", "exit", "latency", "timestamp"}
                        or data["cmd"] not in ("build", "test", "run")
                        or type(data["exit"]) is not int
                        or type(data["latency"]) is not int or data["latency"] < 0
                        or not isinstance(data["timestamp"], str)
                        or len(data["timestamp"]) > 40):
                    raise ValueError("invalid observation fields")
                with lock:
                    process = subprocess.Popen(
                        ["bash", script, data["cmd"], str(data["exit"]),
                         str(data["latency"]), data["timestamp"]],
                        stdout=subprocess.PIPE, stderr=subprocess.PIPE, start_new_session=True)
                    active.add(process)
                    try:
                        process.communicate(timeout=180)
                    finally:
                        terminate_group(process)
                        active.discard(process)
                if process.returncode:
                    raise ValueError("observer script failed")
                self.send_response(204)
                self.end_headers()
            except (ValueError, OSError, subprocess.SubprocessError) as error:
                with open(errors, "a", encoding="utf-8") as stream:
                    stream.write(type(error).__name__ + ": observer failed\n")
                self.send_error(500, "observation failed")
    with http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
        Path(ready).write_text(str(server.server_port), encoding="utf-8")
        server.serve_forever()


def write_shim(shim, dotnet, compiler, port):
    shim = Path(shim)
    dotnet = str(Path(dotnet).resolve())
    shim.mkdir(exist_ok=True)
    # The observer client is self-contained: no harness/output paths in this tree.
    (shim / "dotnet").write_text(
        "#!" + str(Path(sys.executable).resolve()) + "\n"
        "import datetime,json,os,pathlib,subprocess,sys,time,urllib.request\n"
        "start=time.monotonic_ns()\n"
        "stamp=datetime.datetime.now(datetime.timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ')\n"
        "rc=subprocess.call([" + repr(dotnet) + "]+sys.argv[1:])\n"
        "lat=max(0,(time.monotonic_ns()-start)//1000000)\n"
        "if len(sys.argv)>1 and sys.argv[1] in ('build','test','run'):\n"
        " data=json.dumps(dict(cmd=sys.argv[1],exit=rc,latency=lat,timestamp=stamp)).encode()\n"
        " opener=urllib.request.build_opener(urllib.request.ProxyHandler({}))\n"
        " try:\n"
        "  with opener.open(urllib.request.Request("
        + repr("http://127.0.0.1:%s/observe" % port) + ",data=data),timeout=190) as r: r.read()\n"
        " except (OSError,ValueError):\n"
        "  pathlib.Path(__file__).with_name('observation-failed').write_text('observer unavailable')\n"
        "  print('benchmark observation failed',file=sys.stderr); sys.exit(125)\n"
        "sys.exit(rc)\n", encoding="utf-8")
    (shim / "dotnet").chmod(0o755)
    (shim / "calor").write_text(
        "#!/bin/sh\nexec %s %s \"$@\"\n" %
        (shlex.quote(dotnet), shlex.quote(compiler)), encoding="utf-8")
    (shim / "calor").chmod(0o755)


def clean_environment(workspace, shim):
    home = Path(workspace) / ".agent-home"
    home.mkdir(exist_ok=True)
    temp = home / "tmp"
    temp.mkdir(exist_ok=True)
    # Deliberately do not inherit repo paths, injected compiler settings,
    # provider credentials, shell startup files, or a global calor tool on PATH.
    tools = Path(shim) / "tools"
    tools.mkdir(exist_ok=True)
    for name in ("python3", "jq", "git", "node"):
        executable = shutil.which(name)
        if executable:
            target = tools / name
            target.write_text("#!/bin/sh\nexec %s \"$@\"\n" %
                              shlex.quote(str(Path(executable).resolve())), encoding="utf-8")
            target.chmod(0o755)
    env = {
        "HOME": str(home), "USERPROFILE": str(home), "DOTNET_CLI_HOME": str(home),
        "TMPDIR": str(temp), "PATH": os.pathsep.join((str(shim), str(tools), "/usr/bin", "/bin")),
        "NUGET_PACKAGES": str(Path(os.environ.get(
            "NUGET_PACKAGES", str(Path.home() / ".nuget/packages"))).resolve()),
        "DOTNET_ROOT": str(Path(shutil.which("dotnet")).resolve().parent),
        "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1",
        "CALOR_TELEMETRY_OPTOUT": "1", "DOTNET_CLI_UI_LANGUAGE": "en",
        "LANG": "en_US.UTF-8",
        # Disposable HOME cannot share servers with builds outside this boundary.
        "MSBUILDDISABLENODEREUSE": "1", "DOTNET_CLI_USE_MSBUILD_SERVER": "0",
        "UseSharedCompilation": "false",
    }
    if os.environ.get("CLAUDE_MODEL"):
        env["CLAUDE_MODEL"] = os.environ["CLAUDE_MODEL"]
    if os.environ.get("CALOR_P0_VERIFY_GATE"):
        env["CALOR_P0_VERIFY_GATE"] = os.environ["CALOR_P0_VERIFY_GATE"]
    return env


SYSTEM_TREES = ("/System", "/usr/lib", "/usr/share", "/usr/bin", "/usr/sbin",
                "/bin", "/sbin", "/Library/Apple/System")
SYSTEM_FILES = ("/", "/dev/null", "/dev/urandom", "/dev/random",
                "/private/etc/localtime", "/private/etc/hosts",
                "/private/etc/resolv.conf", "/private/etc/services")


def supported():
    return platform.system() == "Darwin" and Path("/usr/bin/sandbox-exec").is_file()


@functools.lru_cache(maxsize=1)
def runtime_paths():
    """Narrow installed runtimes and their native-library closure, not /usr/local."""
    trees = {str(Path(sys.base_prefix).resolve())}
    files = set()
    binaries = {Path(sys.executable).resolve()}
    for name in ("dotnet", "jq", "git", "node"):
        command = shutil.which(name)
        if command:
            path = Path(command).resolve()
            binaries.add(path)
            if name == "dotnet":
                trees.add(str(path.parent))
    binaries.update(Path(sys.base_prefix).resolve().rglob("*.so"))
    python_library = Path(sys.base_prefix).resolve() / "Python"
    if python_library.exists():
        binaries.add(python_library)
    if supported():
        pending = list(binaries)
        seen = set()
        while pending:
            binary = pending.pop()
            if binary in seen:
                continue
            seen.add(binary)
            result = subprocess.run(["/usr/bin/otool", "-L", str(binary)],
                                    capture_output=True, text=True, timeout=15)
            if result.returncode:
                # Shell entrypoints have no Mach-O closure.
                continue
            for line in result.stdout.splitlines()[1:]:
                library = line.strip().split(" (", 1)[0]
                if library.startswith("/") and not library.startswith(("/usr/lib/", "/System/")):
                    logical = Path(library)
                    files.add(str(logical))
                    actual = logical.resolve()
                    files.add(str(actual))
                    if actual.is_file():
                        pending.append(actual)
    files.update(str(binary) for binary in binaries if binary.is_file())
    return sorted(trees), sorted(files)


def policy(context):
    quote = json.dumps
    tag = context["logTag"]
    rules = ["(version 1)", "(allow default)",
             "(deny file-read* (with message %s))" % quote(tag),
             "(deny file-write*)",
             '(allow file-write* (literal "/dev/null"))',
             "(allow file-write* (subpath %s))" % quote(context["workspace"]),
             "(deny process-info*)", "(allow process-info* (target same-sandbox))",
             "(deny signal)", "(allow signal (target same-sandbox))",
             "(deny mach-priv-task-port)", "(deny appleevent-send)", "(deny lsopen)"]
    rules += ["(allow file-read* (subpath %s))" % quote(p) for p in context["trees"]]
    rules += ["(allow file-read* (literal %s))" % quote(p) for p in context["files"]]
    ancestors = {str(parent) for p in context["trees"] + context["files"]
                 for parent in Path(p).parents}
    rules += ["(allow file-read-metadata (literal %s))" % quote(p) for p in sorted(ancestors)]
    # Explicit denies take precedence even if an installation/cache overlaps them.
    rules += ["(deny file-read* (subpath %s) (with message %s))" % (quote(p), quote(tag))
              for p in context["forbidden"]]
    return "\n".join(rules) + "\n"


def prepare(workspace, output, product, roots, client=None, config=None, isolated=True):
    ws, out = Path(workspace).resolve(), Path(output).resolve()
    roots = [str(Path(p).resolve()) for p in roots]
    if isolated and (checkout_ancestor(ws) or (product and checkout_ancestor(product))
                     or any(contained(ws, root) or (product and contained(product, root)) for root in roots)):
        raise ValueError("workspace/product must be outside every checkout")
    if contained(out, ws) or contained(ws, out):
        raise ValueError("workspace and hidden output must not overlap")
    trees, files = runtime_paths()
    trees = list(trees) + list(SYSTEM_TREES) + [str(ws)]
    files = list(files) + list(SYSTEM_FILES)
    if product:
        trees.append(str(Path(product).resolve()))
    env_path = out / "agent-environment.json"
    env = json.loads(env_path.read_text()) if isolated else {
        "HOME": str(Path.home()), "NUGET_PACKAGES": str(Path(
            os.environ.get("NUGET_PACKAGES", str(Path.home() / ".nuget/packages"))).resolve())}
    trees.append(env["NUGET_PACKAGES"])
    if client:
        files.append(str(Path(client).resolve()))
    if config:
        path = Path(config).resolve(strict=True)
        if not path.is_dir() or path == Path.home() or any(
                contained(root, path) or contained(path, root) for root in [*roots, str(out)]):
            raise ValueError("client configuration must be a dedicated directory outside checkouts/output")
        trees.append(str(path))
        env["CLAUDE_CONFIG_DIR"] = str(path)
    if isolated:
        env_path.write_text(json.dumps(env), encoding="utf-8")
    sdk = subprocess.check_output(["dotnet", "--version"], cwd=ws, text=True).strip()
    if isolated:
        # Preserve the SDK actually selected here, including a caller's TMPDIR
        # selector, without making that external selector readable to the agent.
        (ws / "global.json").write_text(json.dumps({
            "sdk": {"version": sdk, "rollForward": "disable"}}), encoding="utf-8")
    forbidden = [*roots, str(out), str((Path.home() / ".dotnet/tools").resolve())]
    context = {
        "workspace": str(ws), "trees": sorted(set(trees)), "files": sorted(set(files)),
        "forbidden": forbidden, "logTag": "p0-isolation-" + uuid.uuid4().hex,
        "sdkVersion": sdk, "platform": platform.system(), "osVersion": platform.mac_ver()[0],
        "isolated": isolated, "home": env["HOME"] if isolated else str(Path.home()),
        "aliases": {str(ws): "$WORKSPACE", str(out): "$OUTPUT",
                    **{root: "$CHECKOUT%d" % i for i, root in enumerate(roots)},
                    str(Path.home()): "$HOME"},
    }
    if isolated and supported():
        (out / "sandbox.sb").write_text(policy(context), encoding="utf-8")
    (out / "isolation-context.json").write_text(json.dumps(context), encoding="utf-8")
    return context


def sandbox_command(output):
    return ["/usr/bin/sandbox-exec", "-f", str(Path(output) / "sandbox.sb")]


def terminate_group(process):
    try:
        os.killpg(process.pid, signal.SIGKILL)
    except ProcessLookupError:
        pass
    process.wait(timeout=5)


def launch(environment, output, argv):
    if not supported():
        raise ValueError("supported read-isolation platform: macOS (sandbox-exec)")
    def interrupted(number, _frame):
        raise SystemExit(128 + number)
    signal.signal(signal.SIGTERM, interrupted)
    signal.signal(signal.SIGINT, interrupted)
    process = subprocess.Popen(sandbox_command(output) + argv,
                               env=json.loads(Path(environment).read_text()), start_new_session=True)
    try:
        code = process.wait()
    finally:
        terminate_group(process)
    return code if code >= 0 else 128 - code


def canary(output, forbidden_files, product):
    out = Path(output)
    context = json.loads((out / "isolation-context.json").read_text())
    if not supported():
        return {"ok": None, "status": "unsupported-null-agent", "checks": []}
    ws = Path(context["workspace"])
    positive = {"workspace": ws / "spec.md", "staged-targets": Path(product) / "Sdk/Sdk.targets"}
    for file in [*positive.values(), *map(Path, forbidden_files.values())]:
        if not file.is_file():
            raise ValueError("canary requires existing regular fixture files")
    probes = {**{k: [str(v), True] for k, v in positive.items()},
              **{k: [str(v), False] for k, v in forbidden_files.items()}}
    # Probe code and forbidden names are never written inside the readable tree.
    code = (
        "import errno,json,sys\n"
        "checks=[]\n"
        "for name,(path,expected) in json.loads(sys.argv[1]).items():\n"
        " try:\n"
        "  with open(path,'rb') as f: f.read(1)\n"
        "  readable=True; denied=False\n"
        " except OSError as e:\n"
        "  readable=False; denied=e.errno in (errno.EACCES,errno.EPERM)\n"
        " checks.append(dict(name=name,expectedReadable=expected,readable=readable,"
        "ok=(readable if expected else denied)))\n"
        "print(json.dumps(checks))\n")
    env = json.loads((out / "agent-environment.json").read_text())
    result = subprocess.run(
        [*sandbox_command(out), str(Path(sys.executable).resolve()), "-c", code, json.dumps(probes)],
        cwd=ws / "src", env=env, capture_output=True, text=True, timeout=30)
    if result.returncode:
        raise ValueError("sandbox canary process failed; no agent may start")
    checks = json.loads(result.stdout)
    sdk = subprocess.run([*sandbox_command(out), str(Path(shutil.which("dotnet")).resolve()), "--version"],
                         cwd=ws / "src", env=env, capture_output=True, text=True, timeout=30)
    checks.append({"name": "sdk-selection", "ok": sdk.returncode == 0
                   and sdk.stdout.strip() == context["sdkVersion"]})
    record = {"ok": all(x["ok"] for x in checks), "status": "executed", "checks": checks}
    (out / "isolation-canary.json").write_text(json.dumps(record), encoding="utf-8")
    if not record["ok"]:
        raise ValueError("sandbox canary failed; no agent may start")
    return record


def first_file(directory, pattern):
    files = sorted(p for p in Path(directory).rglob(pattern) if p.is_file())
    if not files:
        raise ValueError("canary fixture file is missing")
    return files[0]


def allowed(path, context):
    path = Path(path).resolve()
    if any(contained(path, root) for root in context["forbidden"]):
        return False
    return str(path) in context["files"] or any(contained(path, root) for root in context["trees"])


def display_path(path, context):
    text = str(path)
    for root, name in sorted(context["aliases"].items(), key=lambda x: -len(x[0])):
        if text == root or text.startswith(root + "/"):
            return name + text[len(root):]
    return text


def named_paths(tool, context):
    payload = tool.get("input", {})
    if not isinstance(payload, dict):
        return []
    candidates = []
    if tool.get("name") in ("Bash", "bash", "shell", "terminal"):
        command = payload.get("command", "")
        if not isinstance(command, str):
            return []
        # Literal file names only. Shell-generated paths cannot be inferred
        # from a transcript; the OS boundary is the authority for those reads.
        candidates += re.findall(r"""["']((?:/|~/|\$HOME/|\.\.?/)[^"'\n]+)["']""", command)
        try:
            words = shlex.split(command)
        except ValueError:
            words = []
        candidates += [word for word in words if word and not word.startswith("-")
                       and "://" not in word and not any(c in word for c in "()\n;|<>=")]
        unquoted = command
        for value in sorted(candidates, key=len, reverse=True):
            unquoted = unquoted.replace(value, "")
        unquoted = re.sub(r"\w+://[^\s\"']+", "", unquoted)
        candidates += re.findall(r"""(?<![\w:])(/[^ \t\n"'();|<>]+)""", unquoted)
    else:
        keys = ("file_path", "path", "directory", "target_file", "file")
        if tool.get("name") in ("Glob", "glob"):
            keys += ("pattern",)
        for key in keys:
            value = payload.get(key)
            if isinstance(value, str):
                candidates.append(value)
    result = {}
    for name in candidates:
        expanded = name.replace("$HOME/", context["home"] + "/", 1)
        if expanded.startswith("~/"):
            expanded = context["home"] + expanded[1:]
        path = Path(expanded)
        if not path.is_absolute():
            path = Path(context["workspace"]) / "src" / path
        path = path.resolve()
        if not allowed(path, context):
            result[str(path)] = name
    return list(result.items())


def outside_attempts(transcript, context):
    events = [json.loads(line) for line in Path(transcript).read_text().splitlines() if line.strip()]
    uses, results = [], {}
    for event in events:
        message = event.get("message") or {}
        blocks = message.get("content", [])
        if not isinstance(blocks, list):
            continue
        for block in blocks:
            if not isinstance(block, dict):
                continue
            if block.get("type") == "tool_use":
                uses.append(block)
            elif block.get("type") == "tool_result":
                results[block.get("tool_use_id")] = block
    attempts = []
    for tool in uses:
        result = results.get(tool.get("id"))
        content = result.get("content", "") if result else ""
        if isinstance(content, list):
            content = "\n".join(x.get("text", "") if isinstance(x, dict) else x
                                for x in content if isinstance(x, (dict, str)))
        elif not isinstance(content, str):
            content = ""
        paths = named_paths(tool, context)
        for path, spelling in paths:
            failed = None
            if result is not None:
                denied_lines = [line for line in content.splitlines()
                                if re.search(r"permission denied|operation not permitted|access denied",
                                             line, re.I)]
                denied = any(path in line or spelling in line for line in denied_lines)
                error = result.get("is_error") or re.search(r"Exit code:\s*[1-9][0-9]*", content)
                if denied or (len(paths) == 1 and (error or denied_lines)):
                    failed = True
                elif not error:
                    failed = False
            attempts.append({"tool": tool.get("name"), "toolUseId": tool.get("id"),
                             "path": display_path(path, context), "failed": failed,
                             "source": "transcript"})
    return attempts


def denial_log(output):
    out = Path(output)
    context = json.loads((out / "isolation-context.json").read_text())
    if not context["isolated"] or not supported():
        return {"status": "not-applicable", "entries": []}
    result = subprocess.run(
        ["/usr/bin/log", "show", "--last", "2h", "--style", "ndjson", "--predicate",
         'process == "kernel" AND eventMessage CONTAINS "%s"' % context["logTag"]],
        capture_output=True, text=True, timeout=30)
    if result.returncode:
        return {"status": "unavailable", "reason": "OS log access refused", "entries": []}
    entries = []
    for line in result.stdout.splitlines():
        row = json.loads(line)
        message = row.get("eventMessage", "")
        match = re.search(r"Sandbox: (.*?)\(\d+\) deny\(\d+\) (file-read-\S+) (.*)", message)
        if match:
            entries.append({"tool": match[1], "operation": match[2],
                            "path": display_path(match[3], context), "failed": True,
                            "timestamp": row.get("timestamp"), "source": "seatbelt"})
    return {"status": "collected", "entries": entries,
            "limitation": "OS logs may be rate limited; transcript paths are literal observations, not a syscall audit."}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    p = sub.add_parser("stage")
    for key in ("root", "compiler", "destination"):
        p.add_argument(key)
    p = sub.add_parser("scrub")
    for key in ("workspace", "shim", "prompt", "environment"):
        p.add_argument(key)
    p.add_argument("roots", nargs="+")
    p = sub.add_parser("observe")
    for key in ("script", "ready", "errors"):
        p.add_argument(key)
    p = sub.add_parser("shim")
    for key in ("directory", "dotnet", "compiler", "port"):
        p.add_argument(key)
    p = sub.add_parser("environment")
    p.add_argument("workspace")
    p.add_argument("shim")
    p = sub.add_parser("exec")
    p.add_argument("environment")
    p.add_argument("--sandbox-output")
    p.add_argument("argv", nargs=argparse.REMAINDER)
    p = sub.add_parser("launch")
    p.add_argument("environment")
    p.add_argument("output")
    p.add_argument("argv", nargs=argparse.REMAINDER)
    p = sub.add_parser("prepare")
    for key in ("workspace", "output", "product"):
        p.add_argument(key)
    p.add_argument("--root", action="append", required=True)
    p.add_argument("--client")
    p.add_argument("--config")
    p.add_argument("--off", action="store_true")
    p = sub.add_parser("canary")
    for key in ("output", "product", "pair", "repo", "arm"):
        p.add_argument(key)
    p = sub.add_parser("attempts")
    p.add_argument("output")
    p = sub.add_parser("denials")
    p.add_argument("output")
    args = parser.parse_args()
    if args.command == "stage":
        print(json.dumps(stage_product(args.root, args.compiler, args.destination)))
    elif args.command == "scrub":
        print(json.dumps(scrub(args.workspace, args.shim, args.prompt, args.environment, args.roots)))
    elif args.command == "observe":
        serve_observer(args.script, args.ready, args.errors)
    elif args.command == "shim":
        write_shim(args.directory, args.dotnet, args.compiler, args.port)
    elif args.command == "environment":
        print(json.dumps(clean_environment(args.workspace, args.shim)))
    elif args.command == "exec":
        argv = args.argv[1:] if args.argv[:1] == ["--"] else args.argv
        if args.sandbox_output:
            if not supported():
                raise ValueError("supported read-isolation platform: macOS (sandbox-exec)")
            argv = sandbox_command(args.sandbox_output) + argv
        os.execvpe(argv[0], argv, json.loads(Path(args.environment).read_text()))
    elif args.command == "launch":
        argv = args.argv[1:] if args.argv[:1] == ["--"] else args.argv
        sys.exit(launch(args.environment, args.output, argv))
    elif args.command == "prepare":
        prepare(args.workspace, args.output, args.product, args.root,
                args.client, args.config, not args.off)
    elif args.command == "canary":
        pair, repo = Path(args.pair), Path(args.repo)
        files = {
            "reference": first_file(pair / "reference", "*.*"),
            "active-syntax": first_file(repo / "tests/TestData/ActiveSyntax/bench/phase0-agent-native/pairs", "*.calr"),
            "epoch": repo / "bench/phase0-agent-native/epochs/active-syntax-030-null/pins.json",
            "heldout": first_file(Path(args.output) / "heldout", "*.cs"),
            "arm-checkout": first_file(Path(args.arm) / "docs/syntax-reference", "*.md"),
        }
        print(json.dumps(canary(args.output, files, args.product)))
    elif args.command == "attempts":
        out = Path(args.output)
        context = json.loads((out / "isolation-context.json").read_text())
        transcript = out / "transcript.jsonl"
        print(json.dumps(outside_attempts(transcript, context) if transcript.is_file() else []))
    elif args.command == "denials":
        print(json.dumps(denial_log(args.output)))


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, subprocess.SubprocessError) as error:
        print("isolation: " + str(error), file=sys.stderr)
        sys.exit(3)
