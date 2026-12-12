#!/usr/bin/env python3
"""Generate the 0.33 spelling-confirmation payload directory (#1646, #1797).

Data generator only: it is never run by a workflow. Each probe has a shipped
spelling ("current", the manifest baseline) and alternatives. Every "current"
payload is a complete module that the 0.30.0 compiler and the compiler at the
tool commit accept. Alternatives are the same text with only the spelling under
test replaced, so a per-probe delta isolates that spelling. Alternatives are
not compiler-accepted syntax (union candidates and typed-pattern alternatives
included); they are token measurement inputs only.
"""

import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys

P = {}  # id -> (row, note, base, {variant: [(old, new), ...]})


def probe(pid, row, note, base, **variants):
    assert pid not in P, pid
    P[pid] = (row, note, base.lstrip("\n"), variants)


# Row 1: expression style.
probe("r01-expressions", "1", "expression style: infix (shipped) vs s-expression vs line-call", """
module ExprStyle
  func Score (int:a, int:b, int:c) → int
    !
    let int:sum = (a + b) * Scale(c) - c / 2
    if sum > a && b < c
      return Larger(sum, a)
    return sum % 7
  func Scale (int:x) → int
    !
    return x * 3
  func Larger (int:x, int:y) → int
    !
    return x > y ? x : y
""",
    sexpr=[("(a + b) * Scale(c) - c / 2", "(- (* (+ a b) (Scale c)) (/ c 2))"),
           ("if sum > a && b < c", "if (&& (> sum a) (< b c))"),
           ("return Larger(sum, a)", "return (Larger sum a)"),
           ("return sum % 7", "return (% sum 7)"),
           ("return x * 3", "return (* x 3)"),
           ("return x > y ? x : y", "return (? (> x y) x y)")],
    **{"line-call": [("(a + b) * Scale(c) - c / 2", "(- (* (+ a b) (Scale c)) (/ c 2))"),
                     ("if sum > a && b < c", "if (&& (> sum a) (< b c))"),
                     ("return Larger(sum, a)", "return §C{Larger} sum a"),
                     ("return sum % 7", "return (% sum 7)"),
                     ("return x * 3", "return (* x 3)"),
                     ("return x > y ? x : y", "return (? (> x y) x y)")]})

# Row 2: sigils on statement keywords.
probe("r02-sigil", "2", "statement-keyword sigil: lowercase word (shipped) vs § / @ / # sigils vs uppercase word", """
module Sigils
  func Clamp (int:x) → int
    !
    if x >= 0
      return x
    return 0
""",
    section=[("    if x >= 0\n      return x\n    return 0", "    §IF x >= 0\n      §R x\n    §R 0")],
    **{"ascii-at": [("    if x >= 0\n      return x\n    return 0", "    @IF x >= 0\n      @R x\n    @R 0")],
       "ascii-hash": [("    if x >= 0\n      return x\n    return 0", "    #IF x >= 0\n      #R x\n    #R 0")],
       "uppercase": [("    if x >= 0\n      return x\n    return 0", "    IF x >= 0\n      R x\n    R 0")]})

# Row 3: header attributes.
probe("r03-header-attributes", "3", "header attributes: spaces (shipped) vs braced group", """
module Headers
  class Shape
    func Area virtual (int:w, int:h) → int
      !
      return w * h
""",
    braced=[("func Area virtual (int:w, int:h)", "func{Area:virtual} (int:w, int:h)")])

# Row 4: visibility.
probe("r04-visibility", "4", "visibility: default public (shipped) vs explicit public", """
module Visibility
  class Counter
    func Next (int:x) → int
      !
      return x + 1
""",
    **{"explicit-public": [("  class Counter\n", "  class Counter public\n"),
                           ("func Next (int:x)", "func Next public (int:x)")]})

# Row 5: type names.
probe("r05-type-names", "5", "type names: C# names (shipped) vs short names", """
module TypeNames
  func Mix (int:x, double:y, long:z, byte:b, string:s) → double
    !
    return y + x + z + b + s.Length
""",
    short=[("(int:x, double:y, long:z, byte:b, string:s) → double",
            "(i32:x, f64:y, i64:z, u8:b, str:s) → f64")])

# Row 6 and 24: arrays.
probe("r06-arrays", "6, 24", "arrays: int[] (shipped) vs [i32], i32[] and [int]", """
module Arrays
  func First (int[]:a, int[,]:b, int[][]:c) → int[]
    !
    return a
""",
    **{"bracket-short": [("(int[]:a, int[,]:b, int[][]:c) → int[]", "([i32]:a, i32[,]:b, i32[][]:c) → [i32]")],
       "suffix-short": [("(int[]:a, int[,]:b, int[][]:c) → int[]", "(i32[]:a, i32[,]:b, i32[][]:c) → i32[]")],
       "bracket-int": [("(int[]:a, int[,]:b, int[][]:c) → int[]", "([int]:a, int[,]:b, int[][]:c) → [int]")]})

