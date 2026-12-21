#!/usr/bin/env python3
"""Replay regression artifacts and archived migrations with their original compilers."""

from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import shutil
import subprocess
import sys
import tarfile
import tempfile
import xml.etree.ElementTree as ET

from ppe1_historical_replay import ROOT, git, run_dotnet


REPLAYS = {
    "bound-types": (
        "a728e0e2a985d5dd11a092f2d463f24e30f4c66c",
        "a728e0e2a985d5dd11a092f2d463f24e30f4c66c",
        "tests/TestData/BoundTypes/displaystring-corpus-golden.json",
        "Calor.Compiler.Tests.BoundTypeArchitectureTests."
        "BoundExpressionType_DisplayString_ByteIdenticalToTypeName_AcrossCalorSourceCorpus",
    ),
    "binder": (
        "7daf2bc99ec98937d489cf2b8bb69388fcb930d5",
        "7daf2bc99ec98937d489cf2b8bb69388fcb930d5",
        "bench/phase0-agent-native/binder-source-coverage.json",
        "Calor.Compiler.Tests.BinderIncompleteRatchetTests.ConversionLeg_IncompleteCount_MatchesBaseline",
    ),
    "signature": (
        "7daf2bc99ec98937d489cf2b8bb69388fcb930d5",
        "7daf2bc99ec98937d489cf2b8bb69388fcb930d5",
        "bench/phase0-agent-native/calor0270-corpus-ledger.json",
        "Calor.Compiler.Tests.Calor0270CorpusVolumeTests.Calor0270Volume_OverConvertedCorpus_MatchesLedger",
    ),
    "formatter": (
        "ab53adc3737bab92ff8637cb32235629c64ece9d",
        "ab53adc3737bab92ff8637cb32235629c64ece9d",
        "tests/TestData/Formatting/formatter-corpus-baseline.json",
        "Calor.Compiler.Tests.LosslessFormattingTests.CheckedInCalorCorpus_MatchesBaselineAndExercisesSafeTransformations",
    ),
    "demand": (
        "76270627daf26d4de30c1a98e078b2e2bd53fc8e",
        "01158abf6686378fd75f03e4778406be87ebe437",
        "bench/phase0-agent-native/higher-order-demand-ledger.json",
        "Calor.Compiler.Tests.HigherOrderDemandLedgerTests.DA_CalorNative_MatchesLedgerExactly",
    ),
    "key": (
        "76270627daf26d4de30c1a98e078b2e2bd53fc8e",
        "01158abf6686378fd75f03e4778406be87ebe437",
        "bench/phase0-agent-native/effect-resolver-key-ledger.json",
        "Calor.Compiler.Tests.EffectResolverKeyLedgerTests.KeyOrigins_OverCommittedCalorCorpus_MatchLedgerExactly",
    ),
    "corpus": (
        "4e87980e16225ca0a32e032aa746358e6bcecaa7",
        "c9105a72656030a3cbd00bdee4533d6a64956c24",
        "bench/phase0-agent-native/calor0425-corpus-ledger.json",
        "Calor.Compiler.Tests.Calor0425CorpusLedgerTests.Calor0425CorpusLedgerMatchesRecomputation",
    ),
}
# #1749: the archived suite's build plus one corpus-wide test took over 600 s on a loaded
# hosted runner (run 44935998950: the formatter test alone ran 6 m 59 s). Every caller waits
# 20 minutes for the whole replay, so restore and test together stay inside that.
RESTORE_SECONDS = 180
TEST_SECONDS = 900
REGENERATION_FLAGS = (
    "CALOR_REGENERATE_DISPLAYSTRING_GOLDEN",
    "CALOR_UPDATE_BINDER_BASELINE",
    "CALOR_REGENERATE_HIGHER_ORDER_DEMAND_LEDGER",
    "CALOR_REGENERATE_EFFECT_RESOLVER_KEY_LEDGER",
    "CALOR_REGENERATE_CALOR0425_LEDGER",
    "CALOR_REGENERATE_CALOR0270_LEDGER",
    "CALOR_REGENERATE_PPE1_LEDGER",
)
TRANSLATOR_PRODUCER = "452afeb29e7bfbd5aff892336de722e79ca3c157"
TRANSLATOR_V4_PRODUCER = "417e68c3b36aba8b8e285c2d4a0ec02f333db1fb"
TRANSLATOR_V17_PRODUCER = "c9014d4257dd772a56dbf1b4df7ba14f7be9eb9d"
TRANSLATOR_V18_PRODUCER = "d22abd577d99b92a32e67f33a0cae706783070d3"
TRANSLATOR_V19_PRODUCER = "9074af4ed0ef2bc736b3d7587fe0f34d417ccf43"
TRANSLATOR_V20_PRODUCER = "3789415a0a6a17572e8b8a9682f1daf71cb24b04"
TRANSLATOR_V21_PRODUCER = "cecbdbcc4f0228e7057ea7ac1cb97df6d9e08041"
TRANSLATOR_V22_PRODUCER = "d0c0521df0634865ba7178a1f957a28f2eede3d3"
TRANSLATOR_V23_PRODUCER = "bb54712fcbf9002557aa8a89d6eeb0923e3a7d10"
TRANSLATOR_V24_PRODUCER = "d49636691d35cda4cdbe14690058ae33d9a7eb33"
TRANSLATOR_V25_PRODUCER = "3e038a329f8ea363494e065934bd2dce1a9ff698"
TRANSLATOR_V26_PRODUCER = "2426a2c754c069107871859d2f9b0e9712cd1d9f"
TRANSLATOR_TEST = "Calor.Verification.Tests.ContractTranslatorSemanticsVersionGuardTests.TranslatorOutputMatchesCommittedBaseline"
TRANSLATOR_GUARD = "tests/Calor.Verification.Tests/ContractTranslatorSemanticsVersionGuardTests.cs"
DETERMINISM_CASES = "tests/TestData/DeterminismProtocol/cases.json"
ARCHIVED_CLOSER_COMPILER = "d82f3ae95175ecd09581c6922701706be72b0ca9"
ARCHIVED_CLOSER_CLASSES = ("CallCloserEliderTests", "CloserHealMigratorTests")


