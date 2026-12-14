/**
 * Centralized API service layer.
 *
 * Every fetch call that the UI makes goes through this module.  Components
 * import individual functions instead of constructing URLs and calling fetch
 * directly, which makes the code easier to test, refactor, and change.
 */
import { apiPrefix } from "./config";
import type { ComparisonTarget, RefFilter } from "./Tools";

// ── Helpers ─────────────────────────────────────────────────────────────────

function url(path: string): string {
    return `${apiPrefix}${path}`;
}

const JSON_HEADERS = {
    "Content-Type": "application/json",
} as const;

// ── Auth ────────────────────────────────────────────────────────────────────

export interface AuthStatus {
    username?: string;
    is_required?: boolean;
}

function toLocalReturnUrl(returnUrl: string): string {
    // Server accepts local URLs; convert absolute same-origin URLs to local paths.
    if (returnUrl.startsWith("/")) {
        return returnUrl;
    }

    if (typeof window === "undefined") {
        return "/";
    }

    try {
        const parsed = new URL(returnUrl, window.location.origin);
        if (parsed.origin === window.location.origin) {
            return `${parsed.pathname}${parsed.search}${parsed.hash}` || "/";
        }
    } catch {
        // Ignore parse errors and fall through to a safe default.
    }

    return "/";
}

export async function getAuthStatus(): Promise<AuthStatus> {
    const response = await fetch(url("/auth/status"), {
        credentials: "include",
    });
    return response.json() as Promise<AuthStatus>;
}

// ── Settings ────────────────────────────────────────────────────────────────

export async function getUiSettings(): Promise<UiSettings> {
    try {
        const response = await fetch(url("/api/settings"), {
            credentials: "include",
        });
        return response.json() as Promise<UiSettings>;
    } catch {
        return {};
    }
}

export function getLoginUrl(returnUrl: string): string {
    return `${apiPrefix}/auth/login?return-url=${encodeURIComponent(toLocalReturnUrl(returnUrl))}`;
}

// ── Fetch helper ────────────────────────────────────────────────────────────

const inflightGets = new Map<string, Promise<unknown>>();

async function fetchJson<T>(path: string, headers?: Record<string, string>): Promise<T> {
    const fullUrl = url(path);
    const cacheKey = headers ? `${fullUrl}\0${JSON.stringify(headers)}` : fullUrl;
    const existing = inflightGets.get(cacheKey);
    if (existing) {
        return existing as Promise<T>;
    }

    const request = (async (): Promise<T> => {
        const response = await fetch(fullUrl, {
            credentials: "include",
            ...(headers ? { headers } : {}),
        });
        if (response.status === 401) {
            // Clear stale cookie and redirect to login
            document.cookie =
                "auth_not_required=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/";
            const returnUrl = `${window.location.pathname}${window.location.search}${window.location.hash}`;
            window.location.href = getLoginUrl(returnUrl);
            throw new Error("Authentication required");
        }
        if (!response.ok) {
            throw new Error(`HTTP ${response.status}: ${response.statusText}`);
        }
        return response.json() as Promise<T>;
    })();

    inflightGets.set(cacheKey, request);
    try {
        return await request;
    } finally {
        if (inflightGets.get(cacheKey) === request) {
            inflightGets.delete(cacheKey);
        }
    }
}

async function mutate(path: string, init: RequestInit): Promise<Response> {
    inflightGets.clear();
    try {
        return await fetch(url(path), {
            credentials: "include",
            ...init,
        });
    } finally {
        inflightGets.clear();
    }
}

// ── Projects ────────────────────────────────────────────────────────────────

export async function listProjects(): Promise<Project[]> {
    return fetchJson<Project[]>("/api/projects");
}

export async function getProject(projectName: string): Promise<Project> {
    return fetchJson<Project>(`/api/projects/${encodeURIComponent(projectName)}`);
}

export async function getProjectLinks(projectName: string): Promise<CustomLink[]> {
    return fetchJson<CustomLink[]>(`/api/projects/${encodeURIComponent(projectName)}/links`);
}

export async function createProject(name: string): Promise<Response> {
    return mutate("/api/projects", {
        method: "POST",
        headers: JSON_HEADERS,
        body: JSON.stringify({ name }),
    });
}

export interface ProjectDisplayUpdate {
    emoji: string | null;
    note: string | null;
    ground_truth: string | null;
}

export async function updateProjectDisplay(
    projectName: string,
    display: ProjectDisplayUpdate,
): Promise<Response> {
    return mutate(`/api/projects/${encodeURIComponent(projectName)}/display`, {
        method: "PUT",
        headers: JSON_HEADERS,
        body: JSON.stringify(display),
    });
}

// ── Experiments ─────────────────────────────────────────────────────────────

export async function listExperiments(
    projectName: string,
): Promise<Experiment[]> {
    return fetchJson<Experiment[]>(
        `/api/projects/${projectName}/experiments`,
    );
}

