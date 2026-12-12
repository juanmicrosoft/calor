#!/usr/bin/env python3
"""Stub oracle-wire/1 adapter for the runner's unit tests (#1830). No .NET.

Operations: Echo(x) returns x; Concat(a, b); Write(path, text) writes a file;
Throw() reports an error; Crash() exits 7; Hang() sleeps; Garbage() writes a
malformed record; Noise(x) prints unframed text before echoing x; Wrong(x)
returns x + "!".
"""
import os
import sys
import time

RECORD = b"\x1eoracle-wire/1 "
inp = sys.stdin.buffer
out = sys.stdout.buffer


def line():
    data = inp.readline()
    if not data:
        sys.exit(3)
    return data[:-1].decode("ascii")


def value():
    kind, _, arg = line().partition(" ")
    if kind == "s":
        data = inp.read(int(arg) + 1)
        return data[:-1].decode("utf-8")
    if kind == "i":
        return int(arg)
    if kind == "b":
        return arg == "1"
    if kind == "n":
        return None
    if kind == "l":
        return [value() for _ in range(int(arg))]
    raise SystemExit(4)


def encode(v):
    if v is None:
        return b"n\n"
    if v is Ellipsis:
        return b"v\n"
    if isinstance(v, bool):
        return b"b 1\n" if v else b"b 0\n"
    if isinstance(v, int):
        return b"i %d\n" % v
    if isinstance(v, list):
        return b"l %d\n" % len(v) + b"".join(encode(x) for x in v)
    data = v.encode("utf-8")
    return b"s %d\n" % len(data) + data + b"\n"


if line() != "oracle-wire/1":
    sys.exit(2)
while True:
    header = line()
    if header == "end":
        sys.exit(0)
    _, op, argc = header.split(" ")
    args = [value() for _ in range(int(argc))]
    if op == "Crash":
        sys.exit(7)
    if op == "Hang":
        time.sleep(60)
    if op == "Garbage":
        out.write(RECORD + b"ok\nq what\n")
        out.flush()
        continue
    if op == "Throw":
        msg = b"boom"
        out.write(RECORD + b"err %d\n" % len(msg) + msg + b"\n")
        out.flush()
        continue
    if op == "Noise":
        out.write(b"stray output from the code under test\n")
    if op == "Write":
        with open(args[0], "w", encoding="utf-8", newline="") as f:
            f.write(args[1])
        result = Ellipsis
    elif op == "Concat":
        result = args[0] + args[1]
    elif op == "Wrong":
        result = args[0] + "!"
    else:
        result = args[0] if args else Ellipsis
    out.write(RECORD + b"ok\n" + encode(result))
    out.flush()
