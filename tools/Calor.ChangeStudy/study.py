#!/usr/bin/env python3
"""Selection driver for the 0.36 change-verification study, registration section 3
(docs/plans/0.36-change-verification-registration.md).

It lists repositories, finds candidate files and walks git history. Repositories are fetched as
bare git objects into a git-ignored cache; nothing is checked out, built, restored or run.
A repository that cannot be read completely is an error to retry, never a zero count.

  study.py repos      # 3.1: writes manifest.json
  study.py select     # 3.2 to 3.4: one file per repository under results/, resumable
  study.py decide     # 3.6 and 3.7: writes selection.json
  study.py self-test

The compile test of 3.5 can change the outcome only for a component with at least 20 behaviour
changes. `decide` stops and names those components if there are any.
"""
from __future__ import annotations

import argparse
import concurrent.futures
import datetime
import hashlib
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from urllib.parse import quote

HERE = Path(__file__).resolve().parent
TOOL = HERE / "bin" / "Release" / "net10.0" / "Calor.ChangeStudy.dll"
LICENCES = ["mit", "apache-2.0", "bsd-3-clause"]
FIELDS = "fullName,stargazersCount,license,defaultBranch,isArchived,isFork,visibility"
NAMED = ["nopSolutions/nopCommerce", "OrchardCMS/OrchardCore", "jellyfin/jellyfin",
         "umbraco/Umbraco-CMS", "QuantConnect/Lean"]
SELF = "juanmicrosoft/calor"
SKIP_PARTS = {"spec", "specs", "benchmark", "benchmarks", "sample", "samples", "example", "examples",
              "demo", "demos", "docs", "generated", "obj", "bin"}
SKIP_SUFFIXES = (".g.cs", ".designer.cs", ".generated.cs")
TERMS = {"pricing", "discount", "discounts", "quota", "quotas", "entitlement", "entitlements",
         "fee", "fees", "tax", "taxes", "shipping", "ratelimit", "ratelimiter"}
LIMIT_WORDS = {"limit", "limits", "limiter", "limiting", "limited"}
MIN_CHANGES = 20
VERSION = hashlib.sha256(b"".join((HERE / f).read_bytes() for f in ("Program.cs", "study.py"))).hexdigest()[:16]


def run(cmd, stdin: bytes | None = None, env=None) -> bytes:
    result = subprocess.run([str(c) for c in cmd], input=stdin, capture_output=True, env=env)
    if result.returncode != 0:
        raise RuntimeError(f"exit {result.returncode}: {' '.join(map(str, cmd))[:300]}\n"
                           + result.stderr.decode(errors="replace")[-1500:])
    return result.stdout


def now() -> str:
    return datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="seconds")


def ordinal(path: str) -> bytes:
    """.NET ordinal order compares UTF-16 code units."""
    return path.encode("utf-16-be", "surrogatepass")


# --- 3.1 repositories ------------------------------------------------------------------------

def search_command(licence: str) -> list[str]:
    return ["gh", "search", "repos", "--language", "C#", "--license", licence, "--visibility", "public",
            "--archived=false", "--include-forks=false", "--sort", "stars", "--order", "desc",
            "--limit", "200", "--json", FIELDS]


def merge(lists: list[list[dict]]) -> list[dict]:
    """First 200 by stars, then by full name; Calor leaves after the cut, and nothing refills."""
    unique = {r["fullName"].lower(): r for rows in lists for r in rows}
    ranked = sorted(unique.values(), key=lambda r: (-r["stargazersCount"], ordinal(r["fullName"])))
    return [r for r in ranked[:200] if r["fullName"].lower() != SELF]


def api(path: str) -> dict | None:
    """None only when GitHub says the repository is not there (404, 451)."""
    for attempt in range(4):
        result = subprocess.run(["gh", "api", path], capture_output=True, text=True)
        if result.returncode == 0:
            return json.loads(result.stdout)
        if "HTTP 404" in result.stderr or "HTTP 451" in result.stderr:
            return None
        time.sleep(5 * (attempt + 1))
    raise RuntimeError(f"gh api {path}: {result.stderr[-300:]}")