# Row 7: nullable.
probe("r07-nullable", "7", "nullable: suffix string? (shipped) vs prefix ?string", """
module Nullables
  func Pick (string?:x) → string?
    !
    return x
""",
    prefix=[("(string?:x) → string?", "(?string:x) → ?string")])

# Row 8: arrow and function keyword.
probe("r08-arrow", "8", "return arrow: → (shipped) vs ->", """
module Arrows
  func Twice (int:x) → int
    !
    return x * 2
""",
    ascii=[("→", "->")])
probe("r08-function-keyword", "8", "function keyword: func (shipped) vs fn vs function", """
module Keywords
  func Twice (int:x) → int
    !
    return x * 2
""",
    fn=[("  func Twice", "  fn Twice")], function=[("  func Twice", "  function Twice")])

# Row 9: field order and indentation.
probe("r09-field-order", "9", "binding order: type:name (shipped) vs name:type", """
module FieldOrder
  func Add (int:a, int:b) → int
    !
    let int:sum = a + b
    return sum
""",
    **{"name-first": [("(int:a, int:b)", "(a:int, b:int)"), ("let int:sum", "let sum:int")]})
probe("r09-indentation", "9", "indentation: 2 spaces (shipped) vs 1 space vs tab", """
module Indent
  func Positive (int:x) → int
    !
    if x > 0
      return x
    return 0
""",
    **{"one-space": [("  func", " func"), ("    !", "  !"), ("    if", "  if"),
                     ("      return x", "   return x"), ("    return 0", "  return 0")],
       "tabs": [("  func", "\tfunc"), ("    !", "\t\t!"), ("    if", "\t\tif"),
                ("      return x", "\t\t\treturn x"), ("    return 0", "\t\treturn 0")]})

# Row 10: mutability.
probe("r10-mutability", "10", "mutable binding: var (shipped) vs let ~ vs let mut", """
module Mutability
  func Count (int:n) → int
    !
    var int:count = 0
    set count count + n
    return count
""",
    tilde=[("var int:count", "let ~int:count")], mut=[("var int:count", "let mut int:count")])

# Row 11: effects and contracts.
probe("r11-effects-contracts", "11", "effect row and postcondition: ! / => (shipped) vs section tags vs words", """
module EffectsContracts
  func Echo (int:x | (# >= 0)) → int
    ! cw
    => result >= 0
    Console.WriteLine(x)
    return x
""",
    sections=[("    ! cw\n    => result >= 0", "    §E{cw}\n    §S result >= 0")],
    words=[("    ! cw\n    => result >= 0", "    effects cw\n    ensures result >= 0")])

# Row 12: loop header layout.
probe("r12-snapshot-loop", "12", "snapshot loop header: from/to/step (shipped) vs = a, b, s", """
module SnapshotLoop
  func Sum (int:n) → int
    !
    var int:total = 0
    for i from 1 to n step 2
      set total total + i
    return total
""",
    compact=[("for i from 1 to n step 2", "for i = 1, n, 2")])
probe("r12-reevaluated-loop", "12", "re-evaluated loop header: semicolons (shipped) vs commas", """
module ReevaluatedLoop
  func Sum (int:n) → int
    !
    var int:total = 0
    for i = 0; i < n; i = i + 1
      set total total + i
    return total
""",
    compact=[("for i = 0; i < n; i = i + 1", "for i = 0, i < n, i = i + 1")])

# Row 13: do-while clause.
probe("r13-do-clause", "13", "do-loop clause: while (shipped) vs when vs repeat/until", """
module DoClause
  func Halve (int:start) → int
    !
    var int:r = start
    do
      set r r / 2
    while r > 10
    return r
""",
    when=[("    while r > 10", "    when r > 10")],
    **{"repeat-until": [("    do\n", "    repeat\n"), ("    while r > 10", "    until !(r > 10)")]})

# Row 14: computed call and block lambda.
probe("r14-computed-call", "14", "computed call target: infix (shipped) vs s-expression vs line-call", """
module ComputedCall
  class Box
    func Get (int:i) → Box
      !
      return this
    func Size (int:k) → int
      !
      return k
  func Use (Box:box, int:i, int:k) → int
    !
    return box.Get(i).Get(i + 1).Size(k)
""",
    sexpr=[("return box.Get(i).Get(i + 1).Size(k)", "return (. (. (. box Get i) Get (+ i 1)) Size k)")],
    **{"line-call": [("return box.Get(i).Get(i + 1).Size(k)",
                      "return §C{(member (. (. box Get i) Get (+ i 1)) Size)} k")]})
