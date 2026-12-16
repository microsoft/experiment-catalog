#!/usr/bin/env python3
"""Fingerprint the C# code that ReduceOrder.tla and TagFilter.tla model.

The hash covers the listed source verbatim, including whitespace and comments.
Formatting changes conservatively require review too.

  python3 fingerprint.py           # print per-member hashes
  python3 fingerprint.py --check   # compare with code.fingerprint (CI)
  python3 fingerprint.py --update  # rewrite code.fingerprint after reviewing the model
"""
import hashlib
import re
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
FINGERPRINT = HERE / "code.fingerprint"

# (file, member name or None for the whole file)
MODELLED = [
    ("catalog/models/Experiment.cs", "TryReduceAsCost"),
    ("catalog/models/Experiment.cs", "TryReduceAsCount"),
    ("catalog/models/Experiment.cs", "TryReduceAsAccuracy"),
    ("catalog/models/Experiment.cs", "TryReduceAsPrecision"),
    ("catalog/models/Experiment.cs", "TryReduceAsRecall"),
    ("catalog/models/Experiment.cs", "TryReduceAsF1"),
    ("catalog/models/Experiment.cs", "ReduceAsAverage"),
    ("catalog/models/Experiment.cs", "IsClassificationOrRetrieval"),
    ("catalog/models/Experiment.cs", "namesIndicatingClassification"),
    ("catalog/models/Experiment.cs", "ResolveAggregateFunction"),
    ("catalog/models/Experiment.cs", "Reduce"),
    ("catalog/services/AggregateFunctionValidator.cs", None),
    ("catalog/models/Experiment.cs", "Filter"),
    ("catalog/controllers/ResultsController.cs", "Add"),
    ("catalog/models/AddResultRequest.cs", None),
]


def skip_non_code(source: str, i: int, name: str, path: str) -> int:
    if source.startswith("//", i):
        end = source.find("\n", i + 2)
        return len(source) if end < 0 else end
    if source.startswith("/*", i):
        end = source.find("*/", i + 2)
        if end < 0:
            sys.exit(f"{path}: unterminated block comment in {name}")
        return end + 2
    if source[i] in "\"'":
        quote = source[i]
        verbatim = quote == '"' and i > 0 and source[i - 1] == "@"
        i += 1
        while i < len(source):
            if verbatim and source.startswith('""', i):
                i += 2
            elif source[i] == quote:
                return i + 1
            elif not verbatim and source[i] == "\\":
                i += 2
            else:
                i += 1
        sys.exit(f"{path}: unterminated literal in {name}")
    return i


def declaration_end(source: str, start: int, name: str, path: str) -> int:
    i = start
    depth = 0
    while i < len(source):
        skipped = skip_non_code(source, i, name, path)
        if skipped != i:
            i = skipped
            continue
        if source[i] in "([{":
            depth += 1
        elif source[i] in ")]}":
            depth -= 1
            if depth < 0:
                break
        elif source[i] == ";" and depth == 0:
            return i + 1
        i += 1
    sys.exit(f"{path}: unterminated declaration in {name}")


def member_body(source: str, name: str, path: str) -> str:
    sig = re.compile(r"^[ \t]*(?:\[[^\n]*\]\s*)*(?:public|private|protected|internal)[^\n;=]*\b" + re.escape(name) + r"\s*\(", re.M)
    matches = list(sig.finditer(source))
    if len(matches) != 1:
        sys.exit(f"{path}: expected exactly one declaration of {name}, found {len(matches)}")
    start = matches[0].start()
    i = matches[0].end()
    parens = 1
    while i < len(source) and parens:
        skipped = skip_non_code(source, i, name, path)
        if skipped != i:
            i = skipped
            continue
        if source[i] == "(":
            parens += 1
        elif source[i] == ")":
            parens -= 1
        i += 1
    while i < len(source):
        skipped = skip_non_code(source, i, name, path)
        if skipped != i:
            i = skipped
        elif source.startswith("=>", i):
            return source[start:declaration_end(source, i + 2, name, path)]
        elif source[i] == "{":
            break
        elif source[i] == ";":
            sys.exit(f"{path}: missing method body in {name}")
        else:
            i += 1
    depth, n = 0, len(source)
    while i < n:
        skipped = skip_non_code(source, i, name, path)
        if skipped != i:
            i = skipped
            continue
        c = source[i]
        if c == "{":
            depth += 1
        elif c == "}":
            depth -= 1
            if depth == 0:
                return source[start : i + 1]
        i += 1
    sys.exit(f"{path}: unbalanced braces in {name}")


def field_body(source: str, name: str, path: str) -> str:
    sig = re.compile(r"^[ \t]*(?:public|private|protected|internal)[^\n;=]*\b" + re.escape(name) + r"\s*=", re.M)
    matches = list(sig.finditer(source))
    if len(matches) != 1:
        sys.exit(f"{path}: expected exactly one declaration of {name}, found {len(matches)}")
    match = matches[0]
    return source[match.start():declaration_end(source, match.end(), name, path)]


def compute() -> dict[str, str]:
    out = {}
    for path, member in MODELLED:
        text = (ROOT / path).read_bytes().decode("utf-8")
        if member == "namesIndicatingClassification":
            text = field_body(text, member, path)
        elif member:
            text = member_body(text, member, path)
        key = f"{path}#{member}" if member else path
        out[key] = hashlib.sha256(text.encode("utf-8")).hexdigest()[:16]
    return out


def render(hashes: dict[str, str]) -> str:
    lines = ["# Generated by fingerprint.py --update. Do not edit by hand."]
    lines += [f"{h}  {k}" for k, h in hashes.items()]
    return "\n".join(lines) + "\n"


def main() -> int:
    hashes = compute()
    mode = sys.argv[1] if len(sys.argv) > 1 else ""
    if mode == "--update":
        FINGERPRINT.write_text(render(hashes))
        print(f"wrote {FINGERPRINT.relative_to(ROOT)}")
        return 0
    if mode == "--check":
        stored = {}
        if FINGERPRINT.exists():
            for line in FINGERPRINT.read_text().splitlines():
                if line and not line.startswith("#"):
                    h, k = line.split(None, 1)
                    stored[k] = h
        changed = [k for k in hashes if stored.get(k) != hashes[k]]
        changed += [k for k in stored if k not in hashes]
        if not changed:
            print("modelled code fingerprint: ok")
            return 0
        print("Modelled code changed since ReduceOrder.tla or TagFilter.tla was last reviewed:")
        for k in changed:
            print(f"  - {k}")
        print("Update the model if the contract changed, then run:")
        print("  python3 formal/tla/reduce-filter/fingerprint.py --update")
        return 1
    print(render(hashes), end="")
    return 0


if __name__ == "__main__":
    sys.exit(main())