def pin(name: str) -> dict:
    owner, repo = name.split("/")
    info = api(f"repos/{quote(owner)}/{quote(repo)}")
    if info is None or info.get("visibility") != "public":
        return {"name": name, "dropped": "not public"}
    head = api(f"repos/{quote(owner)}/{quote(repo)}/commits/{quote(info['default_branch'], safe='')}")
    if head is None:  # public but unreadable: a branch renamed meanwhile, or an empty repository
        raise RuntimeError(f"{name} is public but has no head on {info['default_branch']}; list again")
    return {"name": name, "url": info["clone_url"], "branch": info["default_branch"], "commit": head["sha"],
            "stars": info["stargazers_count"], "licence": (info.get("license") or {}).get("spdx_id")}


def cmd_repos(args):
    started = now()
    searches = []
    for licence in LICENCES:
        command = search_command(licence)
        at = now()
        searches.append({"command": command, "at": at, "output": run(command).decode()})
        time.sleep(3)
    listed = merge([json.loads(s["output"]) for s in searches])
    names = [r["fullName"] for r in listed]
    known = {n.lower() for n in names}
    extra = [n for n in NAMED if n.lower() not in known]
    with concurrent.futures.ThreadPoolExecutor(4) as pool:
        pins = list(pool.map(pin, names + extra))
    finished = now()
    if started[:10] != finished[:10]:
        raise SystemExit("the listing crossed midnight UTC; the registration asks for one day. Run it again.")
    ranked = [{"rank": i + 1, **p} for i, p in enumerate(pins[:len(names)])]
    manifest = {"date": started[:10], "started": started, "finished": finished, "searches": searches,
                "repositories": ranked, "namedOnly": pins[len(names):]}
    args.manifest.write_text(json.dumps(manifest, indent=1) + "\n")
    print(f"{len(names)} listed, {sum('dropped' in p for p in ranked)} dropped, {len(extra)} named outside the list")


# --- 3.2 candidate files ---------------------------------------------------------------------

def words(stem: str) -> list[str]:
    out, current = [], ""
    for i, ch in enumerate(stem):
        if ch.isdigit() or ch in "_-.":
            out.append(current)
            current = ""
            continue
        previous = stem[i - 1] if i else ""
        following = stem[i + 1] if i + 1 < len(stem) else ""
        if ch.isupper() and (previous.islower() or (previous.isupper() and following.islower())):
            out.append(current)
            current = ""
        current += ch
    return [w.lower() for w in out + [current] if w]


def is_candidate(path: str) -> bool:
    *directories, name = path.split("/")
    if not name.endswith(".cs") or name.lower().endswith(SKIP_SUFFIXES):
        return False
    for part in (p for d in directories for p in d.lower().split(".")):
        if part in SKIP_PARTS or part.startswith("test") or part.endswith(("test", "tests")):
            return False
    found = words(name[:-3])
    return any(w in TERMS for w in found) or any(
        a == "rate" and b in LIMIT_WORDS for a, b in zip(found, found[1:]))


def git(directory: Path, *args, **kw) -> bytes:
    return run(["git", "--literal-pathspecs", "--git-dir", directory, "-c", "core.quotePath=false", *args], **kw)


def tree(directory: Path, commit: str) -> dict[str, str]:
    """Regular files only: a symlink's blob is a path, not source."""
    files = {}
    for entry in git(directory, "ls-tree", "-r", "-z", commit).split(b"\0"):
        if entry:
            meta, path = entry.split(b"\t", 1)
            mode, kind, oid = meta.decode().split()
            if kind == "blob" and mode in ("100644", "100755"):
                files[path.decode("utf-8", "surrogateescape")] = oid
    return files


# --- 3.4 history -----------------------------------------------------------------------------

def history(directory: Path, commit: str, path: str) -> list[dict]:
    """Versions of the file, newest to oldest, as blob ids on each side of every commit."""
    raw = git(directory, "log", "--follow", "--first-parent", "--raw", "--no-abbrev", "-z",
              "--format=%x01%H", commit, "--", path)
    versions, expected = [], None
    for record in raw.split(b"\x01")[1:]:
        fields = [f for f in record.replace(b"\n", b"").split(b"\0") if f]
        sha, rest = fields[0].decode(), fields[1:]
        if not rest:
            continue
        meta = rest[0].decode().lstrip(":").split()
        before, after, status = meta[2], meta[3], meta[4]
        zero = lambda oid: None if set(oid) == {"0"} else oid
        # An added or copied file has no earlier version of itself.
        older = None if status[0] in "AC" else zero(before)
        newer = zero(after)
        if versions and newer != expected:
            raise RuntimeError(f"{path}: history is not contiguous at {sha}")
        versions.append({"commit": sha, "before": older, "after": newer})
        expected = older
        if older is None:
            break
    return versions


