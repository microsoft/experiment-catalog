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


def var(body: str, name: str) -> str:
    found = re.search(rf"/\\ {name} = (.*?)(?=\n/\\ |\Z)", body, re.S)
    return re.sub(r"\s+", " ", found.group(1)).strip() if found else ""


def field(value: str, name: str) -> str:
    found = re.search(rf"{name} \|-> (<<[^>]*>>|\{{[^}}]*\}}|\"?\w+\"?)", value)
    return found.group(1).replace('"', "") if found else "?"


rows = []
for s in re.split(r"\nState \d+: ", text)[1:]:
    header, _, body = s.partition("\n")
    body = body.split("\n\n")[0]
    act = re.match(r"<(\w+)", header)
    action = "Init" if header.startswith("<Initial") else act.group(1)
    src, ctl, pc = var(body, "src"), var(body, "ctl"), var(body, "pc")
    data = field(src, "data") if field(src, "ex") == "TRUE" else "(deleted)"
    lease = field(src, "lease")
    phase = field(ctl, "phase") if field(ctl, "ex") == "TRUE" else "-"
    rb = [str(i + 1) for i, ex in enumerate(re.findall(r"ex \|-> (\w+)", var(body, "rb"))) if ex == "TRUE"]
    rows.append((
        action,
        data,
        "-" if lease == "0" else lease,
        phase,
        "-" if field(ctl, "owner") == "0" else field(ctl, "owner"),
        field(ctl, "lids"),
        field(ctl, "rec"),
        field(ctl, "retired"),
        ",".join(rb) or "-",
        re.sub(r"[\[\]\"]", "", pc).replace(" |-> ", "=") or "-",
        re.sub(r"[\[\]\"]", "", var(body, "wpc")).replace(" |-> ", "=") or "-",
    ))

hdr = ("step", "action", "src data", "lease", "phase", "owner", "LeaseIds",
       "rec", "retired", "copies", "compactors", "writers")
widths = [max(len(str(x)) for x in col) for col in zip(hdr, *[(i + 1, *r) for i, r in enumerate(rows)])]
fmt = "  ".join(f"{{:<{w}}}" for w in widths)
print(fmt.format(*hdr))
for i, r in enumerate(rows):
    print(fmt.format(i + 1, *r))
