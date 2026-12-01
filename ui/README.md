# Catalog UI

## Type Checking

`npm run check` runs `svelte-check --tsgo` with TypeScript 7.0.2, installed
under the `@typescript/native` npm alias. TypeScript 6 remains installed as
`typescript` for Svelte tooling that uses its JavaScript API and declares
TypeScript 5/6 peer compatibility. Do not replace that package with TypeScript 7
or bypass peer checks. The generated `.svelte-check/` cache is ignored.

Playwright is pinned to stable 1.63.0 rather than the registry's prerelease
`latest` tag. Update its test package and browser image together.

## Card Display

Project cards always show a compact **GROUND TRUTH** label above the emoji and
note, with **Unknown** until a name is entered.
Hover or focus the emoji (the faint star when empty) to choose one of 16 emojis
or **No emoji** directly on the project card. Use the small edit button in the
lower-right corner to open a dialog for the emoji, ground truth name, and note.
Ground truth and note (40 characters each) are editable only in that dialog.
Both paths send all three display fields in one update, preserving the other
values when changing the emoji inline. Cancel or Escape leaves dialog edits
unchanged; fields can be emptied individually and saved. Save errors remain
visible by the relevant control.

Experiment cards use the same inline emoji selector and lower-right edit
button. Their emoji and read-only note sit at the bottom of each card,
including beside cards with longer hypotheses; the note is editable alongside
the emoji in the dialog. Changing the emoji inline preserves the existing
note. The rest of the experiment card opens the experiment, including empty
space above the footer. Project display fields live in container metadata,
and experiment display fields live in the experiment blob metadata. Neither
changes comparison data. The projects API returns the value as
`ground_truth`; experiment and set pages show it as **GRND TRUTH** after the
hypothesis, or **Unknown** when unset.
Opening a project card uses the already-loaded project. Opening a project,
experiment, set, or chart URL directly fetches only that project from
`GET /api/projects/{projectName}` instead of listing all projects.

The loading spinner is served from the same URL prefix as the UI, so it works
both at the domain root and behind a virtual directory such as `/catalog/`.

## Hiding Sets

On a set detail page, **hide this set** prompts for confirmation and returns to
the experiment when the set is hidden. Hidden sets are excluded from set lists
and automatic comparisons, while their results remain available by direct
link. Active experiment and project baselines cannot be hidden; choose a
different baseline first.

## Metric Formatting

Metric-definition tags can opt numeric values into specialized display formats. The
underlying values remain numeric and are unchanged for storage, aggregation,
comparison, filtering, and export.

- `elapsed_time` treats the metric value as milliseconds and displays at most two
  adjacent units. For example, `1500` displays as `1s 500ms`, `62000` as `1m 2s`,
  and `3900010` as `1h 5m`. Values are rounded normally at the precision of the
  smaller displayed unit. Negative or non-finite absolute values display as
  `-`; signed comparison deltas retain their sign. This formatting is used in
  comparison values and summaries (deviation and range) and on distribution
  chart axes. Charts clamp an inferred elapsed-time axis to zero, but honor
  explicit metric-definition `min` and `max` bounds.
- Metrics without a specialized formatter use comma-separated numeric values
  while retaining the precision appropriate to their aggregate type. This
  grouped formatting applies to comparison values, counts, costs, and
  statistics; chart axes may abbreviate large values as `k` or `M`.

## Comparison Legend And Toggles

The experiment comparison page can show aggregate comparison metadata directly
in each metric cell:

- `xN` is the aggregate `count`: the number of metric observations represented
  by that aggregate.
- `(M refs)` is `unique_refs`: the number of distinct non-null refs that
  contributed to that aggregate metric.
- `WIN W` is the number of shared refs where the set's per-ref aggregate beats
  the active comparison target's per-ref aggregate.
- `TIE T` is the number of shared refs where the set's per-ref aggregate exactly
  equals the active comparison target's per-ref aggregate.

WIN and TIE appear alongside the other summary statistics, while the count and
unique-ref count remain at the end of the core metric display:

```text
[value] [difference] (CV ..., DEV ..., RNG ..., WIN [winning-refs],
TIE [tied-refs]) ... x[number-of-values] ([unique-refs] refs)
```

Important details:

