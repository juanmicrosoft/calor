#!/usr/bin/env python3
"""Arm definitions outside pair.json (#1815 part 1) and arm types (#1827).

An arm definition describes one condition under test without editing the
frozen pairs. `run-pair.sh --arm-config <key>` falls back to it when the
pair's pair.json has no `arms[<key>]` entry.

Layout (root: active-syntax/arms/, or --definitions DIR):

    <key>/arm.json                    the definition (schema below)
    <key>/<project>                   project file written as Src.csproj
    <key>/<side files>                copied beside Src.csproj
    <key>/pairs/<PAIR-DIR>/starter/   per-pair starter   (fixtures "per-pair")
    <key>/pairs/<PAIR-DIR>/reference/ per-pair reference (fixtures "per-pair")
    <key>/pairs/<PAIR-DIR>/overlay.json
        {"seededFunction": "QuoteWithSurcharge",
         "starterState": "build-blocked" | "smoke-fails" | "unmatched",
         "diagnostic": "<code>"       (build-blocked only),
         "exception": "<type name>"   (smoke-fails only)}

    <type>/arm-type.json              an arm type (schema: arm-type.schema.json)

An arm type is the toolchain an arm runs on: its starter and reference
directory names, workspace project, source globs, iteration shim, build
command, grader, preflight, generated-file write block and the patterns that
classify the agent's own build calls. `calor` and `csharp` are declared here;
run-pair.sh --arm <type> accepts any type with a definition. Types are read
from --definitions DIR first (when given), then from active-syntax/arms/,
whether or not a definition is selected, through the same loader.

arm.json:
    key            equals the directory name; never "calor" or "csharp"
    label          written to results (run-pair.sh's arm label)
    language       the name of an arm type: selects the shims and the grader
    fixtures       "per-pair" (pairs/<PAIR-DIR>/ beside arm.json) or
                   "pair" (the pair's starter and reference directories that
                   the arm type names, e.g. csharp/ and reference/csharp/)
    project        optional; relative path of the project file (arm types
                   whose project kind is "file", e.g. csharp)
    sideFiles      optional; relative paths copied beside Src.csproj
    catchChannels  {"build-proof": [codes], "build-block": [codes],
                    "runtime-guard": [exception type names]}, each optional
    armRepoRoot, calorDll, exemplar
                   optional product binding, passed by the epoch driver as
                   run-pair.sh --arm-repo-root / --calor-dll / --exemplar
    syntax         optional "0.30": the driver passes --syntax 0.30
    initializedWorkspace
                   optional true (Calor arms only): the driver passes
                   --initialized-workspace, so the arm runs in the workspace
                   `calor init --ai <agent>` writes (#1811)

A definition that takes a starter, a reference or project content from
outside the pair directory (fixtures "per-pair", or a project) is honoured
only under --syntax 0.30, the source-selection option of #1766.

Subcommands (one JSON document on stdout; a refusal is one line on stderr,
exit 3):

    resolve <pair-dir> <key> [--definitions DIR] [--syntax 0.30] [--arm LANG]
    describe <key> [--definitions DIR]
    project-hashes <src-dir> <definition-json>
    arm-type <name> [--definitions DIR]   one resolved arm type
    arm-types [--definitions DIR]         every arm type name (a JSON list)

Python 3.9 compatible; standard library only.
"""

import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

SCRIPT_DIR = Path(__file__).resolve().parent
DEFAULT_ROOT = SCRIPT_DIR / "active-syntax" / "arms"
SYNTAX = "0.30"
RESERVED_KEYS = ("calor", "csharp")
KEY_RE = re.compile(r"^[a-z0-9][a-z0-9._-]*$")
LABEL_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._+-]*$")
IDENT_RE = re.compile(r"^[A-Za-z_][A-Za-z0-9_]*$")
CHANNELS = ("build-proof", "build-block", "runtime-guard")
STATES = ("build-blocked", "smoke-fails", "unmatched")
DEFINITION_KEYS = {"key", "label", "language", "fixtures", "project", "sideFiles",
                   "catchChannels", "armRepoRoot", "calorDll", "exemplar", "syntax",
                   "initializedWorkspace"}
