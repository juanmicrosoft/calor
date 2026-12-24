#!/usr/bin/env python3
"""Selection and screen driver for the 0.36 change-verification study.

Registration: docs/plans/0.36-change-verification-registration.md, sections 3 and 4.
It lists repositories, finds candidate files, and walks git history. It clones
(blobless, no checkout) into a git-ignored cache and reads file contents with
`git show`. It never builds, restores or runs anything from a repository.

  study.py repos     --out manifest.json            # 3.1
  study.py select    --manifest manifest.json --cache DIR --out selection.json [--only owner/name]
  study.py self-test
"""
from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
TOOL = HERE / "bin" / "Release" / "net10.0" / "Calor.ChangeStudy.dll"
LICENCES = ["mit", "apache-2.0", "bsd-3-clause"]
NAMED = ["nopSolutions/nopCommerce", "OrchardCMS/OrchardCore", "jellyfin/jellyfin",
         "umbraco/Umbraco-CMS", "QuantConnect/Lean"]
SKIP_PARTS = {"spec", "specs", "benchmark", "benchmarks", "sample", "samples", "example", "examples",
              "demo", "demos", "docs", "generated", "obj", "bin"}
TEST_WORDS = ("test", "tests")
SKIP_SUFFIXES = (".g.cs", ".designer.cs", ".generated.cs")
TERMS = {"pricing", "discount", "discounts", "quota", "quotas", "entitlement", "entitlements",
         "fee", "fees", "tax", "taxes", "shipping", "ratelimit", "ratelimiter"}
LIMIT_WORDS = {"limit", "limits", "limiter", "limiting", "limited"}


def run(cmd, cwd=None, check=True, env=None):
    result = subprocess.run(cmd, cwd=cwd, capture_output=True, text=True, env=env, errors="replace")
    if check and result.returncode != 0:
        raise RuntimeError(f"{' '.join(map(str, cmd))}\n{result.stderr[-2000:]}")
    return result.stdout


def tool(*args):
    out = run(["dotnet", str(TOOL), *map(str, args)])
    return [json.loads(line) for line in out.splitlines() if line.strip()]


def words(name: str) -> list[str]:
    """Split a file name at case changes, digits, '_', '-' and '.' (registration 3.2)."""
    parts = re.findall(r"[A-Z]+(?![a-z])|[A-Z]?[a-z]+|\d+", name)
    return [p.lower() for p in parts]


def is_candidate(path: str) -> bool:
    lower = path.lower()
    if not lower.endswith(".cs") or lower.endswith(SKIP_SUFFIXES):
        return False
    segments = lower.split("/")
    for segment in segments[:-1]:
        for part in segment.split("."):
            if part in SKIP_PARTS or part.startswith(TEST_WORDS) or part.endswith(TEST_WORDS):
                return False
    stem = path.rsplit("/", 1)[-1][:-3]
    ws = words(stem)
    if any(w in TERMS for w in ws):
        return True
    return any(a == "rate" and b in LIMIT_WORDS for a, b in zip(ws, ws[1:]))


# ---------------------------------------------------------------- 3.1 repositories

def cmd_repos(args):
    fields = "fullName,stargazersCount,license,defaultBranch,isArchived,isFork,visibility"
    raw, merged = {}, {}
    for lic in LICENCES:
        out = run(["gh", "search", "repos", "--language", "C#", "--license", lic, "--archived=false",
                   "--include-forks=false", "--visibility", "public", "--sort", "stars", "--order", "desc", "--limit", "200",
                   "--json", fields])
        raw[lic] = json.loads(out)
        for repo in raw[lic]:
            merged[repo["fullName"]] = repo
    ranked = sorted(merged.values(), key=lambda r: (-r["stargazersCount"], r["fullName"]))
    ranked = [r for r in ranked if r["fullName"].lower() != "juanmicrosoft/calor"][:200]

    repos, dropped = [], []

    def add(full_name, rank, group):
        info = json.loads(run(["gh", "api", f"repos/{full_name}"]))
        if info.get("visibility") != "public" or info.get("private"):
            dropped.append(full_name)  # dropped and counted; the list is not refilled (3.1)
            return
        branch = info["default_branch"]
        sha = run(["gh", "api", f"repos/{info['full_name']}/commits/{branch}", "--jq", ".sha"]).strip()
        repos.append({"rank": rank, "repo": info["full_name"], "stars": info["stargazers_count"],
                      "licence": (info.get("license") or {}).get("key"), "branch": branch, "commit": sha,
                      "group": group})

    for rank, r in enumerate(ranked, 1):
        add(r["fullName"], rank, "rule-selected")
    listed = {r["repo"].lower() for r in repos}
    for name in NAMED:  # a named repository among the 200 belongs to the rule-selected group only (3.6)
        if name.lower() not in listed:
            add(name, None, "named")
    Path(args.out).write_text(json.dumps({"listed": args.date, "query": {
        "command": "gh search repos --language C# --license <L> --visibility public --archived=false "
                   "--include-forks=false --sort stars --order desc --limit 200", "licences": LICENCES},
        "raw": raw, "droppedNotPublic": dropped, "repos": repos}, indent=1) + "\n")
    print(f"{len(repos)} repositories written to {args.out}")