def verify_archived_closer_results(path: Path, expected: set[str]) -> None:
    document = ET.parse(path)
    results = document.findall(".//{*}UnitTestResult")
    if len(expected) != 23 or len(results) != len(expected) \
            or {row.get("testName") for row in results} != expected \
            or any(row.get("outcome") != "Passed" for row in results):
        raise ValueError("archived closer replay requires all 23 original named tests to pass; no skips/empty runs")
    summary = document.find("./{*}ResultSummary")
    counters = document.find("./{*}ResultSummary/{*}Counters")
    if summary is None or summary.get("outcome") != "Completed" or counters is None \
            or any(counters.get(key) != "23" for key in ("total", "executed", "passed")) \
            or any(counters.get(key) != "0" for key in ("failed", "error", "timeout", "notExecuted")) \
            or any(value != "0" for key, value in counters.attrib.items()
                   if key not in ("total", "executed", "passed")):
        raise ValueError("archived closer replay requires exact 23 pass / 0 skips / 0 failures counters")


def replay_archived_closers() -> None:
    if any(key.upper().startswith(("CALOR_UPDATE_", "CALOR_REGENERATE_")) and value
           for key, value in os.environ.items()):
        raise ValueError("archived closer replay forbids regeneration flags")
    require_commit(ARCHIVED_CLOSER_COMPILER)
    verifier = ROOT / "scripts/verify-z3-assets.py"
    subprocess.run([sys.executable, str(verifier)], check=True, timeout=60)
    with tempfile.TemporaryDirectory(prefix="calor-archived-closers-") as temporary:
        scratch = Path(temporary)
        archive = scratch / "source.tar"
        git("archive", "--format=tar", f"--output={archive}", ARCHIVED_CLOSER_COMPILER)
        source = scratch / "source"
        extract_archive(archive, source)
        expected = set()
        original_tests = {}
        for name in ARCHIVED_CLOSER_CLASSES:
            relative = f"tests/Calor.Compiler.Tests/Migration/{name}.cs"
            original = git("show", f"{ARCHIVED_CLOSER_COMPILER}:{relative}")
            if (source / relative).read_bytes() != original:
                raise ValueError(f"{relative}: archived tests differ from their original compiler")
            original_tests[relative] = original
            expected.update(f"Calor.Compiler.Tests.{name}.{method}"
                            for method in re.findall(r"public void (T_\w+)\(\)", original.decode("utf-8")))
        for manifest in (
            ".github/z3-binaries-4.15.7.sha256",
            "src/Calor.Compiler/scripts/z3-upstream-4.15.7.sha256",
        ):
            if (ROOT / manifest).read_bytes() != (source / manifest).read_bytes():
                raise ValueError(f"{manifest}: assets differ from the archived closer compiler")
        for relative in runpy.run_path(str(verifier))["ASSET_PATHS"].values():
            destination = source / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / relative, destination)
        subprocess.run(
            [sys.executable, str(source / "scripts/verify-z3-assets.py")], check=True, timeout=60,
        )
        environment = os.environ.copy()
        environment["LC_ALL"] = "C"
        environment["CALOR_HOME"] = str(scratch / "empty-calor-home")
        Path(environment["CALOR_HOME"]).mkdir()
        project = "tests/Calor.Compiler.Tests/Calor.Compiler.Tests.csproj"
        print(f"archived closer replay: compiler {ARCHIVED_CLOSER_COMPILER}", flush=True)
        run_dotnet(["restore", project, "--locked-mode"], source, environment, timeout=RESTORE_SECONDS)
        run_dotnet(
            ["test", project, "--no-restore", "--filter",
             "|".join(f"FullyQualifiedName~Calor.Compiler.Tests.{name}" for name in ARCHIVED_CLOSER_CLASSES),
             "--logger", "trx;LogFileName=historical.trx", "--results-directory", str(scratch / "results")],
            source, environment, timeout=TEST_SECONDS,
        )
        verify_archived_closer_results(scratch / "results/historical.trx", expected)
        for relative, original in original_tests.items():
            if (source / relative).read_bytes() != original:
                raise ValueError(f"{relative}: historical replay changed its original tests")


