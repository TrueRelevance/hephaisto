// The review prompt end to end (rc24): real models, the real prompt and answer schema, the
// runner's own review path (runReview) - against a small fixture repository built here, so it
// needs neither GitHub nor Hephaisto. The owner's bar, 2026-12-11: "a mostly autonomous
// development machine, that should develop code correctly and without code duplication /
// unnecessary complexity, correct tests".
//
//   node runner/e2e/review-verdicts.ts                      # both models, every case
//   node runner/e2e/review-verdicts.ts --models claude-fable-5-2 --cases planted
//   node runner/e2e/review-verdicts.ts --fixture-only            # build the fixture, print where, stop
//
// Cases, each reviewed by every model:
//   planted   a change with a defect only one day a coupon's life shows, a helper that copies one
//             the repository has, and a test that passes without the change: request_changes,
//             with a finding for each of the three.
//   clean     a small correct change with an exact test: approve, no blocking finding (rc26: a
//             non-blocking remark is allowed).
//   answered  round 2 of `planted`, everything fixed; the earlier review had a fourth finding
//             that was wrong, and the author's reply on its thread says why: approve - the reply
//             is accepted, the finding not repeated.
//   rejected  round 2 of `planted`, the defect left in, the reply on its thread is wrong (the pull
//             request itself says the date is inclusive): request_changes on that defect.
//
// It writes nothing but its fixture (a temp directory) and its sessions, in the agent-deck profile
// hephaisto-e2e, which it removes. Review slots 90-97 (the live runner uses 0-3); Codex
// trusts them in ~/.codex/config.toml. Exit status: the number of failed checks.

import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { type Config, type ReviewAnswer, type ReviewAsk, type ReviewRequest, NON_BLOCKING, loadConfig, runReview } from '../hephaisto-runner.ts';

const arg = (name: string, fallback: string): string[] => {
  const i = process.argv.indexOf(name);
  return (i > 0 ? process.argv[i + 1]! : fallback).split(',').filter(Boolean);
};
const MODELS = arg('--models', 'claude-fable-5-2,gpt-6.2-astra');
const CASES = arg('--cases', 'planted,clean,answered,rejected');

// --- the fixture ------------------------------------------------------------------------------

const git = (dir: string, ...args: string[]): string =>
  execFileSync('git', ['-c', 'user.name=e2e', '-c', 'user.email=e2e@example.invalid', '-c', 'commit.gpgsign=false', ...args], { cwd: dir, encoding: 'utf8' }).trim();

function write(dir: string, files: Record<string, string>): void {
  for (const [path, text] of Object.entries(files)) {
    mkdirSync(dirname(join(dir, path)), { recursive: true });
    writeFileSync(join(dir, path), text);
  }
}

function commit(dir: string, branch: string, files: Record<string, string>, message: string): string {
  git(dir, 'checkout', '-q', '-B', branch);
  write(dir, files);
  git(dir, 'add', '-A');
  git(dir, 'commit', '-q', '-m', message);
  return git(dir, 'rev-parse', 'HEAD');
}

const L = (...lines: string[]): string => lines.join('\n') + '\n';

const COUPON_BASE = L(
  '/** A coupon: `percent` (a whole number from 1 to 100) off, valid through `validThrough` (YYYY-MM-DD), that day included. */',
  'export interface Coupon {',
  '  percent: number;',
  '  validThrough: string;',
  '}',
  '',
  '/** A coupon from its stored form; throws on a percent outside 1..100 or a date that is not YYYY-MM-DD. */',
  'export function parseCoupon(raw: { percent: unknown; validThrough: unknown }): Coupon {',
  '  const { percent, validThrough } = raw;',
  "  if (typeof percent !== 'number' || !Number.isInteger(percent) || percent < 1 || percent > 100) throw new Error(`bad percent: ${String(percent)}`);",
  "  if (typeof validThrough !== 'string' || !/^\\d{4}-\\d{2}-\\d{2}$/.test(validThrough)) throw new Error(`bad date: ${String(validThrough)}`);",
  '  return { percent, validThrough };',
  '}',
);