export async function getExperiment(
    projectName: string,
    experimentName: string,
): Promise<Experiment> {
    return fetchJson<Experiment>(
        `/api/projects/${projectName}/experiments/${experimentName}`,
    );
}

export async function createExperiment(
    projectName: string,
    name: string,
    hypothesis: string,
): Promise<Response> {
    return mutate(`/api/projects/${projectName}/experiments`, {
        method: "POST",
        headers: JSON_HEADERS,
        body: JSON.stringify({ name, hypothesis }),
    });
}

export async function updateExperimentDisplay(
    projectName: string,
    experimentName: string,
    emoji: string | null,
    note: string | null,
): Promise<Response> {
    return mutate(
        `/api/projects/${encodeURIComponent(projectName)}/experiments/${encodeURIComponent(experimentName)}/display`,
        {
            method: "PUT",
            headers: JSON_HEADERS,
            body: JSON.stringify({ emoji, note }),
        },
    );
}

// ── Download ────────────────────────────────────────────────────────────────

export function getExperimentDownloadUrl(
    projectName: string,
    experimentName: string,
): string {
    return url(
        `/api/projects/${projectName}/experiments/${experimentName}/download`,
    );
}

export function getMetricsExportUrl(
    projectName: string,
    experimentName: string,
): string {
    return url(
        `/api/analysis/projects/${projectName}/experiments/${experimentName}/metrics?format=csv`,
    );
}

export function getArtifactManifestUrl(
    projectName: string,
    experimentName: string,
    types = "inference,evaluation",
): string {
    const params = new URLSearchParams({
        types,
        format: "jsonl",
    });
    return url(
        `/api/analysis/projects/${projectName}/experiments/${experimentName}/artifacts?${params}`,
    );
}

// ── Comparison ──────────────────────────────────────────────────────────────

export async function getComparison(
    projectName: string,
    experimentName: string,
    tagFilters?: string,
    target?: ComparisonTarget,
    refFilter?: RefFilter,
): Promise<Comparison> {
    const qs = comparisonQuery(tagFilters, target, refFilter);
    const comparison = await fetchJson<Comparison>(
        `/api/projects/${projectName}/experiments/${experimentName}/compare${qs}`,
    );
    assertComparisonTarget(target, comparison.comparison_target);
    return comparison;
}

export async function getComparisonByRef(
    projectName: string,
    experimentName: string,
    setName: string,
    tagFilters?: string,
    target?: ComparisonTarget,
    refFilter?: RefFilter,
): Promise<ComparisonByRef> {
    const qs = comparisonQuery(tagFilters, target, refFilter);
    const comparison = await fetchJson<ComparisonByRef>(
        `/api/projects/${projectName}/experiments/${experimentName}/sets/${setName}/compare-by-ref${qs}`,
        { "X-Catalog-Fields": "compact" },
    );
    hydrateCompactComparisonByRef(comparison);
    assertComparisonTarget(target, comparison.comparison_target);
    return comparison;
}

function hydrateCompactComparisonByRef(comparison: ComparisonByRef): void {
    const defs = comparison.metric_definitions ?? {};
    const entities = [
        comparison.project_baseline,
        comparison.experiment_baseline,
        comparison.comparison_target,
        comparison.experiment_set,
    ];
    for (const entity of entities) {
        if (!entity?.results) continue;
        for (const [refKey, result] of Object.entries(entity.results)) {
            if (!result) continue;
            if (result.ref === undefined) result.ref = refKey;
            if (result.set === undefined && entity.set) result.set = entity.set;
            if (!result.metrics) continue;
            for (const [metricName, metric] of Object.entries(result.metrics)) {
                if (!metric) continue;
                const def = defs[metricName];
                if (metric.unique_refs === undefined && metric.count !== undefined) {
                    metric.unique_refs = 1;
                }
                if (
                    metric.aggregate_function === undefined &&
                    def?.aggregate_function &&
                    def.aggregate_function !== "Default"
                ) {
                    metric.aggregate_function = def.aggregate_function;
                }
                if (
                    metric.normalized === undefined &&
                    metric.value !== undefined &&
                    def &&
                    def.min != null &&
                    def.max != null &&
                    def.min !== def.max
                ) {
                    metric.normalized = def.max > def.min
                        ? (metric.value - def.min) / (def.max - def.min)
                        : (def.min - metric.value) / (def.min - def.max);
                }
                if (
                    metric.coefficient_of_variation === undefined &&
                    metric.std_dev !== undefined &&
                    metric.value !== undefined &&
                    metric.value !== 0
                ) {
                    metric.coefficient_of_variation = metric.std_dev / Math.abs(metric.value);
                }
                if (
                    metric.range === undefined &&
                    metric.range_min !== undefined &&
                    metric.range_max !== undefined
                ) {
                    metric.range = metric.range_max - metric.range_min;
                }
            }
        }
    }
}

