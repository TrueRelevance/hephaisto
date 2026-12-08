import { test, expect, devices, Page } from '@playwright/test';
import { open } from './helpers';

// The console on a phone and a tablet (#335): an iPhone 14 Pro is a screen it is read on, so
// every page fits the screen's width, the four tabs are a bar at the foot within reach of a
// thumb, and a form field does not make iOS zoom the page. A desktop keeps the bar it had.
//
// Behaviour, not pixels: the visual baselines photograph the gallery at a desktop's width. What
// this holds is that no page is wider than the device - the failure that made the incident list
// and the planner's walk unusable on a phone before #335, measured at 1579 and 1120 CSS pixels on
// a 393-pixel screen.

// The device descriptors name WebKit for the iPhones; the suite runs Chromium, so only the
// screen, the touch and the user agent are taken - which is what the stylesheet sees.
function screen(name: keyof typeof devices) {
  const { defaultBrowserType: _, ...rest } = devices[name];
  return rest;
}

const PHONES = ['iPhone 14 Pro', 'iPhone SE', 'Pixel 7'] as const;
const TABLETS = ['iPad Mini', 'iPad Mini landscape'] as const;

/**
 * The tabs' pages, every page of the menu, the planner's views and the weekly review, and -
 * where the install has them - an issue's and an incident's.
 */
async function pages(page: Page): Promise<string[]> {
  const paths = [
    '/', '/planner', '/planner?view=all', '/planner?view=board', '/planner/review', '/agents', '/incidents',
    '/health', '/status', '/search', '/account',
  ];

  const planner = await (await page.request.get('/api/planner')).json().catch(() => null);
  const item = planner?.items?.find((i: { repository?: string }) => i.repository);
  if (item) {
    paths.push(`/issue/${item.repository}/${item.number}`);
  }

  const incidents = await (await page.request.get('/api/incidents?limit=1&state=any')).json().catch(() => []);
  if (Array.isArray(incidents) && incidents.length > 0) {
    paths.push(`/incidents/${incidents[0].id}`);
  }

  return paths;
}

/** The bars' boxes, read together so that no re-render falls between two of them. */
async function geometry(page: Page) {
  return page.evaluate(() => {
    const box = (e: Element | null) => {
      const r = e!.getBoundingClientRect();
      return { top: r.top, bottom: r.bottom, width: r.width, height: r.height };
    };
    const tabs = document.querySelector('.hp-tabs');
    return {
      nav: box(document.querySelector('.hp-nav')),
      tabs: box(tabs),
      tabsPosition: getComputedStyle(tabs!).position,
      tab: Object.fromEntries(['nav-today', 'nav-planner', 'nav-agents', 'nav-incidents']
        .map(id => [id, box(document.querySelector(`[data-testid="${id}"]`))])),
      footer: box(document.querySelector('.hp-version')),
    };
  });
}

async function width(page: Page) {
  return page.evaluate(() => ({
    screen: document.documentElement.clientWidth,
    page: document.documentElement.scrollWidth,
    // A table whose rows are narrower than its card: what a table made a block to scroll does
    // when it FITS - its rows shrink to their content and leave an empty band in the card.
    narrowRows: [...document.querySelectorAll<HTMLTableElement>('table.hp-table')]
      .filter(t => t.rows.length > 0 && t.getBoundingClientRect().width > 0)
      .map(t => ({ card: t.clientWidth, rows: t.rows[0].getBoundingClientRect().width }))
      // Two 1px borders and sub-pixel rounding apart; the band this catches is hundreds wide.
      .filter(t => t.rows < t.card - 4)
      .map(t => `${Math.round(t.rows)}px of rows in a ${t.card}px card`),
  }));
}

