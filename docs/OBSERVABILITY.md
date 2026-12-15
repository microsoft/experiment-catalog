---
title: Experiment Catalog Observability
description: Observability standards and service level objectives for diagnosing and operating experiment-catalog workflows.
ms.date: 2026-09-02
ms.topic: reference
---

## Experiment Catalog Observability

## Goal

Make agent and harness workflows diagnosable without reproducing locally.

## Service level objectives

The service level objectives (SLOs) below define operational targets for availability, latency, and release reliability.

| SLO               | Target                                                 | Measurement window | Source                                     |
| ----------------- | ------------------------------------------------------ | ------------------ | ------------------------------------------ |
| API availability  | >= 99.5% successful requests                           | 30 days            | HTTP telemetry from OpenTelemetry exporter |
| Read latency      | p95 <= 800 ms for read endpoints                       | 30 days            | Request duration metrics by route          |
| Write latency     | p95 <= 1200 ms for write endpoints                     | 30 days            | Request duration metrics by route          |
| CI reliability    | >= 95% pass rate on default branch runs                | 30 days            | GitHub Actions workflow runs               |
| Security response | Triage reported vulnerabilities within 5 business days | Rolling            | Security issue tracking process            |

## Error budget policy

Availability error budget is 0.5% failed requests over a 30-day window.

- When error budget consumption exceeds 50%, prioritize reliability fixes over new feature work.
- When error budget is exhausted, pause feature merges to main until reliability is restored.
- Recovery actions and follow-up work must be documented in issue and pull request threads.

## Current Instrumentation

The catalog service uses OpenTelemetry with the Azure Monitor exporter and a
custom `ExperimentCatalog.Catalog` meter (`catalog/services/CatalogTelemetry.cs`):

- `OpenTelemetry.Instrumentation.AspNetCore` for automatic HTTP tracing.
- `OpenTelemetry.Instrumentation.Http` for outbound HTTP call tracing.
- `Azure.Monitor.OpenTelemetry.Exporter` for export to Application Insights.
- Configuration via `OPEN_TELEMETRY_CONNECTION_STRING` environment variable.
- Custom OpenTelemetry meter `ExperimentCatalog.Catalog` (exported when OpenTelemetry is configured):
  - `catalog.http.request.duration` (histogram, `ms`): end-to-end API duration, tagged by `method` and `status_code`.
  - `catalog.http.response.wire_bytes` (histogram, `By`): response body bytes written after built-in compression, tagged by `method` and `status_code`. HTTP headers and transport framing are excluded.
  - `catalog.storage.rpc.count` (counter, `{call}`) and `catalog.storage.rpc.duration` (histogram, `ms`): storage attempts and time through the Azure pipeline, tagged by `method` and `status_code`. Streaming body consumption can finish later.
  - `catalog.storage.read_bytes` and `catalog.storage.write_bytes` (counters, `By`): response/request body lengths reported by the storage HTTP pipeline; these exclude HTTP headers and are not packet-level measurements.
  - `catalog.cache.hits` and `catalog.cache.misses` (counters): request-local reuse, tagged by `kind=container_properties`. No parsed experiment, comparison, or compressed response cache is retained across requests.
- Per-request diagnostic headers emitted on `/api/*` responses by `RequestTelemetryMiddleware`:
  - `Server-Timing`: `total;dur=..., storage;dur=...;desc="rpcs=...,read=...B", cache;desc="hits=...,misses=..."`
  - `X-Catalog-Storage-Rpcs`, `X-Catalog-Storage-Read-Bytes`, `X-Catalog-Storage-Ms`, `X-Catalog-Cache-Hits`
- Headers describe work completed before the response starts; debug event
  `http.request.completed` records final duration and response body bytes.
  Storage duration sums RPC durations, so parallel calls can exceed wall time.
- Container existence and properties share one lookup per request, including
  concurrent readers. Writes invalidate that request's entry. Background work
  without a request scope fetches fresh properties. Existing opt-in
  `AZURE_STORAGE_CACHE_FOLDER` disk caching is unchanged.

## Request-scoped custom aggregate coverage

When `CUSTOM_AGGREGATE_FUNCTIONS_PATH` is configured, runtime custom aggregate
execution can occur on these request paths:

- `GET /api/projects/{project}/experiments/{experiment}/compare`
- `GET /api/projects/{project}/experiments/{experiment}/sets/{set}/compare-by-ref`
- `POST /api/analysis/meaningful-tags`

These requests are covered by the standard ASP.NET Core OpenTelemetry request
traces. The Python subprocess currently contributes timing through structured
application logs rather than a separate custom span or metric stream.

