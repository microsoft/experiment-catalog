#!/usr/bin/env python3
"""Z3 models of metric normalization, percent change, and confidence-interval indices.

Each check encodes the semantics of one C# (or UI) expression and asks Z3 for
an input that breaks a property. A check prints PASS when the property is
proved (the negation is unsatisfiable) and COUNTEREXAMPLE with the witness when
Z3 finds one.

  python3 model.py                  # run every check
  python3 model.py <check>          # run one check
"""

import sys

from z3 import (
    BitVec,
    BitVecSort,
    BitVecVal,
    Float64,
    FPVal,
    Int,
    Or,
    RNE,
    RTN,
    RTP,
    RTZ,
    SolverFor,
    ToInt,
    fpDiv,
    fpMul,
    fpRoundToIntegral,
    fpSignedToFP,
    fpToSBV,
    If,
    Real,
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


# --- CalculateStatisticsService.CalculateConfidenceIntervalIndices -----------
#
# After #201 (fix for #190):
#   Config.Validate: CALC_PVALUES_USING_X_SAMPLES >= 1, 0 < CONFIDENCE_LEVEL < 1
#   c = (decimal)CONFIDENCE_LEVEL           (a double; may round to 0 or 1)
#   tail = (1 - c) / 2
#   lower = Math.Min((int)decimal.Floor(tail * N), (N - 1) / 2)
#   upper = N - 1 - lower
#
# Before #201:
#   no validation; lower = (int)Math.Floor((double)(alpha / 2) * N),
#   upper = (int)Math.Ceiling((double)(1 - alpha / 2) * N) - 1, both clamped.
#
# Properties: indices are inside the list, lower <= upper, and both tails trim
# the same number of samples (lower == N - 1 - upper).


def ci_bad(lower, upper, n):
    return Or(lower < 0, upper > n - 1, lower > upper, lower != n - 1 - upper)


def check_ci_indices():
    # Validated config. The double-to-decimal cast can round a valid level to
    # exactly 0 or 1, so the decimal c ranges over the closed interval [0, 1].
    c = Real("c")
    n = Int("N")
    tail = (1 - c) / 2
    half = (n - 1) / 2  # Z3 Int division floors, like C# for n >= 1
    lower = If(ToInt(tail * n) <= half, ToInt(tail * n), half)
    upper = n - 1 - lower
    s = Solver()
    s.add(n >= 1, c >= 0, c <= 1, ci_bad(lower, upper, n))
    return verdict(s, lambda m: f"c={fmt(m, c)} N={m[n]}")


def check_ci_indices_exact_percentile():
    # For 0 < c < 1 in exact arithmetic the midpoint cap never binds, so the
    # lower index is the textbook floor(alpha / 2 * N) percentile.
    c = Real("c")
    n = Int("N")
    raw = ToInt((1 - c) / 2 * n)
    s = Solver()
    s.add(n >= 1, c > 0, c < 1, raw > (n - 1) / 2)
    return verdict(s, lambda m: f"c={fmt(m, c)} N={m[n]} raw={m.eval(raw)}")


def clamp(i, n):
    i = If(i < n - 1, i, n - 1)
    return If(i > 0, i, 0)


def check_ci_prefix_config_bounds():
    # Pre-#201: any CONFIDENCE_LEVEL and N. N <= 0 throws (empty or negative
    # list); a level <= 0 returns an inverted interval.
    conf = Real("conf")
    n = Int("N")
    a = (1 - conf) / 2
    lower = clamp(ToInt(a * n), n)
    upper = clamp(-ToInt(-((1 - a) * n)) - 1, n)
    s = Solver()
    s.add(n >= 1, n <= 10000, lower > upper)
    return verdict(
        s,
        lambda m: f"CONFIDENCE_LEVEL={fmt(m, conf)} N={m[n]} -> lower={fmt(m, lower)} > upper={fmt(m, upper)}",
    )


DBL = Float64()


def check_ci_prefix_float_symmetry():
    # Pre-#201 double arithmetic. (double)(decimal k / 10^4) is a correctly
    # rounded division of two exact doubles, as in .NET.
    def to_fp(bv):
        return fpSignedToFP(RNE(), bv, DBL)

    k = BitVec("k", 32)
    n = BitVecVal(10000, 32)
    den = FPVal(100000.0, DBL)
    d_lo = fpDiv(RNE(), to_fp(5 * (10000 - k)), den)
    d_hi = fpDiv(RNE(), to_fp(5 * (10000 + k)), den)
    nf = to_fp(n)
    lower = fpToSBV(
        RTZ(), fpRoundToIntegral(RTN(), fpMul(RNE(), d_lo, nf)), BitVecSort(32)
    )
    upper = (
        fpToSBV(RTZ(), fpRoundToIntegral(RTP(), fpMul(RNE(), d_hi, nf)), BitVecSort(32))
        - 1
    )
    s = SolverFor("QF_FPBV")
    s.add(k == 5032, lower != n - 1 - upper)
    return verdict(
        s,
        lambda m: f"CONFIDENCE_LEVEL=0.5032 N=10000 -> lower={m.eval(lower)} upper={m.eval(upper)}: "
        f"{m.eval(lower)} trimmed below, {10000 - 1 - m.eval(upper).as_long()} above",
    )


CHECKS = {
    "normalize_in_range": check_normalize_in_range,
    "normalize_out_of_range": check_normalize_out_of_range,
    "normalize_signed_divisor": check_normalize_signed_divisor,
    "ci_indices": check_ci_indices,
    "ci_indices_exact_percentile": check_ci_indices_exact_percentile,
    "ci_prefix_config_bounds": check_ci_prefix_config_bounds,
    "ci_prefix_float_symmetry": check_ci_prefix_float_symmetry,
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
