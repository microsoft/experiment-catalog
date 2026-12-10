<script lang="ts">
  import {
    ELAPSED_TIME_FORMAT_TAG,
    formatMetricValue,
    formatNumber,
    hasMetricFormatter,
  } from "./metricFormatters";

  interface Props {
    result?: Result;
    baseline?: Result;
    metric: string;
    definition?: MetricDefinition;
    showValue?: boolean;
    showDiff?: boolean;
    requireBaselineForDiff?: boolean;
    showCoefficientOfVariation?: boolean;
    showStdDev?: boolean;
    showRange?: boolean;
    showCount?: boolean;
    showUniqueRefs?: boolean;
    showWin?: boolean;
    showTie?: boolean;
    showStatistics?: boolean;
  }

  let {
    result,
    baseline = undefined,
    metric,
    definition = undefined,
    showValue = true,
    showDiff = true,
    requireBaselineForDiff = false,
    showCoefficientOfVariation = true,
    showStdDev = true,
    showRange = false,
    showCount = true,
    showUniqueRefs = true,
    showWin = true,
    showTie = false,
    showStatistics = true,
  }: Props = $props();

  let aggregateFunction = $derived(
    definition?.aggregate_function && definition.aggregate_function !== "Default"
      ? definition.aggregate_function
      : result?.metrics?.[metric]?.aggregate_function
  );
  let isCount: boolean = $derived(aggregateFunction === "Count");
  let isCost: boolean = $derived(aggregateFunction === "Cost");
  let isAvg: boolean = $derived(!(isCount || isCost));
  let lowerIsBetter: boolean = $derived(
    !!(definition && definition.tags && definition.tags.includes("lower-is-better"))
  );
  let isElapsedTime: boolean = $derived(
    hasMetricFormatter(definition?.tags, ELAPSED_TIME_FORMAT_TAG)
  );

  let diff: number | undefined = $derived.by(() => {
    const resultMetric = result?.metrics?.[metric];
    const baselineMetric = baseline?.metrics?.[metric];
    const hasValidMetrics = resultMetric && baselineMetric;
    return hasValidMetrics && resultMetric.value != null && baselineMetric.value != null
      ? resultMetric.value - baselineMetric.value : requireBaselineForDiff ? undefined : 0;
  });

  let difp: number | undefined = $derived.by(() => {
    const resultMetric = result?.metrics?.[metric];
    const baselineMetric = baseline?.metrics?.[metric];
    const hasValidMetrics = resultMetric && baselineMetric;
    return hasValidMetrics &&
      resultMetric.normalized !== undefined &&
      baselineMetric.normalized !== undefined
      ? (resultMetric.normalized - baselineMetric.normalized) /
          Math.abs(baselineMetric.normalized)
      : undefined;
  });

  let opacity: number = $derived(
    difp !== undefined ? 30 + Math.abs(difp) * (80 - 30) * 4 : 30
  );
  let p_value: number | undefined = $derived(result?.metrics?.[metric]?.p_value);
  let ci_lower: number | undefined = $derived(result?.metrics?.[metric]?.ci_lower);
  let ci_upper: number | undefined = $derived(result?.metrics?.[metric]?.ci_upper);
  let coefficientOfVariation: number | undefined = $derived.by(() => {
    const resultMetric = result?.metrics?.[metric];
    if (!resultMetric) return undefined;
    if (resultMetric.coefficient_of_variation !== undefined) {
      return resultMetric.coefficient_of_variation;
    }
    if (resultMetric.std_dev === undefined || resultMetric.value === undefined || resultMetric.value === 0) {
      return undefined;
    }
    return resultMetric.std_dev / Math.abs(resultMetric.value);
  });
  type SummaryPart = {
    label: string;
    value: string;
  };

  const formatValue = (value: number, allowNegative = false) =>
    formatMetricValue(value, definition?.tags, formatNumber, { allowNegative });

  let summaryParts: SummaryPart[] = $derived.by(() => {
    const resultMetric = result?.metrics?.[metric];
    if (!resultMetric) return [];

    const parts: SummaryPart[] = [];
    if (isAvg && showCoefficientOfVariation && coefficientOfVariation !== undefined) {
      parts.push({
        label: "cv",
        value: `${(coefficientOfVariation * 100).toFixed(1)}%`,
      });
    }
    if (isAvg && showStdDev && resultMetric.std_dev !== undefined) {
      parts.push({ label: "dev", value: formatValue(resultMetric.std_dev) });
    }
    if (isAvg && showRange) {
      if (
        resultMetric.range_min !== undefined &&
        resultMetric.range_max !== undefined
      ) {
        parts.push({
          label: "rng",
          value: `${formatValue(resultMetric.range_min)}-${formatValue(resultMetric.range_max)}`,
        });
      } else if (resultMetric.range !== undefined) {
        parts.push({ label: "rng", value: formatValue(resultMetric.range) });
      }
    }
    if (showWin && resultMetric.wins !== undefined) {
      parts.push({ label: "win", value: resultMetric.wins.toString() });
    }
    if (showTie && resultMetric.ties !== undefined) {
      parts.push({ label: "tie", value: resultMetric.ties.toString() });
    }
    return parts;
  });
</script>

