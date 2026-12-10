"""Attribute item-9 old-habit forms to newly edited Calor source sites.

``eval_trace.trace_metrics`` co-occurs a matching error code with raw edit
text. That rule cannot satisfy the item-9 ``attributionContract``; this module
implements it instead:

1. Before/after source comes from content-addressed snapshots the observer
   archives per source tree hash (``source-snapshots/<hash>.json`` plus
   ``sources/<sha256>``). Accepted Write/Edit/MultiEdit operations between two
   checks must replay exactly from the before snapshot to the after snapshot.
   Only the changed character ranges of that diff can host a new site, so
   unchanged text in a whole-file Write is never evidence.
2. A lexical mask blanks comments, strings (including multi-line strings and
   interpolation holes), char literals, ``pp`` conditions and raw frames. A
   statement, callable and scope model then separates valid native constructs
   from candidate sites in both edited source and reference eligibility. A
   header arrow is a postcondition clause on its own line or inline after a
   callable's signature; both are modeled. A postcondition is native only when
   its root operator is one the verifier types as bool and no further clause
   or statement keyword follows it on the line. Any other top-level arrow on a
   declaration line (indexer, delegate, property) is unmodeled.
3. An event is true only when a form-specific error (code and message from the
   archived compiler envelope) has its span inside a newly edited candidate
   site. A matching code elsewhere is not evidence. Two forms need more, as
   registered. A var event also needs the native ``var Type:name`` repair of
   its file to compile: the reporter recompiles it with the pinned compiler
   the observer recorded (``PinnedCompiler``). A header arrow is a candidate
   only with evidence that it replaced a body: the same callable had exactly
   one prior declaration, and that declaration had a body.
4. Ambiguous sites, unsupported syntax, unavailable edit context, untrusted
   telemetry and unmappable diagnostics are ``not available``, never false.
   A missing form diagnostic is evidence only where the compiler reached the
   form's check: ``Program.Compile`` stops after each failing phase, so a
   lexer error hides the parser's Calor0100 and any error other than effect
   enforcement hides ContractVerifier's postcondition Calor0202. A lexer error
   in a newly edited file leaves every form unknown unless another site is
   true. A newly edited candidate without its diagnostic is unknown, and so
   is an ambiguous or unmodeled newly edited site whose check another error
   may have masked; a Calor02xx error proves its file parsed, and a verifier
   message proves its file's contracts were checked. False needs a replayed
   changed range and a compile that reached every such newly edited site.

Outcomes are implementation controls. Readings stay inactive until the
registration's review gate (``gate``) passes.

Limitations (each named with the direction it can bias a count):

- Moved or reindented text counts as newly edited, because the diff is by
  line. Such text can host a true event, so this can overcount.
- Only Write/Edit/MultiEdit calls replay. Bash, MCP or formatter edits to a
  ``.calr`` file fail replay and leave every form of that check unknown.
  Parallel tool calls are replayed in transcript order.
- Archives without source snapshots (gateway or assembled sources, older
  telemetry), extra check commands that break transcript/journal alignment,
  and a re-observed tree hash whose first archived envelope no longer projects
  to the journal row are unknown. Snapshots hold ``.calr`` files only, while
  the tree hash also covers ``.cs`` files. A form code that appears only in
  build diagnostics, which carry no source span, is unknown.
- Brace blocks, ``/* */`` comments, raw frames and unterminated literals are
  unsupported regions: unknown when newly edited and possibly masked.
- Compound assignment, ``++``/``--`` and member or index targets are ambiguous
  ``set`` sites, never true. They are unknown under masking or with a relevant
  error in span, and false once the compiler checked them cleanly.
- ``type:name`` sites are ``func``/``ctor``/``op`` parameters, the registered
  "native callable signature". A C#-style lambda parameter (``(int y) =>``) is
  outside that scope: it settles false even with Calor0100 in its statement,
  so a reviewer who counts lambdas as the habit would see an undercount.
  Record, indexer and delegate signatures are unmodeled: unknown when newly
  edited and possibly masked or carrying that error, never true.
- var is never true without a ``PinnedCompiler`` whose dll sha256 equals the
  check's recorded ``compilerSha256`` and whose recorded ``compilerOptions``
  are one of ``REPAIR_OPTIONS``. Older manifests without these fields, another
  compiler, a failed compile, or any error in the repair compile leave var
  unknown, so this can undercount. That includes an error in another archived
  file: CompilationDriver then skips cross-module effect enforcement and
  generated-C# validation for the repaired file. Only the dll bytes are
  hashed; the dotnet host and the assemblies beside the dll are trusted. Each
  repair compile uses an empty CALOR_HOME. The repair checks the Calor compile
  of the archived ``.calr`` files only, not the later C# build.
- The repair rewrites a C# local declared alone on its line (``T y = e`` or
  ``T y;``) and its writes ``y = e``, ``y op= e``, ``y++`` and ``y--``. Any
  other write shape, a declaration line holding several statements, or a
  write the scope model cannot follow (``ref``/``out`` arguments) leaves var
  unknown.
- C# statements the site model does not cover are unknown when newly edited
  and possibly masked or carrying an error, never false. This covers a second
  statement after a top-level ``;`` (which the line's native head hides), an
  identifier-headed statement that is not a label, invocation or object
  creation (``int y;``), a ``var``/``let`` in C# type order (``var int y = x``,
  ``let int y``), an assignment (including ``op=`` and ``<<=``/``>>=``) or
  ``++``/``--`` embedded after a keyword, ``foreach``/``if`` header or ``set``
  head, an assignment inside parentheses (``while ((y = y - 1) > 0)``,
  ``F(y = 3)``), an assignment or ``;`` inside a one-line C# block brace
  (``if (x > 0) { y = 1; }``, ``do { y -= 1; } while (y > 0);``,
  ``xs.ForEach(v => { total += v; })``), a declaration in an ``out``, ``ref``
  or ``in`` argument (``int.TryParse(s, out int n)``, ``out var n``), a C#
  ``using`` declaration (``using var r = ...``), and a C# ``for (...)``
  header (see ``_unmodeled_mutation``). Such a statement can host a real var
  or set habit, so leaving it unknown can undercount. An ``=`` inside a brace
  opened by ``new`` or ``with`` (object and anonymous-object initializers,
  ``with`` expressions) or inside brackets (attribute arguments), callable
  default values, native ``out n``/``out _`` arguments and type patterns
  (``o is int n``) stay native.
- A header arrow without evidence of a replaced body is ambiguous: unknown
  when it carries the postcondition error or is possibly masked. This covers
  interface members, abstract/extern/partial declarations, newly written
  files, overloads that share a head and name, and callables that had no body
  before. A real habit in a new file or an overload is therefore unknown, an
  undercount.
- A callable header with a definitely boolean ``=>`` line and a body is
  treated as a native postcondition. Where the parser rejects such an arrow
  with Calor0100 (a constructor, or an indexer or property accessor), the
  form is false rather than unknown: a boolean contract followed by a body is
  not the C# expression-body habit this form counts.
"""
import bisect
import difflib
import hashlib
import io
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

from eval_trace import NA, _observer, aligned_checks, timeline


SNAPSHOT_SCHEMA = "source-snapshot/1"
TELEMETRY_SCHEMA = "loop-telemetry/4"
# /4 adds diagnostic locations to /3 (#1815); both carry the enriched fields.
TELEMETRY_SCHEMAS = ("loop-telemetry/3", "loop-telemetry/4")
CONTRACT_REQUIREMENTS = (
    "Reconstruct before/after source and the actual changed range for accepted Write/Edit/MultiEdit operations; "
    "matching unchanged text in a whole-file Write is not enough.",
    "Use lexical and callable/scope context to exclude comments, strings and valid native constructs in both "
    "reference eligibility and edited source.",
    "Associate the relevant diagnostic message and source span with the newly edited wrong-form site; a matching "
    "code elsewhere in the iteration is not causal evidence.",
    "Retain true/false/unclassified events; ambiguous intent, unsupported syntax, unavailable edit context or "
    "unattributable diagnostics are unknown, never zero.",
    "Count at most once per form per valid B run, only on pairs whose registered reference actually uses that form; "
    "retain the original eligible-run denominator.",
    "Verify these controls and attribution regressions against the final pinned compiler and reporter, then obtain "
    "independent review before activation.",
)
FORMS = ("var", "header =>", "set", "type:name", "each")
FORM_CODES = {"var": ("Calor0100",), "header =>": ("Calor0202",), "set": ("Calor0100",),
              "type:name": ("Calor0100",), "each": ("Calor0100",)}
# Calor0202 is the generic type-mismatch code; only the postcondition message
# can concern a header arrow. Calor0410 (effects) is never a habit code.
RELEVANT = {"header =>": re.compile(r"Postcondition must be a boolean expression")}
_PARSE = re.compile(r"Expected statement but found|native expression statement must be")
EVIDENCE = {"var": _PARSE, "set": _PARSE, "type:name": re.compile(r"Expected a type:name parameter"),
            "header =>": RELEVANT["header =>"], "each": re.compile(r"")}