def fetch_objects(directory: Path, oids: set[str]):
    if not oids:
        return
    env = {**os.environ, "GIT_NO_LAZY_FETCH": "1"}
    check = git(directory, "cat-file", "--batch-check", stdin="\n".join(sorted(oids)).encode() + b"\n", env=env)
    missing = [line.split()[0] for line in check.splitlines() if line.endswith(b"missing")]
    if missing:
        git(directory, "-c", "fetch.negotiationAlgorithm=noop", "fetch", "-q", "origin", "--no-tags",
            "--no-write-fetch-head", "--filter=blob:none", "--stdin", stdin=b"\n".join(missing) + b"\n")


def tool(command: str, job: dict):
    with tempfile.TemporaryDirectory() as scratch:
        path = Path(scratch) / "job.json"
        path.write_text(json.dumps(job))
        return json.loads(run(["dotnet", TOOL, command, path]))


def examine(repo: dict, cache: Path) -> dict:
    """Everything of 3.7 for one pinned repository except the compile test."""
    work = cache / repo["name"].replace("/", "__")
    objects, snapshot = work / "history.git", work / "snapshot.git"
    if not (work / "cloned").exists():
        shutil.rmtree(work, ignore_errors=True)
        work.mkdir(parents=True)
        run(["git", "clone", "-q", "--bare", "--filter=blob:none", "--no-tags", "--single-branch",
             "--branch", repo["branch"], repo["url"], objects])
        (work / "cloned").touch()
    commit = repo["commit"]
    git(objects, "cat-file", "-e", commit)
    files = tree(objects, commit)
    source = {p: o for p, o in files.items() if p.lower().endswith(".cs")}
    candidates = sorted((p for p in files if is_candidate(p)), key=ordinal)
    result = {"name": repo["name"], "commit": commit, "tool": VERSION, "candidateFiles": candidates, "classes": []}
    if candidates:
        # A depth-one fetch brings every blob of the pinned tree in one pack.
        if not (work / "snapshot-ready").exists():
            shutil.rmtree(snapshot, ignore_errors=True)
            run(["git", "init", "-q", "--bare", snapshot])
            git(snapshot, "fetch", "-q", "--depth", "1", "--no-tags", repo["url"], commit)
            (work / "snapshot-ready").touch()
        index = str(work / "index.json")
        pinned = tool("pin", {"gitDir": str(snapshot), "index": index, "candidates": candidates,
                              "files": [{"path": p, "oid": o} for p, o in source.items()]})
        wanted = {f["path"]: [c["id"] for c in f["classes"] if c["component"] or c["relaxed"]] for f in pinned}
        wanted = {p: ids for p, ids in wanted.items() if ids}
        histories = [{"path": p, "classes": ids, "versions": history(objects, commit, p)} for p, ids in wanted.items()]
        fetch_objects(objects, {o for h in histories for v in h["versions"] for o in (v["before"], v["after"]) if o})
        walked = {(r["path"], r["id"]): r for r in
                  tool("history", {"gitDir": str(objects), "index": index, "files": histories})}
        for f in pinned:
            for c in f["classes"]:
                row = {"path": f["path"], **c}
                if found := walked.get((f["path"], c["id"])):
                    keys = ("behaviourChanges", "perMethod") if c["component"] else ("relaxedChanges", "relaxedPerMethod")
                    row["guessedTypes"] = sorted({*c["guessedTypes"], *found["guessedTypes"]})
                    row |= {"walked": found["walked"], "historyEnd": found["end"],
                            "changes": found[keys[0]], "perMethod": found[keys[1]]}
                result["classes"].append(row)
    result["counts"] = {
        "candidateFiles": len(candidates), "classes": len(result["classes"]),
        "components": sum(c["component"] for c in result["classes"]),
        "relaxed": sum(c["relaxed"] for c in result["classes"]),
        **{f"excluded_{k}": sum(c["exclusion"] == k for c in result["classes"]) for k in ("decimal", "floating", "mixed")}}
    shutil.rmtree(work)
    return result


