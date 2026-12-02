import { test, expect, APIRequestContext } from '@playwright/test';
import { open } from './helpers';

// The today page (v0.17.0): everything happening now, at /, in four parts ordered by what needs
// the owner - needs you, running now, planned today and not started, done recently. Every row
// has one state word, who is up, since when and one next action.
//
// The agents' part is seeded the way a runner reports: POST /api/runner/report with a token the
// GitHub stand-in answers /user for. The sessions are for issues of their own repository
// (acme/e2e-ui), which is on no board, so no planner spec's issue is touched and each session is
// a row of its own. Pull-request review rounds and deployments have no stand-in (the reviewer
// asks GitHub's search, deployments ask Grafana): their states are TodayBoardTests' and
// WorkStatesTests'.

const TOKEN = process.env.GITHUB_STANDIN_TOKEN ?? 'stand-in-github-token';
const RUNNER = `e2e-ui-${Date.now()}`;
const NAME = 'e2e-today';
const ANALYSIS = '0123456789abcdef0123456789abcdef';

type Session = { id: string; title: string; status: string; repository: string; number: number; note?: string; lastActivityAt?: string };

const session = (n: number, status: string, extra: Partial<Session> = {}): Session =>
  ({ id: `s${n}`, title: `acme/e2e-ui#${n}`, status, repository: 'acme/e2e-ui', number: n, lastActivityAt: new Date().toISOString(), ...extra });

async function report(request: APIRequestContext, sessions: Session[], queued: { repository: string; number: number; reason: string }[] = []) {
  const res = await request.post('/api/runner/report', {
    headers: { Authorization: `Bearer ${TOKEN}` },
    data: { runner: RUNNER, sessions: sessions.map(s => ({ reviewsHandedOn: 0, pullRequest: null, note: null, path: null, ...s })), problems: [], queued },
  });
  expect(res.status(), 'the runner report is taken').toBe(204);
}

/** The seeded sessions: one for each state a session can be in without a pull request. */
const SEEDED = [
  session(1, 'running'),
  session(2, 'waiting'),
  session(3, 'error', { note: 'claude exited with code 1' }),
  session(4, 'running', { title: `acme/e2e-ui#4 analysis ${ANALYSIS}` }),
];
const QUEUED = [{ repository: 'acme/e2e-ui', number: 5, reason: 'one agent per repository: acme/e2e-ui#1 has it' }];

const row = (page: import('@playwright/test').Page, reference: string, kind = 'session') =>
  page.locator(`[data-testid="today-row"][data-kind="${kind}"][data-reference="${reference}"]`);

