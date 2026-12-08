---------------------------- MODULE BlobOptimize ----------------------------
(***************************************************************************)
(* Model of the experiment append-blob "optimize" protocol in              *)
(* catalog/services/AzureBlobStorageService.cs.                            *)
(*                                                                         *)
(* Each action is ONE Azure Storage call, which is atomic server-side.     *)
(* Interleavings between calls are where races live.                       *)
(*                                                                         *)
(*   src = "<experiment>.jsonl"            (the experiment)                *)
(*   opt = "<experiment>-optimizing.jsonl" (temporary copy + "lock")       *)
(*                                                                         *)
(* Writer    = AddStorageRecord (AddResultAsync / AddStatisticsAsync)      *)
(* Optimizer = OptimizeExperimentAsync, possibly on several replicas       *)
(*             (MaintenanceLock is an in-process SemaphoreSlim only).      *)
(* Abort     = process crash / pod restart / any thrown exception: the     *)
(*             optimizer stops mid-protocol, blobs keep whatever state     *)
(*             they were in, and a later maintenance cycle may retry.      *)
(***************************************************************************)
EXTENDS Naturals, Sequences, FiniteSets

CONSTANTS
    Writers,      \* concurrent AddResult calls; writer w appends record w
    Optimizers,   \* replicas running the maintenance loop
    MaxRuns,      \* optimize attempts per optimizer (maintenance cycles)
    MaxAborts     \* total crashes / exceptions allowed mid-optimize

Header   == "H"
InitData == <<"d1", "d2">>   \* records already in src after the header
Blobs  == {"src", "opt"}

VARIABLES
    exists,   \* [Blobs -> BOOLEAN]
    content,  \* [Blobs -> Seq(records)]
    wpc,      \* writer program counter
    acked,    \* records whose AddResult returned 200 to the client
    opc,      \* optimizer program counter
    buf,      \* optimizer's in-memory copy of the blob being copied
    idx,      \* next index of buf to append
    runs,     \* optimize attempts started per optimizer
    aborts    \* aborts used so far

vars == <<exists, content, wpc, acked, opc, buf, idx, runs, aborts>>

Range(s)   == { s[i] : i \in 1..Len(s) }
Records(b) == IF exists[b] THEN Range(content[b]) ELSE {}

\* What LoadExperimentAsync needs: blob exists and first line is the header.
Loadable == exists["src"] /\ Len(content["src"]) > 0 /\ Head(content["src"]) = Header

-----------------------------------------------------------------------------
Init ==
    /\ exists  = [b \in Blobs |-> b = "src"]
    /\ content = [b \in Blobs |-> IF b = "src" THEN <<Header>> \o InitData ELSE <<>>]
    /\ wpc     = [w \in Writers |-> "check_opt"]
    /\ acked   = {}
    /\ opc     = [o \in Optimizers |-> "idle"]
    /\ buf     = [o \in Optimizers |-> <<>>]
    /\ idx     = [o \in Optimizers |-> 1]
    /\ runs    = [o \in Optimizers |-> 0]
    /\ aborts  = 0

-----------------------------------------------------------------------------
(* Writer: AddStorageRecord                                                *)

\* if (await optimizing.ExistsAsync()) throw 409
WCheckOpt(w) ==
    /\ wpc[w] = "check_opt"
    /\ wpc' = [wpc EXCEPT ![w] = IF exists["opt"] THEN "rejected_409" ELSE "check_src"]
    /\ UNCHANGED <<exists, content, acked, opc, buf, idx, runs, aborts>>

\* if (!await appendBlobClient.ExistsAsync()) throw 404
WCheckSrc(w) ==
    /\ wpc[w] = "check_src"
    /\ wpc' = [wpc EXCEPT ![w] = IF exists["src"] THEN "append" ELSE "rejected_404"]
    /\ UNCHANGED <<exists, content, acked, opc, buf, idx, runs, aborts>>

\* await appendBlobClient.AppendBlockAsync(...)
WAppend(w) ==
    /\ wpc[w] = "append"
    /\ IF exists["src"]
         THEN /\ content' = [content EXCEPT !["src"] = Append(@, w)]
              /\ acked'   = acked \cup {w}
              /\ wpc'     = [wpc EXCEPT ![w] = "ok"]
         ELSE /\ wpc'     = [wpc EXCEPT ![w] = "error"]
              /\ UNCHANGED <<content, acked>>
    /\ UNCHANGED <<exists, opc, buf, idx, runs, aborts>>

-----------------------------------------------------------------------------
(* Optimizer: OptimizeAsync -> OptimizeExperimentAsync                     *)

Goto(o, l) == opc' = [opc EXCEPT ![o] = l]
Fail(o)    == /\ Goto(o, "idle")
              /\ UNCHANGED <<exists, content, buf, idx>>

\* GetExperimentsAsync loaded the experiment and ShouldBlobBeOptimizedAsync said yes.
OStart(o) ==
    /\ opc[o] = "idle"
    /\ runs[o] < MaxRuns
    /\ Loadable
    /\ runs' = [runs EXCEPT ![o] = @ + 1]
    /\ Goto(o, "create_opt")
    /\ UNCHANGED <<exists, content, buf, idx, wpc, acked, aborts>>