def verify_result(path: Path, test: str, *, strict: bool = False) -> None:
    document = ET.parse(path)
    results = document.findall(
        ".//{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}UnitTestResult"
    )
    if len(results) != 1 or results[0].get("testName") != test or results[0].get("outcome") != "Passed":
        raise ValueError(f"historical replay requires exactly one executed passing {test}; no skips/empty runs")
    if strict:
        summary = document.find("./{*}ResultSummary")
        counters = document.find("./{*}ResultSummary/{*}Counters")
        if summary is None or summary.get("outcome") != "Completed" or counters is None \
                or any(counters.get(key) != "1" for key in ("total", "executed", "passed")) \
                or any(counters.get(key) != "0" for key in ("failed", "error", "timeout", "notExecuted")) \
                or any(value != "0" for key, value in counters.attrib.items()
                       if key not in ("total", "executed", "passed")):
            raise ValueError("historical replay requires exact 1 pass / 0 skips / 0 failures counters")


def require_commit(commit: str) -> None:
    try:
        actual = git("rev-parse", "--verify", f"{commit}^{{commit}}").decode().strip()
    except subprocess.CalledProcessError as error:
        raise ValueError(f"historical commit {commit} unavailable; fetch full history before replay") from error
    if actual != commit:
        raise ValueError(f"historical commit identity mismatch: {commit}")


def extract_archive(archive: Path, destination: Path) -> None:
    destination.mkdir(parents=True, exist_ok=True)
    with tarfile.open(archive) as tree:
        tree.extractall(destination, filter="data")

def index_original_tree(producer: str, source: Path) -> None:
    # The original formatter test uses git ls-files. Its isolated index contains
    # exactly the producer's paths, never build outputs or today's active copies.
    subprocess.run(["git", "init", "--quiet", str(source)], check=True, timeout=60)
    subprocess.run(
        ["git", "-C", str(source), "update-index", "-z", "--index-info"],
        input=git("ls-tree", "-r", "-z", producer), check=True, timeout=60,
    )
    expected = git("ls-tree", "-r", "--name-only", "-z", producer)
    actual = subprocess.check_output(["git", "-C", str(source), "ls-files", "-z"], timeout=60)
    if actual != expected:
        raise ValueError("isolated tracked-file index differs from original producer tree")


def archive_submodules(producer: str, source: Path, scratch: Path) -> None:
    entries = git("ls-tree", producer, "bench/corpus/").decode().splitlines()
    subjects = [entry.split() for entry in entries if entry.startswith("160000 commit ")]
    if {entry[3] for entry in subjects} != {
        "bench/corpus/MediatR", "bench/corpus/serilog", "bench/corpus/FluentValidation",
    }:
        raise ValueError("recorded corpus must contain exactly the three registered submodule pins")
    for _, _, commit, relative in subjects:
        module = ROOT / relative
        try:
            top = subprocess.check_output(
                ["git", "-C", str(module), "rev-parse", "--show-toplevel"], timeout=60
            ).decode().strip()
            if Path(top).resolve() != module.resolve():
                raise ValueError(f"{relative}: submodule is not initialized; initialize it before replay")
            subprocess.run(
                ["git", "-C", str(module), "cat-file", "-e", f"{commit}^{{commit}}"],
                check=True, timeout=60,
            )
        except subprocess.CalledProcessError as error:
            raise ValueError(
                f"{relative}: original submodule commit {commit} unavailable; initialize its object store before replay"
            ) from error
        archive = scratch / f"{module.name}.tar"
        subprocess.run(
            ["git", "-C", str(module), "archive", "--format=tar", f"--output={archive}", commit],
            check=True, timeout=60,
        )
        extract_archive(archive, source / relative)


