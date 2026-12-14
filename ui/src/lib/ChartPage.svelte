<script lang="ts">
  import { onMount } from "svelte";
  import DistributionChart from "./charts/DistributionChart.svelte";
  import PairedComparison from "./charts/PairedComparison.svelte";
  import RefFilterWarning from "./RefFilterWarning.svelte";
  import { getSets, getSetResults, getComparison } from "./api";
  import type { ViewConfig } from "./Tools";

  interface Props {
    project: Project;
    experiment: Experiment;
    config?: ViewConfig;
    onback?: () => void;
  }

  let { project, experiment, config = {}, onback }: Props = $props();

  let loadingState: "loading" | "loaded" | "error" = $state("loading");
  let allMetrics: string[] = $state([]);
  let pairedMetrics: string[] = $state([]);
  let selectedMetric: string = $state("");
  let metricDefinitions: Record<string, MetricDefinition> = $state({});
  let comparison: Comparison | undefined = $state();
  let availableSets: string[] = $state([]);

  interface SetGroup {
    label: string;
    values: number[];
    annotations: Annotation[];
  }

  let groups: SetGroup[] = $state([]);

  let currentMetricDefinition: MetricDefinition | undefined = $derived(
    metricDefinitions[selectedMetric],
  );

  let chartGroups: SetGroup[] = $derived.by(() => {
    if (!selectedMetric) return [];
    return groups.filter((g) => g.values.length > 0);
  });

  // Store all results per set for metric switching without re-fetching
  let resultsBySet: Map<string, Result[]> = new Map();
  let annotationsBySet: Map<string, Annotation[]> = new Map();
  let setOrder: string[] = [];

  const fetchData = async () => {
    try {
      loadingState = "loading";

      // Fetch comparison metadata and set list in parallel
      const [loadedComparison, allSets] = await Promise.all([
        getComparison(project.name, experiment.name, undefined, config.comparison_target, config.ref_filter),
        getSets(project.name, experiment.name),
      ]);
      comparison = loadedComparison;
      metricDefinitions = loadedComparison.metric_definitions ?? {};

      // Get ordered set list: project baseline, active comparison, then remaining sets
      availableSets = allSets;
      const projBaseline = comparison.project_baseline;
      const expBaseline = comparison.experiment_baseline;
      const target = comparison.comparison_target;

      setOrder = [];
      resultsBySet = new Map();
      annotationsBySet = new Map();

      interface FetchSpec {
        label: string;
        projectName: string;
        experimentName: string;
        setName: string;
        definitionProject?: string;
      }
      const fetchSpecs: FetchSpec[] = [];

      // Determine if project and experiment baselines point to the same set
      const sameBaseline =
        !target &&
        projBaseline?.set &&
        expBaseline?.set &&
        projBaseline.project === expBaseline.project &&
        projBaseline.experiment === expBaseline.experiment &&
        projBaseline.set === expBaseline.set;

      if (sameBaseline) {
        // Single entry for both baselines
        const label = `baseline: ${projBaseline!.set}`;
        setOrder.push(label);
        fetchSpecs.push({
          label,
          projectName: projBaseline!.project,
          experimentName: projBaseline!.experiment,
          setName: projBaseline!.set!,
        });
      } else {
        // Fetch project baseline (may be from a different experiment)
        if (projBaseline?.set) {
          const label = `project-baseline: ${projBaseline.set}`;
          setOrder.push(label);
          fetchSpecs.push({
            label,
            projectName: projBaseline.project,
            experimentName: projBaseline.experiment,
            setName: projBaseline.set,
          });
        }

        // Fetch experiment baseline
        if (!target && expBaseline?.set) {
          const label = `experiment-baseline: ${expBaseline.set}`;
          setOrder.push(label);
          fetchSpecs.push({
            label,
            projectName: expBaseline.project,
            experimentName: expBaseline.experiment,
            setName: expBaseline.set,
          });
        }
      }

      if (target?.set) {
        const setName = target.set;
        const label = `comparison-target: ${target.project}/${target.experiment}/${setName}`;
        setOrder.push(label);
        fetchSpecs.push({
          label,
          projectName: target.project,
          experimentName: target.experiment,
          setName,
          definitionProject: target.project === project.name ? undefined : project.name,
        });
      }

      // Add remaining sets (skip any that are already shown as a baseline)
      const baselineSets = new Set<string | undefined>();
      if (!target) {
        baselineSets.add(projBaseline?.set);
        baselineSets.add(expBaseline?.set);
      } else if (projBaseline?.project === project.name && projBaseline.experiment === experiment.name) {
        baselineSets.add(projBaseline.set);
      }
      if (target?.project === project.name && target.experiment === experiment.name) {
        baselineSets.add(target.set);
      }
      for (const s of allSets) {
        if (!baselineSets.has(s)) {
          setOrder.push(s);
          fetchSpecs.push({
            label: s,
            projectName: project.name,
            experimentName: experiment.name,
            setName: s,
          });
        }
      }

      // Fetch all baseline, target, and set results in parallel using compact chart projection
      await Promise.all(
        fetchSpecs.map(async (spec) => {
          const results = await getSetResults(
            spec.projectName,
            spec.experimentName,
            spec.setName,
            spec.definitionProject,
            "chart",
          );
          resultsBySet.set(spec.label, results);
        }),
      );

      for (const [label, results] of resultsBySet) {
        annotationsBySet.set(label, extractAnnotations(results));
      }

      if (comparison.ref_filter_refs) {
        const refs = new Set(comparison.ref_filter_refs);
        for (const [label, results] of resultsBySet) {
          resultsBySet.set(label, results.filter((result) => result.ref && refs.has(result.ref)));
        }
      }

      // Extract all metric names
      const metricSet = new Set<string>();
      for (const results of resultsBySet.values()) {
        for (const r of results) {
          if (r.metrics) {
            for (const key of Object.keys(r.metrics)) {
              metricSet.add(key);
            }
          }
        }
      }
      allMetrics = [...metricSet].sort();
      for (const entity of [comparison.project_baseline, comparison.experiment_baseline, comparison.comparison_target, ...(comparison.sets ?? [])]) {
        for (const key of Object.keys(entity?.result?.metrics ?? {})) {
          metricSet.add(key);
        }
      }
      pairedMetrics = [...metricSet].sort();

      if (!selectedMetric || !allMetrics.includes(selectedMetric)) {
        selectedMetric = allMetrics[0] ?? "";
      }

      rebuildGroups();
      loadingState = "loaded";
    } catch (error) {
      console.error(error);
      loadingState = "error";
    }
  };

  function rebuildGroups() {
    groups = setOrder.map((setName) => ({
      label: setName,
      values: extractMetricValues(resultsBySet.get(setName) ?? [], selectedMetric),
      annotations: annotationsBySet.get(setName) ?? [],
    }));
  }

  function extractAnnotations(results: Result[]): Annotation[] {
    const seen = new Set<string>();
    const annotations: Annotation[] = [];
    for (const r of results) {
      if (r.ref) continue;
      if (r.annotations) {
        for (const a of r.annotations) {
          const key = `${a.text ?? ""}|${a.uri ?? ""}`;
          if (!seen.has(key)) {
            seen.add(key);
            annotations.push(a);
          }
        }
      }
    }
    return annotations;
  }

  function extractMetricValues(results: Result[], metric: string): number[] {
    const values: number[] = [];
    for (const r of results) {
      const v = r.metrics?.[metric]?.value;
      if (v != null && Number.isFinite(v)) {
        values.push(v);
      }
    }
    return values;
  }

  function onMetricChange() {
    rebuildGroups();
  }

  type ChartType = "distribution" | "paired";

  const chartTypes: { value: ChartType; label: string }[] = [
    { value: "distribution", label: "distribution" },
    { value: "paired", label: "paired comparison" },
  ];

  let selectedChart = $state<ChartType>("distribution");
  let metricOptions = $derived(selectedChart === "paired" ? pairedMetrics : allMetrics);

  function onChartChange(event: Event & { currentTarget: HTMLSelectElement }) {
    const destinationMetrics = event.currentTarget.value === "paired" ? pairedMetrics : allMetrics;
    if (!destinationMetrics.includes(selectedMetric)) {
      selectedMetric = destinationMetrics[0] ?? "";
      rebuildGroups();
    }
  }

  function onPairedMetricsChange(names: string[]) {
    pairedMetrics = names;
    if (!names.includes(selectedMetric)) {
      selectedMetric = names[0] ?? "";
    }
  }

  onMount(() => {
    fetchData();
  });
