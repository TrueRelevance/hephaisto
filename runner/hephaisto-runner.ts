#!/usr/bin/env node
// The Hephaisto runner (v0.16.0): lives on the developer machine that runs the coding agents and
// the development cluster, and does three things on every pass, pulling from Hephaisto - nothing
// on this machine is reachable from the cluster:
//
//   1. asks Hephaisto which issues an agent should work on (GET /api/runner/work), and starts an
//      agent-deck session for each one that has none - one agent per repository at a time;
//   2. finds each session's pull request and hands the agent every new review Hephaisto posted on
//      it, when the agent's turn is over - the reply loop between author and reviewer - and every
//      message a person sent it from the planner (a comment of Hephaisto's account with the
//      agent-message marker), once;
//   3. hands Hephaisto what an analysis session answered (POST /api/runner/analysis): a person asked
//      Claude about an issue in the planner, a session here read it with the code, the memory and
//      production's metrics and logs, and wrote its answer to a file; Hephaisto posts it (rc5);
//   4. reports the sessions back (POST /api/runner/report), which the console shows on /agents.
//
// It holds no credential of its own: Hephaisto knows it by the developer's GitHub token (`gh auth
// token`), which it checks with GitHub. Node 22.6+ runs this file as it is (type stripping); it has
// no dependencies. runner/README.md says how to configure and start it.

