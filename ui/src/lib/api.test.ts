import { afterEach, describe, expect, it, vi } from "vitest";
import { getComparison, getComparisonByRef, getSetResults, useProjectBaseline } from "./api";

describe("api optimizations", () => {
    afterEach(() => {
        vi.restoreAllMocks();
    });

    it("clears in-flight GET dedupe across mutations so post-mutation reloads do not coalesce onto stale GETs", async () => {
        let resolveStale!: (value: Response) => void;
        let call = 0;
        const fetchMock = vi.spyOn(globalThis, "fetch").mockImplementation(() => {
            call++;
            if (call === 1) {
                return new Promise<Response>((resolve) => {
                    resolveStale = resolve;
                });
            }
            if (call === 2) {
                return Promise.resolve(new Response(null, { status: 204 }));
            }
            return Promise.resolve(
                new Response(JSON.stringify({ metric_definitions: {}, sets: {}, experiment_baseline: { set: "fresh" } }), {
                    status: 200,
                    headers: { "Content-Type": "application/json" },
                }),
            );
        });

        const staleGet = getComparison("proj", "exp");
        await useProjectBaseline("proj", "exp");
        const fresh = await getComparison("proj", "exp");

        expect(fetchMock).toHaveBeenCalledTimes(3);
        expect(fresh.experiment_baseline?.set).toBe("fresh");

        resolveStale(
            new Response(JSON.stringify({ metric_definitions: {}, sets: {}, experiment_baseline: { set: "stale" } }), {
                status: 200,
                headers: { "Content-Type": "application/json" },
            }),
        );
        expect((await staleGet).experiment_baseline?.set).toBe("stale");
    });

    it("deduplicates concurrent in-flight GET requests and clears after settlement", async () => {
        let resolveFetch!: (value: Response) => void;
        const fetchMock = vi.spyOn(globalThis, "fetch").mockImplementation(
            () =>
                new Promise<Response>((resolve) => {
                    resolveFetch = resolve;
                }),
        );

        const p1 = getComparison("proj", "exp");
        const p2 = getComparison("proj", "exp");
        expect(fetchMock).toHaveBeenCalledTimes(1);

        resolveFetch(
            new Response(JSON.stringify({ metric_definitions: {}, sets: {} }), {
                status: 200,
                headers: { "Content-Type": "application/json" },
            }),
        );
        const [r1, r2] = await Promise.all([p1, p2]);
        expect(r1).toEqual(r2);

        // Next call after completion starts a fresh fetch
        fetchMock.mockResolvedValueOnce(
            new Response(JSON.stringify({ metric_definitions: {}, sets: {} }), {
                status: 200,
                headers: { "Content-Type": "application/json" },
            }),
        );
        await getComparison("proj", "exp");
        expect(fetchMock).toHaveBeenCalledTimes(2);
    });

    it("requests compact compare-by-ref and hydrates derived fields losslessly", async () => {
        const compactPayload = {
            metric_definitions: {
                acc: { name: "acc", min: 0, max: 1, aggregate_function: "Average" },
                latency: { name: "latency", min: 10, max: 0, aggregate_function: "Average" },
            },
            experiment_set: {
                project: "proj",
                experiment: "exp",
                set: "s1",
                results: {
                    q001: {
                        metrics: {
                            acc: { count: 3, value: 0.8, std_dev: 0.04, range_min: 0.75, range_max: 0.85 },
                            latency: { count: 3, value: 2.5, std_dev: 0.5, range_min: 2, range_max: 3 },
                        },
                    },
                },
            },
        };

        const fetchMock = vi.spyOn(globalThis, "fetch").mockResolvedValueOnce(
            new Response(JSON.stringify(compactPayload), {
                status: 200,
                headers: { "Content-Type": "application/json" },
            }),
        );

        const comparison = await getComparisonByRef("proj", "exp", "s1");

        expect(fetchMock).toHaveBeenCalledWith(
            expect.stringContaining("/api/projects/proj/experiments/exp/sets/s1/compare-by-ref"),
            expect.objectContaining({
                headers: { "X-Catalog-Fields": "compact" },
            }),
        );

        const result = comparison.experiment_set.results!["q001"];
        expect(result.ref).toBe("q001");
        expect(result.set).toBe("s1");

        const acc = result.metrics!["acc"];
        expect(acc.unique_refs).toBe(1);
        expect(acc.aggregate_function).toBe("Average");
        expect(acc.normalized).toBeCloseTo(0.8);
        expect(acc.coefficient_of_variation).toBeCloseTo(0.05);
        expect(acc.range).toBeCloseTo(0.1);

        const latency = result.metrics!["latency"];
        expect(latency.normalized).toBeCloseTo(0.75);
        expect(latency.range).toBeCloseTo(1);
    });

    it("appends fields=chart after metric-project in getSetResults", async () => {
        const fetchMock = vi.spyOn(globalThis, "fetch").mockResolvedValueOnce(
            new Response(JSON.stringify([]), {
                status: 200,
                headers: { "Content-Type": "application/json" },
            }),
        );

        await getSetResults("proj", "exp", "s1", "def-proj", "chart");

        expect(fetchMock).toHaveBeenCalledWith(
            expect.stringContaining("/sets/s1?metric-project=def-proj&fields=chart"),
            expect.anything(),
        );
    });
});
