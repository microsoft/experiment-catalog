export type RefResults = Record<string, Result>;

export interface MetricPair {
  ref: string;
  from: number;
  to: number;
  delta: number;
}

export interface PairedSummary {
  metric: string;
  n: number;
  mean: number | null;
  low: number | null;
  high: number | null;
}

export function pairMetric(
  from: RefResults,
  to: RefResults,
  metric: string,
): MetricPair[] {
  return Object.keys(from).sort().flatMap((ref) => {
    const a = from[ref].metrics?.[metric]?.value;
    const b = to[ref]?.metrics?.[metric]?.value;
    return typeof a === "number" && Number.isFinite(a) &&
      typeof b === "number" && Number.isFinite(b) && Number.isFinite(b - a)
      ? [{ ref, from: a, to: b, delta: b - a }]
      : [];
  });
}

function quantile(sorted: number[], p: number): number {
  const index = (sorted.length - 1) * p;
  const lo = Math.floor(index);
  return sorted[lo] + (sorted[Math.ceil(index)] - sorted[lo]) * (index - lo);
}

export function summarizePairs(metric: string, pairs: MetricPair[]): PairedSummary {
  const n = pairs.length;
  if (!n) return { metric, n, mean: null, low: null, high: null };
  const deltas = pairs.map((pair) => pair.delta);
  const mean = deltas.reduce((sum, delta) => sum + delta / n, 0);
  if (n < 2) return { metric, n, mean, low: null, high: null };
  if (deltas.every((delta) => delta === deltas[0])) {
    return { metric, n, mean, low: mean, high: mean };
  }

  // Resample whole ref pairs, not individual iterations or independent sides.
  let seed = 0x12345678;
  const means: number[] = [];
  for (let sample = 0; sample < 2000; sample++) {
    let value = 0;
    for (let i = 0; i < n; i++) {
      seed ^= seed << 13;
      seed ^= seed >>> 17;
      seed ^= seed << 5;
      value += deltas[Math.floor((seed >>> 0) / 4294967296 * n)] / n;
    }
    means.push(value);
  }
  means.sort((a, b) => a - b);
  return { metric, n, mean, low: quantile(means, 0.025), high: quantile(means, 0.975) };
}

export interface ScoreBand {
  label: string;
  start: string;
}

export function createScoreBands(boundaries: number[]): ScoreBand[] {
  const starts = ["", ...boundaries.map(String)];
  const labels = starts.length === 3 ? ["Low", "Medium", "High"] :
    starts.length === 2 ? ["Low", "High"] : starts.map((_, i) => `Band ${i + 1}`);
  return starts.map((start, i) => ({ label: labels[i], start }));
}

export function scoreBandBoundaries(bands: ScoreBand[]): number[] | null {
  if (bands.length < 2 || bands.length > 6 || bands[0].start !== "") return null;
  const labels = bands.map((band) => band.label.trim().toLowerCase());
  if (labels.some((label) => !label) || new Set(labels).size !== labels.length) return null;
  const starts = bands.slice(1).map((band) => band.start.trim());
  if (starts.some((start) => !start)) return null;
  const values = starts.map(Number);
  return values.every((value, i) => Number.isFinite(value) && (i === 0 || value > values[i - 1]))
    ? values
    : null;
}

export function defaultBoundaries(
  pairs: MetricPair[],
  definition?: MetricDefinition,
): number[] {
  let min = definition?.min;
  let max = definition?.max;
  if (min == null || max == null || !Number.isFinite(min) || !Number.isFinite(max) || min >= max) {
    min = Infinity;
    max = -Infinity;
    for (const pair of pairs) {
      min = Math.min(min, pair.from, pair.to);
      max = Math.max(max, pair.from, pair.to);
    }
  }
  if (!Number.isFinite(min) || !Number.isFinite(max)) return [0.5, 0.8];
  if (min === 0 && max === 1) return [0.5, 0.8];
  if (min === max) return [min];
  const raw = [min + (max - min) / 3, min + (max - min) * 2 / 3];
  const rounded = raw.map((value) => Number(value.toPrecision(6)));
  return rounded[0] > min && rounded[1] > rounded[0] && rounded[1] < max ? rounded : raw;
}

export function buildTransitions(
  pairs: MetricPair[],
  boundaries: number[],
  lowerIsBetter: boolean,
) {
  const size = boundaries.length + 1;
  const matrix = Array.from({ length: size }, () => Array<number>(size).fill(0));
  let changed = 0;
  let improved = 0;
  let regressed = 0;
  for (const pair of pairs) {
    const from = boundaries.filter((boundary) => pair.from >= boundary).length;
    const to = boundaries.filter((boundary) => pair.to >= boundary).length;
    matrix[from][to]++;
    if (from !== to) changed++;
    const change = pair.delta * (lowerIsBetter ? -1 : 1);
    if (change > 0) improved++;
    if (change < 0) regressed++;
  }
  return { matrix, changed, improved, regressed, unchanged: pairs.length - improved - regressed };
}

export function layoutSankey(matrix: number[][], height = 320, gap = 16) {
  const size = matrix.length;
  const fromTotals = matrix.map((row) => row.reduce((sum, n) => sum + n, 0));
  const toTotals = matrix.map((_, col) => matrix.reduce((sum, row) => sum + row[col], 0));
  const total = fromTotals.reduce((sum, n) => sum + n, 0);
  const scale = total ? (height - gap * (size - 1)) / total : 0;
  const nodes = (totals: number[]) => {
    let y = 0;
    return totals.map((count) => {
      const node = { y, height: count * scale, count };
      y += node.height + gap;
      return node;
    });
  };
  const from = nodes(fromTotals);
  const to = nodes(toTotals);
  const fromOffsets = Array<number>(size).fill(0);
  const toOffsets = Array<number>(size).fill(0);
  const links = matrix.flatMap((row, i) => row.flatMap((count, j) => {
    if (!count) return [];
    const width = count * scale;
    const y1 = from[i].y + fromOffsets[i] + width / 2;
    const y2 = to[j].y + toOffsets[j] + width / 2;
    fromOffsets[i] += width;
    toOffsets[j] += width;
    return [{ from: i, to: j, count, width, path: `M 24 ${y1} C 235 ${y1}, 365 ${y2}, 576 ${y2}` }];
  }));
  return { from, to, links };
}
