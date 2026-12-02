import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  type Comment,
  type DeckSession,
  type InvestigationAsk,
  type PullRequest,
  type Review,
  type WorkItem,
  agentMessages,
  analysisPrompt,
  attemptId,
  attemptKey,
  briefText,
  callCommand,
  canTakeMessage,
  decideInvestigations,
  endedInvestigations,
  investigationPrompt,
  parseInvestigationTitle,
  readInvestigationAnswer,
  decideStarts,
  finishedSessions,
  sessionIssue,
  sessionsToRevive,
  findPullRequest,
  findPullRequests,
  messageText,
  pendingMessages,
  nextHandOff,
  ourReviews,
  parseAnalysisTitle,
  parseTitle,
  readAnswer,
  reviewMessage,
  startPrompt,
} from '../hephaisto-runner.ts';

// The runner's decisions, without gh, agent-deck or Hephaisto: every edge is a table.

const H1 = 'a'.repeat(40);
const H2 = 'b'.repeat(40);
const marker = (sha: string, verdict: string, round: number) => `text\n\n<!-- hephaisto:pr-review sha=${sha} verdict=${verdict} round=${round} -->`;
const review = (id: number, login: string, body: string): Review => ({ id, user: { login }, body, state: 'COMMENTED', commit_id: H1, html_url: `https://github.com/r/pull/1#pullrequestreview-${id}`, submitted_at: '' });
const pr = (number: number, state: string, body: string, createdAt = '2026-12-01T10:00:00Z', repository = 'acme/api'): PullRequest => ({ repository, number, url: `https://github.com/${repository}/pull/${number}`, state, body, headRefName: `agent/${number}`, createdAt });
const item = (repository: string, number: number, auto = false): WorkItem => ({ itemId: `I${number}`, repository, number, title: 't', url: `https://github.com/${repository}/issues/${number}`, body: null, auto });
const session = (title: string, status: string, archived = false): DeckSession => ({ id: title, title, path: '/x', group: 'hephaisto-agents', status, archived });

test('a session of an issue is titled owner/repo#n', () => {
  assert.deepEqual(parseTitle('TrueRelevance/hephaisto-agent-sandbox#3'), { repository: 'TrueRelevance/hephaisto-agent-sandbox', number: 3 });
  assert.equal(parseTitle('Hephaisto'), null);
  assert.equal(parseTitle('acme/api#0'), null);
});

test('the pull request is the one whose description closes the issue, an open one before a merged one', () => {
  const prs = [pr(7, 'MERGED', 'Closes acme/api#3', '2026-11-01T00:00:00Z'), pr(9, 'OPEN', 'fixes #3'), pr(8, 'OPEN', 'Closes #33'), pr(10, 'CLOSED', 'Closes #3')];
  assert.equal(findPullRequest(prs, 'acme/api', 3)?.number, 9);
  assert.equal(findPullRequest(prs.filter((p) => p.number !== 9), 'acme/api', 3)?.number, 7);
  assert.equal(findPullRequest([pr(8, 'OPEN', 'Closes #33')], 'acme/api', 3), null, '#33 is not #3');
  assert.equal(findPullRequest([pr(11, 'OPEN', 'Part of TrueRelevance/x#3')], 'acme/api', 3), null, 'another repository\'s #3');
});

test('a review is the reviewer\'s when its account wrote it AND it carries the marker', () => {
  const ours = ourReviews(
    [review(1, 'tr-agent-dev', marker(H1, 'request_changes', 1)), review(2, 'mallory', marker(H2, 'approve', 2)), review(3, 'tr-agent-dev', 'no marker'), review(4, 'TR-AGENT-DEV', marker(H2, 'comment', 2))],
    'tr-agent-dev',
  );
  assert.deepEqual(ours.map((r) => [r.id, r.verdict, r.round]), [[1, 'request_changes', 1], [4, 'comment', 2]]);
  assert.deepEqual(ourReviews([review(1, 'tr-agent-dev', marker(H1, 'comment', 1))], null), []);
});

