import { execFileSync } from 'node:child_process';
import { test, expect, Page, APIRequestContext } from '@playwright/test';
import { open, settle } from './helpers';

// The planner (v0.15.0): one GitHub project's open issues - walked one at a time, the day's plan,
// and everything that is open under its top-level issue.
//
// EVERY BUTTON IS PRESSED, AND WHAT IT DID IS READ ON THE OTHER SIDE. The page is checked against
// /api/planner, never against itself, and a click is believed only when the board says so:
//
//   - the stand-in's board   GITHUB_STANDIN_URL=http://<host>:8110   (the default tier; $0)
//   - github.com             PLANNER_E2E_LIVE=1, read with the `gh` of whoever runs the suite
//                            (scripts/e2e/planner-live.sh makes the issues and names them)
//
// With neither, only the first spec runs - the page must say whether the planner is on - and the
// rest skip with a PRECONDITION marker.
//
// The specs are serial and each uses an issue of its own (ITEMS below), because two of them
// close what they touch. Against the stand-in the board is seeded anew before the first one.

const STANDIN = process.env.GITHUB_STANDIN_URL?.replace(/\/$/, '');
const LIVE = process.env.PLANNER_E2E_LIVE === '1';

/** Which issue each spec presses buttons on, by reference. The stand-in's seeded board unless the live runner says otherwise. */
const ITEMS: Record<string, string> = {
  fields: 'acme/billing#88',
  day: 'acme/planning#21',
  carried: 'acme/scraper#57',
  leftoverYesterday: 'acme/web#250',
  leftoverOlder: 'acme/api#452',
  later: 'acme/infra#31',
  plannedToday: 'acme/billing#92',
  plannedLater: 'acme/web#251',
  closeDone: 'acme/api#431',
  closeNotPlanned: 'acme/web#240',
  closeFromToday: 'acme/api#440',
  assign: 'acme/planning#17',
  row: 'acme/planning#9',
  activeFirst: 'acme/web#262',
  activeSecond: 'acme/api#461',
  stagedDone: 'acme/web#270',
  ...JSON.parse(process.env.PLANNER_E2E_ITEMS ?? '{}'),
};

const NAME = 'planner-e2e';

type Pull = { repository: string; number: number; state: string };

type Item = {
  itemId: string; repository: string; number: number; title: string; url: string; type: string | null;
  reason: string; emptyFields: string[]; day: string; carriedOver: boolean;
  fields: Record<string, string>; assignees: string[]; parentUrl: string | null;
  subIssues: number; subIssuesDone: number; pullRequests: Pull[];
  body: string | null; comments: number; labels: string[]; createdAt: string; dayAt: string | null; plannedFor: string | null; active: boolean;
};

/** The newest walks' order: by when the issue was opened, newest first, then by reference. */
const byNewest = (a: Item, b: Item) =>
  Date.parse(b.createdAt) - Date.parse(a.createdAt) || a.repository.localeCompare(b.repository) || b.number - a.number;

type Planner = {
  state: string; problem: string | null; title: string | null;
  fields: { id: string; name: string; options: { id: string; name: string }[] }[];
  assignees: string[]; items: Item[];
  closedToday: { itemId: string; repository: string; number: number }[];
  repositories: string[]; issueTypes: string[]; triage: boolean;
};

/** What the stand-in's control says of an issue beyond the board's own fields. */
async function standInIssue(request: APIRequestContext, reference: string): Promise<{ title: string; type: string | null; author: string }> {
  const found = (await (await request.get(`${STANDIN}/github/control/project`)).json()).items
    .find((i: { repository: string; number: number }) => ref(i) === reference);
  expect(found, `${reference} is not on the stand-in's board`).toBeTruthy();
  return found;
}

/** The label the scripted triage answers: the first of the repository's own (coder/fake-scripts/default.triage.json). */
const FAKE_LABEL = 'bug';

/** What the other side says about one issue. */
type Truth = { state: string; closedAs: string | null; fields: Record<string, string>; labels: string[]; assignees: string[]; dates?: Record<string, string> };

const ref = (i: { repository: string; number: number }) => `${i.repository}#${i.number}`;

async function planner(request: APIRequestContext, refresh = false): Promise<Planner> {
  const res = await request.get(`/api/planner${refresh ? '?refresh=true' : ''}`);
  expect(res.ok()).toBeTruthy();
  return res.json();
}

async function item(request: APIRequestContext, role: string): Promise<Item> {
  const board = await planner(request);
  const found = board.items.find(i => ref(i) === ITEMS[role]);
  expect(found, `${ITEMS[role]} (${role}) is not among the board's open issues`).toBeTruthy();
  return found!;
}

/** The board's own account of an issue: the stand-in's control, or github.com through `gh`. */
async function truth(request: APIRequestContext, reference: string): Promise<Truth> {
  const [repository, number] = reference.split('#');

  if (!LIVE) {
    const res = await request.get(`${STANDIN}/github/control/project`);
    expect(res.ok()).toBeTruthy();
    const found = (await res.json()).items.find((i: { repository: string; number: number }) => ref(i) === reference);
    expect(found, `${reference} is not on the stand-in's board`).toBeTruthy();
    return { state: found.state, closedAs: found.closedAs, fields: found.fields, labels: found.labels, assignees: found.assignees, dates: found.dates };
  }

  const [owner, name] = repository.split('/');
  const out = execFileSync('gh', ['api', 'graphql', '-f', `owner=${owner}`, '-f', `name=${name}`, '-F', `number=${number}`, '-f', `query=
    query($owner: String!, $name: String!, $number: Int!) { repository(owner: $owner, name: $name) { issue(number: $number) {
      state stateReason
      labels(first: 30) { nodes { name } }
      assignees(first: 10) { nodes { login } }
      projectItems(first: 5) { nodes { fieldValues(first: 20) { nodes {
        ... on ProjectV2ItemFieldSingleSelectValue { name field { ... on ProjectV2SingleSelectField { name } } } } } } }
    } } }`], { encoding: 'utf8' });

  const issue = JSON.parse(out).data.repository.issue;
  const fields: Record<string, string> = {};

  for (const node of issue.projectItems.nodes.flatMap((p: { fieldValues: { nodes: { name?: string; field?: { name: string } }[] } }) => p.fieldValues.nodes)) {
    if (node.name && node.field?.name) fields[node.field.name] = node.name;
  }

  return {
    state: issue.state.toLowerCase(),
    closedAs: issue.stateReason,
    fields,
    labels: issue.labels.nodes.map((l: { name: string }) => l.name),
    assignees: issue.assignees.nodes.map((a: { login: string }) => a.login),
  };
}

/** The walk, opened on one item, with a name in place - which is also the proof that the circuit is live. */
async function openItem(page: Page, itemId: string) {
  await open(page, `/planner?item=${encodeURIComponent(itemId)}`);

  const card = page.getByTestId('planner-item');
  await expect(card).toHaveAttribute('data-item', itemId);

  // The remembered name arrives over the circuit, after the first interactive render. Until
  // then every button is disabled, so an enabled one means a click will be heard.
  await expect(card.getByTestId('planner-day').first()).toBeEnabled();

  return card;
}

/** What the page said about the last click. */
async function said(page: Page, text: string | RegExp, ok = true) {
  const message = page.getByTestId('planner-message');
  await expect(message).toContainText(text);
  await expect(message).toHaveAttribute('data-ok', ok ? 'true' : 'false');
}

test.describe.configure({ mode: 'serial' });

