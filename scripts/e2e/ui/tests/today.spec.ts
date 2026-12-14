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
      // Every row is shown, but for the incidents past the first few under the work (rc3): those
      // are behind the part's "show all", which says how many.
      const shown = await section.getByTestId('today-row').count();
      if (shown < Number(count)) {
        await expect(section.getByTestId('today-incidents-more')).toBeVisible();
      } else {
        expect(shown).toBe(Number(count));
      }
    }

    // No row without a state, a turn, a time and an action - or a done row's details.
    for (const r of await page.getByTestId('today-row').all()) {
      await expect(r.getByTestId('today-state')).not.toBeEmpty();
      await expect(r.getByTestId('today-turn')).not.toBeEmpty();
      await expect(r.getByTestId('today-since')).not.toBeEmpty();
      // What the row is about, in a word (rc3): issue, pull request, agent session, deployment, incident.
      await expect(r.getByTestId('today-kind')).toHaveText(/issue|pull request|agent session|queued|deployment|incident/);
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

  test('an issue opens on a page of its own with its actions, and the old panel address leads there', async ({ page }) => {
    await open(page, '/');

    const issue = page.locator('[data-testid="today-row"][data-kind="issue"][data-section="planned"]').first();
    test.skip(await issue.count() === 0, 'PRECONDITION: nothing planned for today is left unstarted on this board');

    const item = (await issue.getAttribute('data-item'))!;
    const reference = (await issue.getAttribute('data-reference'))!;
    const path = `/issue/${reference.replace('#', '/')}`;

    // The circuit first: a link followed before the page is live only changes the address. A
    // row's button is enabled once the live page knows the name it acts under.
    await expect(issue.locator('button[data-testid="today-action"]')).toBeEnabled({ timeout: 30_000 });
    await issue.getByTestId('today-title').click();

    await expect(page).toHaveURL(new RegExp(`${path}$`));
    const detail = page.getByTestId('planner-detail');
    await expect(detail).toHaveAttribute('data-item', item);
    await expect(detail.getByTestId('planner-item')).toHaveAttribute('data-reference', reference);
    // Its state, its actions, its pull requests, its timeline, its comments and Claude's part.
    await expect(detail.getByTestId('planner-detail-stage')).toHaveAttribute('data-stage', 'open');
    await expect(detail.getByTestId('planner-detail-actions')).toBeVisible();
    await expect(detail.getByTestId('planner-agent-start').or(detail.getByTestId('planner-agent-stop'))).toBeVisible();
    // An open issue can be marked done from its page whatever its stage (#335) - not suggested
    // while nobody has worked on it, so a plain button, and the last of its row: one click closes
    // the issue on GitHub. The primary variant, at ready to close, is held in planner.spec.ts on
    // the stand-in's merged issue. A merged issue whose deployment is still being followed takes
    // this same branch; the stand-in follows no deployment, so that stage is TodayStageTests' only.
    const markDone = detail.getByTestId('planner-stage-done');
    await expect(markDone).toBeVisible();
    await expect(markDone).toHaveAttribute('data-suggested', 'false');
    await expect(markDone).not.toHaveClass(/hp-submit/);
    await expect(detail.getByTestId('planner-detail-actions').locator('button').last()).toHaveAttribute('data-testid', 'planner-stage-done');
    await expect(detail.getByTestId('issue-pulls')).toBeVisible();
    await expect(detail.getByTestId('issue-timeline').getByTestId('issue-event').first()).toContainText('opened by');
    await expect(detail.getByTestId('issue-labels').getByTestId('issue-labels-of').first()).toHaveAttribute('data-reference', /#\d+$/);
    await expect(detail.getByTestId('planner-comments')).toBeVisible();
    await expect(detail.getByTestId('planner-claude')).toBeVisible();
    await expect(detail.getByTestId('claude-code')).toBeVisible();
    // A page, not a panel over the today view.
    await expect(page.getByTestId('today-section')).toHaveCount(0);

    await detail.getByTestId('planner-detail-close').click();
    await expect(page).toHaveURL(/\/$/);
    await expect(page.getByTestId('planner-detail')).toHaveCount(0);

    // v0.17.0's side panel address.
    await open(page, `/?detail=${encodeURIComponent(item)}`);
    await expect(page).toHaveURL(new RegExp(`${path}$`));
  });

  test('every row names its kind, and the filter shows all, the work or the incidents, in the address', async ({ page }) => {
    await report(page.request, SEEDED, QUEUED);
    await open(page, '/');
    await expect(row(page, 'acme/e2e-ui#1')).toHaveCount(1);
    await expect(page.getByTestId('today-show-all')).toHaveAttribute('aria-pressed', 'true');

    // The work alone: no incident.
    await page.getByTestId('today-show-work').click();
    await expect(page).toHaveURL(/\?show=work$/);
    await expect(page.locator('[data-testid="today-row"][data-kind="incident"]')).toHaveCount(0);
    await expect(row(page, 'acme/e2e-ui#1')).toHaveCount(1);

    // The incidents alone: nothing else.
    await page.getByTestId('today-show-incidents').click();
    await expect(page).toHaveURL(/\?show=incidents$/);
    await expect(row(page, 'acme/e2e-ui#1')).toHaveCount(0);
    for (const r of await page.getByTestId('today-row').all()) {
      await expect(r).toHaveAttribute('data-kind', 'incident');
    }

    // All again: in each part, the incidents come below the work.
    await page.getByTestId('today-show-all').click();
    await expect(row(page, 'acme/e2e-ui#1')).toHaveCount(1);
    for (const section of await page.getByTestId('today-section').all()) {
      const kinds = await section.getByTestId('today-row').evaluateAll(els => els.map(e => e.getAttribute('data-kind')));
      const first = kinds.indexOf('incident');
      if (first >= 0) {
        expect(kinds.slice(first).every(k => k === 'incident'), kinds.join(',')).toBe(true);
      }
    }
  });

  test('a session\'s title leads to its issue\'s page, which offers the session and an empty one in Claude Code', async ({ page }) => {
    await report(page.request, SEEDED, QUEUED);
    await open(page, '/');

    // An agent's session: its title leads to the issue's page, where the session is shown and none is offered.
    await expect(row(page, 'acme/e2e-ui#2').getByTestId('today-title')).toHaveAttribute('href', 'issue/acme/e2e-ui/2');
    await open(page, '/issue/acme/e2e-ui/2');
    const agent = page.getByTestId('claude-code');
    await expect(agent).toHaveAttribute('data-state', 'open');
    await expect(agent.getByTestId('claude-code-session')).toHaveAttribute('data-agent', 'true');
    await expect(agent.getByTestId('claude-code-attach')).toHaveText('agent-deck session attach "acme/e2e-ui#2"');
    await expect(agent.getByTestId('claude-code-open')).toHaveCount(0);

    // An issue with no session: asked once, the runner sees the ask, and the session it reports is shown.
    const number = 900 + Math.floor(Math.random() * 90);
    await open(page, `/issue/acme/e2e-ui/${number}`);
    const box = page.getByTestId('claude-code');
    await expect(box).toHaveAttribute('data-state', 'none');
    await expect(box.getByTestId('claude-code-open')).toBeEnabled({ timeout: 30_000 });
    await box.getByTestId('claude-code-open').click();
    await expect(box).toHaveAttribute('data-state', 'asked');
    await expect(box.getByTestId('claude-code-title')).toHaveText(`acme/e2e-ui#${number}`);

    const work = await (await page.request.get('/api/runner/work', { headers: { Authorization: `Bearer ${TOKEN}` } })).json();
    const ask = (work.open ?? []).find((o: { identifier: string }) => o.identifier === `acme/e2e-ui#${number}`);
    expect(ask, 'the runner is asked for the empty session').toBeTruthy();
    expect(ask.repository).toBe('acme/e2e-ui');
    expect(ask.requestedBy).toBe(NAME);
    expect(work.humanTitles).toBe(true);

    const created = new Date().toISOString();
    const res = await page.request.post('/api/runner/report', {
      headers: { Authorization: `Bearer ${TOKEN}` },
      data: {
        runner: RUNNER, sessions: [], problems: [], queued: [],
        owned: [{ id: `o${number}`, title: `acme/e2e-ui#${number} for the owner`, status: 'idle', path: '/dev/e2e-ui', archived: false, createdAt: created, lastActivityAt: created }],
      },
    });
    expect(res.status()).toBe(204);
    await expect(box).toHaveAttribute('data-state', 'open', { timeout: 15_000 });
    await expect(box.getByTestId('claude-code-session')).toHaveAttribute('data-agent', 'false');
    await expect(box.getByTestId('claude-code-attach')).toHaveText(`agent-deck session attach "acme/e2e-ui#${number} for the owner"`);
    await expect(box.getByTestId('claude-code-created')).toContainText('created');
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