test.describe('the today page', () => {
  test.beforeAll(async ({ request }) => {
    const agents = await (await request.get('/api/agents')).json();
    test.skip(!agents.enabled, 'PRECONDITION: github.agents.enabled is not set on this install');
  });

  test.beforeEach(async ({ page }) => {
    await page.addInitScript(name => window.localStorage.setItem('hephaisto.feedback.name', name), NAME);
  });

  test('is the landing page, with four parts in the owner\'s order and every row in one state', async ({ page }) => {
    await report(page.request, SEEDED, QUEUED);
    await open(page, '/');

    await expect(page.locator('h1')).toContainText('today');
    await expect(page.getByTestId('nav-today')).toHaveClass(/\bactive\b/);

    const sections = page.getByTestId('today-section');
    await expect(sections).toHaveCount(4);
    expect(await sections.evaluateAll(els => els.map(e => e.getAttribute('data-section')))).toEqual(['needs-you', 'running', 'planned', 'done']);

    // The bar's counts are the parts' counts, and lead to them.
    for (const section of await sections.all()) {
      const slug = await section.getAttribute('data-section');
      const count = await section.getAttribute('data-count');
      await expect(page.locator(`[data-testid="today-count"][data-section="${slug}"] .hp-count`)).toHaveText(count!);
      await expect(section.getByTestId('today-row')).toHaveCount(Number(count));
    }

    // No row without a state, a turn, a time and an action - or a done row's details.
    for (const r of await page.getByTestId('today-row').all()) {
      await expect(r.getByTestId('today-state')).not.toBeEmpty();
      await expect(r.getByTestId('today-turn')).not.toBeEmpty();
      await expect(r.getByTestId('today-since')).not.toBeEmpty();
      expect(await r.locator('[data-testid="today-action"], [data-testid="today-details"]').count(), await r.getAttribute('data-key') ?? '').toBeGreaterThan(0);
    }
  });

  test('agent sessions are where their turn says: waiting and stopped need you, running and analysing run, queued waits', async ({ page }) => {
    await report(page.request, SEEDED, QUEUED);
    await open(page, '/');

    const expectRow = async (reference: string, section: string, state: string, turn: string, kind = 'session') => {
      const r = row(page, reference, kind);
      await expect(r).toHaveCount(1);
      await expect(r).toHaveAttribute('data-section', section);
      await expect(r).toHaveAttribute('data-turn', turn);
      await expect(r.getByTestId('today-state')).toHaveText(state);
    };

    await expectRow('acme/e2e-ui#1', 'running', 'running', 'agent');
    await expectRow('acme/e2e-ui#2', 'needs-you', 'waiting for you', 'you');
    await expectRow('acme/e2e-ui#3', 'needs-you', 'stopped', 'you');
    await expect(row(page, 'acme/e2e-ui#3').getByTestId('today-detail')).toHaveText('claude exited with code 1');
    await expectRow('acme/e2e-ui#4', 'running', 'analysing', 'claude');
    // An analysis session reads as what it is, without its id.
    await expect(row(page, 'acme/e2e-ui#4').getByTestId('today-title')).toHaveText('analysis of acme/e2e-ui#4');
    await expectRow('acme/e2e-ui#5', 'running', 'queued', 'agent', 'queued');
    await expect(row(page, 'acme/e2e-ui#5', 'queued').getByTestId('today-detail')).toContainText('one agent per repository');

    // Each leads somewhere: the issue on GitHub, in a new tab.
    const action = row(page, 'acme/e2e-ui#1').getByTestId('today-action');
    await expect(action).toHaveAttribute('href', 'https://github.com/acme/e2e-ui/issues/1');
    await expect(action).toHaveAttribute('target', '_blank');
  });

  test('follows the runners live: a new session and a change of state show without a reload', async ({ page }) => {
    await report(page.request, SEEDED, QUEUED);
    await open(page, '/');
    await expect(row(page, 'acme/e2e-ui#1')).toHaveCount(1);

    // A marker that a reload would wipe.
    await page.evaluate(() => { (window as unknown as { still: boolean }).still = true; });

    await report(page.request, [...SEEDED, session(6, 'running')], QUEUED);
    await expect(row(page, 'acme/e2e-ui#6')).toHaveAttribute('data-section', 'running', { timeout: 15_000 });

    await report(page.request, [...SEEDED, session(6, 'waiting')], QUEUED);
    await expect(row(page, 'acme/e2e-ui#6')).toHaveAttribute('data-section', 'needs-you', { timeout: 15_000 });
    await expect(row(page, 'acme/e2e-ui#6').getByTestId('today-state')).toHaveText('waiting for you');

    expect(await page.evaluate(() => (window as unknown as { still?: boolean }).still)).toBe(true);
  });

  test('an issue opens in a side panel with its actions, and closes back to the page', async ({ page }) => {
    await open(page, '/');

    const issue = page.locator('[data-testid="today-row"][data-kind="issue"][data-section="planned"]').first();
    test.skip(await issue.count() === 0, 'PRECONDITION: nothing planned for today is left unstarted on this board');

    const item = (await issue.getAttribute('data-item'))!;
    const reference = (await issue.getAttribute('data-reference'))!;

    // The circuit first: a link followed before the page is live only changes the address. A
    // row's button is enabled once the live page knows the name it acts under.
    await expect(issue.locator('button[data-testid="today-action"]')).toBeEnabled({ timeout: 30_000 });
    await issue.getByTestId('today-title').click();

    await expect(page).toHaveURL(new RegExp(`\\?detail=${encodeURIComponent(item)}$`));
    const panel = page.getByTestId('planner-detail');
    await expect(panel).toHaveAttribute('data-item', item);
    await expect(panel.getByTestId('planner-item')).toHaveAttribute('data-reference', reference);
    // Its state, its actions, its comments and Claude's part.
    await expect(panel.getByTestId('planner-detail-stage')).toHaveAttribute('data-stage', 'open');
    await expect(panel.getByTestId('planner-detail-actions')).toBeVisible();
    await expect(panel.getByTestId('planner-agent-start').or(panel.getByTestId('planner-agent-stop'))).toBeVisible();
    await expect(panel.getByTestId('planner-comments')).toBeVisible();
    await expect(panel.getByTestId('planner-claude')).toBeVisible();
    // The row it belongs to is marked, and the page is still behind it.
    await expect(issue).toHaveClass(/is-open/);
    await expect(page.getByTestId('today-section')).toHaveCount(4);

    await panel.getByTestId('planner-detail-close').click();
    await expect(page.getByTestId('planner-detail')).toHaveCount(0);
    await expect(page).toHaveURL(/\/$/);
  });

  test('reads at a phone\'s width: one column, no sideways scrolling', async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await report(page.request, SEEDED, QUEUED);
    await open(page, '/');

    await expect(page.getByTestId('today-row').first()).toBeVisible();
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    expect(overflow).toBeLessThanOrEqual(1);
  });
});