for (const name of [...PHONES, ...TABLETS]) {
  test.describe(`on ${name}`, () => {
    test.use(screen(name));

    test('no page is wider than the screen', async ({ page }) => {
      for (const path of await pages(page)) {
        await open(page, path);
        const w = await width(page);
        // Soft, so that one run names every page that is too wide, not only the first: CI's
        // install showed /status at 373px on an iPhone SE and checked nothing after it.
        expect.soft(w.page, `${path} scrolls sideways on ${name}: ${w.page}px on a ${w.screen}px screen`).toBeLessThanOrEqual(w.screen);
        expect.soft(w.narrowRows, `${path} on ${name} has a table narrower than its card`).toEqual([]);
      }
    });
  });
}

for (const name of PHONES) {
  test.describe(`the tabs on ${name}`, () => {
    test.use(screen(name));

    test('are a bar at the foot of the screen, each tab a thumb-sized target', async ({ page }) => {
      await open(page, '/incidents');
      const viewport = page.viewportSize()!;

      // Every box in one evaluate, retried: the circuit replaces the server-rendered DOM once
      // it is up, and a box read in between belongs to an element that is gone (WebKit returned
      // null for one on 2026-12-08).
      await expect(async () => {
        const g = await geometry(page);
        expect(Math.round(g.tabs.bottom), 'the tab bar ends at the foot of the screen').toBe(viewport.height);
        expect(Math.round(g.tabs.width), 'the tab bar spans the screen').toBe(viewport.width);
        for (const [id, tab] of Object.entries(g.tab)) {
          expect(tab.height, `${id} is ${tab.height}px tall`).toBeGreaterThanOrEqual(40);
          expect(tab.top, `${id} is inside the bar`).toBeGreaterThanOrEqual(g.tabs.top);
        }

        // The bar above stays where it was, and the tab bar is not drawn over it (a backdrop
        // filter on the bar once made it the tab bar's containing block, and the "bottom" bar
        // sat on top).
        expect(g.nav.top).toBe(0);
        expect(g.nav.bottom, 'the bar at the top and the tabs do not overlap').toBeLessThan(g.tabs.top);
      }).toPass();
      await expect(page.locator('.hp-mode')).toBeVisible();
      await expect(page.getByTestId('nav-more-toggle')).toBeVisible();

      // The last thing on the page can be scrolled clear of the bar.
      await expect(async () => {
        await page.evaluate(() => window.scrollTo(0, document.documentElement.scrollHeight));
        const g = await geometry(page);
        expect(g.footer.bottom, 'the version line ends above the tab bar').toBeLessThanOrEqual(g.tabs.top);
      }).toPass();
    });

    test('a tab is tapped, not clicked', async ({ page }) => {
      await open(page, '/');
      await page.getByTestId('nav-incidents').tap();
      await expect(page.locator('h1')).toContainText('incidents');
      await expect(page.getByTestId('nav-incidents')).toHaveClass(/\bactive\b/);
    });

    test('a form field is large enough that iOS does not zoom into it', async ({ page }) => {
      await open(page, '/incidents');
      const fields = page.locator('.hp-main :is(select, input[type="text"], input[type="search"], input:not([type]), textarea)');
      expect(await fields.count(), 'the incident filter has fields to check').toBeGreaterThan(0);
      const sizes = await fields.evaluateAll(els => els.map(e => parseFloat(getComputedStyle(e).fontSize)));
      for (const size of sizes) {
        expect(size).toBeGreaterThanOrEqual(16);
      }
    });
  });
}

test.describe('on a desktop', () => {
  test.use({ ...screen('Desktop Chrome'), viewport: { width: 1440, height: 900 } });

  test('the tabs stay in the bar at the top, beside the mark', async ({ page }) => {
    await open(page, '/');
    await expect(async () => {
      const g = await geometry(page);
      expect(g.tabsPosition).toBe('static');
      expect(g.tabs.bottom, 'the tabs are inside the top bar').toBeLessThanOrEqual(g.nav.bottom);
    }).toPass();
    await expect(page.getByTestId('profile')).toBeVisible();
  });
});
