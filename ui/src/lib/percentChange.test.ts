import { describe, expect, it } from "vitest";
import { isPercentChangeImprovement } from "./percentChange";

describe("isPercentChangeImprovement", () => {
  it.each([
    [0.1, false, true],
    [-0.1, false, false],
    [-0.1, true, true],
    [0.1, true, false],
    [Number.POSITIVE_INFINITY, false, true],
    [Number.NEGATIVE_INFINITY, false, false],
    [Number.NEGATIVE_INFINITY, true, true],
    [Number.POSITIVE_INFINITY, true, false],
  ])("change %s with lowerIsBetter=%s is improvement=%s", (change, lowerIsBetter, expected) => {
    expect(isPercentChangeImprovement(change, lowerIsBetter)).toBe(expected);
  });
});