probe("r14-block-lambda", "14", "block lambda: infix (shipped) vs s-expression vs line-call", """
module BlockLambda
  func Apply (int:x) → int
    !
    let Func<int,int>:f = (int:n) =>
      let int:y = n + 1
      return y
    return f(x)
""",
    sexpr=[("let Func<int,int>:f = (int:n) =>\n      let int:y = n + 1\n      return y\n    return f(x)",
            "let Func<int,int>:f = (lambda (int:n)\n      let int:y = (+ n 1)\n      return y\n    )\n    return (f x)")],
    **{"line-call": [("let Func<int,int>:f = (int:n) =>\n      let int:y = n + 1\n      return y\n    return f(x)",
                      "let Func<int,int>:f = lambda (int:n)\n      let int:y = (+ n 1)\n      return y\n    return §C{f} x")]})

# Row 15: generic call; zero-argument call, grouping and tuple.
probe("r15-generic-call", "15", "generic call: M<T>(x) (shipped) vs s-expression vs line-call", """
module GenericCall
  func Wrap<T> (T:x) → List<T>
    ! alloc,mut
    let List<T>:items = new List<T>()
    items.Add(x)
    return items
  func Use (int:x) → List<int>
    ! alloc,mut
    return Wrap<int>(x)
""",
    sexpr=[("return Wrap<int>(x)", "return (Wrap<int> x)")],
    **{"line-call": [("return Wrap<int>(x)", "return §C{Wrap<int>} x")]})
probe("r15-zero-group-tuple", "15", "zero-argument call, grouping and tuple: C# rules (shipped) vs s-expression vs line-call", """
module ZeroGroupTuple
  func Seed () → int
    !
    return 4
  func Use () → (int, int)
    !
    let int:x = Seed()
    let int:y = (x)
    return (y, x)
""",
    sexpr=[("let int:x = Seed()", "let int:x = (Seed)"), ("let int:y = (x)", "let int:y = x"),
           ("return (y, x)", "return (tuple y x)")],
    **{"line-call": [("let int:x = Seed()", "let int:x = §C{Seed}"), ("let int:y = (x)", "let int:y = x"),
                     ("return (y, x)", "return (tuple y x)")]})

# Row 16: implication and escaped builtin name.
probe("r16-implication", "16", "implication: !p || q (shipped) vs (-> p q)", """
module Implication
  func Implies (bool:p, bool:q) → bool
    !
    let Func<bool,bool,bool>:f = (bool:a, bool:b) => !a || b
    return f(p, q)
""",
    operator=[("(bool:a, bool:b) => !a || b", "(lambda (bool:a, bool:b) (-> a b))")])
probe("r16-escaped-name", "16", "call of an identifier named like a keyword: @new(x) (shipped) vs s-expression", """
module EscapedName
  func @new (int:x) → int
    !
    return x + 1
  func Use (int:x, int:y) → int
    !
    return @new(x) + y
""",
    sexpr=[("return @new(x) + y", "return (+ (@new x) y)")])

# Rows 17 and 18: converter-preserved C# framing. The shipped arm is `calor convert` output
# (0.30.0 and the tool commit write the same bytes) for a C# ref struct.
RAW = "public ref struct Span2\n{\n    public int X;\n}"
MARK = ("member:ref-struct:Class:Unsupported%20Class%3A%20public%20ref%20struct%20Span2%0A%7B%0A"
        "%20%20%20%20public%20int%20X%3B%0A%7D")
RAW_BASE = f"module Demo Demo overflow unchecked\n  raw {MARK} {len(RAW.encode())}\n{RAW}\n"
probe("r17-raw-framing", "17", "preserved C# framing: UTF-8 byte length (shipped) vs heredoc fence", RAW_BASE,
      heredoc=[(f" {len(RAW.encode())}\n{RAW}\n", f" <<CALOR_RAW\n{RAW}\nCALOR_RAW\n")])
probe("r18-reason-marker", "18", "preserved C# reason marker: converter metadata (shipped) vs compact feature, unsupported:feature, reason=feature",
      RAW_BASE,
      compact=[(f"raw {MARK} ", "raw ref-struct ")],
      **{"unsupported-colon": [(f"raw {MARK} ", "raw unsupported:ref-struct ")],
         "reason-equals": [(f"raw {MARK} ", "raw reason=ref-struct ")]})

# Row 19: interpolation.
probe("r19-interpolation", "19", "string holes: plain ${e} (shipped) vs typed, grouped and explicit-equals holes", """
module Interpolation
  func Describe (string:name, int:n) → string
    !
    return "name=${name} n=${n} sum=${n + 1} literal=\\${name}"
""",
    typed=[("name=${name} n=${n} sum=${n + 1}", "name=${STR:name} n=${INT:n} sum=${INT:n + 1}")],
    grouped=[("name=${name} n=${n} sum=${n + 1}", "name=${(name)} n=${(n)} sum=${(n + 1)}")],
    **{"explicit-equals": [("name=${name} n=${n} sum=${n + 1}", "name=${=name} n=${=n} sum=${=n + 1}")]})

