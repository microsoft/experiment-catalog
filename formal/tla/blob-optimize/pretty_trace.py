#!/usr/bin/env python3
"""Condense a TLC counterexample (stdin) into one line per step."""
import re
import sys

text = sys.stdin.read()
m = re.search(r"Error: (Invariant \w+ is violated)", text)
if not m:
    print("no counterexample in input")
    sys.exit(0)
print(m.group(1))

states = re.split(r"\nState \d+: ", text)[1:]
rows = []
for s in states:
    header, _, body = s.partition("\n")
    act = re.match(r"<(\w+)(\([^)]*\))?", header)
    action = "Init" if header.startswith("<Initial") else act.group(1) + (act.group(2) or "")
    action = action.replace('"', "")
    var = lambda n: (re.search(rf"/\\ {n} = (.*)", body) or [None, ""])[1].strip()
    exists, content = var("exists"), var("content")
    src_e = "TRUE" in re.search(r"src \|-> (\w+)", exists).group(1)
    opt_e = "TRUE" in re.search(r"opt \|-> (\w+)", exists).group(1)
    src = re.search(r'src \|-> (<<[^>]*>>)', content).group(1).replace('"', "")
    opt = re.search(r'opt \|-> (<<[^>]*>>)', content).group(1).replace('"', "")
    rows.append((
        action,
        src if src_e else "(deleted)",
        opt if opt_e else "(none)",
        var("wpc").replace('"', "") or "-",
        var("acked").replace('"', ""),
    ))

hdr = ("step", "action", "src (experiment.jsonl)", "opt (-optimizing.jsonl)", "writers", "acked")
widths = [max(len(str(x)) for x in col) for col in zip(hdr, *[(i + 1, *r) for i, r in enumerate(rows)])]
fmt = "  ".join(f"{{:<{w}}}" for w in widths)
print(fmt.format(*hdr))
for i, r in enumerate(rows):
    print(fmt.format(i + 1, *r))
