<script lang="ts">
  import { onDestroy, tick } from "svelte";
  import { getComparisonByRef } from "../api";
  import { sortMetrics, type ViewConfig } from "../Tools";
  import { ELAPSED_TIME_FORMAT_TAG, formatMetricValue, formatNumber } from "../metricFormatters";
  import {
    pairMetric, defaultBoundaries, createScoreBands, scoreBandBoundaries,
    buildTransitions, layoutSankey, type RefResults, type PairedSummary, type ScoreBand,
  } from "./pairedData";

  interface Props {
    project: string;
    experiment: string;
    sets: string[];
    comparison: Comparison;
    metric: string;
    config: ViewConfig;
    onmetricschange?: (names: string[]) => void;
  }

  let { project, experiment, sets, comparison, metric, config, onmetricschange }: Props = $props();
  type SetOption = { project: string; experiment: string; set: string; id: string; label: string };
  const identity = (entity: { project: string; experiment: string; set?: string }) =>
    JSON.stringify([entity.project, entity.experiment, entity.set]);

  let options: SetOption[] = $derived.by(() => {
    const choices = new Map<string, SetOption>();
    const add = (entity: ComparisonEntity | undefined, role = "") => {
      if (!entity?.set) return;
      const id = identity(entity);
      if (choices.has(id)) return;
      choices.set(id, {
        project: entity.project, experiment: entity.experiment, set: entity.set, id,
        label: `${entity.project}/${entity.experiment}/${entity.set}${role ? ` (${role})` : ""}`,
      });
    };
    add(comparison.comparison_target ?? comparison.experiment_baseline, "comparison baseline");
    add(comparison.project_baseline, "project baseline");
    for (const set of sets) add({ project, experiment, set });
    return [...choices.values()];
  });

  let fromId = $state("");
  let toId = $state("");
  let fromResults: RefResults = $state({});
  let toResults: RefResults = $state({});
  let definitions: Record<string, MetricDefinition> = $state({});
  let status: "loading" | "loaded" | "error" = $state("loading");
  let summaries: PairedSummary[] = $state([]);
  let errorMessage = $state("");
  let bandOverrides: Record<string, ScoreBand[]> = $state({});
  let draggedBand = $state<{ index: number; metric: string } | null>(null);
  let dropBand = $state<number | null>(null);
  let requestId = 0;
  let cancelStats: (() => void) | undefined;
  const cache = new Map<string, Promise<ComparisonByRef>>();

  function computeSummaries(from: RefResults, to: RefResults, names: string[]) {
    return new Promise<PairedSummary[]>((resolve, reject) => {
      const worker = new Worker(new URL("./pairedStats.worker.ts", import.meta.url), { type: "module" });
      const cancel = () => {
        worker.terminate();
        reject(new Error("Comparison changed."));
      };
      cancelStats = cancel;
      const finish = () => {
        worker.terminate();
        if (cancelStats === cancel) cancelStats = undefined;
      };
      worker.onmessage = (event: MessageEvent<PairedSummary[]>) => { finish(); resolve(event.data); };
      worker.onerror = () => { finish(); reject(new Error("Unable to compute confidence intervals.")); };
      worker.postMessage(names.map((name) => ({ metric: name, pairs: pairMetric(from, to, name) })));
    });
  }

  async function loadPair(from: SetOption, to: SetOption) {
    const request = ++requestId;
    cancelStats?.();
    cancelStats = undefined;
    status = "loading";
    const anchor = [to, from].find((option) => option.project === project && option.experiment === experiment)?.set ?? sets[0];
    const load = async (option: SetOption) => {
      const set = option.project === project && option.experiment === experiment ? option.set : anchor;
      if (!set) throw new Error("No current-experiment set is available for comparison.");
      const key = JSON.stringify([project, experiment, set, config]);
      if (!cache.has(key)) {
        cache.set(key, getComparisonByRef(project, experiment, set, config.tags, config.comparison_target, config.ref_filter)
          .catch((error) => { cache.delete(key); throw error; }));
      }
      const response = await cache.get(key)!;
      const entity = [
        response.experiment_set, response.comparison_target,
        response.experiment_baseline, response.project_baseline,
      ].find((candidate) => candidate && identity(candidate) === option.id);
      if (!entity) throw new Error("The selected set is no longer available. Reload Charts to refresh the set list.");
      return { results: entity.results ?? {}, definitions: response.metric_definitions };
    };
    try {
      const [a, b] = await Promise.all([load(from), load(to)]);
      if (request !== requestId) return;
      const names = [...new Set(
        [...Object.values(a.results), ...Object.values(b.results)]
          .flatMap((result) => Object.keys(result.metrics ?? {})),
      )].sort((x, y) => sortMetrics(b.definitions, x, y));
      const calculated = await computeSummaries(a.results, b.results, names);
      if (request !== requestId) return;
      fromResults = a.results;
      toResults = b.results;
      definitions = b.definitions;
      summaries = calculated;
      onmetricschange?.(names);
      status = "loaded";
    } catch (error) {
      if (request !== requestId) return;
      errorMessage = error instanceof Error ? error.message : "Unable to load paired results.";
      status = "error";
    }
  }

  $effect(() => {
    if (options.length < 2) return;
    if (!options.some((option) => option.id === fromId)) {
      fromId = options[0].id;
      return;
    }
    if (!options.some((option) => option.id === toId)) {
      toId = options.find((option) => option.id !== fromId &&
        option.project === project && option.experiment === experiment)?.id ?? options[1].id;
      return;
    }
    // Track filter changes as well as the two selectors.
    JSON.stringify(config);
    void loadPair(options.find((option) => option.id === fromId)!, options.find((option) => option.id === toId)!);
    return () => { requestId++; };
  });

  onDestroy(() => { requestId++; cancelStats?.(); });

  let pairs = $derived(pairMetric(fromResults, toResults, metric));
  let fromOption = $derived(options.find((option) => option.id === fromId));
  let toOption = $derived(options.find((option) => option.id === toId));
  let definition = $derived(definitions[metric]);
  let lowerIsBetter = $derived(definition?.tags?.includes("lower-is-better") ?? false);
  let bands = $derived(bandOverrides[metric] ?? createScoreBands(defaultBoundaries(pairs, definition)));
  let boundaries = $derived(scoreBandBoundaries(bands));
  let transitions = $derived(buildTransitions(pairs, boundaries ?? [], lowerIsBetter));
  let sankey = $derived(layoutSankey(transitions.matrix));
  let sharedRefs = $derived(Object.keys(fromResults).filter((ref) => Object.hasOwn(toResults, ref)).length);
  let fromOnly = $derived(Object.keys(fromResults).length - sharedRefs);
  let toOnly = $derived(Object.keys(toResults).length - sharedRefs);
  let totalRefs = $derived(sharedRefs + fromOnly + toOnly);

  const format = (value: number | null | undefined, name = metric, signed = false) =>
    value == null ? "\u2014" : `${signed && value > 0 ? "+" : ""}${formatMetricValue(value, definitions[name]?.tags, formatNumber, { allowNegative: true })}`;
  const formatBoundary = (value: number) =>
    `${value}${definition?.tags?.includes(ELAPSED_TIME_FORMAT_TAG) ? "ms" : ""}`;
  const bandName = (index: number) => bands[index]?.label.trim() ?? "";
  const bandRange = (index: number) => !boundaries ? "" : index === 0
    ? `< ${formatBoundary(boundaries[0])}`
    : index === boundaries.length
      ? `\u2265 ${formatBoundary(boundaries[index - 1])}`
      : `${formatBoundary(boundaries[index - 1])} to < ${formatBoundary(boundaries[index])}`;
  const bandLabel = (index: number) => `${bandName(index)} (${bandRange(index)})`;
  function updateBand(index: number, patch: Partial<ScoreBand>) {
    bandOverrides[metric] = bands.map((band, i) => i === index ? { ...band, ...patch } : { ...band });
  }
  function addBand() {
    if (bands.length < 6) {
      bandOverrides[metric] = [...bands.map((band) => ({ ...band })), { label: `Band ${bands.length + 1}`, start: "" }];
    }
  }
  function removeBand(index: number) {
    if (index > 0 && bands.length > 2) {
      bandOverrides[metric] = bands.filter((_, i) => i !== index).map((band) => ({ ...band }));
    }
  }
  function moveBand(index: number, target: number) {
    if (index <= 0 || target <= 0 || index >= bands.length || target >= bands.length || index === target) return false;
    const reordered = bands.map((band) => ({ ...band }));
    const [moved] = reordered.splice(index, 1);
    reordered.splice(target, 0, moved);
    bandOverrides[metric] = reordered;
    return true;
  }
  function endBandDrag() {
    draggedBand = null;
    dropBand = null;
  }
  function startBandDrag(event: DragEvent, index: number) {
    if (!event.dataTransfer) return;
    draggedBand = { index, metric };
    event.dataTransfer.effectAllowed = "move";
    event.dataTransfer.setData("text/plain", String(index));
    const row = (event.currentTarget as HTMLElement).closest("tr");
    if (row) event.dataTransfer.setDragImage(row, 0, 0);
  }
  function overBand(event: DragEvent, index: number) {
    if (!draggedBand || draggedBand.metric !== metric || index === 0) return;
    event.preventDefault();
    if (event.dataTransfer) event.dataTransfer.dropEffect = "move";
    dropBand = index;
  }
  function dropOnBand(event: DragEvent, index: number) {
    if (!draggedBand || draggedBand.metric !== metric || index === 0) return;
    event.preventDefault();
    moveBand(draggedBand.index, index);
    endBandDrag();
  }
  async function reorderBandWithKey(event: KeyboardEvent, index: number) {
    if (event.key !== "ArrowUp" && event.key !== "ArrowDown") return;
    event.preventDefault();
    const table = (event.currentTarget as HTMLElement).closest("table");
    const target = index + (event.key === "ArrowUp" ? -1 : 1);
    if (moveBand(index, target)) {
      await tick();
      table?.querySelector<HTMLButtonElement>(`[data-band-handle="${target}"]`)?.focus();
    }
  }
  const bandColor = (index: number) => {
    const last = transitions.matrix.length - 1;
    if (index === (lowerIsBetter ? 0 : last)) return "var(--paired-good)";
    if (index === (lowerIsBetter ? last : 0)) return "var(--paired-bad)";
    return "var(--paired-neutral)";
  };
  const transitionTone = (from: number, to: number) => from === to
    ? "neutral"
    : ((to > from) !== lowerIsBetter ? "good" : "bad");
  const transitionLabel = (from: number, to: number) => from === to
    ? "same band"
    : (transitionTone(from, to) === "good" ? "better band" : "worse band");
  let bandTotals = $derived.by(() => {
    const totals = { good: 0, neutral: 0, bad: 0 };
    transitions.matrix.forEach((row, from) => row.forEach((count, to) => {
      totals[transitionTone(from, to)] += count;
    }));
    return totals;
  });
