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
| `MetricDefinition.TryNormalize` | `(v - min) / (max - min)`, or `(min - v) / (min - max)` when `min > max` |
| `ComparisonTableMetric.svelte` `difp` | `(nr - nb) / Math.abs(nb)`, shown as a red or green percentage |
| `PercentImprovement.Evaluate` | Same formula, compared against the required improvement |

The model uses exact reals. The out-of-range check leaves the bounds symbolic
and distinct, and places no restrictions on result or baseline values. The
catalog accepts values outside the configured endpoints. A reversed definition
(`min > max`) is also supported and maps larger raw values to lower normalized
scores. Missing or equal endpoints do not produce a normalized score.

## Results

The property: the percent change has the same sign as the change in
normalized score, so a better result never shows as a regression and a worse
one never shows as an improvement.

| Check | Divisor | Values | Result |
| --- | --- | --- | --- |
| `normalize_in_range` | `\|nb\|` | within the interval between distinct endpoints; nonzero normalized baseline | PASS |
| `normalize_out_of_range` | `\|nb\|` | any distinct endpoints; unrestricted values; nonzero normalized baseline | PASS |
| `normalize_signed_divisor` | `nb` (before #200) | unit endpoints; unrestricted values | COUNTEREXAMPLE: `min=0 max=1 baseline=-1 result=0` shows `-100%` for an improvement |

`normalize_signed_divisor` is the formula before
[#200](https://github.com/microsoft/experiment-catalog/pull/200) fixed
[#189](https://github.com/microsoft/experiment-catalog/issues/189). Z3 found
that bug with it. It stays in the suite and must keep reporting
`COUNTEREXAMPLE`, which shows the property is strong enough to catch the bug.

## Fidelity notes and limits

- `PASS` proves the algebraic sign property over exact reals; it does not prove
  that finite-precision C# `decimal` or JavaScript `number` arithmetic always
  preserves a nonzero sign. For example, with `min=0`, `max=1e-28`, baseline
  `2`, and result `2.0000000000000000000000000001`, C# normalizes the values
  to `20000000000000000000000000000` and
  `20000000000000000000000000001`, but their decimal percent change rounds to
  zero. JavaScript also parses those two normalized JSON numbers to the same
  `number`, so the UI calculation sees a zero numerator. This is a low-level
  decimal witness; the Results API parses submitted numeric metrics through
  `double` before casting them to `decimal`, so that exact input pair is not
  preserved by the normal HTTP ingestion path.
- The model stops at the sign of the algebraic change. It does not model
  decimal overflow/rounding, JSON-to-JavaScript precision loss, the
  `lower-is-better` tag's color inversion, or the policy's required-improvement
  threshold.
- A zero normalized baseline is skipped by `PercentImprovement.Evaluate`. The
  UI does not skip it: division yields `NaN` for a zero change or an infinity
  for a nonzero change, and the component displays those cases separately.
  Infinity coloring follows the change sign, with the `lower-is-better` tag
  reversing that color.

## CI

The `Harness CI` workflow runs `make ci`, which includes `make formal` and calls `./run.sh --check`. It fails when:

1. **Fingerprint extraction regression tests fail.** They verify that block
   comments containing braces cannot hide later arithmetic changes from the gate.
2. **A check's result differs from `expected.txt`.** If a `PASS` check starts
   reporting `COUNTEREXAMPLE`, the change reintroduced a direction bug.
3. **The modelled code changed.** `fingerprint.py` hashes the members in its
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