def current(path: Path, repo: dict) -> dict | None:
    """The stored result, if this version of the tool wrote it for this commit."""
    if not path.exists():
        return None
    result = json.loads(path.read_text())
    return result if (result.get("commit"), result.get("tool")) == (repo["commit"], VERSION) else None


def cmd_select(args):
    manifest = json.loads(args.manifest.read_text())
    repos = [r for r in manifest["repositories"] + manifest["namedOnly"] if "dropped" not in r]
    if args.only:
        repos = [r for r in repos if r["name"].lower() == args.only.lower()]
        if not repos:
            raise SystemExit(f"{args.only} is not in the manifest")
    args.results.mkdir(exist_ok=True)

    def one(repo):
        out = args.results / (repo["name"].replace("/", "__") + ".json")
        if current(out, repo):
            return None
        begun = time.monotonic()
        try:
            result = examine(repo, args.cache)
        except Exception as error:  # reported and retried on the next run; never written as a result
            print(f"ERROR {repo['name']}: {str(error).strip().splitlines()[-1]}", flush=True)
            return repo["name"]
        out.write_text(json.dumps(result, indent=1) + "\n")
        top = max((len(c.get("changes", [])) for c in result["classes"] if c["component"]), default=0)
        print(f"{repo['name']}: {result['counts']} most changes {top} ({time.monotonic() - begun:.0f}s)", flush=True)
        return None

    with concurrent.futures.ThreadPoolExecutor(args.jobs) as pool:
        failed = [name for name in pool.map(one, repos) if name]
    if failed:
        raise SystemExit(f"{len(failed)} repositories incomplete: {', '.join(failed)}")
    print("complete")


# --- 3.6 and 3.7 -----------------------------------------------------------------------------

def decide(manifest: dict, results: dict[str, dict]) -> dict:
    def components(name):
        return [{"repository": name, "path": c["path"], "id": c["id"], "changes": len(c["changes"]),
                 "guessedTypes": c["guessedTypes"]}
                for c in results[name]["classes"] if c["component"]]

    listed = [r["name"] for r in manifest["repositories"] if "dropped" not in r]
    pins = {r["name"].lower(): r for r in manifest["repositories"] + manifest["namedOnly"] if "dropped" not in r}
    named = [pins[n.lower()] for n in NAMED if n.lower() in pins]
    rule = [c for name in listed for c in components(name)]
    eligible_named = [r["name"] for r in named if (r["licence"] or "").lower() in LICENCES]
    named_components = [c for name in eligible_named for c in components(name)]
    reaching = [c for c in rule if c["changes"] >= MIN_CHANGES]
    guessed = [c for c in rule + named_components if c["guessedTypes"]]
    totals: dict[str, int] = {}
    for name in listed:
        for key, value in results[name]["counts"].items():
            totals[key] = totals.get(key, 0) + value
    return {
        "date": manifest["date"],
        "listed": len(manifest["repositories"]),
        "dropped": [r["name"] for r in manifest["repositories"] if "dropped" in r],
        "examined": len(listed),
        "totals": totals,
        "namedCounts": {r["name"]: {"licence": r["licence"], **results[r["name"]]["counts"]} for r in named},
        "components": [{**c, "firstFailure": None if c["changes"] >= MIN_CHANGES
                        else f"{c['changes']} behaviour changes, fewer than {MIN_CHANGES}"} for c in rule],
        "namedComponents": named_components,
        "needCompileTest": reaching,
        "guessesToCheck": guessed,
        "outcome": "compile test needed" if reaching else "no public component found",
    }


def cmd_decide(args):
    manifest = json.loads(args.manifest.read_text())
    results = {}
    for repo in manifest["repositories"] + manifest["namedOnly"]:
        if "dropped" in repo:
            continue
        path = args.results / (repo["name"].replace("/", "__") + ".json")
        found = current(path, repo)
        if found is None:
            raise SystemExit(f"no current result for {repo['name']}; run select first")
        results[repo["name"]] = found
    selection = decide(manifest, results)
    args.selection.write_text(json.dumps(selection, indent=1) + "\n")
    print(json.dumps({k: selection[k] for k in ("examined", "totals", "needCompileTest", "guessesToCheck", "outcome")}, indent=1))


