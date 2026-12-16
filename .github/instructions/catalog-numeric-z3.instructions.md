---
applyTo: "catalog/models/MetricDefinition.cs,catalog/policies/PercentImprovement.cs,ui/src/lib/ComparisonTableMetric.svelte,formal/z3/catalog-numeric/**"
---

# Metric normalization is formally modelled

`formal/z3/catalog-numeric/model.py` is a Z3 model of metric normalization and
the exact-real algebraic percent change computed from it. It does not prove
finite-precision decimal or JavaScript-number behavior. `make formal` (part of
`make ci`) checks it in CI. Authors follow the `catalog-numeric-z3` skill
(`.agents/skills/catalog-numeric-z3/SKILL.md`) to bring the model back in line.

Code review must flag a pull request that changes any of these without a matching
update to `model.py`, `expected.txt`, or an explanation in the PR description:

- `MetricDefinition.TryNormalize`
- The `difp` calculation in `ui/src/lib/ComparisonTableMetric.svelte`
- The improvement calculation in `PercentImprovement.Evaluate`

Also flag:

- `formal/z3/catalog-numeric/code.fingerprint` updated while the arithmetic
  changed but `model.py` did not. A fingerprint refresh alone means the author
  asserts the model is still accurate; ask them to say why.
- Any `expected.txt` change. `normalize_signed_divisor` must stay
  `COUNTEREXAMPLE`, and the other checks must stay `PASS`.
- New code that computes a percent change from normalized metric values outside
  the members above, because the model will not cover it.