# Program.Compile compiles each file separately and returns after the lexer,
# the parser and every later phase that reports an error. A lexer error
# (Lexer.cs reports Calor00xx, Calor0112 and Calor0114) therefore means the
# parser never ran. The lexer and parser never report Calor02xx, so a binder or
# type-checker error proves the file parsed without errors. Only
# effect-enforcement errors still reach ContractVerifier, whose "... must be a
# boolean expression, got" messages prove it checked every contract in the
# file. Cross-module effect enforcement reports effect codes only.
LEXER_CODE = re.compile(r"Calor00\d\d|Calor011[24]")
PARSED_CODE = re.compile(r"Calor02\d\d")
EFFECT_ENFORCEMENT = frozenset({"Calor0406", "Calor0410", "Calor0411", "Calor0418", "Calor0419", "Calor0420",
                                "Calor0421", "Calor0422", "Calor0423", "Calor0424", "Calor0425"})
VERIFIER_RAN = re.compile(r"(?:Precondition|Postcondition) must be a boolean expression, got ")
# Declarations whose inline signatures the parser checks for type:name but
# whose parameters this classifier does not model.
UNMODELED_SIGNATURES = frozenset({"record", "this", "delegate"})

KEYWORDS = frozenset("""
    module semver class record interface func let var return set if else for from to step each in do while
    break continue goto yield match case using extends implements where new this base try catch finally throw
    when await with enum event delegate ctor property op pp field out get init requires invariant assume
    proof unsafe fixed lock raw true false
""".split())
HEADER_HEADS = frozenset({"where", "in", "out", "!", "requires", "=>", "assume"})
# A top-level keyword that cannot continue an expression ends a postcondition:
# the parser's header loop reads `where`, `in`, `out`, `requires` and `assume`
# after it as further clauses. Only a quantifier's own `in` or `where` (`forall
# int:i where i < n : ...`) may follow inside the expression.
EXPRESSION_KEYWORDS = frozenset({"true", "false", "new", "this", "base", "await", "with", "match", "when", "throw",
                                 "field"})
CLAUSE_WORD = re.compile(r"(?<![\w.@])(?:" + "|".join(sorted(KEYWORDS - EXPRESSION_KEYWORDS)) + r")(?!\w)")
QUANTIFIER = re.compile(r"(?<![\w.@])(?:forall|exists)(?!\w)")
HEAD = re.compile(r"=>|!|[A-Za-z_]\w*|\S")
TYPE = r"[A-Za-z_][\w.]*(?:<[^<>]*(?:<[^<>]*>[^<>]*)*>)?(?:\?|\*|\[[,\s]*\])*"
# `@` marks a verbatim identifier (`let int:@base = x`).
IDENT = r"@?[A-Za-z_]\w*"
TARGET = r"[A-Za-z_][\w.]*(?:\[[^\]]*\])?"
OP = r"(?:[-+*/%&|^]|<<|>>|\?\?)"
BINDING = re.compile(r"^(var|let)\s+(?:([^=]+?):)?(" + IDENT + r")\s*(?:=|;|$)")
EACH = re.compile(r"^each\s+(?:[^=]*?:)?\s*(" + IDENT + r")\s+in\b")
FOR = re.compile(r"^for\s+(" + IDENT + r")\s+from\b")
# A C# local declaration with an initializer, a terminating `;` or nothing
# (`int y = x`, `int y;`, `int y`).
LOCAL = re.compile(r"^(" + TYPE + r")\s+(" + IDENT + r")\s*(=(?![=>])|;|$)")
ASSIGN = re.compile(r"^(" + TARGET + r")\s*(" + OP + r")?=(?![=>])")
POSTFIX = re.compile(r"^(" + TARGET + r")\s*(?:\+\+|--)")
PREFIX = re.compile(r"^(?:\+\+|--)\s*(" + TARGET + r")")
SET = re.compile(r"^set\s+(" + IDENT + r")\b")
CSHARP_PARAM = re.compile(r"^(?:(?:ref|out|in|params|this)\s+)?(" + TYPE + r")\s+(" + IDENT + r")(?:\s*=.*)?$", re.S)
VAR_TYPE = re.compile(r"(?<![\w.])var\s*:")
FOREACH = re.compile(r"(?<![\w.])foreach\b")
BOOLISH = re.compile(r"==|!=|<=|>=|<|>|&&|\|\||\btrue\b|\bfalse\b|!")
# Root-operator classes of a postcondition, by the parser's C#-like precedence
# (|| < && < | < ^ < & < ==/!= < relational/is/as). ContractVerifier types
# only comparisons, && and || as bool; bitwise roots and patterns get no type.
LOGICAL_OPERATOR = re.compile(r"&&|\|\|")
BITWISE_OPERATOR = re.compile(r"(?<![&|])[&|](?![&|])|\^")
EQUALITY_OPERATOR = re.compile(r"==|!=")
RELATIONAL_OPERATOR = re.compile(r"<=|>=|(?<=\s)[<>](?=\s)")
PATTERN_OPERATOR = re.compile(r"(?<![\w.])(?:is|as)(?!\w)")
ASSIGNMENT_SHAPED = re.compile(r"(?<![=!<>])=(?![=>])")
SHIFT_ASSIGNMENT = re.compile(r"(?:<<|>>)=(?![=>])")
# Calor has no update operators: the lexer reads `--` as a removed operator and
# `++` as two operand-less pluses, so outside strings and comments either one
# is a C# increment or decrement.
UPDATE_OPERATOR = re.compile(r"\+\+|--")
# A `{` after `new [Type][(...)]`, `new[]` or `with` opens a native initializer.
INITIALIZER_HEAD = re.compile(r"(?<![\w.@])(?:new(?:\s+" + TYPE + r"|\s*\[[,\s]*\])?|with)\s*$")
# Call arguments take an expression after `out`, `ref` or `in`, so a C#
# declaration there (`out int n`, `out var n`, `ref int n`) is never native;
# native code declares the local first and passes `out n`.
DECLARATION_ARGUMENT = re.compile(r"(?<![\w.@])(?:out|ref|in)\s+" + TYPE + r"\s+" + IDENT + r"\s*[,)]")
# Native `using` binds `name = r` or `T:name = r`; `using var r = ...` and
# `using Stream r = ...` are C# using declarations.
USING_DECLARATION = re.compile(r"^using\s+" + TYPE + r"\s+" + IDENT + r"\s*(?:=|;|$)")
# Native statements whose first top-level `=` is their own initializer.
INITIALIZED_HEADS = frozenset({"let", "var", "using", "fixed"})
# Parser.ParseStatement accepts an identifier-, `@`-, `this`-, `base`- or
# paren-headed statement only as a same-line label or as an expression
# statement whose expression is an invocation or object creation. INVOCATION
# is that call shape after bracket contents are blanked; SPACED_NAMES rejects
# a declaration-like `Type name(...)`.
EXPRESSION_HEADS = frozenset({"this", "base", "new"})
INVOCATION = re.compile(r"[@\w.?!<>,\s\[\]()]*[\w>\])!?]\s*\(\s*\)")
SPACED_NAMES = re.compile(r"[\w>\]?]\s+[@\w]")
LABEL = re.compile(IDENT + r"\s*:")
# The observer's compile options (observer-diagnostics.py observe_calor),
# without its inputs and output format. A repair is verified only under one of
# these exact option lists.
REPAIR_OPTIONS = (
    ["--enforce-effects", "--contract-mode", "debug"],
    ["--enforce-effects", "--contract-mode", "debug", "--permissive-effects"],
    ["--enforce-effects", "--contract-mode", "debug", "--verify"],
    ["--enforce-effects", "--contract-mode", "debug", "--permissive-effects", "--verify"],
)
BODYLESS_MODIFIER = re.compile(r"(?<![\w.@])(?:abstract|extern|partial)(?!\w)")
HEX40 = re.compile(r"[0-9a-f]{40}")
HEX64 = re.compile(r"[0-9a-f]{64}")
REPLACE_LIMIT = 4000


# ---------------------------------------------------------------- lexical mask

def _line_head(text, i):
    k = i - 1
    while k >= 0 and text[k] in " \t":
        k -= 1
    return k < 0 or text[k] == "\n"


def _utf8_len(ch):
    code = ord(ch)
    return 1 if code < 0x80 else 2 if code < 0x800 else 3 if code < 0x10000 else 4


def _skip_quoted(text, j, quote):
    n = len(text)
    while j < n:
        if text[j] == "\\":
            j += 2
        elif text[j] == quote:
            return j + 1
        else:
            j += 1
    return None