\* targetBlobClient.CreateAsync()   -- unconditional: overwrites an existing blob
OCreateOpt(o) ==
    /\ opc[o] = "create_opt"
    /\ exists'  = [exists  EXCEPT !["opt"] = TRUE]
    /\ content' = [content EXCEPT !["opt"] = <<>>]
    /\ Goto(o, "copy1_read")
    /\ UNCHANGED <<buf, idx, wpc, acked, runs, aborts>>

\* CopyAsync: GetPropertiesAsync + OpenReadAsync (snapshot of the source)
OCopyRead(o, from, label, next) ==
    /\ opc[o] = label
    /\ IF exists[from]
         THEN /\ buf' = [buf EXCEPT ![o] = content[from]]
              /\ idx' = [idx EXCEPT ![o] = 1]
              /\ Goto(o, next)
              /\ UNCHANGED <<exists, content>>
         ELSE Fail(o)
    /\ UNCHANGED <<wpc, acked, runs, aborts>>

\* CopyAsync: one AppendBlockAsync per chunk (modelled as one record per block)
OCopyWrite(o, to, label, next) ==
    /\ opc[o] = label
    /\ IF idx[o] > Len(buf[o])
         THEN /\ Goto(o, next)
              /\ UNCHANGED <<exists, content, idx>>
         ELSE IF exists[to]
                THEN /\ content' = [content EXCEPT ![to] = Append(@, buf[o][idx[o]])]
                     /\ idx'     = [idx EXCEPT ![o] = @ + 1]
                     /\ UNCHANGED <<exists, opc>>
                ELSE /\ Goto(o, "idle")
                     /\ UNCHANGED <<exists, content, idx>>
    /\ UNCHANGED <<buf, wpc, acked, runs, aborts>>

\* blob.DeleteAsync()
ODelete(o, b, label, next) ==
    /\ opc[o] = label
    /\ IF exists[b]
         THEN /\ exists'  = [exists  EXCEPT ![b] = FALSE]
              /\ content' = [content EXCEPT ![b] = <<>>]
              /\ Goto(o, next)
         ELSE Fail(o)
    /\ UNCHANGED <<buf, idx, wpc, acked, runs, aborts>>

\* sourceBlobClient.CreateAsync()
OCreateSrc(o) ==
    /\ opc[o] = "create_src"
    /\ exists'  = [exists  EXCEPT !["src"] = TRUE]
    /\ content' = [content EXCEPT !["src"] = <<>>]
    /\ Goto(o, "copy2_read")
    /\ UNCHANGED <<buf, idx, wpc, acked, runs, aborts>>

\* Crash / pod restart / exception at any point mid-protocol.
OAbort(o) ==
    /\ opc[o] # "idle"
    /\ aborts < MaxAborts
    /\ aborts' = aborts + 1
    /\ Goto(o, "idle")
    /\ UNCHANGED <<exists, content, buf, idx, wpc, acked, runs>>

Optimizer(o) ==
    \/ OStart(o)
    \/ OCreateOpt(o)
    \/ OCopyRead(o,  "src", "copy1_read",  "copy1_write")
    \/ OCopyWrite(o, "opt", "copy1_write", "delete_src")
    \/ ODelete(o,    "src", "delete_src",  "create_src")
    \/ OCreateSrc(o)
    \/ OCopyRead(o,  "opt", "copy2_read",  "copy2_write")
    \/ OCopyWrite(o, "src", "copy2_write", "delete_opt")
    \/ ODelete(o,    "opt", "delete_opt",  "idle")
    \/ OAbort(o)

Next ==
    \/ \E w \in Writers : WCheckOpt(w) \/ WCheckSrc(w) \/ WAppend(w)
    \/ \E o \in Optimizers : Optimizer(o)

Spec == Init /\ [][Next]_vars

-----------------------------------------------------------------------------
(* Properties                                                              *)

DoneW == {"ok", "rejected_409", "rejected_404", "error"}
Idle  == /\ \A w \in Writers : wpc[w] \in DoneW
         /\ \A o \in Optimizers : opc[o] = "idle"

\* P1. Every pre-existing record and every acknowledged write survives
\*     somewhere (src or the -optimizing copy) at every moment.
NoDataLoss ==
    \A r \in Range(InitData) \cup acked : r \in Records("src") \cup Records("opt")

\* P2. Whenever the experiment blob has content, its first line is the header
\*     (otherwise LoadExperimentAsync throws "experiment info was corrupt").
HeaderFirst ==
    (exists["src"] /\ Len(content["src"]) > 0) => Head(content["src"]) = Header

\* P3. Once all activity has stopped, the experiment is readable and complete.
\*     (A leftover -optimizing blob alone is not flagged: the next maintenance
\*     cycle overwrites it. But if src is gone, GetExperimentsAsync never lists
\*     the experiment again, so nothing ever repairs it.)
ConsistentWhenIdle ==
    Idle => /\ Loadable
            /\ \A r \in Range(InitData) \cup acked : r \in Records("src")

\* P4. AddResult never tells a client "experiment not found" for an
\*     experiment that exists (409 "being optimized" is the intended reply).
NoSpurious404 ==
    \A w \in Writers : wpc[w] # "rejected_404"

=============================================================================