def replay_translator(record: Path, *, v2_record: Path | None = None, v4_record: Path | None = None,
                      v17_record: Path | None = None, v18_record: Path | None = None,
                      v19_record: Path | None = None, v20_record: Path | None = None,
                      v21_record: Path | None = None, v22_record: Path | None = None,
                      v23_record: Path | None = None, v24_record: Path | None = None,
                      v25_record: Path | None = None) -> None:
    """Replay an unmodified producer with all its measured prerequisites."""
    from determinism_runner import check_isolation, invocation_env

    if any(key.upper().startswith(("CALOR_UPDATE_", "CALOR_REGENERATE_")) and value
           for key, value in os.environ.items()):
        raise ValueError("translator historical replay forbids regeneration flags")
    producer = TRANSLATOR_V4_PRODUCER if v2_record else TRANSLATOR_PRODUCER
    cases_path = DETERMINISM_CASES if v2_record else "docs/plans/evidence/g2-1421/cases.json"
    name = "translator-fixture-v3" if v2_record else "translator-fixture"
    if v4_record:
        if not v2_record:
            raise ValueError("v17 replay requires both v2 and v4 records")
        producer, name = TRANSLATOR_V17_PRODUCER, "translator-fixture-v17"
    if v17_record:
        if not v4_record:
            raise ValueError("v18 replay requires v2, v4 and v17 records")
        producer, name = TRANSLATOR_V18_PRODUCER, "translator-fixture-v18"
    if v18_record:
        if not v17_record:
            raise ValueError("v19 replay requires v2, v4, v17 and v18 records")
        producer, name = TRANSLATOR_V19_PRODUCER, "translator-fixture-v19"
    if v19_record:
        if not v18_record:
            raise ValueError("v20 replay requires v2, v4, v17, v18 and v19 records")
        producer, name = TRANSLATOR_V20_PRODUCER, "translator-fixture-v20"
    if v20_record:
        if not v19_record:
            raise ValueError("v21 replay requires v2, v4, v17, v18, v19 and v20 records")
        producer, name = TRANSLATOR_V21_PRODUCER, "translator-fixture-v21"
    if v21_record:
        if not v20_record:
            raise ValueError("v22 replay requires v2, v4, v17, v18, v19, v20 and v21 records")
        producer, name = TRANSLATOR_V22_PRODUCER, "translator-fixture-v22"
    if v22_record:
        if not v21_record:
            raise ValueError("v23 replay requires v2, v4, v17, v18, v19, v20, v21 and v22 records")
        producer, name = TRANSLATOR_V23_PRODUCER, "translator-fixture-v23"
    if v23_record:
        if not v22_record:
            raise ValueError("v24 replay requires v2, v4, v17, v18, v19, v20, v21, v22 and v23 records")
        producer, name = TRANSLATOR_V24_PRODUCER, "translator-fixture-v24"
    if v24_record:
        if not v23_record:
            raise ValueError("v25 replay requires v2, v4, v17, v18, v19, v20, v21, v22, v23 and v24 records")
        producer, name = TRANSLATOR_V25_PRODUCER, "translator-fixture-v25"
    if v25_record:
        if not v24_record:
            raise ValueError("v26 replay requires v2, v4, v17, v18, v19, v20, v21, v22, v23, v24 and v25 records")
        producer, name = TRANSLATOR_V26_PRODUCER, "translator-fixture-v26"
    require_commit(producer)
    original_cases = json.loads(git("show", f"{producer}:{cases_path}"))
    artifact = next(a for a in original_cases["artifacts"] if a["name"] == name)
    registry = (ROOT / DETERMINISM_CASES).read_bytes()
    if artifact not in json.loads(registry)["artifacts"]:
        raise ValueError("original translator registration changed")
    original_guard = git("show", f"{producer}:{TRANSLATOR_GUARD}")
    if any(part.encode() not in original_guard for part in artifact["expected"].split("|")):
        raise ValueError("original translator guard does not match the registered expectation")
    record = record.resolve()
    if record.exists():
        raise ValueError("translator replay record directory must be fresh")
    verifier = ROOT / "scripts/verify-z3-assets.py"
    subprocess.run([sys.executable, str(verifier)], check=True, timeout=60)
    with tempfile.TemporaryDirectory(prefix="calor-translator-history-") as temporary:
        scratch = Path(temporary)
        archive = scratch / "source.tar"
        git("archive", "--format=tar", f"--output={archive}", producer)
        source = scratch / "source"
        extract_archive(archive, source)
        inputs = {path: hashlib.sha256(path.read_bytes()).digest()
                  for path in source.rglob("*") if path.is_file()}
        for manifest in (
            ".github/z3-binaries-4.15.7.sha256",
            "src/Calor.Compiler/scripts/z3-upstream-4.15.7.sha256",
        ):
            if (ROOT / manifest).read_bytes() != (source / manifest).read_bytes():
                raise ValueError(f"{manifest}: assets differ from original translator producer")
        for relative in runpy.run_path(str(verifier))["ASSET_PATHS"].values():
            destination = source / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / relative, destination)
        subprocess.run(
            [sys.executable, str(source / "scripts/verify-z3-assets.py")], check=True, timeout=60,
        )
        invocation = scratch / "invocation"
        invocation.mkdir()
        environment = invocation_env(
            os.environ, invocation, os.environ.get("CALOR_Z3_EXPECTED_RID", ""),
            os.environ.get("NUGET_PACKAGES", str(scratch / "packages")),
        )
        environment["CALOR_DETERMINISM_RECORD_DIR"] = str(record)
        check_isolation(environment, invocation)
        Path(environment["HOME"]).mkdir()
        Path(environment["TEMP"]).mkdir(parents=True)
        environment["LC_ALL"] = "C"
        environment["CALOR_HOME"] = str(scratch / "empty-calor-home")
        Path(environment["CALOR_HOME"]).mkdir()
        project = "tests/Calor.Verification.Tests/Calor.Verification.Tests.csproj"
        if v2_record:
            prerequisite = record / "historical-translator/generated/translator-fixture"
            prerequisite.parent.mkdir(parents=True)
            shutil.copyfile(v2_record / "generated/translator-fixture", prerequisite)
        if v4_record:
            prerequisite = record / "historical-translator/v4/generated/translator-fixture-v3"
            prerequisite.parent.mkdir(parents=True)
            shutil.copyfile(v4_record / "generated/translator-fixture-v3", prerequisite)
        if v17_record:
            prerequisite = record / "historical-translator/v17/generated/translator-fixture-v17"
            prerequisite.parent.mkdir(parents=True)
            shutil.copyfile(v17_record / "generated/translator-fixture-v17", prerequisite)
        if v18_record:
            prerequisite = record / "historical-translator/v18/generated/translator-fixture-v18"
            prerequisite.parent.mkdir(parents=True)
            shutil.copyfile(v18_record / "generated/translator-fixture-v18", prerequisite)
        if v19_record:
            prerequisite = record / "historical-translator/v19/generated/translator-fixture-v19"
            prerequisite.parent.mkdir(parents=True)
            shutil.copyfile(v19_record / "generated/translator-fixture-v19", prerequisite)
        if v20_record:
            prerequisite = record / "historical-translator/v20/generated/translator-fixture-v20"
            prerequisite.parent.mkdir(parents=True)
            shutil.copyfile(v20_record / "generated/translator-fixture-v20", prerequisite)
        if v21_record:
            prerequisite = record / "historical-translator/v21/generated/translator-fixture-v21"
            prerequisite.parent.mkdir(parents=True)
            shutil.copyfile(v21_record / "generated/translator-fixture-v21", prerequisite)
        if v22_record:
            prerequisite = record / "historical-translator/v22/generated/translator-fixture-v22"
            prerequisite.parent.mkdir(parents=True)
            shutil.copyfile(v22_record / "generated/translator-fixture-v22", prerequisite)
        if v23_record:
            prerequisite = record / "historical-translator/v23/generated/translator-fixture-v23"
            prerequisite.parent.mkdir(parents=True)
            shutil.copyfile(v23_record / "generated/translator-fixture-v23", prerequisite)
        if v24_record:
            prerequisite = record / "historical-translator/v24/generated/translator-fixture-v24"
            prerequisite.parent.mkdir(parents=True)
            shutil.copyfile(v24_record / "generated/translator-fixture-v24", prerequisite)
        if v25_record:
            prerequisite = record / "historical-translator/v25/generated/translator-fixture-v25"
            prerequisite.parent.mkdir(parents=True)
            shutil.copyfile(v25_record / "generated/translator-fixture-v25", prerequisite)
        print(f"translator historical exact replay: producer {producer}", flush=True)
        run_dotnet(["restore", project, "--locked-mode"], source, environment, timeout=RESTORE_SECONDS)
        run_dotnet(
            ["test", project, "-c", "Release", "--no-restore",
             "--filter", f"FullyQualifiedName={TRANSLATOR_TEST}",
             "--logger", "trx;LogFileName=historical.trx",
             "--results-directory", str(record)],
            source, environment, timeout=TEST_SECONDS,
        )
        result = record / "historical.trx"
        verify_result(result, TRANSLATOR_TEST, strict=True)
        generated = record / "generated" / name
        actual = generated.read_bytes()
        if actual != artifact["expected"].encode("utf-8"):
            raise ValueError("original translator computation differs from its registered bytes")
        for path, digest in inputs.items():
            if hashlib.sha256(path.read_bytes()).digest() != digest:
                raise ValueError(f"{path.relative_to(source)}: replay changed an immutable producer input")
        subprocess.run(
            [sys.executable, str(source / "scripts/verify-z3-assets.py")], check=True, timeout=60,
        )
        if (ROOT / DETERMINISM_CASES).read_bytes() != registry:
            raise ValueError("translator registration changed during replay")


