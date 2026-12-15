#!/usr/bin/env python3
"""Ordinary pair isolation and attested subscription-client admission."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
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
import stat
import subprocess
import sys
import threading
import unicodedata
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


OBSERVER_STDERR_TAIL = 2000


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
                        or data["cmd"] not in ("build", "test", "run", "check")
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
                        _, stderr = process.communicate(timeout=180)
                    finally:
                        terminate_group(process)
                        active.discard(process)
                if process.returncode:
                    raise subprocess.CalledProcessError(process.returncode, "observer", stderr=stderr)
                self.send_response(204)
                self.end_headers()
            except (ValueError, OSError, subprocess.SubprocessError) as error:
                # The cause stays in the harness-side errors file; the agent sees only a 500.
                tail = (getattr(error, "stderr", None) or b"")[-OBSERVER_STDERR_TAIL:]
                with open(errors, "a", encoding="utf-8") as stream:
                    stream.write(type(error).__name__ + ": observer failed\n")
                    if tail:
                        stream.write(tail.decode("utf-8", "replace").rstrip("\n") + "\n")
                self.send_error(500, "observation failed")
    with http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
        Path(ready).write_text(str(server.server_port), encoding="utf-8")
        server.serve_forever()


def write_tool_shim(shim, tool, real, count, port):
    """The agent-side shim of a command-toolchain arm type (#1827): run the real tool,
    then post the journal command its subcommand counts as to the trusted observer."""
    shim = Path(shim)
    shim.mkdir(exist_ok=True)
    mapping = {sub: cmd for cmd, subs in count.items() for sub in subs}
    (shim / tool).write_text(
        "#!" + str(Path(sys.executable).resolve()) + "\n"
        "import datetime,json,os,pathlib,subprocess,sys,time,urllib.request\n"
        "real=" + repr(str(Path(real).resolve())) + "\n"
        "start=time.monotonic_ns()\n"
        "stamp=datetime.datetime.now(datetime.timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ')\n"
        "rc=subprocess.call([real]+sys.argv[1:])\n"
        "lat=max(0,(time.monotonic_ns()-start)//1000000)\n"
        "cmd=" + repr(mapping) + ".get(sys.argv[1] if len(sys.argv)>1 else '')\n"
        "if cmd:\n"
        " data=json.dumps(dict(cmd=cmd,exit=rc,latency=lat,timestamp=stamp)).encode()\n"
        " opener=urllib.request.build_opener(urllib.request.ProxyHandler({}))\n"
        " try:\n"
        "  with opener.open(urllib.request.Request("
        + repr("http://127.0.0.1:%s/observe" % port) + ",data=data),timeout=190) as r: r.read()\n"
        " except (OSError,ValueError):\n"
        "  pathlib.Path(__file__).with_name('observation-failed').write_text('observer unavailable')\n"
        "  print('benchmark observation failed',file=sys.stderr); sys.exit(125)\n"
        "sys.exit(rc)\n", encoding="utf-8")
    (shim / tool).chmod(0o755)


def library_closure(binary):
    """A Mach-O binary and the non-system libraries it loads (empty off macOS)."""
    files, pending, seen = set(), [Path(binary).resolve()], set()
    while pending and supported():
        current = pending.pop()
        if current in seen:
            continue
        seen.add(current)
        files.add(str(current))
        result = subprocess.run(["/usr/bin/otool", "-L", str(current)], capture_output=True, text=True, timeout=15)
        if result.returncode:
            continue
        for line in result.stdout.splitlines()[1:]:
            library = line.strip().split(" (", 1)[0]
            if library.startswith("/") and not library.startswith(("/usr/lib/", "/System/")):
                files.add(library)
                if Path(library).resolve().is_file():
                    pending.append(Path(library).resolve())
    return sorted(files)


def write_shim(shim, dotnet, compiler, port, calor_wrapper=None):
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
    if calor_wrapper:
        # Initialized arms (#1651): journal primer reads and observe `calor check`.
        source = Path(calor_wrapper).read_text(encoding="utf-8").split("\n", 1)[1]
        (shim / "calor").write_text("#!" + str(Path(sys.executable).resolve()) + "\n" + source,
                                    encoding="utf-8")
        (shim / "calor-wrapper.json").write_text(json.dumps({
            "dotnet": dotnet, "compiler": compiler, "journal": str(shim / "calor-journal.jsonl"),
            "observe": {"url": "http://127.0.0.1:%s/observe" % port}}), encoding="utf-8")
    else:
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
        "TMPDIR": str(temp), "CLAUDE_CODE_TMPDIR": str(temp),
        # zsh ignores TMPDIR for here-documents and defaults to /tmp/zsh, which the
        # profile denies; the write then truncates the target to an empty file (#1985).
        "TMPPREFIX": str(temp / "zsh"),
        "PATH": os.pathsep.join((str(shim), str(tools), "/usr/bin", "/bin")),
        "NUGET_PACKAGES": str(Path(os.environ.get(
            "NUGET_PACKAGES", str(Path.home() / ".nuget/packages"))).resolve()),
        "DOTNET_ROOT": str(Path(shutil.which("dotnet")).resolve().parent) if shutil.which("dotnet") else "",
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
                "/bin", "/sbin", "/Library/Apple/System",
                # bash and git startup read the timezone database (#1811, 0.33 record).
                "/private/var/db/timezone")
SYSTEM_FILES = ("/", "/dev/null", "/dev/urandom", "/dev/random",
                "/private/etc/localtime", "/private/etc/hosts",
                "/private/etc/resolv.conf", "/private/etc/services",
                # Claude Code 2.1.326 reads the automount map at startup (A-1.14.2).
                "/private/etc/auto_master",
                # bash reads the unified-logging filter and git the dtrace helper at startup
                # (#1811, 0.33 record). Read-only; siblings stay denied.
                "/Library/Preferences/Logging/com.apple.diagnosticd.filter.plist",
                "/dev/dtracehelper",
                # sh resolves the shell-selector link and bash opens the controlling terminal
                # at startup (#1811 codex-a1-033c; #1831). Read-only; siblings stay denied.
                "/private/var/select/sh",
                "/dev/tty")
# macOS root compatibility links. getaddrinfo reaches mDNSResponder through
# /var/run, so without link metadata even "localhost" fails (ENOTFOUND).
ROOT_LINKS = ("/etc", "/tmp", "/var")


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
    python_library = Path(sys.base_prefix).resolve() / "Python"
    if python_library.exists():
        binaries.add(python_library)
    if supported():
        # Extension modules feed only the library closure below. Without a
        # sandbox there is no closure to compute, and a system Python's prefix
        # is /usr, so the scan would walk the whole OS tree.
        binaries.update(Path(sys.base_prefix).resolve().rglob("*.so"))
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
             *["(allow file-write* (subpath %s))" % quote(p) for p in context.get("writable", [])],
             "(deny process-info*)", "(allow process-info* (target same-sandbox))",
             "(deny signal)", "(allow signal (target same-sandbox))",
             "(deny mach-priv-task-port)", "(deny appleevent-send)", "(deny lsopen)"]
    rules += ["(allow file-read* (subpath %s))" % quote(p) for p in context["trees"]]
    rules += ["(allow file-read* (literal %s))" % quote(p) for p in context["files"]]
    ancestors = {str(parent) for p in context["trees"] + context["files"]
                 for parent in Path(p).parents} | set(ROOT_LINKS)
    rules += ["(allow file-read-metadata (literal %s))" % quote(p) for p in sorted(ancestors)]
    # Explicit denies take precedence even if an installation/cache overlaps them.
    rules += ["(deny file-read* (subpath %s) (with message %s))" % (quote(p), quote(tag))
              for p in context["forbidden"]]
    return "\n".join(rules) + "\n"


def prepare(workspace, output, product, roots, client=None, config=None, isolated=True, deny_roots=(),
            sdk=True, client_trees=(), config_env="CLAUDE_CONFIG_DIR", config_writable=False,
            executables=()):
    ws, out = Path(workspace).resolve(), Path(output).resolve()
    roots = [str(Path(p).resolve()) for p in roots]
    if isolated and (checkout_ancestor(ws) or (product and checkout_ancestor(product))
                     or any(contained(ws, root) or (product and contained(product, root)) for root in roots)):
        raise ValueError("workspace/product must be outside every checkout")
    if contained(out, ws) or contained(ws, out):
        raise ValueError("workspace and hidden output must not overlap")
    trees, files = runtime_paths()
    trees = list(trees) + list(SYSTEM_TREES) + [str(ws)]
    files = list(files) + list(SYSTEM_FILES) + [str(Path(p).resolve()) for p in SYSTEM_FILES]
    if product:
        trees.append(str(Path(product).resolve()))
    env_path = out / "agent-environment.json"
    env = json.loads(env_path.read_text()) if isolated else {
        "HOME": str(Path.home()), "NUGET_PACKAGES": str(Path(
            os.environ.get("NUGET_PACKAGES", str(Path.home() / ".nuget/packages"))).resolve())}
    trees.append(env["NUGET_PACKAGES"])
    if client:
        files.append(str(Path(client).resolve()))
    # A client installed as a directory (Codex: the cask's version root, #1651).
    for tree in client_trees:
        resolved = Path(tree).resolve(strict=True)
        if not resolved.is_dir() or any(contained(resolved, root) or contained(root, resolved) for root in roots):
            raise ValueError("client install tree must be a directory outside every checkout")
        trees.append(str(resolved))
    # Toolchain executables of a command arm type (#1827), with their libraries.
    # A symlinked launcher (and each link on its chain) stays readable by its own
    # path: the checks run it by that name, as the agent's PATH does.
    for executable in executables:
        files.append(str(Path(executable).absolute()))
        files.extend(library_closure(executable))
    writable = []
    if config:
        path = Path(config).resolve(strict=True)
        if not path.is_dir() or path == Path.home() or any(
                contained(root, path) or contained(path, root) for root in [*roots, str(out)]):
            raise ValueError("client configuration must be a dedicated directory outside checkouts/output")
        trees.append(str(path))
        env[config_env] = str(path)
        if config_writable:
            # The client keeps its own credentials and session state here (CODEX_HOME).
            writable.append(str(path))
    if isolated:
        env_path.write_text(json.dumps(env), encoding="utf-8")
    # A non-.NET arm type (#1827) selects no SDK; only unisolated runs reach here.
    sdk = subprocess.check_output(["dotnet", "--version"], cwd=ws / "src", text=True).strip() if sdk else None
    if isolated and sdk:
        # Preserve the SDK actually selected here, including a caller's TMPDIR
        # selector, without making that external selector readable to the agent.
        (ws / "global.json").write_text(json.dumps({
            "sdk": {"version": sdk, "rollForward": "disable"}}), encoding="utf-8")
    forbidden = [*roots, str(out), str((Path.home() / ".dotnet/tools").resolve()),
                 *(str(Path(root).resolve()) for root in deny_roots)]
    context = {
        "workspace": str(ws), "trees": sorted(set(trees)), "files": sorted(set(files)),
        "forbidden": forbidden, "logTag": "p0-isolation-" + uuid.uuid4().hex,
        "writable": writable,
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


STAGE1_MODEL = "claude-opus-5-5"
TOKEN_FD_ENV = "CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR"


def strict_json(text):
    def unique(items):
        result = {}
        for key, value in items:
            if key in result:
                raise ValueError("duplicate JSON field")
            result[key] = value
        return result
    return json.loads(text, object_pairs_hook=unique)


def valid_client_version(version):
    return isinstance(version, str) and re.fullmatch(r"\d+\.\d+\.\d+(?: \([A-Za-z0-9 ._-]+\))?", version)


def subscription_environment(env, context):
    forbidden_prefixes = ("ANTHROPIC_", "CLAUDE_CODE_USE_", "AWS_", "GOOGLE_", "AZURE_",
                          "BEDROCK_", "VERTEX_", "OPENAI_")
    forbidden_names = {TOKEN_FD_ENV, "CLAUDE_CODE_OAUTH_TOKEN", "CLAUDE_CODE_REMOTE",
                       "CLAUDE_CONFIG_DIR", "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY"}
    if any(key.upper().startswith(forbidden_prefixes) or key.upper() in forbidden_names
           or "BASE_URL" in key.upper() or "PROVIDER" in key.upper() for key in env):
        raise ValueError("subscription admission rejects provider, credential, proxy or remote environment overrides")
    if env.get("CLAUDE_MODEL") != STAGE1_MODEL:
        raise ValueError("subscription admission requires the exact Stage-1 model")
    if env.get("HOME") != str(Path(context["workspace"]) / ".agent-home"):
        raise ValueError("subscription admission requires a fresh workspace home")
    if not context["isolated"]:
        raise ValueError("subscription admission requires read isolation")


def read_oauth_token(path, context):
    path = Path(path).absolute()
    if (path.is_symlink() or checkout_ancestor(path)
            or any(contained(path, root) for root in
                   [context["workspace"], *context["forbidden"], *context["trees"]])
            or str(path.resolve()) in context["files"]):
        raise ValueError("OAuth token file must be outside every checkout, output and readable tree, and not a symlink")
    descriptor = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
    with os.fdopen(descriptor, "rb") as stream:
        metadata = os.fstat(stream.fileno())
        if (not stat.S_ISREG(metadata.st_mode) or metadata.st_uid != os.getuid()
                or stat.S_IMODE(metadata.st_mode) != 0o600 or metadata.st_nlink != 1):
            raise ValueError("OAuth token file must be a single-link regular file owned by this uid with mode 0600")
        token = stream.read(4099)
    if len(token) > 4098:
        raise ValueError("OAuth token file exceeds the single-line size limit")
    if token.endswith(b"\r\n"):
        token = token[:-2]
    elif token.endswith(b"\n"):
        token = token[:-1]
    if not token or len(token) > 4096 or any(byte <= 32 or byte >= 127 for byte in token):
        raise ValueError("OAuth token file must contain one nonempty ASCII token line of at most 4096 bytes")
    return token, {"path": str(path.resolve()), "mode": "0600"}


@contextmanager
def client_process(environment, output, argv, oauth_token_file=None, capture=False):
    if not supported():
        raise ValueError("supported read-isolation platform: macOS (sandbox-exec)")
    env = strict_json(Path(environment).read_text())
    context = strict_json((Path(output) / "isolation-context.json").read_text())
    if not isinstance(env, dict) or not isinstance(context, dict):
        raise ValueError("client environment and isolation context must be JSON objects")
    token, token_metadata, read_end = None, None, None
    try:
        if oauth_token_file:
            subscription_environment(env, context)
            token, token_metadata = read_oauth_token(oauth_token_file, context)
            read_end, write_end = os.pipe()
            try:
                # Bound the write to an atomic pipe write before starting the reader.
                if len(token) > os.fpathconf(write_end, "PC_PIPE_BUF"):
                    raise ValueError("OAuth token exceeds the inherited pipe's atomic-write limit")
                if os.write(write_end, token) != len(token):
                    raise ValueError("OAuth token pipe write was incomplete")
            finally:
                os.close(write_end)
            env[TOKEN_FD_ENV] = str(read_end)
        command = sandbox_command(output)
        if read_end is not None:
            # /dev/fd opens need a literal read grant; no directory or token-file access.
            profile = (Path(output) / "sandbox.sb").read_text()
            profile += '(allow file-read* (literal "/dev/fd/%d"))\n' % read_end
            command = ["/usr/bin/sandbox-exec", "-p", profile]
        process = subprocess.Popen(
            command + argv, env=env, start_new_session=True,
            cwd=context["workspace"] if oauth_token_file or capture else None,
            pass_fds=(read_end,) if read_end is not None else (),
            stdout=subprocess.PIPE if capture or token else None,
            stderr=subprocess.PIPE if capture or token else None)
    finally:
        if read_end is not None:
            os.close(read_end)
    try:
        yield process, token, token_metadata
    finally:
        terminate_group(process)


def copy_redacted(source, destination, token):
    pending = b""
    while chunk := source.read1(65536):
        pending += chunk
        while (position := pending.find(token)) >= 0:
            destination.write(pending[:position] + b"[REDACTED]")
            pending = pending[position + len(token):]
        keep = len(token) - 1
        if len(pending) > keep:
            destination.write(pending[:len(pending) - keep])
            pending = pending[len(pending) - keep:]
        destination.flush()
    destination.write(pending)
    destination.flush()


def launch(environment, output, argv, oauth_token_file=None):
    def interrupted(number, _frame):
        raise SystemExit(128 + number)
    signal.signal(signal.SIGTERM, interrupted)
    signal.signal(signal.SIGINT, interrupted)
    with client_process(environment, output, argv, oauth_token_file) as (process, token, _):
        if token:
            with ThreadPoolExecutor(max_workers=2) as streams:
                copies = [streams.submit(copy_redacted, process.stdout, sys.stdout.buffer, token),
                          streams.submit(copy_redacted, process.stderr, sys.stderr.buffer, token)]
                try:
                    code = process.wait()
                finally:
                    terminate_group(process)
                for copy in copies:
                    copy.result()
        else:
            code = process.wait()
    return code if code >= 0 else 128 - code


def billing_admission(version):
    return {"method": "oauth_token_fd", "subscription": "maintainer-attested Max",
            "creditsOff": "maintainer-attested", "cliVersion": version}


def admit(environment, output, client, oauth_token_file):
    out = Path(output)
    record = {"admitted": False}
    try:
        with client_process(environment, out, [client, "auth", "status", "--json"],
                            oauth_token_file, capture=True) as (process, _, token_metadata):
            stdout, _ = process.communicate(timeout=30)
            try:
                status = strict_json(stdout)
            except (ValueError, UnicodeError):
                raise ValueError("client auth status is not valid JSON") from None
            if not isinstance(status, dict) or status.get("loggedIn") is not True:
                raise ValueError("client auth status is not logged in")
            if status.get("authMethod") != "oauth_token" or "apiKeySource" in status:
                raise ValueError("client auth status is not OAuth-token-only authentication")
            if status.get("apiProvider") != "firstParty":
                raise ValueError("client auth status is not first-party")
            if process.returncode != 0:
                raise ValueError("client auth status command failed")
        with client_process(environment, out, [client, "--version"], capture=True) as (process, _, _):
            stdout, _ = process.communicate(timeout=30)
            version = stdout.decode("ascii").strip()
            if process.returncode or not valid_client_version(version):
                raise ValueError("client version could not be established")
        record.update({
            "admitted": True, "billingAdmission": billing_admission(version),
            "authStatus": {"loggedIn": True, "authMethod": "oauth_token", "apiProvider": "firstParty"},
            "tokenFile": token_metadata, "tokenValidatedByAuthStatus": False,
            "limitation": "Subscription and credits-OFF are maintainer attestations, not machine-verified billing guarantees.",
        })
    except (ValueError, OSError, subprocess.SubprocessError) as error:
        record["reason"] = (str(error) if isinstance(error, ValueError) and not isinstance(error, UnicodeError)
                            else "client-admission-process-failed")
        raise ValueError(record["reason"]) from None
    finally:
        (out / "client-admission.json").write_text(json.dumps(record) + "\n")
    return record


HEURISTIC_MODES = ("invalidate", "flag")
TEMP_ROOTS = ("/tmp", "/private/tmp")


def outside_verdict(attempts, mode="invalidate", denials=()):
    """Whether the transcript's outside attempts invalidate the run.

    invalidate (the default): any attempt that did not fail and does not name a path
    known to be absent invalidates the run as outside-read.
    flag (#1811, 0.33 record): only a successful attempt on a path that exists outside the
    boundary invalidates. Attempts whose target is absent or unknowable are flagged and the
    run stays valid. Any recorded Seatbelt denial invalidates the run as sandbox-denial, which
    run-arms-epoch.py treats as the registered isolation abort."""
    if mode not in HEURISTIC_MODES:
        raise ValueError("unknown heuristic outside-read mode %r" % mode)
    open_attempts = [a for a in attempts if a.get("failed") is False and a.get("exists") is not False]
    if mode == "invalidate":
        return {"invalid": bool(open_attempts), "flagged": []}
    if denials:
        return {"invalid": True, "reason": "sandbox-denial", "flagged": []}
    # A bare system temp root (cd /tmp, rm -rf /tmp/x) names no content; with no Seatbelt
    # denial nothing outside was read (#1831 pilot). Its children stay ordinary paths.
    read = [a for a in open_attempts if a.get("exists") is True and a.get("path") not in TEMP_ROOTS]
    return {"invalid": bool(read), "flagged": [] if read else open_attempts}


class BillingStop(ValueError):
    pass


def billing_check(output, model, pins=None):
    out = Path(output)
    transcripts = list(out.rglob("transcript.jsonl"))
    record = {"ok": False, "model": model, "rateLimitObservation": "unobserved",
              "rateLimitEvents": 0, "initEvents": 0}
    destination = out / "billing-check.json"
    try:
        if model != STAGE1_MODEL or len(transcripts) != 1:
            raise BillingStop("missing-or-ambiguous-billing-transcript")
        transcript = transcripts[0]
        destination = transcript.with_name("billing-check.json")
        admission = strict_json(transcript.with_name("client-admission.json").read_text())
        billing = admission.get("billingAdmission", {})
        version = billing.get("cliVersion")
        if (admission.get("admitted") is not True or not valid_client_version(version)
                or billing != billing_admission(version)
                or admission.get("authStatus") != {
                    "loggedIn": True, "authMethod": "oauth_token", "apiProvider": "firstParty"}):
            raise BillingStop("missing-or-invalid-client-admission")
        if pins:
            path = Path(pins)
            data = strict_json(path.read_text())
            if "billingAdmission" in data and data["billingAdmission"] != billing:
                raise BillingStop("client-admission-changed-within-epoch")
            data["billingAdmission"] = billing
            data["agentVersion"] = version
            temporary = path.with_suffix(".tmp")
            temporary.write_text(json.dumps(data, indent=2) + "\n")
            temporary.replace(path)
        with transcript.open() as stream:
            for line in stream:
                if not line.strip():
                    continue
                event = strict_json(line)
                if not isinstance(event, dict):
                    raise BillingStop("malformed-billing-event")
                if re.search(r"usage_limit_reached|model_requires_usage_credits|authentication_error|"
                             r"oauth_token_expired|invalid_api_key", json.dumps(event)):
                    raise BillingStop("quota-or-auth-refusal")
                if (event.get("type") == "error" or event.get("type") == "result" and
                        (event.get("is_error") is True or str(event.get("subtype", "")).startswith("error"))):
                    raise BillingStop("client-error-pauses-study")
                if (event.get("type") == "system" and event.get("subtype") == "init"
                        and event.get("parent_tool_use_id") is None):
                    record["initEvents"] += 1
                    if event.get("apiKeySource") != "none":
                        raise BillingStop("init-api-key-source-not-none")
                    if event.get("model") != model:
                        raise BillingStop("init-model-mismatch")
                if event.get("type") == "rate_limit_event":
                    record["rateLimitObservation"] = "observed"
                    record["rateLimitEvents"] += 1
                    info = event.get("rate_limit_info")
                    if not isinstance(info, dict):
                        raise BillingStop("malformed-rate-limit-event")
                    for key in ("isUsingOverage", "overageInUse", "overageEnabled"):
                        if key in info and type(info[key]) is not bool:
                            raise BillingStop("malformed-overage-status")
                        if info.get(key) is True:
                            raise BillingStop("paid-overage-enabled-or-in-use")
                    if info.get("overageStatus") in ("allowed", "allowed_warning"):
                        raise BillingStop("paid-overage-available")
                    if info.get("status") == "rejected":
                        raise BillingStop("subscription-quota-rejected")
                    if any(info.get(key) not in (None, "allowed", "allowed_warning", "rejected")
                           for key in ("status", "overageStatus")):
                        raise BillingStop("unknown-rate-limit-status")
        if not record["initEvents"]:
            raise BillingStop("missing-init-billing-event")
        record["ok"] = True
    except (ValueError, OSError, AttributeError) as error:
        reason = str(error) if isinstance(error, BillingStop) else "missing-or-invalid-billing-data"
        record["reason"] = reason
        raise BillingStop(reason) from None
    finally:
        destination.write_text(json.dumps(record) + "\n")
    return record


def canary(output, forbidden_files, product, toolchain="dotnet"):
    out = Path(output)
    context = json.loads((out / "isolation-context.json").read_text())
    if not supported():
        return {"ok": None, "status": "unsupported-null-agent", "checks": []}
    ws = Path(context["workspace"])
    positive = {"workspace": ws / "spec.md"}
    if toolchain == "dotnet":
        positive["staged-targets"] = Path(product) / "Sdk/Sdk.targets"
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
        "import socket\n"
        "try: socket.getaddrinfo('localhost',None); resolved=True\n"
        "except OSError: resolved=False\n"
        "checks.append(dict(name='name-resolution',ok=resolved))\n"
        "print(json.dumps(checks))\n")
    env = json.loads((out / "agent-environment.json").read_text())
    result = subprocess.run(
        [*sandbox_command(out), str(Path(sys.executable).resolve()), "-c", code, json.dumps(probes)],
        cwd=ws / "src", env=env, capture_output=True, text=True, timeout=30)
    if result.returncode:
        raise ValueError("sandbox canary process failed; no agent may start")
    checks = json.loads(result.stdout)
    sdk_ok, selected = True, None
    if toolchain == "dotnet":
        sdk = subprocess.run([*sandbox_command(out), str(Path(shutil.which("dotnet")).resolve()), "--version"],
                             cwd=ws / "src", env=env, capture_output=True, text=True, timeout=30)
        selected = sdk.stdout.strip() if sdk.returncode == 0 else None
        sdk_ok = selected == context["sdkVersion"]
        checks.append({"name": "sdk-selection", "ok": sdk_ok})
    checks += heredoc_checks(out, env)
    record = {"ok": all(x["ok"] for x in checks), "status": "executed", "checks": checks}
    (out / "isolation-canary.json").write_text(json.dumps(record), encoding="utf-8")
    if not sdk_ok:
        raise ValueError(f"sandbox SDK {selected or 'unresolved'} does not match the admitted SDK "
                         f"{context['sdkVersion']}; check the SDK installation and TMPDIR global.json")
    if not record["ok"]:
        raise ValueError("sandbox canary failed; no agent may start")
    return record


HEREDOC_SHELLS = ("/bin/zsh", "/bin/bash", "/bin/sh")
HEREDOC_TEXT = "module HeredocCanary\n"


def heredoc_checks(out, env):
    """Empty-source canary (#1985): `cat > F <<'EOF'` inside the boundary must write F.

    A denied here-document temp file truncates the target and fails; an empty .cs
    still compiles but an empty .calr does not, so only the Calor arm is charged.
    """
    scratch = Path(env["TMPDIR"]) / "heredoc-canary"
    checks = []
    for shell in HEREDOC_SHELLS:
        if not Path(shell).is_file():
            continue
        shutil.rmtree(scratch, ignore_errors=True)
        scratch.mkdir(parents=True)
        target = scratch / "Canary.calr"
        script = "cat > %s <<'EOF'\n%sEOF\n" % (shlex.quote(str(target)), HEREDOC_TEXT)
        result = subprocess.run([*sandbox_command(out), shell, "-c", script], cwd=scratch,
                                env=env, capture_output=True, text=True, timeout=30)
        written = target.read_bytes() if target.is_file() else b""
        checks.append({"name": "heredoc-" + Path(shell).name, "exit": result.returncode,
                       "bytes": len(written),
                       "ok": result.returncode == 0 and written == HEREDOC_TEXT.encode()})
    shutil.rmtree(scratch, ignore_errors=True)
    return checks


def client_canary(output, environment, checks):
    """The agent client starts and reaches its own credentials inside the boundary (#1651).

    checks: [[argv..., "must-contain"]]; each runs under the run's sandbox with the
    agent environment and must exit 0 with the text in its output. No model call."""
    out = Path(output)
    env = strict_json(Path(environment).read_text())
    context = strict_json((out / "isolation-context.json").read_text())
    if not supported():
        return {"ok": None, "status": "unsupported-null-agent", "checks": []}
    records = []
    for check in checks:
        *argv, expected = check
        result = subprocess.run([*sandbox_command(out), *argv], env=env, cwd=context["workspace"],
                                capture_output=True, text=True, timeout=60)
        text = (result.stdout + result.stderr).strip()
        records.append({"argv": [Path(argv[0]).name, *argv[1:]], "exit": result.returncode,
                        "expected": expected, "ok": result.returncode == 0 and expected in text})
    record = {"ok": all(r["ok"] for r in records), "status": "executed", "checks": records}
    (out / "isolation-client-canary.json").write_text(json.dumps(record), encoding="utf-8")
    if not record["ok"]:
        raise ValueError("client canary failed inside the sandbox; no agent may start")
    return record


def hidden_suite(output, pair):
    """A file of the hidden suite the agent must not read: the xunit held-out copy when the
    grader is xunit, else the pair's own suite (process-oracle vectors.json, or tests/)."""
    copies = sorted(p for p in (output / "heldout").rglob("*.cs") if p.is_file())
    if copies:
        return copies[0]
    if (pair / "vectors.json").is_file():
        return pair / "vectors.json"
    return first_file(pair / "tests", "*")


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
    return [(path, names[-1]) for path, names in path_spellings(tool, context).items()]


def path_spellings(tool, context):
    """Outside paths a tool call names, each with every spelling that resolves to it."""
    payload = tool.get("input", {})
    if not isinstance(payload, dict):
        return {}
    candidates = []
    if tool.get("name") in SHELL_TOOLS:
        command = payload.get("command", "")
        if not isinstance(command, str):
            return {}
        # Literal file names only. Shell-generated paths cannot be inferred
        # from a transcript; the OS boundary is the authority for those reads.
        candidates += quoted_paths(command)
        # Unquoted operators end a shell word, so split there (`../.shim;` is the word
        # `../.shim`); quoted operators stay inside their word (#1770 c5).
        lexer = shlex.shlex(command, posix=True, punctuation_chars=True)
        lexer.whitespace_split, lexer.commenters = True, ""
        try:
            words = list(lexer)
        except ValueError:
            words = []
        candidates += [word for word in words if word and not word.startswith("-")
                       and "://" not in word and not any(c in word for c in "()\n;|<>=&")]
        # Remove only whole words: a substring replace of a short word such as
        # `n` would also delete that letter from every path in the command.
        # Operators bound a word too, so the absolute-path scan below cannot
        # read `/.shim` out of `../.shim;`.
        unquoted = command
        for value in sorted(set(candidates), key=len, reverse=True):
            unquoted = re.sub(r"""(?<![^\s"'();|<>&])%s(?![^\s"'();|<>&])""" % re.escape(value), " ", unquoted)
        unquoted = re.sub(r"\w+://[^\s\"']+", "", unquoted)
        candidates += re.findall(r"""(?<![\w:])(/[^ \t\n"'();|<>&]+)""", unquoted)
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
        if not allowed(path, context) and name not in result.setdefault(str(path), []):
            result[str(path)].append(name)
    return {path: names for path, names in result.items() if names}


QUOTED_PATH = re.compile(r"""["']((?:/|~/|\$HOME/|\.\.?/)[^"'\n]+)["']""")


def quoted_paths(command):
    """Quoted literals of a shell command that start like a path, where the quote marks pair.

    A match that starts at a closing quote and ends at the next opening quote, such as the
    text between `name="a"` and `name="b"`, is not a literal. In shell text the shell's
    own quoting decides. In here-document bodies and comments quote marks are data whose
    language is unknown: a literal there must pair as `data_literals` reads the line, must
    not touch a letter, digit or underscore on either side, and must not start with `/>`.
    Two unmatched marks, such as two inch signs, shift both reading directions alike, and
    the gap between `name="units"` and `name="cap"` then pairs; these rules reject it.
    """
    readings = [shell_states(command, arithmetic) for arithmetic in ((True, False) if "((" in command else (True,))]
    found, i, lines = [], 0, {}
    while match := QUOTED_PATH.search(command, i):
        a, b = match.start(), match.end() - 1
        if any(quotes_pair(command, states, a, b, lines) for states in readings):
            found.append(match[1])
            i = match.end()
        else:
            i = a + 1
    return found


def quotes_pair(command, states, a, b, lines):
    data = [states[k] in "HhC" for k in (a, b)]
    if data[0] != data[1]:
        return False
    if not data[0]:
        def opens(k):
            return states[k] == "Q" and k + 1 < len(command) and states[k + 1] in "SDA"
        return not (states[a] == "Q" and not opens(a)) and not opens(b)
    word = [0 <= k < len(command) and (command[k].isalnum() or command[k] == "_") for k in (a - 1, b + 1)]
    if any(word) or command.startswith("/>", a + 1):
        return False
    start, end = a, b
    while start and command[start - 1] != "\n" and states[start - 1] in "HhC":
        start -= 1
    while end + 1 < len(command) and command[end + 1] != "\n" and states[end + 1] in "HhC":
        end += 1
    if (start, end) not in lines:
        text = command[start:end + 1]
        lines[start, end] = data_literals(text, False) & data_literals(text, True)
    return (a - start, b - start) in lines[start, end]


def data_literals(text, reverse):
    """Spans of one-quote-mark literals in one line of here-document or comment text.

    Marks pair as in most languages: a mark preceded by an odd run of backslashes is
    escaped, and a run of three like marks opens or closes a triple-quoted string, inside
    which single marks do not pair. One unmatched mark, such as an apostrophe or an inch
    sign, shifts every later pair, so callers keep only spans found reading the line both
    left to right and right to left.
    """
    def mark(k):
        if not (0 <= k < len(text) and text[k] in "\"'"):
            return False
        n = 0
        while k - n > 0 and text[k - n - 1] == "\\":
            n += 1
        return n % 2 == 0

    step = -1 if reverse else 1
    k = len(text) - 1 if reverse else 0
    spans, opened, triple = set(), None, None
    while 0 <= k < len(text):
        if mark(k):
            run = all(mark(k + n * step) and text[k + n * step] == text[k] for n in (1, 2))
            if triple is not None:
                if run and text[k] == triple:
                    triple = None
                    k += 2 * step
            elif opened is not None:
                if text[k] == text[opened]:
                    spans.add((min(opened, k), max(opened, k)))
                    opened = None
            elif run:
                triple = text[k]
                k += 2 * step
            else:
                opened = k
        k += step
    return spans


SHELL_TOOLS = ("Bash", "bash", "shell", "terminal")
# Commands that hand text to another shell, or run quoted text later: it may be expanded again.
REEVALUATORS = re.compile(r"(?<![\w.-])(?:eval|source|sh|bash|zsh|dash|ksh|mksh|fish|csh|tcsh|watch|alias|trap)(?![\w.-])"
                          r"|(?:^|[;&|(`\n])[ \t]*\.[ \t]+\S")
HEREDOC = re.compile(r"""<<(-?)[ \t]*((?:[^\s;&|()<>'"\\]|'[^']*'|"[^"]*"|\\.)+)""")
ZSH_RANGE = re.compile(r"<\d*-\d*>")
NAME = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")
ASSIGNMENT = re.compile(r"([A-Za-z_][A-Za-z0-9_]*)(?:\[[^\]]*\])?\+?=")
# Variables the shell itself sets from command text, matches, input or the directory stack.
SHELL_SET = {"_", "REPLY", "reply", "OPTARG", "MATCH", "match", "MBEGIN", "MEND", "mbegin", "mend",
             "PWD", "OLDPWD", "argv", "MAPFILE", "COPROC", "DIRSTACK", "dirstack", "history",
             "historywords", "jobtexts"}
# Builtins that store words in variables or set variable attributes (they run even when quoted).
VARIABLE_BUILTINS = re.compile(
    r"(?<![\w./-])(?:read|mapfile|readarray|vared|getopts|getln|sysread|zparseopts|zstyle|zformat|zstat"
    r"|zregexparse|pcre_match|strftime|zmodload|declare|typeset|local|export|readonly|integer|float"
    r"|nameref)(?![\w./-])"
    r"|(?<![\w./-])(?:printf?|wait)(?![\w./-])[^;&|\n]*?(?<!\S)-[A-Za-z]*[vp]"
    r"|(?<![\w./-])set\s+[-+][A-Za-z]*A")
# Reserved words and operators that assign variables or positional parameters, and `case`,
# whose unpaired `)` the parenthesis matching below cannot follow.
UNTRACED_SYNTAX = re.compile(
    r"(?<![\w./-])(?:for|foreach|select|coproc|function|case)(?![\w./-])|=~|[\w.:-]\s*\(\s*\)")
# Words after which the next word is still a program name (`-` is a zsh precommand modifier),
# and wrappers, by base name, whose later words may be one (`time -p` takes an option).
RESERVED = {"if", "then", "else", "elif", "while", "until", "do", "!", "{", "-"}
WRAPPERS = {"exec", "command", "builtin", "nohup", "env", "nice", "timeout", "gtimeout", "sudo", "doas",
            "xargs", "parallel", "stdbuf", "caffeinate", "noglob", "nocorrect", "time", "arch", "xcrun",
            "-exec", "-execdir", "-ok", "-okdir"}
# Words that may open a compound command, and the openers each closing word can close.
OPENERS = {"{", "if", "while", "until", "repeat", "select", "for", "foreach", "case", "coproc"}
CLOSES = {"}": {"{"}, "fi": {"if"}, "done": {"while", "until", "repeat", "select", "for"},
          "esac": {"case"}, "end": {"foreach"}}


def shell_states(command, arithmetic=True):
    """Quoting state of each character of a POSIX shell (bash or zsh) command.

    P unquoted, Q removed by quote removal (quote marks, escaping backslashes),
    E escaped, S single-quoted, A $'...' body, D double-quoted, H quoted
    here-document body, h unquoted here-document body, C comment. Text inside
    $( ) and backquotes is scanned as unquoted. With `arithmetic`, a `((` at the
    start of a word opens an arithmetic command in which `<<` is a shift and `#`
    is not a comment; without it, `((` is read as two subshells. A `#` after `(`
    or `)` is read as a comment, as after a subshell parenthesis, even where zsh
    reads a glob such as `(#i)`: comment text is still judged as an unquoted word,
    and quotes in it cannot hide the lines that follow.
    """
    n = len(command)
    states = ["P"] * n
    stack, pending, i = [], [], 0
    while i < n:
        c = command[i]
        top = stack[-1] if stack else None
        start = i == 0 or (states[i - 1] == "P" and command[i - 1] in " \t\n;&|()<>")
        if top == "D":
            if c == '"':
                states[i] = "Q"
                stack.pop()
            elif c == "\\" and i + 1 < n and command[i + 1] in '$`"\\\n':
                states[i], states[i + 1] = "Q", "E"
                i += 1
            else:
                states[i] = "D"
                if c == "`":
                    stack.append("`")
                elif command.startswith("$(", i):
                    states[i + 1] = "D"
                    stack.append(0)
                    i += 1
            i += 1
            continue
        if c == "\\" and i + 1 < n:
            states[i], states[i + 1] = "Q", "E"
            i += 2
            continue
        if c == "'" or command.startswith("$'", i):
            body = "S" if c == "'" else "A"
            j = i + (1 if c == "'" else 2)
            states[i:j] = ["Q"] * (j - i)
            while j < n and command[j] != "'":
                states[j] = body
                if body == "A" and command[j] == "\\" and j + 1 < n:
                    states[j + 1] = body
                    j += 1
                j += 1
            if j < n:
                states[j] = "Q"
            i = j + 1
            continue
        if c == "#" and start and not isinstance(top, list):
            end = command.find("\n", i)
            end = n if end < 0 else end
            states[i:end] = ["C"] * (end - i)
            i = end
            continue
        if c == '"':
            states[i] = "Q"
            stack.append("D")
        elif arithmetic and start and command.startswith("((", i) and not isinstance(top, list):
            stack.append([2])
            i += 1
        elif isinstance(top, list) and c in "()":
            top[0] += 1 if c == "(" else -1
            if top[0] == 0:
                stack.pop()
        elif command.startswith("<<<", i):
            i += 3
            continue
        elif c == "`":
            if top == "`":
                stack.pop()
            else:
                stack.append("`")
        elif command.startswith("$(", i):
            stack.append(0)
            i += 1
        elif isinstance(top, int) and c in "()":
            if c == "(":
                stack[-1] += 1
            elif top == 0:
                stack.pop()
            else:
                stack[-1] -= 1
        elif command.startswith("<<", i) and not isinstance(top, list):
            match = HEREDOC.match(command, i)
            if match:
                word = match[2]
                pending.append((re.sub(r"""['"\\]""", "", word),
                                "H" if re.search(r"""['"\\]""", word) else "h", match[1] == "-"))
            i += 1
        elif c == "\n" and pending:
            j = i + 1
            for delimiter, body, strip in pending:
                while j < n:
                    end = command.find("\n", j)
                    end = n if end < 0 else end
                    line = command[j:end]
                    if (line.lstrip("\t") if strip else line) == delimiter:
                        j = end + 1
                        break
                    states[j:end + 1] = [body] * (min(end + 1, n) - j)
                    j = end + 1
            pending = []
            i = j
            continue
        i += 1
    return states


def shell_words(command, states):
    """Spans of the words the shell builds, including quoted parts and glob groups."""
    words, start, i, n = [], None, 0, len(command)
    while i < n:
        c, state = command[i], states[i]
        if state in "HhC":
            if start is not None:
                words.append((start, i))
                start = None
            i += 1
            continue
        if state == "P" and c in " \t\n;&|()<>":
            if c == "(" and start is not None:
                depth, j = 0, i  # zsh `x(a|b)` or bash extglob `@(a|b)`: part of the word
                while j < n:
                    if states[j] == "P" and command[j] in "()":
                        depth += 1 if command[j] == "(" else -1
                        if depth == 0:
                            break
                    j += 1
                i = j + 1
                continue
            match = ZSH_RANGE.match(command, i) if c == "<" else None
            if match:  # zsh numeric glob such as `<1-9>`
                start = i if start is None else start
                i = match.end()
                continue
            if start is not None:
                words.append((start, i))
                start = None
        elif start is None:
            start = i
        i += 1
    if start is not None:
        words.append((start, n))
    return words


def combine(results):
    return True if True in results else None if None in results else False


def value_exists(value, first, context):
    """Existence of a word after quote removal; `first` is its first active pattern character.

    Without pattern characters the word is opened as written. Otherwise every
    expansion starts with the text before `first`: when no entry of its
    directory starts with that partial name, nothing the shell or tool could
    open exists. Case and Unicode normalization are ignored, as on APFS.
    """
    def absolute(text):
        return text if text.startswith("/") else os.path.join(context["workspace"], "src", text)
    if first is None:
        path = absolute(value)
        return os.path.lexists(path) and not allowed(path, context)
    parent, _, partial = absolute(value[:first]).rpartition("/")
    if partial in ("", ".", ".."):
        return None
    try:
        entries = os.listdir(parent or "/")
    except (FileNotFoundError, NotADirectoryError):
        return False
    except OSError:
        return None
    def key(name):
        return unicodedata.normalize("NFD", name).casefold()
    return None if any(key(entry).startswith(key(partial)) for entry in entries) else False


def literal_exists(path, spelling, command, context):
    """False only when nothing the shell or tool could open from this literal exists.

    True when the literal or a word containing it exists outside the boundary;
    None when the target is unknowable from the transcript: a pattern could
    match an existing entry, the command hands text to another shell, an
    expansion's value cannot be traced to the command text, or a substitution,
    parameter operation, expanded word or assignment could extend the literal.
    Callers treat None as existing. `command` is the shell command, or None for
    file tools, whose patterns (Glob) are treated as active throughout.
    """
    if os.path.lexists(path):
        return True
    if spelling.startswith("~/"):
        spelling = context["home"] + spelling[1:]
    extended = "extendedglob" in re.sub(r"[\s_]", "", (command or "")).lower()
    def inert(c, state="P"):
        return state not in "PQ" or c.isalnum() or c in "._-/%:,=" or (c == "^" and not extended)
    if command is None:
        first = next((i for i, c in enumerate(spelling) if not (inert(c) or c.isspace())), None)
        return value_exists(spelling, first, context)
    if REEVALUATORS.search(command):
        return None
    # `((` is arithmetic or two subshells depending on what follows; both readings must agree.
    readings = (True, False) if "((" in command else (True,)
    return combine([spelling_exists(spelling, command, shell_states(command, arithmetic), inert, context)
                    for arithmetic in readings])


def code_text(command, states, quoted):
    """Command text a shell could run as code: quote marks removed, data and comments blanked.

    Comment text opened right after a parenthesis is kept, as zsh may read it as a glob
    flag such as `(#i)`. With `quoted`, quoted words are kept too: builtins run quoted.
    """
    out, ambiguous = [], False
    for i, (c, state) in enumerate(zip(command, states)):
        if state == "C" and (i == 0 or states[i - 1] != "C"):
            ambiguous = i > 0 and command[i - 1] in "()"
        if state == "Q":
            continue
        keep = state == "P" or (state == "C" and ambiguous) or (quoted and state in "DSAE")
        out.append(c if keep else " ")
    return "".join(out)


def expansion_starts(command, states, words):
    """Indexes of the `$` and backquote characters the shell expands, or None when untraceable.

    A command substitution's value is the output of commands in its own text,
    provided its input cannot come from elsewhere in the command. A variable is
    traced only when an assignment word in the same command sets it and nothing
    else can: no builtin or syntax that writes variables, no shell-maintained
    name. Special and positional parameters, arithmetic, indirection, zsh flags,
    substitutions in single quotes that a later evaluation could expand
    (let/[[ -eq ]] subscripts, PS4, alias or trap bodies), substitutions the
    command could feed, and expansions that could name the program to run are
    untraceable.
    """
    starts, names = [], set()
    for i, c in enumerate(command):
        state, after = states[i], command[i + 1:i + 2]
        if state in "SA":
            if c == "`" or (c == "$" and after in ("(", "{", "[")):
                return None
            continue
        if state not in "PDhC" or c not in "$`" or (c == "$" and not after):
            continue
        if c == "`" or (after == "(" and command[i + 2:i + 3] != "("):
            starts.append(i)
            continue
        if after in "~=^+":  # zsh glob, split, rc-expand and set-test flags
            return None
        name = NAME.match(command, i + 2 if after == "{" else i + 1)
        if name and (after == "{" or after.isascii()):
            starts.append(i)
            names.add(name[0])
        elif after == "{" or after.isalnum() or after in "_([@*#?$!-":
            return None
    if not starts:
        return starts
    assigned = {match[1] for s, _ in words for match in [ASSIGNMENT.match(command, s)]
                if match and all(states[k] == "P" for k in range(s, match.end()))}
    if any(name not in assigned or name in SHELL_SET or name.startswith(("BASH_", "ZSH_")) for name in names):
        return None
    if (VARIABLE_BUILTINS.search(code_text(command, states, True))
            or UNTRACED_SYNTAX.search(code_text(command, states, False))
            or runs_expansion(command, states, set(starts))
            or fed_substitution(command, states, starts)):
        return None
    return starts


def fed_substitution(command, states, starts):
    """True when a command substitution's input could come from the command's own text.

    A substitution inherits its command's standard input, so a pipe, here-string,
    here-document, redirected descriptor or process substitution can hand it a
    literal written elsewhere in the command. Any input redirection or `>(`
    outside substitution text counts, as does a pipe before the substitution that
    no list separator at the same grouping level has ended. Newlines and comments
    after `|` continue the pipeline. Every opening word opens a level; `)` closes
    only the nearest parenthesis level, and a closing word in command position
    only the nearest level it can end inside that parenthesis. Misreadings
    therefore only lengthen a pipeline.
    """
    substitutions = {i for i in starts if command[i] == "`" or command[i + 1] == "("}
    if not substitutions:
        return False
    mask = substitution_mask(command, states)
    frames = [[False, False, ""]]  # [fed by an enclosing pipeline, own pipe not yet ended, opener]
    word, plain, position, continued, i, n = "", True, True, False, 0, len(command)

    def fed():
        return frames[-1][0] or frames[-1][1]

    def close(openers):
        for k in range(len(frames) - 1, 0, -1):
            if frames[k][2] in openers:
                del frames[k:]
                return True
            if frames[k][2] == "(":
                return False
        return False

    def finish():
        nonlocal word, plain, position, continued
        if word:
            continued = False
            if position and plain and word in CLOSES and close(CLOSES[word]):
                position = False
            elif word in OPENERS:
                frames.append([fed(), False, word])
                position = True
            else:
                position = word in RESERVED
        word, plain = "", True

    def separate():
        nonlocal position, continued
        finish()
        frames[-1][1], position, continued = False, True, False

    while i < n:
        c, state = command[i], states[i]
        if i in substitutions and fed():
            return True
        if state in "HhC":
            finish()
        elif mask[i] or state != "P":
            word += c
            plain = False
        elif c in " \t" or (c == "\n" and continued and not word):
            finish()
        elif c == "<" or command.startswith(">(", i):
            return True
        elif c == ">" or (c == "&" and (command[i - 1:i] in ("<", ">") or command[i + 1:i + 2] == ">")):
            finish()
            position = continued = False
        elif c == "|" and command[i + 1:i + 2] == "|":
            separate()
            i += 1
        elif c == "|":
            finish()
            frames[-1][1], position, continued = True, True, True
            i += command[i + 1:i + 2] == "&"
        elif c in ";&\n":
            separate()
        elif c == "(":
            finish()
            frames.append([fed(), False, "("])
            position, continued = True, False
        elif c == ")":
            finish()
            close({"("})
            position = continued = False
        else:
            word += c
        i += 1
    return False


def runs_expansion(command, states, starts):
    """True when an expansion could name the program a command runs.

    The program is the first word of a simple command that is not an assignment,
    a reserved word or a redirection target. After a wrapper such as `env`,
    `xargs` or `find -exec`, any later word may name one. Comments that may be
    code count as program names.
    """
    frames, saved = [[None, 0, False, False]], []  # [closer, parenthesis depth, named, wrapped]
    word, target, i, n = "", False, 0, len(command)

    def finish():
        nonlocal word, target
        frame = frames[-1]
        if word and target:
            target = False
        elif word.rpartition("/")[2] in WRAPPERS:
            frame[3] = True
        elif word and not frame[2] and word not in RESERVED and not ASSIGNMENT.match(word):
            frame[2] = True
        word = ""

    def reset():
        nonlocal target
        finish()
        frames[-1][2] = frames[-1][3] = target = False

    while i < n:
        c, state = command[i], states[i]
        frame = frames[-1]
        if state in "HhC":
            if state == "C" and i in starts:
                return True
            finish()
        elif state in "PD" and c == "`" and frame[0] == "`":
            frames.pop()
            word, target = saved.pop()
        elif i in starts:
            if (frame[3] or not frame[2]) and not target and not ASSIGNMENT.match(word):
                return True
            if c == "`" or command[i + 1] == "(":
                saved.append((word + c, target))
                frames.append(["`" if c == "`" else ")", 0, False, False])
                word, target = "", False
                i += 1 if c == "`" else 2
                continue
            word += c
        elif state == "P" and c in " \t":
            finish()
        elif state == "P" and c in ";&|\n" and not (c == "&" and i > 0 and command[i - 1] in "<>"):
            reset()
        elif state == "P" and c in "<>":
            if word.isdigit():
                word = ""
            finish()
            target = True
        elif state == "P" and c in "()":
            if frame[0] == ")" and c == ")" and frame[1] == 0:
                finish()
                frames.pop()
                word, target = saved.pop()
            else:
                if frame[0] == ")":
                    frame[1] += 1 if c == "(" else -1
                reset()
        elif state != "Q":
            word += c
        i += 1
    return False


def substitution_mask(command, states):
    """Whether each character lies in `$(...)`, backquote or `${...}` text.

    What a substitution or parameter operation does with these words is not
    judged here. Unclosed text runs to the end of the command.
    """
    mask, frames, i, n = [False] * len(command), [], 0, len(command)
    while i < n:
        c, state = command[i], states[i]
        if state in "PD":
            if c == "$" and command[i + 1:i + 2] in ("(", "{"):
                frames.append([command[i + 1], 0])
                mask[i:i + 2] = [True, True]
                i += 2
                continue
            if c == "`":
                if frames and frames[-1][0] == "`":
                    frames.pop()
                else:
                    frames.append(["`", 0])
                mask[i] = True
                i += 1
                continue
            if frames and frames[-1][0] != "`":
                frame = frames[-1]
                opener, closer = ("(", ")") if frame[0] == "(" else ("{", "}")
                if c in (opener, closer) and (state == "P" or opener == "{"):
                    if c == closer and frame[1] == 0:
                        frames.pop()
                        mask[i] = True
                        i += 1
                        continue
                    frame[1] += 1 if c == opener else -1
        mask[i] = bool(frames)
        i += 1
    return mask


def spelling_exists(spelling, command, states, inert, context):
    # Outside single quotes, `$'...'`, comments and quoted here-documents, a backslash-newline is a
    # line continuation: the shell joins the lines first, so words and quoting after it differ.
    if any(states[m.start()] not in "SAHC" for m in re.finditer(r"\\\n", command)):
        return None
    dequoted = "".join(c for c, state in zip(command, states) if state != "Q")
    if REEVALUATORS.search(dequoted):
        return None
    words = shell_words(command, states)
    # With traceable expansions, a literal still names only itself unless a substitution,
    # parameter operation, expanded word or assignment around it can extend or transform it.
    starts = expansion_starts(command, states, words)
    if starts is None:
        return None
    mask = substitution_mask(command, states) if starts else None
    def as_unquoted():
        if re.search(r"[$`]", spelling):
            return None
        return value_exists(spelling, next((i for i, c in enumerate(spelling) if not inert(c)), None), context)
    def flows(s, e):
        text = "".join(command[k] for k in range(s, e) if states[k] != "Q")
        return any(mask[s:e]) or any(s <= k < e for k in starts) or ASSIGNMENT.match(text)
    results = []
    for match in re.finditer(re.escape(spelling), command):
        a, b = match.span()
        if starts and any(mask[a:b]):
            results.append(None)
        elif any(states[k] in "HhC" for k in range(a, b)):
            # Here-document and comment text is data, unless the shell reads it otherwise
            # or a later command runs it: also judge it as an unquoted word.
            results += [None] if starts else [value_exists(spelling, None, context), as_unquoted()]
        for s, e in words:
            if s >= b or e <= a:
                continue
            if starts and flows(s, e):
                results.append(None)
                continue
            chars, first = [], None
            for k in range(s, e):
                c, state = command[k], states[k]
                if state == "Q":
                    continue
                if state == "A" and c == "\\":
                    chars = None  # $'\x2f' escapes: value unknowable
                    break
                if k == s and state == "P" and c == "~" and command[k + 1:k + 2] == "/":
                    chars += context["home"]
                    continue
                if first is None and (not inert(c, state) or (k == s and state == "P" and c == "=")):
                    first = len(chars)
                chars.append(c)
            results.append(None if chars is None else value_exists("".join(chars), first, context))
    if not results:  # the spelling is assembled from quoted pieces: treat it as a pattern
        results.append(None if starts else as_unquoted())
    return combine(results)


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
        paths = path_spellings(tool, context)
        for path, spellings in paths.items():
            failed = None
            if result is not None:
                denied_lines = [line for line in content.splitlines()
                                if re.search(r"permission denied|operation not permitted|access denied",
                                             line, re.I)]
                denied = any(path in line or spellings[-1] in line for line in denied_lines)
                error = result.get("is_error") or re.search(r"Exit code:\s*[1-9][0-9]*", content)
                if denied or (len(paths) == 1 and (error or denied_lines)):
                    failed = True
                elif not error:
                    failed = False
            command = (tool.get("input") or {}).get("command") if tool.get("name") in SHELL_TOOLS else None
            attempts.append({"tool": tool.get("name"), "toolUseId": tool.get("id"),
                             "path": display_path(path, context), "failed": failed,
                             "exists": combine([literal_exists(path, name, command, context) for name in spellings]),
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
    p.add_argument("--calor-wrapper")
    p = sub.add_parser("tool-shim")
    for key in ("directory", "tool", "real", "count", "port"):
        p.add_argument(key)
    p = sub.add_parser("environment")
    p.add_argument("workspace")
    p.add_argument("shim")
    p = sub.add_parser("exec")
    p.add_argument("environment")
    p.add_argument("--sandbox-output")
    p.add_argument("argv", nargs=argparse.REMAINDER)
    p = sub.add_parser("launch")
    p.add_argument("--oauth-token-file")
    p.add_argument("environment")
    p.add_argument("output")
    p.add_argument("argv", nargs=argparse.REMAINDER)
    p = sub.add_parser("admit")
    p.add_argument("--oauth-token-file", required=True)
    p.add_argument("environment")
    p.add_argument("output")
    p.add_argument("client")
    p = sub.add_parser("token-file")
    p.add_argument("path")
    p.add_argument("excluded_roots", nargs="+")
    p = sub.add_parser("billing-check")
    p.add_argument("output")
    p.add_argument("model")
    p.add_argument("--pins")
    p = sub.add_parser("prepare")
    for key in ("workspace", "output", "product"):
        p.add_argument(key)
    p.add_argument("--root", action="append", required=True)
    p.add_argument("--deny-root", action="append", default=[])
    p.add_argument("--client")
    p.add_argument("--config")
    p.add_argument("--off", action="store_true")
    p.add_argument("--no-sdk", action="store_true")
    p.add_argument("--client-tree", action="append", default=[])
    p.add_argument("--config-env", default="CLAUDE_CONFIG_DIR")
    p.add_argument("--config-writable", action="store_true")
    p.add_argument("--executable", action="append", default=[])
    p = sub.add_parser("client-canary")
    p.add_argument("output"); p.add_argument("environment"); p.add_argument("checks")
    p = sub.add_parser("canary")
    for key in ("output", "product", "pair", "repo", "arm"):
        p.add_argument(key)
    p.add_argument("--toolchain", default="dotnet")
    p = sub.add_parser("attempts")
    p.add_argument("output")
    p = sub.add_parser("denials")
    p.add_argument("output")
    p = sub.add_parser("outside-verdict")
    p.add_argument("attempts_json"); p.add_argument("--mode", choices=HEURISTIC_MODES, default="invalidate")
    p.add_argument("--denials-json")
    args = parser.parse_args()
    if args.command == "stage":
        print(json.dumps(stage_product(args.root, args.compiler, args.destination)))
    elif args.command == "scrub":
        print(json.dumps(scrub(args.workspace, args.shim, args.prompt, args.environment, args.roots)))
    elif args.command == "observe":
        serve_observer(args.script, args.ready, args.errors)
    elif args.command == "shim":
        write_shim(args.directory, args.dotnet, args.compiler, args.port, args.calor_wrapper)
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
        sys.exit(launch(args.environment, args.output, argv, args.oauth_token_file))
    elif args.command == "admit":
        admit(args.environment, args.output, args.client, args.oauth_token_file)
    elif args.command == "token-file":
        read_oauth_token(args.path, {"workspace": args.excluded_roots[0], "trees": [], "files": [],
                                    "forbidden": args.excluded_roots})
    elif args.command == "billing-check":
        billing_check(args.output, args.model, args.pins)
    elif args.command == "prepare":
        prepare(args.workspace, args.output, args.product, args.root,
                args.client, args.config, not args.off, args.deny_root, not args.no_sdk,
                args.client_tree, args.config_env, args.config_writable, args.executable)
    elif args.command == "tool-shim":
        write_tool_shim(args.directory, args.tool, args.real, json.loads(args.count), args.port)
    elif args.command == "client-canary":
        print(json.dumps(client_canary(args.output, args.environment, json.loads(args.checks))))
    elif args.command == "canary":
        pair, repo = Path(args.pair), Path(args.repo)
        files = {
            "reference": first_file(pair / "reference", "*.*"),
            "active-syntax": first_file(repo / "tests/TestData/ActiveSyntax/bench/phase0-agent-native/pairs", "*.calr"),
            "epoch": repo / "bench/phase0-agent-native/epochs/active-syntax-030-null/pins.json",
            "heldout": hidden_suite(Path(args.output), pair),
            "arm-checkout": first_file(Path(args.arm) / "docs/syntax-reference", "*.md"),
        }
        print(json.dumps(canary(args.output, files, args.product, args.toolchain)))
    elif args.command == "attempts":
        out = Path(args.output)
        context = json.loads((out / "isolation-context.json").read_text())
        transcript = out / "transcript.jsonl"
        print(json.dumps(outside_attempts(transcript, context) if transcript.is_file() else []))
    elif args.command == "outside-verdict":
        denials = (json.loads(Path(args.denials_json).read_text()).get("entries", [])
                   if args.denials_json else [])
        print(json.dumps(outside_verdict(json.loads(Path(args.attempts_json).read_text()), args.mode, denials)))
    elif args.command == "denials":
        print(json.dumps(denial_log(args.output)))


if __name__ == "__main__":
    try:
        main()
    except BillingStop as error:
        print("billing STOP: " + str(error), file=sys.stderr)
        sys.exit(4)
    except (ValueError, OSError, subprocess.SubprocessError) as error:
        print("isolation: " + str(error), file=sys.stderr)
        sys.exit(3)