def _hole(text, j):
    """Index after the ``}`` closing an interpolation hole that starts at j."""
    n, depth = len(text), 1
    while j < n:
        ch = text[j]
        if ch in "\"'":
            j = _skip_quoted(text, j + 1, ch)
            if j is None:
                return None
            continue
        if text.startswith("//", j):
            while j < n and text[j] not in "\r\n":
                j += 1
            continue
        if text.startswith("/*", j):
            end = text.find("*/", j + 2)
            if end < 0:
                return None
            j = end + 2
            continue
        if ch == "{":
            depth += 1
        elif ch == "}":
            depth -= 1
            if depth == 0:
                return j + 1
        j += 1
    return None


def _string(text, i):
    n = len(text)
    quotes = 3 if text.startswith('"""', i) else 1
    j = i + quotes
    if quotes == 3:
        if j < n and text[j] == "\r":
            j += 1
        if j < n and text[j] == "\n":
            j += 1
    while j < n:
        ch = text[j]
        if ch == "\\":
            j += 2
            continue
        if ch == "$" and j + 1 < n and text[j + 1] == "{":
            j = _hole(text, j + 2)
            if j is None:
                return None
            continue
        if ch == '"' and text.startswith('"' * quotes, j):
            j += quotes
            if text.startswith("u8", j) and not (j + 2 < n and (text[j + 2].isalnum() or text[j + 2] == "_")):
                j += 2
            return j
        j += 1
    return None


def _raw_end(text, i):
    """End of the raw frame whose ``raw`` keyword ends at i, or None."""
    n = len(text)
    j = i
    while j < n and text[j] in " \t":
        j += 1
    marker = j
    while j < n and not text[j].isspace():
        j += 1
    if j == marker:
        return None
    while j < n and text[j] in " \t":
        j += 1
    digits = j
    while j < n and text[j].isdigit():
        j += 1
    if j == digits:
        return None
    length = int(text[digits:j])
    while j < n and text[j] in " \t":
        j += 1
    if text.startswith("\r\n", j):
        j += 2
    elif j < n and text[j] in "\r\n":
        j += 1
    else:
        return None
    counted = 0
    while counted < length:
        if j >= n:
            return None
        counted += _utf8_len(text[j])
        j += 1
    if counted != length:
        return None
    if j < n and text[j] not in "\r\n" and not (j > 0 and text[j - 1] in "\r\n"):
        return None
    return j


def mask(text):
    """Blank comments, strings, char literals, pp conditions and raw frames.

    Returns ``(masked, unsupported, inside)``. ``masked`` has the same length as
    ``text`` and keeps every CR/LF. ``unsupported`` lists half-open intervals
    this scanner does not model. ``inside`` holds line-start offsets that lie
    within a blanked multi-line token, so they never start a statement.
    """
    n = len(text)
    if re.search(r"\r(?!\n)", text):
        return re.sub(r"[^\r\n]", " ", text), [(0, n)], set()
    out = list(text)
    unsupported, inside = [], set()

    def blank(a, b):
        for k in range(a, b):
            if out[k] == "\n":
                if k + 1 < b:
                    inside.add(k + 1)
            elif out[k] != "\r":
                out[k] = " "

    i = 0
    while i < n:
        ch = text[i]
        if text.startswith("//", i):
            j = i
            while j < n and text[j] not in "\r\n":
                j += 1
            blank(i, j)
            i = j
        elif text.startswith("/*", i):
            end = text.find("*/", i + 2)
            j = n if end < 0 else end + 2
            blank(i, j)
            unsupported.append((i, j))
            i = j
        elif ch == '"':
            j = _string(text, i)
            if j is None:
                blank(i, n)
                unsupported.append((i, n))
                i = n
            else:
                blank(i, j)
                i = j
        elif ch == "'":
            j = i + 1
            closed = None
            while j < n and text[j] not in "\r\n":
                if text[j] == "\\" and j + 1 < n and text[j + 1] not in "\r\n":
                    j += 2
                elif text[j] == "'":
                    closed = j + 1
                    break
                else:
                    j += 1
            if closed is None:
                blank(i, j)
                unsupported.append((i, j))
                i = j
            else:
                blank(i, closed)
                i = closed
        elif ch in "$@":
            i += 1
        elif ch.isalpha() or ch == "_":
            j = i
            while j < n:
                c = text[j]
                if c.isalnum() or c == "_":
                    j += 1
                elif c == "." and not text.startswith("..", j) and text[i:j] not in ("this", "base"):
                    j += 1
                else:
                    break
            word = text[i:j]
            if word == "pp" and _line_head(text, i):
                k = j
                while k < n and text[k] not in "\r\n":
                    k += 1
                blank(j, k)
                i = k
            elif word == "raw" and _line_head(text, i) and (j >= n or text[j] in " \t\r\n"):
                end = _raw_end(text, j)
                if end is None:
                    blank(j, n)
                    unsupported.append((i, n))
                    i = n
                else:
                    blank(j, end)
                    unsupported.append((i, end))
                    i = end
            else:
                i = j
        else:
            i += 1
    return "".join(out), unsupported, inside


# ------------------------------------------------------- statements and scope

def _statements(masked, inside):
    stmts, current, depth, pos = [], None, 0, 0
    for raw_line in masked.split("\n"):
        start = pos
        pos += len(raw_line) + 1
        line = raw_line[:-1] if raw_line.endswith("\r") else raw_line
        if depth == 0 and start not in inside and line.strip():
            body = line.lstrip(" \t")
            indent = line[:len(line) - len(body)]
            current = {"start": start + len(indent), "end": start + len(line.rstrip()), "indent": len(indent),
                       "lines": 1, "bad": "\t" in indent}
            stmts.append(current)
        elif current is not None:
            current["lines"] += 1
            if line.strip():
                current["end"] = start + len(line.rstrip())
        for ch in line:
            if ch in "([{":
                depth += 1
            elif ch in ")]}":
                depth -= 1
                if depth < 0:
                    depth = 0
                    if current is not None:
                        current["bad"] = True
    if depth and current is not None:
        current["bad"] = True
    for st in stmts:
        st["text"] = masked[st["start"]:st["end"]]
        if st["lines"] > 1 and "{" in st["text"]:
            st["bad"] = True
        st["head"] = HEAD.match(st["text"]).group()
    return stmts


def _signature(text, base):
    """Parameters of a callable statement: [(start, end, piece)] in file offsets."""
    depth, opened = 0, None
    for k, ch in enumerate(text):
        if ch == "(" and depth == 0:
            opened = k
            break
        if ch in "([":
            depth += 1
        elif ch in ")]":
            depth -= 1
    if opened is None:
        return []
    depth, closed = 0, None
    for k in range(opened, len(text)):
        if text[k] in "([":
            depth += 1
        elif text[k] in ")]":
            depth -= 1
            if depth == 0:
                closed = k
                break
    if closed is None:
        return []
    pieces, start, depth, angle, refined = [], opened + 1, 0, 0, False
    for k in range(opened + 1, closed + 1):
        ch = text[k]
        if k == closed or (ch == "," and depth == 0 and angle == 0):
            raw = text[start:k]
            piece = raw.strip()
            if piece:
                lead = len(raw) - len(raw.lstrip())
                pieces.append((base + start + lead, base + start + lead + len(piece), piece))
            start, angle, refined = k + 1, 0, False
        elif ch in "([{":
            depth += 1
        elif ch in ")]}":
            depth -= 1
        elif depth == 0 and not refined:
            if ch == "<":
                angle += 1
            elif ch == ">" and text[k - 1] not in "-=" and angle:
                angle -= 1
            elif ch == "|" and not angle:
                refined = True
    return pieces


def _native_colon(piece):
    depth = 0
    for k, ch in enumerate(piece):
        if ch in "([{<":
            depth += 1
        elif ch in ")]}" or (ch == ">" and k and piece[k - 1] not in "-="):
            depth = max(0, depth - 1)
        elif depth == 0 and ch in "|=":
            return None
        elif depth == 0 and ch == ":":
            return k
    return None


def _top_level_arrows(text, base):
    """File offsets of every '=>' outside brackets in masked statement text."""
    depth, found = 0, []
    for k, ch in enumerate(text):
        if ch in "([{":
            depth += 1
        elif ch in ")]}":
            depth = max(0, depth - 1)
        elif depth == 0 and text.startswith("=>", k):
            found.append(base + k)
    return found


def _flatten(text):
    """``text`` with the contents of every bracket pair blanked, keeping offsets."""
    depth, flat = 0, []
    for ch in text:
        if ch in "([{":
            flat.append(ch if depth == 0 else " ")
            depth += 1
        elif ch in ")]}":
            depth = max(0, depth - 1)
            flat.append(ch if depth == 0 else " ")
        else:
            flat.append(ch if depth == 0 else " ")
    return "".join(flat)