def replay(name: str) -> None:
    for flag in REGENERATION_FLAGS:
        if os.environ.get(flag):
            raise ValueError(f"historical replay forbids {flag}")
    producer, landing, ledger_path, test = REPLAYS[name]
    require_commit(producer)
    require_commit(landing)
    final_ledger = git("show", f"{landing}:{ledger_path}")
    if (ROOT / ledger_path).read_bytes() != final_ledger:
        raise ValueError(f"{ledger_path}: immutable final ledger differs from original landing {landing}")
    if name not in ("formatter", "binder", "signature", "bound-types"):
        recorded = json.loads(final_ledger)
        identity_field = "MeasuredCommit" if name == "corpus" else "measuredCommit"
        if recorded[identity_field] != producer:
            raise ValueError("recorded producer differs from the original compiler selected for replay")
    artifacts = {ledger_path: final_ledger}
    if name == "binder":
        for relative, role in (
            ("bench/phase0-agent-native/binder-incomplete-baseline.json", "conversion baseline"),
            ("bench/phase0-agent-native/binder-source-carrier-evidence.json", "source-carrier evidence"),
        ):
            original = git("show", f"{landing}:{relative}")
            if (ROOT / relative).read_bytes() != original:
                raise ValueError(f"{relative}: immutable {role} differs from original landing {landing}")
            artifacts[relative] = original
    verifier = ROOT / "scripts/verify-z3-assets.py"
    subprocess.run([sys.executable, str(verifier)], check=True, timeout=60)
    with tempfile.TemporaryDirectory(prefix=f"calor-{name}-history-") as temporary:
        scratch = Path(temporary)
        archive = scratch / "source.tar"
        git("archive", "--format=tar", f"--output={archive}", producer)
        source = scratch / "source"
        extract_archive(archive, source)
        if name == "formatter":
            index_original_tree(producer, source)
        rewritten_subjects: set[str] = set()
        if name != "bound-types":
            archive_submodules(producer, source, scratch)
        else:
            artifacts.update(bound_type_inputs(source))
            rewritten_subjects = set(bound_type_rewrites())
        for manifest in (
            ".github/z3-binaries-4.15.7.sha256",
            "src/Calor.Compiler/scripts/z3-upstream-4.15.7.sha256",
        ):
            if (ROOT / manifest).read_bytes() != (source / manifest).read_bytes():
                raise ValueError(f"{manifest}: native asset manifest differs from recorded producer {producer}")
        for relative in runpy.run_path(str(verifier))["ASSET_PATHS"].values():
            destination = source / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / relative, destination)
        subprocess.run(
            [sys.executable, str(source / "scripts/verify-z3-assets.py")], check=True, timeout=60,
        )
        for relative, expected in artifacts.items():
            if name in ("binder", "signature", "bound-types") and (source / relative).read_bytes() != expected:
                raise ValueError(f"{relative}: original producer artifact differs from final landing")
            if name not in ("signature", "bound-types"):
                (source / relative).write_bytes(expected)
        environment = os.environ.copy()
        environment["LC_ALL"] = "C"
        environment["CALOR_HOME"] = str(scratch / "empty-calor-home")
        Path(environment["CALOR_HOME"]).mkdir()
        project = "tests/Calor.Compiler.Tests/Calor.Compiler.Tests.csproj"
        print(f"{name} historical exact replay: compiler {producer}; ledger landing {landing}", flush=True)
        run_dotnet(["restore", project, "--locked-mode"], source, environment, timeout=RESTORE_SECONDS)
        run_dotnet(
            [
                "test", project, "--no-restore", "--filter", f"FullyQualifiedName={test}",
                "--logger", "trx;LogFileName=historical.trx",
                "--results-directory", str(scratch / "results"),
            ],
            source, environment, timeout=TEST_SECONDS,
        )
        verify_result(scratch / "results/historical.trx", test, strict=name in ("signature", "bound-types"))
        for relative, expected in artifacts.items():
            current_may_differ = name == "bound-types" and (
                relative.startswith("tests/TestData/ActiveSyntax/")
                or relative == "tests/Calor.Compiler.Tests/Binding/BoundTypes/BoundTypeArchitectureTests.cs"
                or relative in rewritten_subjects)
            if (source / relative).read_bytes() != expected or (
                not current_may_differ and (ROOT / relative).read_bytes() != expected):
                raise ValueError(f"{relative}: historical replay changed its immutable input")


