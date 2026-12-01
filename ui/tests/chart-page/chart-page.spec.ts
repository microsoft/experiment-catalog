import { test, expect } from '../fixtures';
import * as data from '../mocks/data';

/**
 * Chart page (distribution chart) tests.
 *
 * The chart page is accessed via ?project=...&experiment=...&page=chart.
 * It fetches comparison data, the set list, and results for each set,
 * then renders a distribution chart with beeswarm + box-plot layers.
 */

// Helper: generate multiple results for a set with diverse metric values
function makeResults(
  setName: string,
  values: number[],
  annotations: Array<{ text?: string; uri?: string }> = [],
) {
  return values.map((v, i) => ({
    ref: `ref-${i}`,
    set: setName,
    ground_truth_uri: null,
    inference_uri: null,
    evaluation_uri: null,
    desc: `${setName} result ${i}`,
    is_baseline: false,
    created: '2026-01-20T09:00:00Z',
    runtime: 100,
    metrics: {
      accuracy: { count: 1, value: v, normalized: v, std_dev: 0, tags: [] },
      latency: { count: 1, value: v * 500, normalized: v * 500, std_dev: 0, tags: [] },
    },
    annotations: i === 0 ? annotations : [],
  }));
}

const setsList = ['set-a', 'set-b'];

const setAAnnotations = [
  { text: 'model: gpt-4o' },
  { text: 'run day: Tue' },
];

const setAResults = makeResults('set-a', [0.8, 0.85, 0.9, 0.75, 0.88], [
  { text: 'result-only metadata for set-a' },
]);

const setBResults = makeResults('set-b', [0.7, 0.72, 0.68, 0.74, 0.71], [
  { text: 'result-only metadata for set-b' },
]);

const baselineResults = makeResults('baseline', [0.6, 0.62, 0.58, 0.65, 0.61], [
  { text: 'result-only metadata for baseline' },
]);

function setAnnotation(set: string, annotations: Array<{ text: string }>) {
  return { set, annotations, is_baseline: false, created: '2026-01-20T09:00:00Z' };
}

/**
 * Register chart-specific route mocks that supplement the default fixture mocks.
 */
async function mockChartRoutes(page: import('@playwright/test').Page) {
  // Sets list endpoint (not covered by default fixtures)
  await page.route('**/api/projects/*/experiments/*/sets', (route) => {
    const url = route.request().url();
    // Only handle the exact sets-list call (no trailing path segment)
    if (url.endsWith('/sets') || url.includes('/sets?')) {
      return route.fulfill({ json: setsList });
    }
    return route.fallback();
  });

  // Override set results to return rich data with annotations
  await page.route('**/api/projects/*/experiments/*/sets/*', (route) => {
    const url = route.request().url();
    if (url.includes('compare-by-ref')) return route.fallback();
    if (route.request().method() === 'PATCH') return route.fallback();

    const setName = url.split('/sets/')[1]?.split('?')[0]?.split('/')[0];
    if (setName === 'set-a') return route.fulfill({ json: [
      ...setAResults, setAnnotation('set-a', setAAnnotations),
    ] });
    if (setName === 'set-b') return route.fulfill({ json: setBResults });
    if (setName === 'baseline') return route.fulfill({ json: [
      ...baselineResults, setAnnotation('baseline', [{ text: 'baseline config' }]),
    ] });
    return route.fulfill({ json: [] });
  });

  await page.route('**/api/projects/*/experiments/*/sets/*/compare-by-ref**', (route) => {
    const url = new URL(route.request().url());
    const setName = url.pathname.split('/sets/')[1]?.split('/')[0];
    const byRef = (results: ReturnType<typeof makeResults>) => Object.fromEntries(
      results.filter((result) => !url.searchParams.has('ref-set') || result.ref === 'ref-0')
        .map((result) => [result.ref, result]),
    );
    return route.fulfill({ json: {
      metric_definitions: {
        ...data.metricDefinitions,
        latency: { ...data.metricDefinitions.latency, tags: ['lower-is-better', 'elapsed_time'] },
      },
      project_baseline: { ...data.comparison.project_baseline, results: byRef(baselineResults) },
      experiment_baseline: { ...data.comparison.experiment_baseline, results: byRef(baselineResults) },
      experiment_set: {
        project: 'alpha-project', experiment: 'exp-001', set: setName,
        results: byRef(setName === 'set-a' ? setAResults : setName === 'set-b' ? setBResults : baselineResults),
      },
    } });
  });
}

