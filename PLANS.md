# PLANS.md

Use this file for multi-step work where durable context matters.

## Lossless performance rewrite (#210)

- Outcome: Keep useful instrumentation and performance work without changing
  response schemas, adding custom JSON deserialization, or retaining data
  across requests.
- Constraints: Built-in ASP.NET Core compression only; Newtonsoft remains the
  storage deserializer. Reuse storage existence/metadata lookups within a
  request, invalidate after writes, and preserve compaction/read consistency.
  Remove custom HTTP buffering/compressed variants and compact/chart formats.
- Milestones:
  1. Capture the original PR claims and reproduce the affected behaviors.
  2. Remove rejected mechanisms and their UI, test, and documentation remnants;
     retain independent aggregation, parallel reads, and in-flight UI deduplication.
  3. Run regression checks and the CI harness; compare representative workloads
     and clearly separate measurements from estimates.
  4. Archive original results with decision reasons, update the PR description,
     and push the rewrite to the existing PR branch.
- Verification: Fail/fix/pass regressions; `make check` before `make test`;
  `make ci` before push; complete diff and rejected-symbol audit.
- Status: [x] scope; [x] regressions; [x] rewrite; [x] verification; [x] ready to publish.
- Decision: Request-scoped reuse replaces cross-request object caching. Remove
  custom API ETags with the buffering middleware; retain framework static-file
  validators and immutable caching for hashed assets.
- Checkpoint: Captured failing backend and UI regressions before removing the
  rejected paths. Targeted coverage now passes, including concurrent metadata
  lookup reuse, write invalidation, retry after failure, full responses,
  Newtonsoft compatibility, and metric export/failure accounting.
- Verification checkpoint: Static checks, 397 .NET tests, 21 Python tests,
  112 UI unit tests, and 271 native ARM Playwright tests passed. The x86
  browser image crashed under local emulation; the pinned native image passed
  without skipping assertions. The isolated seven-sample benchmark verified
  full responses and negotiation: comparisons were about 25% faster, while
  Brotli reduced body sizes 4.9-12.3x. Export latency did not improve locally.
  Full data, historical claims, and decision reasons are in `docs/PERFORMANCE.md`.

## Global compaction recovery (#192, #193)

- Outcome: One account-wide maintenance owner serializes manual/scheduled
  compaction and recovery; abandoned source leases and late-created recovery
  copies are eventually recovered without producer coordination.
- Constraints: Keep infinite source protection through verified restoration,
  unique disposable recovery copies, conditional storage operations, and
  normal concurrent ingestion. Never replay a restored backup over new results.
- Milestones:
  1. Reproduce late source acquisition and recovery-copy creation with the
     deterministic storage transport before changing production behavior.
  2. Add global ownership, ETag-conditioned recovery records, retained source
     lease candidates, phase-independent lease discovery, and orphan cleanup.
  3. Cover stale state writes, cross-experiment contention, and cleanup safety;
     run checks/tests, document rollout, and publish a PR closing both issues.
- Verification: Targeted red-to-green tests; `make check` before `make test`;
  real-storage integration tests; `make ci` before pushing.
- Status: [x] regressions; [x] protocol; [x] checks/tests; [x] docs;
  [x] ready to publish.
- Checkpoint: All four initial reproductions failed before production changes.
  The expanded deterministic suite now passes 64 cases, including delayed state
  writes and source acquisitions after another full compaction. New recovery
  copies live under the reserved `.compaction/` prefix so an orphan sweep never
  guesses that an ordinary root-level experiment is disposable.
- Verification checkpoint: `make check` passed with zero warnings/errors.
  The complete .NET suite passed 246 tests with no skips, including four
  opt-in Azurite cases. Real storage confirmed cross-project exclusion,
  cross-client recovery, and 30,001 blocks becoming one with identical content
  and metadata. The metadata-free `$root` container is also covered by the
  deterministic transport after integration exposed the listing assumption.
- Final harness verification: `CI=1 make ci` passed smoke, static checks,
  242 .NET tests (four opt-in emulator cases skipped in the normal harness),
  21 Python tests, 108 UI unit tests, and all 258 browser tests. The separate
  full .NET run above enabled every emulator case and had no skips.
- Rollout: Drain every old optimizer before switching ownership protocols.

## Recoverable append-blob compaction (#183)

