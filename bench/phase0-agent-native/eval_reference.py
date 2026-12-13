"""Count reviewed reference sites, once per pair and language, not once per run."""
import hashlib
import json
from pathlib import Path
import re

from eval_habit import reference_forms


HERE = Path(__file__).resolve().parent
STRUCTURAL = ("null", "missing case", "resource leak")


def sources(directory, suffix, *, archived=False):
    files = sorted(directory.rglob("*" + suffix))
    if archived:
        files.extend(sorted(directory.rglob("*" + suffix + ".txt")))
    if not files:
        raise ValueError(f"{directory}: no {suffix} reference sources")
    contents = {}
    for path in files:
        name = path.relative_to(directory).as_posix().removesuffix(".txt")
        if name in contents:
            raise ValueError(f"{directory}: duplicate archived reference source: {name}")
        contents[name] = path.read_bytes()
    return contents


def digest(contents):
    hashes = {p: hashlib.sha256(data).hexdigest() for p, data in contents.items()}
    return hashlib.sha256(json.dumps(hashes, sort_keys=True, separators=(",", ":")).encode()).hexdigest()


def pair_uses_mirror(pair):
    """A pair whose Calor arm keeps its 0.30 sources in the pair (activeSyntaxSource "pair",
    the #1789 converted-module pairs) has no active-syntax mirror."""
    config = HERE / "pairs" / pair / "pair.json"
    if not config.is_file():
        return True
    calor = json.loads(config.read_text(encoding="utf-8")).get("arms", {}).get("calor", {})
    return calor.get("activeSyntaxSource") != "pair"


def inventory(epoch, rubric, read_json, structural=False):
    """Local reference sets are hash-checked. Archived references take precedence.

    ``structural`` selects forms by eval_habit's lexical/statement model
    (attributionContract registrations) instead of the rubric's line regex.
    """
    local = epoch / "reference-audit.json"
    audited = read_json(local if local.is_file() else HERE / "eval-reference-audit.json")
    mirror = HERE.parents[1] / "tests/TestData/ActiveSyntax/bench/phase0-agent-native/pairs"
    reference = {}
    for pair, entry in audited["pairs"].items():
        if not re.fullmatch(r"[\w.-]+", pair) or pair in (".", ".."):
            raise ValueError(f"invalid audited pair {pair!r}")
        data = {}
        for language, suffix in (("calor", ".calr"), ("csharp", ".cs")):
            if local.is_file():
                directory = epoch / "references" / pair / language
                content = sources(directory, suffix, archived=True)
            else:
                root = mirror if language == "calor" and pair_uses_mirror(pair) else HERE / "pairs"
                content = sources(root / pair / "reference" / language, suffix)
            sig = digest(content)
            if sig != entry["digest"][language]:
                raise ValueError(f"{pair}/{language}: reference differs from reviewed bytes")
            lines = {name: blob.decode("utf-8-sig").splitlines() for name, blob in content.items()}
            counts = {cls: 0 for cls in audited["reviewedClasses"]}
            locs = entry.get("sites", {}).get(language, {})
            for cls, sites in locs.items():
                if cls not in counts or len(sites) != len(set(sites)):
                    raise ValueError(f"{pair}/{language}: unreviewed class or duplicate sites: {cls}")
                for site in sites:
                    name, num = site.rsplit(":", 1)
                    if name not in lines or not 1 <= int(num) <= len(lines[name]):
                        raise ValueError(f"{pair}/{language}: invalid reference site: {site}")
                counts[cls] = len(sites)
            if language != "calor":
                forms = []
            elif structural:
                forms = reference_forms({name: blob.decode("utf-8-sig") for name, blob in content.items()}, list(rubric))
            else:
                forms = [form for form, rule in rubric.items() if any(
                    re.search(rule["referencePattern"], line) for src in lines.values() for line in src)]
            data[language] = {
                "digest": sig, "opportunities": counts, "forms": forms,
                "fileHashes": {p: hashlib.sha256(b).hexdigest() for p, b in content.items()},
            }
        reference[pair] = data
    return reference
