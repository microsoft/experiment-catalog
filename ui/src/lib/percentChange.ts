export function isPercentChangeImprovement(
  percentChange: number,
  lowerIsBetter: boolean,
): boolean {
  return lowerIsBetter ? percentChange < 0 : percentChange > 0;
}