BOUND_TYPE_REWRITES = "tests/TestData/BoundTypes/frozen-subject-rewrites.json"


def bound_type_rewrites() -> dict[str, dict[str, str]]:
    """The committed registry of frozen bound-type subjects rewritten in place.

    Each entry names the subject path, the commit that rewrote it away from its frozen
    bytes, and the SHA-256 of its current bytes. The replay itself always runs the
    producer's frozen bytes; the registry only permits the current public file to differ.
    """
    path = ROOT / BOUND_TYPE_REWRITES
    if not path.exists():
        return {}
    document = json.loads(path.read_text(encoding="utf-8"))
    entries = document.get("rewrites")
    if not isinstance(entries, list):
        raise ValueError(f"{BOUND_TYPE_REWRITES}: rewrites must be a list")
    registry: dict[str, dict[str, str]] = {}
    for entry in entries:
        if not isinstance(entry, dict) or set(entry) != {"path", "rewriteCommit", "sha256"}:
            raise ValueError(f"{BOUND_TYPE_REWRITES}: each rewrite has exactly path, rewriteCommit and sha256")
        if not re.fullmatch(r"[0-9a-f]{40}", entry["rewriteCommit"]) \
                or not re.fullmatch(r"[0-9a-f]{64}", entry["sha256"]):
            raise ValueError(f"{BOUND_TYPE_REWRITES}: {entry['path']}: full commit and SHA-256 required")
        if entry["path"] in registry:
            raise ValueError(f"{BOUND_TYPE_REWRITES}: duplicate rewrite for {entry['path']}")
        registry[entry["path"]] = entry
    return registry