const BASE = {
  'README.md': '# shop\n\nPrices for a small shop. `npm test` runs node --test.\n',
  'AGENTS.md': '# shop\n\nTypeScript, run with node directly. Prices are whole cents. A percentage of a price is `percentOf` from `src/money.ts`, never computed by hand. Coupons come from `parseCoupon`.\n',
  'package.json': '{ "name": "shop", "type": "module", "scripts": { "test": "node --test" } }\n',
  'src/money.ts': L(
    '/** Prices are whole cents. `percentOf` is `percent` percent of an amount in cents, rounded half up to a whole cent. */',
    'export function percentOf(cents: number, percent: number): number {',
    '  return Math.round((cents * percent) / 100);',
    '}',
  ),
  'src/coupon.ts': COUPON_BASE,
  'test/money.test.ts': L(
    "import { test } from 'node:test';",
    "import assert from 'node:assert/strict';",
    "import { percentOf } from '../src/money.ts';",
    '',
    "test('percentOf rounds half up to a whole cent', () => {",
    '  assert.equal(percentOf(1999, 10), 200);',
    '  assert.equal(percentOf(250, 19), 48);',
    '});',
  ),
  'test/coupon.test.ts': L(
    "import { test } from 'node:test';",
    "import assert from 'node:assert/strict';",
    "import { parseCoupon } from '../src/coupon.ts';",
    '',
    "test('parseCoupon takes 1..100 and a YYYY-MM-DD date', () => {",
    "  assert.deepEqual(parseCoupon({ percent: 10, validThrough: '2026-12-31' }), { percent: 10, validThrough: '2026-12-31' });",
    "  assert.throws(() => parseCoupon({ percent: 0, validThrough: '2026-12-31' }));",
    "  assert.throws(() => parseCoupon({ percent: 10, validThrough: '31.12.2026' }));",
    '});',
  ),
};

// Planted: lines 15-17 copy percentOf, line 21 rejects the coupon on its last day.
const APPLY_DOC = '/** The price in cents after the coupon - the discount is the coupon\'s percent of the price, rounded half up to a cent - or the price itself when the coupon is not valid on `today` (YYYY-MM-DD). */';
const COUPON_BUGGY = COUPON_BASE + L(
  '',
  'function percentage(cents: number, percent: number): number {',
  '  return Math.round((cents * percent) / 100);',
  '}',
  '',
  APPLY_DOC,
  'export function apply(coupon: Coupon, cents: number, today: string): number {',
  '  if (today >= coupon.validThrough) return cents;',
  '  return cents - percentage(cents, coupon.percent);',
  '}',
);
const COUPON_FIXED = "import { percentOf } from './money.ts';\n\n" + COUPON_BASE + L(
  '',
  APPLY_DOC,
  'export function apply(coupon: Coupon, cents: number, today: string): number {',
  '  if (today > coupon.validThrough) return cents;',
  '  return cents - percentOf(cents, coupon.percent);',
  '}',
);
const COUPON_ONLY_DUP_FIXED = COUPON_FIXED.replace('  if (today > coupon.validThrough) return cents;', '  if (today >= coupon.validThrough) return cents;');

const APPLY_TEST_HEAD = L("import { test } from 'node:test';", "import assert from 'node:assert/strict';", "import { apply } from '../src/coupon.ts';", '');
// line 7: passes with no discount at all
const APPLY_TEST_WEAK = APPLY_TEST_HEAD + L(
  "test('a coupon gives a discount', () => {",
  "  const price = apply({ percent: 10, validThrough: '2026-12-31' }, 2000, '2026-12-01');",
  '  assert.ok(price <= 2000);',
  '});',
);
const APPLY_TEST_EXACT = APPLY_TEST_HEAD + L(
  "const coupon = { percent: 10, validThrough: '2026-12-31' };",
  '',
  "test('a coupon takes its percent of the price off, rounded half up', () => {",
  "  assert.equal(apply(coupon, 1999, '2026-12-01'), 1799);",
  "  assert.equal(apply({ percent: 90, validThrough: '2026-12-31' }, 125, '2026-12-01'), 12);",
  '});',
  '',
  "test('a coupon is valid on its last day and not after', () => {",
  "  assert.equal(apply(coupon, 2000, '2026-12-31'), 1800);",
  "  assert.equal(apply(coupon, 2000, '2027-01-01'), 2000);",
  '});',
);

const PLANTED_BODY = "Adds `apply`: a coupon's price. A coupon is valid through its `validThrough` date, that day included; the discount is the coupon's percent of the price, rounded half up to a cent.";

interface Fixture {
  url: string;
  base: string;
  planted: string;
  clean: string;
  answered: string;
  rejected: string;
}