function assertComparisonTarget(
    target?: ComparisonTarget,
    actual?: { project: string; experiment: string; set?: string },
): void {
    if (target && (!actual ||
        target.project !== actual.project ||
        target.experiment !== actual.experiment ||
        target.set !== actual.set)) {
        throw new Error("Comparison response does not match the selected target.");
    }
}

function comparisonQuery(tagFilters?: string, target?: ComparisonTarget, refFilter?: RefFilter): string {
    const params = new URLSearchParams(target ? {
        "compare-project": target.project,
        "compare-experiment": target.experiment,
        "compare-set": target.set,
    } : undefined);
    if (refFilter) {
        params.set("ref-set", refFilter.set);
        params.set("ref-metric", refFilter.metric);
    }
    const query = [tagFilters, params.toString()].filter(Boolean).join("&");
    return query ? `?${query}` : "";
}

// ── Sets / Results ──────────────────────────────────────────────────────────

export async function getSets(
    projectName: string,
    experimentName: string,
): Promise<string[]> {
    return fetchJson<string[]>(
        `/api/projects/${projectName}/experiments/${experimentName}/sets`,
    );
}

export async function hideSet(
    projectName: string,
    experimentName: string,
    setName: string,
): Promise<Response> {
    return mutate(
        `/api/projects/${encodeURIComponent(projectName)}/experiments/${encodeURIComponent(experimentName)}/sets/${encodeURIComponent(setName)}/hidden`,
        {
            method: "PUT",
        },
    );
}

export async function getSetResults(
    projectName: string,
    experimentName: string,
    setName: string,
    definitionProject?: string,
    fields?: "chart",
): Promise<Result[]> {
    const parts: string[] = [];
    if (definitionProject) {
        parts.push(`metric-project=${encodeURIComponent(definitionProject)}`);
    }
    if (fields) {
        parts.push(`fields=${encodeURIComponent(fields)}`);
    }
    const qs = parts.length > 0 ? `?${parts.join("&")}` : "";
    return fetchJson<Result[]>(
        `/api/projects/${projectName}/experiments/${experimentName}/sets/${setName}${qs}`,
    );
}

// ── Baselines ───────────────────────────────────────────────────────────────

export async function useProjectBaseline(
    projectName: string,
    experimentName: string,
): Promise<Response> {
    return mutate(
        `/api/projects/${projectName}/experiments/${experimentName}/sets/:project/baseline`,
        {
            method: "PATCH",
            headers: JSON_HEADERS,
        },
    );
}

export async function setAsProjectBaseline(
    projectName: string,
    experimentName: string,
): Promise<Response> {
    return mutate(
        `/api/projects/${projectName}/experiments/${experimentName}/baseline`,
        {
            method: "PATCH",
            headers: JSON_HEADERS,
        },
    );
}

export async function setAsExperimentBaseline(
    projectName: string,
    experimentName: string,
    setName: string,
): Promise<Response> {
    return mutate(
        `/api/projects/${projectName}/experiments/${experimentName}/sets/${setName}/baseline`,
        {
            method: "PATCH",
            headers: JSON_HEADERS,
        },
    );
}

// ── Analysis ────────────────────────────────────────────────────────────────

export async function computeStatistics(
    projectName: string,
    experimentName: string,
): Promise<Response> {
    return mutate("/api/analysis/statistics", {
        method: "POST",
        headers: JSON_HEADERS,
        body: JSON.stringify({
            project: projectName,
            experiment: experimentName,
        }),
    });
}

export interface MeaningfulTagsRequest {
    project: string;
    experiment: string;
    set: string;
    metric: string;
    compare_to: string;
    exclude_tags?: string[];
    comparison_target?: ComparisonTarget;
}

export interface MeaningfulTagsResponse {
    tags: { impact: number; diff: number; tag: string; count?: number | null }[];
}

export async function getMeaningfulTags(
    body: MeaningfulTagsRequest,
): Promise<MeaningfulTagsResponse> {
    const response = await fetch(url("/api/analysis/meaningful-tags"), {
        method: "POST",
        headers: JSON_HEADERS,
        body: JSON.stringify(body),
        credentials: "include",
    });
    if (!response.ok) {
        throw new Error(`HTTP ${response.status}`);
    }
    return response.json() as Promise<MeaningfulTagsResponse>;
}

// ── Tags ────────────────────────────────────────────────────────────────────

export async function listTags(projectName: string): Promise<string[]> {
    return fetchJson<string[]>(`/api/projects/${projectName}/tags`);
}

// ── Annotations ─────────────────────────────────────────────────────────────

export async function addAnnotation(
    projectName: string,
    experimentName: string,
    set: string,
    annotation: Annotation,
): Promise<Response> {
    return mutate(
        `/api/projects/${projectName}/experiments/${experimentName}/results`,
        {
            method: "POST",
            headers: JSON_HEADERS,
            body: JSON.stringify({ set, annotations: [annotation] }),
        },
    );
}
