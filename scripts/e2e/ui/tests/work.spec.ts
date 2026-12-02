import { test, expect, APIRequestContext } from '@playwright/test';
import { open } from './helpers';

// The agents & pull requests page (v0.17.0): every session and every pull request says its state
// in one word, whose turn it is, since when and why. Sessions are seeded as a runner reports them
// (see today.spec.ts); pull-request review rounds have no stand-in, so their part is checked for
// its shape here and for its states in WorkStatesTests.

const TOKEN = process.env.GITHUB_STANDIN_TOKEN ?? 'stand-in-github-token';
const RUNNER = `e2e-work-${Date.now()}`;

async function report(request: APIRequestContext) {
  const at = new Date().toISOString();
  const s = (n: number, status: string, extra: object = {}) =>
    ({ id: `w${n}`, title: `acme/e2e-work#${n}`, status, repository: 'acme/e2e-work', number: n, lastActivityAt: at, reviewsHandedOn: 0, pullRequest: null, note: null, ...extra });

  const res = await request.post('/api/runner/report', {
    headers: { Authorization: `Bearer ${TOKEN}` },
    data: {
      runner: RUNNER,
      sessions: [
        s(1, 'running'),
        s(2, 'idle'),
        s(3, 'stopped', { note: 'the session was stopped by hand' }),
        s(4, 'running', { title: 'acme/e2e-work#4 analysis 0123456789abcdef0123456789abcdef' }),
        // A pull request the reviewer does not know: the agent's own word on it.
        s(7, 'running', { pullRequest: { number: 70, url: 'https://github.com/acme/e2e-work/pull/70', state: 'merged', reviews: 1, lastVerdict: 'approve' } }),
      ],
      problems: [],
      queued: [{ repository: 'acme/e2e-work', number: 5, reason: 'waits for a free slot' }],
    },
  });
  expect(res.status()).toBe(204);
}

test.describe('agents & pull requests', () => {
  test.beforeAll(async ({ request }) => {
    const agents = await (await request.get('/api/agents')).json();
    test.skip(!agents.enabled, 'PRECONDITION: github.agents.enabled is not set on this install');
  });

  test('every session says its state, whose turn it is, since when and why', async ({ page }) => {
    await report(page.request);
    await open(page, '/agents');

    await expect(page.locator('h1')).toContainText('agents');
    const rowOf = (reference: string) => page.locator('[data-testid="agent-row"]').filter({ has: page.locator(`a[href="https://github.com/${reference.replace('#', '/issues/')}"]`) });
    const expectRow = async (reference: string, state: string, turn: string) => {
      const r = rowOf(reference);
      await expect(r).toHaveCount(1);
      await expect(r).toHaveAttribute('data-state', state);
      await expect(r).toHaveAttribute('data-turn', turn);
      await expect(r.getByTestId('work-state')).toHaveText(state);
      await expect(r.getByTestId('work-turn')).not.toBeEmpty();
      await expect(r.getByTestId('work-since')).not.toBeEmpty();
      await expect(r.getByTestId('work-why')).not.toBeEmpty();
    };

    await expectRow('acme/e2e-work#1', 'running', 'agent');
    await expectRow('acme/e2e-work#2', 'waiting for you', 'you');
    await expectRow('acme/e2e-work#3', 'stopped', 'you');
    await expectRow('acme/e2e-work#4', 'analysing', 'claude');
    await expect(rowOf('acme/e2e-work#7')).toHaveAttribute('data-turn', 'nobody');
    await expect(rowOf('acme/e2e-work#7').getByTestId('work-pull')).toHaveAttribute('href', 'https://github.com/acme/e2e-work/pull/70');

    // Queued: why it has no agent yet.
    const queued = page.locator('[data-testid="agent-row"][data-status="queued"]').filter({ hasText: 'acme/e2e-work#5' });
    await expect(queued).toHaveCount(1);
    await expect(queued.getByTestId('work-why')).toContainText('waits for a free slot');

    // The runner is listed with what it reported.
    await expect(page.locator('[data-testid="agents-runner"]').filter({ hasText: RUNNER })).toHaveCount(1);
  });

  test('the pull requests part says whether reviews are on, and each row whose turn it is', async ({ page }) => {
    await open(page, '/agents');

    const off = page.getByTestId('pullrequests-off');
    if (await off.count()) {
      await expect(off).toContainText('github.pullRequestReview.enabled');
      return;
    }

    await expect(page.getByTestId('pullrequests-read-at')).toBeVisible({ timeout: 60_000 });
    for (const r of await page.getByTestId('pullrequest-row').all()) {
      expect(['you', 'agent', 'claude', 'hephaisto', 'ci', 'author', 'nobody']).toContain(await r.getAttribute('data-turn'));
      await expect(r.getByTestId('work-state')).not.toBeEmpty();
      await expect(r.getByTestId('work-rounds')).toContainText(/of \d+ rounds?/);
    }
  });
});
