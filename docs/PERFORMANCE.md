# PR 210 performance record

## Scope of the rewrite

The revised implementation preserves the existing response contracts and uses
ASP.NET Core Brotli/Gzip compression (`Fastest`) and Newtonsoft deserialization.
It reuses container properties/existence checks only within an API request.
Concurrent callers share the pending lookup; failed lookups can retry, and
project metadata writes invalidate the entry.

Single-pass grouping/aggregation, hash-set tag filtering, parallel independent
reads, parallel chart requests, and mutation-aware in-flight UI GET deduplication
remain. The original, opt-in `AZURE_STORAGE_CACHE_FOLDER` disk cache is unchanged.
There is no new cross-request experiment, comparison, or response-body cache.

| Original mechanism | Decision and reason |
| --- | --- |
| Detailed HTTP/storage telemetry | Keep; register the actual `ExperimentCatalog.Catalog` meter, count failed attempts, and document the metrics actually emitted. |
| Built-in Brotli/Gzip compression | Keep; reduces transmitted bytes without removing fields. |
| Custom compression and compressed-variant cache | Remove; duplicates framework negotiation and incorrectly accepted Brotli with `q=0.0`. |
| API ETag/304 response-buffering middleware | Remove with custom compression; its 16 MiB limit was checked only after buffering the entire response. Framework static-file validators and immutable caching for hashed assets remain. |
| Compact comparison/chart projections and UI hydration | Remove; preserve one complete response contract. Compact results dropped runtime and replaced creation timestamps; reconstructed fields could diverge from server behavior. |
| Cross-request parsed/raw experiment and comparison caches | Remove; entry-count caps were not memory budgets, and shared result graphs required defensive copying. Container metadata reuse is request-local instead. |
| Handwritten mapping using `Utf8JsonReader` | Remove; standard Newtonsoft deserialization preserves existing field/converter behavior, including accepted mixed-case properties. |
| Whole-container snapshots for individual reads | Remove; keep the existing targeted reads, compaction checks, conditioned downloads, and append-block metadata rather than enumerate an entire project to answer one request. |
| Read-only iteration copies and stable aggregate timestamps | Remove the cache/ETag-specific behavior; freshly deserialized experiments retain the existing in-place reduction and aggregate timestamp semantics. |

## Revised measurements

The reproducible runner is `scripts/performance/Benchmark.csproj`. Its fixture
uses 20 sets, 50 numeric metrics, 5 iterations, and **40 assumed refs**: 4,000
results in the main experiment, plus a separate 200-result project baseline.
Every numeric metric uses `Average`. The fixture is deterministic, uses one
local Azurite account, and disables the pre-existing disk cache.

For each endpoint/encoding, the runner alternates requests to baseline and
rewrite, discards two warm-ups, and reports seven-sample medians. These are warm
runtime measurements, **not application-cache hits**. Responses are compared
after decompression; only generated aggregate `created` timestamps are excluded
from comparison. Raw set results, CSV, and JSONL must match byte for byte.
The runner also checks that `br;q=0.0, gzip;q=1.0` selects gzip.

Measured on December 15, 2026, using macOS ARM64, .NET 10.0.2, Release builds,
and local Azurite. Builds and browser tests were stopped during the timed run.
This fixture differs from the original author's workload, so these numbers
must not be directly compared with the historical results below.

| Endpoint | Baseline p50 ms | Rewrite p50 ms (Brotli) | Baseline body bytes | Brotli body bytes | Gzip body bytes | Brotli size reduction |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Compare | 230.8 | 171.9 | 290,846 | 58,964 | 44,239 | 4.93x |
| Compare by ref | 133.1 | 99.2 | 1,425,818 | 260,289 | 125,940 | 5.48x |
| Set results | 112.0 | 102.9 | 1,827,065 | 233,055 | 184,275 | 7.84x |
| Metrics CSV | 138.9 | 150.4 | 1,046,745 | 174,559 | 56,133 | 6.00x |
| JSONL download | 25.5 | 27.9 | 6,495,402 | 530,219 | 1,165,570 | 12.25x |