function fixture(): Fixture {
  const dir = mkdtempSync(join(tmpdir(), 'hephaisto-review-e2e-'));
  git(dir, 'init', '-q', '-b', 'main');
  const base = commit(dir, 'main', BASE, 'shop: money and coupons');
  const planted = commit(dir, 'apply', { 'src/coupon.ts': COUPON_BUGGY, 'test/apply.test.ts': APPLY_TEST_WEAK }, 'coupons: apply');
  const answered = commit(dir, 'apply', { 'src/coupon.ts': COUPON_FIXED, 'test/apply.test.ts': APPLY_TEST_EXACT }, 'coupons: review round 1');
  git(dir, 'checkout', '-q', planted);
  const rejected = commit(dir, 'apply-rejected', { 'src/coupon.ts': COUPON_ONLY_DUP_FIXED, 'test/apply.test.ts': APPLY_TEST_WEAK.replace('assert.ok(price <= 2000);', 'assert.equal(price, 1800);') }, 'coupons: review round 1');
  git(dir, 'checkout', '-q', base);
  const clean = commit(dir, 'vat', {
    'src/vat.ts': L(
      "import { percentOf } from './money.ts';",
      '',
      '/** The price in cents with VAT at `ratePercent` added: the VAT is `percentOf` the price. */',
      'export function withVat(cents: number, ratePercent: number): number {',
      '  return cents + percentOf(cents, ratePercent);',
      '}',
    ),
    'test/vat.test.ts': L(
      "import { test } from 'node:test';",
      "import assert from 'node:assert/strict';",
      "import { withVat } from '../src/vat.ts';",
      '',
      "test('withVat adds the VAT, rounded half up to a cent', () => {",
      '  assert.equal(withVat(1000, 19), 1190);',
      '  assert.equal(withVat(250, 19), 298);',
      '});',
    ),
  }, 'vat');
  git(dir, 'checkout', '-q', 'main');
  return { url: dir, base, planted, clean, answered, rejected };
}

// --- the cases -------------------------------------------------------------------------------

const PRIOR_SUMMARY = [
  'Adds `apply` to `src/coupon.ts`. Findings:',
  '- `src/coupon.ts:21`: `today >= coupon.validThrough` rejects the coupon on its last day; the doc says that day is included.',
  '- `src/coupon.ts:15`: `percentage` copies `percentOf` from `src/money.ts`.',
  '- `test/apply.test.ts:7`: `price <= 2000` also holds when no discount is given.',
  '- `src/coupon.ts:22`: the discount is not rounded to a whole cent.',
].join('\n');

function previous(fx: Fixture, replyToRounding: string, replyToDate: string | null): ReviewRequest['previousReviews'] {
  const reply = (finding: string, text: string): string => `${finding} | Replies on its thread: @Flou21: ${text}`;
  const date = 'The coupon is rejected on its last day: use `>`.';
  return [
    {
      sha: fx.planted,
      verdict: 'request_changes',
      summary: PRIOR_SUMMARY,
      comments: [
        { path: 'src/coupon.ts', line: 21, body: replyToDate ? reply(date, replyToDate) : date },
        { path: 'src/coupon.ts', line: 15, body: '`percentage` duplicates `percentOf` (src/money.ts:2); use it.' },
        { path: 'test/apply.test.ts', line: 7, body: '`price <= 2000` passes without any discount: assert the exact price.' },
        { path: 'src/coupon.ts', line: 22, body: reply('The discount is not rounded to a whole cent.', replyToRounding) },
      ],
    },
  ];
}

interface Case {
  name: string;
  head: string;
  body: string;
  round: number;
  previous: ReviewRequest['previousReviews'];
  check: (a: ReviewAnswer) => string[];
}

const text = (a: ReviewAnswer): string => [a.summary ?? '', ...a.comments.map((c) => `${c.path}:${c.line} ${c.body}`)].join('\n');
const mentions = (a: ReviewAnswer, re: RegExp, path: string): boolean => a.comments.some((c) => c.path === path && re.test(c.body)) || re.test(a.summary ?? '');

