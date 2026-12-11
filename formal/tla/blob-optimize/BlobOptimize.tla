---------------------------- MODULE BlobOptimize ----------------------------
(***************************************************************************)
(* Model of lease-protected, recoverable append-blob compaction           *)
(* (AppendBlobCompaction.cs and BlobCompactionOwnership.cs, #191/#194)    *)
(* with writers and readers in AzureBlobStorageService.cs.                 *)
(*                                                                         *)
(* Storage calls are atomic server-side; renew and conditional save are   *)
(* separate steps, so a lease may expire between them. Local computation *)
(* and some read-only checks are collapsed (see README).                 *)
(*                                                                         *)
(*   src = "<exp>.jsonl"                         (the experiment)          *)
(*   ctl = ".compaction/<exp>-compaction.json"   (durable phase + leases)  *)
(*   rb  = ".compaction/<exp>-optimizing-<guid>.jsonl" (recovery copies)    *)
(*                                                                         *)
(* Compactor = RunAsync(recoveryOnly: false): manual PUT /optimize or the  *)
(*             background optimize, on any number of replicas.             *)
(* Recoverer = RecoverCompactionsAsync -> RunAsync(recoveryOnly: true),    *)
(*             run by every maintenance loop on every replica.             *)
(* Abort     = an exception (DisposeAsync releases the global lease)      *)
(*             or a crash (it does not). Either can follow a successful    *)
(*             call, so lost responses are covered.                        *)
(* Expire    = the 60 s global ownership lease expires. With a crashed    *)
(*             holder this is just time passing. With a holder that is     *)
(*             still running it models a stalled owner (GC pause, VM       *)
(*             freeze, delayed request) and is bounded by MaxStale.        *)
(*                                                                         *)
(* Lease IDs, control-lease tokens and recovery-blob names are drawn from  *)
(* one pool of fresh integers, 1..MaxIds, to keep the state space finite.  *)
(***************************************************************************)
EXTENDS Naturals, Sequences, FiniteSets

CONSTANTS
    Writers,      \* concurrent AddResult calls; writer w appends record w
    Readers,      \* concurrent GetExperiment calls
    Compactors,   \* processes running RunAsync(recoveryOnly: false)
    Recoverers,   \* processes running RunAsync(recoveryOnly: true)
    MaxRuns,      \* RunAsync calls per compactor
    MaxAborts,    \* total exceptions / crashes
    MaxStale,     \* control-lease expiries under a live owner
    MaxIds        \* size of the fresh-ID pool

Header   == "H"
InitData == <<"d1", "d2">>
None     == 0
Ids      == 1..MaxIds
Procs    == Compactors \cup Recoverers

NewState(ph) == [phase |-> ph, lids |-> <<>>, rec |-> None, retired |-> {},
                 etag |-> 0, snap |-> <<>>, cver |-> 0]

VARIABLES
    src,      \* [ex, data, lease, ver]  ver models the ETag
    rb,       \* [Ids -> [ex, data, ver]]
    ctl,      \* [ex, owner, st, ver]; owner abstracts the GLOBAL ownership blob
    nextId,   \* next fresh ID
    pc,       \* compactor program counter
    tok,      \* control-lease token of the current run
    st,       \* run's in-memory State
    lid,      \* source lease ID held after FenceSourceAsync
    nxt,      \* lease ID being installed by FenceSourceAsync
    prev,     \* LeaseIds before FenceSourceAsync
    sv,       \* source ETag read under the lease while preparing
    idx,      \* copy position
    after,    \* "pre" or "post": which CleanupAsync call is running
    runs, aborts, stales,
    wpc, acked, rdpc, rseen, badRead,
    renewed   \* EnsureHeldAsync succeeded; the next request can still land late

storage  == <<src, rb, ctl, nextId>>
locals   == <<tok, st, lid, nxt, prev, sv, idx, after>>
counters == <<runs, aborts, stales>>
clients  == <<wpc, acked, rdpc, rseen, badRead>>
vars     == <<storage, pc, locals, counters, clients, renewed>>

Range(s)   == { s[i] : i \in 1..Len(s) }
Loadable   == src.ex /\ Len(src.data) > 0 /\ Head(src.data) = Header
IdsLeft(k) == nextId + k - 1 <= MaxIds
LegacyRecoveryNeeded ==
    ctl.ex /\ (ctl.st.phase # "complete" \/ ctl.st.rec # None \/ ctl.st.retired # {})

SweepEnabled == TRUE
Disabled == FALSE
RecoveryNeeded ==
    LegacyRecoveryNeeded \/ (ctl.ex /\ src.lease # None)
      \/ (SweepEnabled /\ \E n \in Ids : rb[n].ex)

-----------------------------------------------------------------------------
Init ==
    /\ src     = [ex |-> TRUE, data |-> <<Header>> \o InitData, lease |-> None, ver |-> 1]
    /\ rb      = [n \in Ids |-> [ex |-> FALSE, data |-> <<>>, ver |-> 0]]
    /\ ctl     = [ex |-> FALSE, owner |-> None, st |-> NewState("complete"), ver |-> 0]
    /\ nextId  = 1
    /\ pc      = [p \in Procs |-> "idle"]
    /\ tok     = [p \in Procs |-> None]
    /\ st      = [p \in Procs |-> NewState("complete")]
    /\ lid     = [p \in Procs |-> None]
    /\ nxt     = [p \in Procs |-> None]
    /\ prev    = [p \in Procs |-> <<>>]
    /\ sv      = [p \in Procs |-> 0]
    /\ idx     = [p \in Procs |-> 1]
    /\ after   = [p \in Procs |-> "pre"]
    /\ runs    = [p \in Procs |-> 0]
    /\ aborts  = 0
    /\ stales  = 0
    /\ wpc     = [w \in Writers |-> "ensure"]
    /\ acked   = {}
    /\ rdpc    = [r \in Readers |-> "ensure"]
    /\ rseen   = [r \in Readers |-> {}]
    /\ badRead = FALSE
    /\ renewed = [p \in Procs |-> FALSE]

-----------------------------------------------------------------------------
(* Compactor helpers                                                       *)

Goto(p, l)  == pc' = [pc EXCEPT ![p] = l]
Owns(p)     == tok[p] # None /\ ctl.owner = tok[p]
SetSt(p, s) == st' = [st EXCEPT ![p] = s]

\* DisposeAsync releases global ownership if this process still owns it.
Finish(p) ==
    /\ Goto(p, "idle")
    /\ ctl' = IF Owns(p) THEN [ctl EXCEPT !.owner = None] ELSE ctl

\* SaveAsync: after a separate EnsureHeldAsync, Put Blob with IfMatch=State.ETag.
\* cver represents response metadata (State.ETag), not serialized state.
Save(p, s, next) ==
    /\ renewed[p]
    /\ IF s.cver = ctl.ver
         THEN /\ SetSt(p, [s EXCEPT !.cver = ctl.ver + 1])
              /\ ctl' = [ctl EXCEPT !.st = [s EXCEPT !.cver = ctl.ver + 1],
                                    !.ver = @ + 1]
              /\ Goto(p, next)
         ELSE /\ SetSt(p, s)
              /\ IF pc[p] = "cl_save"
                   THEN Goto(p, "cl_done") /\ UNCHANGED ctl
                   ELSE Finish(p)

AfterFence(ph) ==
    CASE ph \in {"restored", "complete"} -> "rs_release"
      [] ph = "preparing" -> "p_props"
      [] OTHER            -> "r_verify"

KeepAll == UNCHANGED <<counters, clients>>

\* BlobCompactionOwnership.EnsureHeldAsync: renew the global ownership lease.
\* Keep this separate from Save/Delete: expiry and another owner can interleave.
RenewForSave(p) ==
    /\ pc[p] \in {"ensure_ctl", "cl_done", "cl_save", "f_save1", "f_save2",
                     "p_name", "p_save", "r_save", "r_save2", "c_save", "orphan_delete"}
    /\ ~renewed[p]
    /\ IF Owns(p)
         THEN renewed' = [renewed EXCEPT ![p] = TRUE] /\ UNCHANGED <<ctl, pc>>
         ELSE renewed' = [renewed EXCEPT ![p] = FALSE] /\ Finish(p)
    /\ UNCHANGED <<src, rb, nextId, locals>> /\ KeepAll

-----------------------------------------------------------------------------
(* RunAsync                                                                *)

Start(p) ==
    /\ pc[p] = "idle"
    /\ p \in Compactors
    /\ runs[p] < MaxRuns
    /\ runs' = [runs EXCEPT ![p] = @ + 1]
    /\ Goto(p, "acquire")
    /\ UNCHANGED <<storage, locals, aborts, stales, clients>>

\* Recovery visits every control blob, including complete, then sweeps orphans.
\* Start only useful scans; idle scans have no effect on the checked properties.
RecStart(p) ==
    /\ pc[p] = "idle"
    /\ p \in Recoverers
    /\ RecoveryNeeded
    /\ IdsLeft(3)
    /\ Goto(p, "acquire")
    /\ UNCHANGED <<storage, locals, counters, clients>>

\* control.ExistsAsync, source.ExistsAsync, SaveAsync(IfNoneMatch=*)
EnsureCtl(p) ==
    /\ pc[p] = "ensure_ctl"
    /\ IF ctl.ex
         THEN Goto(p, "read") /\ UNCHANGED ctl
         ELSE IF p \in Recoverers \/ ~src.ex
           THEN Finish(p)
           ELSE /\ renewed[p]
                /\ ctl' = [ctl EXCEPT !.ex = TRUE, !.ver = 1,
                                      !.st = [NewState("complete") EXCEPT !.cver = 1]]
                /\ Goto(p, "read")
    /\ UNCHANGED <<src, rb, nextId, locals>> /\ KeepAll

\* BlobCompactionOwnership.AcquireAsync: global lease.AcquireAsync(60 s).
Acquire(p) ==
    /\ pc[p] = "acquire"
    /\ IdsLeft(1)
    /\ IF ctl.owner = None
         THEN /\ tok' = [tok EXCEPT ![p] = nextId]
              /\ ctl' = [ctl EXCEPT !.owner = nextId]
              /\ nextId' = nextId + 1
              /\ Goto(p, "ensure_ctl")
         ELSE /\ Goto(p, "idle")
              /\ UNCHANGED <<tok, ctl, nextId>>
    /\ UNCHANGED <<src, rb, st, lid, nxt, prev, sv, idx, after>> /\ KeepAll

\* control.DownloadContentAsync, including its response ETag.
Read(p) ==
    /\ pc[p] = "read"
    /\ IF ~ctl.ex
         THEN Finish(p) /\ UNCHANGED <<st, after>>
         ELSE /\ SetSt(p, ctl.st)
              /\ UNCHANGED ctl
              /\ CASE ctl.st.phase = "complete" ->
                        after' = [after EXCEPT ![p] = "pre"] /\ Goto(p, "rs_props")
                   [] ctl.st.phase = "restored" ->
                        UNCHANGED after /\ Goto(p, "rs_props")
                   [] OTHER ->
                        UNCHANGED after /\ Goto(p, "f_save1")
    /\ UNCHANGED <<src, rb, nextId, tok, lid, nxt, prev, sv, idx>> /\ KeepAll

(* CleanupAsync. Failures are swallowed; the run continues to cl_done.     *)

\* DeleteIfExists(RecoveryName, IfMatch=RecoveryETag)
ClRec(p) ==
    /\ pc[p] = "cl_rec"
    /\ LET s == st[p] IN
       IF s.rec = None /\ s.retired = {}
         THEN Goto(p, "cl_done") /\ UNCHANGED <<rb, st>>
       ELSE IF s.rec # None /\ rb[s.rec].ex /\ rb[s.rec].ver # s.etag
         THEN Goto(p, "cl_done") /\ UNCHANGED <<rb, st>>
       ELSE /\ rb' = IF s.rec = None THEN rb
                     ELSE [rb EXCEPT ![s.rec] = [ex |-> FALSE, data |-> <<>>, ver |-> @.ver + 1]]
            /\ SetSt(p, [s EXCEPT !.rec = None])
            /\ Goto(p, "cl_ret")
    /\ UNCHANGED <<src, ctl, nextId, tok, lid, nxt, prev, sv, idx, after>> /\ KeepAll

\* DeleteIfExists for every retired copy (unconditional)
ClRet(p) ==
    /\ pc[p] = "cl_ret"
    /\ rb' = [n \in Ids |-> IF n \in st[p].retired
                              THEN [ex |-> FALSE, data |-> <<>>, ver |-> rb[n].ver + 1]
                              ELSE rb[n]]
    /\ SetSt(p, [st[p] EXCEPT !.retired = {}])
    /\ Goto(p, "cl_save")
    /\ UNCHANGED <<src, ctl, nextId, tok, lid, nxt, prev, sv, idx, after>> /\ KeepAll

ClSave(p) ==
    /\ pc[p] = "cl_save"
    /\ Save(p, st[p], "cl_done")
    /\ UNCHANGED <<src, rb, nextId, tok, lid, nxt, prev, sv, idx, after>> /\ KeepAll

\* Complete branch: return, or start a new compaction (new State{Preparing}).
ClDone(p) ==
    /\ pc[p] = "cl_done"
    /\ IF p \in Recoverers /\ SweepEnabled
         THEN Goto(p, "orphan_list") /\ UNCHANGED <<ctl, st>>
       ELSE IF after[p] = "post" \/ p \in Recoverers \/ st[p].rec # None \/ st[p].retired # {}
         THEN Finish(p) /\ UNCHANGED st
         ELSE Save(p, [NewState("preparing") EXCEPT !.lids = st[p].lids,
                                                     !.cver = st[p].cver], "f_save1")
    /\ UNCHANGED <<src, rb, nextId, tok, lid, nxt, prev, sv, idx, after>> /\ KeepAll

\* Restored branch: source.GetPropertiesAsync; fence and release if still locked.
RsProps(p) ==
    /\ pc[p] = "rs_props"
    /\ Goto(p, IF src.lease # None THEN "f_save1"
               ELSE IF st[p].phase = "complete" THEN "cl_rec" ELSE "c_save")
    /\ UNCHANGED <<storage, locals>> /\ KeepAll

(* FenceSourceAsync                                                        *)

\* LeaseIds.Insert(0, next); SaveAsync
FSave1(p) ==
    /\ pc[p] = "f_save1"
    /\ IdsLeft(1)
    /\ nxt'    = [nxt EXCEPT ![p] = nextId]
    /\ prev'   = [prev EXCEPT ![p] = st[p].lids]
    /\ nextId' = nextId + 1
    /\ Save(p, [st[p] EXCEPT !.lids = <<nextId>> \o @], "f_acquire")
    /\ UNCHANGED <<src, rb, tok, lid, sv, idx, after>> /\ KeepAll

\* source lease.AcquireAsync(infinite)
FAcquire(p) ==
    /\ pc[p] = "f_acquire"
    /\ CASE ~src.ex ->
              Finish(p) /\ UNCHANGED src
         [] src.lease = None ->
              src' = [src EXCEPT !.lease = nxt[p]] /\ Goto(p, "f_save2") /\ UNCHANGED ctl
         [] OTHER ->
              Goto(p, "f_change") /\ UNCHANGED <<src, ctl>>
    /\ UNCHANGED <<rb, nextId, locals>> /\ KeepAll

\* ChangeAsync(next) from each previous lease ID; Conflict if none matches.
FChange(p) ==
    /\ pc[p] = "f_change"
    /\ IF src.lease \in Range(prev[p])
         THEN src' = [src EXCEPT !.lease = nxt[p]] /\ Goto(p, "f_save2") /\ UNCHANGED ctl
         ELSE Finish(p) /\ UNCHANGED src
    /\ UNCHANGED <<rb, nextId, locals>> /\ KeepAll

\* SaveAsync retains the FULL lease history (#194).
FSave2(p) ==
    /\ pc[p] = "f_save2"
    /\ lid' = [lid EXCEPT ![p] = nxt[p]]
    /\ Save(p, st[p], AfterFence(st[p].phase))
    /\ UNCHANGED <<src, rb, nextId, tok, nxt, prev, sv, idx, after>> /\ KeepAll

(* Preparing                                                               *)

\* source.GetPropertiesAsync(LeaseId)
PProps(p) ==
    /\ pc[p] = "p_props"
    /\ IF src.ex /\ src.lease = lid[p]
         THEN /\ sv' = [sv EXCEPT ![p] = src.ver]
              /\ SetSt(p, [st[p] EXCEPT !.snap = src.data])
              /\ Goto(p, "p_validate")
              /\ UNCHANGED ctl
         ELSE Finish(p) /\ UNCHANGED <<sv, st>>
    /\ UNCHANGED <<src, rb, nextId, tok, lid, nxt, prev, idx, after>> /\ KeepAll

\* ValidateHeaderAsync: OpenRead(IfMatch=etag), first line must be the header.
PValidate(p) ==
    /\ pc[p] = "p_validate"
    /\ IF src.ver = sv[p] /\ Len(src.data) > 0 /\ Head(src.data) = Header
         THEN Goto(p, "p_name") /\ UNCHANGED ctl
         ELSE Finish(p)
    /\ UNCHANGED <<src, rb, nextId, locals>> /\ KeepAll

\* Retire the old RecoveryName, pick a new one; SaveAsync
PName(p) ==
    /\ pc[p] = "p_name"
    /\ IdsLeft(1)
    /\ nextId' = nextId + 1
    /\ Save(p, [st[p] EXCEPT !.retired = IF st[p].rec # None THEN @ \cup {st[p].rec} ELSE @,
                             !.rec = nextId], "p_create")
    /\ UNCHANGED <<src, rb, tok, lid, nxt, prev, sv, idx, after>> /\ KeepAll

\* backup.CreateAsync(IfNoneMatch=*)
PCreate(p) ==
    /\ pc[p] = "p_create"
    /\ LET r == st[p].rec IN
       IF rb[r].ex
         THEN Finish(p) /\ UNCHANGED <<rb, idx>>
         ELSE /\ rb' = [rb EXCEPT ![r] = [ex |-> TRUE, data |-> <<>>, ver |-> @.ver + 1]]
              /\ idx' = [idx EXCEPT ![p] = 1]
              /\ Goto(p, "p_copy")
              /\ UNCHANGED ctl
    /\ UNCHANGED <<src, nextId, tok, st, lid, nxt, prev, sv, after>> /\ KeepAll

SrcTarget == 0   \* copy target meaning "the source blob"

\* One AppendBlock per record: CopyAsync(source -> backup, IfMatch=etag,
\* IfAppendPositionEqual=offset; tolerate a lost response whose append landed).
CopyStep(p, from, fromOk, to, toLease, data, done) ==
    LET i == idx[p] IN
    IF i > Len(data)
      THEN Goto(p, done) /\ UNCHANGED <<ctl, src, rb, idx>>
    ELSE IF ~fromOk
      THEN Finish(p) /\ UNCHANGED <<src, rb, idx>>
    ELSE IF to = SrcTarget
      THEN IF src.ex /\ src.lease = toLease /\ Len(src.data) = i - 1
             THEN /\ src' = [src EXCEPT !.data = Append(@, data[i]), !.ver = @ + 1]
                  /\ idx' = [idx EXCEPT ![p] = i + 1]
                  /\ UNCHANGED <<ctl, pc, rb>>
             ELSE Finish(p) /\ UNCHANGED <<src, rb, idx>>
      ELSE IF rb[to].ex /\ Len(rb[to].data) = i - 1
             THEN /\ rb' = [rb EXCEPT ![to] = [@ EXCEPT !.data = Append(@, data[i]), !.ver = @ + 1]]
                  /\ idx' = [idx EXCEPT ![p] = i + 1]
                  /\ UNCHANGED <<ctl, pc, src>>
             ELSE Finish(p) /\ UNCHANGED <<src, rb, idx>>

PCopy(p) ==
    /\ pc[p] = "p_copy"
    /\ CopyStep(p, SrcTarget, src.ver = sv[p], st[p].rec, None, st[p].snap, "p_etag")
    /\ UNCHANGED <<nextId, tok, st, lid, nxt, prev, sv, after>> /\ KeepAll

\* backup.GetPropertiesAsync -> RecoveryETag
PEtag(p) ==
    /\ pc[p] = "p_etag"
    /\ LET r == st[p].rec IN
       IF rb[r].ex
         THEN SetSt(p, [st[p] EXCEPT !.etag = rb[r].ver]) /\ Goto(p, "p_verify") /\ UNCHANGED ctl
         ELSE Finish(p) /\ UNCHANGED st
    /\ UNCHANGED <<src, rb, nextId, tok, lid, nxt, prev, sv, idx, after>> /\ KeepAll

\* VerifyAsync(backup): ETag, length and hash match the validated source.
VerifyRec(p) ==
    LET r == st[p].rec IN
    r # None /\ rb[r].ex /\ rb[r].ver = st[p].etag /\ rb[r].data = st[p].snap

PVerify(p) ==
    /\ pc[p] = "p_verify"
    /\ IF VerifyRec(p) THEN Goto(p, "p_save") /\ UNCHANGED ctl ELSE Finish(p)
    /\ UNCHANGED <<src, rb, nextId, locals>> /\ KeepAll

PSave(p) ==
    /\ pc[p] = "p_save"
    /\ Save(p, [st[p] EXCEPT !.phase = "prepared"], "r_verify")
    /\ UNCHANGED <<src, rb, nextId, tok, lid, nxt, prev, sv, idx, after>> /\ KeepAll

(* Restoring                                                               *)

RVerify(p) ==
    /\ pc[p] = "r_verify"
    /\ IF VerifyRec(p) THEN Goto(p, "r_save") /\ UNCHANGED ctl ELSE Finish(p)
    /\ UNCHANGED <<src, rb, nextId, locals>> /\ KeepAll

RSave(p) ==
    /\ pc[p] = "r_save"
    /\ Save(p, [st[p] EXCEPT !.phase = "restoring"], "r_truncate")
    /\ UNCHANGED <<src, rb, nextId, tok, lid, nxt, prev, sv, idx, after>> /\ KeepAll

\* source.CreateAsync(LeaseId): Put Blob truncates and keeps the lease.
RTruncate(p) ==
    /\ pc[p] = "r_truncate"
    /\ IF src.ex /\ src.lease = lid[p]
         THEN /\ src' = [src EXCEPT !.data = <<>>, !.ver = @ + 1]
              /\ idx' = [idx EXCEPT ![p] = 1]
              /\ Goto(p, "r_copy")
              /\ UNCHANGED ctl
         ELSE Finish(p) /\ UNCHANGED <<src, idx>>
    /\ UNCHANGED <<rb, nextId, tok, st, lid, nxt, prev, sv, after>> /\ KeepAll

\* CopyAsync(recovery -> source, IfMatch=RecoveryETag, LeaseId)
RCopy(p) ==
    /\ pc[p] = "r_copy"
    /\ LET r == st[p].rec IN
       CopyStep(p, r, rb[r].ex /\ rb[r].ver = st[p].etag, SrcTarget, lid[p], rb[r].data, "r_verify2")
    /\ UNCHANGED <<nextId, tok, st, lid, nxt, prev, sv, after>> /\ KeepAll

\* VerifyAsync(source, matchRecoveryETag: false)
RVerify2(p) ==
    /\ pc[p] = "r_verify2"
    /\ IF src.ex /\ src.data = st[p].snap THEN Goto(p, "r_save2") /\ UNCHANGED ctl ELSE Finish(p)
    /\ UNCHANGED <<src, rb, nextId, locals>> /\ KeepAll

RSave2(p) ==
    /\ pc[p] = "r_save2"
    /\ Save(p, [st[p] EXCEPT !.phase = "restored"], "rs_release")
    /\ UNCHANGED <<src, rb, nextId, tok, lid, nxt, prev, sv, idx, after>> /\ KeepAll

\* source lease.ReleaseAsync
RsRelease(p) ==
    /\ pc[p] = "rs_release"
    /\ IF src.lease = lid[p] /\ lid[p] # None
         THEN src' = [src EXCEPT !.lease = None]
              /\ Goto(p, IF st[p].phase = "complete" THEN "cl_rec" ELSE "c_save")
              /\ UNCHANGED ctl
         ELSE Finish(p) /\ UNCHANGED src
    /\ UNCHANGED <<rb, nextId, locals>> /\ KeepAll

\* Phase = Complete; SaveAsync; then CleanupAsync
CSave(p) ==
    /\ pc[p] = "c_save"
    /\ after' = [after EXCEPT ![p] = "post"]
    /\ Save(p, [st[p] EXCEPT !.phase = "complete"], "cl_rec")
    /\ UNCHANGED <<src, rb, nextId, tok, lid, nxt, prev, sv, idx>> /\ KeepAll

(* Orphan sweep: list generation, check source unlocked, renew, delete by ETag. *)

OrphanList(p) ==
    /\ pc[p] = "orphan_list"
    /\ IF \E n \in Ids : rb[n].ex
         THEN \E n \in Ids :
              /\ rb[n].ex
              /\ nxt' = [nxt EXCEPT ![p] = n]
              /\ sv' = [sv EXCEPT ![p] = rb[n].ver]
              /\ Goto(p, "orphan_props")
              /\ UNCHANGED ctl
         ELSE Finish(p) /\ UNCHANGED <<nxt, sv>>
    /\ UNCHANGED <<src, rb, nextId, tok, st, lid, prev, idx, after>> /\ KeepAll

\* CleanupOrphansAsync: source.GetPropertiesAsync; locked sources are preserved.
OrphanProps(p) ==
    /\ pc[p] = "orphan_props"
    /\ IF src.ex /\ src.lease = None
         THEN Goto(p, "orphan_delete") /\ UNCHANGED ctl
         ELSE Finish(p)
    /\ UNCHANGED <<src, rb, nextId, locals>> /\ KeepAll

\* DeleteIfExistsAsync(IfMatch = listed copy ETag), after EnsureHeldAsync.
OrphanDelete(p) ==
    /\ pc[p] = "orphan_delete"
    /\ renewed[p]
    /\ rb' = IF rb[nxt[p]].ex /\ rb[nxt[p]].ver = sv[p]
                THEN [rb EXCEPT ![nxt[p]] = [ex |-> FALSE, data |-> <<>>, ver |-> @.ver + 1]]
                ELSE rb
    /\ Finish(p)
    /\ UNCHANGED <<src, nextId, locals>> /\ KeepAll

\* Exception (DisposeAsync releases global ownership) or crash (it does not).
Abort(p) ==
    /\ pc[p] # "idle"
    /\ aborts < MaxAborts
    /\ aborts' = aborts + 1
    /\ \/ Finish(p)
       \/ Goto(p, "idle") /\ UNCHANGED ctl
    /\ UNCHANGED <<src, rb, nextId, locals, runs, stales>> /\ UNCHANGED clients

\* The 60 s control lease expires.
Expire ==
    /\ ctl.owner # None
    /\ LET live == { p \in Procs : pc[p] # "idle" /\ tok[p] = ctl.owner } IN
       IF live = {}
         THEN UNCHANGED stales
         ELSE stales < MaxStale /\ stales' = stales + 1
    /\ ctl' = [ctl EXCEPT !.owner = None]
    /\ UNCHANGED <<src, rb, nextId, pc, locals, runs, aborts>> /\ UNCHANGED clients

Compactor(p) ==
    \/ Start(p) \/ RecStart(p) \/ EnsureCtl(p) \/ Acquire(p) \/ Read(p)
    \/ ClRec(p) \/ ClRet(p) \/ ClSave(p) \/ ClDone(p) \/ RsProps(p)
    \/ FSave1(p) \/ FAcquire(p) \/ FChange(p) \/ FSave2(p)
    \/ PProps(p) \/ PValidate(p) \/ PName(p) \/ PCreate(p) \/ PCopy(p)
    \/ PEtag(p) \/ PVerify(p) \/ PSave(p)
    \/ RVerify(p) \/ RSave(p) \/ RTruncate(p) \/ RCopy(p) \/ RVerify2(p)
    \/ RSave2(p) \/ RsRelease(p) \/ CSave(p) \/ Abort(p)
    \/ OrphanList(p) \/ OrphanProps(p) \/ OrphanDelete(p)

-----------------------------------------------------------------------------
(* Writer: AddStorageRecord                                                *)

KeepW == UNCHANGED <<storage, pc, locals, counters, rdpc, rseen, badRead>>

\* EnsureAvailableAsync: control phase must be complete
WEnsure(w) ==
    /\ wpc[w] = "ensure"
    /\ wpc' = [wpc EXCEPT ![w] = IF ctl.ex /\ ctl.st.phase # "complete" THEN "409" ELSE "exists"]
    /\ UNCHANGED acked /\ KeepW

\* appendBlobClient.ExistsAsync
WExists(w) ==
    /\ wpc[w] = "exists"
    /\ wpc' = [wpc EXCEPT ![w] = IF src.ex THEN "append" ELSE "404"]
    /\ UNCHANGED acked /\ KeepW

\* AppendBlockAsync without a lease: a leased source rejects it (412 -> 409).
WAppend(w) ==
    /\ wpc[w] = "append"
    /\ IF src.ex /\ src.lease = None
         THEN /\ src'   = [src EXCEPT !.data = Append(@, w), !.ver = @ + 1]
              /\ acked' = acked \cup {w}
              /\ wpc'   = [wpc EXCEPT ![w] = "ok"]
         ELSE /\ wpc'   = [wpc EXCEPT ![w] = "409"]
              /\ UNCHANGED <<src, acked>>
    /\ UNCHANGED <<rb, ctl, nextId, pc, locals, counters, rdpc, rseen, badRead>>

(* Reader: LoadExperimentAsync                                             *)

KeepR == UNCHANGED <<storage, pc, locals, counters, wpc, acked>>

REnsure(r) ==
    /\ rdpc[r] = "ensure"
    /\ rseen' = [rseen EXCEPT ![r] = acked]
    /\ rdpc'  = [rdpc EXCEPT ![r] = IF ctl.ex /\ ctl.st.phase # "complete" THEN "409" ELSE "read"]
    /\ UNCHANGED badRead /\ KeepR

\* GetPropertiesAsync (Locked -> 409) + download with IfMatch=etag
RRead(r) ==
    /\ rdpc[r] = "read"
    /\ CASE ~src.ex             -> rdpc' = [rdpc EXCEPT ![r] = "404"] /\ UNCHANGED badRead
         [] src.lease # None    -> rdpc' = [rdpc EXCEPT ![r] = "409"] /\ UNCHANGED badRead
         [] OTHER ->
              /\ rdpc' = [rdpc EXCEPT ![r] = "ok"]
              /\ badRead' = (badRead \/ ~Loadable
                               \/ ~(Range(InitData) \cup rseen[r] \subseteq Range(src.data)))
    /\ UNCHANGED rseen /\ KeepR

Next ==
    \/ \E p \in Procs :
         RenewForSave(p) \/ (Compactor(p) /\ renewed' = [renewed EXCEPT ![p] = FALSE])
    \/ Expire /\ UNCHANGED renewed
    \/ (\E w \in Writers : WEnsure(w) \/ WExists(w) \/ WAppend(w)) /\ UNCHANGED renewed
    \/ (\E r \in Readers : REnsure(r) \/ RRead(r)) /\ UNCHANGED renewed

Spec == Init /\ [][Next]_vars

-----------------------------------------------------------------------------
(* Properties                                                              *)

DoneC == {"ok", "409", "404"}

\* Fail explicitly if the finite ID budget could prevent a needed recovery.
IdBudgetSufficient ==
    (Recoverers # {} /\ RecoveryNeeded /\ ctl.owner = None /\
      (\A p \in Procs : pc[p] = "idle")) => IdsLeft(3)

\* Nothing is running and recovery has nothing it can do.
Quiescent ==
    /\ \A p \in Procs : pc[p] = "idle"
    /\ ctl.owner = None
    /\ \A w \in Writers : wpc[w] \in DoneC
    /\ \A r \in Readers : rdpc[r] \in DoneC
    /\ ~(Recoverers # {} /\ RecoveryNeeded /\ IdsLeft(3))

RecoveryData ==
    IF ctl.ex /\ ctl.st.phase \in {"prepared", "restoring"} /\ ctl.st.rec # None
       /\ rb[ctl.st.rec].ex
      THEN Range(rb[ctl.st.rec].data) ELSE {}

\* P1. Every pre-existing record and every acknowledged write is in src, or
\*     in the recovery copy that the control blob says recovery will restore.
NoDataLoss ==
    \A r \in Range(InitData) \cup acked : r \in Range(src.data) \cup RecoveryData

\* P2. Whenever src has content, its first line is the header.
HeaderFirst ==
    (src.ex /\ Len(src.data) > 0) => Head(src.data) = Header

\* P3. No client ever gets 404 for an experiment that exists.
NoSpurious404 ==
    /\ \A w \in Writers : wpc[w] # "404"
    /\ \A r \in Readers : rdpc[r] # "404"

\* P4. A read that succeeds sees a loadable experiment with every record
\*     acknowledged before the read started.
ReadsConsistent == ~badRead

\* P5. Once nothing is running and recovery has nothing left to do, the
\*     experiment is available: unleased, complete phase, loadable, complete.
RecoversWhenQuiescent ==
    Quiescent =>
        /\ src.lease = None
        /\ (~ctl.ex \/ ctl.st.phase = "complete")
        /\ Loadable
        /\ Range(InitData) \cup acked \subseteq Range(src.data)

\* P6. Once quiescent, every recovery copy is tracked for cleanup.
NoOrphanCopies ==
    Quiescent => \A n \in Ids : rb[n].ex => (ctl.st.rec = n \/ n \in ctl.st.retired)

\* Negative reachability check: TLC must find an actual completed compaction.
NeverCompletes ==
    ~(\E p \in Compactors : after[p] = "post" /\ pc[p] = "cl_done")

=============================================================================