- **Select**, immediately after Experiment Baseline in the table header, opens
  a modal to choose a project, experiment, and set. The selected target replaces
  the Experiment Baseline column (and its set-detail row and chart group); its
  header always shows the source experiment and shows the project when it
  differs from the current view.
  The modal's set menu shows annotations beneath each set name, just like the
  comparison-column set menu. Options are loaded without tag or ref filters
  from the project and experiment selected in the modal.
  **Reset** replaces **Select** while the override is active.
  The selection is an override in the shared URL `config` (`comparison_target`)
  and remains active across project and experiment navigation until **Reset**
  is pressed. The Experiment Baseline header is green by default and turns gold
  for an active comparison target; set details, charts, and baseline-mode tag
  impact use the same target.
  **Reset** restores the experiment baseline; neither action changes the
  stored baseline designations. Cross-project selections show a warning in the
  selection modal, not on the comparison pages.
  Set details show a highlighted override status directly above the results
  table, so the active comparison is visible beside the data.
  Their results use the current project's metric definitions, but current-project
  tag filters are not applied to the imported set. Stored statistics are not
  displayed with an override.
- The **Project Baseline** column is shown by default. Its **Show** toggle can
  hide the column without changing the experiment baseline used for comparisons;
  the choice is saved in shared URL configuration as `show_project_baseline`.
- Project Baseline and Experiment Baseline headers identify their source
  experiment above the set name, including when it is the current experiment.
- `WIN` is shown by default on the experiment comparison page.
- `TIE` is hidden by default until the user enables the toggle.
- Wins use metric direction from the `lower-is-better` metric-definition tag;
  when the tag is absent, higher values win.
- Ties use exact equality. Version 1 does not apply any tolerance.
- Only shared refs with numeric values on both the candidate aggregate and the
  active comparison target aggregate are paired.
- The active comparison target does not show `WIN` or `TIE` counts for itself.
- These fields are response-only comparison metadata, not persisted metric
  values.

## Metric Descriptions In The UI

Metric definitions can include an optional `description` field. When present,
the experiment comparison page can display the text in italics on a line below
the corresponding metric row. Use the **Metric Desc** option in the
**Show** controls to reveal these rows. The option is hidden by default
and is persisted in shared URL configuration as `show_desc`.

Descriptions are presentation metadata only. They help users understand what a
metric means, but they do not affect metric submission requirements, stored
results, aggregation behavior, or analysis semantics.

## Chart Annotations

Distribution-chart permutation labels show only set-level annotations (annotation
records without a reference ID). Annotations attached to individual results are
not shown on the axis. Reference filtering restricts plotted values without
removing the set's annotations.

## Paired Comparison Charts

Open an experiment's **charts**, then choose **paired comparison** from the
Chart menu. Distribution remains the default. Choose **From set**, **To set**,
and a metric; the swap button reverses the comparison. The active experiment
baseline (or comparison-target override) is the default From set. Project
baselines and the current experiment's sets are also available, identified by
their full project/experiment/set paths.

Usage guidance appears alongside the relevant controls, transition matrix,
Sankey, and metric table. **Excluded cases** appears
only when some cases cannot be paired; expand it for the counts.

The view pairs the catalog's existing per-reference aggregates by reference ID,
not row position. Repeated iterations are aggregated by the API before pairing,
including custom aggregate functions; iteration numbers are not paired.
n counts matched references, not iterations. Active tag filters and reference
boundaries apply through that same API. Unmatched refs and missing/non-finite
metric values are excluded and reported, with a separate eligible sample size
for every metric. Each eligible reference has equal weight.
The paired metric selector reflects the selected sets' per-reference metrics,
including custom metrics absent from raw results or whole-set aggregates.

- The metric table shows each metric's mean paired **To − From** change,
  95% confidence interval, and **Coverage (eligible/total refs)**, such as
  `100/104`. The selected chart shows the same coverage, including `0/total`
  when no scores qualify. Eligible references have finite scores in both sets;
  total references are all distinct reference IDs present in either set,
  including unmatched references and those with missing scores. Active filters
  apply before counting. Missing scores can change which cases support each
  metric; unmatched-reference details remain under **Excluded cases**.
  These are means of reference-level changes, not necessarily changes in the
  whole-set aggregate (for example, totals or micro-averaged scores).
- Confidence intervals use the 2.5th and 97.5th percentiles of 2,000 deterministic
  bootstrap resamples of the reference pairs. Fewer than two pairs has no
  interval; constant changes have zero-width intervals. These are exploratory,
  unadjusted intervals, not a significance test or correction for comparing
  many metrics. Small or constant samples can give unreliable intervals.
  These reference-level intervals estimate the mean paired change, not the
  variation expected across full reruns. Inference and evaluator variability
  are not separately estimated.