# --- self-test -------------------------------------------------------------------------------

def cmd_self_test(args):
    yes = ["src/Discount.cs", "src/Quota.cs", "src/ShippingFeeCalculator.cs", "a/RateLimiter.cs", "a/rate_limit.cs",
           "a/TAXRules.cs", "Shop.Binding/Tax.cs", "café/Tax.cs", "a[1]/Tax.cs", "a/Tax2.cs", "Latest1/Tax.cs"]
    no = ["src/Syntax.cs", "src/Feed.cs", "src/Taxé.cs", "src/Tax+Code.cs", "a/Tax[1].cs", "src/Tax.CS", "src/Tax.Designer.cs",
          "src/Shop.Tests/Tax.cs", "UnitTests/Tax.cs", "TestUtilities/Tax.cs", "docs/Tax.cs", "a/Tax.g.cs", "a/Rate.cs"]
    assert not [p for p in yes if not is_candidate(p)] and not [p for p in no if is_candidate(p)]
    row = lambda n, s: {"fullName": n, "stargazersCount": s}
    merged = merge([[row("a/B", 5), row(SELF, 9)], [row("A/b", 5), row("c/d", 5)]])
    assert [r["fullName"] for r in merged] == ["A/b", "c/d"], merged
    many = merge([[row(f"o/r{i:03}", 1000 - i) for i in range(201)] + [row(SELF, 5000)]])
    assert len(many) == 199 and many[-1]["fullName"] == "o/r198"

    with tempfile.TemporaryDirectory() as scratch:
        root = Path(scratch)
        origin = root / "origin"
        env = {**os.environ, "GIT_CONFIG_GLOBAL": os.devnull, "GIT_AUTHOR_NAME": "t", "GIT_AUTHOR_EMAIL": "t@t",
               "GIT_COMMITTER_NAME": "t", "GIT_COMMITTER_EMAIL": "t@t"}
        g = lambda *a: run(["git", "-C", origin, *a], env=env).decode().strip()

        def commit(files: dict[str, str | bytes], message="c", remove=()):
            for name, text in files.items():
                target = origin / name
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(text if isinstance(text, bytes) else text.encode())
            for name in remove:
                (origin / name).unlink()
            g("add", "-A")
            g("commit", "-q", "-m", message)

        origin.mkdir()
        g("init", "-q", "-b", "release#1")
        g("config", "uploadpack.allowFilter", "true")
        g("config", "uploadpack.allowAnySHA1InWant", "true")

        def tax(body, name="Tax", extra=""):
            return (f"using Money = System.Int32;\nnamespace Shop;\npublic class {name}\n{{\n"
                    f"    public Money Rate(Tier tier, int amount) {{ {body} }}\n    private int Floor() => 0;\n    int F(int a) => 0; int F(ref int a) => 1; int S(string s) => 1;\n{extra}}}\n")

        commit({"src/Tier.cs": "// enum Fake\nnamespace Shop;\npublic enum\n  Tier { A, B }\npublic enum Small\n : byte { X }\n",
                "café/Tax.cs": tax("return amount;")})
        for i in range(3):                                      # 3 behaviour changes
            commit({"café/Tax.cs": tax(f"return amount + {i};")})
        # trivia, and the same types spelled differently
        commit({"café/Tax.cs": tax("return amount +  2; /* note */").replace("Tier tier", "Shop.Tier tier").replace("Money Rate", "int Rate")})       # trivia: no change
        commit({"Billing/Tax.cs": tax("return amount + 2;")}, remove=["café/Tax.cs"])   # rename
        g("checkout", "-q", "-b", "side")
        commit({"Billing/Tax.cs": tax("return amount + 7;")})
        commit({"Billing/Tax.cs": tax("return amount + 8;")})
        g("checkout", "-q", "release#1")
        commit({"other.txt": "x"})
        g("merge", "-q", "--no-ff", "side", "-m", "merge")                # one change, not two
        commit({"Billing/Tax.cs": tax("return amount + 8;").replace("=> 0", "=> 1")
                .replace("S(string s) => 1", "S(System.String s) => 2")})   # private method counts
        commit({
            "src/Fee.cs": "namespace Shop; public class Fee { public decimal Of(int a) => a; }\n"
                          "public class FeeText { public decimal Of(string a) => 1; }\n"
                          "public class FeeSmall { public int Of(Small s) => 1; int G(int a) => a; }\n"
                          "public partial class FeePart { public double Of() => 1; }\n",
            "src/Quota.cs": "namespace Shop; public class Quota { public string Name() => \"\"; }\n",
            "src/Discount.cs": ("\ufeff" + "namespace Shop; public class Discount { public bool Any(int a) => a > 0; }").encode("utf-16-le"),
        })
        (origin / "src/Shipping.cs").symlink_to("Tier.cs")
        commit({})
        repo = {"name": "t/shop", "url": f"file://{origin}", "branch": "release#1", "commit": g("rev-parse", "HEAD"), "licence": "MIT"}
        result = examine(repo, root / "cache")
        by = {c["id"]: c for c in result["classes"]}
        assert result["candidateFiles"] == ["Billing/Tax.cs", "src/Discount.cs", "src/Fee.cs", "src/Quota.cs"], result["candidateFiles"]
        found = by["Shop|Tax"]
        assert found["component"] and len(found["changes"]) == 5, found
        assert found["perMethod"] == {"int Rate(Shop.Tier tier, int amount)": 4, "int Floor()": 1, "int F(ref int a)": 0, "int F(int a)": 1, "int S(string s)": 1}, found
        assert by["Shop|Discount"]["component"] and by["Shop|Discount"]["perMethod"] == {"bool Any(int a)": 0}
        assert by["Shop|Fee"]["exclusion"] == "decimal" and by["Shop|FeeText"]["exclusion"] is None
        assert by["Shop|FeePart"]["exclusion"] is None
        assert not by["Shop|FeeSmall"]["component"] and by["Shop|FeeSmall"]["relaxed"]
        assert result["counts"]["classes"] == 7, result["counts"]

        manifest = {"date": "d", "repositories": [{"rank": 1, **repo}, {"rank": 2, "name": "x/y", "dropped": "not public"}], "namedOnly": []}
        assert decide(manifest, {"t/shop": result})["outcome"] == "no public component found"
        found["changes"] = [{}] * 20
        assert decide(manifest, {"t/shop": result})["needCompileTest"][0]["id"] == "Shop|Tax"

        # Candidate files with no class to track still give a result, not an error.
        g("rm", "-q", "-r", "Billing", "src/Discount.cs", "src/Fee.cs")
        g("commit", "-q", "-m", "c")
        bare = examine({**repo, "name": "t/none", "commit": g("rev-parse", "HEAD")}, root / "cache")
        assert bare["counts"]["classes"] == 1 and bare["counts"]["relaxed"] == 0, bare

        old = root / "old.json"
        old.write_text(json.dumps({"commit": repo["commit"]}))
        assert current(old, repo) is None
        old.write_text(json.dumps(result))
        assert current(old, repo) == result

        try:                                                    # an unreadable blob must fail loudly
            tool("pin", {"gitDir": str(origin / ".git"), "index": str(root / "i"), "candidates": [],
                         "files": [{"path": "gone.cs", "oid": "1" * 40}]})
            raise AssertionError("a missing blob was accepted")
        except RuntimeError:
            pass
    print("self-test: OK")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("command", choices=["repos", "select", "decide", "self-test"])
    parser.add_argument("--manifest", type=Path, default=HERE / "manifest.json")
    parser.add_argument("--results", type=Path, default=HERE / "results")
    parser.add_argument("--selection", type=Path, default=HERE / "selection.json")
    parser.add_argument("--cache", type=Path, default=HERE / ".cache")
    parser.add_argument("--jobs", type=int, default=4)
    parser.add_argument("--only")
    args = parser.parse_args()
    {"repos": cmd_repos, "select": cmd_select, "decide": cmd_decide, "self-test": cmd_self_test}[args.command](args)


if __name__ == "__main__":
    sys.exit(main())