# Row 20: documentation tags (four probes, as in the 0.30 record).
DOC = """
module Docs
{doc}  func Old () → void
    !
    return
"""
for name, doc, arms in (
        ("since", "  /// since 1.2.0\n",
         {"body-tag": "    §SN{1.2.0}\n", "at-doc": "  /// @since 1.2.0\n", "xml": "  /// <since>1.2.0</since>\n",
          "json-doc": '  /// since: "1.2.0"\n', "body-word": "    since 1.2.0\n", "doc-tag": "    doc since 1.2.0\n"}),
        ("deprecated", "  /// deprecated 1.4.0 NewApi\n",
         {"body-tag": "    §DP{1.4.0:NewApi}\n", "at-doc": '  /// @deprecated since="1.4.0" replacement="NewApi"\n',
          "xml": '  /// <deprecated since="1.4.0" replacement="NewApi" />\n',
          "json-doc": '  /// deprecated: {"since":"1.4.0","replacement":"NewApi"}\n',
          "body-word": "    deprecated 1.4.0 NewApi\n", "doc-tag": "    doc deprecated 1.4.0 NewApi\n"}),
        ("deprecated-no-replacement", "  /// deprecated 1.4.0\n",
         {"body-tag": "    §DP{1.4.0}\n", "at-doc": '  /// @deprecated since="1.4.0"\n',
          "xml": '  /// <deprecated since="1.4.0" />\n', "json-doc": '  /// deprecated: {"since":"1.4.0"}\n',
          "body-word": "    deprecated 1.4.0\n", "doc-tag": "    doc deprecated 1.4.0\n"}),
        ("breaking", '  /// breaking 2.0.0 "Requires x > 0 & y < 5"\n  /// breaking 3.0.0 "Requires options"\n',
         {"body-tag": '    §BR{2.0.0} "Requires x > 0 & y < 5"\n    §BR{3.0.0} "Requires options"\n',
          "at-doc": '  /// @breaking version="2.0.0" description="Requires x > 0 & y < 5"\n'
                    '  /// @breaking version="3.0.0" description="Requires options"\n',
          "xml": '  /// <breaking version="2.0.0">Requires x &gt; 0 &amp; y &lt; 5</breaking>\n'
                 '  /// <breaking version="3.0.0">Requires options</breaking>\n',
          "json-doc": '  /// breaking: {"version":"2.0.0","description":"Requires x > 0 & y < 5"}\n'
                      '  /// breaking: {"version":"3.0.0","description":"Requires options"}\n',
          "body-word": '    breaking 2.0.0 "Requires x > 0 & y < 5"\n    breaking 3.0.0 "Requires options"\n',
          "doc-tag": '    doc breaking 2.0.0 "Requires x > 0 & y < 5"\n    doc breaking 3.0.0 "Requires options"\n'})):
    base = DOC.format(doc=doc)
    variants = {}
    for arm, text in arms.items():
        if arm in ("at-doc", "xml", "json-doc"):
            variants[arm] = [(doc, text)]
        else:  # body forms sit after the effect row, before the body
            variants[arm] = [(doc, ""), ("    !\n", "    !\n" + text)]
    probe(f"r20-doc-{name}", "20", f"documentation: /// {name.split('-')[0]} (shipped) vs body tag, @-doc, XML, JSON, body word, doc tag",
          base, **variants)

# Row 21: counted-loop keyword.
probe("r21-counted-loop-keyword", "21", "counted-loop keyword: shared for (shipped) vs split range/for, shared range, shared loop", """
module LoopKeyword
  func Sum (int:n) → int
    !
    var int:total = 0
    for i from 1 to n step 1
      set total total + i
    for j = 0; j < n; j = j + 1
      set total total + j
    return total
""",
    **{"split-range-for": [("for i from", "range i from")],
       "shared-range": [("for i from", "range i from"), ("for j =", "range j =")],
       "shared-loop": [("for i from", "loop i from"), ("for j =", "loop j =")]})

# Row 22: native record kind (three probes).
RECORD_ARMS = {"record-class": [("  record ", "  record class ")]}
probe("r22-record-point", "22", "record kind: record (shipped) vs record class vs class … record", """
module RecordPoint
  record Point (int:X, int:Y)
""",
    **RECORD_ARMS, **{"class-modifier": [("  record Point (int:X, int:Y)", "  class Point record (int:X, int:Y)")]})