<nobr>
  {#if result && result.metrics && result.metrics[metric]}
    {#if showValue}
      {#if result.metrics[metric].value === undefined}
        <span class="value">-</span>
      {:else if isCount}
        <span class="value">{formatNumber(result.metrics[metric].value, 0)}</span>
      {:else if isCost}
        <span class="value"
          >{result.metrics[metric].value.toFixed(2) === "0.00" &&
          result.metrics[metric].value > 0
            ? ">$0.00"
            : "$" + formatNumber(result.metrics[metric].value, 2)}</span
        >
      {:else}
        <span class="value">{isElapsedTime
            ? formatValue(result.metrics[metric].value)
            : result.metrics[metric].value.toFixed(3) === "0.000" &&
          result.metrics[metric].value > 0
            ? ">0.00"
            : formatNumber(result.metrics[metric].value)}</span>
      {/if}
    {/if}
    {#if result.metrics[metric].value !== undefined}
      {#if isAvg && showDiff && diff !== undefined}
        <span class="diff"
          >&nbsp;{diff >= 0 ? "+" : ""}{formatValue(diff, true)}&nbsp;</span
        >
      {/if}
    {/if}
    {#if summaryParts.length > 0}
      <span class="summary"
        >({#each summaryParts as part, index}<span class="summary-label"
            >{part.label}</span
          >
          {part.value}{#if index < summaryParts.length - 1},{" "}{/if}{/each})</span
      >
    {/if}
    {#if showDiff && isAvg && diff === 0 && result.metrics[metric].value !== undefined}
      <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 40 40">
        <polygon
          points="10,15 35,15 35,35 10,35"
          style="fill:gray;stroke:black;stroke-width:1"
        />
      </svg>
    {/if}
    {#if showDiff && isAvg && diff !== undefined && diff > 0}
      <svg
        xmlns="http://www.w3.org/2000/svg"
        viewBox="0 0 40 40"
        style="opacity: {opacity}%"
      >
        <polygon
          points="25,10 10,40 40,40"
          style="fill:{lowerIsBetter
            ? 'red'
            : 'green'};stroke:black;stroke-width:1"
        />
      </svg>
    {/if}
    {#if showDiff && isAvg && diff !== undefined && diff < 0}
      <svg
        xmlns="http://www.w3.org/2000/svg"
        viewBox="0 0 40 40"
        style="opacity: {opacity}%"
      >
        <polygon
          points="10,10 40,10 25,40"
          style="fill:{lowerIsBetter
            ? 'green'
            : 'red'};stroke:black;stroke-width:1"
        />
      </svg>
    {/if}

    {#if showDiff && difp != undefined && !Number.isNaN(difp) && Number.isFinite(difp) && !lowerIsBetter}
      <span class:difp-red={difp < 0} class:difp-green={difp > 0}
        >{difp > 0 ? "+" : ""}{(difp * 100).toFixed(0)}%</span
      >
    {/if}
    {#if showDiff && difp != undefined && !Number.isNaN(difp) && Number.isFinite(difp) && lowerIsBetter}
      <span class:difp-red={difp > 0} class:difp-green={difp < 0}
        >{difp > 0 ? "+" : ""}{(difp * 100).toFixed(0)}%</span
      >
    {/if}
    {#if showDiff && difp != undefined && !Number.isNaN(difp) && !Number.isFinite(difp)}
      <span class:difp-green={!lowerIsBetter} class:difp-red={lowerIsBetter}
        >&infin;%</span
      >
    {/if}
    {#if showDiff && difp != undefined && Number.isNaN(difp) && diff === 0}
      <span>0%</span>
    {/if}
    {#if showDiff && difp != undefined && Number.isNaN(difp) && diff !== undefined && diff < 0}
      <span class:difp-green={lowerIsBetter} class:difp-red={!lowerIsBetter}
        >&infin;%</span
      >
    {/if}

    {#if showCount && result.metrics[metric].count !== undefined}
      {#if !isAvg}
        <span>&nbsp;</span>
      {/if}
      <span>x{result.metrics[metric].count}</span>
      {#if showUniqueRefs && result.metrics[metric].unique_refs !== undefined}
        <span>
          ({result.metrics[metric].unique_refs}
          {result.metrics[metric].unique_refs === 1 ? "ref" : "refs"})
        </span>
      {/if}
    {/if}

    {#if showStatistics && p_value != undefined && !Number.isNaN(p_value) && Number.isFinite(p_value)}
      <span class="pvalue">p={p_value.toFixed(2)}</span>
      {#if ci_lower != undefined && ci_upper != undefined}
        <span class="pvalue"
          >({formatValue(ci_lower, true)} to
          {formatValue(ci_upper, true)})</span
        >
      {/if}
    {/if}
  {:else}
    <span>-</span>
  {/if}
</nobr>

<style>
  svg {
    width: 1.2rem;
    height: 1.2rem;
  }

  .difp-red {
    color: #f66;
  }

  .difp-green {
    color: #6a6;
  }

  .diff {
    font-weight: lighter;
  }

  .summary {
    font-size: 0.9em;
  }

  .summary-label {
    color: #aaa;
    font-size: 0.72em;
    font-weight: 600;
    letter-spacing: 0.03em;
    text-transform: uppercase;
  }

  .pvalue {
    font-size: 0.85em;
    font-style: italic;
    color: #888;
    background-color: rgba(255, 255, 255, 0.05);
    padding: 2px 4px;
    border-radius: 3px;
    margin-left: 4px;
  }
</style>
