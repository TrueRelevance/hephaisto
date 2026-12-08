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
const TABLETS = ['iPad Mini'] as const;

/** The tabs' pages, the menu's, and - where the install has them - an issue's and an incident's. */
async function pages(page: Page): Promise<string[]> {
  const paths = ['/', '/planner', '/planner?view=all', '/planner?view=board', '/agents', '/incidents', '/status', '/search', '/account'];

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

async function width(page: Page) {
  return page.evaluate(() => ({
    screen: document.documentElement.clientWidth,
    page: document.documentElement.scrollWidth,
  }));
}

for (const name of [...PHONES, ...TABLETS]) {
  test.describe(`on ${name}`, () => {
    test.use(screen(name));

    test('no page is wider than the screen', async ({ page }) => {
      for (const path of await pages(page)) {
        await open(page, path);
        const w = await width(page);
        expect(w.page, `${path} scrolls sideways on ${name}: ${w.page}px on a ${w.screen}px screen`).toBeLessThanOrEqual(w.screen);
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

      const bar = page.locator('.hp-tabs');
      await expect(bar).toBeVisible();
      const box = (await bar.boundingBox())!;
      expect(Math.round(box.y + box.height), 'the tab bar ends at the foot of the screen').toBe(viewport.height);
      expect(Math.round(box.width), 'the tab bar spans the screen').toBe(viewport.width);

      for (const id of ['nav-today', 'nav-planner', 'nav-agents', 'nav-incidents']) {
        const tab = (await page.getByTestId(id).boundingBox())!;
        expect(tab.height, `${id} is ${tab.height}px tall`).toBeGreaterThanOrEqual(40);
        expect(tab.y, `${id} is inside the bar`).toBeGreaterThanOrEqual(box.y);
      }

      // The bar above stays where it was, with the mode and the menu in it, and the tab bar is
      // not drawn over it (a backdrop filter on the bar once made it the tab bar's containing
      // block, and the "bottom" bar sat on top).
      const nav = (await page.locator('.hp-nav').boundingBox())!;
      expect(nav.y).toBe(0);
      expect(nav.y + nav.height, 'the bar at the top and the tabs do not overlap').toBeLessThan(box.y);
      await expect(page.locator('.hp-mode')).toBeVisible();
      await expect(page.getByTestId('nav-more-toggle')).toBeVisible();

      // The last thing on the page can be scrolled clear of the bar.
      await page.evaluate(() => window.scrollTo(0, document.documentElement.scrollHeight));
      const footer = (await page.locator('.hp-version').boundingBox())!;
      expect(footer.y + footer.height, 'the version line ends above the tab bar').toBeLessThanOrEqual((await bar.boundingBox())!.y);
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
    const nav = (await page.locator('.hp-nav').boundingBox())!;
    const bar = (await page.locator('.hp-tabs').boundingBox())!;
    expect(await page.locator('.hp-tabs').evaluate(e => getComputedStyle(e).position)).toBe('static');
    expect(bar.y + bar.height, 'the tabs are inside the top bar').toBeLessThanOrEqual(nav.y + nav.height);
    await expect(page.getByTestId('profile')).toBeVisible();
  });
});
