import { test, expect, Page } from '@playwright/test';
import { incidents, open } from './helpers';

// The code-fix views (v0.9.0). The user-facing promise is that a running code fix and the PR it
// opened are visible in the console, so these assert the console SHOWS what /api/codefixes
// reports - the same shape as the incident-list spec, against the API rather than a constant.
//
// Whether a run produces an attempt at all depends on the code-fix mode the harness installed and
// on the model's diagnosis, so the specs that need one skip with a PRECONDITION marker rather than
// failing; ui/run.sh admits only those. The section and the page themselves must always render.

/** The API's cap on one list read (#49). */
const CODEFIX_LIMIT = 200;

/**
 * An attempt is for an incident or - since v0.14.0 - for a GitHub issue handed to Hephaisto as a
 * work item. Exactly one of incidentId and workItemId is set; `issue` is owner/repo#n.
 */
type Attempt = {
  id: string;
  incidentId: string | null;
  workItemId: string | null;
  issue: string | null;
  issueUrl: string | null;
  state: string;
  prUrl: string | null;
  prBody: string | null;
  approvedBy: string | null;
  decidedThrough: string | null;
  failureReason: string | null;
};

async function attempts(page: Page): Promise<Attempt[]> {
  const res = await page.request.get(`/api/codefixes?limit=${CODEFIX_LIMIT}`);
  expect(res.ok()).toBeTruthy();

  // The newest first: an incident's attempt is among them on any stack that made one lately.
  const body = await res.json();
  return body;
}

// The code-fix pages were taken out of the console in v0.17.0 (the owner: "code fixes looks
// dead"); the backend, the MCP tools and the incident page's section stay. An old address goes
// to where the attempt is shown now.
test.describe('code fixes', () => {
  test('the old pages redirect: an incident\'s attempt to its incident, anything else to today', async ({ page }) => {
    await open(page, '/codefixes');
    await expect(page).toHaveURL(/\/$/);
    await expect(page.getByTestId('nav-codefixes')).toHaveCount(0);

    await open(page, '/codefixes/00000000-0000-0000-0000-000000000000');
    await expect(page).toHaveURL(/\/$/);

    const mine = (await attempts(page)).find(a => a.incidentId);
    if (mine) {
      await open(page, `/codefixes/${mine.id}`);
      await expect(page).toHaveURL(new RegExp(`/incidents/${mine.incidentId}#codefix$`));
    }
  });

  test('an incident page carries the code-fix section, with its attempts', async ({ page }) => {
    const listed = await attempts(page);

    // An incident with an attempt when there is one, so the attempt itself is checked; otherwise
    // any incident, because the section - mode and verdict - renders on every incident.
    const target = listed.find(a => a.incidentId)?.incidentId ?? (await incidents(page))[0]?.id;
    expect(target, 'no incident exists to open, which the console spec would already have failed on')
      .toBeTruthy();

    await open(page, `/incidents/${target}#codefix`);

    const section = page.getByTestId('codefix-section');
    await expect(section).toBeVisible();
    await expect(section).toHaveAttribute('id', 'codefix');
    await expect(section.getByTestId('codefix-mode')).toBeVisible();

    const mine = listed.filter(a => a.incidentId === target);
    for (const a of mine) {
      await expect(section.locator(`[data-testid="codefix-attempt"][data-attempt="${a.id}"]`)).toBeVisible();
    }

    // Approve and deny exist exactly when a plan is waiting - an approve button on a finished
    // attempt would invite somebody to authorise a write twice.
    const ready = mine.filter(a => a.state === 'PlanReady').length;
    await expect(section.getByTestId('codefix-approve')).toHaveCount(ready);
    await expect(section.getByTestId('codefix-deny')).toHaveCount(ready);
  });
});