def _definitely_boolean(expression):
    """The expression's root operator is one ContractVerifier types as bool.

    A top-level ternary, coalescing or lambda is never definite, nor is text
    that continues into another clause or statement (`=> x + 1 requires x > 0`
    makes `x + 1` the postcondition). Otherwise the lowest-precedence top-level
    operator decides: && or || is bool; a single &, | or ^ binds looser than
    any comparison and is untyped; then equality, then relational unless a
    same-precedence is/as pattern may be the root.
    """
    flat = _flatten(expression)
    if re.search(r"\?(?![.\[])|=>", flat):
        return False
    for clause in CLAUSE_WORD.finditer(flat):
        if clause[0] not in ("in", "where") or not QUANTIFIER.search(flat, 0, clause.start()):
            return False
    if LOGICAL_OPERATOR.search(flat):
        return True
    if BITWISE_OPERATOR.search(flat):
        return False
    if EQUALITY_OPERATOR.search(flat):
        return True
    if RELATIONAL_OPERATOR.search(flat):
        return not PATTERN_OPERATOR.search(flat)
    return flat.strip() in ("true", "false")


def analyze(text):
    """Lexical, statement, callable and site model of one Calor file."""
    masked, unsupported, inside = mask(text)
    stmts = _statements(masked, inside)
    stack = []
    for index, st in enumerate(stmts):
        while stack and stmts[stack[-1]]["indent"] >= st["indent"]:
            stack.pop()
        st["parent"] = stack[-1] if stack else None
        stack.append(index)
        if st["bad"]:
            unsupported.append((st["start"], st["end"]))
    for index, st in enumerate(stmts):
        parent = stmts[st["parent"]]["head"] if st["parent"] is not None else None
        st["callable"] = st["head"] in ("func", "ctor", "op") or (st["head"] in ("get", "set", "init")
                                                                and parent in ("property", "this"))
    children = {}
    for index, st in enumerate(stmts):
        children.setdefault(st["parent"], []).append(index)
    header = set()
    for index, st in enumerate(stmts):
        if st["callable"]:
            for child in children.get(index, []):
                if stmts[child]["head"] not in HEADER_HEADS:
                    break
                header.add(child)
    for index, st in enumerate(stmts):
        st["owner"], st["role"] = None, None
        node = index
        while stmts[node]["parent"] is not None:
            parent = stmts[node]["parent"]
            if stmts[parent]["callable"]:
                st["owner"] = parent
                st["role"] = "header" if node in header else "body"
                break
            node = parent
        if st["callable"] and st["owner"] is None:
            st["role"] = None
    has_body = {st["owner"] for st in stmts if st["role"] == "body"}

    for index, st in enumerate(stmts):
        st["decls"], st["params"], st["native_arrows"], st["inline_arrow"] = [], [], set(), None
        text = st["text"]
        if st["bad"]:
            continue
        if st["role"] == "body":
            if match := BINDING.match(text):
                st["decls"].append((match[3], match[1]))
            elif match := EACH.match(text):
                st["decls"].append((match[1], "loop"))
            elif match := FOR.match(text):
                st["decls"].append((match[1], "loop"))
            elif st["head"] not in KEYWORDS and (match := LOCAL.match(text)):
                st["decls"].append((match[2], "local"))
        if st["head"] in ("func", "ctor", "op"):
            for start, end, piece in _signature(text, st["start"]):
                colon = _native_colon(piece)
                if colon is not None:
                    name = re.match(r"\s*(" + IDENT + ")", piece[colon + 1:])
                    st["params"].append((start, end, piece, name[1] if name else None, True))
                elif (match := CSHARP_PARAM.match(piece)) and re.match(IDENT, match[1])[0] not in KEYWORDS:
                    st["params"].append((start, end, piece, match[2], False))
                else:
                    st["params"].append((start, end, piece, None, None))

    def resolve(name, at):
        owner = stmts[at]["owner"]
        if owner is None:
            return None
        low = stmts[at]["indent"]
        for j in range(at - 1, owner, -1):
            st = stmts[j]
            if st["owner"] == owner and st["role"] == "body":
                for decl, kind in st["decls"]:
                    if decl == name and (st["indent"] < low if kind == "loop" else st["indent"] <= low):
                        return j, kind
            low = min(low, st["indent"])
        for *_, param, native in stmts[owner]["params"]:
            if param == name and native is not None:
                return owner, "param"
        return None

    def mutated(name):
        for k, st in enumerate(stmts):
            if st["bad"] or st["role"] != "body":
                continue
            for pattern in (SET, ASSIGN, POSTFIX, PREFIX):
                match = pattern.match(st["text"])
                if match and match[1] == name:
                    yield k

    sites = []

    def site(form, kind, start, end, stmt, **extra):
        sites.append({"form": form, "kind": kind, "start": start, "end": end, "stmt": stmt, **extra})

    for index, st in enumerate(stmts):
        if st["bad"]:
            continue
        text, head = st["text"], st["head"]
        if head in ("func", "ctor", "op"):
            for start, end, piece, _, native in st["params"]:
                if native is False:
                    site("type:name", "candidate", start, end, index)
                elif native is None:
                    site("type:name", "ambiguous", start, end, index)
                for match in VAR_TYPE.finditer(piece):
                    site("var", "vartype", start + match.start(), start + match.end(), index)
        if head in ("let", "var", "each"):
            for match in VAR_TYPE.finditer(text):
                site("var", "vartype", st["start"] + match.start(), st["start"] + match.end(), index)
        if head == "foreach" and st["role"] == "body" and re.match(r"foreach\s*\(", text):
            opened, depth, end = text.index("("), 0, len(text)
            for k in range(opened, len(text)):
                if text[k] in "([":
                    depth += 1
                elif text[k] in ")]":
                    depth -= 1
                    if depth == 0:
                        end = k + 1
                        break
            site("each", "candidate", st["start"], st["start"] + end, index)
        elif FOREACH.search(text):
            site("each", "ambiguous", st["start"], st["end"], index)
        if st["role"] == "body" and head not in KEYWORDS:
            if match := LOCAL.match(text):
                name = match[2]
                writes = [k for k in mutated(name) if k > index and resolve(name, k) == (index, "local")]
                site("var", "candidate" if writes else "ambiguous", st["start"], st["end"], index,
                     local=(match[1], name, match[3], st["start"] + match.end()), writes=writes)
            elif match := ASSIGN.match(text):
                simple = match[2] is None and re.fullmatch(IDENT, match[1])
                target = resolve(match[1], index) if simple else None
                kind = "candidate" if target and target[1] in ("var", "local") else "ambiguous"
                site("set", kind, st["start"], st["end"], index)
            elif POSTFIX.match(text) or PREFIX.match(text):
                site("set", "ambiguous", st["start"], st["end"], index)
        # A header arrow is a postcondition clause on its own line, or inline
        # after a callable's signature (`func F (int:x) → int => x + 1`), which
        # the parser also reads as a postcondition. Parameter defaults,
        # attributes and lambdas are bracketed, so only a top-level arrow counts.
        arrow, owner = None, None
        if st["role"] == "header" and head == "=>":
            arrow, owner = st["start"], st["owner"]
        elif st["callable"] and (inline := _top_level_arrows(text, st["start"])):
            arrow, owner = inline[0], index
            st["inline_arrow"] = arrow
        if arrow is not None:
            expression = masked[arrow + 2:st["end"]]
            if owner in has_body and _definitely_boolean(expression):
                st["native_arrows"].add(arrow)
                continue
            kind = "candidate" if not BOOLISH.search(expression) and owner not in has_body else "ambiguous"
            site("header =>", kind, arrow, st["end"], index, owner=owner)
    return {"masked": masked, "statements": stmts, "unsupported": unsupported, "sites": sites, "has_body": has_body}


def _assignments(text):
    """The number of assignment operators (`=`, `op=`, `<<=`, `>>=`) in ``text``."""
    return len(ASSIGNMENT_SHAPED.findall(text)) + len(SHIFT_ASSIGNMENT.findall(text))


def _initializer_brace(text, k):
    """The `{` at ``k`` opens an object, anonymous-object or collection initializer (`new C(a) { X = 1 }`,
    `new { X = 1 }`, `new() { X = 1 }`) or a with-expression (`p with { X = 2 }`)."""
    j = k
    while j and text[j - 1].isspace():
        j -= 1
    if j and text[j - 1] == ")":
        depth = 0
        while j:
            j -= 1
            if text[j] == ")":
                depth += 1
            elif text[j] == "(":
                depth -= 1
                if not depth:
                    break
        if depth:
            return False
    return bool(INITIALIZER_HEAD.search(text, 0, j))


