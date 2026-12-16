#!/usr/bin/env python3
"""Z3 model of metric normalization and the percent change built on it.

Each check encodes the semantics of one C# (or UI) expression and asks Z3 for
an input that breaks a property. A check prints PASS when the property is
proved (the negation is unsatisfiable) and COUNTEREXAMPLE with the witness when
Z3 finds one.

  python3 model.py                  # run every check
  python3 model.py <check>          # run one check
"""

import sys

from z3 import (
    If,
    Reals,
    Solver,
    sat,
    unsat,
)


def verdict(solver: Solver, show):
    """Return ("PASS", None) when unsat, ("COUNTEREXAMPLE", witness) when sat."""
    result = solver.check()
    if result == unsat:
        return "PASS", None
    if result == sat:
        return "COUNTEREXAMPLE", show(solver.model())
    return "ERROR", str(result)


def fmt(model, value):
    v = model.eval(value, model_completion=True)
    if v.sort().name() == "Real":
        return v.as_decimal(6).rstrip("?")
    return str(v)


# --- MetricDefinition.TryNormalize + percent change -------------------------
#
# TryNormalize (catalog/models/MetricDefinition.cs):
#   Max > Min: normalized = (value - Min) / (Max - Min)
#   Min > Max: normalized = (Min - value) / (Min - Max)
# Percent change, in the UI `difp` (ui/src/lib/ComparisonTableMetric.svelte,
# shown as +x% green / -x% red) and in catalog/policies/PercentImprovement.cs:
#   change = (result.normalized - baseline.normalized) / |baseline.normalized|
#
# Exact-real property: the sign of the change matches the sign of (nr - nb),
# that is, the percentage points the same way as the normalized score. This
# does not model decimal rounding/overflow or JavaScript number conversion.
# normalize_signed_divisor keeps the pre-#200 divisor (no |.|) so the model
# shows it still detects #189.


def normalize(value, mn, mx):
    return If(mx > mn, (value - mn) / (mx - mn), (mn - value) / (mn - mx))


def sign(x):
    return If(x > 0, 1, If(x < 0, -1, 0))


def difp_setup(
    in_range: bool,
    divisor_abs: bool = True,
    pin_unit_bounds: bool = False,
):
    mn, mx, b, r = Reals("min max baseline result")
    nb, nr = normalize(b, mn, mx), normalize(r, mn, mx)
    s = Solver()
    s.add(mn != mx, nb != 0)
    if in_range:
        lo, hi = If(mn < mx, mn, mx), If(mn < mx, mx, mn)
        s.add(lo <= b, b <= hi, lo <= r, r <= hi)
    elif pin_unit_bounds:
        # Keep the pre-fix witness small and easy to recognize.
        s.add(mn == 0, mx == 1)
    den = If(nb < 0, -nb, nb) if divisor_abs else nb
    change = (nr - nb) / den
    s.add(sign(change) != sign(nr - nb))

    def show(m):
        return (
            f"min={fmt(m, mn)} max={fmt(m, mx)} baseline={fmt(m, b)} result={fmt(m, r)} "
            f"-> normalized {fmt(m, nb)} -> {fmt(m, nr)}, change={fmt(m, change)}"
        )

    return s, show


def check_normalize_in_range():
    return verdict(*difp_setup(in_range=True))


def check_normalize_out_of_range():
    return verdict(*difp_setup(in_range=False))


def check_normalize_signed_divisor():
    return verdict(
        *difp_setup(in_range=False, divisor_abs=False, pin_unit_bounds=True)
    )


CHECKS = {
    "normalize_in_range": check_normalize_in_range,
    "normalize_out_of_range": check_normalize_out_of_range,
    "normalize_signed_divisor": check_normalize_signed_divisor,
}


def main() -> int:
    args = sys.argv[1:]
    names = args or list(CHECKS)
    for name in names:
        if name not in CHECKS:
            print(f"unknown check: {name}", file=sys.stderr)
            return 2
        status, witness = CHECKS[name]()
        print(f"{name} {status}" + (f"  {witness}" if witness else ""))
    return 0


if __name__ == "__main__":
    sys.exit(main())
