import { test, expect } from '@playwright/test';
import { open, settle } from './helpers';

// The console's navigation (v0.17.0): four tabs - today, planning, agents & PRs, incidents - and
// the rest (health, status, search, account) in a small menu. The code-fix and work-item pages are
// gone; their old addresses lead somewhere. The health page's numbers: the dev stack's
// values-dev.yaml names four tiles on this stack's own Prometheus, so every one has an answer here.

test.describe('the navigation', () => {
  test('four tabs, in the order of a day, and the rest behind "more"', async ({ page }) => {
    await open(page, '/status');

    const tabs = page.locator('.hp-tabs > li > a');
    await expect(tabs).toHaveCount(4);
    await expect(page.getByTestId('nav-today')).toHaveAttribute('href', '');
    await expect(page.getByTestId('nav-planner')).toHaveAttribute('href', 'planner');
    await expect(page.getByTestId('nav-agents')).toHaveAttribute('href', 'agents');
    await expect(page.getByTestId('nav-incidents')).toHaveAttribute('href', 'incidents');
    expect(await tabs.evaluateAll(els => els.map(e => e.getAttribute('data-testid')))).toEqual(['nav-today', 'nav-planner', 'nav-agents', 'nav-incidents']);

    // Nothing of the removed pages is left.
    for (const gone of ['nav-codefixes', 'nav-workitems', 'nav-pullrequests-link']) {
      await expect(page.getByTestId(gone)).toHaveCount(0);
    }

    // The small menu holds the rest.
    const more = page.getByTestId('nav-more');
    await expect(more.getByTestId('nav-health')).toBeHidden();
    await page.getByTestId('nav-more-toggle').click();
    for (const id of ['nav-health', 'nav-status', 'nav-search', 'nav-account']) {
      await expect(more.getByTestId(id)).toBeVisible();
    }
  });

  test('each tab opens its page and is marked as the current one', async ({ page }) => {
    for (const [path, id, heading] of [['/', 'nav-today', 'today'], ['/planner', 'nav-planner', 'planning'], ['/agents', 'nav-agents', 'agents'], ['/incidents', 'nav-incidents', 'incidents']]) {
      await open(page, path);
      await expect(page.locator('h1')).toContainText(heading);
      await expect(page.getByTestId(id)).toHaveClass(/\bactive\b/);
    }
  });

  test('a tab clicked on a live page shows its view, also between today and planning', async ({ page }) => {
    // /, /today and /planner are one component (#344): without a full load between them, Blazor
    // kept the instance and did not render it again - the address changed, the page did not.
    await open(page, '/');
    await expect(page.locator('h1')).toContainText('today');

    await settle(async () => {
      await page.getByTestId('nav-planner').click();
      await expect(page).toHaveURL(/\/planner$/, { timeout: 2_000 });
      await expect(page.locator('h1')).toContainText('planning', { timeout: 2_000 });
    });
    await expect(page.getByTestId('nav-planner')).toHaveClass(/\bactive\b/);

    await page.getByTestId('nav-today').click();
    await expect(page).toHaveURL(/\/$/);
    await expect(page.locator('h1')).toContainText('today');
    await expect(page.getByTestId('today-bar')).toBeVisible();
  });

  test('old addresses lead to where their content is now', async ({ page }) => {
    // The work items and the code-fix list: today.
    for (const old of ['/workitems', '/codefixes']) {
      await open(page, old);
      await expect(page).toHaveURL(/\/$/);
      await expect(page.locator('h1')).toContainText('today');
    }

    // The planner's today view (rc7-rc9): the today page.
    await open(page, '/planner?view=today');
    await expect(page).toHaveURL(/\/$/);

    // /today is the same page; /pullrequests is the agents & PRs page.
    await open(page, '/today');
    await expect(page.locator('h1')).toContainText('today');
    await open(page, '/pullrequests');
    await expect(page.locator('h1')).toContainText('pull requests');
  });

  test('an issue has a page of its own, and the incidents page keeps its filter in the address', async ({ page }) => {
    // v0.17.0-rc3: any issue, on the board or not, at /issue/owner/repo/n.
    await open(page, '/issue/acme/e2e-nav/7');
    await expect(page.getByTestId('planner-detail')).toHaveAttribute('data-reference', 'acme/e2e-nav#7');
    await expect(page.getByTestId('issue-github')).toHaveAttribute('href', 'https://github.com/acme/e2e-nav/issues/7');
    await expect(page.getByTestId('issue-timeline')).toBeVisible();
    await expect(page.getByTestId('issue-pulls')).toBeVisible();
    await page.getByTestId('planner-detail-close').click();
    await expect(page).toHaveURL(/\/$/);
    await expect(page.locator('h1')).toContainText('today');

    await open(page, '/incidents?alert=NoSuchAlert&signal=quiet');
    await expect(page.getByTestId('filter-alert')).toHaveValue('NoSuchAlert');
    await expect(page.getByTestId('filter-signal')).toHaveValue('quiet');
    // The circuit first: a choice made before the page is live changes nothing.
    await settle(async () => {
      await page.getByTestId('filter-signal').selectOption('24h');
      await expect(page).toHaveURL(/signal=24h/, { timeout: 2_000 });
    });
    await expect(page).toHaveURL(/alert=NoSuchAlert/);
  });

  test('the health page shows a number and a level for every configured tile', async ({ page }) => {
    await open(page, '/health');
    test.skip(await page.getByTestId('health-off').count() > 0, 'PRECONDITION: this install names no health tiles');

    const tiles = page.getByTestId('health-tile');
    await expect(tiles.first()).toBeVisible();
    const n = await tiles.count();
    expect(n).toBeGreaterThan(0);

    // A number for each: this stack's Prometheus answers every query values-dev.yaml names.
    const values = await page.getByTestId('health-value').allTextContents();
    expect(values).toHaveLength(n);
    for (const v of values) expect(v.trim()).toMatch(/^-?[\d,.]+/);

    // A level as an attribute, not a colour: the assertion survives a stylesheet change.
    for (const level of await tiles.evaluateAll(els => els.map(e => e.getAttribute('data-level')))) {
      expect(['ok', 'warning', 'critical']).toContain(level);
    }
    await expect(page.getByTestId('health-problem')).toHaveCount(0);
  });
});
