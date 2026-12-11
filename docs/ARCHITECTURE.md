# Experiment Catalog Architecture

## Purpose

Experiment Catalog is a platform for managing A/B experiments and their
results. It provides a REST API and MCP server for management and analysis, a
Python CLI and notebook API for validated publishing, and a Svelte SPA for
comparison. Evaluation runners remain external integrations that publish their
results through the catalog API or Python client.

## Boundaries

| Boundary           | Input                   | Output                         | Owner                              |
| ------------------ | ----------------------- | ------------------------------ | ---------------------------------- |
| REST API Layer     | HTTP request            | JSON response / DTO            | `catalog/controllers/`             |
| MCP Tool Layer     | MCP tool invocation     | Tool result                    | `catalog/mcp/`                     |
| Domain Services    | DTO / validated request | Domain model / computed result | `catalog/services/`                |
| Runtime Custom Aggregates | Filtered comparison groups | Non-persisted aggregate metrics | `catalog/services/DerivedMetricService.cs` + `catalog/aggregate-runtime/aggregate_runner.py` |
| Storage Layer      | Domain model            | Azure Blob JSON records        | `catalog/services/*StorageService` |
| Configuration      | Environment variables   | Typed config object            | `catalog/config/`                  |
| CLI / Notebook API | CSV or Python result rows | API requests / push report    | `cli/src/experiment_catalog/`      |
| UI Build           | Svelte components       | Static HTML/JS/CSS bundle      | `ui/src/`                          |

## Data Shape Contracts

- Parse and validate external data at controller/MCP boundaries using model binding and custom validation attributes (`catalog/extensions/`).
- Convert to internal typed models (`catalog/models/`) before crossing module boundaries.
- Keep boundary transformation logic centralized and testable.
- Storage records use `StorageRecord` for serialization to Azure Blob storage.
- Statistics (`P`) records include a SHA-256 `metric_definitions_hash` over
  metric names, aggregation functions, and `no-p` eligibility, sorted by ordinal
  metric name before aggregation can infer or mutate definitions. The reader
  and calculator require this fingerprint and the explicit `min_iterations`
  setting to match, alongside baseline/set identity, result counts, sample count,
  and confidence level. Presentation metadata and unrelated tags are excluded.
  Legacy records missing either new field are stale: p-values and confidence
  intervals remain hidden until an eligible background scan or an explicit
  `POST /api/analysis/statistics` request recalculates them. Raw results and
  aggregate values are unaffected; older experiments outside the scan window
  require an explicit request.
  Explicit requests and periodic scans share baseline selection: a local
  experiment uses its selected baseline set or its first set; `:project` uses
  the project baseline's selected set or its last set.
- `BlobCompactionOwnership` owns the account-wide renewable 60-second lease on
  `$root/.experiment-catalog-compaction`. Manual compaction, scheduled batches,
  and recovery scans all acquire it; different experiments do not compact in
  parallel. Ownership loss cancels work; conditional storage operations still
  guard delayed requests that cancellation cannot recall.
  `AppendBlobCompaction` owns the append-blob compaction/recovery protocol.
  Normal result writes remain native concurrent appends. Compaction takes an
  infinite lease on the canonical append blob. The durable per-experiment
  `.compaction/<experiment>-compaction.json` record is guarded by ETag conditions,
  not another control lease. Saves verify global ownership before uploading.
  It stores recovery phases and candidate source lease IDs before lease changes;
  IDs are retained across completed runs because old acquisitions can arrive late.
  A recovery owner changes the source lease ID to fence the previous owner;
  it never breaks the source lease or opens a write window during restoration.
  A unique recovery append blob under `.compaction/` is validated by byte length, SHA-256, ETag,
  and metadata before the canonical blob is reinitialized under its lease.
  The source is not deleted. The `restored` phase is durable before lease
  release, so recovery after an ambiguous release cannot replay old data over
  newly accepted results. Completed backup cleanup is retried independently.
  Recovery discovery uses journals and source properties rather than loading
  experiment data and runs even when scheduled optimization is disabled.
  Sources are checked even for completed journals, so a late acquisition cannot
  leave a source permanently locked. Global-owner scans also delete reserved
  recovery copies whose source exists and is unleased, conditioned on the copy's
  ETag. Copies for leased/missing sources and unknown root-level files are kept.
- Experiment reads reject active compaction and leased sources with retryable
  409 responses. Downloads are buffered with an ETag condition before returning
  data; disk cache entries are published by atomic rename only after a complete
  conditioned read. A read already in flight can finish with its original
  complete generation or receive 409, but cannot publish partial restored data.
  This intentionally buffers raw downloads, unlike the former streaming path.