- Outcome: Preserve native concurrent append throughput while making compaction
  exclusive, crash-recoverable, and safe across catalog instances.
- Constraints: No producer coordinator, per-record finalize step, canonical blob
  deletion, or external service. Contention remains a retryable 409. Never
  expose partial data or delete the only validated complete recovery copy.
- Milestones:
  1. Add deterministic storage-boundary regressions and capture their failures
     against the original implementation before modifying production behavior.
  2. Implement durable compaction phases, storage-backed ownership with fencing,
     lease-protected overwrite/restore, safe reads, and idempotent recovery.
  3. Cover fault boundaries and concurrent readers/writers/optimizers, validate
     actual Azure-compatible lease semantics and a 30,000-record workload, and
     document safe deployment/recovery.
- Verification: Targeted red-to-green tests; `make check` before `make test`;
  real-storage integration checks for lease preservation and block reduction.
- Status: [x] failing regressions; [x] protocol; [x] checks; [x] tests; [x] docs.
- Design risks to resolve: Infinite source leases must fence stale owners during
  recovery without opening an unprotected write window. Recovery discovery must
  not depend on loading a damaged canonical experiment or enabled optimization.
  Leases do not protect readers; use conditioned reads and explicit contention.
- Checkpoint: Six original regression cases failed before production changes,
  including an acknowledged late append disappearing and a retry wiping the
  only complete recovery copy. The expanded deterministic suite covers fault
  boundaries, fencing, ambiguous responses, metadata, cancellation, and cache
  safety. The isolated Azurite run confirmed lease-preserving overwrite,
  cross-client recovery, and 30,001 blocks compacting to one with identical
  bytes/metadata. Measured emulator read time was approximately 1,151 ms before
  and 6 ms after; these measurements are not production latency guarantees.
- Final verification: `make check` passed with zero build/type warnings or
  errors. `CI=1 make test` passed all suites; after adding the tag/control-name
  collision regression and reserving `.compaction/`, the final complete .NET
  rerun passed 238 tests with all three Azurite integration tests enabled and
  no skips. This includes 57 deterministic compaction cases plus three real
  storage-protocol cases. The Python suites passed 17 CLI and four runner tests,
  the UI unit suite passed 108 tests, and pinned-container Playwright passed
  258 browser tests. Final emulator measurements were 30,001 blocks to one,
  identical bytes/metadata, and approximately 1,450 ms to 6.9 ms per full read.
- Deployment: Drain old optimizers on every instance before enabling the new
  protocol; do not break infinite source leases or discard legacy recovery
  artifacts. Operational recovery/rollout instructions are in `catalog/README.md`.

## Objective

- Outcome: Allow trusted deployment-time Python files to add derived numeric
  metrics whenever comparison responses are rendered.
- Why it matters: Teams can calculate set- and ref-scoped metrics derived from
  multiple raw metrics without changing catalog source code or persisted
  results.
- Non-goals: Persisting derived metrics, accepting function uploads through the
  API, cross-request caching, derived-on-derived dependencies, or including
  derived metrics in statistical calculations.

## Constraints

- Runtime/tooling constraints: .NET 10 invokes Python 3 as one subprocess per
  comparison request. Functions are loaded from a configured local folder and
  expose `aggregate(results)`.
- Security/compliance constraints: Functions are trusted administrator-provided
  code. The API does not upload or edit function files. Arguments use
  `ProcessStartInfo.ArgumentList`; no shell is involved.
- Performance/reliability constraints: All scopes are sent in one batch. No
  cache is added initially. A configurable timeout terminates the entire
  subprocess tree to recover from infinite loops.

## Context Snapshot

- Relevant files/modules: `catalog/models/Experiment.cs`,
  `catalog/services/ExperimentService.cs`, `catalog/config/`,
  `catalog.Dockerfile`, and `catalog.tests/`.
- Existing commands/workflows: `make check`, `make test`, and the comparison
  REST/MCP endpoints.
- Known risks: Arbitrary Python execution, subprocess output deadlocks,
  malformed function output, metric-name collisions, partial comparison
  failures, and Python availability in the runtime image.

## Execution Plan

1. Define configuration and the Python contract.
   - Expected output: Function folder, executable, and timeout settings plus a
     runner that discovers one metric per `.py` filename.
   - Verification: Python runner tests cover success, invalid functions,
     collisions, and failures.