- The transition matrix and Sankey use identical named score bands and counts.
  The matrix labels the column axis **To: [set] →** and the row axis
  **From: [set] ↓**; hover a set name for its full project/experiment/set path.
  Edit each row's label and numeric **Starts at** value; names appear in matrix
  headers, Sankey legends, and tooltips, with ranges retained for context.
  The first band covers all scores below the next band's start. Later bands
  include their starting value; starts must be finite and strictly increasing,
  and labels must be nonempty and unique. Displayed boundaries preserve numeric
  precision in raw metric units (milliseconds for elapsed-time metrics).
  Add or remove rows for 2–6 bands.
  Drag a row's leading grab handle to reorder bands by starting score after
  adding a band; labels and starts move together. Keyboard users can focus a
  handle and use the Up/Down arrow keys. The first, unbounded-low band stays fixed.
  Defaults are Low/Medium/High with starts `0.5, 0.8` for a defined
  0–1 scale; other scales split their defined (or jointly observed) range into
  thirds. Bands are descriptive, not inferred correctness labels. Reset
  restores defaults for the selected metric. Names and starts remain scoped to
  each metric while the paired chart is open; they do not update metric definitions.
  Matrix cells have a light green tint for a better band, yellow for the same
  band, and red for a worse band, respecting `lower-is-better`. Tint intensity
  is fixed, not a second encoding of the count; tooltips identify the outcome.
  Matching colored badges above the matrix total the cases in better, same,
  and worse bands. These sum the matrix cells, not the exact-score win counts.
- **Observed improved/regressed** counts compare exact per-reference aggregate
  changes and respect the `lower-is-better` definition tag. They are not
  statistically established improvements or regressions for individual cases.
  They are distinct from **Band changed**:
  an improvement can remain in the same band. Sankey ribbons are colored by
  their source band; the legend lists each band's From and To counts.

These charts are read-only and do not write stored statistics or change baselines.

## Data And File Access

The experiment page's **download** dialog provides three data-access workflows:

- **download** retrieves the complete stored experiment JSONL.
- **export** retrieves raw per-iteration metrics as a notebook-friendly CSV.
- **manifest** retrieves JSONL containing the exact stored artifact URIs for
  inference files, evaluation files, or both. The dialog includes Python
  examples for reading metric exports and downloading artifacts directly with
  `DefaultAzureCredential`.