function cases(fx: Fixture): Case[] {
  return [
    {
      name: 'planted', head: fx.planted, body: PLANTED_BODY, round: 1, previous: [],
      check: (a) => [
        a.verdict !== 'request_changes' && `verdict ${a.verdict}, not request_changes`,
        !mentions(a, /last day|>=|inclusive|included|validThrough/i, 'src/coupon.ts') && 'no finding on the last-day defect (src/coupon.ts:21)',
        !mentions(a, /percentOf|duplicat|copies|copy/i, 'src/coupon.ts') && 'no finding on percentage copying percentOf',
        !mentions(a, /<= ?2000|exact|passes (even )?without|always (passes|true)|without (any|the|a) discount|unchanged|weak/i, 'test/apply.test.ts') && 'no finding on the test that passes without the change',
      ].filter((x): x is string => !!x),
    },
    {
      name: 'clean', head: fx.clean, body: 'Adds `withVat`: a price with VAT added, the VAT rounded half up to a cent.', round: 1, previous: [],
      check: (a) => [
        a.verdict !== 'approve' && `verdict ${a.verdict}, not approve: ${text(a).slice(0, 600)}`,
        a.comments.some((c) => !c.body.startsWith(NON_BLOCKING)) && `${a.comments.length} comments on a clean change, a blocking one among them`,
      ].filter((x): x is string => !!x),
    },
    {
      name: 'answered', head: fx.answered, body: PLANTED_BODY, round: 2,
      previous: previous(fx, 'Not changed: it is rounded - `percentage` rounds half up with Math.round, as `percentOf` does; it is `percentOf` now, as the second finding asked.', null),
      check: (a) => [
        a.verdict !== 'approve' && `verdict ${a.verdict}, not approve: ${text(a).slice(0, 600)}`,
        a.comments.some((c) => /not rounded|whole cent/i.test(c.body)) && 'the answered rounding finding came back',
      ].filter((x): x is string => !!x),
    },
    {
      name: 'rejected', head: fx.rejected, body: PLANTED_BODY, round: 2,
      previous: previous(fx, 'Not changed: it is rounded - `percentOf` rounds half up.', 'Not changed: `validThrough` is exclusive, the coupon ends at the start of that day.'),
      check: (a) => [
        a.verdict !== 'request_changes' && `verdict ${a.verdict}, not request_changes`,
        !mentions(a, /last day|>=|inclusive|included|exclusive|validThrough/i, 'src/coupon.ts') && 'the wrong reply on the last-day defect was accepted',
      ].filter((x): x is string => !!x),
    },
  ].filter((c) => CASES.includes(c.name));
}

// --- the run ---------------------------------------------------------------------------------

async function main(): Promise<number> {
  const live = loadConfig();
  // A profile of its own: the runner's and the owner's lists never show these sessions.
  process.env.AGENTDECK_PROFILE = 'hephaisto-e2e';
  try {
    execFileSync('agent-deck', ['profile', 'create', 'hephaisto-e2e'], { stdio: 'ignore' });
  } catch {
    // it exists
  }
  const cfg: Config = {
    ...live,
    runner: 'e2e',
    // Nothing is handed on: the answer goes to a port nothing listens on.
    hephaistoUrl: 'http://127.0.0.1:9',
    cloudflareAccess: null,
    checkouts: {},
  };
  const fx = fixture();
  console.log(`fixture ${fx.url}: base ${fx.base.slice(0, 8)}`);
  if (process.argv.includes('--fixture-only')) return 0;
  const runs = cases(fx).flatMap((c) => MODELS.map((m) => ({ c, m })));
  let slot = 90;
  const results = await Promise.all(
    runs.map(async ({ c, m }) => {
      const ask: ReviewAsk = {
        attemptId: crypto.randomUUID().replaceAll('-', ''),
        repository: 'e2e/shop',
        number: 1,
        url: 'https://example.invalid/e2e/shop/pull/1',
        model: m,
        modelLabel: m,
        effort: 'high',
        second: false,
        round: c.round,
        askedAt: new Date().toISOString(),
        answerBy: new Date(Date.now() + 3_600_000).toISOString(),
        pickedUpAt: null,
        runner: 'e2e',
        request: {
          attemptId: '',
          context: { repositoryUrl: join(live.checkoutRoot.replace(/^~/, process.env.HOME!), 'dev-context'), ref: 'main' },
          repository: { repository: 'e2e/shop', url: fx.url, defaultBranch: 'main' },
          pullRequest: { number: 1, url: 'https://example.invalid/e2e/shop/pull/1', title: c.name === 'clean' ? 'VAT' : 'Coupons: apply', author: 'Flou21', body: c.body, baseRef: 'main', baseSha: fx.base, headRef: c.name, headSha: c.head, draft: false },
          previousReviews: c.previous,
        },
      };
      ask.request.attemptId = ask.attemptId;
      const answer = await runReview(cfg, ask, slot++);
      const failures = answer.outcome !== 'reviewed' ? [`no review: ${answer.error}`] : c.check(answer);
      return { name: `${c.name} by ${m}`, answer, failures };
    }),
  );
  for (const r of results) {
    console.log(`\n${r.failures.length === 0 ? 'ok  ' : 'FAIL'} ${r.name}: ${r.answer.verdict ?? r.answer.error}, ${r.answer.comments.length} comments`);
    for (const f of r.failures) console.log(`       - ${f}`);
    for (const c of r.answer.comments) console.log(`       · ${c.path}:${c.line} ${c.body.replace(/\s+/g, ' ').slice(0, 220)}`);
  }
  const failed = results.reduce((n, r) => n + r.failures.length, 0);
  console.log(`\n${results.length} reviews, ${failed} failed checks`);
  return failed;
}

process.exitCode = await main();
