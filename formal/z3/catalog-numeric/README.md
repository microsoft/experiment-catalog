# Z3 model: metric normalization and percent change

An SMT model of how the catalog normalizes metric values and computes the
percent change between a result and its baseline. Each check encodes the code's
arithmetic and asks [Z3](https://github.com/Z3Prover/z3) for an input that
breaks a property. A check reports `PASS` when Z3 proves the property (the
negation is unsatisfiable) and `COUNTEREXAMPLE` with a concrete witness when it
is not. TLA+ fits concurrency; this is pure arithmetic, so an SMT solver is the
right tool.

## Run

Requires Python 3.10+. `run.sh` creates `.tools/venv` (gitignored) and installs
`z3-solver` pinned by version and hash from `requirements.txt`.

```bash
make formal          # CI gate, from the repo root (TLA+ and Z3)
./run.sh             # every check with its witness (~1 s)
./run.sh normalize_signed_divisor
```

## What is modelled

| Code | Semantics encoded |
| --- | --- |
| `MetricDefinition.TryNormalize` | `(v - min) / (max - min)`, or `(min - v) / (min - max)` for reversed definitions |
| `ComparisonTableMetric.svelte` `difp` | `(nr - nb) / Math.abs(nb)`, shown as a red or green percentage |
| `PercentImprovement.Evaluate` | Same formula, compared against the required improvement |

Values are exact reals and unrestricted: results and baselines may fall
outside the metric definition's `[min, max]`, which the catalog allows.

## Results

The property: the percent change has the same sign as the change in
normalized score, so a better result never shows as a regression and a worse
one never shows as an improvement.

| Check | Divisor | Values | Result |
| --- | --- | --- | --- |
| `normalize_in_range` | `\|nb\|` | within `[min, max]` | PASS |
| `normalize_out_of_range` | `\|nb\|` | unrestricted | PASS |
| `normalize_signed_divisor` | `nb` (before #200) | unrestricted | COUNTEREXAMPLE: `min=0 max=1 baseline=-1 result=0` shows `-100%` for an improvement |

`normalize_signed_divisor` is the formula before
[#200](https://github.com/microsoft/experiment-catalog/pull/200) fixed
[#189](https://github.com/microsoft/experiment-catalog/issues/189). Z3 found
that bug with it. It stays in the suite and must keep reporting
`COUNTEREXAMPLE`, which shows the property is strong enough to catch the bug.

## Fidelity notes and limits

- C# `decimal` and JavaScript doubles are modelled as exact reals. Their
  rounding cannot change the sign of a quotient whose numerator and divisor
  are computed separately, and sign is all the property depends on.
- The model stops at the sign of the change. It does not model how
  `lower-is-better` tags swap the red and green colors, the `requiredImprovement`
  threshold in `PercentImprovement`, or how a zero baseline is displayed (both
  call sites skip it).

## CI

The `Harness CI` workflow runs `make ci`, which includes `make formal` and calls `./run.sh --check`. It fails when:

1. **A check's result differs from `expected.txt`.** If a `PASS` check starts
   reporting `COUNTEREXAMPLE`, the change reintroduced a direction bug.
2. **The modelled code changed.** `fingerprint.py` hashes the members in its
   `MODELLED` table (whitespace-insensitive) and compares them with
   `code.fingerprint`.

### When CI fails

- Result mismatch: run `./run.sh <check>` to see the witness. Fix the code, or
  update `model.py` and `expected.txt` if the semantics intentionally changed.
- Fingerprint mismatch: a conservative signal, not proof the arithmetic
  changed. Check whether the change affects normalization or the
  percent-change formula. If it does, update `model.py` and `expected.txt` to
  match first. Then run `python3 fingerprint.py --update`, rerun
  `./run.sh --check`, and commit `code.fingerprint`. Refresh the fingerprint
  alone only when the change cannot affect the modelled arithmetic (for
  example a rename or comment), and say why in the PR description.

The agent skill
[`catalog-numeric-z3`](../../../.agents/skills/catalog-numeric-z3/SKILL.md)
walks through these steps.

To add a check, add a `check_<name>` function to `CHECKS` in `model.py` and an
`expected.txt` entry. If it covers more code, add it to `MODELLED` in
`fingerprint.py`.