2. Implement the derived metric subprocess service.
   - Expected output: Batched JSON input/output, hard timeout, process-tree
     termination, numeric validation, and structured logging.
   - Verification: Unit tests cover disabled configuration, success, timeout,
     and malformed output.
3. Integrate comparison scopes and document deployment.
   - Expected output: Main comparison and comparison-by-ref responses include
     derived metrics calculated from the currently filtered raw results.
   - Verification: Integration-focused tests, `make check`, and `make test`.

## Checkpoints

- [x] Baseline captured
- [x] Implementation complete
- [x] Static checks passed
- [x] Tests passed
- [x] Docs updated

## Decision Log

- Date: September 2, 2026
  - Decision: Use one fresh, batched Python subprocess per comparison request
    with no cross-request cache.
  - Reason: This provides deterministic reload behavior and reliable hard
    cancellation while keeping the first implementation simple.
  - Alternatives considered: Precomputing at upload time, an embedded Python
    runtime, a persistent worker pool, and ETag/function-hash caching.

## Final Verification

- Commands run: `make check`, `make test`, `make smoke`, targeted aggregate
  service and meaningful-tag tests, Python runner tests, `dotnet publish`, and
  a runtime-image build using the pinned ASP.NET base image.
- Key outputs: Static checks passed; 104 .NET tests passed; CLI, runner, and UI
  tests passed; smoke checks passed; the published output contains
  `aggregate-runtime/aggregate_runner.py`; and the runtime image installs Python 3 and
  compiles the runner successfully.
- Follow-up tasks: Measure runtime overhead before considering a persistent
  worker or cache. Re-run the complete `catalog.Dockerfile` build when Docker
  registry connectivity is available; verification reached the UI dependency
  install but the registry repeatedly reset the connection.

## Comparison target override (September 30, 2026)

- Outcome: Select any project/experiment/set as a view-only comparison target
  from a modal. Persist the choice in URL config and carry it into aggregate,
  per-ref, and chart views without changing project or experiment baselines.
- Constraints: Default requests retain current behavior. Cross-project results
  use the current project's metric definitions; do not apply current-project
  tags to the imported target. No stored statistics are shown for overrides.
  Show a cross-project warning in the selection modal and identify the selected
  target throughout without repeating the warning on comparison pages.
- Milestones:
  1. Add validated optional target to comparison endpoints and use it for
     aggregate/per-ref comparisons and wins without attaching stored statistics.
  2. Add modal selection/reset, URL config encoding, and wire target throughout
     experiment, set, and chart navigation.
  3. Cover same-/cross-project selection, reset, filtered data, stats exclusion,
     invalid targets, and regression behavior with tests; update user docs.
- Verification: Run `make check` before `make test`, plus targeted browser tests.
- Status: [x] scoped; [x] implementation; [x] checks; [x] tests; [x] docs.
- Verification: `make check` passed; `CI=1 make test` passed the .NET,
  Python, 70 UI unit, and 171 browser tests. Focused override tests passed
  in .NET (6 cases) and browser (9 cases) runs. Visual baselines were
  regenerated in the pinned Playwright Docker image.
- UI refinement: The target replaces the experiment-baseline column, per-ref
  row, and chart group; its header swaps Select for Reset. After this change,
  `make check`, 24 focused UI unit tests, 45 comparison/set/chart browser tests,
  and five comparison visual snapshots passed.
- Navigation refinement: Keep the override in URL config across project and
  experiment navigation until Reset is clicked. Highlight the active target
  header in gold and keep Reset available if an invalid target fails to load.
- Identity refinement: The Comparison Target header always names its source
  experiment, even when it is the current experiment, and names the project
  when it differs from the current project.

## Project and experiment card labels

- Outcome: Optional curated emoji and up-to-40-character note on each
  project and experiment card, editable without rewriting experiment JSONL records.
- Decision: Store display fields as ASCII-safe metadata on project containers
  and experiment append blobs. Preserve baseline and other metadata on edits;
  handle concurrent edits explicitly. Emoji values are curated IDs; notes are
  UTF-8/base64 encoded in metadata.
- Caveat: Metadata edits change the blob ETag, so a cached experiment may be
  downloaded again on its next full read. This tradeoff follows the selected
  storage choice; do not hide metadata conflicts or invalid input.
- Milestones: [x] storage model/API; [x] card editing and rendering;
  [x] tests, documentation, and verification.