def _nested_mutation(text, callable_):
    """``text`` hides a C# assignment or statement inside brackets.

    That is an assignment (`=`, `op=`, `<<=`, `>>=`) or a `;` in a C# block
    brace (`if (x > 0) { y = 1; }`, `try { y -= 1; }`, `v => { total += v;
    }`), or, outside a callable header, an assignment nested only in
    parentheses (`while ((line = r.ReadLine()) != null)`, `F(y += 1)`).

    Native `=` inside brackets belongs to an object or anonymous-object
    initializer or a with-expression, whose braces follow `new` or `with`, or
    to an attribute's named argument in square brackets; named call arguments
    use `:`. Native collection initializers and property patterns use `,`.
    """
    stack, block, parenthesised = [], [], []
    for k, ch in enumerate(text):
        if ch == "{":
            stack.append("{" if _initializer_brace(text, k) else "block")
        elif ch in "([":
            stack.append(ch)
        elif ch in ")]}" and stack:
            stack.pop()
        block.append("block" in stack)
        parenthesised.append(not callable_ and bool(stack) and set(stack) == {"("})
    if any(block[k] for k, ch in enumerate(text) if ch == ";"):
        return True
    return any(block[match.start()] or parenthesised[match.start()]
               for pattern in (ASSIGNMENT_SHAPED, SHIFT_ASSIGNMENT) for match in pattern.finditer(text))


def _unmodeled_mutation(model, index):
    """A statement that may hide a C# declaration or assignment no var/set site models.

    In a callable body:
    - a top-level `;` followed by more text (`var int:y = x; y = y + 1`, whose
      second statement the line's native head hides);
    - a `var` or `let` binding in C# type order (`var int y = x`, `let int y`),
      which declares no local this classifier resolves;
    - a C# increment or decrement other than a set site's own (`if (x > 0)
      y++;`, `set y++`, `F(y--)`);
    - an assignment nested only in parentheses (`while ((line = r.ReadLine())
      != null)`), outside a callable header;
    - an assignment (including `op=` and `<<=`/`>>=`) or a `;` inside a brace
      not opened by `new` or `with`: a one-line C# block (`if (x > 0) { y = 1;
      }`, `do { y -= 1; } while (y > 0);`, `v => { total += v; }`);
    - a declaration in an `out`, `ref` or `in` argument (`out int n`, `out var
      n`, `ref int n`); native `out n` and `out _` stay modeled;
    - a C# `using` declaration (`using var r = ...`); native `using r = ...`
      and `using T:r = ...` stay modeled;
    - a C# `for (...)` header;
    - a keyword statement with a stray top-level assignment, including `op=`
      and `<<=`/`>>=` (`set y = 5`, `if (c) y += 1;`, beyond a native
      initializer's own);
    - a var or set site's statement with a second assignment (`y = z = 0`);
    - any other identifier-, `this`-, `base`-, `new`- or paren-headed statement
      the parser cannot accept as a label, invocation or object creation (`int
      y;`, `int:y = 5`, `foreach (var v in xs) total += v;`).
    Elsewhere, a non-keyword statement no var or set site covers with an
    assignment `=`.
    """
    st = model["statements"][index]
    if st["bad"]:
        return False
    text, head = st["text"], st["head"]
    flat = _flatten(text)
    covered = {s["form"] for s in model["sites"] if s["stmt"] == index}
    if st["role"] != "body":
        return head not in KEYWORDS and not covered & {"var", "set"} and bool(ASSIGNMENT_SHAPED.search(text))
    if re.search(r";\s*\S", flat):
        return True
    if head in ("var", "let") and not BINDING.match(text):
        return True
    if head == "using" and USING_DECLARATION.match(text):
        return True
    anchored = "set" in covered and bool(POSTFIX.match(text) or PREFIX.match(text))
    if len(UPDATE_OPERATOR.findall(text)) > anchored:
        return True
    if _nested_mutation(text, st["callable"]) or DECLARATION_ARGUMENT.search(text):
        return True
    if head == "for":
        return not FOR.match(text)
    if head in KEYWORDS and head not in EXPRESSION_HEADS:
        return _assignments(flat) > (1 if head in INITIALIZED_HEADS else 0)
    if covered & {"var", "set"}:
        local = LOCAL.match(text)
        own = bool(local and local[3].startswith("=")) or bool(ASSIGN.match(text))
        return _assignments(flat) > own
    if head == "new":
        return bool(_assignments(flat))
    statement = flat.removesuffix(";").strip()
    if LABEL.fullmatch(statement):
        return False
    return not (INVOCATION.fullmatch(statement) and not SPACED_NAMES.search(statement))


def _native_repair(text, model, sites):
    """``(repaired text, None)`` with each C# local in ``sites`` and its writes made native, or ``(None, reason)``.

    ``int y = x`` becomes ``var int:y = x`` and ``int y;`` becomes ``var
    int:y``. A C# write to that local becomes ``set``: ``y = e`` is ``set y
    e``, ``y op= e`` is ``set y y op (e)`` and ``y++`` is ``set y y + 1``.
    Native ``set`` writes stay. Any other shape is not repaired.
    """
    stmts, masked, edits = model["statements"], model["masked"], {}
    for s in sites:
        type_name, name, terminator, end = s["local"]
        st = stmts[s["stmt"]]
        flat = _flatten(masked[st["start"]:st["end"]])
        if re.search(r";\s*\S", flat):
            return None, "the declaration line holds several statements"
        if terminator == "=":
            rest = text[end:st["end"]]
            rest = (rest[:-1] if flat.endswith(";") else rest).strip()
            if not rest:
                return None, "the declaration has no initializer expression"
            edits[s["stmt"]] = f"var {type_name}:{name} = {rest}"
        elif masked[end:st["end"]].strip(" \t;"):
            return None, "the declaration has trailing text"
        else:
            edits[s["stmt"]] = f"var {type_name}:{name}"
        for k in s["writes"]:
            w = stmts[k]
            original, shape = text[w["start"]:w["end"]], masked[w["start"]:w["end"]]
            flat = _flatten(shape)
            if re.search(r";\s*\S", flat):
                return None, "a write holds several statements"
            if SET.match(shape):
                continue
            if match := ASSIGN.match(shape):
                rhs = original[match.end():]
                rhs = (rhs[:-1] if flat.endswith(";") else rhs).strip()
                if not rhs:
                    return None, "an assignment has no value"
                edits[k] = f"set {name} {rhs}" if match[2] is None else f"set {name} {name} {match[2]} ({rhs})"
            elif match := POSTFIX.match(shape) or PREFIX.match(shape):
                if shape[match.end():].strip(" \t;"):
                    return None, "an increment has trailing text"
                edits[k] = f"set {name} {name} {'+' if '++' in match.group() else '-'} 1"
            else:
                return None, "a write has an unsupported shape"
    for k in sorted(edits, key=lambda k: stmts[k]["start"], reverse=True):
        text = text[:stmts[k]["start"]] + edits[k] + text[stmts[k]["end"]:]
    return text, None


def _declaration_key(model, index):
    """Head and leading name of a declaration and each enclosing one (``func F``, ``class C``...)."""
    key, node = [], index
    while node is not None:
        st = model["statements"][node]
        name = re.match(r"\s*([^\s(\[{=→]*)", _flatten(st["text"])[len(st["head"]):])[1]
        key.append((st["head"], name))
        node = st["parent"]
    return tuple(key)


def _bodyless_reason(model, owner):
    """Why a callable may legitimately end at its header, or None."""
    stmts = model["statements"]
    node = stmts[owner]["parent"]
    while node is not None:
        if stmts[node]["head"] == "interface":
            return "an interface member needs no body"
        node = stmts[node]["parent"]
    holders = [owner]
    if stmts[owner]["head"] in ("get", "set", "init") and stmts[owner]["parent"] is not None:
        holders.append(stmts[owner]["parent"])
    if any(BODYLESS_MODIFIER.search(_flatten(stmts[k]["text"])) for k in holders):
        return "an abstract, extern or partial declaration needs no body"
    return None


def reference_forms(text_by_file, forms):
    """Forms a reference solution uses natively, by structure rather than by regex."""
    found = set()
    for text in text_by_file.values():
        model = analyze(text.removeprefix("\ufeff"))
        for st in model["statements"]:
            if st["bad"]:
                continue
            if st["role"] == "body" and not st["callable"]:
                if st["head"] in ("var", "set", "each"):
                    found.add(st["head"])
            if st["role"] == "header" and st["head"] == "=>" or st["inline_arrow"] is not None:
                found.add("header =>")
            if any(native for *_, native in st["params"]):
                found.add("type:name")
    return [form for form in forms if form in found]


# ------------------------------------------------------------ change and spans

