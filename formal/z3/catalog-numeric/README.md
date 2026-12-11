# Z3 model: catalog numeric code

SMT models of how the catalog normalizes metric values, computes the percent
change between a result and its baseline, and picks the bootstrap
confidence-interval indices. Each check encodes the code's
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
| `Config.Validate` | `CALC_PVALUES_USING_X_SAMPLES >= 1`, `0 < CONFIDENCE_LEVEL < 1` |
| `CalculateStatisticsService.CalculateConfidenceIntervalIndices` | `lower = min(floor((1 - c) / 2 * N), (N - 1) / 2)`, `upper = N - 1 - lower`, with `c = (decimal)CONFIDENCE_LEVEL` |

Metric values are exact reals and unrestricted: results and baselines may fall
outside the metric definition's `[min, max]`, which the catalog allows.

## Results

### Percent change

The property: the percent change has the same sign as the change in
normalized score, so a better result never shows as a regression and a worse
one never shows as an improvement.

| Check | Divisor | Values | Result |
| --- | --- | --- | --- |
| `normalize_in_range` | `\|nb\|` | within `[min, max]` | PASS |
| `normalize_out_of_range` | `\|nb\|` | unrestricted | PASS |
| `normalize_signed_divisor` | `nb` (before #200) | unrestricted | COUNTEREXAMPLE: `min=0 max=1 baseline=-1 result=0` shows `-100%` for an improvement |

### Confidence-interval indices

The property: both indices are inside the bootstrap list, `lower <= upper`, and
both tails trim the same number of samples.

| Check | Code | Result |
| --- | --- | --- |
| `ci_indices` | After #201, any validated config | PASS |
| `ci_indices_exact_percentile` | After #201: the midpoint cap never binds for `0 < c < 1`, so `lower` is the exact `floor(alpha / 2 * N)` percentile | PASS |
| `ci_prefix_config_bounds` | Before #201, no validation | COUNTEREXAMPLE: `CONFIDENCE_LEVEL=0 N=4` gives `lower=2 > upper=1` |
| `ci_prefix_float_symmetry` | Before #201, double arithmetic | COUNTEREXAMPLE: `CONFIDENCE_LEVEL=0.5032 N=10000` trims 2484 below and 2483 above |

### Pre-fix checks

Z3 found [#189](https://github.com/microsoft/experiment-catalog/issues/189)
and [#190](https://github.com/microsoft/experiment-catalog/issues/190) with
these models; [#200](https://github.com/microsoft/experiment-catalog/pull/200)
and [#201](https://github.com/microsoft/experiment-catalog/pull/201) fixed
them. `normalize_signed_divisor` and the `ci_prefix_*` checks keep the pre-fix
formulas. They must keep reporting `COUNTEREXAMPLE`, which shows each property
is strong enough to catch the original bug.

## Fidelity notes and limits

- C# `decimal` and JavaScript doubles are modelled as exact reals. Their
  rounding cannot change the sign of a quotient whose numerator and divisor
  are computed separately, and sign is all the property depends on.
- `ci_indices` lets the decimal `c` range over the closed `[0, 1]`, because
  converting a valid double such as `0.9999999999999999` or `1e-30` to
  `decimal` rounds it to exactly 1 or 0. Without the `(N - 1) / 2` cap, Z3
  finds `c=0 N=2`, which inverts the interval.
- `ci_prefix_float_symmetry` models the pre-#201 `decimal`-to-`double`
  conversion as a correctly rounded division of two exact doubles, as .NET
  does. It re-derives a known witness so CI stays fast; the witnesses
  `0.5032/10000`, `0.1645/176000`, and `0.487/618000` were confirmed in .NET 10.
- The percent-change model stops at the sign of the change. It does not model how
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
  changed. Check whether the change affects normalization, the percent-change
  formula, config validation, or the confidence-interval indices. If it does,
  update `model.py` and `expected.txt` to match first. Then run
  `python3 fingerprint.py --update`, rerun `./run.sh --check`, and commit
  `code.fingerprint`. Refresh the fingerprint alone only when the change cannot
  affect the modelled arithmetic (for example a rename or comment), and say
  why in the PR description.

The agent skill
[`catalog-numeric-z3`](../../../.agents/skills/catalog-numeric-z3/SKILL.md)
walks through these steps.

To add a check, add a `check_<name>` function to `CHECKS` in `model.py` and an
`expected.txt` entry. If it covers more code, add it to `MODELLED` in
`fingerprint.py`.