- Verification: `make check` and `CI=1 make test` passed, including 130
  catalog tests and 179 Playwright tests. Metadata round-trip, preservation,
  clearing, and validation are covered by catalog tests; browser tests cover
  editing, saving, clearing, error handling, and card layout.
- Refinement: Replace the separate edit dialog with inline emoji selection and
  note editing in each card's footer. A subtle placeholder marks the empty
  emoji; note edits save on Enter or blur and cancel on Escape. The picker has
  sixteen options.
- Project display fields are stored on container metadata; project baseline
  updates preserve those fields. Project cards now use a single edit dialog
  alongside the inline emoji picker (see below).
  Container metadata does not support If-Match, so project metadata writes
  serialize within an API instance rather than using blob-style ETag retries.
- Runtime verification: An isolated API using local Azurite saved and cleared
  Unicode project labels, returned them in the project list, and retained the
  project baseline and type metadata after a baseline change.

## Permanent set hiding

- Outcome: Confirmed hide action on the set page appends an `X` tombstone to the
  experiment JSONL. Existing results and known direct set links remain readable,
  but the hidden set disappears from set lists, comparisons, charts, and
  automatic statistics.
- Guardrails: Reject missing sets and active experiment/project baselines;
  reject promoting a hidden set to an experiment baseline. Repeated hide
  requests do not append duplicate markers. Keep the marker when optimizing
  the experiment and when new results arrive for that set.
- Milestones: [x] record and storage behavior; [x] set-page action;
  [x] tests, documentation, and verification.
- Verification: `make check` and `CI=1 make test` passed (133 catalog
  tests and 183 browser tests). An isolated API/Azurite smoke test verified
  baseline and missing-set guards, one `X` record for repeated hide requests,
  exclusion from lists and comparisons, direct reads, future uploads, and
  retention through optimization.

## Unified project card editing

- Outcome: Replace the project card's rollover editors with a small edit button
  opening one dialog for emoji, note, and ground truth name.
- API: Replace the separate project ground-truth update endpoint with a single
  full project display payload at `PUT /api/projects/{projectName}/display`.
  Require all three fields (null clears one) to prevent accidental erasure by
  outdated clients; keep experiment card editing and its endpoint unchanged.
- Milestones: [x] combined storage/API contract; [x] project card and dialog;
  [x] browser/backend tests, docs, and verification.
- Verification: `make check` and `CI=1 make test` passed (138 catalog tests,
  72 UI unit tests, and 185 browser tests). An isolated API/Azurite test
  confirmed a combined Unicode save, clearing, required payload fields,
  removal of the old route, project-list responses, and preservation of
  baseline and unrelated container metadata.
- Refinement: Project cards retain the shared inline emoji icon/pulldown in
  addition to the edit dialog. Inline emoji updates send the full project
  display payload to preserve ground truth and note; those two fields remain
  editable only in the dialog.
- Experiment cards now also show a lower-right edit button and dialog for emoji
  and note. Their inline emoji picker stays available and preserves the note;
  note editing is no longer inline. The experiment display API is unchanged.
- Verification after this refinement: `make check` and 34 focused browser
  tests passed for experiment/project cards, navigation, and creation dialogs.
- Layout refinement: Align the experiment card emoji and note along the bottom
  of cards in the same row, even when their hypotheses have different heights.
  A browser layout test checks their footer coordinates.
- Navigation refinement: Let the experiment card's main button fill all space
  above the footer, leaving emoji, note, and edit controls outside its click
  target. Browser tests cover blank-space navigation and footer independence.

## Direct project lookup

- Outcome: Add `GET /api/projects/{projectName}` returning the same project
  metadata as the collection route, without enumerating every project.
- Scope: Use the detail route for direct URL loads of project, experiment, set,
  and chart pages. Keep collection requests for project lists, comparison
  selection, and background tasks that genuinely need all projects.
- Milestones: [x] storage/API lookup and not-found behavior; [x] UI routing and
  browser/API coverage; [x] docs and operator skill; [x] validation.
- Verification: `make ci` passed (139 catalog tests, 72 UI unit tests, and
  198 browser tests). An isolated read-only API smoke test confirmed that
  the detail response matches the project list and a missing project returns
  404. Browser tests verify that direct project, experiment, set, and chart
  links fetch only the named project.