OVERLAY_KEYS = {"seededFunction", "starterState", "diagnostic", "exception"}


def sha256_file(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def _inside(base, rel, what):
    if not isinstance(rel, str) or not rel or os.path.isabs(rel):
        raise ValueError("%s must be a non-empty relative path" % what)
    full = (base / rel).resolve()
    if full != base and base not in full.parents:
        raise ValueError("%s leaves the definition directory: %s" % (what, rel))
    return full


def _regular_file(path, what):
    if path.is_symlink() or not path.is_file():
        raise ValueError("%s must be a regular, non-symlink file: %s" % (what, path))
    return path


def definitions_root(root=None):
    return Path(root).resolve() if root else DEFAULT_ROOT


ARM_TYPE_FILE = "arm-type.json"
ARM_TYPE_SCHEMA = "arm-type/1"
ARM_TYPE_KEYS = {"schema", "name", "toolchain", "calorProduct", "starter", "reference", "project",
                 "sourceGlobs", "excludeDirs", "shim", "build", "grader", "graders", "preflight",
                 "writeBlock", "agentBuildPatterns", "description", "isolation"}
TOOLCHAINS = ("dotnet", "command")
JOURNAL_COMMANDS = ("build", "test", "run")
PLACEHOLDERS = ("{task}", "{arm}", "{src}", "{work}", "{out}", "{typeDir}", "{bench}")
RUNNERS = ("dotnet-test", "process-oracle", "command")


def _search_roots(root=None):
    roots = [definitions_root(root)] if root else []
    if DEFAULT_ROOT not in roots:
        roots.append(DEFAULT_ROOT)
    return roots


def _strings(value, what, allow_empty=False):
    if (not isinstance(value, list) or (not value and not allow_empty)
            or not all(isinstance(v, str) and v for v in value)):
        raise ValueError("%s must be a %slist of non-empty strings" % (what, "" if allow_empty else "non-empty "))
    return list(value)


def _command(value, what, base):
    words = _strings(value, what)
    for word in words:
        for match in re.findall(r"\{[A-Za-z]+\}", word):
            if match not in PLACEHOLDERS:
                raise ValueError("%s uses unknown placeholder %s" % (what, match))
    return words


def _grader(grader, toolchain, base, runner):
    if not isinstance(grader, dict) or grader.get("kind") not in ("xunit-heldout", "command"):
        raise ValueError('grader must be {"kind": "xunit-heldout" | "command"}')
    resolved = {"kind": grader["kind"]}
    if grader["kind"] == "xunit-heldout":
        if toolchain != "dotnet" or set(grader) != {"kind"} or runner != "dotnet-test":
            raise ValueError("the xunit-heldout grader belongs to the dotnet toolchain and the "
                             "dotnet-test runner, and takes no fields")
    else:
        if set(grader) != {"kind", "command", "count"}:
            raise ValueError("a command grader holds command and count")
        if runner == "dotnet-test":
            raise ValueError("the dotnet-test runner is the xunit-heldout grader")
        resolved.update(command=_command(grader["command"], "grader.command", base),
                        count=_command(grader["count"], "grader.count", base))
    return resolved


def _link_chain(found):
    """Every path a symlinked executable passes through, ending at its target.

    The check runs the PATH name (a multiplexing launcher such as rustup's
    cargo proxy dispatches on argv[0]), so each link on the way must be
    readable inside the boundary, not only the final target."""
    path = Path(found).absolute()
    chain = [str(path)]
    for _ in range(40):
        if not path.is_symlink():
            break
        # Each hop, with its directory resolved: the profile matches literal paths.
        path = Path(os.path.realpath(path.parent / Path(os.readlink(path)).parent)) / Path(os.readlink(path)).name
        chain.append(str(path))
    resolved = str(Path(found).resolve())
    if resolved not in chain:
        chain.append(resolved)
    return chain


def resolve_isolation(name, root=None):
    """What arm isolation must admit for a command toolchain, resolved on this machine (#1827).

    executables -> resolved files (and their libraries, added by arm-isolation.py);
    readTrees   -> directories from a command's first output line, a fixed path, or
                   an environment variable (else its default); passEnv -> variables forwarded to the
                   agent; checks -> commands that must succeed inside the boundary."""
    arm_type = load_arm_type(name, root)
    spec = arm_type.get("isolation")
    if not spec:
        raise ValueError("arm type %r declares no isolation; it cannot run isolated" % name)
    executables = []
    for command in spec.get("executables", []):
        found = shutil.which(command)
        if not found:
            raise ValueError("toolchain executable %r is not installed" % command)
        executables.extend(_link_chain(found))
    trees, env = [], {}
    for tree in spec.get("readTrees", []):
        if "command" in tree:
            run = subprocess.run(tree["command"], capture_output=True, text=True, timeout=60)
            path = run.stdout.strip().splitlines()[0] if run.returncode == 0 and run.stdout.strip() else ""
        elif "path" in tree:
            path = os.path.expanduser(tree["path"])
        else:
            path = os.environ.get(tree["env"]) or os.path.expanduser(tree.get("default", ""))
            if path:
                env[tree["env"]] = str(Path(path).resolve())
        if not path or not Path(path).is_dir():
            raise ValueError("toolchain tree %r did not resolve to a directory" % (tree,))
        trees.append(str(Path(path).resolve()))
    for variable in spec.get("passEnv", []):
        if variable not in env and os.environ.get(variable):
            env[variable] = os.environ[variable]
    checks = []
    for check in spec.get("checks", []):
        found = shutil.which(check[0])
        # Not resolved: a multiplexing launcher (rustup's cargo and rustc proxies)
        # dispatches on argv[0], so the check runs the name as found on PATH.
        checks.append([str(Path(found).absolute()) if found else check[0], *check[1:]])
    return {"executables": executables, "trees": sorted(set(trees)), "env": env, "checks": checks}


def arm_type_names(root=None):
    names = set()
    for base in _search_roots(root):
        if base.is_dir():
            names.update(p.parent.name for p in base.glob("*/" + ARM_TYPE_FILE) if p.is_file())
    return sorted(names)


def load_arm_type(name, root=None):
    """Read and validate <root>/<name>/arm-type.json; --definitions DIR first, then the default root."""
    if not isinstance(name, str) or not KEY_RE.match(name):
        raise ValueError("arm type %r must match %s" % (name, KEY_RE.pattern))
    roots = _search_roots(root)
    path = next((r / name / ARM_TYPE_FILE for r in roots if (r / name / ARM_TYPE_FILE).is_file()), None)
    if path is None:
        raise ValueError("no arm type definition for %r (looked for <dir>/%s/%s in %s)"
                         % (name, name, ARM_TYPE_FILE, ", ".join(str(r) for r in roots)))
    _regular_file(path, "arm type")
    base = path.parent.resolve()
    try:
        doc = json.loads(path.read_text(encoding="utf-8"))
    except ValueError as exc:
        raise ValueError("arm type %s is not valid JSON: %s" % (path, exc))
    if not isinstance(doc, dict):
        raise ValueError("arm type %s must be a JSON object" % path)
    unknown = sorted(set(doc) - ARM_TYPE_KEYS)
    if unknown:
        raise ValueError("arm type %s has unknown keys: %s" % (path, ", ".join(unknown)))
    if doc.get("schema") != ARM_TYPE_SCHEMA or doc.get("name") != name:
        raise ValueError("arm type %s must declare schema %s and name %r" % (path, ARM_TYPE_SCHEMA, name))
    toolchain = doc.get("toolchain")
    if toolchain not in TOOLCHAINS:
        raise ValueError("toolchain must be one of %s" % ", ".join(TOOLCHAINS))
    calor = doc.get("calorProduct")
    if not isinstance(calor, bool) or (calor and toolchain != "dotnet"):
        raise ValueError("calorProduct must be a boolean, true only on the dotnet toolchain")
    for field in ("starter", "reference"):
        if not isinstance(doc.get(field), str) or not doc[field] or os.path.isabs(doc[field]) \
                or ".." in Path(doc[field]).parts:
            raise ValueError("%s must be a relative directory name inside the pair" % field)
    project = doc.get("project")
    if not isinstance(project, dict) or project.get("kind") not in ("calor-template", "file", "none"):
        raise ValueError('project must be {"kind": "calor-template" | "file" | "none"}')
    if (project["kind"] == "calor-template") != calor:
        raise ValueError("project kind calor-template belongs to calorProduct arm types")
    resolved_project = {"kind": project["kind"]}
    if project["kind"] == "file":
        file = _regular_file(_inside(base, project.get("file"), "project.file"), "project file")
        resolved_project.update(file=str(file), sha256=sha256_file(file))
    elif set(project) != {"kind"}:
        raise ValueError("project kind %s takes no other fields" % project["kind"])
    globs = _strings(doc.get("sourceGlobs"), "sourceGlobs")
    excludes = _strings(doc.get("excludeDirs", []), "excludeDirs", allow_empty=True)
    shim = doc.get("shim")
    if not isinstance(shim, dict) or set(shim) - {"tool", "executable", "count"}:
        raise ValueError("shim must hold tool, count and an optional executable")
    if not isinstance(shim.get("tool"), str) or not re.match(r"^[A-Za-z0-9][A-Za-z0-9._-]*$", shim["tool"]):
        raise ValueError("shim.tool must be a command name")
    count = shim.get("count")
    if not isinstance(count, dict) or not count or set(count) - set(JOURNAL_COMMANDS):
        raise ValueError("shim.count maps journal commands (%s) to subcommands" % ", ".join(JOURNAL_COMMANDS))
    for cmd, subs in count.items():
        _strings(subs, "shim.count.%s" % cmd)
    resolved_shim = {"tool": shim["tool"], "count": {k: list(v) for k, v in count.items()}, "executable": None}
    if "executable" in shim:
        exe = _regular_file(_inside(base, shim["executable"], "shim.executable"), "shim executable")
        if not os.access(exe, os.X_OK):
            raise ValueError("shim.executable must be executable: %s" % exe)
        resolved_shim["executable"] = str(exe)
    elif toolchain != "dotnet":
        raise ValueError("a command toolchain names its shim.executable")
    build = doc.get("build")
    if not isinstance(build, dict) or set(build) != {"command", "prompt"} \
            or not isinstance(build["prompt"], str) or not build["prompt"]:
        raise ValueError("build must hold command and prompt")
    build_command = _strings(build["command"], "build.command")
    if build_command[0] != shim["tool"]:
        raise ValueError("build.command must start with the shim tool %r" % shim["tool"])
    # One grader per test runner (tests.runner of the manifest selects it), or a
    # single `grader`, which serves the runner its kind implies.
    if ("grader" in doc) == ("graders" in doc):
        raise ValueError("declare exactly one of grader and graders")
    graders = doc.get("graders")
    if "grader" in doc:
        grader = doc["grader"]
        kind = grader.get("kind") if isinstance(grader, dict) else None
        graders = {"dotnet-test" if kind == "xunit-heldout" else "command": grader}
    if not isinstance(graders, dict) or not graders or set(graders) - set(RUNNERS):
        raise ValueError("graders maps test runners (%s) to graders" % ", ".join(RUNNERS))
    resolved_graders = {runner: _grader(grader, toolchain, base, runner)
                        for runner, grader in graders.items()}
    preflight = doc.get("preflight")
    if not isinstance(preflight, dict) or preflight.get("kind") not in ("calor-canary", "none", "command"):
        raise ValueError('preflight must be {"kind": "calor-canary" | "none" | "command"}')
    if (preflight["kind"] == "calor-canary") != calor:
        raise ValueError("the calor-canary preflight belongs to calorProduct arm types")
    resolved_preflight = {"kind": preflight["kind"]}
    if preflight["kind"] == "command":
        if set(preflight) != {"kind", "command"}:
            raise ValueError("a command preflight holds command")
        resolved_preflight["command"] = _command(preflight["command"], "preflight.command", base)
    elif set(preflight) != {"kind"}:
        raise ValueError("preflight kind %s takes no other fields" % preflight["kind"])
    block = doc.get("writeBlock")
    if block is not None:
        if (not isinstance(block, dict) or set(block) != {"pattern", "message", "standalone"}
                or not all(isinstance(block[k], str) and block[k] for k in ("pattern", "message"))
                or not isinstance(block["standalone"], bool)):
            raise ValueError("writeBlock must be null or {pattern, message, standalone}")
        re.compile(block["pattern"])
        if re.search(r"[\x27\"\\\\]", block["message"]):
            raise ValueError("writeBlock.message must not contain quotes or backslashes")
    patterns = doc.get("agentBuildPatterns")
    if not isinstance(patterns, list):
        raise ValueError("agentBuildPatterns must be a list")
    for item in patterns:
        if (not isinstance(item, dict) or set(item) != {"class", "regex"}
                or not all(isinstance(item[k], str) and item[k] for k in item)):
            raise ValueError("each agentBuildPatterns entry holds class and regex")
        re.compile(item["regex"])
    spec = doc.get("isolation")
    if spec is not None:
        if not isinstance(spec, dict) or set(spec) - {"executables", "readTrees", "passEnv", "checks"}:
            raise ValueError("isolation holds executables, readTrees, passEnv and checks")
        _strings(spec.get("executables", []), "isolation.executables", allow_empty=True)
        _strings(spec.get("passEnv", []), "isolation.passEnv", allow_empty=True)
        for tree in spec.get("readTrees", []):
            if not isinstance(tree, dict) or not ({"command"} == set(tree) or set(tree) <= {"env", "default"}
                                                  and "env" in tree
                                                  or set(tree) == {"path"} and isinstance(tree["path"], str)):
                raise ValueError('isolation.readTrees entries are {"command": [...]}, {"path"} or {"env", "default"}')
        for check in spec.get("checks", []):
            _strings(check, "isolation.checks entry")
    elif toolchain != "dotnet":
        spec = None
    return {
        "isolation": spec,
        "name": name, "schema": ARM_TYPE_SCHEMA, "toolchain": toolchain, "calorProduct": calor,
        "definition": str(path.resolve()), "definitionDir": str(base),
        "definitionSha256": sha256_file(path),
        "starter": doc["starter"], "reference": doc["reference"], "project": resolved_project,
        "sourceGlobs": globs, "excludeDirs": excludes, "shim": resolved_shim,
        "build": {"command": build_command, "prompt": build["prompt"]},
        "graders": resolved_graders, "preflight": resolved_preflight, "writeBlock": block,
        "agentBuildPatterns": [dict(item) for item in patterns],
    }


def load_definition(key, root=None):
    """Read and validate <root>/<key>/arm.json. Returns a normalized dict."""
    if not isinstance(key, str) or not KEY_RE.match(key):
        raise ValueError("arm key %r must match %s" % (key, KEY_RE.pattern))
    if key in RESERVED_KEYS:
        raise ValueError("arm key %r is reserved for the pair's own arms" % key)
    base = definitions_root(root) / key
    path = base / "arm.json"
    if not path.is_file():
        raise ValueError("no arm definition for key %r (looked for %s)" % (key, path))
    _regular_file(path, "arm definition")
    try:
        doc = json.loads(path.read_text(encoding="utf-8"))
    except ValueError as exc:
        raise ValueError("arm definition %s is not valid JSON: %s" % (path, exc))
    if not isinstance(doc, dict):
        raise ValueError("arm definition %s must be a JSON object" % path)
    unknown = sorted(set(doc) - DEFINITION_KEYS)
    if unknown:
        raise ValueError("arm definition %s has unknown keys: %s" % (path, ", ".join(unknown)))
    if doc.get("key") != key:
        raise ValueError("arm definition key %r does not equal its directory %r" % (doc.get("key"), key))
    label = doc.get("label")
    if not isinstance(label, str) or not LABEL_RE.match(label):
        raise ValueError("label must match %s" % LABEL_RE.pattern)
    language = doc.get("language")
    try:
        arm_type = load_arm_type(language, root)
    except ValueError as exc:
        raise ValueError("language must name an arm type: %s" % exc)
    fixtures = doc.get("fixtures")
    if fixtures not in ("per-pair", "pair"):
        raise ValueError('fixtures must be "per-pair" or "pair"')
    base = base.resolve()
    project = None
    if "project" in doc:
        if arm_type["project"]["kind"] != "file":
            raise ValueError("project is supported for csharp definitions only, or another arm "
                             "type whose project kind is file (a Calor arm renders the product template)")
        project = _regular_file(_inside(base, doc["project"], "project"), "project")
    side_files = []
    raw_sides = doc.get("sideFiles", [])
    if not isinstance(raw_sides, list):
        raise ValueError("sideFiles must be a list")
    if raw_sides and project is None:
        raise ValueError("sideFiles require a project")
    for rel in raw_sides:
        side = _regular_file(_inside(base, rel, "side file"), "side file")
        if side.name == "Src.csproj":
            raise ValueError("a side file must not be named Src.csproj")
        side_files.append(side)
    names = [p.name for p in side_files]
    if len(set(names)) != len(names):
        raise ValueError("side file names must be unique: %s" % names)
    channels = doc.get("catchChannels", {})
    if not isinstance(channels, dict) or set(channels) - set(CHANNELS):
        raise ValueError("catchChannels may only hold %s" % ", ".join(CHANNELS))
    for name, values in channels.items():
        if (not isinstance(values, list)
                or not all(isinstance(v, str) and v and not v.isspace() for v in values)):
            raise ValueError("catchChannels.%s must be a list of non-empty strings" % name)
    binding = {}
    for name in ("armRepoRoot", "calorDll", "exemplar"):
        if name in doc:
            if not isinstance(doc[name], str) or not doc[name]:
                raise ValueError("%s must be a non-empty string" % name)
            binding[name] = doc[name]
    if "syntax" in doc:
        if doc["syntax"] != SYNTAX:
            raise ValueError("syntax accepts only %s" % SYNTAX)
        binding["syntax"] = SYNTAX
    if "initializedWorkspace" in doc:
        if doc["initializedWorkspace"] is not True or language != "calor":
            raise ValueError("initializedWorkspace is true or absent, and only on a calor arm")
        binding["initializedWorkspace"] = True
    if not arm_type["calorProduct"] and ({"armRepoRoot", "calorDll"} & set(binding)):
        raise ValueError("armRepoRoot and calorDll bind a Calor product; a %s arm has none" % language)
    outside = fixtures == "per-pair" or project is not None
    return {
        "key": key,
        "label": label,
        "language": language,
        "fixtures": fixtures,
        "definition": str(path.resolve()),
        "definitionDir": str(base),
        "definitionSha256": sha256_file(path),
        "project": str(project) if project else None,
        "projectSha256": sha256_file(project) if project else None,
        "sideFiles": [str(p) for p in side_files],
        "sideFilesSha256": {p.name: sha256_file(p) for p in side_files},
        "catchChannels": {name: list(channels.get(name, [])) for name in CHANNELS},
        "binding": binding,
        "outsidePair": outside,
    }


def load_overlay(definition, pair_name):
    path = Path(definition["definitionDir"]) / "pairs" / pair_name / "overlay.json"
    if not path.exists():
        return None
    _regular_file(path, "overlay")
    try:
        doc = json.loads(path.read_text(encoding="utf-8"))
    except ValueError as exc:
        raise ValueError("overlay %s is not valid JSON: %s" % (path, exc))
    if not isinstance(doc, dict) or set(doc) - OVERLAY_KEYS:
        raise ValueError("overlay %s may only hold %s" % (path, ", ".join(sorted(OVERLAY_KEYS))))
    if not isinstance(doc.get("seededFunction"), str) or not IDENT_RE.match(doc["seededFunction"]):
        raise ValueError("overlay %s: seededFunction must be a function name" % path)
    state = doc.get("starterState")
    if state not in STATES:
        raise ValueError("overlay %s: starterState must be one of %s" % (path, ", ".join(STATES)))
    want = {"build-blocked": "diagnostic", "smoke-fails": "exception"}.get(state)
    for field in ("diagnostic", "exception"):
        if field == want:
            if not isinstance(doc.get(field), str) or not doc[field]:
                raise ValueError("overlay %s: %s requires %s" % (path, state, field))
        elif field in doc:
            raise ValueError("overlay %s: %s is only valid with its own state" % (path, field))
    return dict(doc, file=str(path.resolve()), sha256=sha256_file(path))


def resolve(pair_dir, key, root=None, syntax=None, arm=None):
    """Resolve one pair's inputs under a definition. Refusals raise ValueError."""
    pair_path = Path(pair_dir).resolve()
    pair = json.loads((pair_path / "pair.json").read_text(encoding="utf-8"))
    arms = pair.get("arms") if isinstance(pair, dict) else None
    if isinstance(arms, dict) and key in arms:
        raise ValueError("pair.json already defines arms[%r]; it takes precedence" % key)
    definition = load_definition(key, root)
    if arm is not None and arm != definition["language"]:
        raise ValueError("--arm %s does not match the definition's language %s"
                         % (arm, definition["language"]))
    if syntax not in (None, "", SYNTAX):
        raise ValueError("--syntax accepts only %s" % SYNTAX)
    if definition["outsidePair"] and syntax != SYNTAX:
        raise ValueError("arm %r takes its starter, reference or project from outside the pair "
                         "directory; it is honoured only under --syntax %s" % (key, SYNTAX))
    if definition["binding"].get("syntax") == SYNTAX and syntax != SYNTAX:
        raise ValueError("arm %r declares syntax %s; pass --syntax %s" % (key, SYNTAX, SYNTAX))
    language = definition["language"]
    if definition["fixtures"] == "per-pair":
        base = Path(definition["definitionDir"]) / "pairs" / pair_path.name
        starter, reference = base / "starter", base / "reference"
    else:
        arm_type = load_arm_type(language, root)
        starter = pair_path / arm_type["starter"]
        reference = pair_path / arm_type["reference"]
    if starter.is_symlink() or not starter.is_dir():
        raise ValueError("starter directory missing for arm %r: %s" % (key, starter))
    if reference.is_symlink() or not reference.is_dir():
        reference = None
    out = dict(definition)
    out.update({
        "pair": pair_path.name,
        "starter": str(starter.resolve()),
        "reference": str(reference.resolve()) if reference else None,
        # run-pair.sh applies "$PAIR_DIR/$REFERENCE_DIR"; `..` resolves physically.
        "referenceRel": os.path.relpath(reference.resolve(), pair_path) if reference else None,
        "overlay": load_overlay(definition, pair_path.name),
    })
    return out


def project_hashes(src_dir, definition):
    """SHA-256 of Src.csproj and each side file as they sit in a workspace."""
    src = Path(src_dir)
    names = ["Src.csproj"] + [Path(p).name for p in definition.get("sideFiles", [])]
    hashes = {}
    for name in names:
        path = src / name
        hashes[name] = sha256_file(path) if path.is_file() and not path.is_symlink() else None
    return hashes


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    sub = parser.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("resolve")
    p.add_argument("pair_dir"); p.add_argument("key")
    p.add_argument("--definitions"); p.add_argument("--syntax")
    p.add_argument("--arm")
    p = sub.add_parser("describe")
    p.add_argument("key"); p.add_argument("--definitions")
    p = sub.add_parser("arm-type")
    p.add_argument("name"); p.add_argument("--definitions")
    p = sub.add_parser("arm-types")
    p.add_argument("--definitions")
    p = sub.add_parser("isolation")
    p.add_argument("name"); p.add_argument("--definitions")
    p = sub.add_parser("project-hashes")
    p.add_argument("src_dir"); p.add_argument("definition_json")
    args = parser.parse_args(argv)
    try:
        if args.cmd == "resolve":
            result = resolve(args.pair_dir, args.key, args.definitions, args.syntax, args.arm)
        elif args.cmd == "describe":
            result = load_definition(args.key, args.definitions)
        elif args.cmd == "arm-type":
            result = load_arm_type(args.name, args.definitions)
        elif args.cmd == "arm-types":
            result = arm_type_names(args.definitions)
        elif args.cmd == "isolation":
            result = resolve_isolation(args.name, args.definitions)
        else:
            result = project_hashes(args.src_dir, json.loads(args.definition_json))
    except (OSError, ValueError) as exc:
        sys.stderr.write("arm definition refused: %s\n" % exc)
        return 3
    json.dump(result, sys.stdout, sort_keys=True)
    sys.stdout.write("\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
