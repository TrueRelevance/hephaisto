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
//   4. investigates incidents on this machine (v0.17.0): for each investigation Hephaisto hands out
//      it starts a read-only session that calls the investigation's own tools through the runner
//      (`hephaisto-runner.ts call`), and hands its conclusion on (POST /api/runner/investigation) -
//      Hephaisto grounds it as it grounds a Job's, and a Job takes the incident when no session does;
//   5. reports the sessions back (POST /api/runner/report), which the console shows on /agents.
//
// It holds no credential of its own: Hephaisto knows it by the developer's GitHub token (`gh auth
// token`), which it checks with GitHub. Node 22.6+ runs this file as it is (type stripping); it has
// no dependencies. runner/README.md says how to configure and start it.

import { execFile } from 'node:child_process';
import { existsSync, mkdirSync, readdirSync, readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { homedir, hostname, tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';

const run = promisify(execFile);

export interface Config {
  hephaistoUrl: string;
  runner: string;
  /** The agent-deck group the runner's sessions live in; only these are its own. */
  group: string;
  /**
   * The agent-deck group of the owner's own sessions (rc3): the empty ones "open in Claude Code"
   * asks for. A group of their own, so none of the agents' rules reaches them - one agent per
   * repository, messages, checks, archiving - by construction, not by a rule that could slip.
   */
  ownerGroup: string;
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

/** An investigation for this machine (AgentInvestigationAsk in src/Hephaisto.Agent/Investigation/Job/RunnerInvestigations.cs). */
export interface InvestigationAsk {
  attemptId: string;
  /** The session's title: `<namespace>/<workload> investigation <attempt, 32 hex>`. */
  title: string;
  incidentId: string;
  incident: string;
  kind: string;
  severity: string;
  namespace: string;
  workload: string;
  cluster: string | null;
  /** owner/repo of the workload's code when Hephaisto maps it; else the session starts in the workspace root. */
  repository: string | null;
  askedAt: string;
  pickedUpAt: string | null;
}

/** What GET /api/runner/investigations/<attempt> answers: what a Job's request carries, without its token. */
export interface InvestigationBrief {
  attemptId: string;
  title: string;
  incidentId: string;
  systemPrompt: string;
  openingMessage: string;
  tools: { name: string; description: string; inputSchema: unknown }[];
  answerBy: string;
  concludeSchema: unknown;
  planSchema: unknown;
}

/** What an investigation session writes to its answer file: the arguments of a Job's conclude and propose_plan. */
export interface InvestigationAnswer {
  conclude: Record<string, unknown>;
  plan?: Record<string, unknown>;
  model?: string;
  repository?: string;
  ref?: string;
}

/**
 * An ask for an empty Claude Code session (rc3, AgentOpenAsk in src/Hephaisto.Agent/Agents/AgentBoard.cs):
 * the owner pressed "open in Claude Code" on an issue or an incident. The runner makes sure a
 * session titled `title` lives in the owner's group, and sends it nothing: a new one gets the ask's
 * `draft` typed into its prompt (rc8), left for the owner to finish and send.
 */
export interface OpenAsk {
  /** `owner/repo#n` or `incident <8 hex>`: what a session's title starts with. */
  identifier: string;
  /** The identifier, a space, and a short human title. */
  title: string;
  /** owner/repo whose checkout the session starts in; null: the workspace root. */
  repository: string | null;
  requestedBy: string;
  askedAt: string;
  /** Typed into a new session's prompt and not sent (rc8): which issue or incident it is about. Older Hephaistos send none. */
  draft?: string | null;
}

export interface Work {
  enabled: boolean;
  reviewer: string | null;
  label: string;
  issues: WorkItem[];
  problem: string | null;
  /** Issues of the board that are done lately (rc7): their sessions are archived. */
  finished?: string[] | null;
  /** Incidents Hephaisto investigates on this machine first (v0.17.0). */
  investigations?: InvestigationAsk[] | null;
  /**
   * Hephaisto finds sessions by their identifier, so a title may carry a human title after it
   * (rc3). An older Hephaisto matches whole titles: then the runner titles as it always did.
   */
  humanTitles?: boolean;
  /** Empty sessions the owner asked for (rc3). */
  open?: OpenAsk[] | null;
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
  created_at?: string;
}

/** A session of the owner's group, as Hephaisto shows it beside its issue or incident (rc3). */
export interface OwnedReport {
  id: string;
  title: string;
  status: string;
  path: string | null;
  archived: boolean;
  createdAt: string | null;
  lastActivityAt: string | null;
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

/** Where an investigation session reads its brief (<attempt>.brief.md) and writes its answer (<attempt>.json). */
export const INVESTIGATION_DIR = join(CONFIG_DIR, 'investigation');

// ---------------------------------------------------------------------------------------------
// Pure: the tests are tables (runner/test/runner.test.ts)

/**
 * `owner/repo#12`, or `owner/repo#12 <a short human title>` (rc3) -> its parts; anything else -
 * an analysis of the issue too - is not a session of an issue. The identifier is what counts:
 * `<repo>#<n>` followed by the end or a space, so a bare title of before rc3 is still the issue's,
 * and a renamed issue keeps its session.
 */
export function parseTitle(title: string): { repository: string; number: number } | null {
  const m = /^([A-Za-z0-9][A-Za-z0-9-]*\/[A-Za-z0-9._-]+)#([1-9][0-9]*)(?: .*)?$/.exec(title.trim());
  return m && !parseAnalysisTitle(title) ? { repository: m[1]!, number: Number(m[2]) } : null;
}

/** `owner/repo#12 analysis <32 hex>`, and a human title after it (rc3) -> its parts: the session of an ask for Claude's analysis. */
export function parseAnalysisTitle(title: string): { repository: string; number: number; attempt: string } | null {
  const m = /^([A-Za-z0-9][A-Za-z0-9-]*\/[A-Za-z0-9._-]+)#([1-9][0-9]*) analysis ([0-9a-f]{32})(?: .*)?$/.exec(title.trim());
  return m ? { repository: m[1]!, number: Number(m[2]), attempt: m[3]! } : null;
}

/** At most this many characters and words of an issue's title follow a session's identifier (rc3). */
export const SHORT_TITLE_CHARS = 40;
export const SHORT_TITLE_WORDS = 6;

/**
 * The few words of a title a person reads in agent-deck's list (rc3): letters, digits and a little
 * punctuation, the first six words that fit in 40 characters. SessionTitles.Short in
 * src/Hephaisto.Agent/Agents/SessionTitles.cs is the same rule; both tests hold the same table.
 */
export function shortTitle(title: string | null | undefined): string {
  const cleaned = (title ?? '')
    .normalize('NFC')
    .replace(/[^\p{L}\p{N} \-_.,:()/+&'#]/gu, ' ')
    .replace(/\s+/g, ' ')
    .trim();
  let out = '';
  for (const word of cleaned.split(' ').filter(Boolean).slice(0, SHORT_TITLE_WORDS)) {
    const next = out ? `${out} ${word}` : word;
    if (next.length > SHORT_TITLE_CHARS) {
      if (!out) out = word.slice(0, SHORT_TITLE_CHARS);
      break;
    }
    out = next;
  }
  return out.replace(/^[\s\-_.,:)/+&'#]+/u, '').replace(/[\s\-_.,:(/+&'#]+$/u, '');
}

/** A session's title: its identifier, a space, and the short human title - or the identifier alone. */
export function withHumanTitle(identifier: string, title: string | null | undefined): string {
  const short = shortTitle(title);
  return short ? `${identifier} ${short}` : identifier;
}

/**
 * What a session is known by, in lower case (rc3): `owner/repo#n` for an issue's, `owner/repo#n
 * analysis <attempt>` for an analysis, `incident <8 hex>` for the owner's session of an incident,
 * an investigation's whole title, else the whole title. Everything that finds a session compares
 * this - never the whole title, which carries a human title that may change.
 */
export function sessionKey(title: string): string {
  const t = title.trim();
  const analysis = parseAnalysisTitle(t);
  if (analysis) return `${analysis.repository}#${analysis.number} analysis ${analysis.attempt}`.toLowerCase();
  if (parseInvestigationTitle(t)) return t.toLowerCase();
  const issue = parseTitle(t);
  if (issue) return `${issue.repository}#${issue.number}`.toLowerCase();
  const incident = /^incident ([0-9a-f]{8})(?: .*)?$/i.exec(t);
  if (incident) return `incident ${incident[1]!.toLowerCase()}`;
  return t.toLowerCase();
}

/** An attempt id as Hephaisto sends it (with dashes) in the form a session title holds it. */
export const attemptKey = (attemptId: string): string => attemptId.replace(/-/g, '').toLowerCase();

/** The other way: 32 hex -> the id with dashes, as Hephaisto's routes take it. */
export const attemptId = (key: string): string => `${key.slice(0, 8)}-${key.slice(8, 12)}-${key.slice(12, 16)}-${key.slice(16, 20)}-${key.slice(20)}`;

/** `<namespace>/<workload> investigation <32 hex>` -> its parts: the session of an investigation (v0.17.0). */
export function parseInvestigationTitle(title: string): { workload: string; attempt: string } | null {
  const m = /^([A-Za-z0-9._-]+\/[A-Za-z0-9._-]+) investigation ([0-9a-f]{32})$/.exec(title.trim());
  return m ? { workload: m[1]!, attempt: m[2]! } : null;
}

/** The answer file is usable: conclude with findings and a summary; the plan an object or left out. */
export function readInvestigationAnswer(raw: unknown): InvestigationAnswer | null {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return null;
  const a = raw as Record<string, unknown>;
  const c = a.conclude as Record<string, unknown> | undefined;
  if (!c || typeof c !== 'object' || Array.isArray(c) || !Array.isArray(c.findings) || typeof c.summary !== 'string' || !c.summary.trim()) return null;
  const text = (v: unknown): string | undefined => (typeof v === 'string' && v.trim() ? v.trim() : undefined);
  return {
    conclude: c,
    plan: a.plan && typeof a.plan === 'object' && !Array.isArray(a.plan) ? (a.plan as Record<string, unknown>) : undefined,
    model: text(a.model),
    repository: text(a.repository),
    ref: text(a.ref),
  };
}

/**
 * Which investigations get a session now: every one that has none (by title, archived ones too). Not
 * held to one agent per repository - it reads and answers. In the workload's checkout when there is
 * one, else in the workspace root.
 */
export function decideInvestigations(asks: InvestigationAsk[], sessions: DeckSession[], pathOf: (repository: string) => string | null, workspace: string): { ask: InvestigationAsk; path: string }[] {
  const has = new Set(sessions.map((s) => s.title.trim().toLowerCase()));
  return asks.filter((a) => !has.has(a.title.trim().toLowerCase())).map((ask) => ({ ask, path: (ask.repository ? pathOf(ask.repository) : null) ?? workspace }));
}

/** Investigation sessions whose run is over (answered, given to the Job, or Hephaisto restarted): archived. */
export function endedInvestigations(sessions: DeckSession[], asks: InvestigationAsk[]): DeckSession[] {
  const open = new Set(asks.map((a) => attemptKey(a.attemptId)));
  return sessions.filter((s) => {
    const inv = parseInvestigationTitle(s.title);
    return !s.archived && inv !== null && !open.has(inv.attempt);
  });
}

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

/** Who the deployment checks come from: DeploymentTracker.Actor in src/Hephaisto.Agent/Deployments. */
export const DEPLOYMENTS_FROM = 'Hephaisto deployments';

/**
 * The messages handed on in one turn (rc7): a person's apart from the deployment checks, and first.
 * On 2026-12-07 a one-line design request for TrueRelevance/planning#204 reached its agent behind
 * six overdue checks, ~10k characters, and the agent ran the checks with a subagent per repository
 * instead. The checks wait for the next turn.
 */
export function nextMessages(pending: AgentMessage[]): AgentMessage[] {
  const people = pending.filter((m) => m.from !== DEPLOYMENTS_FROM);
  return people.length ? people : pending;
}

/**
 * What an agent is told when messages from the planner arrive while it works on the issue. A
 * person's message (rc7) is only their words and where they wrote them - the comment's link names
 * the issue - with no instructions of the runner's around it; the deployment checks keep theirs.
 */
export function messageText(ref: string, messages: AgentMessage[]): string {
  if (messages.every((m) => m.from !== DEPLOYMENTS_FROM)) {
    return messages
      .flatMap((m) => [m.relayed ? `${m.from} wrote on ${ref}, relayed by an agent through Hephaisto (${m.url}):` : `${m.from} wrote on ${ref} (${m.url}):`, '', m.text, ''])
      .join('\n')
      .trimEnd();
  }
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
  // By identifier (rc3): a session titled before rc3, or before its issue was renamed, still counts.
  const has = new Set(sessions.map((s) => sessionKey(s.title)));
  const out: StartDecision[] = [];
  // An analysis reads and answers: it needs a checkout, and never waits for the repository's agent.
  for (const item of work.filter((w) => w.analyse)) {
    if (has.has(sessionKey(item.analyse!.title))) continue;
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
 * Sessions of an issue that live in another agent-deck group (#332): the owner's "open in Claude
 * Code" session, or one a person made by hand. The runner sees only its own group, so it would
 * launch a second session - and agent-deck refuses one with the same title and path, on every
 * pass, forever. The issue's session is moved into the runner's group instead: the newest live
 * one, else the newest. An owner's session whose open ask is still pending stays where it is, or
 * the next pass would open the owner a new one.
 */
export function strays(work: WorkItem[], all: DeckSession[], group: string, pendingOpens: string[] = []): DeckSession[] {
  const inGroup = (s: DeckSession) => s.group === group || s.group.endsWith(`/${group}`);
  const has = new Set(all.filter(inGroup).map((s) => sessionKey(s.title)));
  const keep = new Set(pendingOpens.map((i) => i.trim().toLowerCase()));
  const newest = (a: DeckSession, b: DeckSession) => (b.last_activity_at ?? b.created_at ?? '').localeCompare(a.last_activity_at ?? a.created_at ?? '');
  const out: DeckSession[] = [];
  for (const item of work.filter((w) => !w.analyse)) {
    const key = `${item.repository}#${item.number}`.toLowerCase();
    if (has.has(key) || keep.has(key)) continue;
    const theirs = all.filter((s) => !inGroup(s) && sessionKey(s.title) === key).sort(newest);
    const pick = theirs.find((s) => !s.archived && !isDown(s.status)) ?? theirs[0];
    if (pick) {
      out.push(pick);
      has.add(key);
    }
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
    const mine = sessions.filter((s) => sessionKey(s.title) === title);
    if (mine.length === 0 || mine.some((s) => !s.archived && s.status !== 'stopped')) continue;
    if (!item.check && !waiting(title)) continue;
    out.push([...mine].sort((a, b) => (b.last_activity_at ?? '').localeCompare(a.last_activity_at ?? ''))[0]!);
  }
  return out;
}

/**
 * The sessions to give their human title once (rc3): live sessions of an issue that is work now,
 * still titled by the bare identifier. Archived ones are left as they are.
 */
export function renames(sessions: DeckSession[], work: WorkItem[]): { session: DeckSession; title: string }[] {
  const titles = new Map(work.filter((w) => !w.analyse).map((w) => [`${w.repository}#${w.number}`.toLowerCase(), w.title] as const));
  const out: { session: DeckSession; title: string }[] = [];
  for (const s of sessions) {
    const bare = s.title.trim();
    if (s.archived || !parseTitle(bare) || bare.includes(' ')) continue;
    const title = withHumanTitle(bare, titles.get(sessionKey(bare)));
    if (title !== bare) out.push({ session: s, title });
  }
  return out;
}

/** What the runner does for an ask of the owner's (rc3): create the session, or bring an archived or stopped one back. */
export interface OpenDecision {
  ask: OpenAsk;
  action: 'launch' | 'unarchive' | 'start';
  session: DeckSession | null;
  path: string;
}

/**
 * The owner's asks for an empty Claude Code session (rc3), against the sessions of the owner's
 * group: none when one lives already - a second one is never made; the newest archived or stopped
 * one is brought back; else a new one in the repository's checkout, or the workspace root.
 */
export function decideOpens(asks: OpenAsk[], owned: DeckSession[], pathOf: (repository: string) => string | null, workspace: string): OpenDecision[] {
  const out: OpenDecision[] = [];
  for (const ask of asks) {
    const key = ask.identifier.trim().toLowerCase();
    const mine = owned.filter((s) => sessionKey(s.title) === key).sort((a, b) => (b.last_activity_at ?? b.created_at ?? '').localeCompare(a.last_activity_at ?? a.created_at ?? ''));
    const path = (ask.repository ? pathOf(ask.repository) : null) ?? workspace;
    if (mine.some((s) => !s.archived && !isDown(s.status))) continue;
    const newest = mine[0];
    if (!newest) out.push({ ask, action: 'launch', session: null, path });
    else out.push({ ask, action: newest.archived ? 'unarchive' : 'start', session: newest, path: newest.path || path });
  }
  return out;
}

/** An ask's draft as one line (rc8): a line break would send it, and the prompt is the owner's to send. */
export function draftLine(draft: string | null | undefined): string | null {
  const line = (draft ?? '').replace(/[\r\n\t]+/g, ' ').replace(/[\u0000-\u001f\u007f]/g, '').trimStart();
  return line.trim() ? line : null;
}

/** A session that runs nothing: stopped, or ended in an error. */
export const isDown = (status: string): boolean => status === 'stopped' || status === 'error';

/** The owner's sessions as Hephaisto shows them. */
export function ownedReports(owned: DeckSession[]): OwnedReport[] {
  return owned.map((s) => ({
    id: s.id,
    title: s.title,
    status: s.status,
    path: s.path || null,
    archived: !!s.archived,
    createdAt: s.created_at ?? null,
    lastActivityAt: s.last_activity_at ?? null,
  }));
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

/**
 * What an investigation session is told (v0.17.0): read the brief, investigate read-only, cite
 * Hephaisto's own tools called through the runner, answer into a file - nothing else.
 */
export function investigationPrompt(ask: InvestigationAsk, briefFile: string, file: string, call: string): string {
  const where = `${ask.workload}${ask.cluster ? ` in cluster ${ask.cluster}` : ''}`;
  return [
    `Hephaisto asks you to investigate incident "${ask.incident}" (${ask.kind}, ${ask.severity}) on ${where}, incident id ${ask.incidentId}.`,
    `Read the brief first: ${briefFile}. It is the prompt Hephaisto's investigator gets - the environment, the runbook, what is known - and this investigation's tools.`,
    '',
    'Investigate with everything this machine has: the code in the checkouts (this directory and the workspace), the memory, Grafana and the other MCP endpoints.',
    'Find out instead of guessing, and say what you saw and where.',
    '',
    'Evidence is only what Hephaisto\'s own tools return. Call them through the runner, the arguments as one JSON object:',
    `  ${call} <tool> '<json arguments>'`,
    'Every answer starts with "[step <id>] <tool>": cite that id and an excerpt copied verbatim from that answer. Anything else - your own Grafana queries, the code, the memory - shows you where to look,',
    'and is no evidence: a citation that is not in the step it names is discarded, and a finding left without one is dropped. Prefer narrow calls with explicit time ranges.',
    '',
    'This is read-only: change no code, commit nothing, open no pull request or issue, do not comment on GitHub, and never kubectl, write, restart or scale anything in any cluster.',
    'Answer by the time the brief names: after it Hephaisto\'s Job investigates instead, and your answer is refused.',
    '',
    `When you are done, write your answer as JSON to ${file} (write ${file}.tmp first, then mv it there):`,
    '{"conclude": {"summary": "a paragraph on-call reads in ten seconds", "confidence": 0.7, "findings": [{"category": "dependency", "hypothesis": "what is wrong, the object and the mechanism", "confidence": 0.7, "primary": true,',
    '  "evidence": [{"step_id": "<the id of a tool answer>", "excerpt": "<copied verbatim from it>"}]}], "code_refs": [{"finding": 0, "path": "src/Some/File.cs", "line": 12, "end_line": 20, "note": "why here"}]},',
    ' "plan": {"summary": "what should happen, or why nothing in the cluster should", "no_action_required": true, "actions": []},',
    ' "model": "the model you are", "repository": "owner/repo you read", "ref": "the commit you read"}',
    'conclude and plan are the arguments of the conclude and propose_plan the brief describes. A plan action cites findings by their index in conclude.findings: "evidence_finding_ids": ["0"].',
    'Propose a cluster action only when one would help; a person or the policy engine decides, you execute nothing. code_refs are pointers into the code, never evidence.',
    'Then you are done: the runner hands the answer to Hephaisto and archives this session.',
  ].join('\n');
}

/** The brief as the session reads it: Hephaisto's prompt, the tools, and the shape of the answer. */
export function briefText(brief: InvestigationBrief): string {
  const json = (v: unknown): string => ['```json', JSON.stringify(v ?? null, null, 2), '```'].join('\n');
  return [
    `# ${brief.title}`,
    '',
    `Answer by ${brief.answerBy} (UTC). Incident ${brief.incidentId}.`,
    '',
    '## The prompt Hephaisto\'s investigator gets',
    '',
    brief.systemPrompt,
    '',
    brief.openingMessage,
    '',
    '## This investigation\'s tools - call them through the runner',
    '',
    ...brief.tools.flatMap((t) => [`### ${t.name}`, '', t.description, '', json(t.inputSchema), '']),
    '## Your answer: `conclude` - the arguments of the conclude call',
    '',
    json(brief.concludeSchema),
    '',
    '## Your answer: `plan` - the arguments of propose_plan (evidence_finding_ids: indexes into conclude.findings)',
    '',
    json(brief.planSchema),
    '',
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
    ownerGroup: raw.ownerGroup ?? 'hephaisto-owner',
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

async function allDeckSessions(): Promise<DeckSession[]> {
  const { stdout } = await run('agent-deck', ['list', '--json'], { maxBuffer: 20 * 1024 * 1024 });
  const all = JSON.parse(stdout) as DeckSession[] | { sessions: DeckSession[] };
  return Array.isArray(all) ? all : all.sessions;
}

async function deckSessions(group: string): Promise<DeckSession[]> {
  return (await allDeckSessions()).filter((s) => s.group === group || s.group.endsWith(`/${group}`));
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

  // --- 0a. an issue's session in another group is moved into the runner's (#332): a second one
  // could never be launched beside it
  const moved = strays(work.issues, await allDeckSessions(), cfg.group, (work.open ?? []).map((a) => a.identifier));
  for (const s of moved) {
    log(`moving ${s.title} from group ${s.group || '(root)'} into ${cfg.group}: it is the session of an issue that is work${cfg.dryRun ? ' (dry run)' : ''}`);
    if (cfg.dryRun) continue;
    try {
      await run('agent-deck', ['group', 'move', s.id, cfg.group], { timeout: 60_000 });
    } catch (e) {
      problems.push(`${s.title}: lives in group ${s.group || '(root)'} and could not be moved into ${cfg.group}: ${(e as Error).message.split('\n')[0]}`);
      log(`${s.title}: could not be moved into ${cfg.group}: ${(e as Error).message.split('\n')[0]}`);
    }
  }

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
    const dead = sessions.filter((s) => sessionKey(s.title) === ref);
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

  // --- 0c. a human title for the sessions still titled by their identifier alone (rc3), once
  if (work.humanTitles) {
    let renamed = false;
    for (const { session, title } of renames(sessions, work.issues).filter((r) => !renameTried.has(r.session.id))) {
      renameTried.add(session.id);
      log(`renaming ${session.title} to "${title}"${cfg.dryRun ? ' (dry run)' : ''}`);
      if (cfg.dryRun) continue;
      try {
        await run('agent-deck', ['session', 'set', session.id, 'title', title], { timeout: 60_000 });
        renamed = true;
      } catch (e) {
        problems.push(`${session.title}: could not be given its human title: ${(e as Error).message.split('\n')[0]}`);
      }
    }
    if (renamed) sessions = await deckSessions(cfg.group);
  }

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
      // The identifier, then a few words of the issue's title (rc3) - only for a Hephaisto that finds sessions by their identifier.
      const title = work.humanTitles ? withHumanTitle(ref, d.item.title) : ref;
      await withMessageFile(startPrompt(d.item, work.reviewer, asked), (file) =>
        run(
          'agent-deck',
          ['launch', '-t', title, '-g', cfg.group, '-c', cfg.tool, '-no-parent', '-trust-folder', ...(cfg.autoMode && cfg.tool === 'claude' ? ['-auto-mode'] : []), '-message-file', file, '-q', d.path!],
          { timeout: 180_000 },
        ),
      );
      if (asked.length) markHanded(state, ref, asked);
      if (d.item.auto) await hephaisto(cfg, token, 'POST', '/api/runner/started', { itemId: d.item.itemId });
    } catch (e) {
      // in the log too (#332): only reported, 1,127 failed starts of one issue looked like a queue
      log(`${ref}: the agent could not be started: ${(e as Error).message.split('\n')[0]}`);
      problems.push(`${ref}: the agent could not be started: ${(e as Error).message.split('\n')[0]}`);
      queued.push({ repository: d.item.repository, number: d.item.number, reason: `the agent could not be started (${(e as Error).message.split('\n')[0]}); the next pass tries again` });
    }
  }
  sessions = await deckSessions(cfg.group);

  // --- 1b. investigations (v0.17.0): a read-only session per incident Hephaisto hands out, in the
  // workload's checkout or the workspace root; sessions whose run is over are archived
  if (work.investigations) {
    for (const s of endedInvestigations(sessions, work.investigations)) {
      log(`archiving ${s.title}: Hephaisto no longer waits for it${cfg.dryRun ? ' (dry run)' : ''}`);
      if (cfg.dryRun) continue;
      try {
        await run('agent-deck', ['session', 'archive', s.id], { timeout: 60_000 });
      } catch (e) {
        problems.push(`${s.title}: its investigation is over, but the session could not be archived: ${(e as Error).message.split('\n')[0]}`);
      }
    }
    for (const { ask, path } of decideInvestigations(work.investigations, sessions, pathOf, expand(cfg.checkoutRoot))) {
      const key = attemptKey(ask.attemptId);
      const brief = join(INVESTIGATION_DIR, `${key}.brief.md`);
      log(`starting the investigation of ${ask.workload} (${ask.incident}) in ${path}${cfg.dryRun ? ' (dry run)' : ''}`);
      if (cfg.dryRun) continue;
      try {
        const b = await hephaisto<InvestigationBrief>(cfg, token, 'GET', `/api/runner/investigations/${ask.attemptId}`);
        if (!b) throw new Error('Hephaisto answered no brief');
        mkdirSync(INVESTIGATION_DIR, { recursive: true });
        writeFileSync(brief, briefText(b));
        await withMessageFile(investigationPrompt(ask, brief, join(INVESTIGATION_DIR, `${key}.json`), callCommand(cfg, key)), (msg) =>
          run(
            'agent-deck',
            ['launch', '-t', ask.title, '-g', cfg.group, '-c', cfg.tool, '-no-parent', '-trust-folder', ...(cfg.autoMode && cfg.tool === 'claude' ? ['-auto-mode'] : []), '-message-file', msg, '-q', path],
            { timeout: 180_000 },
          ),
        );
      } catch (e) {
        problems.push(`${ask.title}: the investigation could not be started, so Hephaisto's Job takes it: ${(e as Error).message.split('\n')[0]}`);
      }
    }
    sessions = await deckSessions(cfg.group);
  }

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

  // --- 2b. the answers investigation sessions wrote: to Hephaisto, which grounds them, then archived
  if (existsSync(INVESTIGATION_DIR)) {
    for (const name of readdirSync(INVESTIGATION_DIR).filter((f) => /^[0-9a-f]{32}\.json$/.test(f))) {
      const attempt = name.slice(0, 32);
      const file = join(INVESTIGATION_DIR, name);
      const session = sessions.find((x) => parseInvestigationTitle(x.title)?.attempt === attempt);
      let answer: InvestigationAnswer | null = null;
      try {
        answer = readInvestigationAnswer(JSON.parse(readFileSync(file, 'utf8')));
      } catch {
        answer = null;
      }
      if (!answer) {
        problems.push(`${session?.title ?? attempt}: its answer file is not usable JSON with conclude (findings and a summary); it is kept as ${file}.bad`);
        renameSync(file, `${file}.bad`);
        continue;
      }
      if (cfg.dryRun) {
        log(`would hand the investigation ${attempt} to Hephaisto (dry run)`);
        continue;
      }
      let final = true;
      try {
        const said = await hephaisto<{ message?: string }>(cfg, token, 'POST', '/api/runner/investigation', { attemptId: attemptId(attempt), runner: cfg.runner, ...answer });
        log(`handed the investigation ${attempt} to Hephaisto: ${said?.message ?? 'taken'}`);
      } catch (e) {
        const msg = (e as Error).message;
        // 404: nothing waits for it any more (answered, given to the Job, Hephaisto restarted); 400: it never will be taken.
        final = /HTTP (404|400)/.test(msg);
        problems.push(`${session?.title ?? attempt}: ${final ? 'Hephaisto did not take the answer' : 'the answer could not be handed on, tried again next pass'}: ${msg.split('\n')[0]}`);
      }
      if (!final) continue;
      rmSync(file, { force: true });
      rmSync(join(INVESTIGATION_DIR, `${attempt}.brief.md`), { force: true });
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
    const investigation = parseInvestigationTitle(s.title);
    if (investigation) {
      report.note ??= `Hephaisto's investigation of ${investigation.workload}, read-only; it answers into ${join(INVESTIGATION_DIR, `${investigation.attempt}.json`)}`;
      continue;
    }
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
        // A person's message alone, the deployment checks in a later turn (rc7).
        const now = nextMessages(pending);
        log(`handing ${now.length} message(s) from the planner to ${s.title}${now.length < pending.length ? `; ${pending.length - now.length} more wait for its next turn` : ''}${cfg.dryRun ? ' (dry run)' : ''}`);
        handed = true;
        if (!cfg.dryRun) {
          // Recorded even when unconfirmed, as a review is: a retry would type into the pane again.
          const sent = await withMessageFile(messageText(ref, now), (file) =>
            run('agent-deck', ['session', 'send', '-q', '-message-file', file, s.id], { timeout: 120_000 }),
          );
          if (sent.stderr.trim()) report.note = `a message from the planner was sent, but agent-deck could not confirm it arrived: look at the session`;
          markHanded(state, ref, now);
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

  // --- 3b. the owner's sessions (rc3): an empty Claude Code session for each ask - no prompt, no
  // message - in a group of their own, which nothing above touches
  let owned = await deckSessions(cfg.ownerGroup);
  const opens = decideOpens(work.open ?? [], owned, pathOf, expand(cfg.checkoutRoot));
  for (const d of opens) {
    log(`${d.action === 'launch' ? 'opening' : d.action === 'unarchive' ? 'unarchiving and starting' : 'starting'} "${d.ask.title}" for ${d.ask.requestedBy} in ${d.path}${cfg.dryRun ? ' (dry run)' : ''}`);
    if (cfg.dryRun) continue;
    try {
      if (d.action === 'launch') {
        await run('agent-deck', ['launch', '-t', d.ask.title, '-g', cfg.ownerGroup, '-c', cfg.tool, '-no-parent', '-trust-folder', ...(cfg.autoMode && cfg.tool === 'claude' ? ['-auto-mode'] : []), '-q', d.path], {
          timeout: 180_000,
        });
        // what it is about, typed into the prompt and not sent: agent-deck's launch only sends
        const draft = draftLine(d.ask.draft);
        const made = draft ? (await deckSessions(cfg.ownerGroup)).find((s) => s.title === d.ask.title && !s.archived) : undefined;
        if (draft && made) {
          try {
            await withMessageFile(draft, (msg) => run('agent-deck', ['session', 'send', made.id, '-draft', '-no-tag', '-q', '-message-file', msg], { timeout: 120_000 }));
          } catch (e) {
            log(`"${d.ask.title}" is open, but its prompt could not be filled in: ${(e as Error).message.split('\n')[0]}`);
          }
        }
      } else {
        if (d.action === 'unarchive') await run('agent-deck', ['session', 'unarchive', d.session!.id], { timeout: 60_000 });
        await run('agent-deck', ['session', 'start', d.session!.id], { timeout: 120_000 });
      }
    } catch (e) {
      problems.push(`${d.ask.title}: the owner's session could not be opened: ${(e as Error).message.split('\n')[0]}`);
    }
  }
  if (opens.length && !cfg.dryRun) owned = await deckSessions(cfg.ownerGroup);

  // --- 4. report
  await hephaisto(cfg, token, 'POST', '/api/runner/report', { runner: cfg.runner, sessions: reports, problems, queued, owned: ownedReports(owned) });
}

/** The sessions a rename was tried for in this process: a refused one is not tried on every pass. */
const renameTried = new Set<string>();

/** The command a session calls the investigation's tools with: this file, its node, the URL - never a credential. */
export function callCommand(cfg: Pick<Config, 'hephaistoUrl'>, attempt: string, script = fileURLToPath(import.meta.url), node = process.execPath): string {
  return `HEPHAISTO_URL=${cfg.hephaistoUrl} ${node} ${script} call ${attempt}`;
}

/**
 * `hephaisto-runner.ts call <attempt> <tool> [json | -]`: one of the investigation's tools, for its
 * session (v0.17.0). Prints the tool's answer - "[step <id>] <tool>" first - and fails on a refusal.
 */
export async function callTool(argv: string[]): Promise<number> {
  const [attempt, tool, raw] = argv;
  if (!attempt || !/^[0-9a-f]{32}$/.test(attempt) || !tool) {
    process.stderr.write('usage: hephaisto-runner.ts call <attempt, 32 hex> <tool> [json arguments | -]\n');
    return 2;
  }
  let args: unknown = {};
  try {
    const text = raw === '-' ? readFileSync(0, 'utf8') : (raw ?? '{}');
    args = JSON.parse(text.trim() || '{}');
  } catch (e) {
    process.stderr.write(`the arguments are not JSON: ${(e as Error).message}\n`);
    return 2;
  }
  const cfg = loadConfig();
  const res = await hephaisto<{ content?: { type: string; text: string }[]; isError?: boolean }>(cfg, await ghToken(), 'POST', `/api/runner/investigations/${attemptId(attempt)}/call`, {
    name: tool,
    arguments: args,
  });
  const text = (res?.content ?? []).map((c) => c.text).join('\n');
  process.stdout.write(`${text}\n`);
  return res?.isError ? 1 : 0;
}

export async function main(): Promise<void> {
  if (process.argv[2] === 'call') {
    try {
      process.exitCode = await callTool(process.argv.slice(3));
    } catch (e) {
      process.stderr.write(`${(e as Error).message}\n`);
      process.exitCode = 1;
    }
    return;
  }
  const cfg = loadConfig();
  const state = loadState();
  const once = process.argv.includes('--once');
  log(`runner ${cfg.runner} -> ${cfg.hephaistoUrl}, group ${cfg.group}, owner's group ${cfg.ownerGroup}, every ${cfg.intervalSeconds}s${cfg.dryRun ? ', dry run' : ''}`);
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