- An `x: "X"` record with a `set` name is an append-only set tombstone.
  `AzureBlobStorageService` parses it separately from result (`R`) and
  statistics (`P`) records; `Experiment.Sets` excludes tombstoned names while
  retaining the underlying results for direct access and raw downloads.
- Project and experiment card emoji IDs and short notes are mutable
  presentation fields stored in project container and experiment append-blob
  metadata respectively, not in JSONL records. Their REST display endpoints
  validate them; `AzureBlobStorageService` encodes Unicode notes as base64
  UTF-8, preserves baseline and unrelated metadata, and includes them in list
  responses. Blob updates use conditional ETags; container metadata does not
  support If-Match, so project updates are serialized within an API instance
  but concurrent writers across instances can still race. Editing experiment
  metadata changes the blob ETag, so full-content caches keyed by ETag may
  need to download the experiment again.
- A project's optional `ground_truth` is stored as base64 UTF-8 under the
  existing `ground_truth_name_b64` container metadata key alongside its card
  emoji and note, preserving previously saved values. Project listing and
  `GET /api/projects/{projectName}` map it onto the same `Project` model, also
  used by the MCP `ListProjects` tool. Direct UI links fetch one project;
  selection from the project list reuses its existing record. A single project
  display update requires all three fields and preserves the project's
  baseline and unrelated metadata.
- `MetricDefinition` includes optional presentation metadata such as
  `description`. This metadata travels with `metric_definitions` for UI
  rendering, but it is not required for result submission and does not
  participate in aggregation or storage of per-result metric values.
- `CustomLink` validates named HTTP(S) templates and scope-specific placeholders.
  Deployment defaults come from `<SCOPE>_LINK_<name>` environment variables.
  Project GET/PUT `/links` endpoints read/replace a separate `links.json` blob,
  never merged defaults. The UI merges by `(scope, name)` for each owning project,
  URL-encodes substituted values, and resolves `baseline-*` against the active
  comparison target, without modifying result records or baseline designations.
- `cli/src/experiment_catalog/models.py` defines and validates the CSV and
  in-memory result contracts before API writes begin; catalog-side result rules
  can still reject individual rows.
- `ExperimentService.CompareAsync`,
  `ExperimentService.CompareByRefAsync`, and
  `AnalysisService.GetMeaningfulTagsAsync` apply include/exclude filters before
  building runtime custom aggregate groups. An explicit cross-project comparison
  target is the exception: target results are not filtered with the current
  project's tags, but are aggregated with its metric definitions.
- Built-in aggregate-function inference is local to each result group and never
  modifies metric definitions. `Experiment` owns the naming/value-shape rules.
  `AggregateFunctionValidator` checks the filtered groups used by comparison and
  meaningful-tag services before differences or win counts are calculated.
  Conflicting functions for the same metric return HTTP 400 with the metric,
  group names, and functions; comparison checks include per-ref groups.
  Explicitly configured functions take precedence over inference.
- The optional comparison target is a validated project/experiment/set triple
  in read-only API requests and the UI's encoded URL configuration. It does not
  modify stored baseline designations or statistics; overridden comparisons do
  not attach stored baseline statistics.
- Aggregate and per-ref comparison requests accept paired `ref-set` and
  `ref-metric` parameters. `ExperimentService` resolves their refs from the
  current experiment's untagged set (including runtime custom per-ref metrics).
  `Experiment.Filter` intersects results with that boundary before tag
  include/exclude logic, including for baselines and cross-project targets.
  An empty boundary stays empty, and stored full-dataset statistics are omitted.
  The UI persists the selection as `ref_filter` in URL configuration; aggregate
  responses expose `ref_filter_refs` so charts can restrict raw iterations too.
  URL `ref_filter` values include their owning `project` and `experiment`.
  The UI removes mismatched, malformed, or legacy unscoped ref filters on URL
  load and navigation, without resetting other display options or tag filters.
- Aggregate comparison metric DTOs can include response-only metadata fields
  such as `aggregate_function`, `unique_refs`, `wins`, and `ties`.
  Built-in reduced metrics expose their resolved `aggregate_function` on set,
  per-ref, and iteration responses without modifying stored definitions or raw
  metrics. The renderer uses it when no explicit function is configured.
  Statistics eligibility uses the resolved per-ref functions on both sides,
  requiring a consistent Average or AverageByRef function and honoring `no-p`.
- Paired comparison charts consume `compare-by-ref` aggregates rather than
  re-aggregating raw iterations in the browser. The UI joins finite metric
  values by ref, computes equally weighted paired changes and deterministic
  paired-ref bootstrap intervals in a cancellable Web Worker, and uses one score-band transition matrix
  for both the heatmap and Sankey. These exploratory client-side statistics
  never modify persisted statistics or baseline selections.
