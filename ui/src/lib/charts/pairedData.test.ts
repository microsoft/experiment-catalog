import { describe, expect, it } from "vitest";
import {
  pairMetric, summarizePairs, createScoreBands, scoreBandBoundaries, defaultBoundaries,
  buildTransitions, layoutSankey, type RefResults,
} from "./pairedData";

function results(values: Record<string, number | undefined>): RefResults {
  return Object.fromEntries(Object.entries(values).map(([ref, value]) => [
    ref, { ref, metrics: { score: { value, tags: [] } }, is_baseline: false, created: new Date(0) },
  ]));
}

describe("paired metric changes", () => {
  it("joins by ref rather than position, omitting unpaired and invalid values", () => {
    const from = results({ b: 0.3, a: 0, missing: 1, nan: NaN, inf: 1, absent: undefined });
    const to = results({ a: 0.5, b: 0.1, extra: 1, nan: 0, inf: Infinity, absent: 1 });
    const pairs = pairMetric(from, to, "score");
    expect(pairs.map((pair) => pair.ref)).toEqual(["a", "b"]);
    expect(pairs[0].delta).toBe(0.5);
    expect(pairs[1].delta).toBeCloseTo(-0.2);
  });

  it("uses equal ref weights, not the underlying iteration counts", () => {
    const from = results({ a: 0, b: 0 });
    from.a.metrics!.score.count = 100;
    const summary = summarizePairs("score", pairMetric(from, results({ a: 1, b: 0 }), "score"));
    expect(summary.mean).toBe(0.5);
    expect(summary.n).toBe(2);
    expect(summary.low).toBe(0);
    expect(summary.high).toBe(1);
  });

  it("produces reproducible paired percentile intervals and reverses with the pair", () => {
    const from = results({ a: 0, b: 0.1, c: 0.3, d: 0.2 });
    const to = results({ a: 0.1, b: 0.4, c: 0.2, d: 0.9 });
    const summary = summarizePairs("score", pairMetric(from, to, "score"));
    expect(summary).toEqual(summarizePairs("score", pairMetric(from, to, "score")));
    expect(summary.mean).toBeCloseTo(0.25);
    expect(summary.low).toBeLessThan(summary.mean!);
    expect(summary.high).toBeGreaterThan(summary.mean!);
    const reversed = summarizePairs("score", pairMetric(to, from, "score"));
    expect(reversed.mean).toBeCloseTo(-summary.mean!);
    expect(reversed.low).toBeCloseTo(-summary.high!);
    expect(reversed.high).toBeCloseTo(-summary.low!);
  });

  it("does not invent confidence intervals for zero or one ref", () => {
    expect(summarizePairs("score", [])).toMatchObject({ n: 0, mean: null, low: null, high: null });
    const one = pairMetric(results({ a: 0 }), results({ a: 1 }), "score");
    expect(summarizePairs("score", one)).toMatchObject({ n: 1, mean: 1, low: null, high: null });
    expect(summarizePairs("score", [...one, { ...one[0], ref: "b" }]))
      .toMatchObject({ mean: 1, low: 1, high: 1 });
  });
});

describe("score bands and transitions", () => {
  it("creates named bands without imposing an artificial lower bound", () => {
    const bands = createScoreBands([0.5, 0.8]);
    expect(bands).toEqual([
      { label: "Low", start: "" },
      { label: "Medium", start: "0.5" },
      { label: "High", start: "0.8" },
    ]);
    expect(scoreBandBoundaries(bands)).toEqual([0.5, 0.8]);
    expect(scoreBandBoundaries(createScoreBands([-1, 0]))).toEqual([-1, 0]);
    expect(createScoreBands([2]).map((band) => band.label)).toEqual(["Low", "High"]);
  });

  it("requires nonempty, unique labels and ordered finite starts, not empty numbers coerced to zero", () => {
    const bands = createScoreBands([0.5, 0.8]);
    for (const start of ["", " ", "0.5", "0.1", "NaN", "Infinity"]) {
      expect(scoreBandBoundaries([bands[0], bands[1], { ...bands[2], start }])).toBeNull();
    }
    for (const label of ["", " ", "low", " LOW "]) {
      expect(scoreBandBoundaries([bands[0], { ...bands[1], label }, bands[2]])).toBeNull();
    }
    expect(scoreBandBoundaries([{ ...bands[0], start: "0" }, bands[1], bands[2]])).toBeNull();
    expect(scoreBandBoundaries(bands.slice(0, 1))).toBeNull();
    expect(scoreBandBoundaries(createScoreBands([0, 1, 2, 3, 4]))).toEqual([0, 1, 2, 3, 4]);
    expect(scoreBandBoundaries(createScoreBands([0, 1, 2, 3, 4, 5]))).toBeNull();
  });

  it("derives shared boundaries from the definition or both sets", () => {
    const pairs = pairMetric(results({ a: 10 }), results({ a: 40 }), "score");
    expect(defaultBoundaries(pairs)).toEqual([20, 30]);
    expect(defaultBoundaries([], { min: 0, max: 1 } as MetricDefinition)).toEqual([0.5, 0.8]);
    expect(defaultBoundaries(pairMetric(results({ a: 2 }), results({ a: 2 }), "score"))).toEqual([2]);
  });

  it("keeps raw-value improvement distinct from band changes and honors metric direction", () => {
    const pairs = pairMetric(results({ a: 0.1, b: 0.5, c: 0.9, d: 0.2 }),
      results({ a: 0.2, b: 0.8, c: 0.1, d: 0.2 }), "score");
    const transition = buildTransitions(pairs, [0.5, 0.8], false);
    expect(transition.matrix).toEqual([[2, 0, 0], [0, 0, 1], [1, 0, 0]]);
    expect(transition).toMatchObject({ changed: 2, improved: 2, regressed: 1, unchanged: 1 });
    expect(buildTransitions(pairs, [0.5, 0.8], true)).toMatchObject({ improved: 1, regressed: 2 });
  });

  it("conserves all counts and ribbon heights including empty bands", () => {
    const matrix = [[2, 1, 0], [0, 0, 0], [1, 0, 4]];
    const layout = layoutSankey(matrix);
    expect(layout.from.map((node) => node.count)).toEqual([3, 0, 5]);
    expect(layout.to.map((node) => node.count)).toEqual([3, 1, 4]);
    expect(layout.links.reduce((sum, link) => sum + link.count, 0)).toBe(8);
    for (let i = 0; i < 3; i++) {
      expect(layout.links.filter((link) => link.from === i).reduce((sum, link) => sum + link.width, 0))
        .toBeCloseTo(layout.from[i].height);
      expect(layout.links.filter((link) => link.to === i).reduce((sum, link) => sum + link.width, 0))
        .toBeCloseTo(layout.to[i].height);
    }
    expect(layoutSankey([[0, 0], [0, 0]]).links).toEqual([]);
  });
});