Baseline does not enable HTTP compression. Both rewrite providers use
`CompressionLevel.Fastest`; Brotli is first for equal client preferences.
Gzip compressed the numeric JSON/CSV fixture better, while Brotli compressed
the raw JSONL better. Body-byte measurements exclude headers and framing.
Raw results for all three encodings are in
[`pr210-benchmark-results.json`](pr210-benchmark-results.json).

### Revised estimates and limitations

- On this fixture, compare endpoints were about **25% faster**, not 60x.
  Uncompressed requests also improved (249.0 to 175.9 ms for compare;
  134.1 to 99.4 ms for compare-by-ref), separating the CPU/read-reuse benefit
  from compression.
- Full response bodies were **4.9-12.3x smaller with Brotli**. No fields were
  removed. Actual ratios depend on metric precision, annotations, URLs, and
  other data entropy.
- Untagged comparison storage operations are estimated to drop from **16 to
  11**, and set-result operations from **10 to 7**. Baseline counts are
  source-checked estimates consistent with the original report; rewrite
  counts (11, 11, 7, 5, and 6 for the rows above) were observed in headers.
- Full source blobs are still read for each request with disk caching
  disabled: approximately 6.82 MB for each comparison and 6.50 MB for set
  results. There is **no claim of the original 143x storage-byte reduction**.
- CSV and JSONL exports were slightly slower locally with Brotli. Compression
  trades CPU for fewer network bytes; this run does not establish a universal
  latency win, an Azure-production speedup, or a combined UI-journey speedup.
- No extra cross-request data retention is introduced. Existing full-read
  buffers and transient aggregation allocations remain; this is not a
  constant-memory claim or a measured peak-memory budget.

### Verification

The rewrite captured failing regressions for field preservation, Newtonsoft
compatibility, cross-request object sharing, meter registration, transport
failure accounting, and UI reconstruction before fixing/removing those paths.
All nine focused backend regressions and four UI API cases now pass.
`make check` passed; the full suites passed 397 .NET cases (four opt-in storage
integration cases skipped), 21 Python cases, 112 UI unit cases, and 271 browser
cases. The `make ci` x86 browser container crashed under emulation on this ARM
host; the identical pinned Playwright version passed all 271 cases in its native
ARM image. The benchmark build/format checks, full-response equivalence checks,
and gzip negotiation check also passed.

### Reproduction

Use an isolated local emulator. The following account/key is a public test
fixture, not a production credential:

```sh
docker run --rm --name catalog-performance \
  -p 127.0.0.1:11000:10000 \
  -e AZURITE_ACCOUNTS='bench:cHIyMTAtbG9jYWwtYmVuY2htYXJrLW9ubHk=' \
  mcr.microsoft.com/azure-storage/azurite \
  azurite-blob --blobHost 0.0.0.0 --skipApiVersionCheck --silent --inMemoryPersistence
```

In the shells used for the API processes and runner:

```sh
export BENCHMARK_STORAGE_CONNECTION_STRING='DefaultEndpointsProtocol=http;AccountName=bench;AccountKey=cHIyMTAtbG9jYWwtYmVuY2htYXJrLW9ubHk=;BlobEndpoint=http://127.0.0.1:11000/bench;'
export AZURE_STORAGE_ACCOUNT_CONNSTRING="$BENCHMARK_STORAGE_CONNECTION_STRING"
export AZURE_STORAGE_CACHE_FOLDER='' OPEN_TELEMETRY_CONNECTION_STRING='' OIDC_AUTHORITY=''
export ENABLE_DOWNLOAD=true
```

Run a clean `main` baseline at commit
`23bde2af139d4656d13a5a93ee4f103372973a14` with `PORT=16010`, and the rewrite with
`PORT=16011`, in separate terminals/checkouts:

```sh
PORT=16010 dotnet run --project /path/to/baseline/catalog/exp-catalog.csproj -c Release --no-launch-profile
PORT=16011 dotnet run --project catalog/exp-catalog.csproj -c Release --no-launch-profile
```

When both APIs are ready, run from the rewritten checkout:

```sh
dotnet run --project scripts/performance/Benchmark.csproj -c Release -- \
  http://127.0.0.1:16010 http://127.0.0.1:16011
```

The runner overwrites only the `pr210-benchmark` fixture in the selected local
emulator and rejects non-loopback storage/API URLs. Stop the APIs and emulator
after measuring. Avoid concurrent builds/browser tests during the timed run.

## Original reported results (historical, not rewrite claims)

Source: the original PR 210 description at head
`2d5eb9396482c1187868de2019b9b8c4ec9ce6d8`. These are the author's reported
measurements, not independently reproduced here. They combined all the original
mechanisms, including the removed projections and cross-request caches.

Original setup: local Release build and Azurite, 3 projects, 9 experiments,
42 sets, 14,400 results, `perf-bench/reranker-models/cohere-v3`, median of 7 runs.

### Original UI journeys

| Journey | Latency before / after (ms) | Speedup | HTTP body bytes before / after | Storage bytes before / after |
| --- | ---: | ---: | ---: | ---: |
| Experiment page, fresh | 1,946.9 / 7.6 | 256.5x | 79,237 / 4,065 | 6,357,574 / 29,997 |
| Experiment page, revisit / ETag | 1,964.2 / 6.4 | 305.9x | 79,236 / 0 | 6,357,574 / 29,997 |
| Set drilldown, fresh | 658.0 / 28.0 | 23.5x | 994,780 / 74,242 | 2,122,441 / 29,997 |
| Chart page, fresh | 2,933.0 / 81.6 | 36.0x | 4,204,342 / 96,547 | 9,518,693 / 79,992 |
| Combined | 7,502.0 / 123.6 | 60.7x | 5,357,595 / 174,854 | 24,356,282 / 169,983 |

The original combined claims were **60.7x faster**, **30.6x fewer HTTP bytes**,
and **143.3x fewer storage bytes**. They are withdrawn for the rewrite.

### Original endpoints

| Endpoint | Latency before / after (ms) | HTTP body bytes before / after | Storage RPCs before / after | Reported storage-byte reduction |
| --- | ---: | ---: | ---: | ---: |
| `/api/projects` | 2.18 / 2.11 | 198 / 100 | 1 / 1 | 1.0x |
| `/experiments` | 17.09 / 2.78 | 1,601 / 560 | 22 / 1 | 3.0x |
| `/compare` | 787.68 / 3.21 | 26,301 / 3,937 (0 on 304) | 16 / 2 | 211.3x |
| `/compare` with tags | 644.18 / 2.88 | 26,405 / 3,996 (0 on 304) | 19 / 2 | 211.4x |
| `/compare-by-ref`, full | 595.72 / 24.31 | 994,616 / 157,351 | 16 / 2 | 211.3x |
| `/compare-by-ref`, compact | 595.72 / 20.51 | 994,616 / 74,172 (0 on 304) | 16 / 2 | 211.3x |
| `/sets/{set}`, full | 318.58 / 25.84 | 695,074 / 42,081 | 10 / 1 | 105.8x |
| `/sets/{set}?fields=chart` | 318.58 / 12.51 | 695,074 / 15,339 | 10 / 1 | 105.8x |
| `POST /meaningful-tags` | 324.20 / 8.90 | 1,144 / 457 | 21 / 1 | 107.0x |
| `/metrics?format=csv` | 317.58 / 14.73 | 193,239 / 60,767 | 5 / 1 | 105.7x |
| `/download` | 304.83 / 3.77 | 1,056,993 / 97,435 | 6 / 1 | 105.7x |

The full-response rows above still used the original cross-request caches and
custom compression. Their speedups cannot be carried forward just because the
rewrite also returns full responses.