- `DerivedMetricService` serializes each raw result row for Python as
  `{ref?, set?, ground_truth_uri?, inference_uri?, evaluation_uri?, metrics}`.
  Metric values remain numeric, classification strings, or retrieval objects
  shaped as `{found, expected}`.
- Runtime custom aggregate functions receive only stored/raw metrics for their
  group. Their outputs are appended to the response only, are not persisted,
  and are not fed back into later aggregate functions.
- `unique_refs` counts distinct non-null refs represented by an aggregate
  metric. Built-in metrics apply aggregate-function-specific value eligibility;
  runtime custom metrics count refs supplied to the Python function because its
  internal row usage is opaque to the catalog.
- `wins` and `ties` are computed only after the main comparison aggregates are
  built. They pair per-ref candidate and active-comparison-target aggregates by
  shared ref, require numeric values on both sides, respect the
  `lower-is-better` metric-definition tag, and treat equality as exact in v1.

## Module Ownership Rules

| Module                 | Responsibility                                 | Owner boundary   |
| ---------------------- | ---------------------------------------------- | ---------------- |
| `catalog/controllers/` | HTTP request handling, routing, authorization  | API boundary     |
| `catalog/mcp/`         | MCP tool definitions and validation            | MCP boundary     |
| `catalog/models/`      | Typed domain models and request/response DTOs  | Shared contracts |
| `catalog/services/`    | Business logic, storage operations, statistics | Domain core      |
| `catalog/config/`      | Configuration loading and validation           | Infrastructure   |
| `catalog/aggregate-runtime/` | Internal runtime aggregate protocol      | Python boundary  |
| `catalog/user-defined-aggregates/` | Administrator-provided aggregate functions | Deployment boundary |
| `catalog/policies/`    | Policy evaluation (e.g., percent improvement)  | Domain logic     |
| `catalog/extensions/`  | Validation attributes and helper extensions    | Cross-cutting    |
| `catalog.tests/`       | Unit tests for catalog                         | Test boundary    |
| `cli/`                 | CLI, notebook API, CSV parsing and validation  | Client boundary  |
| `ui/`                  | Svelte SPA frontend                            | Client boundary  |

## Execution Flow

1. Entry: HTTP request arrives at Kestrel (`catalog/Program.cs`), an MCP tool is
   invoked, or a caller uses the CLI/Python `Catalog` client.
2. Boundary parse/validate: Controllers validate through model binding and
   custom attributes, MCP tools use `McpValidationHelper`, and the Python client
   validates complete CSV or in-memory result sets before contacting the API.
3. Client orchestration: A push verifies the target experiment and appends each
   result. These calls are sequential and are not one atomic server
   transaction.
4. Core execution: Services perform business logic (experiment management,
   statistics calculation, and analysis). Runtime custom aggregate execution is
   request-scoped for
   `GET /api/projects/{project}/experiments/{experiment}/compare`,
   `GET /api/projects/{project}/experiments/{experiment}/sets/{set}/compare-by-ref`,
   and `POST /api/analysis/meaningful-tags`.
5. Request-scoped Python execution: After filtering, `ExperimentService` or
   `AnalysisService` batches all aggregate groups for the request and invokes
   one fresh Python subprocess through `DerivedMetricService`. A ref boundary
   is resolved first with a separate per-ref batch for its source set.
   `catalog/aggregate-runtime/aggregate_runner.py` loads every non-underscore file from
   `CUSTOM_AGGREGATE_FUNCTIONS_PATH`, exposes the folder on `sys.path` so helper
   modules can be imported, and enforces the shared hard timeout for the full
   request.
6. Comparison annotation: For the main experiment comparison flow,
   `ComparisonMetricCalculator` compares per-ref candidate aggregates against
   the selected target (or the experiment baseline by default) and annotates
   aggregate metric DTOs with response-only `wins` and `ties` counts. The
   active comparison target does not receive those counts.
7. Persistence/output: `AzureBlobStorageService` reads/writes JSON blobs;
   results or push reports are returned to the caller. Runtime custom aggregate
   values and aggregate comparison metadata are merged into response DTOs only
   and do not modify stored results or statistics jobs.
8. Event/log emission: OpenTelemetry traces are exported to Azure Monitor;
   structured logging uses `ILogger`.

## Refactor Checklist

- [ ] Boundary contracts unchanged or versioned.
- [ ] Ownership map still accurate.
- [ ] Integration tests cover boundary paths.
- [ ] Documentation updated in same change.
