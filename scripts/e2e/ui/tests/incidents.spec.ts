import { test, expect } from '@playwright/test';
import { fireAlert, open, settle } from './helpers';

// The incidents page by alert (v0.17.0-rc3). Most of a long open list is a few alerts firing again
// and again, so the page groups the open incidents by the alert that opened them, filters by alert
// and by how long they have been quiet - both in the address - and closes one alert's incidents as
// noise or as false positives: the ordinary close, counted first, with one line in the alert's note.
//
// The spec fires its own alerts at the webhook, under names no other spec uses, and closes them
// all again: it leaves the open list as it found it.

const RUN = Date.now().toString(36);
const NOISY = `E2eUiNoisy${RUN}`;
const SOLO = `E2eUiSolo${RUN}`;
const NAME = 'e2e-incidents';

test.describe.configure({ mode: 'serial' });

test.describe('incidents by alert', () => {
  const noisy: string[] = [];
  let solo = '';

  test.beforeAll(async ({ request }) => {
    // A retry of the serial group fires anew: start from none.
    noisy.length = 0;
    for (const deployment of ['noisy-api', 'noisy-worker', 'noisy-web']) {
      noisy.push(await fireAlert(request, NOISY, `${deployment}-${RUN}`));
    }
    solo = await fireAlert(request, SOLO, `solo-${RUN}`);
  });

  test.beforeEach(async ({ page }) => {
    await page.addInitScript(name => window.localStorage.setItem('hephaisto.feedback.name', name), NAME);
  });

  test('one alert\'s open incidents are one group, and the alert and last-signal filters are in the address', async ({ page }) => {
    await open(page, '/incidents');

    const group = page.locator(`[data-testid="incident-group"][data-alert="${NOISY}"]`);
    await expect(group).toHaveAttribute('data-count', '3', { timeout: 20_000 });
    await expect(group.getByTestId('incident-group-signal')).not.toBeEmpty();
    await expect(page.locator(`[data-testid="incident-group"][data-alert="${SOLO}"]`)).toHaveAttribute('data-count', '1');

    // The group leads to its incidents, and each row names its alert.
    await settle(async () => {
      await group.getByTestId('incident-group-link').click();
      await expect(page).toHaveURL(new RegExp(`alert=${NOISY}`), { timeout: 5_000 });
    });
    await expect(page.getByTestId('filter-alert')).toHaveValue(NOISY);
    await expect(page.getByTestId('incident-row')).toHaveCount(3);
    for (const r of await page.getByTestId('incident-row').all()) {
      await expect(r.getByTestId('row-alert')).toHaveText(NOISY);
    }
    await expect(page.getByTestId('incident-groups')).toHaveCount(0);

    // Fired a moment ago: none is quiet for a day, all three signalled within the hour.
    await settle(async () => {
      await page.getByTestId('filter-signal').selectOption('quiet');
      await expect(page).toHaveURL(/signal=quiet/, { timeout: 2_000 });
    });
    await expect(page.getByTestId('incident-row')).toHaveCount(0);
    await page.getByTestId('filter-signal').selectOption('1h');
    await expect(page.getByTestId('incident-row')).toHaveCount(3);

    // The address alone is the filter.
    await open(page, `/incidents?alert=${SOLO}`);
    await expect(page.getByTestId('incident-row')).toHaveCount(1);
  });

  test('an alert\'s incidents close as noise after a count, and one closes as a false positive from its page', async ({ page }) => {
    await open(page, '/incidents');
    const group = page.locator(`[data-testid="incident-group"][data-alert="${NOISY}"]`);
    await expect(group).toHaveAttribute('data-count', '3', { timeout: 20_000 });

    // The first click only counts.
    await settle(async () => {
      await page.getByTestId('incidents-actor').fill(NAME);
      await group.getByTestId('group-noise').click();
      await expect(page.getByTestId('bulk-preview')).toContainText(`3 open incidents of ${NOISY}`, { timeout: 5_000 });
    });
    await expect(page.getByTestId('bulk-confirm')).toHaveAttribute('data-op', 'noise');
    for (const id of noisy) {
      expect((await (await page.request.get(`/api/incidents/${id}`)).json()).state).not.toBe('Closed');
    }

    // A name typed while the page was still being made live is lost: type it until it holds.
    await settle(async () => {
      await page.getByTestId('bulk-actor').fill(NAME);
      await page.getByTestId('bulk-noise-reason').fill('fired by the UI suite');
      await expect(page.getByTestId('bulk-noise-confirm')).toBeEnabled({ timeout: 2_000 });
    });
    await page.getByTestId('bulk-noise-confirm').click();
    await expect(page.getByTestId('bulk-done')).toContainText(`closed 3 incidents of ${NOISY} as noise`);
    await expect(page.locator(`[data-testid="incident-group"][data-alert="${NOISY}"]`)).toHaveCount(0);
    for (const id of noisy) {
      expect((await (await page.request.get(`/api/incidents/${id}`)).json()).state).toBe('Closed');
    }

    // The note of the alert says so, on any of its incidents' pages.
    await open(page, `/incidents/${noisy[0]}`);
    await expect(page.getByText(/Closed 3 open incidents of this alert as noise/)).toBeVisible();

    // One incident, from its page: a false positive. Closed, the lifecycle controls give way to
    // "closed by", so the click is made once the page is live and the API says what it did.
    await open(page, `/incidents/${solo}`);
    await settle(async () => {
      await page.getByTestId('lifecycle-actor').fill(NAME);
      await expect(page.getByTestId('close-false-positive')).toBeEnabled({ timeout: 2_000 });
    });
    await page.getByTestId('close-false-positive').click();
    await expect.poll(async () => (await (await page.request.get(`/api/incidents/${solo}`)).json()).state, { timeout: 15_000 }).toBe('Closed');
    await open(page, `/incidents/${solo}`);
    await expect(page.getByText(/Closed an open incident of this alert as a false positive/)).toBeVisible();
  });

  test('an incident\'s page offers an empty Claude Code session, asked of the runner once', async ({ page }) => {
    const agents = await (await page.request.get('/api/agents')).json();
    test.skip(!agents.enabled, 'PRECONDITION: github.agents.enabled is not set on this install');

    const token = process.env.GITHUB_STANDIN_TOKEN ?? 'stand-in-github-token';
    const runner = `e2e-incidents-${RUN}`;
    const report = (owned: object[]) => page.request.post('/api/runner/report', {
      headers: { Authorization: `Bearer ${token}` },
      data: { runner, sessions: [], problems: [], queued: [], owned },
    });
    expect((await report([])).status()).toBe(204);

    // An incident of its own, closed again at the end.
    const alert = `E2eUiClaude${RUN}`;
    const id = await fireAlert(page.request, alert, `claude-${RUN}`);
    await open(page, `/incidents/${id}`);
    const box = page.getByTestId('incident-claude-code').getByTestId('claude-code');
    const identifier = `incident ${id.replace(/-/g, '').slice(0, 8)}`;
    await expect(box).toHaveAttribute('data-identifier', identifier);

    await settle(async () => {
      await page.getByTestId('lifecycle-actor').fill(NAME);
      await box.getByTestId('claude-code-open').click();
      await expect(box).toHaveAttribute('data-state', 'asked', { timeout: 5_000 });
    });
    await expect(box.getByTestId('claude-code-title')).toHaveText(`${identifier} ${alert}`);

    const work = await (await page.request.get('/api/runner/work', { headers: { Authorization: `Bearer ${token}` } })).json();
    expect((work.open ?? []).map((o: { title: string }) => o.title)).toContain(`${identifier} ${alert}`);

    const at = new Date().toISOString();
    expect((await report([{ id: `o-${RUN}`, title: `${identifier} ${alert}`, status: 'idle', path: '/dev', archived: false, createdAt: at, lastActivityAt: at }])).status()).toBe(204);
    await expect(box).toHaveAttribute('data-state', 'open', { timeout: 15_000 });
    await expect(box.getByTestId('claude-code-attach')).toHaveText(`agent-deck session attach "${identifier} ${alert}"`);

    await page.getByTestId('close-noise').click();
    await expect.poll(async () => (await (await page.request.get(`/api/incidents/${id}`)).json()).state, { timeout: 15_000 }).toBe('Closed');
  });
});