import { execFile } from 'node:child_process';
import { existsSync, mkdirSync, readdirSync, readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { homedir, hostname, tmpdir } from 'node:os';
import { join } from 'node:path';
import { promisify } from 'node:util';

const run = promisify(execFile);

export interface Config {
  hephaistoUrl: string;
  runner: string;
  /** The agent-deck group the runner's sessions live in; only these are its own. */
  group: string;
  /** owner/repo -> local checkout. */
  checkouts: Record<string, string>;
  /** Where a repository without an entry is looked for: <root>/<repo name>. */
  checkoutRoot: string;
  intervalSeconds: number;
  tool: string;
  /**
   * Claude's permission mode auto for the sessions it starts: the agent works without asking.
   * The checkout is always launched trusted (agent-deck -trust-folder): a checkout this machine
   * never opened in Claude asks "trust this folder?", and the launch's first message answers the
   * prompt's default, "No, exit" - the session dies at once (seen 2026-12-01).
   */
  autoMode: boolean;
  /** Decide and log, start and send nothing. */
  dryRun: boolean;
  /**
   * A Cloudflare Access service token, when Hephaisto's host sits behind Access: sent as
   * CF-Access-Client-Id / CF-Access-Client-Secret on every request. Also from the environment
   * (CF_ACCESS_CLIENT_ID, CF_ACCESS_CLIENT_SECRET). Hephaisto still checks the GitHub token behind it.
   */
  cloudflareAccess: { clientId: string; clientSecret: string } | null;
  /**
   * Repositories whose issues do not change the repository itself - a planning repository, whose
   * issues are worked on in the services' repositories (rc7). Their agents are not held to one per
   * repository. Default: TrueRelevance/planning.
   */
  sharedRepositories: string[];
}

export interface WorkItem {
  itemId: string;
  repository: string;
  number: number;
  title: string;
  url: string;
  body: string | null;
  auto: boolean;
  /** Not handed over: its merge is in production and the agent is asked to check it (#322). */
  check?: boolean;
  /** Not handed over either: a person asked Claude about it (rc5). Its session answers, implements nothing. */
  analyse?: AnalysisAsk | null;
}

/** An ask for Claude's analysis (AgentAnalysisAsk in src/Hephaisto.Agent/Agents/AgentBoard.cs). */
export interface AnalysisAsk {
  attemptId: string;
  /** The session's title: `owner/repo#n analysis <attempt, 32 hex>`. */
  title: string;
  request: string | null;
  requestedBy: string;
}

/** What an analysis session writes to its answer file, and the runner sends on. */
export interface AnalysisAnswer {
  summary: string;
  analysis: string;
  /** The implementation plan, markdown (rc6): what a coding agent starts from. */
  plan?: string;
  labels?: string[];
  steps?: string[];
  questions?: string[];
}

export interface Work {
  enabled: boolean;
  reviewer: string | null;
  label: string;
  issues: WorkItem[];
  problem: string | null;
  /** Issues of the board that are done lately (rc7): their sessions are archived. */
  finished?: string[] | null;
}

/** An issue for an agent the runner did not start one for, and why (rc7): shown on the planner's card. */
export interface QueuedReport {
  repository: string;
  number: number;
  reason: string;
}

export interface DeckSession {
  id: string;
  title: string;
  path: string;
  group: string;
  status: string;
  archived?: boolean;
  last_activity_at?: string;
}

export interface PullRequest {
  /** owner/repo the pull request is in: the issue's own, or another one that names the issue. */
  repository: string;
  number: number;
  url: string;
  state: string;
  body: string;
  headRefName: string;
  createdAt: string;
}

export interface Review {
  id: number;
  user: { login: string } | null;
  body: string;
  state: string;
  commit_id: string;
  html_url: string;
  submitted_at: string;
}

/** An issue comment, as the REST API answers it. */
export interface Comment {
  id: number;
  user: { login: string } | null;
  body: string;
  html_url: string;
  created_at: string;
}

/** A message for the agent, sent from the planner: Hephaisto's comment with the agent-message marker. */
export interface AgentMessage {
  id: number;
  from: string;
  relayed: boolean;
  text: string;
  url: string;
}

export interface OurReview {
  id: number;
  sha: string;
  verdict: string;
  round: number;
  url: string;
}

export interface SessionReport {
  id: string;
  title: string;
  status: string;
  repository: string | null;
  number: number | null;
  path: string | null;
  pullRequest: { number: number; url: string; state: string; reviews: number; lastVerdict: string | null } | null;
  reviewsHandedOn: number;
  lastActivityAt: string | null;
  note: string | null;
}

/**
 * What the runner remembers between passes: which reviews each session was handed (by session id),
 * and which messages each issue's agent was handed (by owner/repo#n, lower case: a session started
 * again for the issue is not handed them twice).
 */
export interface State {
  handed: Record<string, number[]>;
  messages?: Record<string, number[]>;
}

const CONFIG_DIR = join(homedir(), '.config', 'hephaisto-runner');

/** Where an analysis session writes its answer: <attempt id>.json. */
export const ANALYSIS_DIR = join(CONFIG_DIR, 'analysis');

// ---------------------------------------------------------------------------------------------
// Pure: the tests are tables (runner/test/runner.test.ts)

/** `owner/repo#12` -> its parts; anything else is not a session of an issue. */
export function parseTitle(title: string): { repository: string; number: number } | null {
  const m = /^([A-Za-z0-9][A-Za-z0-9-]*\/[A-Za-z0-9._-]+)#([1-9][0-9]*)$/.exec(title.trim());
  return m ? { repository: m[1]!, number: Number(m[2]) } : null;
}

/** `owner/repo#12 analysis <32 hex>` -> its parts: the session of an ask for Claude's analysis. */
export function parseAnalysisTitle(title: string): { repository: string; number: number; attempt: string } | null {
  const m = /^([A-Za-z0-9][A-Za-z0-9-]*\/[A-Za-z0-9._-]+)#([1-9][0-9]*) analysis ([0-9a-f]{32})$/.exec(title.trim());
  return m ? { repository: m[1]!, number: Number(m[2]), attempt: m[3]! } : null;
}

/** An attempt id as Hephaisto sends it (with dashes) in the form a session title holds it. */
export const attemptKey = (attemptId: string): string => attemptId.replace(/-/g, '').toLowerCase();

/** The answer file is usable: a summary at least, everything else in its place or left out. */
export function readAnswer(raw: unknown): AnalysisAnswer | null {
  if (!raw || typeof raw !== 'object') return null;
  const a = raw as Record<string, unknown>;
  const list = (v: unknown): string[] | undefined => (Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : undefined);
  if (typeof a.summary !== 'string' || !a.summary.trim()) return null;
  return {
    summary: a.summary,
    analysis: typeof a.analysis === 'string' ? a.analysis : '',
    plan: typeof a.plan === 'string' && a.plan.trim() ? a.plan : undefined,
    labels: list(a.labels),
    steps: list(a.steps),
    questions: list(a.questions),
  };
}

/**
 * Whether a pull request names the issue with a closing keyword or "Part of". A bare #n counts only
 * in the issue's own repository: in another one it is that repository's issue.
 */
export function namesIssue(pr: PullRequest, repository: string, number: number): boolean {
  const repo = repository.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const own = pr.repository.toLowerCase() === repository.toLowerCase();
  const ref = own ? `(?:${repo})?#${number}` : `${repo}#${number}`;
  return new RegExp(`\\b(?:close[sd]?|fix(?:e[sd])?|resolve[sd]?|part of)\\s+${ref}\\b`, 'i').test(pr.body ?? '');
}

/**
 * Every pull request that names the issue, the open ones first, newest first: one session can work
 * an epic through pull requests in several repositories (Cait first, then the services).
 */
export function findPullRequests(prs: PullRequest[], repository: string, number: number): PullRequest[] {
  const seen = new Set<string>();
  const named = prs.filter((p) => {
    const key = `${p.repository.toLowerCase()}#${p.number}`;
    if (seen.has(key) || !namesIssue(p, repository, number)) return false;
    seen.add(key);
    return true;
  });
  const rank = (p: PullRequest) => (p.state === 'OPEN' ? 0 : p.state === 'MERGED' ? 1 : 2);
  return named.sort((a, b) => rank(a) - rank(b) || b.createdAt.localeCompare(a.createdAt));
}

/** The one pull request to show for a session: the newest open one, else the newest merged one. */
export function findPullRequest(prs: PullRequest[], repository: string, number: number): PullRequest | null {
  return findPullRequests(prs, repository, number).find((p) => p.state === 'OPEN' || p.state === 'MERGED') ?? null;
}

const MARKER = /<!-- hephaisto:pr-review sha=([0-9a-f]{40,64}) verdict=(approve|comment|request_changes) round=([0-9]{1,3})(?: diff=[0-9a-f]{12})? -->/;

/** The reviewer's reviews, known as Hephaisto knows them: its account AND its marker. Oldest first. */
export function ourReviews(reviews: Review[], reviewer: string | null): OurReview[] {
  if (!reviewer) return [];
  return reviews
    .filter((r) => r.user?.login.toLowerCase() === reviewer.toLowerCase())
    .map((r) => ({ r, m: MARKER.exec(r.body ?? '') }))
    .filter((x) => x.m !== null)
    .map(({ r, m }) => ({ id: r.id, sha: m![1]!, verdict: m![2]!, round: Number(m![3]), url: r.html_url }))
    .sort((a, b) => a.round - b.round || a.id - b.id);
}

/** The newest review the agent was not handed yet and has to act on; an approval needs nothing of it. */
export function nextHandOff(ours: OurReview[], handed: number[]): OurReview | null {
  const last = ours.at(-1);
  if (!last || handed.includes(last.id) || last.verdict === 'approve') return null;
  return last;
}

// PlannerComment.AgentMessage in src/Hephaisto.Agent/Planner/PlannerComment.cs writes it.
const AGENT_MESSAGE = /^<!-- hephaisto:agent-message from=([^\n>]{1,64}?) relayed=(true|false) -->\n/;
const AGENT_SIGNATURE = /\n*<sub>For the coding agent on this issue: [^<]{1,200}\.<\/sub>\s*$/;

/** The messages for the agent: Hephaisto's account wrote them AND they carry the marker. Oldest first. */
export function agentMessages(comments: Comment[], reviewer: string | null): AgentMessage[] {
  if (!reviewer) return [];
  return comments
    .filter((c) => c.user?.login.toLowerCase() === reviewer.toLowerCase())
    .map((c) => ({ c, m: AGENT_MESSAGE.exec(c.body ?? '') }))
    .filter((x) => x.m !== null)
    .map(({ c, m }) => ({
      id: c.id,
      from: m![1]!,
      relayed: m![2] === 'true',
      text: c.body.slice(m![0].length).replace(AGENT_SIGNATURE, '').trim(),
      url: c.html_url,
    }))
    .sort((a, b) => a.id - b.id);
}

/** The messages the issue's agent was not handed yet. */
export function pendingMessages(messages: AgentMessage[], handed: number[]): AgentMessage[] {
  return messages.filter((m) => !handed.includes(m.id));
}

/** The words of the messages, as the agent reads them: who sent each, and a relay said to be one. */
function quoteMessages(messages: AgentMessage[]): string[] {
  return messages.flatMap((m) => [
    m.relayed ? `From an agent, relayed through Hephaisto's MCP endpoint for ${m.from} (${m.url}):` : `From ${m.from}, in Hephaisto's planner (${m.url}):`,
    '',
    m.text,
    '',
  ]);
}

/** What an agent is told when messages from the planner arrive while it works on the issue. */
export function messageText(ref: string, messages: AgentMessage[]): string {
  return [
    `${messages.length === 1 ? 'A message' : `${messages.length} messages`} for you about ${ref}, sent from Hephaisto's planner:`,
    '',
    ...quoteMessages(messages),
    'Do what it asks as part of this issue, following the same rules as before; if it is unclear, ask on the issue instead of guessing.',
  ].join('\n');
}

/** A session can take a message when its turn is over. */
export const canTakeMessage = (status: string): boolean => status === 'waiting' || status === 'idle';

/** A session still counts toward "one agent per repository" unless it stopped or broke. */
export const isBusy = (status: string): boolean => status === 'running' || status === 'waiting' || status === 'idle' || status === 'starting';

export interface StartDecision {
  item: WorkItem;
  path: string | null;
  skip: string | null;
}

/**
 * Which work items get a session now: none that has one already (by title, archived ones too -
 * a person who archived it decided), one per repository at a time, and only where there is a
 * checkout.
 */
export function decideStarts(work: WorkItem[], sessions: DeckSession[], pathOf: (repository: string) => string | null, shared: string[] = []): StartDecision[] {
  const unlimited = new Set(shared.map((r) => r.toLowerCase()));
  const has = new Set(sessions.map((s) => s.title.trim().toLowerCase()));
  const out: StartDecision[] = [];
  // An analysis reads and answers: it needs a checkout, and never waits for the repository's agent.
  for (const item of work.filter((w) => w.analyse)) {
    if (has.has(item.analyse!.title.toLowerCase())) continue;
    const path = pathOf(item.repository);
    out.push({ item, path, skip: path ? null : `no checkout of ${item.repository} on this machine, so Claude's analysis goes to the coder Job` });
  }
  work = work.filter((w) => !w.analyse);
  const busyRepos = new Set(
    sessions
      .filter((s) => !s.archived && isBusy(s.status))
      .map((s) => parseTitle(s.title)?.repository.toLowerCase())
      .filter((r): r is string => !!r),
  );
  for (const item of work) {
    const title = `${item.repository}#${item.number}`.toLowerCase();
    if (has.has(title)) continue;
    const path = pathOf(item.repository);
    if (!path) {
      out.push({ item, path: null, skip: `no checkout of ${item.repository} on this machine` });
      continue;
    }
    // A planning repository's issues are worked on elsewhere: its agents do not wait for each other.
    if (unlimited.has(item.repository.toLowerCase())) {
      out.push({ item, path, skip: null });
      continue;
    }
    if (busyRepos.has(item.repository.toLowerCase())) {
      out.push({ item, path, skip: `an agent already works in ${item.repository}; one at a time` });
      continue;
    }
    busyRepos.add(item.repository.toLowerCase());
    out.push({ item, path, skip: null });
  }
  return out;
}

/**
 * Sessions to bring back (rc8): the issue is work again and its only sessions are archived or
 * stopped - rc7 archived #194's when the merge closed it, and the startup check then reached
 * nobody, since an issue with a session (archived ones too) gets no new one. The newest is
 * unarchived and started, so the agent that made the change checks it. For a deployment check at
 * once; for any other issue only when messages from the planner wait (`waiting`), a person asking.
 */
export function sessionsToRevive(work: WorkItem[], sessions: DeckSession[], waiting: (ref: string) => boolean): DeckSession[] {
  const out: DeckSession[] = [];
  for (const item of work.filter((w) => !w.analyse)) {
    const title = `${item.repository}#${item.number}`.toLowerCase();
    const mine = sessions.filter((s) => s.title.trim().toLowerCase() === title);
    if (mine.length === 0 || mine.some((s) => !s.archived && s.status !== 'stopped')) continue;
    if (!item.check && !waiting(title)) continue;
    out.push([...mine].sort((a, b) => (b.last_activity_at ?? '').localeCompare(a.last_activity_at ?? ''))[0]!);
  }
  return out;
}

/** What a new agent is told. The issue's own text it reads from GitHub itself. */
export function startPrompt(item: WorkItem, reviewer: string | null, messages: AgentMessage[] = []): string {
  const ref = `${item.repository}#${item.number}`;
  const asked = messages.length === 0 ? [] : ['', 'What you are asked, from Hephaisto\'s planner - it comes before the issue\'s own text where they differ:', '', ...quoteMessages(messages)];
  if (item.check) {
    // A deployment check (#322): the change is merged and in production. Nothing to implement.
    return [
      `The change for GitHub issue ${ref} (${item.url}) is merged and running in production. Hephaisto asks you to check it.`,
      '',
      `Read the issue and its pull request first: gh issue view ${item.number} -R ${item.repository} --comments`,
      '',
      'This is a read-only check: change no code, open no pull request, and never kubectl, write, restart or scale anything in production.',
      'Do what the message below asks, and answer on the issue. Later checks of the same deployment come here too.',
      ...asked,
    ].join('\n').trimEnd();
  }
  return [
    `Work on GitHub issue ${ref}: ${item.url}`,
    '',
    `Read it first, with its comments: gh issue view ${item.number} -R ${item.repository} --comments`,
    '',
    'Then, following this repository\'s CLAUDE.md (and the workspace\'s, if there is one above it):',
    `1. Pull the default branch and branch from it: agent/${item.number}-<a few words>.`,
    '2. Implement what the issue asks. Keep the change to what it asks.',
    '3. Run the repository\'s tests and checks, and verify the change the way its CLAUDE.md says.',
    `4. Commit, push, and open ONE pull request, ready for review (not a draft), assigned to you, whose description says "Part of ${ref}" - never "Closes" or "Fixes": the issue is closed by a person once the deployment is checked - and what you verified.`,
    '',
    `The pull request is reviewed independently by Hephaisto${reviewer ? ` (GitHub account ${reviewer})` : ''}. When its review arrives you will be told here; answer every comment then - fix and push, or reply on the thread why not.`,
    'Never merge the pull request and never push to the default branch: a person merges.',
    'If the issue is unclear, ask on the issue (gh issue comment) and say so here, instead of guessing.',
    '',
    'If the issue has a comment "Claude\'s analysis" by Hephaisto with an "Implementation plan", start from the newest one: check it against the code, follow it where it holds,',
    'and say in the pull request\'s description where you deviated from it and why.',
    ...asked,
  ].join('\n').trimEnd();
}

/** The issue a session is for, `owner/repo#n` in lower case: an issue's own session or an analysis of it. */
export function sessionIssue(title: string): string | null {
  const issue = parseTitle(title) ?? parseAnalysisTitle(title);
  return issue ? `${issue.repository}#${issue.number}`.toLowerCase() : null;
}

/**
 * The sessions to archive because their issue is done (rc7): closed, or in the board's last
 * column. Never one whose issue is still work - a deployment check, an analysis still asked for.
 */
export function finishedSessions(sessions: DeckSession[], finished: string[], work: WorkItem[]): DeckSession[] {
  const done = new Set(finished.map((r) => r.toLowerCase()));
  const asked = new Set(work.map((w) => `${w.repository}#${w.number}`.toLowerCase()));
  return sessions.filter((s) => {
    const issue = sessionIssue(s.title);
    return !s.archived && issue !== null && done.has(issue) && !asked.has(issue);
  });
}

/** What an analysis session is told (rc5): read, investigate, answer into a file - nothing else. */
export function analysisPrompt(item: WorkItem, file: string): string {
  const ask = item.analyse!;
  const ref = `${item.repository}#${item.number}`;
  return [
    `${ask.requestedBy} asked for Claude's analysis of GitHub issue ${ref} (${item.url}) in Hephaisto's planner.`,
    ...(ask.request ? ['', 'What they asked - answer this first:', '', ask.request] : []),
    '',
    `Read the issue with its comments: gh issue view ${item.number} -R ${item.repository} --comments`,
    '',
    'Investigate it with everything this machine has: the code in the checkouts, the memory, Grafana (metrics, logs, traces) and the other MCP endpoints.',
    'Find out instead of guessing: look the numbers up, read the code that produces them, and say what you saw and where.',
    ask.request ? 'Answer what was asked.' : 'Say what the issue is, whether it is real, where it lies, and what to do about it.',
    '',
    'Then write the implementation plan a coding agent will start from when the issue is handed to one:',
    '- the repositories in order (Cait first when a shared model changes, then each service);',
    '- in each, the files and what changes in them;',
    '- the smallest option that does what is asked, and a bigger one only if it is worth naming;',
    '- risks, the tests to add or change, and how the owner verifies it locally (Tilt, the dev cluster).',
    'Read the code you name. When nothing is to be built - a question, an answer - the plan is "None needed." and one sentence why.',
    '',
    'This is read-only: change no code, open no pull request, commit nothing, and never kubectl, write, restart or scale anything in production.',
    'Do not comment on GitHub yourself: Hephaisto posts your answer on the issue as Claude\'s analysis, from its own account.',
    '',
    `When you are done, write your answer as JSON to ${file} (write ${file}.tmp first, then mv it there):`,
    '{"summary": "one or two sentences: the answer", "analysis": "markdown: what you found, with the numbers and where they come from", "plan": "markdown: the implementation plan", "labels": ["names from: gh label list -R ' +
      item.repository +
      '"], "steps": ["what to do, in order"], "questions": ["what only a person can answer"]}',
    'Links and @-mentions show as plain text on the issue, so name dashboards, queries and files in words or code spans.',
    'Then you are done: the runner hands the answer on and archives this session.',
  ].join('\n');
}

/** What an agent is told when a review of its pull request arrives. */
export function reviewMessage(pr: PullRequest, repository: string, review: OurReview, maxNote: boolean): string {
  const verdict = review.verdict === 'request_changes' ? 'changes requested' : 'remarks, none blocking';
  return [
    `Hephaisto reviewed your pull request ${pr.url} (round ${review.round}: ${verdict}): ${review.url}`,
    '',
    `Read the review and its line comments: gh pr view ${pr.number} -R ${repository} --comments, and gh api repos/${repository}/pulls/${pr.number}/comments`,
    'For each comment: fix it, or reply on its thread why not',
    `(gh api repos/${repository}/pulls/${pr.number}/comments/<comment id>/replies -f body='...').`,
    'Run the tests again, then push. A new push is reviewed again.',
    ...(maxNote ? ['', 'This was the reviewer\'s last round: after your answer a person takes over.'] : []),
  ].join('\n');
}

// ---------------------------------------------------------------------------------------------
// The edges: gh, agent-deck, Hephaisto

function expand(p: string): string {
  return p.startsWith('~/') ? join(homedir(), p.slice(2)) : p;
}

export function loadConfig(path = join(CONFIG_DIR, 'config.json')): Config {
  const raw = existsSync(path) ? (JSON.parse(readFileSync(path, 'utf8')) as Partial<Config>) : {};
  const cfg: Config = {
    hephaistoUrl: process.env.HEPHAISTO_URL ?? raw.hephaistoUrl ?? '',
    runner: raw.runner ?? hostname(),
    group: raw.group ?? 'hephaisto-agents',
    checkouts: raw.checkouts ?? {},
    checkoutRoot: raw.checkoutRoot ?? '~/dev',
    intervalSeconds: raw.intervalSeconds ?? 30,
    tool: raw.tool ?? 'claude',
    autoMode: raw.autoMode ?? true,
    dryRun: process.env.HEPHAISTO_RUNNER_DRY_RUN === '1' || (raw.dryRun ?? false),
    cloudflareAccess:
      process.env.CF_ACCESS_CLIENT_ID && process.env.CF_ACCESS_CLIENT_SECRET
        ? { clientId: process.env.CF_ACCESS_CLIENT_ID, clientSecret: process.env.CF_ACCESS_CLIENT_SECRET }
        : (raw.cloudflareAccess ?? null),
    sharedRepositories: raw.sharedRepositories ?? ['TrueRelevance/planning'],
  };
  if (!/^https?:\/\//.test(cfg.hephaistoUrl)) throw new Error(`hephaistoUrl is not set: put it in ${path} or HEPHAISTO_URL`);
  return cfg;
}

function loadState(): State {
  try {
    const state = JSON.parse(readFileSync(join(CONFIG_DIR, 'state.json'), 'utf8')) as State;
    return { handed: state.handed ?? {}, messages: state.messages ?? {} };
  } catch {
    return { handed: {}, messages: {} };
  }
}

function saveState(state: State): void {
  mkdirSync(CONFIG_DIR, { recursive: true });
  writeFileSync(join(CONFIG_DIR, 'state.json'), JSON.stringify(state, null, 2));
}

/** HEPHAISTO_RUNNER_TOKEN is for a stand-in that answers any token; otherwise the account gh is signed in as. */
async function ghToken(): Promise<string> {
  if (process.env.HEPHAISTO_RUNNER_TOKEN) return process.env.HEPHAISTO_RUNNER_TOKEN;
  const { stdout } = await run('gh', ['auth', 'token']);
  return stdout.trim();
}

async function hephaisto<T>(cfg: Config, token: string, method: string, path: string, body?: unknown): Promise<T | null> {
  const res = await fetch(new URL(path, cfg.hephaistoUrl), {
    method,
    headers: {
      authorization: `Bearer ${token}`,
      'content-type': 'application/json',
      accept: 'application/json',
      ...(cfg.cloudflareAccess ? { 'cf-access-client-id': cfg.cloudflareAccess.clientId, 'cf-access-client-secret': cfg.cloudflareAccess.clientSecret } : {}),
    },
    body: body === undefined ? undefined : JSON.stringify(body),
    signal: AbortSignal.timeout(20_000),
    // A redirect is a sign-in page in front of Hephaisto, never Hephaisto: say so instead of following it.
    redirect: 'manual',
  });
  if (res.status >= 300 && res.status < 400) {
    const where = res.headers.get('location') ?? '';
    throw new Error(
      /cloudflareaccess\.com/.test(where)
        ? `Cloudflare Access stands in front of ${cfg.hephaistoUrl}: set cloudflareAccess (a service token) in the runner's config`
        : `Hephaisto ${method} ${path} redirected to ${where.split('?')[0]}`,
    );
  }
  if (res.status === 204) return null;
  if (!res.ok) throw new Error(`Hephaisto ${method} ${path}: HTTP ${res.status} ${(await res.text()).slice(0, 200)}`);
  return (await res.json()) as T;
}

async function deckSessions(group: string): Promise<DeckSession[]> {
  const { stdout } = await run('agent-deck', ['list', '--json'], { maxBuffer: 20 * 1024 * 1024 });
  const all = JSON.parse(stdout) as DeckSession[] | { sessions: DeckSession[] };
  const list = Array.isArray(all) ? all : all.sessions;
  return list.filter((s) => s.group === group || s.group.endsWith(`/${group}`));
}

async function pullRequests(repository: string): Promise<PullRequest[]> {
  const { stdout } = await run('gh', ['pr', 'list', '-R', repository, '--state', 'all', '--limit', '50', '--json', 'number,url,state,body,headRefName,createdAt'], {
    maxBuffer: 20 * 1024 * 1024,
  });
  return (JSON.parse(stdout) as Omit<PullRequest, 'repository'>[]).map((p) => ({ ...p, repository }));
}

/** Open pull requests anywhere in the issue's organisation that mention owner/repo#n: the cross-repository ones. */
async function mentioning(repository: string, number: number): Promise<PullRequest[]> {
  const owner = repository.split('/')[0]!;
  const { stdout } = await run(
    'gh',
    ['search', 'prs', '--owner', owner, '--state', 'open', '--limit', '50', '--json', 'repository,number,url,state,body,createdAt', '--', `"${repository}#${number}"`],
    { maxBuffer: 20 * 1024 * 1024 },
  );
  type Hit = { repository: { nameWithOwner: string }; number: number; url: string; state: string; body: string; createdAt: string };
  return (JSON.parse(stdout) as Hit[]).map((h) => ({
    repository: h.repository.nameWithOwner,
    number: h.number,
    url: h.url,
    state: h.state.toUpperCase(),
    body: h.body,
    headRefName: '',
    createdAt: h.createdAt,
  }));
}

async function reviewsOf(repository: string, number: number): Promise<Review[]> {
  const { stdout } = await run('gh', ['api', `repos/${repository}/pulls/${number}/reviews?per_page=100`], { maxBuffer: 20 * 1024 * 1024 });
  return JSON.parse(stdout) as Review[];
}

async function commentsOf(repository: string, number: number): Promise<Comment[]> {
  const { stdout } = await run('gh', ['api', '--paginate', '--slurp', `repos/${repository}/issues/${number}/comments?per_page=100`], { maxBuffer: 50 * 1024 * 1024 });
  return (JSON.parse(stdout) as Comment[][]).flat();
}

/** Records messages as handed to the issue's agent. */
function markHanded(state: State, ref: string, messages: AgentMessage[]): void {
  const key = ref.toLowerCase();
  state.messages ??= {};
  state.messages[key] = [...(state.messages[key] ?? []), ...messages.map((m) => m.id)];
  saveState(state);
}

async function withMessageFile<T>(text: string, use: (file: string) => Promise<T>): Promise<T> {
  const file = join(tmpdir(), `hephaisto-runner-${process.pid}-${Date.now()}.txt`);
  writeFileSync(file, text);
  try {
    return await use(file);
  } finally {
    rmSync(file, { force: true });
  }
}

function log(msg: string): void {
  process.stdout.write(`${new Date().toISOString()} ${msg}\n`);
}

// ---------------------------------------------------------------------------------------------
// One pass

export async function pass(cfg: Config, state: State): Promise<void> {
  const token = await ghToken();
  const work = await hephaisto<Work>(cfg, token, 'GET', '/api/runner/work');
  if (!work) throw new Error('Hephaisto answered no work document');
  const problems: string[] = [];
  if (work.problem) problems.push(`Hephaisto: ${work.problem}`);

  const pathOf = (repository: string): string | null => {
    const configured = cfg.checkouts[repository];
    const p = expand(configured ?? join(cfg.checkoutRoot, repository.split('/')[1]!));
    return existsSync(join(p, '.git')) ? p : null;
  };

  let sessions = await deckSessions(cfg.group);

  // --- 0. archive the sessions of issues that are done: it frees their repository (rc7)
  const done = finishedSessions(sessions, work.finished ?? [], work.issues);
  for (const s of done) {
    log(`archiving ${s.title}: its issue is done${cfg.dryRun ? ' (dry run)' : ''}`);
    if (cfg.dryRun) continue;
    try {
      await run('agent-deck', ['session', 'archive', s.id], { timeout: 60_000 });
    } catch (e) {
      problems.push(`${s.title}: its issue is done, but the session could not be archived: ${(e as Error).message.split('\n')[0]}`);
    }
  }
  if (done.length && !cfg.dryRun) sessions = await deckSessions(cfg.group);

  // --- 0b. bring back the session of an issue that is work again: a check, or messages (rc8)
  const waiting = new Set<string>();
  for (const item of work.issues.filter((w) => !w.analyse && !w.check)) {
    const ref = `${item.repository}#${item.number}`.toLowerCase();
    const dead = sessions.filter((s) => s.title.trim().toLowerCase() === ref);
    if (dead.length === 0 || dead.some((s) => !s.archived && s.status !== 'stopped')) continue;
    try {
      if (pendingMessages(agentMessages(await commentsOf(item.repository, item.number), work.reviewer), state.messages?.[ref] ?? []).length) waiting.add(ref);
    } catch (e) {
      problems.push(`${ref}: its messages could not be read: ${(e as Error).message.split('\n')[0]}`);
    }
  }
  const revived = sessionsToRevive(work.issues, sessions, (ref) => waiting.has(ref));
  for (const s of revived) {
    log(`bringing back ${s.title}: its issue is work again${cfg.dryRun ? ' (dry run)' : ''}`);
    if (cfg.dryRun) continue;
    try {
      if (s.archived) await run('agent-deck', ['session', 'unarchive', s.id], { timeout: 60_000 });
      await run('agent-deck', ['session', 'start', s.id], { timeout: 120_000 });
    } catch (e) {
      problems.push(`${s.title}: its issue is work again, but the session could not be brought back: ${(e as Error).message.split('\n')[0]}`);
    }
  }
  if (revived.length && !cfg.dryRun) sessions = await deckSessions(cfg.group);

  // --- 1. start what has no session
  const queued: QueuedReport[] = [];
  for (const d of decideStarts(work.issues, sessions, pathOf, cfg.sharedRepositories)) {
    const ref = `${d.item.repository}#${d.item.number}`;
    if (d.skip) {
      problems.push(`${ref}: ${d.skip}`);
      if (!d.item.analyse) queued.push({ repository: d.item.repository, number: d.item.number, reason: d.skip });
      continue;
    }
    if (d.item.analyse) {
      const file = join(ANALYSIS_DIR, `${attemptKey(d.item.analyse.attemptId)}.json`);
      log(`starting Claude's analysis of ${ref} in ${d.path}${cfg.dryRun ? ' (dry run)' : ''}`);
      if (cfg.dryRun) continue;
      try {
        mkdirSync(ANALYSIS_DIR, { recursive: true });
        await withMessageFile(analysisPrompt(d.item, file), (msg) =>
          run(
            'agent-deck',
            ['launch', '-t', d.item.analyse!.title, '-g', cfg.group, '-c', cfg.tool, '-no-parent', '-trust-folder', ...(cfg.autoMode && cfg.tool === 'claude' ? ['-auto-mode'] : []), '-message-file', msg, '-q', d.path!],
            { timeout: 180_000 },
          ),
        );
      } catch (e) {
        problems.push(`${ref}: Claude's analysis could not be started: ${(e as Error).message.split('\n')[0]}`);
      }
      continue;
    }
    let asked: AgentMessage[] = [];
    try {
      asked = pendingMessages(agentMessages(await commentsOf(d.item.repository, d.item.number), work.reviewer), state.messages?.[ref.toLowerCase()] ?? []);
    } catch (e) {
      problems.push(`${ref}: its messages could not be read, so it starts without them: ${(e as Error).message.split('\n')[0]}`);
    }
    log(`starting an agent for ${ref} in ${d.path}${asked.length ? ` with ${asked.length} message(s)` : ''}${cfg.dryRun ? ' (dry run)' : ''}`);
    if (cfg.dryRun) continue;
    try {
      await withMessageFile(startPrompt(d.item, work.reviewer, asked), (file) =>
        run(
          'agent-deck',
          ['launch', '-t', ref, '-g', cfg.group, '-c', cfg.tool, '-no-parent', '-trust-folder', ...(cfg.autoMode && cfg.tool === 'claude' ? ['-auto-mode'] : []), '-message-file', file, '-q', d.path!],
          { timeout: 180_000 },
        ),
      );
      if (asked.length) markHanded(state, ref, asked);
      if (d.item.auto) await hephaisto(cfg, token, 'POST', '/api/runner/started', { itemId: d.item.itemId });
    } catch (e) {
      problems.push(`${ref}: the agent could not be started: ${(e as Error).message.split('\n')[0]}`);
      queued.push({ repository: d.item.repository, number: d.item.number, reason: `the agent could not be started (${(e as Error).message.split('\n')[0]}); the next pass tries again` });
    }
  }
  sessions = await deckSessions(cfg.group);

  // --- 2. the answers analysis sessions wrote: to Hephaisto, then the session is archived
  if (existsSync(ANALYSIS_DIR)) {
    for (const name of readdirSync(ANALYSIS_DIR).filter((f) => /^[0-9a-f]{32}\.json$/.test(f))) {
      const attempt = name.slice(0, 32);
      const file = join(ANALYSIS_DIR, name);
      const session = sessions.find((x) => parseAnalysisTitle(x.title)?.attempt === attempt);
      let answer: AnalysisAnswer | null = null;
      try {
        answer = readAnswer(JSON.parse(readFileSync(file, 'utf8')));
      } catch {
        answer = null;
      }
      if (!answer) {
        problems.push(`${session?.title ?? attempt}: its answer file is not usable JSON with a summary; it is kept as ${file}.bad`);
        renameSync(file, `${file}.bad`);
        continue;
      }
      if (cfg.dryRun) {
        log(`would hand the analysis ${attempt} to Hephaisto (dry run)`);
        continue;
      }
      const id = `${attempt.slice(0, 8)}-${attempt.slice(8, 12)}-${attempt.slice(12, 16)}-${attempt.slice(16, 20)}-${attempt.slice(20)}`;
      let final = true;
      try {
        await hephaisto(cfg, token, 'POST', '/api/runner/analysis', { attemptId: id, runner: cfg.runner, ...answer });
        log(`handed the analysis ${attempt} to Hephaisto, which posted it`);
      } catch (e) {
        const msg = (e as Error).message;
        // 404: nothing waits for it any more (ended, given to the Job, Hephaisto restarted); 400: it never will be taken.
        final = /HTTP (404|400)/.test(msg);
        problems.push(`${session?.title ?? attempt}: ${final ? 'Hephaisto did not take the answer' : 'the answer could not be handed on, tried again next pass'}: ${msg.split('\n')[0]}`);
      }
      if (!final) continue;
      rmSync(file, { force: true });
      if (session && !session.archived) {
        try {
          await run('agent-deck', ['session', 'archive', session.id], { timeout: 60_000 });
        } catch (e) {
          problems.push(`${session.title}: answered, but could not be archived: ${(e as Error).message.split('\n')[0]}`);
        }
      }
    }
    sessions = await deckSessions(cfg.group);
  }

  // --- 3. each session's pull request, and the reviews it has not been handed
  const prsByRepo = new Map<string, PullRequest[]>();
  const reports: SessionReport[] = [];
  for (const s of sessions.filter((x) => !x.archived)) {
    const issue = parseTitle(s.title);
    const report: SessionReport = {
      id: s.id,
      title: s.title,
      status: s.status,
      repository: issue?.repository ?? null,
      number: issue?.number ?? null,
      path: s.path,
      pullRequest: null,
      reviewsHandedOn: (state.handed[s.id] ?? []).length,
      lastActivityAt: s.last_activity_at ?? null,
      note: null,
    };
    reports.push(report);
    if (s.status === 'error') report.note = `the session ended in an error; agent-deck remove ${s.id} lets the runner start the issue again`;
    const analysis = parseAnalysisTitle(s.title);
    if (analysis) {
      report.repository = analysis.repository;
      report.number = analysis.number;
      report.note ??= `Claude's analysis, asked in the planner; it answers into ${join(ANALYSIS_DIR, `${analysis.attempt}.json`)}`;
      continue;
    }
    if (!issue) continue;
    // A message from the planner first: it is a person asking now, a review can wait a turn.
    let handed = false;
    const ref = `${issue.repository}#${issue.number}`;
    try {
      const pending = pendingMessages(agentMessages(await commentsOf(issue.repository, issue.number), work.reviewer), state.messages?.[ref.toLowerCase()] ?? []);
      if (pending.length && !canTakeMessage(s.status)) {
        report.note = `${pending.length} message(s) from the planner wait for the agent's turn to end (${s.status})`;
        handed = true;
      } else if (pending.length) {
        log(`handing ${pending.length} message(s) from the planner to ${s.title}${cfg.dryRun ? ' (dry run)' : ''}`);
        handed = true;
        if (!cfg.dryRun) {
          // Recorded even when unconfirmed, as a review is: a retry would type into the pane again.
          const sent = await withMessageFile(messageText(ref, pending), (file) =>
            run('agent-deck', ['session', 'send', '-q', '-message-file', file, s.id], { timeout: 120_000 }),
          );
          if (sent.stderr.trim()) report.note = `a message from the planner was sent, but agent-deck could not confirm it arrived: look at the session`;
          markHanded(state, ref, pending);
        }
      }
    } catch (e) {
      log(`${s.title}: its messages could not be read: ${(e as Error).message.split('\n')[0]}`);
    }
    try {
      if (!prsByRepo.has(issue.repository)) prsByRepo.set(issue.repository, await pullRequests(issue.repository));
      const prs = findPullRequests([...prsByRepo.get(issue.repository)!, ...(await mentioning(issue.repository, issue.number))], issue.repository, issue.number);
      const shown = prs.find((p) => p.state === 'OPEN' || p.state === 'MERGED');
      if (!shown) {
        report.note = 'no pull request yet';
        continue;
      }
      const open = prs.filter((p) => p.state === 'OPEN');
      if (open.length > 1) report.note = `follows ${open.length} open pull requests: ${open.map((p) => `${p.repository.split('/')[1]}#${p.number}`).join(', ')}`;

      // At most one hand-off per pass: after it the agent works, and the next one waits for its turn to end.
      for (const pr of shown.state === 'OPEN' ? open : [shown]) {
        const ours = ourReviews(await reviewsOf(pr.repository, pr.number), work.reviewer);
        if (pr === shown) report.pullRequest = { number: pr.number, url: pr.url, state: pr.state.toLowerCase(), reviews: ours.length, lastVerdict: ours.at(-1)?.verdict ?? null };
        if (pr.state !== 'OPEN' || handed) continue;
        const next = nextHandOff(ours, state.handed[s.id] ?? []);
        if (!next) continue;
        if (!canTakeMessage(s.status)) {
          report.note = `review round ${next.round} of ${pr.repository.split('/')[1]}#${pr.number} waits for the agent's turn to end (${s.status})`;
          handed = true;
          continue;
        }
        log(`handing review ${next.id} (round ${next.round}, ${next.verdict}) of ${pr.url} to ${s.title}${cfg.dryRun ? ' (dry run)' : ''}`);
        handed = true;
        if (cfg.dryRun) continue;
        // -q: silent on a confirmed delivery, one stderr line when it is unconfirmed or queued. An
        // unconfirmed one is recorded all the same and never typed again: if the pane is showing
        // something that takes keys, a retry on every pass would keep pressing them.
        const sent = await withMessageFile(reviewMessage(pr, pr.repository, next, next.round >= 3), (file) =>
          run('agent-deck', ['session', 'send', '-q', '-message-file', file, s.id], { timeout: 120_000 }),
        );
        const unconfirmed = sent.stderr.trim();
        if (unconfirmed) {
          log(`the review may not have reached ${s.title}: ${unconfirmed.split('\n')[0]}`);
          report.note = `review round ${next.round} of ${pr.repository.split('/')[1]}#${pr.number} was sent, but agent-deck could not confirm it arrived: look at the session`;
        }
        state.handed[s.id] = [...(state.handed[s.id] ?? []), next.id];
        report.reviewsHandedOn = state.handed[s.id]!.length;
        saveState(state);
      }
    } catch (e) {
      report.note = `could not be followed: ${(e as Error).message.split('\n')[0]}`;
      // in the log too: a note reaches only /agents, and a silent log hid a stalled hand-off once
      log(`${s.title}: ${report.note}`);
    }
  }

  // --- 4. report
  await hephaisto(cfg, token, 'POST', '/api/runner/report', { runner: cfg.runner, sessions: reports, problems, queued });
}

export async function main(): Promise<void> {
  const cfg = loadConfig();
  const state = loadState();
  const once = process.argv.includes('--once');
  log(`runner ${cfg.runner} -> ${cfg.hephaistoUrl}, group ${cfg.group}, every ${cfg.intervalSeconds}s${cfg.dryRun ? ', dry run' : ''}`);
  for (;;) {
    try {
      await pass(cfg, state);
    } catch (e) {
      // the next pass is the retry
      log(`pass failed: ${(e as Error).message}`);
      if (once) process.exitCode = 1;
    }
    if (once) return;
    await new Promise((r) => setTimeout(r, cfg.intervalSeconds * 1000));
  }
}

if (process.argv[1] && /hephaisto-runner\.ts$/.test(process.argv[1])) {
  void main();
}
