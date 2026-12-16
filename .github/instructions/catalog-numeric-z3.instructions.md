---
applyTo: "catalog/models/MetricDefinition.cs,catalog/policies/PercentImprovement.cs,ui/src/lib/ComparisonTableMetric.svelte,catalog/services/CalculateStatisticsService.cs,catalog/config/Config.cs,formal/z3/catalog-numeric/**"
---

# Catalog numeric code is formally modelled

`formal/z3/catalog-numeric/model.py` is a Z3 model of metric normalization,
the exact-real algebraic percent change computed from it, and confidence-interval
indices. It does not prove finite-precision decimal or JavaScript
number behavior. `make formal` (part of `make ci`) checks it in CI. Authors
follow the `catalog-numeric-z3` skill
(`.agents/skills/catalog-numeric-z3/SKILL.md`) to bring the model back in line.

Code review must flag a pull request that changes any of these without a matching
update to `model.py`, `expected.txt`, or an explanation in the PR description:

- `MetricDefinition.TryNormalize`
- The `difp` calculation in `ui/src/lib/ComparisonTableMetric.svelte`
- The improvement calculation in `PercentImprovement.Evaluate`
- `CalculateStatisticsService.CalculateConfidenceIntervalIndices`, or how
  `CalculateConfidenceIntervalAsync` calls it
- Validation of `CONFIDENCE_LEVEL` or `CALC_PVALUES_USING_X_SAMPLES` in `Config.Validate`

Also flag:

- `formal/z3/catalog-numeric/code.fingerprint` updated while the arithmetic
  changed but `model.py` did not. A fingerprint refresh alone means the author
  asserts the model is still accurate; ask them to say why.
- Any `expected.txt` change. `normalize_signed_divisor` and the `ci_prefix_*`
  checks must stay `COUNTEREXAMPLE`, and the other checks must stay `PASS`.
- New code that computes a percent change from normalized metric values, or
  percentile indices, outside the members above, because the model will not
  cover it.