test.describe('planner', () => {
  test.beforeEach(async ({ page }) => {
    // The name every click is recorded under, where nobody is signed in. The same key the other
    // pages keep a typed name in.
    await page.addInitScript(name => window.localStorage.setItem('hephaisto.feedback.name', name), NAME);
  });

  test('the nav links to the page, which says whether a board is planned at all', async ({ page }) => {
    await open(page, '/');

    const link = page.getByTestId('nav-planner');
    await expect(link).toBeVisible();
    await expect(link).toHaveAttribute('href', /planner$/);

    await open(page, '/planner');
    await expect(page.locator('h1')).toContainText('planning');

    const board = await planner(page.request);
    const off = await page.getByTestId('planner-off').count();
    const on = await page.getByTestId('planner-views').count();

    expect(on + off, 'the page says either that a board is planned or that the planner is off').toBe(1);
    expect(off, `/api/planner says ${board.state}`).toBe(board.state === 'Off' ? 1 : 0);

    if (off === 1) {
      await expect(page.getByTestId('planner-off')).toContainText('github.planner.enabled');
    } else {
      // Planning opens on planning the day (v0.17.0); what happens today is the today page's, at /.
      await expect(page.getByTestId('planner-view-plan')).toHaveAttribute('aria-pressed', 'true');
      await expect(page.getByTestId('planner-view-backlog')).toHaveAttribute('aria-pressed', 'false');
      await expect(page.getByTestId('planner-view-today')).toHaveCount(0);
    }
  });

  test.describe('with a board', () => {
    // Against github.com nothing is tried twice: a second attempt would start from the issues
    // the first one closed, and fail for that and nothing else.
    test.describe.configure({ mode: 'serial', retries: LIVE ? 0 : undefined });

    test.beforeAll(async ({ request }) => {
      const board = await planner(request);

      test.skip(board.state === 'Off', 'PRECONDITION: github.planner.enabled is not set on this install');
      test.skip(!LIVE && !STANDIN, 'PRECONDITION: neither GITHUB_STANDIN_URL nor PLANNER_E2E_LIVE=1 is set, so nothing could say what a click did');

      if (!LIVE) {
        // The seeded board again: two of the specs below close what they touch.
        expect((await request.post(`${STANDIN}/github/control/project/reset`)).status()).toBe(204);
      }

      const fresh = await planner(request, true);
      expect(fresh.state, fresh.problem ?? '').toBe('Read');
    });

    test('the walk goes through the open issues in the order the API lists them', async ({ page }) => {
      const board = await planner(page.request, true);
      const walked = board.items.slice(0, 12);

      // The planner's own order is a walk to choose (rc7): newest first is the default.
      await open(page, '/planner?walk=all');
      await expect(page.getByTestId('planner-refresh')).toBeEnabled();
      await page.getByTestId('planner-refresh').click();

      const card = page.getByTestId('planner-item');
      await expect(card.getByTestId('planner-day').first()).toBeEnabled();

      for (let i = 0; i < walked.length; i++) {
        await expect(card).toHaveAttribute('data-reference', ref(walked[i]));
        await expect(page.getByTestId('planner-count')).toContainText(`${i + 1} of ${board.items.length}`);

        if (i + 1 < walked.length) {
          await expect(page.getByTestId('planner-then')).toContainText(ref(walked[i + 1]));
          await page.getByTestId('planner-next').click();
        }
      }

      await page.getByTestId('planner-previous').click();
      await expect(card).toHaveAttribute('data-reference', ref(walked[walked.length - 2]));
    });

    test('the newest walks go by when an issue was opened, the newest first, and can be linked', async ({ page }) => {
      const board = await planner(page.request, true);
      const newest = [...board.items].sort(byNewest);
      const unplanned = newest.filter(i => i.day === 'Undecided');
      expect(newest.length, 'a board to walk').toBeGreaterThan(2);

      // Planning the day walks newest first unless another walk is chosen (rc7).
      await open(page, '/planner?view=plan');
      const card = page.getByTestId('planner-item');
      await expect(card.getByTestId('planner-day').first()).toBeEnabled();
      await expect(page.getByTestId('planner-walk')).toHaveValue('newest');
      await expect(card).toHaveAttribute('data-reference', ref(newest[0]));

      // Over the circuit: the choice is heard once the newest issue is in front of the person.
      await settle(async () => {
        await page.getByTestId('planner-walk').selectOption('newest');
        await expect(card).toHaveAttribute('data-reference', ref(newest[0]), { timeout: 3_000 });
      });

      for (let i = 0; i < Math.min(5, newest.length); i++) {
        await expect(card).toHaveAttribute('data-reference', ref(newest[i]));
        await expect(page.getByTestId('planner-count')).toContainText(`${i + 1} of ${newest.length}`);

        if (i + 1 < Math.min(5, newest.length)) {
          await page.getByTestId('planner-next').click();
        }
      }

      // Only what has no day yet, again from the newest - wherever the walk before it stood.
      await page.getByTestId('planner-walk').selectOption('newest-unplanned');

      if (unplanned.length > 0) {
        await expect(card).toHaveAttribute('data-reference', ref(unplanned[0]));
        await expect(page.getByTestId('planner-count')).toContainText(`1 of ${unplanned.length}`);
        await expect(card).toHaveAttribute('data-day', 'Undecided');
      }

      // And the walk is in the address it can be opened with.
      await open(page, '/planner?walk=newest');
      await expect(page.getByTestId('planner-walk')).toHaveValue('newest');
      await expect(page.getByTestId('planner-item')).toHaveAttribute('data-reference', ref(newest[0]));
    });

    test('each item says why it is there, and its title is text', async ({ page }) => {
      const board = await planner(page.request);
      const reasons = new Set<string>();

      for (const i of board.items.slice(0, 12)) {
        // One of each reason is enough; the walk above has been through all of them.
        if (reasons.has(i.reason)) continue;
        reasons.add(i.reason);

        const card = await openItem(page, i.itemId);

        await expect(card).toHaveAttribute('data-reason', i.reason);
        await expect(card.getByTestId('planner-item-why')).toHaveCount(i.reason === 'None' ? 0 : 1);

        // Somebody else's text: exactly the stored string, and no element inside it.
        const title = card.getByTestId('planner-item-title');
        expect(await title.evaluate(e => e.textContent)).toBe(i.title);
        expect(await title.locator('*').count()).toBe(0);

        for (const field of board.fields) {
          const shown = card.locator(`[data-testid="planner-item-field"][data-field="${field.name}"]`);
          await expect(shown).toContainText(i.fields[field.name] ?? 'empty');
        }

        await expect(card.getByTestId('planner-item-pull')).toHaveCount(i.pullRequests.length);

        // A reason that suggests closing emphasises it, and says so.
        await expect(card.getByTestId('planner-suggested')).toHaveCount(['MergedStillOpen', 'SubIssuesDone'].includes(i.reason) ? 1 : 0);
      }

      if (!LIVE) {
        expect([...reasons].sort(), 'the seeded board holds one of each').toEqual(['FieldEmpty', 'MergedStillOpen', 'None', 'PullRequestQuiet', 'SubIssuesDone']);
      }
    });

    test('the issue\'s own text is rendered as markdown without any markup of its own, and can be put away for the whole walk', async ({ page }) => {
      const board = await planner(page.request);
      const written = board.items.slice(0, 30).find(i => i.body);
      const blank = board.items.slice(0, 30).find(i => !i.body);

      test.skip(!written, 'PRECONDITION: none of the first thirty open issues has a description');

      let card = await openItem(page, written!.itemId);

      // Markdown, rendered: but no HTML of the author's, no image fetched, and a link only to
      // http(s), opening in a new tab without an opener.
      const description = card.getByTestId('planner-item-description');
      await expect(description).toBeVisible();
      expect(await description.locator('script, img, iframe, object, embed, style, b').count()).toBe(0);
      for (const link of await description.locator('a').all()) {
        expect(await link.getAttribute('href')).toMatch(/^(https?:|mailto:)/);
        expect(await link.getAttribute('rel')).toBe('noopener noreferrer nofollow');
        expect(await link.getAttribute('target')).toBe('_blank');
      }

      if (ref(written!) === 'acme/api#431') {
        // The seeded description: each kind of thing once.
        await expect(description.locator('h2')).toHaveText('What happens');
        await expect(description.locator('ol > li')).toHaveCount(2);
        await expect(description).toContainText('<b>Reload</b>');
        await expect(description.locator('a[href="https://example.invalid/runbook"]')).toHaveText('the runbook');
        await expect(description.locator('a[href="https://example.invalid/dashboard.png"]')).toHaveText('the dashboard');
        await expect(description).toContainText('a trap');
        expect(await description.locator('a', { hasText: 'a trap' }).count()).toBe(0);
      }

      await expect(card.getByTestId('planner-item-comments')).toHaveText(
        written!.comments === 0 ? 'no comments' : written!.comments === 1 ? '1 comment' : `${written!.comments} comments`);

      // Its labels, without the two that are the day: those are a field of their own.
      const labels = written!.labels.filter(l => !['today', 'not today'].includes(l.toLowerCase()));
      expect(await card.getByTestId('planner-item-label').allTextContents()).toEqual(labels);

      // Put away, it stays away: on the next issue, and after the page was loaded again.
      await card.getByTestId('planner-description-toggle').click();
      await expect(card.getByTestId('planner-item-description')).toHaveCount(0);
      await expect(card.getByTestId('planner-description-toggle')).toHaveText('show description');

      card = await openItem(page, written!.itemId);
      await expect(card.getByTestId('planner-description-toggle')).toHaveText('show description');
      await expect(card.getByTestId('planner-item-description')).toHaveCount(0);

      await card.getByTestId('planner-description-toggle').click();
      await expect(card.getByTestId('planner-item-description')).toHaveCount(1);

      if (blank) {
        card = await openItem(page, blank.itemId);
        await expect(card.getByTestId('planner-item-description-none')).toContainText('Nobody wrote a description');
        await expect(card.getByTestId('planner-item-description')).toHaveCount(0);
      }
    });

    test('every option of every field can be set, and the board says so', async ({ page }) => {
      test.setTimeout(300_000);

      const board = await planner(page.request);
      const target = await item(page.request, 'fields');
      const card = await openItem(page, target.itemId);
      const pressed: string[] = [];
      const last: Record<string, string> = {};
      let closedBy: string | null = null;

      // Status last, and of every field its last option last: a board may close an issue whose
      // status reaches its last column (GitHub's own "auto-close issue" workflow does), and then
      // nothing more can be pressed on it. In this order that is the final click.
      const fields = [...board.fields.filter(f => f.name !== 'Status'), ...board.fields.filter(f => f.name === 'Status')];

      for (const field of fields) {
        const original = target.fields[field.name];
        const end = field.options[field.options.length - 1].name;
        const order = [
          ...field.options.filter(o => o.name !== original && o.name !== end),
          ...field.options.filter(o => o.name === original && o.name !== end),
          ...field.options.filter(o => o.name === end),
        ];

        for (const option of order) {
          const button = card.locator(`[data-testid="planner-option"][data-field="${field.name}"][data-option="${option.name}"]`);

          if ((await button.getAttribute('data-current')) !== 'true') {
            await button.click();
            await said(page, `${field.name} set to ${option.name}`);
            pressed.push(`${field.name}=${option.name}`);
          }

          last[field.name] = option.name;

          await expect(button).toHaveAttribute('data-current', 'true');
          await expect(card.locator(`[data-testid="planner-item-field"][data-field="${field.name}"]`)).toHaveText(option.name);
          await expect(card.locator(`[data-testid="planner-option"][data-field="${field.name}"][data-current="true"]`)).toHaveCount(1);

          await expect.poll(async () => (await truth(page.request, ref(target))).fields[field.name], { timeout: 30_000 }).toBe(option.name);
        }
      }

      const options = board.fields.reduce((n, f) => n + f.options.length, 0);
      expect(pressed.length, `pressed ${pressed.join(', ')}`).toBeGreaterThanOrEqual(options - board.fields.length);

      // And the API agrees with the page - or the board closed the issue when its status reached
      // the last column, and then it is among what was closed today.
      await expect.poll(async () => {
        const now = await truth(page.request, ref(target));
        const fresh = await planner(page.request, true);
        const open = fresh.items.find(i => ref(i) === ref(target));

        if (now.state === 'closed') {
          closedBy = `Status = ${last.Status}`;
          return fresh.closedToday.some(c => ref(c) === ref(target)) && !open;
        }

        return !!open && fields.every(f => open.fields[f.name] === last[f.name]);
      }, { timeout: 60_000, intervals: [3_000] }).toBe(true);

      test.info().annotations.push({ type: 'board', description: closedBy ? `the board closed the issue at ${closedBy}` : 'the board leaves an issue open whatever its status' });
    });

    test('today, not today, and taking the decision back are labels on the issue', async ({ page }) => {
      const target = await item(page.request, 'day');
      const count = (await planner(page.request)).items.length;
      let card = await openItem(page, target.itemId);

      await expect(card).toHaveAttribute('data-day', 'Undecided');
      await expect(card.getByTestId('planner-item-day')).toContainText('not decided yet');

      // Today goes on to the next item - when there is one.
      await card.locator('[data-testid="planner-day"][data-day="today"]').click();
      await said(page, `${ref(target)}: today`);
      await expect.poll(async () => (await truth(page.request, ref(target))).labels, { timeout: 30_000 }).toContain('today');

      if (count > 1) {
        await expect(page.getByTestId('planner-item')).not.toHaveAttribute('data-item', target.itemId);
      }

      await expect(page.locator(`[data-testid="planner-rail-row"][data-list="today"][data-item="${target.itemId}"]`)).toHaveCount(1);
      // The day's list below the walk has it too (v0.17.0; the nav's badge is the today page's now).
      await expect(page.locator(`[data-testid="planner-today-row"][data-item="${target.itemId}"]`)).toHaveCount(1);

      card = await openItem(page, target.itemId);
      await expect(card).toHaveAttribute('data-day', 'Today');
      await expect(card.locator('[data-testid="planner-day"][data-day="today"]')).toHaveAttribute('data-current', 'true');

      // Not today takes "today" off and puts the other label on.
      await card.locator('[data-testid="planner-day"][data-day="not today"]').click();
      await said(page, `${ref(target)}: not today`);
      await expect.poll(async () => (await truth(page.request, ref(target))).labels.filter(l => l === 'today' || l === 'not today'), { timeout: 30_000 }).toEqual(['not today']);

      card = await openItem(page, target.itemId);
      await expect(card).toHaveAttribute('data-day', 'NotToday');
      await expect(page.locator(`[data-testid="planner-rail-row"][data-list="away"][data-item="${target.itemId}"]`)).toHaveCount(1);

      // The marked one, clicked again, takes the decision back.
      await card.locator('[data-testid="planner-day"][data-day="not today"]').click();
      await said(page, `${ref(target)}: not decided`);
      await expect(card).toHaveAttribute('data-day', 'Undecided');
      await expect.poll(async () => (await truth(page.request, ref(target))).labels.filter(l => l === 'today' || l === 'not today'), { timeout: 30_000 }).toEqual([]);

      expect((await item(page.request, 'day')).day).toBe('Undecided');
    });

    test('an item planned on an earlier day says so, and a click keeps it for today', async ({ page }) => {
      test.skip(LIVE, 'PRECONDITION: a label of an earlier day cannot be made on github.com; the stand-in seeds one');

      const target = await item(page.request, 'carried');
      expect(target.carriedOver).toBe(true);

      let card = await openItem(page, target.itemId);
      await expect(card.getByTestId('planner-item-day')).toContainText('from an earlier day');

      await card.locator('[data-testid="planner-day"][data-day="today"]').click();
      await said(page, `${ref(target)}: today`);

      const after = await item(page.request, 'carried');
      expect(after.day).toBe('Today');
      expect(after.carriedOver, 'the label was taken off and put on again, so it is dated today').toBe(false);
      expect((await truth(page.request, ref(target))).labels).toContain('today');

      card = await openItem(page, target.itemId);
      await expect(card.getByTestId('planner-item-day')).not.toContainText('from an earlier day');
    });

    test('an issue is assigned to every account the planner offers, and taken off again', async ({ page }) => {
      const board = await planner(page.request);
      const target = await item(page.request, 'assign');
      const card = await openItem(page, target.itemId);

      expect(board.assignees.length, 'the agent\'s own account, at least').toBeGreaterThan(0);

      for (const login of board.assignees) {
        const button = card.locator(`[data-testid="planner-assignee"][data-login="${login}"]`);
        await expect(button).toHaveAttribute('data-current', 'false');
        await button.click();

        if (!LIVE && login === 'stranger') {
          // GitHub answers 201 for an account it will not assign and leaves it out.
          await said(page, /not done.*may not be assigned/, false);
          await expect(button).toHaveAttribute('data-current', 'false');
          expect((await truth(page.request, ref(target))).assignees).not.toContain(login);
          continue;
        }

        await said(page, `assigned to ${login}`);
        await expect(button).toHaveAttribute('data-current', 'true');
        await expect(card.getByTestId('planner-item-assignees')).toContainText(login);
        await expect.poll(async () => (await truth(page.request, ref(target))).assignees.map(a => a.toLowerCase()), { timeout: 30_000 }).toContain(login.toLowerCase());

        await button.click();
        await said(page, `${login} taken off`);
        await expect(button).toHaveAttribute('data-current', 'false');
        await expect.poll(async () => (await truth(page.request, ref(target))).assignees.map(a => a.toLowerCase()), { timeout: 30_000 }).not.toContain(login.toLowerCase());
      }
    });

    test('the board view groups under the top-level issue, filters, and plans a row for today', async ({ page }) => {
      const board = await planner(page.request, true);
      const target = await item(page.request, 'row');

      await open(page, '/planner?view=all');
      await expect(page.getByTestId('planner-count')).toHaveText(`${board.items.length} open`);

      // Every open issue is a row or the head of a group, once.
      const heads = (await page.getByTestId('planner-group').evaluateAll(els => els.map(e => (e as HTMLElement).dataset.epic!))).filter(e => e !== 'none');

      // A group shows its first rows and a button for the rest. Pressed only once the circuit
      // is live - the row switches are enabled when the remembered name has arrived over it -
      // and until none is left, because a click into a page that is not interactive yet is lost.
      await expect(page.getByTestId('planner-row-day').first()).toBeEnabled();

      for (let left = await page.getByTestId('planner-group-more').count(); left > 0; left--) {
        await page.getByTestId('planner-group-more').first().click();
        await expect(page.getByTestId('planner-group-more')).toHaveCount(left - 1);
      }

      const rows = await page.getByTestId('planner-row').evaluateAll(els => els.map(e => (e as HTMLElement).dataset.reference!));

      expect([...heads, ...rows].sort()).toEqual(board.items.map(ref).sort());

      // A sub-issue sits under its parent, one step in.
      for (const i of board.items.filter(i => i.parentUrl && board.items.some(p => p.url === i.parentUrl))) {
        const parentIsHead = heads.some(h => board.items.find(p => ref(p) === h)?.url === i.parentUrl);
        await expect(page.locator(`[data-testid="planner-row"][data-reference="${ref(i)}"]`)).toHaveAttribute('data-depth', parentIsHead ? '0' : /[1-9]/);
      }

      // Today from a row, and back.
      const row = page.locator(`[data-testid="planner-row"][data-item="${target.itemId}"]`);
      const today = row.locator('[data-testid="planner-row-day"][data-day="today"]');
      await expect(today).toBeEnabled();
      await today.click();
      await said(page, `${ref(target)}: today`);
      await expect(row).toHaveAttribute('data-day', 'Today');
      await expect.poll(async () => (await truth(page.request, ref(target))).labels, { timeout: 30_000 }).toContain('today');

      const away = row.locator('[data-testid="planner-row-day"][data-day="not today"]');
      await away.click();
      await said(page, `${ref(target)}: not today`);
      await expect(row).toHaveAttribute('data-day', 'NotToday');

      await away.click();
      await said(page, `${ref(target)}: not decided`);
      await expect(row).toHaveAttribute('data-day', 'Undecided');
      await expect.poll(async () => (await truth(page.request, ref(target))).labels.filter(l => l === 'today' || l === 'not today'), { timeout: 30_000 }).toEqual([]);

      // A filter per field of the board.
      const priority = board.fields.find(f => f.name === 'Priority');

      if (priority) {
        const first = priority.options[0].name;
        await page.locator('[data-testid="planner-filter"][data-field="Priority"]').selectOption(first);

        const expected = board.items.filter(i => i.fields.Priority === first).map(ref);
        await expect(page.getByTestId('planner-row')).toHaveCount(expected.filter(r => !heads.includes(r)).length);
      }
    });

    test('the day\'s plan: planned, put away, brought back, and closed from the list', async ({ page }) => {
      const target = await item(page.request, 'closeFromToday');

      // Planned from the walk.
      const card = await openItem(page, target.itemId);
      await card.locator('[data-testid="planner-day"][data-day="today"]').click();
      await said(page, `${ref(target)}: today`);

      // The day's lists are below the walk (v0.17.0).
      await open(page, '/planner');

      const board = await planner(page.request);
      const row = page.locator(`[data-testid="planner-today-row"][data-item="${target.itemId}"]`);
      await expect(row).toHaveCount(1);
      // Planned today is the list; what was planned on an earlier day is the left-overs above it.
      const plannedToday = board.items.filter(i => i.day === 'Today' && !i.carriedOver);
      // What is worked on right now is above everything, and in neither list.
      await expect(page.getByTestId('planner-today-row')).toHaveCount(plannedToday.filter(i => !i.active).length);
      await expect(page.getByTestId('planner-today-count')).toHaveText(String(plannedToday.filter(i => !i.active).length));
      await expect(page.getByTestId('planner-leftover-row')).toHaveCount(board.items.filter(i => i.day === 'Today' && i.carriedOver && !i.active).length);

      // A row reads by its title, which leads to the issue's details.
      const title = row.getByTestId('planner-row-title');
      await expect(title).toHaveText(target.title);
      await expect(title).toHaveAttribute('href', `issue/${ref(target).replace('#', '/')}`);
      await expect(page.getByTestId('planner-away-row')).toHaveCount(board.items.filter(i => i.day === 'NotToday').length);

      // Put away from the list, and brought back.
      await row.getByTestId('planner-today-away').click();
      await said(page, `${ref(target)}: not today`);
      await expect(row).toHaveCount(0);

      const put = page.locator(`[data-testid="planner-away-row"][data-item="${target.itemId}"]`);
      await expect(put).toHaveCount(1);
      await put.getByTestId('planner-away-back').click();
      await said(page, `${ref(target)}: today`);
      await expect(row).toHaveCount(1);
      await expect.poll(async () => (await truth(page.request, ref(target))).labels.filter(l => l === 'today' || l === 'not today'), { timeout: 30_000 }).toEqual(['today']);

      // Closed from the list: it leaves the plan and counts as done today.
      await row.getByTestId('planner-today-close').click();
      await said(page, `${ref(target)}: closed as done`);
      await expect(row).toHaveCount(0);

      await expect.poll(async () => (await truth(page.request, ref(target))).state, { timeout: 30_000 }).toBe('closed');
      expect((await planner(page.request)).closedToday.map(ref)).toContain(ref(target));

      // The today page counts it as done recently.
      await open(page, '/');
      await expect(page.locator(`[data-testid="today-row"][data-section="done"][data-reference="${ref(target)}"]`)).toHaveCount(1);
    });

    test('one issue is worked on at a time: started from today\'s list, shown at the top, switched, and stopped', async ({ page }) => {
      test.skip(LIVE, 'PRECONDITION: the stand-in seeds the two issues planned for today');

      const first = await item(page.request, 'activeFirst');
      const second = await item(page.request, 'activeSecond');
      const hasActive = async (i: Item) => (await truth(page.request, ref(i))).labels.includes('active');

      await open(page, '/planner');
      const active = page.getByTestId('planner-active');
      await expect(active.getByTestId('planner-active-none')).toBeVisible();

      // At the top: above the day's lists.
      const top = async (testId: string) => (await page.getByTestId(testId).first().boundingBox())!.y;
      expect(await top('planner-active')).toBeLessThan(await top('planner-today'));

      const row = (i: Item) => page.locator(`[data-testid="planner-today-row"][data-item="${i.itemId}"]`);
      await expect(row(first).getByTestId('planner-today-start')).toBeEnabled();
      await row(first).getByTestId('planner-today-start').click();
      await said(page, `${ref(first)}: worked on now`);
      await expect(active).toHaveAttribute('data-item', first.itemId);
      await expect(active.getByTestId('planner-active-item')).toHaveText(first.title);
      await expect(row(first)).toHaveCount(0);
      await expect.poll(() => hasActive(first), { timeout: 30_000 }).toBe(true);

      // Starting another stops the first: one at a time, on GitHub too.
      await row(second).getByTestId('planner-today-start').click();
      await said(page, `${ref(second)}: worked on now`);
      await expect(active).toHaveAttribute('data-item', second.itemId);
      await expect(row(first)).toHaveCount(1);
      await expect.poll(() => hasActive(first), { timeout: 30_000 }).toBe(false);
      expect(await hasActive(second)).toBe(true);
      expect((await planner(page.request)).items.filter(i => i.active).map(ref)).toEqual([ref(second)]);

      // The today page says it at its top too.
      await open(page, '/');
      await expect(page.getByTestId('planner-active')).toHaveAttribute('data-item', second.itemId);
      await open(page, '/planner');

      // Stopped: back in the day's list, still planned for today.
      await active.getByTestId('planner-active-stop').click();
      await said(page, `${ref(second)}: no longer worked on`);
      await expect(active.getByTestId('planner-active-none')).toBeVisible();
      await expect(row(second)).toHaveCount(1);
      await expect.poll(() => hasActive(second), { timeout: 30_000 }).toBe(false);

      // Put away while worked on: it is no longer worked on either.
      await row(first).getByTestId('planner-today-start').click();
      await said(page, `${ref(first)}: worked on now`);
      await active.getByTestId('planner-active-away').click();
      await said(page, `${ref(first)}: not today`);
      await expect(active.getByTestId('planner-active-none')).toBeVisible();
      await expect.poll(async () => (await truth(page.request, ref(first))).labels.filter(l => ['today', 'not today', 'active'].includes(l)), { timeout: 30_000 }).toEqual(['not today']);

      // Only what is planned for today can be started: the API says so and GitHub hears nothing.
      const refused = await page.request.post(`/api/planner/items/${encodeURIComponent(first.itemId)}/active`, { data: { active: true, decidedBy: NAME } });
      expect(refused.status()).toBe(404);
      expect(await hasActive(first)).toBe(false);
    });

    test('a long description is three quarters of a screen high, can be dragged, and is shown at its full length', async ({ page }) => {
      test.skip(LIVE, 'PRECONDITION: the stand-in seeds the long description');

      const target = await item(page.request, 'activeSecond');
      // The side panel's old address (v0.17.0) leads to the issue's page (rc3).
      await open(page, `/?detail=${encodeURIComponent(target.itemId)}`);
      await expect(page).toHaveURL(new RegExp(`/issue/${ref(target).replace('#', '/')}$`));

      const description = page.getByTestId('planner-detail').getByTestId('planner-item-description');
      await expect(description).toContainText('Step 80');
      const box = () => description.evaluate(e => ({ client: e.clientHeight, scroll: e.scrollHeight, resize: getComputedStyle(e).resize, viewport: window.innerHeight }));

      const capped = await box();
      expect(capped.resize).toBe('vertical');
      expect(capped.client).toBeGreaterThan(capped.viewport * 0.6);
      expect(capped.scroll).toBeGreaterThan(capped.client);

      // A button that can be disabled is enabled once the circuit is live, and a click is heard.
      await expect(page.getByTestId('planner-detail').getByTestId('planner-day').first()).toBeEnabled();
      const full = page.getByTestId('planner-detail').getByTestId('planner-description-full');
      await full.click();
      await expect(description).toHaveClass(/is-full/);
      await expect.poll(async () => { const b = await box(); return b.scroll - b.client; }).toBeLessThanOrEqual(2);

      await full.click();
      await expect(description).not.toHaveClass(/is-full/);
    });

    test('what was planned on an earlier day and not finished is left over, and each is decided again', async ({ page }) => {
      test.skip(LIVE, 'PRECONDITION: a label of an earlier day cannot be made on github.com; the stand-in seeds two');

      const board = await planner(page.request, true);
      const leftovers = board.items.filter(i => i.day === 'Today' && i.carriedOver);
      const yesterday = await item(page.request, 'leftoverYesterday');
      const older = await item(page.request, 'leftoverOlder');
      expect([yesterday.carriedOver, older.carriedOver]).toEqual([true, true]);

      await open(page, '/planner');
      const section = page.getByTestId('planner-leftover');
      await expect(section.getByTestId('planner-leftover-row')).toHaveCount(leftovers.length);

      // The oldest first, each saying when it was planned, by its title.
      const first = section.getByTestId('planner-leftover-row').first();
      await expect(first).toHaveAttribute('data-reference', ref(older));
      const row = (i: Item) => section.locator(`[data-testid="planner-leftover-row"][data-item="${i.itemId}"]`);
      await expect(row(yesterday).getByTestId('planner-leftover-since')).toHaveText('planned yesterday');
      await expect(row(older).getByTestId('planner-leftover-since')).toContainText('planned on ');
      await expect(row(yesterday).getByTestId('planner-row-title')).toHaveText(yesterday.title);

      // Kept for today: it joins the day's list, its label dated today.
      await expect(row(yesterday).getByTestId('planner-leftover-today')).toBeEnabled();
      await row(yesterday).getByTestId('planner-leftover-today').click();
      await said(page, `${ref(yesterday)}: today`);
      await expect(row(yesterday)).toHaveCount(0);
      await expect(page.locator(`[data-testid="planner-today-row"][data-item="${yesterday.itemId}"]`)).toHaveCount(1);
      expect((await item(page.request, 'leftoverYesterday')).carriedOver).toBe(false);

      // Back into the backlog: neither label is left on the issue, and its status says so.
      await row(older).getByTestId('planner-leftover-backlog').click();
      await said(page, `${ref(older)}: back in the backlog`);
      await expect(row(older)).toHaveCount(0);
      await expect.poll(async () => (await truth(page.request, ref(older))).labels.filter(l => l === 'today' || l === 'not today'), { timeout: 30_000 }).toEqual([]);
      expect((await truth(page.request, ref(older))).fields.Status).toBe('Backlog');
      expect((await item(page.request, 'leftoverOlder')).day).toBe('Undecided');

      // Nothing left over, nothing shown.
      if (leftovers.length === 2) {
        await expect(page.getByTestId('planner-leftover')).toHaveCount(0);
      }
    });

    /** The day as GitHub's date field holds it: yyyy-mm-dd, a UTC day. */
    const isoDay = (d: Date) => d.toISOString().slice(0, 10);
    const daysFromNow = (n: number) => { const d = new Date(); d.setUTCDate(d.getUTCDate() + n); return isoDay(d); };
    const nextMonday = () => { const d = new Date(); const add = ((1 - d.getUTCDay() + 7) % 7) || 7; d.setUTCDate(d.getUTCDate() + add); return isoDay(d); };

    test('an issue is planned for tomorrow, next week or the backlog by the board\'s day field, and comes back for today on its day', async ({ page }) => {
      test.skip(LIVE, 'PRECONDITION: the live tier\'s board has no day field of its own; the stand-in has one');

      // The board's own plans: a day field of today counts as today, a later one as later.
      const board = await planner(page.request, true);
      const today = board.items.find(i => ref(i) === ITEMS.plannedToday)!;
      const later = board.items.find(i => ref(i) === ITEMS.plannedLater)!;
      expect([today.day, today.carriedOver, today.plannedFor]).toEqual(['Today', false, daysFromNow(0)]);
      expect([later.day, later.plannedFor]).toEqual(['Later', daysFromNow(3)]);

      const target = await item(page.request, 'later');
      let card = await openItem(page, target.itemId);

      await card.locator('[data-testid="planner-schedule"][data-when="tomorrow"]').click();
      await said(page, new RegExp(`${ref(target)}: planned for `));
      await expect.poll(async () => (await truth(page.request, ref(target))).dates?.['Planned for'], { timeout: 30_000 }).toBe(daysFromNow(1));
      expect((await truth(page.request, ref(target))).labels.filter(l => l === 'today' || l === 'not today')).toEqual([]);
      expect(await item(page.request, 'later')).toMatchObject({ day: 'Later', plannedFor: daysFromNow(1) });

      // The today view lists it under the later days, and "today" brings it forward: label on, date off.
      await open(page, '/planner');
      const laterRow = page.locator(`[data-testid="planner-later-row"][data-item="${target.itemId}"]`);
      await expect(laterRow.getByTestId('planner-later-on')).not.toHaveText('--');
      await expect(page.locator(`[data-testid="planner-today-row"][data-item="${today.itemId}"]`)).toHaveCount(1);
      await expect(laterRow.getByTestId('planner-later-today')).toBeEnabled();
      await laterRow.getByTestId('planner-later-today').click();
      await said(page, `${ref(target)}: today`);
      await expect(laterRow).toHaveCount(0);
      await expect.poll(async () => (await truth(page.request, ref(target))).dates?.['Planned for'] ?? null, { timeout: 30_000 }).toBeNull();
      expect((await truth(page.request, ref(target))).labels).toContain('today');

      // Next week is the next Monday; the backlog empties the day and sets the status.
      card = await openItem(page, target.itemId);
      await card.locator('[data-testid="planner-schedule"][data-when="next week"]').click();
      await said(page, new RegExp(`${ref(target)}: planned for `));
      await expect.poll(async () => (await truth(page.request, ref(target))).dates?.['Planned for'], { timeout: 30_000 }).toBe(nextMonday());

      card = await openItem(page, target.itemId);
      await expect(card.getByTestId('planner-item-planned')).toBeVisible();
      await card.locator('[data-testid="planner-schedule"][data-when="backlog"]').click();
      await said(page, `${ref(target)}: back in the backlog`);
      await expect.poll(async () => await truth(page.request, ref(target)), { timeout: 30_000 }).toMatchObject({ fields: { Status: 'Backlog' }, dates: {} });
    });

    test('a new issue is given its day when it is opened', async ({ page }) => {
      test.skip(LIVE, 'PRECONDITION: the stand-in tier only');

      const board = await planner(page.request);
      await open(page, '/planner?view=new');

      let previous = '';

      for (const [day, check] of [['today', 'today'], ['tomorrow', 'tomorrow']] as const) {
        const title = `Planned at birth: ${day} ${Date.now()}`;

        await settle(async () => {
          await page.getByTestId('planner-new-title').fill(title);
          await expect(page.getByTestId('planner-new-submit')).toBeEnabled({ timeout: 3_000 });
        });
        await page.locator(`[data-testid="planner-new-day-option"][data-day="${day}"]`).click();
        await expect(page.locator(`[data-testid="planner-new-day-option"][data-day="${day}"]`)).toHaveAttribute('data-current', 'true');

        if (board.triage) {
          await page.getByTestId('planner-new-triage').uncheck();
        }

        await page.getByTestId('planner-new-submit').click();
        const opened = page.getByTestId('planner-new-opened');
        // The banner of the issue before stays until this one is open: wait for the new one.
        await expect(opened).toBeVisible();
        await expect(opened).not.toHaveAttribute('data-reference', previous);
        const reference = (await opened.getAttribute('data-reference'))!;
        previous = reference;
        await said(page, `${reference} opened`);

        const truthOf = await truth(page.request, reference);
        if (check === 'today') {
          expect(truthOf.labels).toContain('today');
          expect((await planner(page.request)).items.find(i => ref(i) === reference)!.day).toBe('Today');
        } else {
          expect(truthOf.dates?.['Planned for']).toBe(daysFromNow(1));
          expect((await planner(page.request)).items.find(i => ref(i) === reference)!.day).toBe('Later');
        }
      }
    });

    test('search finds open and closed issues, a closed one opens in detail, and a comment is posted on it', async ({ page }) => {
      test.skip(LIVE, 'PRECONDITION: the stand-in tier only');

      const closed = 'acme/planning#10';
      await open(page, '/planner?view=search');
      const input = page.getByTestId('planner-search-input');

      // Open issues by default; every word must be in it.
      await settle(async () => {
        await input.fill('dashboards scraping');
        await expect(page.getByTestId('planner-search-row')).toHaveCount(0, { timeout: 3_000 });
      });
      await page.locator('[data-testid="planner-search-state-option"][data-state="closed"]').click();
      const hit = page.locator(`[data-testid="planner-search-row"][data-reference="${closed}"]`);
      await expect(hit).toHaveCount(1);
      await expect(hit).toHaveAttribute('data-open', 'false');

      // By number, among all.
      await page.locator('[data-testid="planner-search-state-option"][data-state="all"]').click();
      await input.fill('#88');
      await expect(page.getByTestId('planner-search-row')).toHaveCount(1);
      await expect(page.getByTestId('planner-search-row').first()).toHaveAttribute('data-reference', 'acme/billing#88');

      // The API answers the same.
      const api = await (await page.request.get('/api/planner/search?q=dashboards%20scraping&state=closed')).json();
      expect(api.map((h: { repository: string; number: number }) => ref(h))).toContain(closed);

      // The closed issue in detail: its card offers nothing, and a comment can still be written.
      await input.fill('dashboards scraping');
      await page.locator('[data-testid="planner-search-state-option"][data-state="closed"]').click();
      await hit.getByTestId('planner-row-title').click();
      const detail = page.getByTestId('planner-detail');
      await expect(detail.getByTestId('planner-item')).toHaveAttribute('data-open', 'false');
      await expect(detail.getByTestId('planner-item-closed')).toBeVisible();

      const comments = detail.getByTestId('planner-comments');
      const text = `A closing remark ${Date.now()}`;
      await settle(async () => {
        await comments.getByTestId('planner-comment-draft').fill(text);
        await expect(comments.getByTestId('planner-comment-post')).toBeEnabled({ timeout: 3_000 });
      });
      await comments.getByTestId('planner-comment-post').click();
      await expect(comments.getByTestId('planner-comment-message')).toContainText('the comment is on the issue');
      await expect(comments.getByTestId('planner-comment-body').first()).toContainText(text);
      await expect(comments.getByTestId('planner-comment-draft')).toHaveValue('');

      const posted = (await (await page.request.get(`${STANDIN}/github/control/comments`)).json())
        .filter((c: { repository: string; number: number }) => ref(c) === closed);
      expect(posted.at(-1).body).toContain(text);
      expect(posted.at(-1).body).toContain(`Written by ${NAME} in Hephaisto's planner.`);
    });

    test('a work item\'s plan is replanned with an answer written in the planner, then rejected, from the comment box', async ({ page }) => {
      test.skip(LIVE, 'PRECONDITION: the stand-in tier, with the coder on');
      test.setTimeout(600_000);

      const board = await planner(page.request);
      test.skip(!board.triage, 'PRECONDITION: the coder is off on this install, so no issue is planned');

      // An issue in the repository work is taken from, handed to Hephaisto the way a person
      // does it on GitHub.
      const repo = 'Flou21/hephaisto-fixture-dotnet';
      const opened = await page.request.post('/api/planner/issues', {
        data: { repository: repo, title: `[planner-e2e] replan ${Date.now()}`, body: 'Endpoints.Primary throws when the section is missing.', triage: false, decidedBy: NAME },
      });
      expect(opened.ok(), await opened.text()).toBeTruthy();
      const item = (await opened.json()).item as Item;
      expect((await page.request.post(`${STANDIN}/github/control/repos/${repo}/issues/${item.number}/assign`, { data: { login: 'flou21' } })).ok()).toBeTruthy();

      await open(page, `/?detail=${encodeURIComponent(item.itemId)}`);
      const work = page.getByTestId('planner-detail').getByTestId('planner-work');

      // The plan arrives; the buttons are the issue's commands.
      await expect(async () => {
        await page.reload();
        await expect(work).toHaveAttribute('data-state', 'PlanReady', { timeout: 3_000 });
      }).toPass({ timeout: 240_000 });
      const first = await work.getAttribute('data-attempt');
      const comments = page.getByTestId('planner-detail').getByTestId('planner-comments');
      await expect(comments.getByTestId('planner-work-approve')).toBeEnabled();
      await expect(comments.getByTestId('planner-work-reject')).toBeEnabled();

      // Replan, with an answer written here: it is posted, and the new plan was given it.
      await settle(async () => {
        await comments.getByTestId('planner-comment-draft').fill('Treat a missing section as empty.');
        await expect(comments.getByTestId('planner-work-replan')).toBeEnabled({ timeout: 3_000 });
      });
      await comments.getByTestId('planner-work-replan').click();
      await expect(comments.getByTestId('planner-comment-message')).toContainText('replan:');
      await expect(comments.getByTestId('planner-comment-message')).toHaveClass(/hp-yes/);

      await expect(async () => {
        await page.reload();
        await expect(work).not.toHaveAttribute('data-attempt', first!, { timeout: 3_000 });
        await expect(work).toHaveAttribute('data-state', 'PlanReady', { timeout: 3_000 });
      }).toPass({ timeout: 240_000 });

      // The plan's comment follows its state by a moment.
      const onIssue = async () => (await (await page.request.get(`${STANDIN}/github/control/comments`)).json())
        .filter((c: { repository: string; number: number }) => c.repository === repo && c.number === item.number)
        .map((c: { body: string }) => c.body) as string[];
      expect((await onIssue()).some(b => b.includes('Treat a missing section as empty.') && b.includes(`Written by ${NAME}`)), 'the answer is on the issue').toBeTruthy();
      await expect.poll(async () => (await onIssue()).some(b => b.includes('Replanned with 1 comment(s)')),
        { message: 'the new plan was given the answer, and nothing else of the agent\'s', timeout: 60_000 }).toBe(true);

      // Rejected, with the reason written here.
      await comments.getByTestId('planner-comment-draft').fill('Not this way.');
      await comments.getByTestId('planner-work-reject').click();
      await expect(comments.getByTestId('planner-comment-message')).toContainText('reject:');
      await expect(work).toHaveAttribute('data-state', 'Denied');
      await expect(comments.getByTestId('planner-work-approve')).toBeDisabled();
    });

    test('an epic\'s references and its sub-issues lead to their pages', async ({ page }) => {
      test.skip(LIVE, 'PRECONDITION: the stand-in seeds the epic');

      const board = await planner(page.request, true);
      const epic = board.items.find(i => ref(i) === 'acme/planning#17')!;
      await open(page, `/?detail=${encodeURIComponent(epic.itemId)}`);
      const card = page.getByTestId('planner-detail').getByTestId('planner-item');
      await expect(card).toHaveAttribute('data-reference', 'acme/planning#17');

      // In its description: an issue of the board opens in the console, in the same tab; one it
      // does not hold goes to GitHub.
      const description = card.getByTestId('planner-item-description');
      const inside = description.locator('a', { hasText: 'acme/api#431' });
      await expect(inside).toHaveAttribute('href', './issue/acme/api/431');
      expect(await inside.getAttribute('target')).toBeNull();
      await expect(description.locator('a', { hasText: '#21' })).toHaveAttribute('href', './issue/acme/planning/21');
      await expect(description.locator('a', { hasText: 'https://github.com/acme/api/issues/440' })).toHaveAttribute('href', './issue/acme/api/440');
      const outside = description.locator('a', { hasText: 'acme/unknown#5' });
      await expect(outside).toHaveAttribute('href', 'https://github.com/acme/unknown/issues/5');
      await expect(outside).toHaveAttribute('target', '_blank');

      // Its sub-issues, each a link to its page; one of them followed.
      const subs = card.getByTestId('planner-item-subissue');
      const children = board.items.filter(i => i.parentUrl === epic.url).map(ref);
      for (const child of children) {
        await expect(card.locator(`[data-testid="planner-item-subissue"][data-reference="${child}"] a`)).toHaveCount(1);
      }
      expect(await subs.count()).toBeGreaterThanOrEqual(children.length);

      // The circuit first, as for every link of the detail view that is followed.
      await expect(card.getByTestId('planner-day').first()).toBeEnabled();
      await card.locator('[data-testid="planner-item-subissue"][data-reference="acme/planning#21"] a').click();
      await expect(page.getByTestId('planner-detail').getByTestId('planner-item')).toHaveAttribute('data-reference', 'acme/planning#21');

      // And the way back up: the parent is a link too.
      await expect(page.getByTestId('planner-detail').getByTestId('planner-day').first()).toBeEnabled();
      await page.getByTestId('planner-detail').getByTestId('planner-item-parent-link').click();
      await expect(page.getByTestId('planner-detail').getByTestId('planner-item')).toHaveAttribute('data-reference', 'acme/planning#17');
    });

    for (const [role, how, reason, word] of [
      ['closeDone', 'done', 'COMPLETED', 'closed as done'],
      ['closeNotPlanned', 'not planned', 'NOT_PLANNED', 'closed as not planned'],
    ] as const) {
      test(`an issue is closed as ${how} from its card, and the walk goes on to the next one`, async ({ page }) => {
        const target = await item(page.request, role);
        let card = await openItem(page, target.itemId);

        const [at, of] = ((await page.getByTestId('planner-count').textContent()) ?? '').match(/(\d+) of (\d+)/)!.slice(1).map(Number);

        await card.locator(`[data-testid="planner-close"][data-how="${how}"]`).click();
        await said(page, `${ref(target)}: ${word}`);

        card = page.getByTestId('planner-item');

        if (at < of) {
          // Closing is the end of deciding about it: the next issue is in front of the person,
          // and the one that was closed is one step back.
          await expect(card).not.toHaveAttribute('data-item', target.itemId);
          await expect(page.getByTestId('planner-count')).toContainText(`${at + 1} of ${of}`);

          await page.getByTestId('planner-previous').click();
        }

        // Its card is still there, says what was done, and offers nothing any more.
        await expect(card).toHaveAttribute('data-item', target.itemId);
        await expect(card).toHaveAttribute('data-open', 'false');
        await expect(card.getByTestId('planner-item-closed')).toContainText(word);
        await expect(card.getByTestId('planner-item-reason')).toContainText('closed');

        for (const button of await card.locator('[data-testid="planner-item-actions"] button').all()) {
          await expect(button).toBeDisabled();
        }

        await expect.poll(async () => await truth(page.request, ref(target)), { timeout: 30_000 }).toMatchObject({ state: 'closed', closedAs: reason });

        const after = await planner(page.request);
        expect(after.items.map(ref)).not.toContain(ref(target));
        expect(after.closedToday.map(ref)).toContain(ref(target));
      });
    }

    test('a new issue is opened with the fields chosen, put on the board, and Claude labels it and posts its analysis', async ({ page }) => {
      test.skip(LIVE, 'PRECONDITION: the live tier makes its issues itself; a new issue on github.com is opened by planner-live.sh');

      const board = await planner(page.request);
      expect(board.repositories.length, 'the stand-in tier offers repositories for a new issue').toBeGreaterThan(1);

      await open(page, '/planner?view=new');
      const form = page.getByTestId('planner-new');
      await expect(form).toBeVisible();

      // The first repository is chosen until another is picked.
      await expect(form.locator(`[data-testid="planner-new-repo"][data-repo="${board.repositories[0]}"]`)).toHaveAttribute('data-current', 'true');

      const target = board.repositories[board.repositories.length - 1];
      const title = `Receipts in dark mode ${Date.now()}`;

      // Over the circuit: typing is heard once the submit button wakes up.
      await settle(async () => {
        await page.getByTestId('planner-new-title').fill(title);
        await expect(page.getByTestId('planner-new-submit')).toBeEnabled({ timeout: 3_000 });
      });

      await page.getByTestId('planner-new-body').fill('## Why\n\nThe receipt is white at night. cc @somebody');
      await form.locator(`[data-testid="planner-new-repo"][data-repo="${target}"]`).click();
      await expect(form.locator(`[data-testid="planner-new-repo"][data-repo="${target}"]`)).toHaveAttribute('data-current', 'true');

      const type = board.issueTypes.find(t => t === 'Feature') ?? board.issueTypes[0];
      await form.locator(`[data-testid="planner-new-type"][data-type="${type}"]`).click();
      await form.locator('[data-testid="planner-new-option"][data-field="Priority"][data-option="P2"]').click();

      // A second click on a chosen option takes it back.
      const web = form.locator('[data-testid="planner-new-option"][data-field="Area"][data-option="Web"]');
      await web.click();
      await expect(web).toHaveAttribute('data-current', 'true');
      await web.click();
      await expect(web).toHaveAttribute('data-current', 'false');
      await form.locator('[data-testid="planner-new-option"][data-field="Area"][data-option="Infra"]').click();

      if (board.triage) {
        await expect(page.getByTestId('planner-new-triage')).toBeChecked();
      }

      await page.getByTestId('planner-new-submit').click();

      const opened = page.getByTestId('planner-new-opened');
      await expect(opened).toBeVisible();
      const reference = (await opened.getAttribute('data-reference'))!;
      expect(reference.startsWith(`${target}#`)).toBeTruthy();
      await said(page, `${reference} opened`);

      if (board.triage) {
        await said(page, `Claude is reading ${reference}`);
      }

      // The form is empty again, and keeps the repository for the next one.
      await expect(page.getByTestId('planner-new-title')).toHaveValue('');
      await expect(form.locator(`[data-testid="planner-new-repo"][data-repo="${target}"]`)).toHaveAttribute('data-current', 'true');

      // On the other side: opened by the agent's account, with its type, on the board with its fields.
      expect(await standInIssue(page.request, reference)).toMatchObject({ title, type });
      expect(await truth(page.request, reference)).toMatchObject({ state: 'open', fields: { Priority: 'P2', Area: 'Infra' } });
      expect((await planner(page.request)).items.map(ref)).toContain(reference);

      if (!board.triage) {
        return;
      }

      // Claude's label goes on, from the scripted coder Job in the cluster.
      await expect.poll(async () => (await truth(page.request, reference)).labels, { timeout: 120_000 }).toContain(FAKE_LABEL);

      // Its details: the card, and Claude's analysis read back from the comment.
      await page.getByTestId('planner-new-details').click();
      const detail = page.getByTestId('planner-detail');
      await expect(detail.getByTestId('planner-item')).toHaveAttribute('data-reference', reference);

      const claude = detail.getByTestId('planner-claude');
      await expect(claude.getByTestId('planner-claude-analysis')).toContainText('FAKE SDK triage', { timeout: 60_000 });
      await expect(claude.getByTestId('planner-claude-analysis')).toContainText(`Labels put on: ${FAKE_LABEL}`);
      await expect(claude.getByTestId('planner-claude-analysis').locator('code', { hasText: FAKE_LABEL })).toHaveCount(1);
      await expect(claude.getByTestId('planner-execute-line')).toHaveText(`Execute github issue ${reference}`);
    });

    test('the today page puts each issue at one state, what needs the person first, and marks a merged one done', async ({ page }) => {
      test.skip(LIVE, 'PRECONDITION: the stand-in seeds a merged issue planned for today');

      const board = await planner(page.request, true);
      const merged = board.items.find(i => ref(i) === ITEMS.stagedDone);
      test.skip(!merged || merged.day !== 'Today', `PRECONDITION: the stand-in seeds ${ITEMS.stagedDone}, merged and planned for today`);

      await open(page, '/');
      const rows = page.getByTestId('today-row');
      await expect(rows.first()).toBeVisible();

      // Every row has one state, who is up and since when; the parts come in the person's order.
      const order = ['needs-you', 'running', 'planned', 'done'];
      await expect(page.getByTestId('today-section')).toHaveCount(4);
      expect(await page.getByTestId('today-section').evaluateAll(els => els.map(e => e.getAttribute('data-section')))).toEqual(order);
      for (const row of await rows.all()) {
        await expect(row.getByTestId('today-state')).not.toBeEmpty();
        await expect(row.getByTestId('today-turn')).not.toBeEmpty();
        await expect(row.getByTestId('today-since')).not.toBeEmpty();
      }

      // Every issue of the day is on it once.
      for (const i of board.items.filter(i => i.day === 'Today')) {
        await expect(page.locator(`[data-testid="today-row"][data-reference="${ref(i)}"]`)).toHaveCount(1);
      }

      // Nobody works on a plain issue of the day: not started, and Claude can be asked for a plan.
      const plain = board.items.find(i => i.day === 'Today' && !i.active && i.pullRequests.length === 0 && !i.labels.includes('agent') && !i.labels.includes(FAKE_LABEL));
      if (plain) {
        const row = page.locator(`[data-testid="today-row"][data-item="${plain.itemId}"]`);
        await expect(row).toHaveAttribute('data-section', 'planned');
        await expect(row).toHaveAttribute('data-stage', 'open');
        await expect(row.getByTestId('today-state')).toHaveText('not started');
        if (board.triage) {
          await expect(row.getByTestId('today-action')).toHaveAttribute('data-action', 'analyse');
        }
      }

      // Merged with nothing deployed to follow: the person's, to mark done, with the pull request linked.
      const row = page.locator(`[data-testid="today-row"][data-item="${merged!.itemId}"]`);
      await expect(row).toHaveAttribute('data-section', 'needs-you');
      await expect(row).toHaveAttribute('data-stage', 'can-be-done');
      await expect(row).toHaveAttribute('data-turn', 'you');
      await expect(row.getByTestId('today-state')).toHaveText('merged');
      await expect(row.getByTestId('today-link')).toHaveText('#271');

      // Its own page offers mark done too, as the primary action and the first of its row (#335).
      await open(page, `/issue/${ref(merged!).replace('#', '/')}`);
      const stageDone = page.getByTestId('planner-stage-done');
      await expect(stageDone).toHaveAttribute('data-suggested', 'true');
      await expect(stageDone).toHaveClass(/hp-submit/);
      await expect(page.getByTestId('planner-detail-actions').locator('button').first()).toHaveAttribute('data-testid', 'planner-stage-done');
      await open(page, '/');

      // The circuit first: the button is enabled once the page is live and knows the name.
      const done = row.getByTestId('today-action');
      await expect(done).toHaveAttribute('data-action', 'mark-done');
      await expect(done).toBeEnabled({ timeout: 30_000 });
      await done.click();
      await said(page, `${ref(merged!)}: closed as done`);
      await expect(row).toHaveAttribute('data-section', 'done', { timeout: 30_000 });
      await expect.poll(async () => (await truth(page.request, ref(merged!))).state, { timeout: 30_000 }).toBe('closed');
      await expect.poll(async () => (await truth(page.request, ref(merged!))).fields.Status, { timeout: 30_000 }).toBe('Done');
    });

    test('every comment of an issue says when it was written, the full UTC time as its title', async ({ page }) => {
      test.skip(LIVE, 'PRECONDITION: the stand-in seeds comments');

      const board = await planner(page.request, true);
      const target = board.items.find(i => i.day === 'Today' && !i.carriedOver);
      test.skip(!target, 'PRECONDITION: nothing is planned for today on this board');

      // Somebody comments on it now, on the other side.
      const [owner, repo] = target!.repository.split('/');
      const posted = await page.request.post(`${STANDIN}/github/control/repos/${owner}/${repo}/issues/${target!.number}/comments`, { data: { body: 'A comment with a time.', login: 'somebody' } });
      expect(posted.ok()).toBeTruthy();

      await open(page, `/?detail=${encodeURIComponent(target!.itemId)}`);
      const times = page.getByTestId('planner-comment-time');
      await expect(times.first()).toBeVisible({ timeout: 30_000 });
      // Written just now: today's, so the time alone; the newest comes first.
      await expect(times.first().locator('time')).toHaveText(/^\d{2}:\d{2}$/);

      for (const time of await times.locator('time').all()) {
        // 14:05 today, "yesterday 14:05", else the date and the time - never just "today".
        await expect(time).toHaveText(/^(\d{2}:\d{2}|yesterday \d{2}:\d{2}|\d{4}-\d{2}-\d{2} \d{2}:\d{2})$/);
        await expect(time).toHaveAttribute('title', /^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}Z$/);
        await expect(time).toHaveAttribute('datetime', /^\d{4}-\d{2}-\d{2}T/);
      }
    });

    test('the day\'s plan shows an issue in detail with every button, Claude is asked from there, and the line for Claude Code is copied', async ({ page }) => {
      test.skip(LIVE, 'PRECONDITION: asking Claude on github.com is not part of the live tier');

      const board = await planner(page.request, true);
      // One with no pull request: a merged one's row says "mark done" instead (rc8).
      const target = board.items.find(i => i.day === 'Today' && !i.carriedOver && !i.active && i.pullRequests.length === 0);
      test.skip(!target, 'PRECONDITION: nothing is planned for today on this board');

      await open(page, '/planner');
      const row = page.locator(`[data-testid="planner-today-row"][data-item="${target!.itemId}"]`);

      // The circuit first: a link followed before the page is interactive changes the address
      // and nothing else, since the live component has not taken over the page yet.
      await expect(row.getByTestId('planner-today-close')).toBeEnabled();
      await row.getByTestId('planner-today-detail').click();

      await expect(page).toHaveURL(new RegExp(`/issue/${ref(target!).replace('#', '/')}$`));
      const detail = page.getByTestId('planner-detail');
      const card = detail.getByTestId('planner-item');
      await expect(card).toHaveAttribute('data-reference', ref(target!));
      await expect(card.getByTestId('planner-item-description').or(card.getByTestId('planner-item-description-none'))).toBeVisible();

      // The walk's buttons, in the detail view: a field is set and the board says so.
      await expect(card.getByTestId('planner-day').first()).toBeEnabled();
      // An option it does not have yet: clicking the current one takes nothing back here.
      const area = board.fields.find(f => f.name === 'Area')!.options.map(o => o.name).find(o => o !== target!.fields.Area)!;
      await card.locator(`[data-testid="planner-option"][data-field="Area"][data-option="${area}"]`).click();
      await said(page, `${ref(target!)}: Area set to ${area}`);
      await expect.poll(async () => (await truth(page.request, ref(target!))).fields.Area, { timeout: 30_000 }).toBe(area);

      // The line for Claude Code, and its copy button.
      const claude = detail.getByTestId('planner-claude');
      await expect(claude.getByTestId('planner-execute-line')).toHaveText(`Execute github issue ${ref(target!)}`);
      await claude.getByTestId('planner-execute-copy').click();
      await expect(claude.getByTestId('planner-execute-copy')).toHaveText(/copied|copy it by hand/);

      if (!board.triage) {
        await expect(claude.getByTestId('planner-claude-ask')).toHaveCount(0);
        return;
      }

      // Asked from here, Claude answers into the same panel without a reload.
      await expect(claude.getByTestId('planner-claude-none')).toBeVisible();
      await claude.getByTestId('planner-claude-ask').click();
      await expect(claude.getByTestId('planner-claude-message')).toContainText(`Claude is reading ${ref(target!)}`);
      await expect(claude.getByTestId('planner-claude-analysis')).toContainText('FAKE SDK triage', { timeout: 120_000 });
      await expect(claude.getByTestId('planner-claude-done')).toContainText(`labelled ${FAKE_LABEL}`);
      await expect(claude.getByTestId('planner-claude-ask')).toHaveText('analyse and plan again');
      await expect.poll(async () => (await truth(page.request, ref(target!))).labels, { timeout: 30_000 }).toContain(FAKE_LABEL);

      await detail.getByTestId('planner-detail-close').click();
      await expect(page.getByTestId('planner-detail')).toHaveCount(0);
    });

    test('a new issue the board cannot take, and a model asking, are refused by the API without a trace on GitHub', async ({ page }) => {
      test.skip(LIVE, 'PRECONDITION: the stand-in tier only');

      const before = (await (await page.request.get(`${STANDIN}/github/control/project`)).json()).items.length;
      const post = (body: object) => page.request.post('/api/planner/issues', { data: { title: 'refused', decidedBy: NAME, triage: false, ...body } });

      const elsewhere = await post({ repository: 'acme/elsewhere' });
      expect(elsewhere.status()).toBe(404);
      expect((await elsewhere.json()).message).toContain('not a repository the planner opens issues in');

      const saga = await post({ repository: (await planner(page.request)).repositories[0], type: 'Saga' });
      expect(saga.status()).toBe(404);
      expect((await saga.json()).message).toContain('not an issue type');

      expect((await post({ repository: 'acme/api', decidedBy: undefined })).status()).toBe(400);
      expect((await (await page.request.get(`${STANDIN}/github/control/project`)).json()).items.length).toBe(before);

      const model = await page.request.post('/api/planner/triage', { data: { repository: 'acme/api', number: 431, decidedBy: 'model' } });
      expect([409]).toContain(model.status());
    });

    test('without a name nothing can be pressed, and the page says why', async ({ browser }) => {
      // A context of its own: the others carry the remembered name.
      const context = await browser.newContext({ baseURL: test.info().project.use.baseURL });
      const page = await context.newPage();

      try {
        await open(page, '/planner?view=plan');

        test.skip(await page.getByTestId('planner-actor').evaluate(e => e.tagName !== 'INPUT'), 'PRECONDITION: somebody is signed in, so there is no name to leave out');

        await expect(page.getByTestId('planner-locked')).toContainText('Type your name');
        await expect(page.getByTestId('planner-item').getByTestId('planner-day').first()).toBeDisabled();

        // Typing one unlocks it - over the circuit, so retried until it is heard.
        await settle(async () => {
          await page.getByTestId('planner-actor').fill(NAME);
          await expect(page.getByTestId('planner-item').getByTestId('planner-day').first()).toBeEnabled({ timeout: 3_000 });
        });

        await expect(page.getByTestId('planner-locked')).toHaveCount(0);
      } finally {
        await context.close();
      }
    });

    test('the board view shows the project\'s Status columns, and a card moved there moves on GitHub with a line on the issue that names the person', async ({ page }) => {
      const board = await planner(page.request, true);
      const field = board.fields.find(f => f.name === 'Status');
      test.skip(!field, 'PRECONDITION: the board has no Status field');
      const status = { options: field!.options.map(o => o.name) };

      await open(page, '/planner?view=board');
      const columns = page.getByTestId('planner-column');
      await expect(columns.first()).toBeVisible();

      // The board's own columns, in its own order.
      const names = await columns.evaluateAll(cs => cs.map(c => c.getAttribute('data-status')));
      expect(names.filter(n => n !== 'no status')).toEqual(status!.options);

      // The first open card of the first column that has one and a column after it.
      const from = status!.options.findIndex((o, i) => i < status!.options.length - 1
        && board.items.some(it => it.fields.Status === o));
      test.skip(from < 0, 'PRECONDITION: no open issue stands in a column with one after it');

      const column = page.locator(`[data-testid="planner-column"][data-status="${status!.options[from]}"]`);
      const card = column.getByTestId('planner-card').first();
      const reference = (await card.getAttribute('data-reference'))!;
      const next = card.getByTestId('planner-card-next');
      await expect(next).toBeEnabled();
      await next.click();
      await said(page, status!.options[from + 1]);

      await expect.poll(async () => (await truth(page.request, reference)).fields.Status, { timeout: 30_000 }).toBe(status!.options[from + 1]);
      await expect(page.locator(`[data-testid="planner-column"][data-status="${status!.options[from + 1]}"]`)
        .locator(`[data-reference="${reference}"]`)).toHaveCount(1);

      if (STANDIN) {
        const comments = (await (await page.request.get(`${STANDIN}/github/control/comments`)).json())
          .filter((c: { repository: string; number: number }) => ref(c) === reference)
          .filter((c: { body: string }) => c.body.startsWith('<!-- hephaisto:activity -->'));
        expect(comments, 'one activity comment on the issue').toHaveLength(1);
        expect(comments[0].body).toContain(`**${NAME}**`);
        expect(comments[0].body).toContain(`Status set to ${status!.options[from + 1]}`);
      }
    });
  });
});