probe("r22-record-methods", "22", "record kind with members: record (shipped) vs record class vs class … record", """
module RecordMethods
  record Person (string:First, string:Last)
    func FullName () → string
      !
      return First + " " + Last
""",
    **RECORD_ARMS, **{"class-modifier": [("  record Person (string:First, string:Last)",
                                          "  class Person record (string:First, string:Last)")]})
probe("r22-record-derived", "22", "derived record kind: record (shipped) vs record class vs class … record", """
module RecordDerived
  record Base (int:X)
  record Derived (int:X, int:Y) : Base(X)
""",
    **{"record-class": [("  record Base", "  record class Base"), ("  record Derived", "  record class Derived")],
       "class-modifier": [("  record Base (int:X)", "  class Base record (int:X)"),
                          ("  record Derived (int:X, int:Y)", "  class Derived record (int:X, int:Y)")]})

# Row 23: typed-literal prefixes.
probe("r23-typed-literals", "23", "literals: bare (shipped) vs typed prefixes", """
module Literals
  func Values () → string
    !
    let int:n = 42
    let bool:flag = true
    let double:d = 3.5
    let string:s = "hi"
    return s + n + flag + d
""",
    prefixed=[("= 42", "= INT:42"), ("= true", "= BOOL:true"), ("= 3.5", "= FLOAT:3.5"), ('= "hi"', '= STR:"hi"')])

# Row 25: hoisted chain temporary.
probe("r25-hoist", "25", "chained call: direct (shipped) vs hoisted _chain temporary", """
module Hoist
  func Trimmed (string:text) → string
    !
    return text.Trim().ToUpperInvariant().Substring(1)
""",
    hoisted=[("    return text.Trim().ToUpperInvariant().Substring(1)",
              "    let _chain0 = text.Trim()\n    let _chain1 = _chain0.ToUpperInvariant()\n    return _chain1.Substring(1)")])

# Row 26: indexed store.
probe("r26-indexed-store", "26", "indexed store: set a[k] v (shipped) vs assign/index tags, put/setidx tags, s-expression", """
module IndexedStore
  func Store (Dictionary<string,int>:d, int[]:xs, string:key, int:i) → void
    ! mut
    set d[key] i
    set xs[i] 7
""",
    **{"assign-index": [("    set d[key] i\n    set xs[i] 7", "    §ASSIGN §IDX d key i\n    §ASSIGN §IDX xs i 7")],
       "put-setidx": [("    set d[key] i\n    set xs[i] 7", "    §PUT{d} key i\n    §SETIDX{xs} i 7")],
       "sexpr": [("    set d[key] i\n    set xs[i] 7", "    set (index d key) i\n    set (index xs i) 7")]})

# Row 27: two-name foreach.
probe("r27-foreach-pair", "27", "two-name foreach: each k, v (shipped) vs (k,v), (k v), EACHKV tag", """
module ForeachPair
  func Total (Dictionary<string,int>:d) → int
    !
    var int:total = 0
    each k, v in d
      set total total + v + k.Length
    return total
""",
    parenthesized=[("each k, v in d", "each (k,v) in d")],
    **{"space-pair": [("each k, v in d", "each (k v) in d")], "eachkv": [("each k, v in d", "§EACHKV{k:v} d")]})

# Row 28: #1622 default pairs (both arms compile; shipped default is the baseline).
probe("r28-match-vs-if", "28", "#1622: match (default) vs if-chain", """
module MatchVsIf
  func Classify (int:code) → string
    !
    return match code
      case 1 → "one"
      case 2 → "two"
      case 3 → "three"
      case _ → "other"
""",
    **{"if-chain": [('    return match code\n      case 1 → "one"\n      case 2 → "two"\n      case 3 → "three"\n      case _ → "other"',
                     '    if code == 1\n      return "one"\n    else if code == 2\n      return "two"\n    else if code == 3\n      return "three"\n    else\n      return "other"')]})
probe("r28-ternary-vs-assign", "28", "#1622: conditional expression (default) vs assigning if", """
module TernaryVsAssign
  func Label (int:n) → string
    !
    let string:label = n > 0 ? "positive" : "other"
    return label + "!"
""",
    **{"assigning-if": [('    let string:label = n > 0 ? "positive" : "other"',
                         '    var string:label = "other"\n    if n > 0\n      set label "positive"')]})
probe("r28-loop-vs-linq", "28", "#1622: loop (default) vs LINQ", """
module LoopVsLinq
  func Doubled (List<int>:xs) → List<int>
    ! alloc,mut
    let List<int>:result = new List<int>()
    each x in xs
      if x > 0
        result.Add(x * 2)
    return result
""",
    linq=[("    ! alloc,mut\n    let List<int>:result = new List<int>()\n    each x in xs\n      if x > 0\n        result.Add(x * 2)\n    return result",
           "    ! alloc\n    let IEnumerable<int>:kept = System.Linq.Enumerable.Where(xs, (int:x) => x > 0)\n"
           "    let IEnumerable<int>:doubled = System.Linq.Enumerable.Select(kept, (int:x) => x * 2)\n"
           "    return System.Linq.Enumerable.ToList(doubled)")])