# ---------------------------------------------------------------- git helpers

def clone(repo: str, commit: str, cache: Path) -> Path:
    target = cache / repo.replace("/", "__")
    env = dict(os.environ, GIT_TERMINAL_PROMPT="0")
    if not (target / "HEAD").exists():
        target.mkdir(parents=True, exist_ok=True)
        run(["git", "init", "--bare", "-q", str(target)])
        run(["git", "-C", str(target), "remote", "add", "origin", f"https://github.com/{repo}.git"])
        run(["git", "-C", str(target), "config", "remote.origin.promisor", "true"])
        run(["git", "-C", str(target), "config", "remote.origin.partialclonefilter", "blob:none"])
    have = subprocess.run(["git", "-C", str(target), "cat-file", "-e", commit + "^{commit}"],
                          capture_output=True).returncode == 0
    if not have:
        run(["git", "-C", str(target), "fetch", "-q", "--filter=blob:none", "origin", commit], env=env)
    return target


def show(git: Path, commit: str, path: str) -> str | None:
    result = subprocess.run(["git", "-C", str(git), "show", f"{commit}:{path}"], capture_output=True)
    return result.stdout.decode("utf-8", errors="replace") if result.returncode == 0 else None


def tree(git: Path, commit: str) -> list[str]:
    return run(["git", "-C", str(git), "ls-tree", "-r", "--name-only", commit]).splitlines()


def history(git: Path, commit: str, path: str) -> list[tuple[str, str, str | None]]:
    """Newest first: (commit, path at that commit, path before it or None when added)."""
    out = run(["git", "-C", str(git), "log", "--follow", "--first-parent", "--format=%x00%H",
               "--name-status", commit, "--", path])
    entries = []
    for block in out.split("\x00")[1:]:
        lines = [l for l in block.splitlines() if l.strip()]
        sha, status = lines[0], lines[1:] if len(lines) > 1 else []
        if not status:
            continue
        cols = status[0].split("\t")
        if cols[0].startswith("R") or cols[0].startswith("C"):
            entries.append((sha, cols[2], cols[1]))
        elif cols[0] == "A":
            entries.append((sha, cols[1], None))
        elif cols[0] == "D":
            continue
        else:
            entries.append((sha, cols[1], cols[1]))
    return entries


def enums_declared(git: Path, commit: str, names: set[str]) -> set[str]:
    found = set()
    for name in sorted(names):
        hit = subprocess.run(["git", "-C", str(git), "grep", "-l", "-E", rf"(^|[^A-Za-z0-9_])enum[[:space:]]+{re.escape(name)}([^A-Za-z0-9_]|$)",
                              commit, "--", "*.cs"], capture_output=True, text=True)
        if not hit.stdout.strip():
            continue
        # Underlying type must be int (registration 3.3): reject `enum Name : byte` and the like.
        lines = subprocess.run(["git", "-C", str(git), "grep", "-h", "-E",
                                rf"(^|[^A-Za-z0-9_])enum[[:space:]]+{re.escape(name)}([^A-Za-z0-9_]|$)",
                                commit, "--", "*.cs"], capture_output=True, text=True).stdout
        bases = re.findall(rf"enum\s+{re.escape(name)}\s*:\s*([A-Za-z0-9_.]+)", lines)
        if all(b in ("int", "Int32", "System.Int32") for b in bases):
            found.add(name)
    return found


def enum_files(git: Path, commit: str, names: list[str], scratch: Path, start: int = 0) -> list[Path]:
    files = []
    for name in names:
        hit = subprocess.run(["git", "-C", str(git), "grep", "-l", "-E",
                              rf"(^|[^A-Za-z0-9_])(enum|class|struct|interface|record)[[:space:]]+{re.escape(name)}([^A-Za-z0-9_]|$)", commit, "--", "*.cs"],
                             capture_output=True, text=True)
        for line in sorted(hit.stdout.splitlines())[:1]:  # first declaration in ordinal path order
            path = line.split(":", 1)[1]
            text = show(git, commit, path)
            if text is not None:
                f = scratch / f"support_{start + len(files)}.cs"
                f.write_text(text)
                files.append(f)
    return files


# ---------------------------------------------------------------- 3.3 to 3.5