def require_registered_rewrite(relative: str, original: bytes, entry: dict[str, str] | None) -> None:
    if entry is None:
        raise ValueError(f"{relative}: frozen bound-type source changed")
    current = (ROOT / relative).read_bytes()
    if hashlib.sha256(current).hexdigest() != entry["sha256"]:
        raise ValueError(f"{relative}: frozen bound-type source changed after its registered rewrite")
    commit = entry["rewriteCommit"]
    require_commit(commit)
    if git("show", f"{commit}^:{relative}") != original:
        raise ValueError(f"{relative}: registered rewrite {commit} does not start from the frozen source")
    if git("show", f"{commit}:{relative}") == original:
        raise ValueError(f"{relative}: registered rewrite {commit} does not change the frozen source")


def bound_type_inputs(source: Path) -> dict[str, bytes]:
    originals = sorted(str(path.relative_to(source)) for folder in ("samples", "benchmarks")
                       for path in (source / folder).rglob("*.calr"))
    current = sorted(str(path.relative_to(ROOT)) for folder in ("samples", "benchmarks")
                     for path in (ROOT / folder).rglob("*.calr"))
    if len(originals) != 18 or originals != current:
        raise ValueError("bound-type replay requires exactly the original 18 subjects")
    rewrites = bound_type_rewrites()
    unknown = sorted(set(rewrites) - set(originals))
    if unknown:
        raise ValueError(f"{BOUND_TYPE_REWRITES}: not a frozen bound-type subject: {', '.join(unknown)}")
    inputs = {}
    for relative in originals:
        original = (source / relative).read_bytes()
        if (ROOT / relative).read_bytes() != original:
            require_registered_rewrite(relative, original, rewrites.get(relative))
        elif relative in rewrites:
            raise ValueError(f"{relative}: registered rewrite but the source still equals its frozen bytes")
        inputs[relative] = original
        mirror = "tests/TestData/ActiveSyntax/" + relative
        if (source / mirror).exists():
            inputs[mirror] = (source / mirror).read_bytes()
    for relative in (
        "tests/TestData/ActiveSyntax/inputs.json",
        "tests/Calor.Compiler.Tests/Binding/BoundTypes/BoundTypeArchitectureTests.cs",
    ):
        inputs[relative] = (source / relative).read_bytes()
    return inputs


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("ledger", choices=[*REPLAYS, "translator", "archived-closers"])
    parser.add_argument("--record-dir", type=Path)
    args = parser.parse_args()
    try:
        if args.ledger == "translator":
            if args.record_dir is None:
                raise ValueError("translator replay requires --record-dir")
            replay_translator(args.record_dir)
            replay_translator(args.record_dir / "v4", v2_record=args.record_dir)
            replay_translator(args.record_dir / "v17", v2_record=args.record_dir, v4_record=args.record_dir / "v4")
            replay_translator(args.record_dir / "v18", v2_record=args.record_dir, v4_record=args.record_dir / "v4",
                              v17_record=args.record_dir / "v17")
            replay_translator(args.record_dir / "v19", v2_record=args.record_dir, v4_record=args.record_dir / "v4",
                              v17_record=args.record_dir / "v17", v18_record=args.record_dir / "v18")
            replay_translator(args.record_dir / "v20", v2_record=args.record_dir, v4_record=args.record_dir / "v4",
                              v17_record=args.record_dir / "v17", v18_record=args.record_dir / "v18",
                              v19_record=args.record_dir / "v19")
            replay_translator(args.record_dir / "v21", v2_record=args.record_dir, v4_record=args.record_dir / "v4",
                              v17_record=args.record_dir / "v17", v18_record=args.record_dir / "v18",
                              v19_record=args.record_dir / "v19", v20_record=args.record_dir / "v20")
            replay_translator(args.record_dir / "v22", v2_record=args.record_dir, v4_record=args.record_dir / "v4",
                              v17_record=args.record_dir / "v17", v18_record=args.record_dir / "v18",
                              v19_record=args.record_dir / "v19", v20_record=args.record_dir / "v20",
                              v21_record=args.record_dir / "v21")
            replay_translator(args.record_dir / "v23", v2_record=args.record_dir, v4_record=args.record_dir / "v4",
                              v17_record=args.record_dir / "v17", v18_record=args.record_dir / "v18",
                              v19_record=args.record_dir / "v19", v20_record=args.record_dir / "v20",
                              v21_record=args.record_dir / "v21", v22_record=args.record_dir / "v22")
            replay_translator(args.record_dir / "v24", v2_record=args.record_dir, v4_record=args.record_dir / "v4",
                              v17_record=args.record_dir / "v17", v18_record=args.record_dir / "v18",
                              v19_record=args.record_dir / "v19", v20_record=args.record_dir / "v20",
                              v21_record=args.record_dir / "v21", v22_record=args.record_dir / "v22",
                              v23_record=args.record_dir / "v23")
            replay_translator(args.record_dir / "v25", v2_record=args.record_dir, v4_record=args.record_dir / "v4",
                              v17_record=args.record_dir / "v17", v18_record=args.record_dir / "v18",
                              v19_record=args.record_dir / "v19", v20_record=args.record_dir / "v20",
                              v21_record=args.record_dir / "v21", v22_record=args.record_dir / "v22",
                              v23_record=args.record_dir / "v23", v24_record=args.record_dir / "v24")
            replay_translator(args.record_dir / "v26", v2_record=args.record_dir, v4_record=args.record_dir / "v4",
                              v17_record=args.record_dir / "v17", v18_record=args.record_dir / "v18",
                              v19_record=args.record_dir / "v19", v20_record=args.record_dir / "v20",
                              v21_record=args.record_dir / "v21", v22_record=args.record_dir / "v22",
                              v23_record=args.record_dir / "v23", v24_record=args.record_dir / "v24",
                              v25_record=args.record_dir / "v25")
        elif args.ledger == "archived-closers":
            if args.record_dir is not None:
                raise ValueError("--record-dir is only valid for translator replay")
            replay_archived_closers()
        else:
            if args.record_dir is not None:
                raise ValueError("--record-dir is only valid for translator replay")
            replay(args.ledger)
    except (OSError, ValueError, subprocess.SubprocessError, ET.ParseError, tarfile.TarError) as error:
        print(f"ERROR: registered ledger historical replay failed: {error}", file=sys.stderr)
        raise SystemExit(1)