probe("r28-counted-vs-while", "28", "#1622: counted loop (default) vs while", """
module CountedVsWhile
  func Sum (int[]:xs) → int
    !
    var int:total = 0
    for i from 0 to xs.Length - 1 step 1
      set total total + xs[i]
    return total
""",
    **{"while": [("    for i from 0 to xs.Length - 1 step 1\n      set total total + xs[i]",
                  "    var int:i = 0\n    while i < xs.Length\n      set total total + xs[i]\n      set i i + 1")]})

# Row 29: namespace header.
probe("r29-namespace", "29", "namespace header: positional module M N (shipped) vs namespace word, in, compact N/M", """
module Billing Contoso.Billing
  func Rate () → int
    !
    return 3
""",
    namespace=[("module Billing Contoso.Billing", "module Billing namespace Contoso.Billing")],
    **{"in": [("module Billing Contoso.Billing", "module Billing in Contoso.Billing")],
       "compact": [("module Billing Contoso.Billing", "module Contoso.Billing/Billing")]})

# Row 30: quantifiers.
QUANT = "quantifier binder: in a..b range (shipped) vs implication/conjunction guard vs where"
probe("r30-forall", "30", QUANT, """
module Forall
  func AllPositive (int[]:arr, int:n | (# == arr.Length)) → bool
    !
    => !result || (forall int:i in 0..n : arr[i] > 0)
    for i from 0 to arr.Length - 1 step 1
      if arr[i] <= 0
        return false
    return true
""",
    guard=[("forall int:i in 0..n : arr[i] > 0", "forall int:i : !(0 <= i && i < n) || arr[i] > 0")],
    where=[("forall int:i in 0..n : arr[i] > 0", "forall int:i where 0 <= i && i < n : arr[i] > 0")])
probe("r30-exists", "30", QUANT, """
module Exists
  func HasNegative (int[]:arr, int:n | (# == arr.Length)) → bool
    !
    => result == (exists int:i in 0..n : arr[i] < 0)
    for i from 0 to arr.Length - 1 step 1
      if arr[i] < 0
        return true
    return false
""",
    guard=[("exists int:i in 0..n : arr[i] < 0", "exists int:i : 0 <= i && i < n && arr[i] < 0")],
    where=[("exists int:i in 0..n : arr[i] < 0", "exists int:i where 0 <= i && i < n : arr[i] < 0")])
probe("r30-forall-two", "30", QUANT, """
module ForallTwo
  func Symmetric (int[,]:m, int:n) → bool
    !
    => !result || forall int:i in 0..n, int:j in 0..n : m[i, j] == m[j, i]
    return false
""",
    guard=[("forall int:i in 0..n, int:j in 0..n : m[i, j] == m[j, i]",
            "forall int:i, int:j : !(0 <= i && i < n && 0 <= j && j < n) || m[i, j] == m[j, i]")],
    where=[("forall int:i in 0..n, int:j in 0..n : m[i, j] == m[j, i]",
            "forall int:i, int:j where 0 <= i && i < n && 0 <= j && j < n : m[i, j] == m[j, i]")])

# Row 31: lambda effect rows.
probe("r31-lambda-block-effects", "31", "block-lambda effect row: before => (shipped) vs effects word vs body line", """
module LambdaBlock
  func Run (int:x) → int
    ! cw
    let Func<int,int>:f = (int:n) ! cw =>
      Console.WriteLine(n)
      return n + 1
    return f(x)
""",
    word=[("(int:n) ! cw =>", "(int:n) effects cw =>")],
    **{"body-line": [("(int:n) ! cw =>\n      Console", "(int:n) =>\n      ! cw\n      Console")]})
probe("r31-lambda-expr-effects", "31", "expression-lambda effect row: before => (shipped) vs effects word vs body line", """
module LambdaExpr
  func Run (int:x) → int
    ! cw
    let Func<int,int>:f = (int:n) ! cw => Show(n)
    return f(x)
  func Show (int:n) → int
    ! cw
    Console.WriteLine(n)
    return n
""",
    word=[("(int:n) ! cw => Show(n)", "(int:n) effects cw => Show(n)")],
    **{"body-line": [("(int:n) ! cw => Show(n)", "(int:n) =>\n      ! cw\n      return Show(n)")]})

