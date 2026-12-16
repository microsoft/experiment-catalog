---
name: catalog-numeric-z3
description: "Check a change to catalog numeric code against the Z3 model in formal/z3/catalog-numeric, and bring the model back in line with the code when it drifts. Use when `make formal` or `make ci` fails on the Z3 step, when the modelled code fingerprint does not match, or before changing MetricDefinition.TryNormalize, PercentImprovement.Evaluate, the difp percent change in ComparisonTableMetric.svelte, CalculateStatisticsService confidence-interval indices, or CONFIDENCE_LEVEL / CALC_PVALUES_USING_X_SAMPLES validation in Config.Validate."
---

# Verify catalog numeric code with Z3

Goal: Keep the Z3 model aligned with the covered C# and Svelte arithmetic.

Success means: Fixed-code checks are `PASS`, pre-fix checks still report their
`COUNTEREXAMPLE`, and reviewed code fingerprints match.

Stop when: `make formal` passes and the PR description says whether the model
changed and why.

`formal/z3/catalog-numeric/model.py` encodes each covered expression as exact
real or integer arithmetic (IEEE doubles for the pre-#201 check) and asks Z3
for an input that breaks an algebraic property. `PASS` means Z3 proved no
counterexample exists for the model; `COUNTEREXAMPLE` prints one. It does not
prove that finite-precision C# `decimal` or JavaScript `number` arithmetic
preserves a nonzero sign: rounding can collapse a tiny quotient or distinct
decimal values. Focused code tests and the README record this limit.
`make ci` runs it.

## The promises

| Check                         | In plain words                                                                                     | Harm when broken                                   |
| ----------------------------- | -------------------------------------------------------------------------------------------------- | -------------------------------------------------- |
| `normalize_in_range`          | For values inside the interval between distinct endpoints, and a nonzero normalized baseline, the exact-real percent change has the normalized-change sign. | A better result is shown red, or a worse green.    |
| `normalize_out_of_range`      | The same holds for unrestricted values and any distinct endpoints, excluding a zero normalized baseline. | Same, for out-of-range metrics.                    |
| `normalize_signed_divisor`    | Pre-#200 formula `(nr - nb) / nb` with unit endpoints. Must stay `COUNTEREXAMPLE` to show the property catches #189. | The property has become too weak to find #189.     |
| `ci_indices`                  | For every validated config, both indices are in the bootstrap list, ordered, and trim equal tails. | Out-of-range index, inverted or lopsided interval. |
| `ci_indices_exact_percentile` | For `0 < c < 1` the midpoint cap never binds, so `lower` is the textbook percentile.               | The cap silently changes the reported interval.    |
| `ci_prefix_config_bounds`     | Pre-#201 code without validation. Must stay `COUNTEREXAMPLE` (`CONFIDENCE_LEVEL=0 N=4`).           | The property has become too weak to find #190.     |
| `ci_prefix_float_symmetry`    | Pre-#201 double formula. Must stay `COUNTEREXAMPLE` (`0.5032`, N=10000 trims 2484 vs 2483).        | The property has become too weak to find #190.     |

## Coverage record

`formal/z3/catalog-numeric/fingerprint.py` (`MODELLED`) hashes each covered
member, ignoring whitespace. `code.fingerprint` holds the hashes at the last sync.

| Code                                                            | Model                                                                                               |
| --------------------------------------------------------------- | --------------------------------------------------------------------------------------------------- |
| `MetricDefinition.TryNormalize`                                 | `normalize`: `(v - min) / (max - min)`, reversed when `min > max`                                   |
| `ComparisonTableMetric.svelte` `difp`                           | `difp_setup`: `(nr - nb) / Math.abs(nb)`                                                            |
| `PercentImprovement.Evaluate`                                   | Same formula as `difp`, skipped when `nb == 0`                                                      |
| `CalculateStatisticsService.CalculateConfidenceIntervalIndices` | `check_ci_indices`: `lower = min(floor((1 - c) / 2 * N), (N - 1) / 2)`, `upper = N - 1 - lower`     |
| `CalculateStatisticsService.CalculateConfidenceIntervalAsync`   | The call passes `bootstrapMeans.Count` and `(decimal)CONFIDENCE_LEVEL`, so `c` ranges over `[0, 1]` |
| `Config.Validate`                                               | `N >= 1`, `0 < CONFIDENCE_LEVEL < 1`, finite                                                        |

## Run

```bash
make formal                                          # gate: results vs expected.txt, then fingerprint
formal/z3/catalog-numeric/run.sh                     # every check with its witness
formal/z3/catalog-numeric/run.sh normalize_signed_divisor
python3 formal/z3/catalog-numeric/fingerprint.py --check
```

## When the check fails

### The fingerprint does not match

A fingerprint mismatch is a conservative signal, not proof that the arithmetic
changed. Running `fingerprint.py --update` alone makes CI pass without checking
the model, so do it only at the end of these steps:

1. Run `fingerprint.py --check` to list the changed members. Read your diff for
   each one next to its row in the coverage record.
2. Decide which case applies:
   - **No effect.** Names, comments, logging, or a refactor that computes the
     same value for every input. Check this against `model.py`, not against
     your intent.
   - **The model no longer describes the code.** The formula, divisor, guard
     (such as `nb != 0`), min/max handling, comparison, index cap, numeric
     type (`decimal` vs `double`), or a validation bound changed. Edit
     `model.py` from the code first, then rerun. Never edit it to whatever
     makes Z3 pass.
   - **The promise changed on purpose.** Change a property only with evidence
     (issue, tests), and give the old and new wording in the PR.
3. Run `make formal` and handle any mismatch as below.
4. Run `python3 formal/z3/catalog-numeric/fingerprint.py --update` and say in
   the PR description which case applied and why.

If the change adds covered code, add it to `MODELLED` and to the coverage record.

### A check result does not match `expected.txt`

Run `formal/z3/catalog-numeric/run.sh <check>` and replay the witness in the
real code (an xUnit test or a scratch console app).

- **The witness cannot happen in the code.** The model is wrong. Fix it and say
  what was wrong. Never weaken a property or restrict inputs to get a `PASS`.
- **The witness reproduces.** It is a bug in the code. Fix the code, or open an
  issue with the witness and record the check against it in `expected.txt`.
- **A pre-fix check now passes.** The property or the pre-fix formula was
  edited. Restore it: these checks show the model can still fail.

### Show that an updated model can still fail

After editing `model.py`, break the new formula in a scratch edit the way a
property guards against (drop `abs`, remove the `(N - 1) / 2` cap, relax a
validation bound), confirm Z3 reports a
`COUNTEREXAMPLE`, then revert.

## Keep in step

`.github/instructions/catalog-numeric-z3.instructions.md` tells code review to
flag a fingerprint refresh without a matching model change or explanation.