test('the newest review is handed on once, and an approval is not handed on at all', () => {
  const ours = ourReviews([review(1, 'bot', marker(H1, 'request_changes', 1)), review(4, 'bot', marker(H2, 'request_changes', 2))], 'bot');
  assert.equal(nextHandOff(ours, [])?.id, 4);
  assert.equal(nextHandOff(ours, [4]), null);
  assert.equal(nextHandOff(ourReviews([review(5, 'bot', marker(H2, 'approve', 2))], 'bot'), []), null);
  assert.equal(nextHandOff([], []), null);
});

test('a message waits for the agent\'s turn to end', () => {
  assert.equal(canTakeMessage('waiting'), true);
  assert.equal(canTakeMessage('running'), false);
  assert.equal(canTakeMessage('stopped'), false);
});

test('one agent per repository, none for an issue that has a session, none without a checkout', () => {
  const paths: Record<string, string> = { 'acme/api': '/dev/api', 'acme/web': '/dev/web' };
  const decisions = decideStarts(
    [item('acme/api', 1), item('acme/api', 2), item('acme/web', 5), item('acme/none', 6), item('acme/web', 7)],
    [session('acme/web#5', 'running')],
    (r) => paths[r] ?? null,
  );
  assert.deepEqual(
    decisions.map((d) => [`${d.item.repository}#${d.item.number}`, d.skip === null ? 'start' : d.skip.split(' ').slice(0, 3).join(' ')]),
    [
      ['acme/api#1', 'start'],
      ['acme/api#2', 'an agent already'],
      ['acme/none#6', 'no checkout of'],
      ['acme/web#7', 'an agent already'],
    ],
  );
  assert.equal(decideStarts([item('acme/web', 7)], [session('acme/web#5', 'stopped')], (r) => paths[r] ?? null)[0]!.skip, null, 'a stopped session frees its repository');
  assert.equal(decideStarts([item('acme/web', 5)], [session('acme/web#5', 'stopped', true)], () => '/x').length, 0, 'an archived session was a person\'s decision');
});

test('the prompts name the issue as Part of, the reviewer and what not to do', () => {
  const p = startPrompt(item('acme/api', 3), 'tr-agent-dev');
  // A merge is not done (rc8): the issue is closed by a person once the deployment is checked.
  assert.match(p, /"Part of acme\/api#3"/);
  assert.match(p, /never "Closes"/);
  assert.match(p, /gh issue view 3 -R acme\/api --comments/);
  assert.match(p, /tr-agent-dev/);
  assert.match(p, /Never merge/);
  assert.match(p, /start from the newest one/, 'the analysis\'s implementation plan is where an agent starts (rc6)');
  assert.match(p, /where you deviated from it and why/);
  const m = reviewMessage(pr(9, 'OPEN', ''), 'acme/api', { id: 4, sha: H2, verdict: 'request_changes', round: 3, url: 'https://x' }, true);
  assert.match(m, /changes requested/);
  assert.match(m, /pulls\/9\/comments/);
  assert.match(m, /a person takes over/);
});

