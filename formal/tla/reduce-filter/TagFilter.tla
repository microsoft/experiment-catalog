----------------------------- MODULE TagFilter -----------------------------
(***************************************************************************)
(* Model of the include/exclude tag logic in Experiment.Filter             *)
(* (catalog/models/Experiment.cs). Filter is a pure predicate per result,  *)
(* so the model has no transitions: TLC enumerates every result shape,     *)
(* every tag-to-ref assignment, and every include/exclude selection as an  *)
(* initial state and checks the invariants on each.                        *)
(*                                                                         *)
(* Results are restricted to shapes ResultsController.Add accepts: a      *)
(* result without annotations must carry a ref and a metrics dictionary,  *)
(* which may be empty. "metrics" records whether the dictionary is        *)
(* nonempty, as used by Filter. The optional                              *)
(* ref-filter boundary (refs parameter) runs before the tag logic and is   *)
(* not modelled.                                                           *)
(*                                                                         *)
(* Legacy = FALSE models the predicate since #196 and #197. Legacy = TRUE  *)
(* models the predicate before them (issues #185 and #186) and is kept as  *)
(* a mutation check showing that the invariants detect those regressions.  *)
(***************************************************************************)
CONSTANTS
    Refs,       \* ground-truth refs
    TagNames,   \* project tags
    NoRef,      \* model value for a result without a ref
    Legacy      \* TRUE: predicate before #196 and #197

VARIABLES r, tagRefs, inc, exc

\* Without annotations Add requires ref, set, and a possibly empty metrics map.
Accepted(res) == res.annots \/ res.ref # NoRef
vars == <<r, tagRefs, inc, exc>>

Init ==
    /\ r \in [ref : Refs \cup {NoRef}, metrics : BOOLEAN, annots : BOOLEAN]
    /\ Accepted(r)
    /\ tagRefs \in [TagNames -> SUBSET Refs]
    /\ inc \in SUBSET TagNames
    /\ exc \in SUBSET TagNames

Next == UNCHANGED vars

Spec == Init /\ [][Next]_vars

RefsOf(T) == UNION {tagRefs[t] : t \in T}

\* Mirrors the Where(...) predicate in Filter, branch for branch.
Keep(res, I, E) ==
    IF I = {} /\ E = {} THEN TRUE
    ELSE IF Legacy THEN
        IF res.annots /\ ~res.metrics THEN TRUE
        ELSE IF res.ref = NoRef THEN FALSE
        ELSE IF res.ref \in RefsOf(E) THEN FALSE
        ELSE IF res.ref \in RefsOf(I) THEN TRUE
        ELSE IF I # {} THEN FALSE
        ELSE TRUE
    ELSE
        IF res.ref = NoRef /\ res.annots /\ ~res.metrics THEN TRUE
        ELSE IF res.ref = NoRef THEN I = {}
        ELSE IF res.ref \in RefsOf(E) THEN FALSE
        ELSE IF res.ref \in RefsOf(I) THEN TRUE
        ELSE IF I # {} THEN FALSE
        ELSE TRUE

-----------------------------------------------------------------------------
\* Properties that hold (sanity).

\* No tags selected: Filter returns every result.
NoTagsIsIdentity == Keep(r, {}, {})

\* A metric result for an excluded ref is dropped even if also included.
ExcludeWinsForMetrics ==
    (r.metrics /\ r.ref \in RefsOf(exc)) => ~Keep(r, inc, exc)

\* Include tags are a union: a metric result is kept iff any tag holds its ref.
IncludeIsUnionForMetrics ==
    (r.metrics /\ r.ref # NoRef /\ exc = {} /\ inc # {})
        => (Keep(r, inc, exc) <=> r.ref \in RefsOf(inc))

\* Tag-filter contracts. Before #196 and #197 the code violated the first
\* three (Legacy = TRUE reproduces this). The last two record the intended
\* behavior for ref-less results stated in those PRs.

\* No result for an excluded ref survives the filter.
ExcludedRefRemoved ==
    r.ref \in RefsOf(exc) => ~Keep(r, inc, exc)

\* With include tags, every result that has a ref and survives is tagged.
IncludeOnlyTagged ==
    (inc # {} /\ r.ref # NoRef /\ Keep(r, inc, exc)) => r.ref \in RefsOf(inc)

\* Excluding tags only removes results whose ref is in those tags.
ExcludeOnlyRemovesTagged ==
    (inc = {} /\ r.ref \notin RefsOf(exc)) => Keep(r, {}, exc)

\* A set-level note (no ref, annotations only) bypasses tag filters.
SetNotesKept ==
    (r.ref = NoRef /\ r.annots /\ ~r.metrics) => Keep(r, inc, exc)

\* A ref-less result with metrics is dropped exactly when include tags apply.
RefLessMetricsOnlyDroppedByInclude ==
    (r.ref = NoRef /\ r.metrics) => (Keep(r, inc, exc) <=> inc = {})

\* Non-vacuity: Add accepts a ref with an empty metrics map and no annotations.
NoEmptyMetricsResult == ~(r.ref # NoRef /\ ~r.metrics /\ ~r.annots)

=============================================================================