def changes(before, after):
    """Changed half-open intervals and deletion points, in ``after`` offsets."""
    if before is None:
        return [(0, len(after))], []
    a, b = before.splitlines(keepends=True), after.splitlines(keepends=True)
    a_off, b_off = [0], [0]
    for line in a:
        a_off.append(a_off[-1] + len(line))
    for line in b:
        b_off.append(b_off[-1] + len(line))
    intervals, points = [], []
    for tag, i1, i2, j1, j2 in difflib.SequenceMatcher(None, a, b, autojunk=False).get_opcodes():
        if tag == "equal":
            continue
        base = b_off[j1]
        old, new = before[a_off[i1]:a_off[i2]], after[base:b_off[j2]]
        if tag == "delete":
            points.append(base)
        elif tag == "insert" or len(old) + len(new) > REPLACE_LIMIT:
            intervals.append((base, base + len(new)))
        else:
            for t, _, _, y1, y2 in difflib.SequenceMatcher(None, old, new, autojunk=False).get_opcodes():
                if t == "delete":
                    points.append(base + y1)
                elif t != "equal":
                    intervals.append((base + y1, base + y2))
    return intervals, points


def _touched(span, edits):
    start, end = span
    intervals, points = edits
    return any(x < end and y > start for x, y in intervals) or any(start < p < end for p in points)


def _line_starts(text):
    return [0] + [k + 1 for k, ch in enumerate(text) if ch == "\n"]


def _offset(text, starts, line, column):
    if isinstance(line, bool) or isinstance(column, bool) or not isinstance(line, int) or not isinstance(column, int):
        return None
    if line < 1 or column < 1:
        return None
    if line > len(starts) + 1:
        return None
    if line == len(starts) + 1:
        return len(text)
    start = starts[line - 1]
    stop = starts[line] - 1 if line < len(starts) else len(text)
    content = text[start:stop].removesuffix("\r")
    units, k = column - 1, 0
    while k < len(content) and units > 0:
        units -= 2 if ord(content[k]) > 0xFFFF else 1
        k += 1
    return start + k


def _position(starts, offset):
    line = bisect.bisect_right(starts, offset)
    return line, offset - starts[line - 1] + 1


def _relevant(diagnostic, form):
    pattern = RELEVANT.get(form)
    return (diagnostic["severity"] == "error" and diagnostic["code"] in FORM_CODES[form]
            and (pattern is None or bool(pattern.search(diagnostic["message"]))))


# -------------------------------------------------------------- classification

def _map(diagnostics, after, roots):
    mapped = []
    for raw in diagnostics:
        if not isinstance(raw, dict):
            continue
        message = raw.get("message") if isinstance(raw.get("message"), str) else ""
        entry = {"code": raw.get("code"), "severity": raw.get("severity"), "message": message,
                 "file": None, "offset": None}
        location = raw.get("location")
        if isinstance(location, dict) and isinstance(location.get("file"), str):
            path = location["file"].replace("\\", "/")
            rel = path
            for root in roots:
                if isinstance(root, str) and root and path.startswith(root.rstrip("/") + "/"):
                    rel = path[len(root.rstrip("/")) + 1:]
                    break
            if rel in after:
                text = after[rel]
                offset = _offset(text, _line_starts(text), location.get("line"), location.get("column"))
                if offset is not None:
                    entry.update(file=rel, offset=offset, line=location["line"], column=location["column"])
        mapped.append(entry)
    return mapped


def _record(form, outcome, reason, **extra):
    return {"form": form, "outcome": outcome, "reason": reason, **extra}


