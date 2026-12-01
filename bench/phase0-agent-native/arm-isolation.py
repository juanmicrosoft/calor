#!/usr/bin/env python3
"""Ordinary pair-runner isolation. No provider, registration or spending policy."""
import argparse
import hashlib
import http.server
import json
import os
from pathlib import Path
import shlex
import shutil
import subprocess
import sys
import threading
import urllib.request


def digest(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def contained(path, root):
    return Path(path).resolve().is_relative_to(Path(root).resolve())


def stage_product(root, compiler, destination):
    root, compiler, destination = map(lambda p: Path(p).resolve(),
                                      (root, compiler, destination))
    if contained(destination, root):
        raise ValueError("staged product must be outside the arm checkout")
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
                    result = subprocess.run(
                        ["bash", script, data["cmd"], str(data["exit"]),
                         str(data["latency"]), data["timestamp"]],
                        capture_output=True, timeout=180)
                if result.returncode:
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
    shim.mkdir(exist_ok=True)
    # The observer client is self-contained: no harness/output paths in this tree.
    (shim / "dotnet").write_text(
        "#!" + sys.executable + "\n"
        "import datetime,json,os,subprocess,sys,time,urllib.request\n"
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
        " except Exception:\n"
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
    p.add_argument("argv", nargs=argparse.REMAINDER)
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
        os.execvpe(argv[0], argv, json.loads(Path(args.environment).read_text()))


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, subprocess.SubprocessError) as error:
        print("isolation: " + str(error), file=sys.stderr)
        sys.exit(3)