# Row 32: effect parameter.
probe("r32-effect-param", "32", "effect parameter: <! e> with ! e (shipped) vs <eff e> with effects e, <eff e> with ! e", """
module HigherOrder
  func Twice<! e> (Func<int,int>:callback ! e, int:value) → int
    ! e
    let int:first = callback(value)
    return callback(first)
""",
    **{"eff-effects": [("Twice<! e> (Func<int,int>:callback ! e, int:value) → int\n    ! e",
                        "Twice<eff e> (Func<int,int>:callback effects e, int:value) → int\n    effects e")],
       "eff-bang": [("Twice<! e>", "Twice<eff e>")]})

# Row 33: yield.
probe("r33-yield", "33", "yield: yield v / yield break (shipped) vs yield return v, yieldbreak", """
module Yields
  class Gen
    func Evens (int:max) → IEnumerable<int>
      !
      for i from 0 to max step 2
        if i > 100
          yield break
        yield i
""",
    csharp=[("        yield i", "        yield return i")],
    **{"short-break": [("          yield break", "          yieldbreak")]})

# Row 34: label and else-if.
probe("r34-label", "34", "label: name: (shipped) vs label name", """
module Labels
  func Find (int[]:xs) → int
    !
    var int:found = -1
    for i from 0 to xs.Length - 1 step 1
      if xs[i] == 0
        set found i
        goto done
    done:
    return found
""",
    **{"label-word": [("    done:\n", "    label done\n")]})
probe("r34-else-if", "34", "else-if: else if (shipped) vs elif vs elseif", """
module ElseIf
  func Sign (int:x) → int
    !
    if x > 0
      return 1
    else if x < 0
      return -1
    else
      return 0
""",
    elif_=[("    else if x < 0", "    elif x < 0")], elseif=[("    else if x < 0", "    elseif x < 0")])

# Row 35: foreach keyword.
probe("r35-foreach-keyword", "35", "foreach keyword: each (shipped) vs for vs foreach", """
module ForeachKeyword
  func Sum (List<int>:xs) → int
    !
    var int:total = 0
    each x in xs
      set total total + x
    return total
""",
    **{"for": [("each x in xs", "for x in xs")], "foreach": [("each x in xs", "foreach x in xs")]})

# Row 36: operator, preprocessor, using, indexer.
probe("r36-operator", "36", "operator declaration: op (shipped) vs operator vs func operator", """
module Operators
  class Money
    field int:_cents private
    ctor (int:cents)
      set this._cents cents
    property int:Cents
      get
        return this._cents
    op + (Money:a, Money:b) → Money
      ! alloc,mut
      return new Money(a.Cents + b.Cents)
""",
    operator=[("    op + ", "    operator + ")], **{"func-operator": [("    op + ", "    func operator + ")]})
probe("r36-preprocessor", "36", "preprocessor: pp (shipped) vs pp if", """
module Preprocessor
  func Mode () → string
    !
    pp DEBUG
      return "debug"
    pp else
      return "release"
""",
    **{"pp-if": [("    pp DEBUG", "    pp if DEBUG")]})
probe("r36-using", "36", "import: using (shipped) vs import vs use", """
module Imports
  using System.Text
  func Build () → string
    ! alloc,mut
    let StringBuilder:b = new StringBuilder()
    b.Append("x")
    return b.ToString()
""",
    **{"import": [("  using System.Text", "  import System.Text")], "use": [("  using System.Text", "  use System.Text")]})
probe("r36-indexer", "36", "indexer declaration: this[…] → T (shipped) vs indexer vs property … this[…]", """
module Indexers
  class Numbers
    this[int:index] → int
      get
        return index + 1
""",
    indexer=[("    this[int:index] → int", "    indexer (int:index) → int")],
    **{"property-this": [("    this[int:index] → int", "    property int:this[int:index]")]})

# Never-measured spellings (0.30 record, point 5).
probe("u1-match-heads", "unmeasured", "match statement heads: match / case / case _ (shipped) vs switch / case / default", """
module Heads
  func Normalize (int:value) → int
    !
    match value
      case 0
        goto case 1
      case 1
        return 1
      case _
        return 0
""",
    csharp=[("    match value", "    switch value"), ("      case _\n", "      default\n")])
probe("u2-typed-pattern", "unmeasured", "typed pattern: case T name (shipped) vs case T:name", """
module TypedPattern
  func Describe (object:value) → string
    !
    return match value
      case string text → text
      case int n → "number ${n}"
      case _ → "other"
""",
    **{"type-colon-name": [("case string text", "case string:text"), ("case int n", "case int:n")]})