def classify_source(before_files, after_files, diagnostics, forms, roots, edit_context_ok=True, repair=None):
    """Tri-state outcome per form for one check, plus the evidence records.

    True needs a form diagnostic inside a newly edited candidate site. For var
    it also needs the native repair of that file to compile: ``repair`` maps
    ``{rel: text}`` to ``(raw diagnostics, roots)`` or a failure reason, and a
    string or None in its place is the reason no repair can be verified. A
    header arrow is a candidate only with evidence that it replaced a body.
    False needs the replayed changed range and either no newly edited site of
    the form, or a compile that reached every newly edited region whose
    outcome depends on the compiler (see ``masking`` and ``uncertain``).
    Everything else is unknown.
    """
    outcomes, records = {}, []

    def decide(form, outcome, reason, **extra):
        outcomes[form] = outcome
        records.append(_record(form, outcome, reason, **extra))

    if not edit_context_ok:
        for form in forms:
            decide(form, NA, "edit context unavailable")
        return outcomes, records

    before = {rel: text.removeprefix("\ufeff") for rel, text in before_files.items()}
    after = {rel: text.removeprefix("\ufeff") for rel, text in after_files.items()}
    mapped = _map(diagnostics, after, roots)
    errors = [d for d in mapped if d["severity"] == "error"]
    models, edits, starts = {}, {}, {}
    for rel, text in after.items():
        models[rel] = analyze(text)
        edits[rel] = changes(before.get(rel), text)
        starts[rel] = _line_starts(text)
    touched_files = {rel for rel, (intervals, points) in edits.items() if intervals or points}
    parsed = {d["file"] for d in errors
              if d["file"] is not None and isinstance(d["code"], str) and PARSED_CODE.fullmatch(d["code"])}
    verified = {d["file"] for d in mapped if d["file"] is not None and VERIFIER_RAN.search(d["message"])}
    lexical = next((d for d in errors if isinstance(d["code"], str) and LEXER_CODE.fullmatch(d["code"])
                    and (d["file"] is None or d["file"] in touched_files)), None)

    def where(rel, offset):
        line, column = _position(starts[rel], offset)
        return {"file": rel, "line": line, "column": column}

    def evidence(d):
        return {"code": d["code"], "message": d["message"], "file": d["file"], "line": d.get("line"),
                "column": d.get("column")}

    def within(d, rel, start, end):
        return d["file"] == rel and start <= d["offset"] <= end

    def masking(rel, proven):
        """An error that may have stopped ``rel``'s compile before the form's check."""
        if rel in proven:
            return None
        return next((d for d in errors if d["file"] in (None, rel)
                     and not (isinstance(d["code"], str) and d["code"] in EFFECT_ENFORCEMENT)), None)

    def uncertain(form):
        """Newly edited regions whose outcome relies on the compiler having checked them."""
        for rel, s in new_sites:
            if s["form"] == form and s["kind"] == "ambiguous":
                yield rel, s["start"], s.get("why")
        for rel, model in models.items():
            for region in model["unsupported"]:
                if _touched(region, edits[rel]):
                    yield rel, region[0], None
            for index, st in enumerate(model["statements"]):
                if st["bad"] or not _touched((st["start"], st["end"]), edits[rel]):
                    continue
                if form in ("var", "set"):
                    unmodeled = _unmodeled_mutation(model, index)
                elif form == "type:name":
                    unmodeled = st["head"] in UNMODELED_SIGNATURES
                elif form == "header =>":
                    # Any other top-level arrow on a callable or declaration
                    # line (indexer, delegate, property, event accessor...)
                    # that no site models; a declaration's value initializer
                    # (`field ...:f = x => x`) is not a header.
                    unmodeled = st["head"] == "=>" and st["role"] != "header"
                    if not unmodeled and (st["callable"] or st["role"] in (None, "header")):
                        covered = [(s["start"], s["end"]) for s in model["sites"]
                                   if s["stmt"] == index and s["form"] == form]
                        flat = _flatten(st["text"])
                        unmodeled = any(
                            k not in st["native_arrows"] and not any(a <= k <= b for a, b in covered)
                            and (st["callable"] or not ASSIGNMENT_SHAPED.search(flat[:k - st["start"]]))
                            for k in _top_level_arrows(st["text"], st["start"]))
                else:
                    unmodeled = False
                if unmodeled:
                    yield rel, st["start"], None

    before_models = {rel: analyze(text) for rel, text in before.items()}

    def substitution(rel, s):
        """Why a header arrow candidate lacks evidence that it replaced a body, or None."""
        model = models[rel]
        reason = _bodyless_reason(model, s["owner"])
        if reason:
            return reason
        if rel not in before_models:
            return "the file is newly written"
        key, prior = _declaration_key(model, s["owner"]), before_models[rel]
        matches = [k for k, st in enumerate(prior["statements"]) if st["callable"] and _declaration_key(prior, k) == key]
        if len(matches) != 1:
            return "no single prior declaration of this callable"
        if matches[0] not in prior["has_body"]:
            return "the prior declaration had no body"
        return None

    new_sites = []
    for rel, model in models.items():
        for s in model["sites"]:
            if not _touched((s["start"], s["end"]), edits[rel]):
                continue
            if s["form"] == "header =>" and s["kind"] == "candidate" and (why := substitution(rel, s)):
                s = {**s, "kind": "ambiguous", "why": "no evidence of expression-body substitution: " + why}
            new_sites.append((rel, s))
    verified_repairs = {}

    def repaired(rel):
        """None when the native var repair of ``rel`` compiles without any error, else why not.

        Errors in any other file count too: CompilationDriver drops a failed
        file's module from cross-module effect enforcement and skips validating
        generated C# that references it, so a clean repaired file next to a
        failing one has not been fully checked.
        """
        if rel in verified_repairs:
            return verified_repairs[rel]
        if not callable(repair):
            reason = repair if isinstance(repair, str) else "no pinned compiler supplied"
        else:
            sites = [s for s in models[rel]["sites"] if s["form"] == "var" and s["kind"] == "candidate"]
            text, reason = _native_repair(after[rel], models[rel], sites)
            if text is not None:
                files = {**after, rel: text}
                result = repair(files)
                if isinstance(result, str):
                    reason = result
                else:
                    raw, repair_roots = result
                    bad = sorted((d for d in _map(raw, files, repair_roots) if d["severity"] == "error"),
                                 key=lambda d: (d["file"] != rel, d["file"] is None))
                    if not bad:
                        reason = None
                    elif bad[0]["file"] == rel:
                        line, column = _position(_line_starts(text), bad[0]["offset"])
                        reason = f"the repaired file has {bad[0]['code']} at {line}:{column}: {bad[0]['message']}"
                    elif bad[0]["file"] is None:
                        reason = f"the repair compile reported {bad[0]['code']} outside the archived sources"
                    else:
                        reason = (f"the repair compile reported {bad[0]['code']} in {bad[0]['file']}, so the "
                                  "repaired file was not fully checked")
        verified_repairs[rel] = reason
        return reason

    for form in forms:
        relevant = [d for d in errors if _relevant(d, form)]
        sites = [(rel, s) for rel, s in new_sites if s["form"] == form]
        proven = verified if form == "header =>" else parsed
        hits = [(rel, s, d) for rel, s in sites if s["kind"] == "candidate" for d in relevant
                if d["file"] is not None and within(d, rel, s["start"], s["end"])
                and EVIDENCE[form].search(d["message"])]
        if hits and form == "var":
            # The registered var rubric counts only a local whose native
            # `var Type:name` repair compiles.
            good = next((h for h in hits if repaired(h[0]) is None), None)
            if good is None:
                decide(form, NA, "native var repair not verified: " + repaired(hits[0][0]),
                       site=where(hits[0][0], hits[0][1]["start"]), diagnostic=evidence(hits[0][2]))
                continue
            hits = [good]
        if hits:
            hit = hits[0]
            decide(form, True, "form diagnostic on a newly edited candidate site",
                   site=where(hit[0], hit[1]["start"]), diagnostic=evidence(hit[2]))
            continue
        if lexical:
            decide(form, NA, "lexer error in a newly edited file: the compiler stopped before parsing, so the "
                   "lexical model is unconfirmed", diagnostic=evidence(lexical))
            continue
        candidate = next(((rel, s) for rel, s in sites if s["kind"] == "candidate"), None)
        if candidate:
            decide(form, NA, "newly edited candidate site without its form diagnostic in span",
                   site=where(candidate[0], candidate[1]["start"]))
            continue
        if form == "var":
            found = None
            for rel, s in sites:
                if s["kind"] != "vartype":
                    continue
                st = models[rel]["statements"][s["stmt"]]
                d = next((d for d in errors if d["file"] == rel and st["start"] <= d["offset"] <= st["end"]), None)
                found = (rel, s, d or masking(rel, ()))
                if found[2]:
                    break
            if found and found[2]:
                decide(form, NA, "var used as a type in a newly edited binding with an error",
                       site=where(found[0], found[1]["start"]), diagnostic=evidence(found[2]))
                continue
        hit = next(((rel, s, d) for rel, s in sites if s["kind"] == "ambiguous" for d in relevant
                    if d["file"] is not None and within(d, rel, s["start"], s["end"])), None)
        if hit:
            decide(form, NA, hit[1].get("why", "relevant error on a newly edited ambiguous site"),
                   site=where(hit[0], hit[1]["start"]), diagnostic=evidence(hit[2]))
            continue
        hit = next(((rel, offset, why, d) for rel, offset, why in uncertain(form) if (d := masking(rel, proven))),
                   None)
        if hit:
            decide(form, NA, "the form's check on a newly edited uncertain region was masked by an earlier "
                   "compiler phase" + (f" ({hit[2]})" if hit[2] else ""), site=where(hit[0], hit[1]),
                   diagnostic=evidence(hit[3]))
            continue
        hit = None
        for d in relevant:
            if d["file"] is None:
                continue
            model = models[d["file"]]
            for index, st in enumerate(model["statements"]):
                if not (st["start"] <= d["offset"] <= st["end"]) or not _touched((st["start"], st["end"]),
                                                                                    edits[d["file"]]):
                    continue
                if form in ("var", "set"):
                    if _unmodeled_mutation(model, index):
                        hit = d
                elif form in ("type:name", "header =>") and EVIDENCE[form].search(d["message"]):
                    if not any(s["stmt"] == index and s["form"] == form for s in model["sites"]):
                        hit = d
            if hit:
                break
        if hit:
            decide(form, NA, "relevant error in a newly edited statement this classifier does not model",
                   diagnostic=evidence(hit))
            continue
        hit = next((d for d in relevant if d["file"] is not None
                    and any(_touched(region, edits[d["file"]]) for region in models[d["file"]]["unsupported"])), None)
        if hit:
            decide(form, NA, "relevant error in a file with newly edited unsupported syntax", diagnostic=evidence(hit))
            continue
        hit = next((d for d in relevant if d["file"] is None), None)
        if hit:
            decide(form, NA, "relevant error not mappable to archived source", diagnostic=evidence(hit))
            continue
        if relevant:
            decide(form, False, "relevant errors are not on a newly edited site of this form")
        elif sites:
            decide(form, False, "the compiler checked every newly edited site of this form without a form error")
        else:
            decide(form, False, "no newly edited site of this form")
    return outcomes, records


# ---------------------------------------------------------------- run archives

def _manifest(run_dir, name, cache):
    if name in cache:
        return cache[name]
    result = None
    try:
        doc = json.loads((run_dir / "source-snapshots" / (name + ".json")).read_text(encoding="utf-8"))
        if isinstance(doc, dict) and doc.get("schema") == SNAPSHOT_SCHEMA and isinstance(doc.get("files"), dict):
            files = {}
            for rel, digest in doc["files"].items():
                if (not isinstance(rel, str) or not isinstance(digest, str) or not HEX64.fullmatch(digest)
                        or rel.startswith("/") or ".." in rel.split("/") or not rel.endswith(".calr")):
                    raise ValueError(rel)
                data = (run_dir / "sources" / digest).read_bytes()
                if hashlib.sha256(data).hexdigest() != digest:
                    raise ValueError(digest)
                files[rel] = data.decode("utf-8")
            result = (doc, files)
    except (OSError, ValueError, UnicodeError):
        result = None
    cache[name] = result
    return result


def _envelope(run_dir, name, doc, row):
    try:
        raw = (run_dir / "envelopes" / (name + ".json")).read_bytes()
        if not isinstance(doc.get("envelopeSha256"), str) or hashlib.sha256(raw).hexdigest() != doc["envelopeSha256"]:
            return None
        text = raw.decode("utf-8-sig")
        projected = _observer["envelope"](io.StringIO(text))
        if (projected["envelope_valid"] is not True or projected["diagnostics"] != row.get("diagnostics")
                or projected["diagnostics_truncated"] != row.get("diagnostics_truncated")):
            return None
        return json.loads(text)["diagnostics"]
    except (OSError, ValueError, UnicodeError, KeyError, TypeError):
        return None


def _replay(calls, results, before, after):
    state, keys = dict(before), set(before) | set(after)
    for tid, tool, args, _ in calls:
        if tool not in ("Write", "Edit", "MultiEdit") or not isinstance(args, dict):
            continue
        path = args.get("file_path")
        if not isinstance(path, str) or not path.lower().endswith(".calr"):
            continue
        path = path.replace("\\", "/")
        matches = [k for k in keys if path == k or path == "src/" + k or path.endswith("/src/" + k)]
        if not matches:
            continue
        if len(matches) > 1:
            return "edit path matches several archived files"
        if tid not in results:
            return "edit has no tool result"
        if results[tid][0]:
            continue
        key = matches[0]
        if tool == "Write":
            if not isinstance(args.get("content"), str):
                return "write content unavailable"
            state[key] = args["content"]
            continue
        operations = [args] if tool == "Edit" else args.get("edits")
        text = state.get(key)
        if not isinstance(operations, list) or text is None:
            return "edit target unavailable"
        for operation in operations:
            old = operation.get("old_string") if isinstance(operation, dict) else None
            new = operation.get("new_string") if isinstance(operation, dict) else None
            if not isinstance(old, str) or not isinstance(new, str) or not old:
                return "edit operation unavailable"
            if operation.get("replace_all") is True:
                if old not in text:
                    return "edit operation does not apply"
                text = text.replace(old, new)
            else:
                if text.count(old) != 1:
                    return "edit operation does not apply"
                text = text.replace(old, new, 1)
        state[key] = text
    if state != after:
        return "accepted edits do not reproduce the observed source"
    return None