test.describe('Chart page', () => {
  const chartUrl = '/?project=alpha-project&experiment=exp-001&page=chart';

  test.beforeEach(async ({ mockedPage: page }) => {
    await mockChartRoutes(page);
    await page.goto(chartUrl);
    // Wait for chart to load
    await expect(page.locator('.chart-container')).toBeVisible();
  });

  // ── Layout & Controls ─────────────────────────────────────────────────────

  test('displays project and experiment headings', async ({ mockedPage: page }) => {
    await expect(
      page.getByRole('heading', { name: /PROJECT: alpha-project/ }),
    ).toBeVisible();
    await expect(
      page.getByRole('heading', { name: /EXPERIMENT: exp-001/ }),
    ).toBeVisible();
  });

  test('shows back button', async ({ mockedPage: page }) => {
    await expect(page.locator('button.btn', { hasText: '←' })).toBeVisible();
  });

  test('chart type selector defaults to distribution', async ({ mockedPage: page }) => {
    const select = page.locator('#chart-select');
    await expect(select).toHaveValue('distribution');
  });

  test('metric selector is populated with available metrics', async ({ mockedPage: page }) => {
    const select = page.locator('#metric-select');
    await expect(select).toBeVisible();

    // Should contain both metrics from our mock data
    const options = select.locator('option');
    const texts = await options.allTextContents();
    expect(texts).toContain('accuracy');
    expect(texts).toContain('latency');
  });

  test('metric selector defaults to first metric alphabetically', async ({ mockedPage: page }) => {
    const select = page.locator('#metric-select');
    await expect(select).toHaveValue('accuracy');
  });

  // ── Chart Rendering ───────────────────────────────────────────────────────

  test('renders SVG chart with data', async ({ mockedPage: page }) => {
    const svg = page.locator('.chart-container svg');
    await expect(svg).toBeVisible();
  });

  test('ref boundary restricts raw chart values and an empty boundary stays empty', async ({ mockedPage: page }) => {
    let refs = ['ref-0'];
    await page.route('**/api/projects/*/experiments/*/compare?**', (route) =>
      route.fulfill({ json: { ...data.comparison, ref_filter_refs: refs } }));
    const config = btoa(JSON.stringify({
      ref_filter: { project: 'alpha-project', experiment: 'exp-001', set: 'set-a', metric: 'accuracy' },
    }));
    const request = page.waitForRequest((req) => req.url().includes('/compare?'));
    await page.goto(`${chartUrl}&config=${config}`);
    expect(new URL((await request).url()).searchParams.get('ref-set')).toBe('set-a');
    await expect(page.locator('.chart-container circle[r="4"]')).toHaveCount(4);
    await expect(page.locator('.chart-container tspan', { hasText: 'model: gpt-4o' })).toBeVisible();
    await expect(page.locator('.chart-container tspan', { hasText: 'baseline config' })).toHaveCount(2);
    const warning = page.locator('.ref-filter-warning');
    await expect(warning).toHaveAttribute('role', 'status');
    await expect(warning).toContainText('Ref filter active.');
    await expect(warning).toHaveCSS('color', 'rgb(255, 210, 127)');
    await expect(warning).toHaveCSS('background-color', 'rgb(48, 43, 31)');
    await expect(warning).toHaveCSS('border-left-width', '4px');

    refs = [];
    await page.reload();
    await expect(page.locator('.no-data')).toBeVisible();
    await expect(page.locator('.chart-container')).toHaveCount(0);
  });

  test('renders x-axis labels for each group', async ({ mockedPage: page }) => {
    const svg = page.locator('.chart-container svg');

    // Mock has different project/experiment baselines so they show separately
    await expect(svg.locator('text', { hasText: 'project-baseline' })).toBeVisible();
    await expect(svg.locator('text', { hasText: 'experiment-baseline' })).toBeVisible();
    await expect(svg.locator('text', { hasText: 'set-a' })).toBeVisible();
    await expect(svg.locator('text', { hasText: 'set-b' })).toBeVisible();
  });

  test('renders "Permutations" x-axis label', async ({ mockedPage: page }) => {
    await expect(page.locator('.x-label', { hasText: 'Permutations' })).toBeVisible();
  });

  test('renders y-axis with numeric ticks', async ({ mockedPage: page }) => {
    const svg = page.locator('.chart-container svg');
    // Y-axis should have at least one numeric tick
    const yTicks = svg.locator('text').filter({ hasText: /^\d+(\.\d+)?$/ });
    expect(await yTicks.count()).toBeGreaterThan(0);
  });

  // ── Annotations ───────────────────────────────────────────────────────────

  test('renders only set-level annotations below x-axis labels', async ({ mockedPage: page }) => {
    const svg = page.locator('.chart-container svg');

    // set-a has annotations: "model: gpt-4o" and "run day: Tue"
    await expect(svg.locator('tspan', { hasText: 'model: gpt-4o' })).toBeVisible();
    await expect(svg.locator('tspan', { hasText: 'run day: Tue' })).toBeVisible();
    await expect(svg.getByText('result-only metadata', { exact: false })).toHaveCount(0);
  });

  test('renders multiple annotations on separate lines', async ({ mockedPage: page }) => {
    const svg = page.locator('.chart-container svg');

    // Both annotations for set-a should be tspan elements with dy for line spacing
    const annotationTspans = svg.locator('tspan[font-size="11"]');
    // set-a has 2 annotations, project-baseline has 1, experiment-baseline has 1 = 4 total
    expect(await annotationTspans.count()).toBe(4);
  });

  test('baseline annotations are rendered', async ({ mockedPage: page }) => {
    const svg = page.locator('.chart-container svg');
    await expect(svg.locator('tspan', { hasText: 'baseline config' }).first()).toBeVisible();
  });

  test('sets without annotations show only the label', async ({ mockedPage: page }) => {
    const svg = page.locator('.chart-container svg');

    // set-b has no annotations — find its text element and verify no annotation tspans
    const setBText = svg.locator('text', { hasText: 'set-b' });
    await expect(setBText).toBeVisible();
    const annotationTspans = setBText.locator('tspan[font-size="11"]');
    expect(await annotationTspans.count()).toBe(0);
  });

  // ── Metric Switching ──────────────────────────────────────────────────────

  test('switching metric updates chart data', async ({ mockedPage: page }) => {
    const svg = page.locator('.chart-container svg');

    // Switch to latency
    await page.locator('#metric-select').selectOption('latency');

    // Chart should still be visible with data
    await expect(svg).toBeVisible();
    // Circles (beeswarm dots) should be present
    const circles = svg.locator('circle');
    expect(await circles.count()).toBeGreaterThan(0);
  });

  test('annotations persist after metric switch', async ({ mockedPage: page }) => {
    const svg = page.locator('.chart-container svg');

    // Switch metric
    await page.locator('#metric-select').selectOption('latency');

    // Annotations should still show
    await expect(svg.locator('tspan', { hasText: 'model: gpt-4o' })).toBeVisible();
    await expect(svg.locator('tspan', { hasText: 'run day: Tue' })).toBeVisible();
  });

  // ── Data Points ───────────────────────────────────────────────────────────

  test('renders beeswarm dots for each data point', async ({ mockedPage: page }) => {
    const svg = page.locator('.chart-container svg');
    const circles = svg.locator('circle');
    // 5 values per set × 4 groups (proj-baseline, exp-baseline, set-a, set-b) = 20
    expect(await circles.count()).toBe(20);
  });

  test('renders box plot elements', async ({ mockedPage: page }) => {
    const svg = page.locator('.chart-container svg');
    // Box plots use rect elements for the box
    const rects = svg.locator('rect');
    expect(await rects.count()).toBeGreaterThan(0);
  });

  // ── Visual Snapshot ─────────────────────────────────────────────────────────

  test('distribution chart visual snapshot', async ({ mockedPage: page }) => {
    const chartWrapper = page.locator('.chart-wrapper');
    await expect(chartWrapper).toBeVisible();

    await expect(chartWrapper).toHaveScreenshot('distribution-chart.png', {
      maxDiffPixelRatio: 0.01,
    });
  });

  // ── Error & Empty States ──────────────────────────────────────────────────

  test('shows no-data message when metric has no values', async ({ mockedPage: page }) => {
    // Override comparison to have no baselines and override sets list
    await page.route('**/api/projects/*/experiments/*/compare**', (route) =>
      route.fulfill({
        json: {
          metric_definitions: {},
          project_baseline: {},
          experiment_baseline: {},
          sets: [],
        },
      }),
    );
    await page.route('**/api/projects/*/experiments/*/sets', (route) => {
      if (route.request().url().endsWith('/sets') || route.request().url().includes('/sets?')) {
        return route.fulfill({ json: ['empty-set'] });
      }
      return route.fallback();
    });
    await page.route('**/api/projects/*/experiments/*/sets/empty-set', (route) =>
      route.fulfill({
        json: [
          {
            ref: 'ref-1',
            set: 'empty-set',
            is_baseline: false,
            created: '2026-01-20T09:00:00Z',
            metrics: {},
            annotations: [],
          },
        ],
      }),
    );

    await page.goto(chartUrl);
    await expect(page.locator('.no-data')).toBeVisible();
  });

  test('shows error state when API fails', async ({ mockedPage: page }) => {
    await page.route('**/api/projects/*/experiments/*/compare**', (route) =>
      route.fulfill({ status: 500, body: 'Internal Server Error' }),
    );

    await page.goto(chartUrl);
    await expect(page.getByText('Error loading data.')).toBeVisible();
  });

  // ── Baseline Labeling ─────────────────────────────────────────────────────

  test('shows separate baseline labels when baselines differ', async ({ mockedPage: page }) => {
    const svg = page.locator('.chart-container svg');
    // Default mock has different project/experiment baselines
    await expect(svg.locator('text', { hasText: 'project-baseline' })).toBeVisible();
    await expect(svg.locator('text', { hasText: 'experiment-baseline' })).toBeVisible();
  });

  test('shows combined baseline label when project and experiment baselines match', async ({ mockedPage: page }) => {
    // Override comparison so both baselines point to same project+experiment+set
    await page.route('**/api/projects/*/experiments/*/compare**', (route) =>
      route.fulfill({
        json: {
          ...data.comparison,
          project_baseline: {
            project: 'alpha-project',
            experiment: 'exp-001',
            set: 'baseline',
          },
          experiment_baseline: {
            project: 'alpha-project',
            experiment: 'exp-001',
            set: 'baseline',
          },
        },
      }),
    );

    await page.goto(chartUrl);
    await expect(page.locator('.chart-container')).toBeVisible();

    const svg = page.locator('.chart-container svg');
    // Combined label shows as "baseline: baseline"
    await expect(svg.locator('text', { hasText: 'baseline' })).toBeVisible();
    // Should NOT show separate project-baseline / experiment-baseline
    await expect(svg.locator('text', { hasText: 'project-baseline' })).not.toBeVisible();
    await expect(svg.locator('text', { hasText: 'experiment-baseline' })).not.toBeVisible();
  });

  test('paired comparison renders matched deltas, matrix, and conserved Sankey counts', async ({ mockedPage: page }) => {
    await page.locator('#chart-select').selectOption('paired');
    await expect(page.getByTestId('paired-count')).toHaveText('5/5');
    await expect(page.getByRole('region', { name: 'Paired change confidence interval' })).toHaveCount(0);
    await expect(page.locator('.interval-panel, svg.interval')).toHaveCount(0);
    const matrix = page.getByRole('region', { name: 'Transition matrix' });
    await expect(matrix.getByRole('cell')).toHaveCount(9);
    const counts = await matrix.getByRole('cell').allTextContents();
    expect(counts.reduce((sum, text) => sum + Number(text), 0)).toBe(5);
    const sankey = page.getByRole('region', { name: 'Sankey transitions' });
    await expect(sankey.locator('path')).toHaveCount(2);
    await expect(page.getByRole('table').last().getByRole('row', { name: /accuracy/ })).toContainText('+0.224');
    await expect(page.locator('.chart-container')).toHaveCount(0);
  });

  test('paired selectors swap direction and preserve distribution when switching back', async ({ mockedPage: page }) => {
    await page.locator('#chart-select').selectOption('paired');
    const delta = page.locator('.deltas').getByRole('row', { name: /accuracy/ });
    await expect(delta).toContainText('+0.224');
    await page.getByRole('button', { name: 'Swap sets' }).click();
    await expect(delta).toContainText('-0.224');
    await page.locator('#chart-select').selectOption('distribution');
    await expect(page.locator('.chart-container circle')).toHaveCount(20);
  });

  test('transition matrix labels each axis with the selected set and updates when swapped', async ({ mockedPage: page }) => {
    await page.locator('#chart-select').selectOption('paired');
    const matrix = page.getByRole('region', { name: 'Transition matrix' });
    await expect(matrix.locator('.matrix-axis-from')).toHaveText('From: baseline ↓');
    await expect(matrix.locator('.matrix-axis-from strong')).toHaveAttribute('title', /alpha-project\/exp-001\/baseline/);
    await expect(matrix.locator('.matrix-axis-to')).toHaveText('To: set-a →');
    await expect(matrix.getByRole('table')).toHaveAccessibleName(/Transitions from .*baseline.* to .*set-a/);
    await expect(matrix.getByText('From \\ To', { exact: true })).toHaveCount(0);
    await expect(matrix.locator('.matrix-corner')).toHaveText(['', '']);
    await page.getByRole('button', { name: 'Swap sets' }).click();
    await expect(matrix.locator('.matrix-axis-from')).toHaveText('From: set-a ↓');
    await expect(matrix.locator('.matrix-axis-to')).toHaveText('To: baseline →');
    await expect(matrix.getByRole('table')).toHaveAccessibleName(/Transitions from .*set-a.* to .*baseline/);
    await page.getByLabel('To set', { exact: true }).selectOption(JSON.stringify(['alpha-project', 'exp-001', 'set-b']));
    await expect(matrix.locator('.matrix-axis-to')).toHaveText('To: set-b →');
  });

  test('transition matrix uses light improvement, same-band, and regression colors with metric direction', async ({ mockedPage: page }) => {
    await page.locator('#chart-select').selectOption('paired');
    await expect(page.getByTestId('paired-count')).toHaveText('5/5');
    const cells = page.getByRole('region', { name: 'Transition matrix' }).locator('tbody td');
    const colors = () => cells.evaluateAll((elements) =>
      elements.map((element) => getComputedStyle(element, '::before').backgroundColor));
    const green = 'rgb(143, 191, 143)';
    const yellow = 'rgb(228, 189, 118)';
    const red = 'rgb(240, 140, 140)';
    await expect.poll(colors).toEqual([
      yellow, green, green,
      red, yellow, green,
      red, red, yellow,
    ]);
    expect(await cells.first().evaluate((element) => getComputedStyle(element, '::before').opacity)).toBe('0.12');
    await expect(cells.nth(1)).toHaveAttribute('title', /better band/);
    await expect(cells.nth(3)).toHaveAttribute('title', /worse band/);
    await expect(cells.nth(4)).toHaveAttribute('title', /same band/);

    await page.locator('#metric-select').selectOption('latency');
    await expect.poll(colors).toEqual([
      yellow, red, red,
      green, yellow, red,
      green, green, yellow,
    ]);
    await expect(cells.nth(1)).toHaveAttribute('title', /worse band/);
    await expect(cells.nth(3)).toHaveAttribute('title', /better band/);
  });

  test('colored band totals sum matrix outcomes and update with bands, direction, and swapped sets', async ({ mockedPage: page }) => {
    await page.locator('#chart-select').selectOption('paired');
    await expect(page.getByTestId('paired-count')).toHaveText('5/5');
    const totals = page.getByRole('group', { name: 'Band transition totals' }).locator('.band-total');
    const counts = () => totals.locator('strong').allTextContents();
    await expect.poll(counts).toEqual(['4', '1', '0']);
    await expect(totals.nth(0)).toHaveCSS('color', 'rgb(143, 191, 143)');
    await expect(totals.nth(1)).toHaveCSS('color', 'rgb(228, 189, 118)');
    await expect(totals.nth(2)).toHaveCSS('color', 'rgb(240, 140, 140)');
    await expect(page.locator('.summary-cards .good')).toHaveText('5');

    await page.locator('#metric-select').selectOption('latency');
    await expect.poll(counts).toEqual(['0', '5', '0']);
    await page.getByLabel('Band 2 starts at', { exact: true }).fill('350');
    await page.getByLabel('Band 3 starts at', { exact: true }).fill('400');
    await expect.poll(counts).toEqual(['0', '0', '5']);
    await page.getByRole('button', { name: 'Swap sets' }).click();
    await expect.poll(counts).toEqual(['5', '0', '0']);
    const matrixCounts = await page.locator('.matrix tbody td').allTextContents();
    expect(matrixCounts.reduce((sum, count) => sum + Number(count), 0)).toBe(5);
  });

  test('configurable bands validate input and metric changes honor lower-is-better and time formatting', async ({ mockedPage: page }) => {
    await page.locator('#chart-select').selectOption('paired');
    await expect(page.getByTestId('paired-count')).toHaveText('5/5');
    await page.getByRole('button', { name: 'Remove band 3', exact: true }).click();
    await page.getByLabel('Band 2 starts at', { exact: true }).fill('0.7');
    await expect(page.getByRole('region', { name: 'Transition matrix' }).getByRole('cell')).toHaveCount(4);
    await page.getByRole('button', { name: 'Add band', exact: true }).click();
    await page.getByLabel('Band 3 starts at', { exact: true }).fill('0.5');
    await expect(page.getByRole('alert')).toContainText('strictly increasing');
    await expect(page.getByRole('region', { name: 'Sankey transitions' })).toHaveCount(0);
    await page.getByRole('button', { name: 'Reset bands' }).click();
    await expect(page.getByLabel('Band 2 starts at', { exact: true })).toHaveValue('0.5');
    await expect(page.getByLabel('Band 3 starts at', { exact: true })).toHaveValue('0.8');
    await page.locator('#metric-select').selectOption('latency');
    await expect(page.locator('.deltas').getByRole('row', { name: /latency/ })).toContainText('+112ms');
    await expect(page.locator('.summary-cards .bad')).toHaveText('5');
  });

  test('named band rows update matrix and Sankey labels and retain edits per metric', async ({ mockedPage: page }) => {
    await page.locator('#chart-select').selectOption('paired');
    await expect(page.getByTestId('paired-count')).toHaveText('5/5');
    await page.getByLabel('Band 1 label', { exact: true }).fill('Needs work');
    await page.getByLabel('Band 2 label', { exact: true }).fill('Acceptable');
    await page.getByLabel('Band 3 label', { exact: true }).fill('Excellent');
    const matrix = page.getByRole('region', { name: 'Transition matrix' });
    const sankey = page.getByRole('region', { name: 'Sankey transitions' });
    await expect(matrix.getByRole('columnheader', { name: /Needs work/ })).toBeVisible();
    await expect(matrix.getByRole('rowheader', { name: /Excellent/ })).toBeVisible();
    await expect(sankey.locator('.band-legend')).toContainText('Acceptable');
    await expect(sankey.locator('path title').first()).toContainText('Acceptable');

    await page.locator('#metric-select').selectOption('latency');
    await expect(page.getByLabel('Band 1 label', { exact: true })).toHaveValue('Low');
    await page.locator('#metric-select').selectOption('accuracy');
    await expect(page.getByLabel('Band 1 label', { exact: true })).toHaveValue('Needs work');
    await page.getByRole('button', { name: 'Add band', exact: true }).click();
    await expect(page.getByRole('alert')).toContainText('start values');
    await page.getByLabel('Band 4 label', { exact: true }).fill('Outstanding');
    await page.getByLabel('Band 4 starts at', { exact: true }).fill('0.9');
    await expect(matrix.getByRole('cell')).toHaveCount(16);
    await expect(sankey.locator('.band-legend')).toContainText('Outstanding');
    await page.getByRole('button', { name: 'Remove band 4', exact: true }).click();
    await expect(matrix.getByRole('cell')).toHaveCount(9);
    await page.getByLabel('Band 2 label', { exact: true }).fill('Excellent');
    await expect(page.getByRole('alert')).toContainText('unique, non-empty label');
    await expect(matrix).toHaveCount(0);
    await page.getByRole('button', { name: 'Reset bands', exact: true }).click();
    await expect(page.getByLabel('Band 1 label', { exact: true })).toHaveValue('Low');
    await expect(matrix.getByRole('cell')).toHaveCount(9);
  });

  for (const { metric, start, end, value, suffix } of [
    { metric: 'accuracy', start: '0.5001', end: '0.5002', value: 0.50015, suffix: '' },
    { metric: 'latency', start: '1000.0001', end: '1000.0002', value: 1000.00015, suffix: 'ms' },
  ]) {
    test(`band labels preserve exact ${metric} boundaries in raw units`, async ({ mockedPage: page }) => {
      const results = { 'ref-1': { ...data.setAResult, metrics: { [metric]: { value } } } };
      await page.route('**/compare-by-ref', (route) => route.fulfill({ json: {
        ...data.comparisonByRef,
        metric_definitions: {
          ...data.metricDefinitions,
          latency: { ...data.metricDefinitions.latency, tags: ['lower-is-better', 'elapsed_time'] },
        },
        experiment_set: { ...data.comparisonByRef.experiment_set, results },
        experiment_baseline: { ...data.comparisonByRef.experiment_baseline, results },
      } }));
      await page.locator('#chart-select').selectOption('paired');
      await page.locator('#metric-select').selectOption(metric);
      await expect(page.getByTestId('paired-count')).toHaveText('1/1');
      await page.getByLabel('Band 2 starts at', { exact: true }).fill(start);
      await page.getByLabel('Band 3 starts at', { exact: true }).fill(end);

      const range = `${start}${suffix} to < ${end}${suffix}`;
      const matrix = page.getByRole('region', { name: 'Transition matrix' });
      await expect(matrix.getByRole('columnheader', { name: `Medium ${range}`, exact: true })).toBeVisible();
      await expect(matrix.getByRole('rowheader', { name: `Medium ${range}`, exact: true })).toBeVisible();
      await expect(matrix.locator('tbody td').nth(4)).toHaveText('1');
      await expect(matrix.locator('tbody td').nth(4)).toHaveAttribute('title', `Medium (${range}) → Medium (${range}): 1 refs (100.0%), same band`);
      const sankey = page.getByRole('region', { name: 'Sankey transitions' });
      await expect(sankey.locator('.band-legend')).toContainText(`Medium (${range}): 1 → 1`);
      await expect(sankey.locator('path title')).toHaveText(`Medium (${range}) → Medium (${range}): 1 refs`);
    });
  }

  test('band rows can be reordered after removal and addition without separating labels and starts', async ({ mockedPage: page }) => {
    await page.locator('#chart-select').selectOption('paired');
    await expect(page.getByTestId('paired-count')).toHaveText('5/5');
    await expect(page.getByRole('button', { name: 'Reorder band 1', exact: true })).toHaveCount(0);

    await page.getByRole('button', { name: 'Remove band 2', exact: true }).click();
    await expect(page.getByRole('button', { name: 'Reorder band 2', exact: true })).toBeDisabled();
    await page.getByRole('button', { name: 'Add band', exact: true }).click();
    await page.getByLabel('Band 3 label', { exact: true }).fill('Restored middle');
    await page.getByLabel('Band 3 starts at', { exact: true }).fill('0.5');
    await expect(page.getByRole('alert')).toContainText('strictly increasing');
    await page.getByRole('button', { name: 'Reorder band 3', exact: true })
      .dragTo(page.getByLabel('Band 2 label', { exact: true }));

    await expect(page.getByLabel('Band 1 label', { exact: true })).toHaveValue('Low');
    await expect(page.getByLabel('Band 2 label', { exact: true })).toHaveValue('Restored middle');
    await expect(page.getByLabel('Band 2 starts at', { exact: true })).toHaveValue('0.5');
    await expect(page.getByLabel('Band 3 label', { exact: true })).toHaveValue('High');
    await expect(page.getByLabel('Band 3 starts at', { exact: true })).toHaveValue('0.8');
    await expect(page.getByRole('alert')).toHaveCount(0);
    const matrix = page.getByRole('region', { name: 'Transition matrix' });
    await expect(matrix.getByRole('columnheader')).toHaveText([
      'To: set-a →', 'Low< 0.5', 'Restored middle0.5 to < 0.8', 'High≥ 0.8',
    ]);
    await expect(matrix.getByRole('cell')).toHaveCount(9);
    await expect(page.getByRole('region', { name: 'Sankey transitions' }).locator('.band-legend'))
      .toContainText('Restored middle (0.5 to < 0.8)');

    await page.getByRole('button', { name: 'Reorder band 2', exact: true })
      .dragTo(page.getByLabel('Band 3 label', { exact: true }));
    await expect(page.getByLabel('Band 3 label', { exact: true })).toHaveValue('Restored middle');
    await expect(page.getByLabel('Band 3 starts at', { exact: true })).toHaveValue('0.5');
    await expect(page.getByRole('alert')).toContainText('strictly increasing');
    await page.getByRole('button', { name: 'Reorder band 3', exact: true }).press('ArrowUp');
    await expect(page.getByRole('button', { name: 'Reorder band 2', exact: true })).toBeFocused();
    await page.getByRole('button', { name: 'Reorder band 2', exact: true }).press('ArrowUp');
    await expect(page.getByLabel('Band 1 label', { exact: true })).toHaveValue('Low');
    await expect(matrix.getByRole('cell')).toHaveCount(9);
    await page.locator('#metric-select').selectOption('latency');
    await page.locator('#metric-select').selectOption('accuracy');
    await expect(page.getByLabel('Band 2 label', { exact: true })).toHaveValue('Restored middle');
    await expect(page.getByLabel('Band 2 starts at', { exact: true })).toHaveValue('0.5');
  });

  test('band dragging preserves intervening rows and rejects dropping on the fixed first band', async ({ mockedPage: page }) => {
    await page.locator('#chart-select').selectOption('paired');
    await expect(page.getByTestId('paired-count')).toHaveText('5/5');
    await page.getByRole('button', { name: 'Add band', exact: true }).click();
    await page.getByLabel('Band 4 label', { exact: true }).fill('Top');
    await page.getByLabel('Band 4 starts at', { exact: true }).fill('0.9');
    const labels = page.locator('.band-editor input[aria-label$=" label"]');
    const expectLabels = (expected: string[]) => expect.poll(() =>
      labels.evaluateAll((inputs) => inputs.map((input) => (input as HTMLInputElement).value))).toEqual(expected);
    await page.getByRole('button', { name: 'Reorder band 4', exact: true })
      .dragTo(page.getByLabel('Band 2 label', { exact: true }));
    await expectLabels(['Low', 'Top', 'Medium', 'High']);
    await expect(page.getByLabel('Band 2 starts at', { exact: true })).toHaveValue('0.9');
    await expect(page.getByLabel('Band 3 starts at', { exact: true })).toHaveValue('0.5');
    await expect(page.getByLabel('Band 4 starts at', { exact: true })).toHaveValue('0.8');

    await page.getByRole('button', { name: 'Reorder band 2', exact: true })
      .dragTo(page.getByLabel('Band 1 label', { exact: true }));
    await expectLabels(['Low', 'Top', 'Medium', 'High']);
    await expect(page.locator('.band-editor .dragging, .band-editor .drop-target')).toHaveCount(0);

    await page.getByRole('button', { name: 'Reorder band 2', exact: true })
      .dragTo(page.getByLabel('Band 4 label', { exact: true }));
    await expectLabels(['Low', 'Medium', 'High', 'Top']);
    await expect(page.getByRole('alert')).toHaveCount(0);
    await expect(page.getByRole('region', { name: 'Transition matrix' }).getByRole('cell')).toHaveCount(16);
  });

  test('paired coverage includes unmatched references in the total', async ({ mockedPage: page }) => {
    const from = makeResults('baseline', Array(104).fill(0.5));
    const to = makeResults('set-a', Array(100).fill(0.75));
    const byRef = (results: ReturnType<typeof makeResults>) =>
      Object.fromEntries(results.map((result) => [result.ref, result]));
    await page.route('**/compare-by-ref', (route) => {
      const set = new URL(route.request().url()).pathname.split('/sets/')[1].split('/')[0];
      return route.fulfill({ json: {
        ...data.comparisonByRef,
        experiment_set: { ...data.comparisonByRef.experiment_set, set, results: byRef(set === 'baseline' ? from : to) },
        experiment_baseline: { ...data.comparisonByRef.experiment_baseline, results: byRef(from) },
      } });
    });
    await page.locator('#chart-select').selectOption('paired');
    await expect(page.getByTestId('paired-count')).toHaveText('100/104');
    await expect(page.locator('.summary-cards')).toContainText('Coverage (eligible/total refs)');
    await expect(page.locator('.deltas').getByRole('row', { name: /^accuracy/ }).getByRole('cell').last()).toHaveText('100/104');
    await page.getByRole('button', { name: 'Swap sets' }).click();
    await expect(page.getByTestId('paired-count')).toHaveText('100/104');
  });

  test('paired coverage counts eligible/total references per metric and updates with the selected pair', async ({ mockedPage: page }) => {
    const from = makeResults('baseline', [0.2, 0.4, 0.6, 0.8]).map((result) => ({
      ...result,
      metrics: { ...result.metrics, unscored: { count: 100, value: 0.5 } },
    }));
    const to = makeResults('set-a', [0.3, 0.5, 0.7, 0.9]).map((result, index) => ({
      ...result,
      ref: index === 3 ? 'only-to' : result.ref,
      metrics: {
        accuracy: { count: 100, value: index === 1 ? null : result.metrics.accuracy.value },
        latency: { count: 100, value: index === 2 ? result.metrics.latency.value : null },
        unscored: { count: 100, value: null },
      },
    }));
    const byRef = (results: Array<{ ref: string }>) =>
      Object.fromEntries(results.map((result) => [result.ref, result]));
    await page.route('**/compare-by-ref', (route) => {
      const set = new URL(route.request().url()).pathname.split('/sets/')[1].split('/')[0];
      return route.fulfill({ json: {
        ...data.comparisonByRef,
        experiment_set: {
          ...data.comparisonByRef.experiment_set, set,
          results: byRef(set === 'baseline' ? from : set === 'set-a' ? to : setBResults),
        },
        experiment_baseline: { ...data.comparisonByRef.experiment_baseline, results: byRef(from) },
      } });
    });
    await page.locator('#chart-select').selectOption('paired');
    const coverage = page.getByTestId('paired-count');
    await expect(coverage).toHaveText('2/5');
    const table = page.locator('.deltas');
    await expect(table.getByRole('columnheader', { name: 'Coverage (eligible/total refs)', exact: true })).toBeVisible();
    const metricCoverage = (name: string) => table.getByRole('row', { name: new RegExp(`^${name}`) }).getByRole('cell').last();
    await expect(metricCoverage('accuracy')).toHaveText('2/5');
    await expect(metricCoverage('latency')).toHaveText('1/5');
    await expect(metricCoverage('unscored')).toHaveText('0/5');
    await page.getByText('Excluded cases', { exact: true }).click();
    await expect(page.getByRole('region', { name: 'Paired comparison' })).toContainText('Only in From: 1; only in To: 1');
    await expect(page.getByRole('region', { name: 'Paired comparison' })).toContainText('matching refs without a finite score on both sides for accuracy: 1');

    await page.locator('#metric-select').selectOption('latency');
    await expect(coverage).toHaveText('1/5');
    await page.locator('#metric-select').selectOption('unscored');
    await expect(coverage).toHaveText('0/5');
    await expect(page.getByText('No paired numeric values', { exact: false })).toBeVisible();
    await expect(table).toBeVisible();
    await page.getByLabel('To set', { exact: true }).selectOption(JSON.stringify(['alpha-project', 'exp-001', 'set-b']));
    await expect(coverage).toHaveText('0/5');
    await expect(metricCoverage('accuracy')).toHaveText('4/5');
    await expect(metricCoverage('latency')).toHaveText('4/5');
    await expect(metricCoverage('unscored')).toHaveText('0/5');
    await page.locator('#metric-select').selectOption('accuracy');
    await expect(coverage).toHaveText('4/5');
    await page.getByRole('button', { name: 'Swap sets' }).click();
    await expect(coverage).toHaveText('4/5');
  });

  test('paired ref filtering reaches the aggregation API and reports unmatched refs', async ({ mockedPage: page }) => {
    const config = btoa(JSON.stringify({
      tags: 'include-tags=hard',
      ref_filter: { project: 'alpha-project', experiment: 'exp-001', set: 'set-a', metric: 'accuracy' },
    }));
    await page.goto(`${chartUrl}&config=${config}`);
    await expect(page.locator('.chart-container')).toBeVisible();
    const request = page.waitForRequest((req) => req.url().includes('compare-by-ref'));
    await page.locator('#chart-select').selectOption('paired');
    const url = new URL((await request).url());
    expect(url.searchParams.get('ref-set')).toBe('set-a');
    expect(url.searchParams.get('include-tags')).toBe('hard');
    await expect(page.getByTestId('paired-count')).toHaveText('1/1');
    const deltaCells = page.locator('.deltas').getByRole('row', { name: /accuracy/ }).getByRole('cell');
    await expect(deltaCells.nth(1)).toHaveText('—');
    await expect(deltaCells.nth(2)).toHaveText('—');
    await expect(page.getByRole('region', { name: 'Transition matrix' })).toBeVisible();
    await expect(page.getByRole('region', { name: 'Sankey transitions' })).toBeVisible();
  });

  test('paired view handles no overlap and allows retry after an API failure', async ({ mockedPage: page }) => {
    let fail = true;
    await page.route('**/compare-by-ref**', (route) => fail
      ? route.fulfill({ status: 500, body: 'failed' })
      : route.fulfill({ json: {
        ...data.comparisonByRef,
        experiment_set: { ...data.comparisonByRef.experiment_set, results: { other: setAResults[0] } },
      } }));
    await page.locator('#chart-select').selectOption('paired');
    await expect(page.getByRole('alert')).toContainText('HTTP 500');
    fail = false;
    await page.getByRole('button', { name: 'Retry', exact: true }).click();
    await expect(page.getByText('No paired numeric values', { exact: false })).toBeVisible();
    await expect(page.getByTestId('paired-count')).toHaveText('0/2');
    await page.getByText('Excluded cases', { exact: true }).click();
    await expect(page.getByRole('region', { name: 'Paired comparison' })).toContainText('Only in From: 1; only in To: 1');
    await expect(page.locator('.sankey')).toHaveCount(0);
  });

  test('paired view uses the active cross-project comparison target', async ({ mockedPage: page }) => {
    const target = { project: 'beta-project', experiment: 'remote-experiment', set: 'remote-control' };
    const remoteResults = Object.fromEntries(makeResults('remote-control', [0.4, 0.4, 0.4, 0.4, 0.4])
      .map((result) => [result.ref, result]));
    await page.route('**/experiments/*/compare?**', (route) =>
      route.fulfill({ json: { ...data.comparison, comparison_target: { ...target, result: data.baselineResult } } }));
    await page.route('**/compare-by-ref?**', (route) => {
      expect(new URL(route.request().url()).searchParams.get('compare-project')).toBe('beta-project');
      return route.fulfill({ json: {
        ...data.comparisonByRef,
        comparison_target: { ...target, results: remoteResults },
        experiment_set: {
          project: 'alpha-project', experiment: 'exp-001', set: 'set-a',
          results: Object.fromEntries(setAResults.map((result) => [result.ref, result])),
        },
      } });
    });
    await page.goto(`${chartUrl}&config=${btoa(JSON.stringify({ comparison_target: target }))}`);
    await expect(page.locator('.chart-container')).toBeVisible();
    await page.locator('#chart-select').selectOption('paired');
    await expect(page.getByLabel('From set', { exact: true }))
      .toHaveValue(JSON.stringify(['beta-project', 'remote-experiment', 'remote-control']));
    await expect(page.getByTestId('paired-count')).toHaveText('5/5');
    await expect(page.locator('.deltas').getByRole('row', { name: /accuracy/ })).toContainText('+0.436');
  });

  test('paired view exposes runtime metrics that are absent from raw results', async ({ mockedPage: page }) => {
    const metric = { value: 0.75, tags: [] };
    await page.route('**/experiments/*/compare', (route) => route.fulfill({ json: {
      ...data.comparison,
      sets: [{
        ...data.comparison.sets[0],
        result: { ...data.setAResult, metrics: { derived_score: metric } },
      }],
    } }));
    await page.route('**/compare-by-ref', (route) => route.fulfill({ json: {
      ...data.comparisonByRef,
      experiment_set: {
        ...data.comparisonByRef.experiment_set,
        results: { 'ref-1': { ...data.setAResult, metrics: { derived_score: metric } } },
      },
      experiment_baseline: {
        ...data.comparisonByRef.experiment_baseline,
        results: { 'ref-1': { ...data.baselineResult, metrics: { derived_score: { ...metric, value: 0.5 } } } },
      },
    } }));
    await page.goto(chartUrl);
    await page.locator('#chart-select').selectOption('paired');
    await page.locator('#metric-select').selectOption('derived_score');
    await expect(page.getByTestId('paired-count')).toHaveText('1/1');
    await expect(page.locator('.deltas').getByRole('row', { name: /derived_score/ })).toContainText('+0.250');
    await page.locator('#chart-select').selectOption('distribution');
    await expect(page.locator('#metric-select')).toHaveValue('accuracy');
    await expect(page.locator('.chart-container circle')).toHaveCount(20);
  });

  test('paired metric selector discovers per-ref-only metrics and reconciles pair changes', async ({ mockedPage: page }) => {
    await page.route('**/compare-by-ref', (route) => {
      const set = new URL(route.request().url()).pathname.split('/sets/')[1].split('/')[0];
      const metric = set === 'set-b' ? 'alternate_score' : 'derived_score';
      return route.fulfill({ json: {
        ...data.comparisonByRef,
        experiment_set: {
          ...data.comparisonByRef.experiment_set, set,
          results: { 'ref-1': { ...data.setAResult, metrics: { [metric]: { value: set === 'baseline' ? 0.5 : 0.75 } } } },
        },
        experiment_baseline: {
          ...data.comparisonByRef.experiment_baseline,
          results: { 'ref-1': { ...data.baselineResult, metrics: { [metric]: { value: 0.5 } } } },
        },
      } });
    });
    await page.locator('#chart-select').selectOption('paired');
    const selector = page.locator('#metric-select');
    await expect(selector).toHaveValue('derived_score');
    await expect(selector.locator('option')).toHaveText(['derived_score']);
    await expect(page.getByTestId('paired-count')).toHaveText('1/1');
    await expect(page.locator('.deltas').getByRole('row', { name: /derived_score/ })).toContainText('+0.250');
    await page.getByLabel('To set', { exact: true }).selectOption(JSON.stringify(['alpha-project', 'exp-001', 'set-b']));
    await expect(selector.locator('option')).toHaveText(['alternate_score', 'derived_score']);
    await expect(selector).toHaveValue('derived_score');
    await page.getByLabel('From set', { exact: true }).selectOption(JSON.stringify(['alpha-project', 'exp-001', 'set-b']));
    await expect(selector).toHaveValue('alternate_score');
    await expect(selector.locator('option')).toHaveText(['alternate_score']);
    await expect(page.getByTestId('paired-count')).toHaveText('1/1');
    await expect(page.locator('.deltas').getByRole('row', { name: /alternate_score/ })).toContainText('0.000');
  });

  test('paired chart guidance is visible beside each chart without the old comment blocks', async ({ mockedPage: page }) => {
    await page.locator('#chart-select').selectOption('paired');
    await expect(page.getByTestId('paired-count')).toHaveText('5/5');
    await expect(page.getByText('Use From for your control', { exact: false })).toBeVisible();
    await expect(page.locator('.band-controls')).toContainText('Keep the same boundaries when comparing different variants');
    const matrixHelp = page.getByRole('region', { name: 'Transition matrix' }).locator('.method').first();
    await expect(matrixHelp).toBeVisible();
    await expect(matrixHelp).toContainText('Diagonal cells stayed in the same band');
    const sankeyHelp = page.getByRole('region', { name: 'Sankey transitions' }).locator('.method');
    await expect(sankeyHelp).toBeVisible();
    await expect(sankeyHelp).toContainText('Wider ribbons mean more cases, not larger score changes');
    await expect(sankeyHelp).toContainText("Counts below show each band's From → To totals");
    await expect(sankeyHelp).toContainText('use the matrix for individual transition counts');
    await expect(sankeyHelp).not.toContainText('Hover a ribbon');
    await expect(page.getByText('Iterations are aggregated within each reference', { exact: false })).toBeVisible();
    await expect(page.getByText('n counts matched references, not iterations.', { exact: false })).toBeVisible();
    await expect(page.getByText('95% reference-level bootstrap intervals estimate the mean paired change', { exact: false })).toBeVisible();
    await expect(page.getByText('not variation across full reruns.', { exact: false })).toBeVisible();
    await expect(page.getByText('Inference and evaluator variability are not separately estimated.', { exact: false })).toBeVisible();
    await expect(page.locator('.summary-cards')).toContainText('Observed improved');
    await expect(page.locator('.summary-cards')).toContainText('Observed regressed');
    await expect(page.getByText('not statistically established improvements or regressions for individual cases.', { exact: false })).toBeVisible();
    await expect(page.getByText('Coverage shows n eligible references', { exact: false })).toBeVisible();
    await expect(page.getByText('How to use these charts', { exact: true })).toHaveCount(0);
    await expect(page.getByText('Excluded cases', { exact: true })).toHaveCount(0);
    for (const text of [
      "Paired by reference ID using each set's per-ref aggregate",
      'Improved / regressed use exact numeric changes',
      'Boundary values enter the upper band',
    ]) {
      await expect(page.getByText(text, { exact: false })).toHaveCount(0);
    }
  });

});