</script>

<section class="paired-comparison" aria-label="Paired comparison">
  {#if options.length < 2}
    <p class="no-data">At least two available sets are needed for a paired comparison.</p>
  {:else}
    <div class="pair-selectors">
      <label>From set
        <select aria-label="From set" bind:value={fromId}>
          {#each options as option}<option value={option.id}>{option.label}</option>{/each}
        </select>
      </label>
      <button class="btn" aria-label="Swap sets" onclick={() => { [fromId, toId] = [toId, fromId]; }}>⇄</button>
      <label>To set
        <select aria-label="To set" bind:value={toId}>
          {#each options as option}<option value={option.id}>{option.label}</option>{/each}
        </select>
      </label>
    </div>
    <p class="method">Use From for your control and To for the variant you want to evaluate.
      Choose sets with the same evaluation cases and metric meanings.</p>
    {#if status === "loading"}
      <p role="status">Loading paired results...</p>
    {:else if status === "error"}
      <p role="alert">{errorMessage}</p>
      <button class="btn" onclick={() => loadPair(options.find((option) => option.id === fromId)!, options.find((option) => option.id === toId)!)}>Retry</button>
    {:else}
      <p class="method">Iterations are aggregated within each reference before comparison; iteration numbers are not paired.
        n counts matched references, not iterations.</p>
      {#if fromOnly || toOnly || sharedRefs > pairs.length}
        <details class="chart-help">
          <summary>Excluded cases</summary>
          <p>Only in From: {fromOnly}; only in To: {toOnly};
            matching refs without a finite score on both sides for {metric}: {sharedRefs - pairs.length}.</p>
        </details>
      {/if}
      <div class="summary-cards">
        <div><span>Coverage (eligible/total refs)</span><strong data-testid="paired-count">{pairs.length}/{totalRefs}</strong></div>
        {#if pairs.length}
          <div><span>Band changed</span><strong>{boundaries ? transitions.changed : "\u2014"}</strong></div>
          <div><span>Observed improved</span><strong class="good">{transitions.improved}</strong></div>
          <div><span>Observed regressed</span><strong class="bad">{transitions.regressed}</strong></div>
          <div><span>Unchanged</span><strong>{transitions.unchanged}</strong></div>
        {/if}
      </div>
      {#if !pairs.length}
        <p class="no-data">No paired numeric values for metric "{metric}". Choose another metric or set.</p>
      {:else}
        <p class="method">Observed improved/regressed counts describe per-reference aggregate changes,
          not statistically established improvements or regressions for individual cases.</p>
        <section class="panel band-controls" aria-labelledby="score-bands-heading">
          <div class="band-editor-heading">
            <h3 id="score-bands-heading">Score bands</h3>
            <div class="band-actions">
              <button class="btn" onclick={addBand} disabled={bands.length >= 6}>Add band</button>
              <button class="btn" onclick={() => { delete bandOverrides[metric]; }}>Reset bands</button>
            </div>
          </div>
          <p class="method">Name each band and set its starting score in raw {metric} units.
            The first band covers scores below the next band's start; each later band includes its starting value.
            Drag the grab handles to order rows by starting score; the first band stays fixed.
            Keep the same boundaries when comparing different variants. The defaults are starting points, not pass/fail thresholds.</p>
          <div class="table-scroll">
            <table class="band-editor">
              <thead><tr><th scope="col" aria-label="Reorder"></th><th scope="col">Label</th><th scope="col">Starts at (inclusive)</th><th scope="col">Actions</th></tr></thead>
              <tbody>
                {#each bands as band, i}
                  <tr class:dragging={draggedBand?.metric === metric && draggedBand.index === i}
                    class:drop-target={draggedBand?.metric === metric && dropBand === i && draggedBand.index !== i}
                    ondragover={(event) => overBand(event, i)} ondrop={(event) => dropOnBand(event, i)}>
                    <td>
                      {#if i > 0}
                        <button class="band-grab" draggable="true" data-band-handle={i}
                          aria-label={`Reorder band ${i + 1}`} disabled={bands.length <= 2}
                          title="Drag to reorder, or use the Up and Down arrow keys"
                          ondragstart={(event) => startBandDrag(event, i)} ondragend={endBandDrag}
                          onkeydown={(event) => reorderBandWithKey(event, i)}>
                          <svg width="12" height="20" viewBox="0 0 12 20" aria-hidden="true">
                            <g fill="currentColor">
                              <circle cx="3" cy="4" r="1.5" /><circle cx="9" cy="4" r="1.5" />
                              <circle cx="3" cy="10" r="1.5" /><circle cx="9" cy="10" r="1.5" />
                              <circle cx="3" cy="16" r="1.5" /><circle cx="9" cy="16" r="1.5" />
                            </g>
                          </svg>
                        </button>
                      {/if}
                    </td>
                    <td><input aria-label={`Band ${i + 1} label`} value={band.label}
                      aria-invalid={!band.label.trim()}
                      oninput={(event) => updateBand(i, { label: event.currentTarget.value })} /></td>
                    <td>
                      {#if i === 0}
                        <span class="method">Below the next band's start</span>
                      {:else}
                        <input type="number" step="any" aria-label={`Band ${i + 1} starts at`}
                          value={band.start} aria-invalid={!boundaries}
                          oninput={(event) => updateBand(i, { start: event.currentTarget.value })} />
                      {/if}
                    </td>
                    <td>
                      {#if i > 0}
                        <button class="btn" aria-label={`Remove band ${i + 1}`}
                          disabled={bands.length <= 2} onclick={() => removeBand(i)}>Remove</button>
                      {/if}
                    </td>
                  </tr>
                {/each}
              </tbody>
            </table>
          </div>
        </section>
        {#if !boundaries}
          <p role="alert">Give each band a unique, non-empty label and enter finite, strictly increasing start values for bands after the first.</p>
        {:else}
          <div class="transition-charts">
            <section class="panel" aria-label="Transition matrix">
              <h3>Transition matrix</h3>
              <p class="method">Each cell counts cases moving from its row's original band to its column's new band.
                Diagonal cells stayed in the same band, but their scores may still have changed. Off-diagonal cells crossed a band boundary.</p>
              <div class="matrix-legend" role="group" aria-label="Band transition totals">
                <span class="band-total" style:--band-color="var(--paired-good)">
                  <span>Better band</span><strong>{formatNumber(bandTotals.good, 0)}</strong>
                </span>
                <span class="band-total" style:--band-color="var(--paired-neutral)">
                  <span>Same band</span><strong>{formatNumber(bandTotals.neutral, 0)}</strong>
                </span>
                <span class="band-total" style:--band-color="var(--paired-bad)">
                  <span>Worse band</span><strong>{formatNumber(bandTotals.bad, 0)}</strong>
                </span>
              </div>
              <div class="matrix-layout">
                <div class="matrix-axis-from">
                  <span>From:</span>
                  <strong title={fromOption?.label}>{fromOption?.set}</strong>
                  <span aria-hidden="true">↓</span>
                </div>
                <div class="table-scroll">
                <table class="matrix" aria-label={`Transitions from ${fromOption?.label} to ${toOption?.label}`}>
                  <thead>
                    <tr>
                      <th class="matrix-corner" aria-hidden="true"></th>
                      <th scope="colgroup" colspan={transitions.matrix.length} class="matrix-axis-to">
                        To: <strong title={toOption?.label}>{toOption?.set}</strong> <span aria-hidden="true">→</span>
                      </th>
                    </tr>
                    <tr><th class="matrix-corner" aria-hidden="true"></th>
                      {#each transitions.matrix as _, i}
                        <th scope="col">{bandName(i)}<small>{bandRange(i)}</small></th>
                      {/each}
                    </tr>
                  </thead>
                  <tbody>
                    {#each transitions.matrix as row, i}
                      <tr><th scope="row">{bandName(i)}<small>{bandRange(i)}</small></th>
                        {#each row as count, j}
                          <td style:--cell-color={`var(--paired-${transitionTone(i, j)})`}
                            title={`${bandLabel(i)} → ${bandLabel(j)}: ${count} refs (${(100 * count / pairs.length).toFixed(1)}%), ${transitionLabel(i, j)}`}>
                            <span>{count}</span>
                          </td>
                        {/each}
                      </tr>
                    {/each}
                  </tbody>
                </table>
                </div>
              </div>
            </section>
            <section class="panel" aria-label="Sankey transitions">
              <h3>Sankey transitions</h3>
              <p class="method">Read from left to right. Wider ribbons mean more cases, not larger score changes.
                Colors identify the starting band, not whether a change was an improvement.
                Counts below show each band's From → To totals; use the matrix for individual transition counts.</p>
              <div class="sankey-labels"><span>From</span><span>To</span></div>
              <svg class="sankey" viewBox="0 -5 600 330" role="img" aria-label={`Score band transitions for ${pairs.length} paired refs; counts are also shown in the transition matrix`}>
                {#each sankey.links as link}
                  <path d={link.path} stroke={bandColor(link.from)} stroke-width={link.width} fill="none" opacity="0.45">
                    <title>{bandLabel(link.from)} → {bandLabel(link.to)}: {link.count} refs</title>
                  </path>
                {/each}
                {#each sankey.from as node, i}
                  <rect x="4" y={node.y} width="20" height={node.height} fill={bandColor(i)}>
                    <title>From {bandLabel(i)}: {node.count} refs</title>
                  </rect>
                {/each}
                {#each sankey.to as node, i}
                  <rect x="576" y={node.y} width="20" height={node.height} fill={bandColor(i)}>
                    <title>To {bandLabel(i)}: {node.count} refs</title>
                  </rect>
                {/each}
              </svg>
              <div class="band-legend">
                {#each sankey.from as node, i}
                  <span><i style:background={bandColor(i)}></i>{bandLabel(i)}: {node.count} → {sankey.to[i].count}</span>
                {/each}
              </div>
            </section>
          </div>
        {/if}
      {/if}
      <h3>Paired metric deltas</h3>
      <p class="method">Coverage shows n eligible references with finite scores in both sets / all distinct reference IDs in either set.
        Missing scores can change which cases support each metric.</p>
      <p class="method">95% reference-level bootstrap intervals estimate the mean paired change (To − From),
        not variation across full reruns. Inference and evaluator variability are not separately estimated.</p>
      <p class="method">
        Means equally weight references and need not equal changes in whole-set aggregates.
        Percentile intervals use 2,000 deterministic paired-ref resamples.
        Exploratory intervals are unadjusted for multiple comparisons; small or constant samples can yield unreliable or zero-width intervals.
      </p>
      <div class="table-scroll">
        <table class="deltas">
          <thead><tr><th scope="col">Metric</th><th scope="col">Mean Δ</th><th scope="col">95% CI low</th><th scope="col">95% CI high</th><th scope="col">Coverage (eligible/total refs)</th></tr></thead>
          <tbody>
            {#each summaries as row}
              <tr class:selected={row.metric === metric}>
                <th scope="row">{row.metric}</th>
                <td>{format(row.mean, row.metric, true)}</td>
                <td>{format(row.low, row.metric, true)}</td>
                <td>{format(row.high, row.metric, true)}</td>
                <td>{row.n}/{totalRefs}</td>
              </tr>
            {/each}
          </tbody>
        </table>
      </div>
    {/if}
  {/if}
</section>

<style>
  .paired-comparison {
    --paired-good: #8fbf8f;
    --paired-bad: #f08c8c;
    --paired-neutral: #e4bd76;
    max-width: 1500px;
  }
  .pair-selectors { display: flex; gap: 1rem; align-items: end; flex-wrap: wrap; }
  .pair-selectors label { display: flex; flex: 1; min-width: 240px; flex-direction: column; gap: 0.5rem; }
  select, input { background: #333; color: inherit; border: 1px solid #666; border-radius: 6px; padding: 0.6rem; font: inherit; min-width: 0; }
  .method, .chart-help { color: #aaa; font-size: 0.85rem; }
  .chart-help { margin: 1rem 0; max-width: 90ch; }
  .chart-help summary { cursor: pointer; color: #ccc; }
  .summary-cards { display: flex; flex-wrap: wrap; gap: 1rem; margin-top: 1.5rem; }
  .summary-cards > div { flex: 1; min-width: 110px; padding: 1rem; background: #2c2c2c; border-radius: 8px; }
  .summary-cards span { display: block; color: #bbb; }
  .summary-cards strong { display: block; font-size: 2rem; font-weight: 500; }
  .good { color: var(--paired-good); }
  .bad { color: var(--paired-bad); }
  .panel { padding: 1rem; border: 1px solid #444; border-radius: 8px; min-width: 0; }
  h3 { margin: 0 0 0.5rem; }
  .band-controls { margin: 1.5rem 0; }
  .band-editor-heading, .band-actions { display: flex; align-items: center; gap: 0.75rem; flex-wrap: wrap; }
  .band-editor-heading { justify-content: space-between; }
  .band-editor { max-width: 800px; }
  .band-editor input { width: 100%; min-width: 100px; box-sizing: border-box; }
  .band-editor td:last-child { width: 1%; }
  .band-editor td:first-child { width: 1%; padding: 0.35rem; }
  .band-grab { display: flex; padding: 0.4rem; border: 0; background: none; color: inherit; cursor: grab; }
  .band-grab:active { cursor: grabbing; }
  .band-grab:disabled { opacity: 0.4; cursor: default; }
  .band-editor tr.dragging { opacity: 0.5; }
  .band-editor tr.drop-target { outline: 2px solid currentColor; outline-offset: -2px; }
  [aria-invalid="true"] { border-color: var(--paired-bad); }
  .transition-charts { display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 1fr); gap: 1rem; margin-bottom: 1.5rem; }
  .table-scroll { overflow-x: auto; }
  table { width: 100%; border-collapse: collapse; font-size: 0.85rem; }
  th, td { padding: 0.75rem; border: 1px solid #444; }
  th { text-align: left; font-weight: 500; }
  .matrix th { white-space: nowrap; }
  .matrix-layout { display: grid; grid-template-columns: minmax(0, 7rem) minmax(0, 1fr); gap: 0.5rem; }
  .matrix-axis-from { display: flex; flex-direction: column; gap: 0.25rem; align-self: center; text-align: center; overflow-wrap: anywhere; font-size: 0.85rem; }
  .matrix .matrix-axis-to { text-align: center; white-space: normal; overflow-wrap: anywhere; border: 0; }
  .matrix .matrix-corner { border: 0; }
  .matrix th small { display: block; color: #aaa; font-weight: 400; }
  .matrix-legend { display: flex; flex-wrap: wrap; gap: 0.5rem; margin: 0.75rem 0; font-size: 0.85rem; }
  .band-total { position: relative; display: inline-flex; align-items: center; gap: 0.5rem; padding: 0.4rem 0.65rem; border-radius: 6px; color: var(--band-color); }
  .band-total::before { content: ""; position: absolute; inset: 0; border-radius: inherit; background: var(--band-color); opacity: 0.12; pointer-events: none; }
  .band-total > * { position: relative; }
  .matrix td { text-align: center; position: relative; }
  .matrix td::before { content: ""; position: absolute; inset: 0; background: var(--cell-color); opacity: 0.12; pointer-events: none; }
  .matrix td span { position: relative; }
  .matrix tbody tr { height: 65px; }
  .sankey-labels { display: flex; justify-content: space-between; color: #bbb; margin-bottom: 0.5rem; }
  .sankey { width: 100%; display: block; }
  .band-legend { display: flex; gap: 0.75rem; flex-wrap: wrap; font-size: 0.8rem; }
  .band-legend i { width: 10px; height: 10px; display: inline-block; margin-right: 0.4rem; }
  .deltas td { text-align: right; font-variant-numeric: tabular-nums; }
  .deltas .selected { background: #303b48; }
  .no-data { padding: 2rem; text-align: center; color: #aaa; }
  @media (max-width: 1000px) { .transition-charts { grid-template-columns: minmax(0, 1fr); } }
</style>