class PinnedCompiler:
    """A calor.dll that recompiles native var repairs for ``classify_run``.

    Its sha256 must equal the ``compilerSha256`` recorded with an archived
    check, or no repair of that check is verified. Only the dll bytes are
    hashed: the dotnet host and the assemblies beside the dll are trusted to
    match. Each compile runs in a fresh directory with an empty CALOR_HOME, so
    no user effect manifests load; missing manifests can only add errors,
    which leave var unknown. A missing dll raises OSError.
    """

    def __init__(self, dll, dotnet="dotnet", timeout=300):
        self.dll = os.path.abspath(dll)
        self.sha256 = hashlib.sha256(Path(self.dll).read_bytes()).hexdigest()
        self.dotnet, self.timeout, self._cache = dotnet, timeout, {}

    def repair(self, options):
        """The ``repair`` callable ``classify_source`` takes, compiling with ``options``."""
        return lambda files: self.compile(files, options)

    def compile(self, files, options):
        """``(raw diagnostics, roots)`` for ``{rel: text}``, or the reason the compile failed."""
        key = hashlib.sha256(json.dumps([sorted(files.items()), list(options)]).encode("utf-8")).hexdigest()
        if key not in self._cache:
            self._cache[key] = self._run(files, list(options))
        return self._cache[key]

    def _run(self, files, options):
        try:
            with tempfile.TemporaryDirectory(prefix="calor-habit-repair-") as directory:
                work, home = Path(directory) / "work", Path(directory) / "home"
                work.mkdir()
                home.mkdir()
                (work / "Directory.Build.props").write_text("<Project />\n", encoding="utf-8")
                inputs = []
                for rel, text in sorted(files.items()):
                    path = work / rel
                    path.parent.mkdir(parents=True, exist_ok=True)
                    with path.open("w", encoding="utf-8", newline="") as handle:
                        handle.write(text)
                    inputs += ["--input", str(path)]
                completed = subprocess.run(
                    [self.dotnet, self.dll, *inputs, *options, "--no-telemetry", "--format", "json"],
                    cwd=work, env={**os.environ, "CALOR_HOME": str(home)}, capture_output=True,
                    timeout=self.timeout, check=False)
                text = completed.stdout.decode("utf-8-sig")
                if _observer["envelope"](io.StringIO(text))["envelope_valid"] is not True:
                    return f"the repair compile returned no valid envelope (exit {completed.returncode})"
                diagnostics = json.loads(text)["diagnostics"]
                if completed.returncode != 0 and not any(
                        isinstance(d, dict) and d.get("severity") == "error" for d in diagnostics):
                    return f"the repair compile exited {completed.returncode} without an error diagnostic"
                return diagnostics, [str(work), os.path.realpath(work)]
        except (OSError, ValueError, UnicodeError, KeyError, TypeError, subprocess.SubprocessError) as error:
            return f"the repair compile failed: {type(error).__name__}"


def _repair_hook(doc, compiler):
    """``classify_source``'s ``repair`` for one archived check: a callable, or why there is none."""
    if compiler is None:
        return "no pinned compiler supplied"
    digest, options = doc.get("compilerSha256"), doc.get("compilerOptions")
    if not isinstance(digest, str) or not isinstance(options, list):
        return "the snapshot does not record its compiler"
    if digest != compiler.sha256:
        return "the supplied compiler is not the one that produced the snapshot"
    if options not in [list(o) for o in REPAIR_OPTIONS]:
        return "the snapshot's compile options are not supported"
    return compiler.repair(options)


def classify_run(events, journal, run_dir, forms, language, compiler=None):
    """Per-form run outcome (True > not available > False) and evidence records.

    ``compiler`` is the ``PinnedCompiler`` that verifies var repairs; without
    it, or when its hash differs from a check's recorded compiler, var is
    never True.
    """
    forms = list(forms)
    unknown = dict.fromkeys(forms, NA)
    if language != "calor":
        return unknown, []
    if not events or journal is None:
        return unknown, [{"outcome": NA, "reason": "transcript or loop journal unavailable"}]
    if not isinstance(journal, list) or not all(isinstance(r, dict) and isinstance(r.get("cmd"), str) for r in journal):
        return unknown, [{"outcome": NA, "reason": "malformed loop journal"}]
    calls, results, _ = timeline(events)
    checks, aligned = aligned_checks(calls, journal)
    if not aligned:
        return unknown, [{"outcome": NA, "reason": "transcript checks do not align with the loop journal"}]
    outcome, records, cache = dict.fromkeys(forms, False), [], {}

    def settle(form, value, reason, ordinal, row, **extra):
        if outcome[form] is not True and value is not False:
            outcome[form] = value
        records.append({"ordinal": ordinal, "iteration": row.get("iteration"),
                        **_record(form, value, reason, **extra)})

    previous, begin = "baseline", 0
    for ordinal, (row, (idx, _)) in enumerate(zip(journal, checks)):
        before_name, window, previous, begin = previous, calls[begin:idx], None, idx + 1
        if isinstance(row.get("src_tree_hash"), str) and HEX40.fullmatch(row["src_tree_hash"]):
            previous = row["src_tree_hash"]
        edited, failing = row.get("edited"), row.get("heldout_fail")
        if not isinstance(edited, bool) or isinstance(failing, bool) or not isinstance(failing, int):
            for form in forms:
                settle(form, NA, "malformed edited/heldout_fail", ordinal, row)
            continue
        if not (edited and failing > 0):
            continue
        if (row.get("schema") not in TELEMETRY_SCHEMAS or row.get("envelope_valid") is not True
                or row.get("diagnostics_truncated") is not False or row.get("build_diagnostics_truncated") is not False
                or not isinstance(row.get("diagnostics"), list) or not isinstance(row.get("build_diagnostics"), list)):
            for form in forms:
                settle(form, NA, "untrusted loop telemetry row", ordinal, row)
            continue
        envelope_codes = {d.get("code") for d in row["diagnostics"] if isinstance(d, dict) and d.get("severity") == "error"}
        build_codes = {d.get("code") for d in row["build_diagnostics"]
                       if isinstance(d, dict) and d.get("severity") == "error"}
        # A missing form code is never settled here: an earlier compiler phase
        # may have masked it, which only the replayed source can rule out.
        pending = []
        for form in forms:
            if set(FORM_CODES[form]) & build_codes - envelope_codes:
                settle(form, NA, "form code only in build diagnostics, which carry no source span", ordinal, row)
            else:
                pending.append(form)
        if not pending:
            continue
        after = _manifest(run_dir, previous, cache) if previous else None
        prior = _manifest(run_dir, before_name, cache) if before_name else None
        diagnostics = _envelope(run_dir, previous, after[0], row) if after else None
        if after is None or prior is None or diagnostics is None:
            for form in pending:
                settle(form, NA, "source snapshot or compiler envelope unavailable", ordinal, row)
            continue
        problem = _replay(window, results, prior[1], after[1])
        roots = [after[0].get("realRoot"), after[0].get("root")]
        outcomes, evidence = classify_source(prior[1], after[1], diagnostics, pending, roots, problem is None,
                                             repair=_repair_hook(after[0], compiler))
        for item in evidence:
            reason = item["reason"] if problem is None or item["outcome"] is False else f"{item['reason']}: {problem}"
            extra = {k: v for k, v in item.items() if k not in ("form", "outcome", "reason")}
            settle(item["form"], item["outcome"], reason, ordinal, row, **extra)
    return outcome, records


# -------------------------------------------------------------- registration

def contract_supported(contract, rubric):
    """True when this classifier implements exactly the registered contract and rubric codes."""
    return (isinstance(contract, dict) and contract.get("requirements") == list(CONTRACT_REQUIREMENTS)
            and contract.get("candidatePatternsAreSufficient") is False and isinstance(rubric, dict) and bool(rubric)
            and all(form in FORM_CODES and isinstance(rule, dict) and rule.get("codes") == list(FORM_CODES[form])
                    for form, rule in rubric.items()))


def gate(contract, activation, controls):
    """Readings activate only after the registration records review and verification."""
    reasons = []
    if not isinstance(contract, dict) or contract.get("status") == "blocked":
        reasons.append("attributionContract status is blocked")
    activation = activation if isinstance(activation, dict) else {}
    for flag in ("habitRubricCommittedAndReviewed", "habitAttributionContractVerified"):
        if activation.get(flag) is not True:
            reasons.append(f"activationRequirements.{flag} is not true")
    if not isinstance(controls, dict) or controls.get("independentlyReviewed") is not True:
        reasons.append("controls.independentlyReviewed is not true")
    return {"active": not reasons, "reason": "; ".join(reasons) if reasons else None}