test('a deployment check starts a read-only session that implements nothing', () => {
  const p = startPrompt({ ...item('acme/api', 3), check: true }, 'tr-agent-dev', [{ id: 1, from: 'Hephaisto deployments', relayed: false, text: 'Startup check of acme/api@f32dc1d', url: 'https://x' }]);
  assert.match(p, /merged and running in production/);
  assert.match(p, /change no code, open no pull request/);
  assert.match(p, /Startup check of acme\/api@f32dc1d/);
  assert.doesNotMatch(p, /Part of acme\/api#3/);
});

test('an epic is followed through pull requests in other repositories, which must name it in full', () => {
  const prs = [
    pr(403, 'OPEN', 'Part of TrueRelevance/planning#187', '2026-12-01T09:00:00Z', 'TrueRelevance/Cait'),
    pr(87, 'OPEN', 'Closes #81\n\nPart of TrueRelevance/planning#187', '2026-12-01T10:00:00Z', 'TrueRelevance/CaitMediaScraper'),
    pr(88, 'OPEN', 'Part of #187', '2026-12-01T11:00:00Z', 'TrueRelevance/CaitMediaScraper'),
    pr(87, 'OPEN', 'Closes #81\n\nPart of TrueRelevance/planning#187', '2026-12-01T10:00:00Z', 'TrueRelevance/CaitMediaScraper'),
    pr(5, 'MERGED', 'Part of TrueRelevance/planning#187', '2026-11-01T00:00:00Z', 'TrueRelevance/CaitApiExport'),
  ];
  const found = findPullRequests(prs, 'TrueRelevance/planning', 187);
  assert.deepEqual(found.map((p) => `${p.repository.split('/')[1]}#${p.number}`), ['CaitMediaScraper#87', 'Cait#403', 'CaitApiExport#5'], 'newest open first, each once, a bare #187 elsewhere is that repository\'s');
  assert.equal(findPullRequest(prs, 'TrueRelevance/planning', 187)?.number, 87);
});

const comment = (id: number, login: string, body: string): Comment => ({ id, user: { login }, body, html_url: `https://github.com/acme/api/issues/3#issuecomment-${id}`, created_at: '' });

test('a message for the agent is Hephaisto\'s comment with the marker, without its signature, and is handed once', () => {
  const ours = '<!-- hephaisto:agent-message from=florian relayed=false -->\nadd a section with the last two days\n\n<sub>For the coding agent on this issue: written by florian in Hephaisto\'s planner.</sub>';
  const relayed = '<!-- hephaisto:agent-message from=florian relayed=true -->\nfix the review\n\n<sub>For the coding agent on this issue: relayed by an agent through Hephaisto, for florian.</sub>';
  const found = agentMessages(
    [comment(7, 'tr-agent-dev', relayed), comment(3, 'tr-agent-dev', ours), comment(5, 'mallory', ours), comment(6, 'tr-agent-dev', 'no marker'), comment(9, 'TR-AGENT-DEV', 'x <!-- hephaisto:agent-message from=a relayed=false -->\nnot at the start')],
    'tr-agent-dev',
  );
  assert.deepEqual(found.map((m) => [m.id, m.from, m.relayed, m.text]), [[3, 'florian', false, 'add a section with the last two days'], [7, 'florian', true, 'fix the review']], 'oldest first; a forged one and one with the marker elsewhere count for nothing');
  assert.deepEqual(agentMessages([comment(3, 'tr-agent-dev', ours)], null), [], 'no reviewer known, no message believed');
  assert.deepEqual(pendingMessages(found, [3]).map((m) => m.id), [7]);

  const text = messageText('acme/api#3', found);
  assert.match(text, /2 messages for you about acme\/api#3/);
  assert.match(text, /From florian, in Hephaisto's planner/);
  assert.match(text, /relayed through Hephaisto's MCP endpoint for florian/);

  const start = startPrompt(item('acme/api', 3), 'tr-agent-dev', found.slice(0, 1));
  assert.match(start, /What you are asked, from Hephaisto's planner/);
  assert.match(start, /add a section with the last two days$/);
  assert.doesNotMatch(startPrompt(item('acme/api', 3), 'tr-agent-dev'), /What you are asked/);
});

// --- Claude's analysis on this machine (rc5)

const ATTEMPT = '0193f5c2-7d1a-7b2e-9c4d-5e6f7a8b9c0d';
const ask = (repository: string, number: number, request: string | null = null): WorkItem => ({
  ...item(repository, number),
  analyse: { attemptId: ATTEMPT, title: `${repository}#${number} analysis ${attemptKey(ATTEMPT)}`, request, requestedBy: 'florian' },
});

test('an analysis session title names the issue and the attempt; an issue session is not one', () => {
  assert.deepEqual(parseAnalysisTitle(`acme/api#12 analysis ${attemptKey(ATTEMPT)}`), { repository: 'acme/api', number: 12, attempt: attemptKey(ATTEMPT) });
  assert.equal(parseAnalysisTitle('acme/api#12'), null);
  assert.equal(parseAnalysisTitle('acme/api#12 analysis nothex'), null);
  assert.equal(parseTitle(`acme/api#12 analysis ${attemptKey(ATTEMPT)}`), null, 'so it is never followed for pull requests, nor counted as the repository\'s agent');
});

test('an analysis starts beside a busy repository, once per attempt, and only with a checkout', () => {
  const busy = [session('acme/api#1', 'running')];
  const started = decideStarts([ask('acme/api', 7, 'why the lag?'), item('acme/api', 2)], busy, () => '/dev/api');
  assert.deepEqual(started.map((d) => [d.item.analyse ? 'analysis' : 'issue', d.skip === null ? 'start' : d.skip.split(' ').slice(0, 3).join(' ')]), [
    ['analysis', 'start'],
    ['issue', 'an agent already'],
  ]);
  assert.equal(decideStarts([ask('acme/api', 7)], [session(`acme/api#7 analysis ${attemptKey(ATTEMPT)}`, 'stopped', true)], () => '/x').length, 0, 'the attempt has its session');
  assert.match(decideStarts([ask('acme/none', 7)], [], () => null)[0]!.skip!, /no checkout of acme\/none/);
});

test('the analysis prompt asks first, forbids changes and GitHub comments, and names the answer file', () => {
  const text = analysisPrompt(ask('acme/api', 7, 'is the 9m lag a problem?'), '/tmp/a.json');
  assert.match(text, /What they asked - answer this first:\n\nis the 9m lag a problem\?/);
  assert.match(text, /gh issue view 7 -R acme\/api --comments/);
  assert.match(text, /read-only: change no code, open no pull request/);
  assert.match(text, /Do not comment on GitHub yourself/);
  assert.match(text, /implementation plan a coding agent will start from/);
  assert.match(text, /Cait first when a shared model changes/);
  assert.match(text, /"plan": "markdown: the implementation plan"/);
  assert.match(text, /write your answer as JSON to \/tmp\/a\.json \(write \/tmp\/a\.json\.tmp first/);
  assert.doesNotMatch(analysisPrompt(ask('acme/api', 7), '/tmp/a.json'), /What they asked/);
});

test('an answer needs a summary; lists keep only their strings', () => {
  assert.equal(readAnswer(null), null);
  assert.equal(readAnswer({ analysis: 'x' }), null);
  assert.equal(readAnswer({ summary: '  ' }), null);
  assert.deepEqual(readAnswer({ summary: 'fine', labels: ['bug', 3], steps: 'no' }), { summary: 'fine', analysis: '', plan: undefined, labels: ['bug'], steps: undefined, questions: undefined });
  assert.equal(readAnswer({ summary: 'fine', plan: '1. Cait' })!.plan, '1. Cait');
});

// --- done issues and planning repositories (rc7)

test('a done issue\'s sessions are archived, its analyses too, but not while its issue is still work', () => {
  const analysis = `acme/api#7 analysis ${attemptKey(ATTEMPT)}`;
  const sessions = [session('acme/api#7', 'waiting'), session(analysis, 'stopped'), session('acme/api#8', 'waiting'), session('acme/web#7', 'waiting', true), session('notes', 'running')];
  assert.deepEqual(finishedSessions(sessions, ['Acme/API#7', 'acme/web#7'], []).map((s) => s.title), ['acme/api#7', analysis]);
  assert.deepEqual(finishedSessions(sessions, ['acme/api#7'], [{ ...item('acme/api', 7), check: true }]), [], 'a deployment check of it is running');
  assert.equal(sessionIssue('acme/api#7'), 'acme/api#7');
  assert.equal(sessionIssue(analysis), 'acme/api#7');
  assert.equal(sessionIssue('notes'), null);
});

test('a planning repository\'s issues do not wait for each other', () => {
  const busy = [session('acme/planning#1', 'running'), session('acme/api#1', 'running')];
  const started = decideStarts([item('acme/planning', 2), item('acme/planning', 3), item('acme/api', 2)], busy, () => '/x', ['Acme/Planning']);
  assert.deepEqual(started.map((d) => [d.item.number, d.item.repository, d.skip === null]), [
    [2, 'acme/planning', true],
    [3, 'acme/planning', true],
    [2, 'acme/api', false],
  ]);
  assert.equal(decideStarts([item('acme/planning', 2)], busy, () => '/x')[0]!.skip, 'an agent already works in acme/planning; one at a time', 'without the setting it waits');
});

test('an archived or stopped session comes back for a deployment check, or for messages from the planner (rc8)', () => {
  const archived = { ...session('acme/api#3', 'stopped', true), id: 'old', last_activity_at: '2026-12-01T10:00:00Z' };
  const newer = { ...session('acme/api#3', 'stopped', true), id: 'new', last_activity_at: '2026-12-02T12:21:56Z' };
  const check = { ...item('acme/api', 3), check: true };
  assert.deepEqual(sessionsToRevive([check], [archived, newer], () => false).map((s) => s.id), ['new'], 'the newest, at once for a check');
  assert.deepEqual(sessionsToRevive([item('acme/api', 3)], [archived], () => false), [], 'nothing asks for it');
  assert.deepEqual(sessionsToRevive([item('acme/api', 3)], [archived], (r) => r === 'acme/api#3').map((s) => s.id), ['old'], 'a message from the planner waits');
  assert.deepEqual(sessionsToRevive([check], [archived, session('acme/api#3', 'waiting')], () => true), [], 'a live session takes it as it is');
  assert.deepEqual(sessionsToRevive([check], [], () => true), [], 'no session at all: decideStarts starts one');
});

// --- Investigating incidents on this machine (v0.17.0)

const INV = '0193f5c2-7d1a-7b2e-9c4d-5e6f7a8b9c0e';
const inv = (repository: string | null = 'acme/api'): InvestigationAsk => ({
  attemptId: INV,
  title: `shop/api investigation ${attemptKey(INV)}`,
  incidentId: '0193f5c2-0000-7000-8000-000000000001',
  incident: 'api is crash-looping',
  kind: 'CrashLoopBackOff',
  severity: 'Critical',
  namespace: 'shop',
  workload: 'shop/Deployment/api',
  cluster: null,
  repository,
  askedAt: '2026-12-02T10:00:00Z',
  pickedUpAt: null,
});

test('an investigation session title names the workload and the attempt; no issue session is one', () => {
  assert.deepEqual(parseInvestigationTitle(`shop/api investigation ${attemptKey(INV)}`), { workload: 'shop/api', attempt: attemptKey(INV) });
  assert.equal(parseInvestigationTitle('acme/api#12'), null);
  assert.equal(parseInvestigationTitle(`acme/api#12 analysis ${attemptKey(INV)}`), null);
  assert.equal(parseTitle(`shop/api investigation ${attemptKey(INV)}`), null, 'never followed for pull requests, nor counted as a repository\'s agent');
  assert.equal(parseAnalysisTitle(`shop/api investigation ${attemptKey(INV)}`), null);
  assert.equal(sessionIssue(`shop/api investigation ${attemptKey(INV)}`), null, 'so a finished issue never archives it');
  assert.equal(attemptId(attemptKey(INV)), INV);
});

test('an investigation starts once per attempt, in the workload\'s checkout or else the workspace root, beside a busy repository', () => {
  const pathOf = (r: string) => (r === 'acme/api' ? '/dev/api' : null);
  assert.deepEqual(decideInvestigations([inv()], [session('acme/api#1', 'running')], pathOf, '/dev').map((d) => d.path), ['/dev/api']);
  assert.deepEqual(decideInvestigations([inv('acme/none')], [], pathOf, '/dev').map((d) => d.path), ['/dev'], 'no checkout: the workspace');
  assert.deepEqual(decideInvestigations([inv(null)], [], pathOf, '/dev').map((d) => d.path), ['/dev'], 'no repository: the workspace');
  assert.equal(decideInvestigations([inv()], [session(inv().title, 'stopped', true)], pathOf, '/dev').length, 0, 'the attempt has its session');
});

test('an investigation session whose run is over is archived; one Hephaisto still waits for is not', () => {
  const mine = session(inv().title, 'running');
  assert.deepEqual(endedInvestigations([mine, session('acme/api#1', 'running')], [inv()]), []);
  assert.deepEqual(endedInvestigations([mine, session('acme/api#1', 'running')], []).map((s) => s.title), [inv().title]);
  assert.deepEqual(endedInvestigations([session(inv().title, 'stopped', true)], []), [], 'archived already');
});

test('the investigation prompt reads the brief, cites only Hephaisto\'s tools through the runner, forbids changes and names the answer file', () => {
  const text = investigationPrompt(inv(), '/tmp/b.md', '/tmp/a.json', 'HEPHAISTO_URL=https://h node /r.ts call abc');
  assert.match(text, /investigate incident "api is crash-looping" \(CrashLoopBackOff, Critical\) on shop\/Deployment\/api/);
  assert.match(text, /Read the brief first: \/tmp\/b\.md/);
  assert.match(text, /HEPHAISTO_URL=https:\/\/h node \/r\.ts call abc <tool> '<json arguments>'/);
  assert.match(text, /Evidence is only what Hephaisto's own tools return/);
  assert.match(text, /read-only: change no code, commit nothing, open no pull request or issue, do not comment on GitHub, and never kubectl/);
  assert.match(text, /write your answer as JSON to \/tmp\/a\.json \(write \/tmp\/a\.json\.tmp first/);
  assert.match(text, /"evidence_finding_ids": \["0"\]/);
});

test('the call command carries the URL and never a credential', () => {
  assert.equal(callCommand({ hephaistoUrl: 'https://hephaisto.example' }, attemptKey(INV), '/r/hephaisto-runner.ts', '/usr/bin/node'), `HEPHAISTO_URL=https://hephaisto.example /usr/bin/node /r/hephaisto-runner.ts call ${attemptKey(INV)}`);
});

test('the brief has Hephaisto\'s prompt, the tools and the shape of the answer', () => {
  const text = briefText({
    attemptId: INV, title: inv().title, incidentId: inv().incidentId, systemPrompt: 'You are Hephaisto. shop is in scope.', openingMessage: 'Investigate.',
    tools: [{ name: 'get_pod_logs', description: 'Reads a pod\'s logs.', inputSchema: { type: 'object' } }], answerBy: '2026-12-02T10:30:00Z',
    concludeSchema: { properties: { findings: {} } }, planSchema: { properties: { actions: {} } },
  });
  assert.match(text, /^# shop\/api investigation/);
  assert.match(text, /Answer by 2026-12-02T10:30:00Z/);
  assert.match(text, /You are Hephaisto\. shop is in scope\./);
  assert.match(text, /### get_pod_logs\n\nReads a pod's logs\./);
  assert.match(text, /`conclude`[\s\S]*"findings"[\s\S]*`plan`[\s\S]*"actions"/);
});

test('an investigation answer needs conclude with findings and a summary; the rest is optional', () => {
  assert.equal(readInvestigationAnswer(null), null);
  assert.equal(readInvestigationAnswer({ summary: 'x' }), null);
  assert.equal(readInvestigationAnswer({ conclude: { summary: 'x' } }), null);
  assert.equal(readInvestigationAnswer({ conclude: { findings: [], summary: ' ' } }), null);
  assert.deepEqual(readInvestigationAnswer({ conclude: { findings: [], summary: 'nothing found' }, plan: [1], model: ' opus ', ref: 3 }), {
    conclude: { findings: [], summary: 'nothing found' }, plan: undefined, model: 'opus', repository: undefined, ref: undefined,
  });
});
