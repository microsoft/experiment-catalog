---------------------------- MODULE ReduceOrder ----------------------------
(***************************************************************************)
(* Model of metric aggregation in one compare or meaningful-tags request:  *)
(* Experiment.Reduce, ResolveAggregateFunction, and AggregateFunction-     *)
(* Validator (catalog/models/Experiment.cs, catalog/services/).            *)
(*                                                                         *)
(* One request loads the project's metric definitions into one dictionary  *)
(* and hands it to every Experiment it aggregates: the project baseline,   *)
(* the experiment baseline, an optional comparison target, every set, and  *)
(* every ref. A "group" is any unit Reduce aggregates in one call. TLC     *)
(* tries every assignment of value shapes to groups and every order in     *)
(* which the groups are reduced.                                           *)
(*                                                                         *)
(* Legacy = FALSE models the code since #195: Reduce resolves the function *)
(* locally from the stored definition and the group's values, never       *)
(* writes it back, and the validator rejects a request in which one metric *)
(* resolves to different functions in different groups.                    *)
(* Legacy = TRUE models the code before #195 (issue #184): a Default       *)
(* definition is locked to the first function inferred and written back   *)
(* into the shared dictionary, and there is no validator. It is kept as a  *)
(* mutation check showing that OrderIndependent detects the regression.    *)
(*                                                                         *)
(* Values are abstracted to whether the aggregate fits the data:           *)
(*   "ok"   the function matching the data (Average of numbers, Accuracy   *)
(*          or Precision of classification labels)                         *)
(*   "null" Average over classification labels; every Value is null        *)
(*   "zero" Accuracy or Precision over numbers; DivBy(0, 0) returns 0      *)
(***************************************************************************)
CONSTANTS
    Groups,        \* aggregation groups reduced in one request
    Keys,          \* metric names; the model uses "accuracy", "precision", "score"
    Kinds,         \* value shapes a key may carry: "num", "cls"
    InitialFn,     \* stored definition per key; "Default" when none exists
    Homogeneous,   \* TRUE: each key carries one shape across all groups
    Legacy         \* TRUE: pre-#195 write-back behavior, no validator

\* Values for InitialFn, substituted from the .cfg files.
NoDefinitions == [k \in Keys |-> "Default"]
ExplicitDefinitions ==
    [k \in Keys |-> CASE k = "accuracy"  -> "Accuracy"
                      [] k = "precision" -> "Precision"
                      [] OTHER           -> "Average"]

\* AddResultRequest only accepts a classification label when the metric name
\* contains accuracy, precision, recall, or f1.
KindsOf(k) == IF k \in {"accuracy", "precision"} THEN Kinds ELSE {"num"}

\* Experiment.ResolveAggregateFunction for a group whose values for k all
\* have shape x. Recall and F1 follow the Precision branch.
Resolve(k, d, x) ==
    IF d # "Default" THEN d
    ELSE IF k = "accuracy"  /\ x = "cls" THEN "Accuracy"
    ELSE IF k = "precision" /\ x = "cls" THEN "Precision"
    ELSE "Average"

\* Abstract result of reducing values of shape x with function fn.
Apply(fn, x) ==
    IF fn = "Average" THEN (IF x = "num" THEN "ok" ELSE "null")
    ELSE (IF x = "cls" THEN "ok" ELSE "zero")

\* One Reduce call given the current shared definition d. Returns the function
\* left in the shared definition afterwards and the abstract value.
Step(k, d, x) ==
    LET fn == Resolve(k, d, x)
    IN [fn  |-> IF Legacy THEN fn ELSE d,
        val |-> Apply(fn, x)]

\* What the group would report if it were the only one in the request.
Fresh(k, x) == Apply(Resolve(k, InitialFn[k], x), x)

VARIABLES kind, defn, out, done, rejected
vars == <<kind, defn, out, done, rejected>>

\* AggregateFunctionValidator.Validate: one metric, two resolved functions.
Conflict(kd) ==
    \E g, h \in Groups, k \in Keys :
        Resolve(k, InitialFn[k], kd[g, k]) # Resolve(k, InitialFn[k], kd[h, k])

Init ==
    /\ kind \in [Groups \X Keys -> Kinds]
    /\ \A g \in Groups, k \in Keys : kind[g, k] \in KindsOf(k)
    /\ Homogeneous => \A g, h \in Groups, k \in Keys : kind[g, k] = kind[h, k]
    /\ defn = InitialFn
    /\ out = [g \in Groups |-> [k \in Keys |-> "pending"]]
    /\ done = {}
    /\ rejected = (~Legacy /\ Conflict(kind))

\* Aggregate(...) reduces every key of one group, threading the shared map.
\* Abstract away intermediate aggregates for requests rejected with HTTP 400.
\* The services actually validate after computing some or all aggregates.
Reduce(g) ==
    /\ ~rejected
    /\ g \notin done
    /\ defn' = [k \in Keys |-> Step(k, defn[k], kind[g, k]).fn]
    /\ out' = [out EXCEPT ![g] = [k \in Keys |-> Step(k, defn[k], kind[g, k]).val]]
    /\ done' = done \cup {g}
    /\ UNCHANGED <<kind, rejected>>

Next == \E g \in Groups : Reduce(g)

Spec == Init /\ [][Next]_vars

-----------------------------------------------------------------------------
TypeOK ==
    /\ defn \in [Keys -> {"Default", "Average", "Accuracy", "Precision"}]
    /\ done \subseteq Groups
    /\ rejected \in BOOLEAN

\* A group's aggregate does not depend on which groups were reduced before it.
OrderIndependent ==
    \A g \in done, k \in Keys : out[g][k] = Fresh(k, kind[g, k])

\* Reduce leaves the shared metric definitions as loaded from storage.
DefinitionsUnchanged == defn = InitialFn

\* Without a stored definition, an accepted request never reports the
\* null or zero that comes from applying the wrong function to a value shape.
NoSilentMismatch ==
    \A g \in done, k \in Keys :
        InitialFn[k] = "Default" => out[g][k] = "ok"

\* Non-vacuity: with Default definitions, mixed shapes reach the validator.
\* Checked as an invariant that must be violated (MC_reduce_3_validator_fires).
NeverRejected == ~rejected

=============================================================================