def compiles(git: Path, commit: str, path: str, type_name: str, scratch: Path) -> dict:
    text = show(git, commit, path)
    if text is None:
        return {"Ok": False, "Errors": ["file absent"]}
    src = scratch / "component.cs"
    src.write_text(text)
    result = tool("compile", src, "--type", type_name)[0]
    support = []
    for _ in range(8):
        if result["Ok"] or not result["Missing"]:
            break
        more = enum_files(git, commit, result["Missing"], scratch, len(support))
        if not more:
            break
        support += more
        extra = [a for f in support for a in ("--support", f)]
        result = tool("compile", src, "--type", type_name, *extra)[0]
    return result


def analyse_file(git: Path, commit: str, path: str, scratch: Path) -> list[dict]:
    """One record per type in the file that is a strict or relaxed component at the pin."""
    text = show(git, commit, path)
    if text is None:
        return []
    src = scratch / "head.cs"
    src.write_text(text)
    first = tool("classify", src)[0]
    unknown = {u for t in first for u in t["UnknownTypes"]}
    enums = enums_declared(git, commit, unknown) if unknown else set()
    enum_arg = ["--enums", ",".join(sorted(enums))] if enums else []
    types = tool("classify", src, *enum_arg)[0]
    records = [{"type": t["Name"], "strict": t["Strict"], "relaxed": t["Relaxed"],
                "nonIntegerOnly": t["NonIntegerOnly"], "decimalOnly": t["DecimalOnly"],
                "qualifying": t["Qualifying"]}
               for t in types if t["Strict"] or t["Relaxed"] or t["NonIntegerOnly"]]
    wanted = [r for r in records if r["strict"] or r["relaxed"]]
    if not wanted:
        return records

    log = history(git, commit, path)
    pairs = scratch / "pairs.tsv"
    blobs = scratch / "blobs"
    blobs.mkdir(exist_ok=True)
    rows = []
    for i, (sha, now, before) in enumerate(log):
        new = show(git, sha, now)
        old = show(git, sha + "^", before) if before else None
        fn, fo = blobs / f"{i}_new.cs", blobs / f"{i}_old.cs"
        if new is not None:
            fn.write_text(new)
        if old is not None:
            fo.write_text(old)
        rows.append(f"{i}\t{fo if old is not None else '-'}\t{fn if new is not None else '-'}")
    pairs.write_text("\n".join(rows) + "\n")
    diffs = {int(d["id"]): d["result"] for d in tool("diff-batch", pairs, *enum_arg)} if rows else {}

    for record in wanted:
        strict = record["strict"]
        changes, per_method = [], {}
        for i, (sha, now, before) in enumerate(log):  # newest first
            diff = next((t for t in diffs.get(i, []) if t["Name"] == record["type"]), None)
            if diff is None or diff["After"] == "absent":
                break  # the history ends where the class is absent (3.4); renames are not followed
            if strict:
                ok = diff["Before"] == "strict" and diff["After"] == "strict"
                rules = diff["ChangedAny"]  # any method body, public or not (3.4)
            else:
                ok = diff["Before"] in ("strict", "relaxed") and diff["After"] in ("strict", "relaxed")
                rules = diff["Changed"]
            if not ok or not rules:
                continue
            changes.append({"commit": sha, "path": now, "parentPath": before, "rules": rules})
            for rule in rules:
                per_method[rule] = per_method.get(rule, 0) + 1
        record["historyCommits"] = len(log)
        record["behaviourChanges"] = len(changes)  # one per commit, however many rules it changes
        record["perMethod"] = per_method
        if not strict:
            continue  # relaxed components are a count only
        record["changes"] = changes
        record["included"] = False
        if len(changes) < 20:
            record["inclusionFailure"] = "fewer than 20 behaviour changes"
            continue
        failure = None
        for change in changes:  # every behaviour change must compile as the commit leaves it (3.5)
            result = compiles(git, change["commit"], change["path"], record["type"], scratch)
            if not result["Ok"]:
                failure = {"at": change["commit"], "errors": result.get("Errors", [])[:2]}
                break
        if failure:
            record["inclusionFailure"] = failure
        else:
            record["included"] = True
    return records