# #1797: union declaration candidates (not compiler-accepted; text only).
UNION_DECL = """module Pets
  record Cat (string:Name)
  record Dog (string:Name)
  record Bird (string:Name)
{decl}"""
UNION_MATCH = UNION_DECL + """  func Describe (Pet:pet) → string
    !
    return match pet
      case Cat c → "cat ${{c.Name}}"
      case Dog d → "dog ${{d.Name}}"
      case Bird b → "bird ${{b.Name}}"
"""
UNION_ARMS = {
    "current": "  union Pet (Cat, Dog, Bird)\n",
    "union-or": "  union Pet = Cat | Dog | Bird\n",
    "type-or": "  type Pet = Cat | Dog | Bird\n",
    "oneof": "  oneof Pet (Cat, Dog, Bird)\n",
}
UNION_NOTE = ("#1797 union declaration: C# 15 carried over, `union Pet (Cat, Dog, Bird)` (current), vs `union Pet = Cat | Dog | Bird`, "
              "`type Pet = Cat | Dog | Bird`, `oneof Pet (Cat, Dog, Bird)`. SPECULATIVE: no candidate is compiler-accepted until #1643")
U = {}
for kind, template in (("decl", UNION_DECL), ("match", UNION_MATCH)):
    U[f"u1797-{kind}"] = {arm: template.format(decl=decl) for arm, decl in UNION_ARMS.items()}
CLOSED = """module Shapes
{decl}  record Circle (double:R){inherit}
  record Square (double:S){inherit}
  record Tri (double:B, double:H){inherit}
"""
U["u1797-closed-hierarchy"] = {
    "current": CLOSED.format(decl="  union Shape (Circle, Square, Tri)\n", inherit=""),
    "union-or": CLOSED.format(decl="  union Shape = Circle | Square | Tri\n", inherit=""),
    "type-or": CLOSED.format(decl="  type Shape = Circle | Square | Tri\n", inherit=""),
    "oneof": CLOSED.format(decl="  oneof Shape (Circle, Square, Tri)\n", inherit=""),
    "closed-class": CLOSED.format(decl="  record Shape closed\n", inherit=" : Shape"),
}


def render():
    out = {}
    for pid, (row, note, base, variants) in P.items():
        arms = {"current": base}
        for name, pairs in variants.items():
            text = base
            for old, new in pairs:
                if old not in text:
                    raise SystemExit(f"{pid}/{name}: {old!r} not found")
                text = text.replace(old, new)
            if text == base:
                raise SystemExit(f"{pid}/{name}: no change")
            arms[name.rstrip("_")] = text
        out[pid] = (row, note, arms)
    for pid, arms in U.items():
        out[pid] = ("1797", UNION_NOTE + (", plus a closed record hierarchy" if "closed" in pid else ""), arms)
    return out


def main():
    target = Path(sys.argv[1])
    population = sys.argv[2]  # directory holding the 0.30 run C population (current/, infix/, manifest.json)
    if target.exists():
        shutil.rmtree(target)
    target.mkdir(parents=True)
    run_c = json.loads((Path(population) / "manifest.json").read_text())
    for sample in run_c["samples"]:
        for arm in ("current", "infix"):
            relative = sample["variants"][arm]
            (target / relative).parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(Path(population) / relative, target / relative)
    for name in ("THIRD-PARTY-NOTICES.md",):
        shutil.copyfile(Path(population) / name, target / name)
    shutil.copytree(Path(population) / "third-party-licenses", target / "third-party-licenses")
    probes = []
    for pid, (row, note, arms) in render().items():
        variants = {}
        for arm, text in arms.items():
            relative = f"probes-033/{pid}/{arm}.txt"
            path = target / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(text.encode("utf-8"))
            variants[arm] = relative
        probes.append({"id": pid, "population": f"row-{row}" if row not in ("unmeasured", "1797") else row,
                       "source": f"#1646 row {row}" if row != "1797" else "#1797",
                       "note": note, "variants": variants})
    manifest = {
        "schema_version": 1,
        "source_commit": run_c["source_commit"],
        "target_model": run_c["target_model"],
        "baseline": "current",
        "population": run_c["population"],
        "selection": ("Population: the 0.30 run C population (payload 42454067e), arms current and infix only, "
                      "byte-identical, as a reproduction control against runs A-C. Probes: #1646 rows 1-36 and the "
                      "never-measured heads/patterns, plus #1797 union candidates."),
        "comparison": ("Every probe's 'current' arm is the shipped 0.30 spelling in a complete module accepted by the "
                       "0.30.0 compiler and the tool commit's compiler; other arms change only the spelling under test."),
        "semantic_status": "Alternative arms are token-measurement text only, not compiler-accepted syntax.",
        "samples": [{**{k: s[k] for k in ("id", "population", "source")},
                     "variants": {a: s["variants"][a] for a in ("current", "infix")}} for s in run_c["samples"]],
        "probes": probes,
    }
    (target / "manifest.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"{len(probes)} probes, {sum(len(p['variants']) for p in probes)} probe payloads")


if __name__ == "__main__":
    main()