## Preferred Event Fields for New Workflow Logs

The runtime custom aggregate implementation documented below does not yet emit
the full preferred field set on each log record.

- `timestamp`
- `level`
- `event_name`
- `trace_id`
- `run_id`
- `step_id`
- `component`
- `status`
- `duration_ms`

## Event Taxonomy

### Harness Events

- `harness.start`
- `harness.step.start`
- `harness.step.finish`
- `harness.step.fail`
- `harness.check.pass`
- `harness.check.fail`

### Application Events

- `experiment.created`
- `experiment.updated`
- `result.added`
- `statistics.calculated`
- `analysis.started`
- `analysis.completed`

### Append-blob compaction

The compaction protocol emits structured `event_name`, `run_id`, `trace_id`,
`project`, and `experiment` fields on phase transitions:

- `compaction.start`
- `compaction.prepared`: the complete recovery copy has been verified.
- `compaction.restoring`: the source is protected and restoration is beginning.
- `compaction.restored`: source verification and durable recovery state precede
  source lease release.
- `compaction.success`: ordinary reads/writes may resume.
- `compaction.failure`: source protection/recovery state is intentionally retained.
- `compaction.orphan_recovered`: a completed source's leftover lease was taken
  over and released without rewriting data.

`run_id` identifies a compaction attempt and remains stable through recovery;
`trace_id` identifies the current request or background recovery trace. Lease IDs
are ownership credentials and are not logged. Compaction creates a trace even for
background work without an incoming request.

`compaction.owner_lost`, `compaction.owner_release_pending`, and
`compaction.cleanup_pending` include the run/trace fields when available.
Ownership events refer to the account-wide lease and may have no experiment
or run fields. `compaction.owner_busy` is an expected debug event when another
instance or manual request holds global control.
`compaction.recovery_waiting`, `compaction.recovery_failed`, and
`compaction.recovery_scan_failed` identify maintenance discovery/ownership issues.
`compaction.orphan_cleanup_failed` identifies a skipped copy and includes the
exception, `project`, `experiment`, `blob`, `run_id`, and `trace_id`.
`compaction.recovery_project_failed` and `compaction.optimization_project_failed`
include the exception, `project`, `run_id`, and `trace_id` when a project cannot
be processed but other projects can continue. `compaction.optimization_failed`
also includes `experiment` for a skipped optimization candidate, including setup
and eligibility failures. Scan-level run IDs identify the current recovery,
orphan-cleanup, or scheduled-optimization pass rather than a durable journal.
Cancellation and global ownership-check failures propagate instead of being
logged as skippable item failures.
An owner may need up to 60 seconds to expire before another instance can recover.
Alert on repeated recovery failures or a non-complete control record persisting
across multiple recovery scans, or a source remaining leased across scans even
when its journal says `complete`. Cleanup-pending warnings alone do not mean the
experiment is blocked: the source is complete and writes are allowed.

## Current Structured Logs

Runtime custom aggregate execution currently emits these structured `ILogger`
message templates:

- `custom aggregate execution completed for {GroupCount} groups in {DurationMs} ms.`
- `custom aggregate execution timed out after {TimeoutSeconds} seconds.`
- `Failed to get baseline experiment for project {projectName}.` on compare and
  compare-by-ref requests when the project baseline cannot be loaded

Current properties for this feature are therefore request-correlated fields such
as `GroupCount`, `DurationMs`, `TimeoutSeconds`, and `projectName`, alongside
the standard ASP.NET Core request/trace metadata.

Any `stdout` emitted by aggregate imports or `aggregate(results)` functions is
redirected to the Python process `stderr` so it does not corrupt the JSON
protocol. Successful requests do not persist that output as structured logs; on
failure, stderr is surfaced through the HTTP error path instead.

## Logging Rules

- Emit structured logs for machine parsing.
- Keep field names stable over time.
- Include enough context to replay failures.
- Redact secrets and personally identifiable values.
- Use `ILogger<T>` throughout the .NET codebase.

## Metrics

- Smoke-check duration
- Check failure rate (lint/type/test)
- Retry count per run
- Time-to-first-actionable-error
- API request latency (via OpenTelemetry ASP.NET Core instrumentation)
- Blob storage operation duration

## Alerting

- Alert on repeated harness failures in CI.
- Alert on missing observability fields in critical events.
- Alert on regression in smoke-check runtime budget.

## Review cadence

- Review SLO dashboards weekly.
- Review alert quality monthly to reduce noisy or low-value alerts.
- Update SLO targets when architecture or traffic profile changes significantly.