</script>

<button class="btn" onclick={onback}>&larr; back</button>
<h1>PROJECT: {project.name}</h1>
<h2>EXPERIMENT: {experiment.name}</h2>
{#if config.comparison_target}
  <p>Comparing against: {config.comparison_target.project} / {config.comparison_target.experiment} / {config.comparison_target.set}</p>
{/if}
<RefFilterWarning filter={config.ref_filter} />

{#if loadingState === "loading"}
  <div>Loading...</div>
  <div>
    <img class="loading" alt="loading" src="./spinner.gif" />
  </div>
{:else if loadingState === "error"}
  <div>Error loading data.</div>
{:else}
  <div class="controls">
    <div class="control-group">
      <label for="chart-select">Chart</label>
      <select id="chart-select" bind:value={selectedChart} onchange={onChartChange}>
        {#each chartTypes as ct}
          <option value={ct.value}>{ct.label}</option>
        {/each}
      </select>
    </div>
    <div class="control-group">
      <label for="metric-select">Metric</label>
      <select
        id="metric-select"
        bind:value={selectedMetric}
        onchange={onMetricChange}
      >
        {#each metricOptions as metric}
          <option value={metric}>{metric}</option>
        {/each}
      </select>
    </div>
  </div>

  {#if selectedChart === "distribution"}
    {#if chartGroups.length === 0}
      <div class="no-data">No data available for metric "{selectedMetric}"</div>
    {:else}
      <DistributionChart
        groups={chartGroups}
        metric={selectedMetric}
        metricDefinition={currentMetricDefinition}
      />
    {/if}
  {:else if selectedChart === "paired" && comparison}
    <PairedComparison
      project={project.name}
      experiment={experiment.name}
      sets={availableSets}
      {comparison}
      metric={selectedMetric}
      {config}
      onmetricschange={onPairedMetricsChange}
    />
  {/if}
{/if}

<style>
  .controls {
    display: flex;
    align-items: flex-start;
    gap: 1.5rem;
    margin: 1rem 0;
    flex-wrap: wrap;
  }

  .control-group {
    display: flex;
    align-items: center;
    gap: 0.5rem;
  }

  .control-group label {
    font-weight: 600;
    font-size: 0.8rem;
    text-transform: uppercase;
    letter-spacing: 0.03em;
    color: #999;
  }

  select {
    background: #fff;
    border: 1px solid #ccc;
    border-radius: 6px;
    padding: 0.4rem 0.8rem;
    font-size: 0.85rem;
    color: #222;
    cursor: pointer;
  }

  select:hover {
    border-color: #999;
  }

  .no-data {
    padding: 2rem;
    text-align: center;
    color: #999;
    font-style: italic;
  }
</style>