def cmd_select(args):
    manifest = json.loads(Path(args.manifest).read_text())
    cache = Path(args.cache)
    out_path = Path(args.out)
    done = json.loads(out_path.read_text()) if out_path.exists() else {"repos": {}}
    for entry in manifest["repos"]:
        repo = entry["repo"]
        if args.only and repo != args.only:
            continue
        if repo in done["repos"]:
            continue
        record = {"rank": entry["rank"], "group": entry["group"], "commit": entry["commit"],
                  "licence": entry["licence"]}
        try:
            git = clone(repo, entry["commit"], cache)
            paths = sorted(p for p in tree(git, entry["commit"]) if is_candidate(p))
            record["candidateFiles"] = len(paths)
            record["files"] = {}
            for path in paths:
                with tempfile.TemporaryDirectory() as scratch:
                    types = analyse_file(git, entry["commit"], path, Path(scratch))
                if types:
                    record["files"][path] = types
        except Exception as error:  # recorded, never silently skipped
            record["error"] = str(error)[-500:]
        done["repos"][repo] = record
        out_path.write_text(json.dumps(done, indent=1) + "\n")
        strict = sum(1 for f in record.get("files", {}).values() for t in f if t["strict"])
        relaxed = sum(1 for f in record.get("files", {}).values() for t in f if t["relaxed"])
        print(f"{entry['rank'] or 'named':>5} {repo}: {record.get('candidateFiles', '?')} candidate files, "
              f"{strict} strict, {relaxed} relaxed{' ERROR' if 'error' in record else ''}", flush=True)


# ---------------------------------------------------------------- self-test

def cmd_self_test(_args):
    assert is_candidate("src/Shop/ShippingFee.cs")
    assert is_candidate("src/Billing/TaxCalculator.cs")
    assert is_candidate("src/Api/RateLimiter.cs") and is_candidate("src/Api/Rate_Limit.cs")
    assert is_candidate("src/Api/RateLimitingMiddleware.cs")
    assert not is_candidate("src/Compilers/SyntaxNode.cs"), "Syntax must not match tax"
    assert not is_candidate("src/Feeds/FeedReader.cs"), "Feed must not match fee"
    assert not is_candidate("tests/Shop/ShippingFeeTests.cs")
    assert not is_candidate("src/Shop.Tests/ShippingFee.cs")
    assert not is_candidate("src/Shop/ShippingFee.g.cs")
    assert not is_candidate("src/UnitTests/ShippingFee.cs")
    assert is_candidate("src/Binding/TaxRule.cs"), "Binding must not match bin"
    assert words("HTTPRateLimiter2") == ["http", "rate", "limiter", "2"]

    with tempfile.TemporaryDirectory() as tmp:
        work, cache = Path(tmp) / "work", Path(tmp) / "cache"
        work.mkdir()
        env = dict(os.environ, GIT_AUTHOR_NAME="t", GIT_AUTHOR_EMAIL="t@example.invalid",
                   GIT_COMMITTER_NAME="t", GIT_COMMITTER_EMAIL="t@example.invalid")
        git = lambda *a: run(["git", "-C", str(work), "-c", "commit.gpgsign=false", *a], env=env)
        git("init", "-q", "-b", "main")
        (work / "src").mkdir()
        body = ("namespace Shop {{ public enum Tier {{ Basic, Gold }}\n"
                "public class ShippingFee {{\n"
                "  public int Fee(int subtotal, Tier t) {{ if (subtotal >= {n}) return 0; return 5; }}\n"
                "  public bool Free(int subtotal) => subtotal >= {n};\n}} }}\n")
        for n in range(24):  # 24 commits
            (work / "src" / "ShippingFee.cs").write_text(body.format(n=1000 + n))
            git("add", "-A")
            git("commit", "-q", "-m", f"threshold {n}")
            if n == 5:  # a whitespace-only commit is not a behaviour change
                (work / "src" / "ShippingFee.cs").write_text(body.format(n=1000 + n).replace("{ if", "{   if"))
                git("commit", "-q", "-am", "format")
        head = git("rev-parse", "HEAD").strip()
        with tempfile.TemporaryDirectory() as scratch:
            records = analyse_file(work / ".git", head, "src/ShippingFee.cs", Path(scratch))
        (fee,) = [r for r in records if r["type"] == "ShippingFee"]
        assert fee["strict"], fee
        # 23 commits after the first each change two rules; the format commit is not a change.
        assert fee["behaviourChanges"] == 23, fee["behaviourChanges"]
        assert fee["perMethod"] == {"Fee(int,Tier)": 23, "Free(int)": 23}, fee["perMethod"]
        assert fee["included"], fee
    print("self-test: OK")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("repos"); p.add_argument("--out", required=True); p.add_argument("--date", required=True)
    p.set_defaults(fn=cmd_repos)
    p = sub.add_parser("select"); p.add_argument("--manifest", required=True)
    p.add_argument("--cache", required=True); p.add_argument("--out", required=True); p.add_argument("--only")
    p.set_defaults(fn=cmd_select)
    p = sub.add_parser("self-test"); p.set_defaults(fn=cmd_self_test)
    args = parser.parse_args()
    if not TOOL.exists():
        sys.exit(f"build the tool first: dotnet build -c Release {HERE}")
    args.fn(args)


if __name__ == "__main__":
    main()
