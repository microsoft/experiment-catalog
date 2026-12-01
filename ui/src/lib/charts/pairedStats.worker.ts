import { summarizePairs, type MetricPair } from "./pairedData";

self.onmessage = (event: MessageEvent<{ metric: string; pairs: MetricPair[] }[]>) => {
  self.postMessage(event.data.map(({ metric, pairs }) => summarizePairs(metric, pairs)));
};