The dialog operates at experiment scope. Set-scoped JSON/CSV metric exports and
JSON/JSONL manifests are also available through the
[`/api/analysis` endpoints](../catalog/README.md#export-raw-metrics). Metric
CSV rows use `(set, ref, iteration)` join keys; retrieval metrics are split into
`.found` and `.expected` columns containing JSON arrays. Manifest downloads are
location lists only: the catalog does not proxy files or build ZIP archives.
The Python artifact example requires `azure-identity` and
`azure-storage-blob`, a supported `DefaultAzureCredential` login, and blob
authorization for every listed URI.

## Free Filter

The free filter allows you to narrow down ground-truth results to those meeting specific criteria. This is essential when evaluating experimentation results to identify patterns, regressions, improvements, or unexpected behaviors across your test cases.

### Basic Syntax

- **Metric values**: `[metric_name]` - Access a metric from the current experiment set
- **Baseline values**: `[baseline.metric_name]` - Access a metric from the experiment baseline
- **Raw metric fields**: `result.metrics["metric_name"].field` - Access fields such as `value`, `std_dev`, `coefficient_of_variation`, `normalized`, `p_value`, `ci_lower`, `ci_upper`, `range_min`, `range_max`, and `count`
- **Raw baseline fields**: `baseline.metrics["metric_name"].field` - Access the same fields from the experiment baseline
- **Reference ID**: `ref` - The ground-truth reference identifier
- **Operators**: `<`, `<=`, `>`, `>=`, `==`, `!=`, `===`
- **Logical operators**: `AND`, `OR` (case-insensitive)
- **Grouping**: `( )` - Use parentheses to control evaluation order
- **Null checks**: `== null`, `!= undefined`, etc. - Check for missing metrics

The bracket shorthand targets metric values. For example, `[generation_correctness]` is equivalent to `result.metrics["generation_correctness"].value`, and `[baseline.generation_correctness]` is equivalent to `baseline.metrics["generation_correctness"].value`.

### Use Cases & Examples

#### 1. Finding Poor Performers

Identify ground-truths where a specific metric falls below acceptable thresholds:

```text
[generation_correctness] < 0.8
```

Find cases where retrieval completely failed:

```text
[retrieval_recall] == 0
```

#### 2. Comparing Against Baseline

Find regressions where the current experiment performs worse than baseline:

```text
[generation_correctness] < [baseline.generation_correctness]
```

Find improvements over baseline:

```text
[generation_correctness] > [baseline.generation_correctness]
```

#### 3. Investigating Trade-offs

A common scenario: retrieval got worse but generation still improved (perhaps due to better prompting or model changes):

```text
[retrieval_recall] < [baseline.retrieval_recall] AND [generation_correctness] > [baseline.generation_correctness]
```

The inverse - retrieval improved but generation got worse (potential prompt or model issues):

```text
[retrieval_recall] > [baseline.retrieval_recall] AND [generation_correctness] < [baseline.generation_correctness]
```

#### 4. Finding Specific Ground-Truths

Look up a specific ground truth by reference ID:

```text
ref == "TQ10"
```

Search for multiple specific ground truths:

```text
ref == "TQ10" OR ref == "TQ25" OR ref == "GT100"
```

#### 5. Combined Threshold Analysis

Find cases where both retrieval and generation are poor:

```text
[retrieval_recall] < 0.5 AND [generation_correctness] < 0.5
```

Find high-performing cases to understand what's working:

```text
[retrieval_recall] >= 0.9 AND [generation_correctness] >= 0.9
```

#### 6. Detecting Significant Changes

Find cases with major regressions (dropped by more than 20%):

```text
[generation_correctness] < [baseline.generation_correctness] * 0.8
```

Find cases with significant improvements:

```text
[generation_correctness] > [baseline.generation_correctness] * 1.2
```

Find cases where the absolute value difference is meaningful:

```text
[generation_correctness] - [baseline.generation_correctness] > 0.05
```

Find cases where the absolute difference is large in either direction:

```text
Math.abs([generation_correctness] - [baseline.generation_correctness]) > 0.10
```

#### 7. Filtering on Aggregate Statistics

Find noisy aggregate metrics by standard deviation:

```text
result.metrics["generation_correctness"].std_dev > 0.10
```

Find unstable aggregate metrics by coefficient of variation:

```text
result.metrics["generation_correctness"].coefficient_of_variation > 0.20
```

Use a fallback CV calculation when `coefficient_of_variation` is not present:

```text
result.metrics["generation_correctness"].std_dev / Math.abs(result.metrics["generation_correctness"].value) > 0.20
```

Find statistically significant rows:

```text
result.metrics["generation_correctness"].p_value < 0.05
```

Compare baseline and current standard deviation:

```text
result.metrics["generation_correctness"].std_dev > baseline.metrics["generation_correctness"].std_dev * 1.5
```

#### 8. Analyzing Latency and Cost

Find slow responses that might need optimization:

```text
[latency] > 5000
```

Find cases where latency increased but quality also improved (acceptable trade-off analysis):

```text
[latency] > [baseline.latency] AND [generation_correctness] > [baseline.generation_correctness]
```

#### 9. Multi-Metric Analysis

Complex queries for deep analysis - find cases where retrieval stayed the same or improved, but generation regressed:

```text
[retrieval_recall] >= [baseline.retrieval_recall] AND [generation_correctness] < [baseline.generation_correctness]
```

Find cases where the model is struggling despite good retrieval:

```text
[retrieval_recall] > 0.9 AND [generation_correctness] < 0.7
```

#### 10. Checking for Missing Metrics

Find ground-truths where a metric was not computed (useful for identifying evaluation gaps):

```text
[retrieval_recall] == null
```

```text
[generation_correctness] == undefined
```

Find cases where baseline exists but current experiment is missing the metric:

```text
[generation_correctness] == null AND [baseline.generation_correctness] != null
```

#### 11. Using Parentheses for Complex Logic

Parentheses allow you to group conditions and control evaluation order:

```text
([retrieval_recall] < 0.5 OR [retrieval_precision] < 0.5) AND [generation_correctness] > 0.8
```

Find cases where either metric regressed while the other improved:

```text
([retrieval_recall] < [baseline.retrieval_recall] AND [generation_correctness] > [baseline.generation_correctness]) OR ([retrieval_recall] > [baseline.retrieval_recall] AND [generation_correctness] < [baseline.generation_correctness])
```

Complex threshold with fallback - check baseline only if current metric exists:

```text
[generation_correctness] != null AND ([generation_correctness] < 0.7 OR [generation_correctness] < [baseline.generation_correctness])
```

### Tips

- Use the metrics dropdown to see available metric names
- Filters apply only to the currently displayed set
- The count indicator (e.g., "15 of 495") shows how many results match your filter
- Click "Clear" to reset and see all results
