import { test, expect } from '@playwright/test';
import { open } from './helpers';

// The console's three areas (v0.16.0): planning, implementing, monitoring - each a label with its
// pages, in that order, and the health page's numbers. The dev stack's values-dev.yaml names four
// tiles on this stack's own Prometheus, so every one of them has an answer here.

test.describe('the three areas', () => {
  test('the navigation groups every page under its area, in the order of a day', async ({ page }) => {
    await open(page, '/status');

    const areas = page.locator('.hp-navgroup-name');
    await expect(areas).toHaveText(['planning', 'implementing', 'monitoring']);

    const planning = page.getByTestId('nav-area-planning');
    await expect(planning.getByTestId('nav-planner')).toBeVisible();
    await expect(planning.getByTestId('nav-review')).toBeVisible();

    const implementing = page.getByTestId('nav-area-implementing');
    await expect(implementing.getByTestId('nav-agents')).toBeVisible();
    await expect(implementing.getByTestId('nav-pullrequests')).toBeVisible();
    await expect(implementing.getByTestId('nav-codefixes')).toBeVisible();
    await expect(implementing.getByTestId('nav-workitems')).toBeVisible();

    const monitoring = page.getByTestId('nav-area-monitoring');
    await expect(monitoring.getByRole('link', { name: 'incidents' })).toBeVisible();
    await expect(monitoring.getByTestId('nav-health')).toBeVisible();
    await expect(monitoring.getByRole('link', { name: 'status' })).toBeVisible();
  });

  test('the health page shows a number and a level for every configured tile', async ({ page }) => {
    await open(page, '/health');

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

  test('the pull requests page says whether reviews are on, and lists each open one with a state when they are', async ({ page }) => {
    await open(page, '/pullrequests');

    const off = page.getByTestId('pullrequests-off');
    if (await off.count()) {
      await expect(off).toContainText('github.pullRequestReview.enabled');
      return;
    }

    await expect(page.getByTestId('pullrequests-read-at')).toBeVisible({ timeout: 60_000 });
    for (const state of await page.getByTestId('pullrequest-row').evaluateAll(els => els.map(e => e.getAttribute('data-state')))) {
      expect(['waiting', 'reviewing', 'reviewed', 'handedover', 'skipped', 'failed', 'ready', 'merged', 'closed']).toContain(state);
    }
  });
});
