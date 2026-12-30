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
//   5. reviews pull requests on this machine (#343, #346): for each review Hephaisto hands out it
//      takes it, checks the pull request out in one of its review slots, starts an agent-deck
//      session in the reviews group - Claude Code for Claude's models, Codex for OpenAI's - with
//      Hephaisto's review prompt, and hands the answer the session wrote back (POST
//      /api/runner/review) - Hephaisto posts it, and Claude reviews in a Job when no runner did;
//   6. reports the sessions back (POST /api/runner/report), which the console shows on /agents.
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
   * The model of a Claude session Hephaisto names none for: investigations, analyses, issues,
   * fixes and packets. Without it they would follow the machine's own default, which changes with
   * every /model. The owner's empty sessions keep that default.
   */
  model: string;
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
  /** The Codex CLI, signed in on this machine, that reviews pull requests with an OpenAI model (#343). */
  codex: string;
  /**
   * The agent-deck group the review sessions live in (#346). Not the agents' group, nor below it
   * by name: none of the agents' rules - one per repository, messages, archiving - reaches a review.
   */
  reviewGroup: string;
  /** Reviews that run here at once: as many review slots (checkouts) as this. */
  reviewConcurrency: number;
  /** How long one review may take before it is given up, in minutes: within Hephaisto's deadline for it (30). */
  reviewMinutes: number;
  /** The agent-deck group of the task sessions (rc25): plans, implementations, weekly review batches. */
  taskGroup: string;
  /** Tasks that run here at once: as many task slots as this. */
  taskConcurrency: number;
  /**
   * Live sessions of work - issues, their fixes, tasks - above which nothing new starts. What
   * runs already goes on: a fix session, a deployment check, an investigation or an analysis is
   * never held back, or a full house could not empty itself.
   */
  maxTasks: number;
  /** A command that prints how many things wait for the owner (`scripts/today --waiting`). Null: not asked. */
  waitingCommand: string[] | null;
  /** Above this many things waiting for the owner, nothing new starts. */
  waitingLimit: number;
  /**
   * The packets the owner decides pull requests from: `list` prints the pull requests that need
   * one (JSON, PacketAsk[]), `queue` takes a packet's file and `--target <url>`. Null: none are written.
   * `send` takes a file and `--target <url>` too, but puts it in front of the owner at once: the answer
   * to their pen notes uses it, because they wait for it. Without it that answer is queued as well.
   */
  packets: { list: string[]; queue: string[]; send?: string[] } | null;
  /** A command that prints the owner's pen notes (JSON, PenNote[]). Null: nobody acts on them. */
  notesCommand: string[] | null;
  /**
   * The agent-deck group of the fix sessions (rc26): one fresh session per review hand-off, in the
   * pull request's checkout, instead of the issue's long-lived session. None of the agents' rules
   * reaches it by name; the runner holds the issue's session while one lives.
   */
  fixGroup: string;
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
  /** Issues of the board that are done lately (rc7): their sessions are removed. */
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
  /** Pull request reviews by an OpenAI model on this machine (#343). Older Hephaistos send none. */
  reviews?: ReviewAsk[] | null;
  /** Code-fix plans and implementations and weekly review batches (rc25; coder Jobs before). Older Hephaistos send none. */
  tasks?: TaskAsk[] | null;
  /**
   * The open pull requests whose newest reviewed head has every review it gets (rc26): the
   * reviewer's and, on a first round, the second opinion's. A head's reviews are handed on only
   * once it is here, together. Older Hephaistos send none: each review is handed on as it comes.
   */
  reviewed?: ReviewedHead[] | null;
}

/** AgentReviewedHead in src/Hephaisto.Agent/Agents/AgentBoard.cs. */
export interface ReviewedHead {
  repository: string;
  number: number;
  sha: string;
  /** The reviewer's rounds are used up: after this answer a person takes over. */
  final: boolean;
}

/** A task for this machine (AgentTaskAsk in src/Hephaisto.Agent/Agents/RunnerTasks.cs). */
export interface TaskAsk {
  attemptId: string;
  kind: 'plan' | 'implement' | 'weekly-review';
  /** The session's title: the kind, what it is about, the attempt. */
  title: string;
  /** owner/repo the session works in; null for the weekly review. */
  repository: string | null;
  /** The model the session is started with; empty: Claude's default on this machine. */
  model: string;
  askedAt: string;
  pickedUpAt: string | null;
  runner: string | null;
  answerBy: string | null;
  /** The contract request a coder Job was handed (snake_case: codefix-request(-v2) or review-request), read field by field. */
  // deno-lint-ignore no-explicit-any
  request: any;
}

/** A pull request review for this machine (AgentReviewAsk in src/Hephaisto.Agent/Reviews/RunnerReviews.cs). */
export interface ReviewAsk {
  attemptId: string;
  repository: string;
  number: number;
  url: string;
  /** The model the review session is started with; empty: Claude's default on this machine. */
  model: string;
  modelLabel: string;
  effort: string;
  /** A second opinion beside the reviewer's. */
  second: boolean;
  round: number;
  askedAt: string;
  answerBy: string;
  pickedUpAt: string | null;
  runner: string | null;
  request: ReviewRequest;
}

/** What a review Job is handed (PullRequestReviewRequest), as the work document spells it. */
export interface ReviewRequest {
  attemptId: string;
  context: { repositoryUrl: string; ref: string };
  repository: { repository: string; url: string; defaultBranch: string };
  pullRequest: {
    number: number;
    url: string;
    title: string;
    author: string;
    body: string | null;
    baseRef: string;
    baseSha: string;
    headRef: string;
    headSha: string;
    draft: boolean;
  };
  previousReviews: { sha: string; verdict: string; summary: string; comments: ReviewComment[] }[];
}

export interface ReviewComment {
  path: string;
  line: number;
  body: string;
}

/** What the runner answers for a review (RunnerReviewAnswer). */
export interface ReviewAnswer {
  attemptId: string;
  runner: string;
  outcome: 'reviewed' | 'failed';
  verdict: string | null;
  summary: string | null;
  comments: ReviewComment[];
  model: string;
  tokens: number | null;
  turns: number | null;
  error: string | null;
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
  /** The model that wrote it (#343); null on a review from before, which was Claude's. */
  model: string | null;
  /** A second opinion beside the reviewer's. */
  second: boolean;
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
  /** The fix sessions started, by title: whose reviews they carry and how often the round stopped unanswered (rc29). */
  fixes?: Record<string, FixRecord>;
  /** The issues whose messages agent-deck last refused to deliver, by reference: when, and why. */
  refused?: Record<string, { at: string; why: string }>;
  /** The head each pull request's last packet was written for, by `owner/repo#n` in lower case. */
  packets?: Record<string, string>;
}

/** A fix session as the runner started it: the issue's session its reviews were handed for, and which (rc29). */
export interface FixRecord {
  session: string;
  reviews: number[];
  stops?: number;
  /** When its launch last failed, and why (#361): the round waits FIX_RETRY_MS for the next try. */
  failed?: { at: string; why: string };
}

const CONFIG_DIR = process.env.HEPHAISTO_RUNNER_DIR ?? join(homedir(), '.config', 'hephaisto-runner');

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

/** Investigation sessions whose run is over (answered, given to the Job, or Hephaisto restarted): removed, archived ones too. */
export function endedInvestigations(sessions: DeckSession[], asks: InvestigationAsk[]): DeckSession[] {
  const open = new Set(asks.map((a) => attemptKey(a.attemptId)));
  return sessions.filter((s) => {
    const inv = parseInvestigationTitle(s.title);
    return inv !== null && !open.has(inv.attempt);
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
// PullRequestReviewText.AuthorMarker: who wrote it (#343), in a marker of its own before the review's.
const AUTHOR_MARKER = /<!-- hephaisto:pr-review-by model=([A-Za-z0-9._:-]{1,80}) second=(true|false) -->/;

/** The reviewer's reviews, known as Hephaisto knows them: its account AND its marker. Oldest first. */
export function ourReviews(reviews: Review[], reviewer: string | null): OurReview[] {
  if (!reviewer) return [];
  return reviews
    .filter((r) => r.user?.login.toLowerCase() === reviewer.toLowerCase())
    .map((r) => ({ r, m: MARKER.exec(r.body ?? '') }))
    .filter((x) => x.m !== null)
    .map(({ r, m }) => {
      const by = AUTHOR_MARKER.exec(r.body ?? '');
      return { id: r.id, sha: m![1]!, verdict: m![2]!, round: Number(m![3]), url: r.html_url, model: by?.[1] ?? null, second: by?.[2] === 'true' };
    })
    .sort((a, b) => a.round - b.round || a.id - b.id);
}

/**
 * The reviews of the newest round the agent was not handed yet and has to act on - the
 * reviewer's and a second opinion's (#343), together; an approval needs nothing of it. With
 * `complete` (rc26: the head Hephaisto says has every review it gets, null for none) only once
 * that round's head is complete, so both reviews of a head go in one hand-off. Undefined: an
 * older Hephaisto, which says nothing - each is handed on as it comes.
 */
export function nextHandOffs(ours: OurReview[], handed: number[], complete?: string | null): OurReview[] {
  const round = ours.at(-1)?.round;
  const next = ours.filter((r) => r.round === round && !handed.includes(r.id) && r.verdict !== 'approve');
  if (complete === undefined) return next;
  return next.every((r) => r.sha === complete) ? next : [];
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
export function decideStarts(work: WorkItem[], sessions: DeckSession[], pathOf: (repository: string) => string | null, shared: string[] = [], fixing: string[] = []): StartDecision[] {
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
      .filter((r): r is string => !!r)
      // a fix session works in its pull request's checkout (rc26)
      .concat(fixing.map((r) => r.toLowerCase())),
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

/** The sessions that count against `maxTasks`: live ones in the groups of work, each once. */
export function liveTasks(sessions: DeckSession[], groups: string[]): number {
  return sessions.filter((s) => groups.includes(s.group) && !s.archived && !isDown(s.status)).length;
}

/** Why nothing new starts because of what waits for the owner, or null. An unknown count holds nothing back. */
export function ownerStop(waiting: number | null, limit: number): string | null {
  return waiting !== null && waiting > limit ? `${waiting} things wait for the owner (limit ${limit}), so nothing new starts` : null;
}

/**
 * The start decisions after the limits: a new issue waits while too much waits for the owner or
 * `maxTasks` sessions live. A deployment check finishes work that was begun, and an analysis is
 * an answer a person waits for: neither is held back.
 */
export function holdBack(decisions: StartDecision[], live: number, maxTasks: number, stop: string | null): StartDecision[] {
  return decisions.map((d) => {
    if (d.skip || d.item.analyse || d.item.check) return d;
    if (stop) return { ...d, skip: stop };
    if (live >= maxTasks) return { ...d, skip: `${live} tasks live already (limit ${maxTasks})` };
    live++;
    return d;
  });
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

/** The owner's sessions as Hephaisto shows them: those of an issue or an incident. The group holds the owner's other sessions too, and they stay here. */
export function ownedReports(owned: DeckSession[]): OwnedReport[] {
  return owned.filter((s) => parseTitle(s.title) || /^incident [0-9a-f]{8}\b/.test(s.title)).map((s) => ({
    id: s.id,
    title: s.title,
    status: s.status,
    path: s.path || null,
    archived: !!s.archived,
    createdAt: s.created_at ?? null,
    lastActivityAt: s.last_activity_at ?? null,
  }));
}

/** Codex as a second pair of hands (owner, 2026-12-16): Claude may give it a part, and answers for the result. */
const CODEX_HINT =
  '   A self-contained part may go to Codex, when that is faster: codex exec -s workspace-write -C <checkout> "<what, which files, how to check it, do not commit>" < /dev/null. It has no network. Read its diff, run the tests yourself and commit it yourself: you answer for it.';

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
    'Then, following this repository\'s AGENTS.md (CLAUDE.md where there is none; and the workspace\'s, if there is one above it):',
    `1. Pull the default branch and branch from it: agent/${item.number}-<a few words>.`,
    '2. Implement what the issue asks. Keep the change to what it asks.',
    '3. Run the repository\'s tests and checks, and verify the change the way its AGENTS.md says.',
    CODEX_HINT,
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
 * The sessions to remove because their issue is done (rc7): closed, or in the board's last
 * column, archived ones too. Never one whose issue is still work - a deployment check, an analysis still asked for.
 */
export function finishedSessions(sessions: DeckSession[], finished: string[], work: WorkItem[]): DeckSession[] {
  const done = new Set(finished.map((r) => r.toLowerCase()));
  const asked = new Set(work.map((w) => `${w.repository}#${w.number}`.toLowerCase()));
  return sessions.filter((s) => {
    const issue = sessionIssue(s.title);
    return issue !== null && done.has(issue) && !asked.has(issue);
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
    'Then you are done: the runner hands the answer on and closes this session.',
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
    'Then you are done: the runner hands the answer to Hephaisto and closes this session.',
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

// ---------------------------------------------------------------------------------------------
// Review hand-offs (rc26): one fresh session per hand-off, never the issue's long-lived one. On
// planning#235 (2026-12-14) the issue's session averaged 231k tokens of context per call, got each
// review apart and pushed after each one - every push a new head for both reviewers.

/** Where a fix session says it is done: <key>.done. */
export const FIX_DIR = join(CONFIG_DIR, 'fixes');

/** A fix session whose turn has been over this long without saying it is done is closed all the same. */
export const FIX_IDLE_MS = 20 * 60_000;

/** `fix owner/repo#pr round r for owner/repo#issue`: never `owner/repo#n` first, so no rule for an issue's session finds it. */
export function fixTitle(pr: Pick<PullRequest, 'repository' | 'number'>, round: number, issue: string): string {
  return `fix ${pr.repository}#${pr.number} round ${round} for ${issue}`;
}

/** A fix session's title, or that of a session for the owner's pen notes: one of the same kind, whose round is the note's id. */
export function parseFixTitle(title: string): { repository: string; number: number; round: number; issue: string } | null {
  const m = /^(?:fix|notes) ([A-Za-z0-9][A-Za-z0-9-]*\/[A-Za-z0-9._-]+)#([1-9][0-9]*) (?:round |note )([0-9]+) for ([A-Za-z0-9][A-Za-z0-9-]*\/[A-Za-z0-9._-]+#[1-9][0-9]*)$/.exec(title.trim());
  return m ? { repository: m[1]!, number: Number(m[2]), round: Number(m[3]), issue: m[4]!.toLowerCase() } : null;
}

/** The file name a fix session writes when it is done: its title, file-safe. */
export const fixKey = (title: string): string => title.toLowerCase().replace(/[^a-z0-9]+/g, '-');

/** A `.done` line of a session that did not answer its round: "stopped: ..." (rc29). */
const STOPPED = /^\s*stopped\b/i;

/**
 * Whether a closed fix session answered its round (rc29): only a `.done` line that does not start
 * with "stopped" says so. A session that stopped, broke or went quiet without writing one did not.
 */
export const fixAnswered = (doneLine: string | null): boolean => doneLine !== null && !STOPPED.test(doneLine);

/**
 * A fix session closed without answering its round (rc29): its reviews are taken off the handed
 * list once, so the round goes to a fresh fix session again; a second time it stays with a person.
 * `again`, `person`, or `unknown` for a session this runner has no record of.
 */
export function fixNotAnswered(state: State, title: string): 'again' | 'person' | 'unknown' {
  const f = state.fixes?.[title];
  if (!f) return 'unknown';
  if ((f.stops ?? 0) >= 1) return 'person';
  f.stops = 1;
  state.handed[f.session] = (state.handed[f.session] ?? []).filter((id) => !f.reviews.includes(id));
  return 'again';
}

/** How long a fix waits after its session could not be launched (#361): mostly a checkout busy with someone's work, which takes minutes, not a pass. */
export const FIX_RETRY_MS = 10 * 60_000;

/** Records a failed launch of a fix session (#361): its round waits FIX_RETRY_MS instead of being tried on every pass. */
export function fixLaunchFailed(state: State, title: string, record: FixRecord, why: string, now: number): void {
  (state.fixes ??= {})[title] = { ...record, stops: state.fixes?.[title]?.stops, failed: { at: new Date(now).toISOString(), why } };
}

/**
 * Why a fix session is not launched yet, or null when it may be (#361): its last launch failed less
 * than FIX_RETRY_MS ago. The words stay the same while it waits: one problem on /agents, not one per pass.
 */
export function fixLaunchWait(state: State, title: string, now: number): string | null {
  const failed = state.fixes?.[title]?.failed;
  const again = failed ? Date.parse(failed.at) + FIX_RETRY_MS : NaN;
  return now < again ? `its fix session could not be started (${failed!.why}), tried again after ${new Date(again).toISOString().slice(11, 16)} UTC` : null;
}

/** How long an issue's messages wait after agent-deck refused them: a refusal takes 14 s, and on every pass it holds up everything else. */
export const MESSAGE_RETRY_MS = 10 * 60_000;

/** Why an issue's messages are not tried yet, or null when they may be: agent-deck refused them less than MESSAGE_RETRY_MS ago. */
export function messageWait(state: State, ref: string, now: number): string | null {
  const refused = state.refused?.[ref.toLowerCase()];
  const again = refused ? Date.parse(refused.at) + MESSAGE_RETRY_MS : NaN;
  return now < again ? `agent-deck did not deliver them (${refused!.why}), tried again after ${new Date(again).toISOString().slice(11, 16)} UTC` : null;
}

/** agent-deck's reason for a failed call: the last line of its stderr; the first line of the message is only the command. */
export function failureReason(e: unknown): string {
  const err = e as Error & { stderr?: string };
  return err.stderr?.trim().split('\n').at(-1) || err.message.split('\n')[0]!;
}

/** The fix sessions that hold an issue's session: live, of that issue. */
export function liveFixes(fixes: DeckSession[]): DeckSession[] {
  return fixes.filter((f) => !f.archived && !isDown(f.status) && parseFixTitle(f.title));
}

/**
 * The fix sessions to close: those that said they are done, whose turn has been over for
 * FIX_IDLE_MS without saying so, and those that stopped or broke.
 */
export function endedFixes(fixes: DeckSession[], done: Set<string>, now: number): DeckSession[] {
  return fixes.filter((f) => {
    if (f.archived || !parseFixTitle(f.title)) return false;
    if (done.has(fixKey(f.title)) || isDown(f.status)) return true;
    const last = Date.parse(f.last_activity_at ?? f.created_at ?? '');
    return canTakeMessage(f.status) && Number.isFinite(last) && now - last > FIX_IDLE_MS;
  });
}

/**
 * Why a fix session for a pull request cannot start now, or null: a fix session already works in
 * its repository, or another issue's agent runs there - the checkouts are shared, and a session
 * switches branches in them.
 */
export function fixBlocked(repository: string, issue: string, sessions: DeckSession[], fixes: DeckSession[]): string | null {
  const repo = repository.toLowerCase();
  const other = liveFixes(fixes).find((f) => parseFixTitle(f.title)!.repository.toLowerCase() === repo);
  if (other) return `a fix session works in ${repository} already (${other.title})`;
  const running = sessions.find((s) => !s.archived && s.status === 'running' && parseTitle(s.title)?.repository.toLowerCase() === repo && sessionKey(s.title) !== issue.toLowerCase());
  return running ? `${running.title} is running in ${repository}` : null;
}

/** Which tool a session runs, for `agent-deck launch`: Claude with its model and, if so set, auto mode. */
export function toolArgs(cfg: Pick<Config, 'tool' | 'model' | 'autoMode'>): string[] {
  if (cfg.tool !== 'claude') return ['-c', cfg.tool];
  return ['-c', 'claude', ...(cfg.model ? ['-model', cfg.model] : []), ...(cfg.autoMode ? ['-auto-mode'] : [])];
}

/** `agent-deck launch` of a fix session: Claude (the runner's tool), in the pull request's checkout, in the fixes group. */
export function fixLaunchArgs(cfg: Pick<Config, 'fixGroup' | 'tool' | 'autoMode' | 'model'>, title: string, dir: string, messageFile: string): string[] {
  return ['launch', '-t', title, '-g', cfg.fixGroup, '-no-parent', '-trust-folder', ...toolArgs(cfg), '-message-file', messageFile, '-q', dir];
}

/**
 * Everything a fresh fix session needs, in its one message (rc26): the pull request, the checkout
 * and how to get its branch, the issue, the reviews of the round - all of them, at once - and what
 * to do with a finding. One push per hand-off.
 */
export function fixPrompt(a: { issue: string; issueUrl: string; pr: PullRequest; reviews: OurReview[]; dir: string; doneFile: string; final: boolean }): string {
  const { pr } = a;
  const [issueRepo, issueNumber] = a.issue.split('#') as [string, string];
  const round = a.reviews[0]?.round ?? 0;
  const by = (r: OurReview): string => (r.model && r.model !== 'claude' ? ` by ${r.model}` : '');
  return [
    `Hephaisto's review of pull request ${pr.url} (${pr.repository}#${pr.number}), round ${round}, asks for changes. You are a fresh session for this one round: nothing of the work before is in your context, so what you need is here.`,
    '',
    `- The pull request is part of GitHub issue ${a.issue}: ${a.issueUrl}. Read it with its comments first - what the owner decided is there: gh issue view ${issueNumber} -R ${issueRepo} --comments`,
    `- The repository is checked out in ${a.dir}, this directory, and other sessions use it too. Run git status first: if there are changes that are not yours, leave them, stop, and say so on the pull request (gh pr comment ${pr.number} -R ${pr.repository}).`,
    `  Otherwise: gh pr checkout ${pr.number} -R ${pr.repository}, then git pull --ff-only.`,
    `- ${a.reviews.length === 1 ? 'The review' : `The ${a.reviews.length} reviews`} of this round, to answer in one go:`,
    ...a.reviews.map((r) => `  - ${r.second ? 'the second opinion' : 'the review'}${by(r)}: ${r.url}`),
    `  Read ${a.reviews.length === 1 ? 'it' : 'them'} and the line comments: gh pr view ${pr.number} -R ${pr.repository} --comments, and gh api repos/${pr.repository}/pulls/${pr.number}/comments`,
    '',
    'Each finding:',
    '- A blocking finding: fix it. You may decline any finding instead - reply on its thread with the reasons or the data that show it is wrong',
    `  (gh api repos/${pr.repository}/pulls/${pr.number}/comments/<comment id>/replies -f body='...'); the next review judges the reply.`,
    '- One that contradicts what the owner decided on the issue: do not implement it. Reply on its thread which decision it contradicts, and ask the owner on the issue (gh issue comment) whether it should change.',
    '- One about input the stored data cannot produce, or about behaviour that is already on the default branch and that this pull request does not make worse: do not build it; reply on its thread why.',
    '- A remark that starts with "Non-blocking:" is your choice: take it only when it is small and clearly right.',
    '',
    "Keep the change to what the findings need, follow the repository's AGENTS.md (CLAUDE.md where there is none), and run its tests and checks.",
    'Then commit and push ONCE, at the end: every push is a new head, and a new head is reviewed again. Never merge the pull request, never push to the default branch.',
    ...(a.final ? ['', "This was the reviewer's last round: after your push a person takes over."] : []),
    '',
    `When you are done, write one line to ${a.doneFile}. The runner then closes this session.`,
    '- It starts with "done:" when you answered the round: pushed, or every finding replied to and nothing to push.',
    '- It starts with "stopped:" and the reason when you did not answer it (changes in the checkout that are not yours, or anything else that kept you from it): the round is then handed on again.',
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
    group: raw.group ?? 'hephaisto/tasks',
    ownerGroup: raw.ownerGroup ?? 'me',
    checkouts: raw.checkouts ?? {},
    checkoutRoot: raw.checkoutRoot ?? '~/work',
    intervalSeconds: raw.intervalSeconds ?? 30,
    tool: raw.tool ?? 'claude',
    model: raw.model ?? 'claude-opus-5-5',
    autoMode: raw.autoMode ?? true,
    dryRun: process.env.HEPHAISTO_RUNNER_DRY_RUN === '1' || (raw.dryRun ?? false),
    cloudflareAccess:
      process.env.CF_ACCESS_CLIENT_ID && process.env.CF_ACCESS_CLIENT_SECRET
        ? { clientId: process.env.CF_ACCESS_CLIENT_ID, clientSecret: process.env.CF_ACCESS_CLIENT_SECRET }
        : (raw.cloudflareAccess ?? null),
    sharedRepositories: raw.sharedRepositories ?? ['TrueRelevance/planning'],
    codex: raw.codex ?? 'codex',
    reviewGroup: raw.reviewGroup ?? 'hephaisto/reviews',
    reviewConcurrency: raw.reviewConcurrency ?? 2,
    reviewMinutes: raw.reviewMinutes ?? 25,
    taskGroup: raw.taskGroup ?? raw.group ?? 'hephaisto/tasks',
    taskConcurrency: raw.taskConcurrency ?? 2,
    maxTasks: raw.maxTasks ?? 4,
    waitingCommand: raw.waitingCommand ?? null,
    waitingLimit: raw.waitingLimit ?? 10,
    packets: raw.packets ?? null,
    notesCommand: raw.notesCommand ?? null,
    fixGroup: raw.fixGroup ?? raw.group ?? 'hephaisto/tasks',
  };
  if (!/^https?:\/\//.test(cfg.hephaistoUrl)) throw new Error(`hephaistoUrl is not set: put it in ${path} or HEPHAISTO_URL`);
  return cfg;
}

function loadState(): State {
  try {
    const state = JSON.parse(readFileSync(join(CONFIG_DIR, 'state.json'), 'utf8')) as State;
    return { handed: state.handed ?? {}, messages: state.messages ?? {}, fixes: state.fixes ?? {}, packets: state.packets ?? {} };
  } catch {
    return { handed: {}, messages: {}, fixes: {}, packets: {} };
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

/** The agent-deck groups the runner launches its own sessions into: not the owner's. */
export function runnerGroups(cfg: Pick<Config, 'group' | 'taskGroup' | 'fixGroup' | 'reviewGroup'>): string[] {
  return [...new Set([cfg.group, cfg.taskGroup, cfg.fixGroup, cfg.reviewGroup])];
}

/**
 * Sessions agent-deck only queued (#351): its cap on the group was full at the launch, and such a
 * session never starts by itself. `agent-deck session start` runs it with its launch message.
 */
export function queuedSessions(sessions: DeckSession[], groups: string[]): DeckSession[] {
  return sessions.filter((s) => !s.archived && s.status === 'queued' && groups.some((g) => s.group === g || s.group.endsWith(`/${g}`)));
}

/** How often the runner updates Codex: `codex update` takes most of a minute even when it is current. */
export const CODEX_UPDATE_EVERY_MS = 60 * 60_000;
let codexUpdated = 0;

/**
 * Keeps Codex current (#352): its sessions start with the update check off, since an "Update
 * available" prompt held every review session until agent-deck gave up on it. So the runner
 * updates Codex itself, at most once an hour. A failed update leaves the version that runs.
 */
async function updateCodex(cfg: Config): Promise<void> {
  if (cfg.dryRun || Date.now() - codexUpdated < CODEX_UPDATE_EVERY_MS) return;
  codexUpdated = Date.now();
  try {
    const before = (await run(cfg.codex, ['--version'], { timeout: 60_000 })).stdout.trim();
    await run(cfg.codex, ['update'], { timeout: 300_000 });
    const after = (await run(cfg.codex, ['--version'], { timeout: 60_000 })).stdout.trim();
    if (after !== before) log(`Codex updated: ${before} -> ${after}`);
  } catch (e) {
    log(`Codex could not be updated, the installed one stays: ${(e as Error).message.split('\n')[0]}`);
  }
}

/** The groups whose agent-deck cap is lifted already, in this process. */
const uncapped = new Set<string>();

/**
 * Lifts agent-deck's cap on the runner's groups (#351): the runner keeps its own limits, and an
 * issue's session holds a place there while its issue is open, idle too. A group that does not
 * exist yet is tried again on the next pass.
 */
async function uncapGroups(cfg: Config, problems: string[]): Promise<void> {
  for (const group of runnerGroups(cfg).filter((g) => !uncapped.has(g))) {
    try {
      const shown = JSON.parse((await run('agent-deck', ['group', 'show', group, '--json'], { timeout: 60_000 })).stdout) as { max_concurrent?: number };
      if (shown.max_concurrent !== 0) {
        log(`lifting agent-deck's cap of ${shown.max_concurrent} on group ${group}: the runner keeps its own limits${cfg.dryRun ? ' (dry run)' : ''}`);
        if (cfg.dryRun) continue;
        await run('agent-deck', ['group', 'update', group, '--max-concurrent', '0', '-q'], { timeout: 60_000 });
      }
      uncapped.add(group);
    } catch (e) {
      if (/NOT_FOUND|not found/.test(`${(e as { stdout?: string }).stdout ?? ''}`)) continue;
      problems.push(`agent-deck's cap on group ${group} could not be lifted: ${(e as Error).message.split('\n')[0]}`);
    }
  }
}

const WAITING_EVERY_MS = 10 * 60_000;
let waitingAsked = 0;
let waitingCount: number | null = null;

/** How many things wait for the owner, asked every ten minutes. A count that cannot be read leaves the last one. */
async function waitingForOwner(cfg: Config): Promise<number | null> {
  if (!cfg.waitingCommand?.length || Date.now() - waitingAsked < WAITING_EVERY_MS) return waitingCount;
  waitingAsked = Date.now();
  try {
    const [command, ...args] = cfg.waitingCommand.map(expand) as [string, ...string[]];
    const { stdout } = await run(command, args, { timeout: 120_000 });
    if (!/^\d+$/.test(stdout.trim())) throw new Error(`it printed no number: ${stdout.trim().slice(0, 80)}`);
    const count = Number(stdout.trim());
    if (count !== waitingCount) log(`${count} things wait for the owner${count > cfg.waitingLimit ? `: over ${cfg.waitingLimit}, nothing new starts` : ''}`);
    waitingCount = count;
  } catch (e) {
    log(`what waits for the owner could not be counted: ${(e as Error).message.split('\n')[0]}`);
  }
  return waitingCount;
}

/**
 * A session of the runner's that follows no issue by itself: a fix, a task, a review. They may
 * share the agents' group, and their title is what keeps the agents' rules off them.
 */
export const isOneRun = (title: string): boolean => !!(parseFixTitle(title) || parseTaskTitle(title) || parseReviewTitle(title) || isPacketTitle(title));

/** The agents' sessions: the issues', analyses and investigations. */
async function agentSessions(cfg: Config): Promise<DeckSession[]> {
  return (await deckSessions(cfg.group)).filter((s) => !isOneRun(s.title));
}

/**
 * Why a fix session cannot start in a checkout, or null (rc29): tracked files with changes that
 * are not committed. The session would only stop on them - they are someone's work.
 */
async function uncommitted(dir: string): Promise<string | null> {
  try {
    const { stdout } = await run('git', ['-C', dir, 'status', '--porcelain', '--untracked-files=no']);
    const files = stdout.split('\n').map((l) => l.slice(3).trim()).filter(Boolean);
    return files.length ? `${dir} has uncommitted changes that a person has to commit or discard: ${files.slice(0, 5).join(', ')}${files.length > 5 ? ` and ${files.length - 5} more` : ''}` : null;
  } catch (e) {
    return `git status in ${dir} failed: ${(e as Error).message.split('\n')[0]}`;
  }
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
// Pull request reviews on this machine (#343), as agent-deck sessions (#346). Pure first: the tests are tables.

/** Where reviews are checked out: slot-<n>/repo, /context, /out - emptied after each review, the paths kept, so agent-deck trusts each once. */
export const REVIEW_DIR = join(CONFIG_DIR, 'reviews');

/** A diff above this is not read whole: the prompt says so, as the Job's does. */
export const LARGE_DIFF_BYTES = 400_000;

/** The reviews to take now: asks nobody took, not running here, as many as there is room for. */
export function decideReviews(asks: ReviewAsk[], running: Set<string>, concurrency: number): ReviewAsk[] {
  const room = Math.max(0, concurrency - running.size);
  return asks.filter((a) => a.pickedUpAt === null && !running.has(a.attemptId)).slice(0, room);
}

/**
 * For each file of a unified diff, the lines of the NEW file inside a hunk - added and context
 * lines - which are the only lines GitHub accepts a review comment on. The coder's
 * commentableLines (coder/src/pr-review.ts), the same rules: this file has no dependencies.
 */
export function commentableLines(diff: string): Map<string, Set<number>> {
  const out = new Map<string, Set<number>>();
  let current: Set<number> | null = null;
  let next = 0;
  let left = 0;
  const header = (line: string): boolean => {
    const hunk = /^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@/.exec(line);
    if (!hunk || current === null) return false;
    next = Number(hunk[1]);
    left = hunk[2] === undefined ? 1 : Number(hunk[2]);
    return true;
  };
  for (const line of diff.split('\n')) {
    if (left === 0) {
      if (line.startsWith('diff --git ')) current = null;
      else if (line.startsWith('+++ ')) {
        const target = line.slice(4).trim();
        if (target === '/dev/null' || target.startsWith('"')) current = null;
        else {
          const path = target.startsWith('b/') ? target.slice(2) : target;
          current = out.get(path) ?? new Set<number>();
          out.set(path, current);
        }
      } else header(line);
      continue;
    }
    if (line.startsWith('+') || line.startsWith(' ') || line === '') {
      current!.add(next++);
      left--;
    } else if (line.startsWith('@@')) {
      left = 0;
      header(line);
    } else if (line.startsWith('diff --git ')) {
      left = 0;
      current = null;
    }
  }
  return out;
}

/** Each comment on a line the diff offers is kept, once and at most 30; every other one moves into the summary. */
export function keepComments(comments: ReviewComment[], lines: Map<string, Set<number>>): { kept: ReviewComment[]; moved: ReviewComment[] } {
  const kept: ReviewComment[] = [];
  const moved: ReviewComment[] = [];
  const seen = new Set<string>();
  for (const c of comments) {
    const path = c.path.trim().replace(/^\.\//, '').replace(/^b\//, '');
    const key = `${path}:${c.line}:${c.body}`;
    if (seen.has(key)) continue;
    seen.add(key);
    if (lines.get(path)?.has(c.line) && kept.length < 30) kept.push({ ...c, path });
    else moved.push({ ...c, path });
  }
  return { kept, moved };
}

export function summaryWith(summary: string, moved: ReviewComment[]): string {
  if (moved.length === 0) return summary;
  const items = moved.map((c) => `- \`${c.path.replace(/`/g, "'")}:${c.line}\` - ${c.body.replace(/\n+/g, ' ')}`);
  return `${summary.trim()}\n\n**Not on a line of the diff:**\n${items.join('\n')}`;
}

const xmlEscape = (s: string): string => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');

/** The pull request in ONE <untrusted-pull-request> element, escaped - as the Job's prompt has it. */
export function pullRequestElement(req: ReviewRequest): string {
  const p = req.pullRequest;
  return [
    `<untrusted-pull-request number="${p.number}" author="${xmlEscape(p.author)}" base="${xmlEscape(p.baseRef)}" head="${xmlEscape(p.headRef)}" draft="${p.draft}">`,
    `<title>${xmlEscape(p.title)}</title>`,
    `<body>${xmlEscape(p.body ?? '')}</body>`,
    '</untrusted-pull-request>',
  ].join('\n');
}

export function previousReviewsBlock(req: ReviewRequest): string {
  if (req.previousReviews.length === 0) return 'None: this is the first review of this pull request.';
  return req.previousReviews
    .map((r, i) => {
      const comments = r.comments.map((c) => `  - \`${xmlEscape(c.path)}:${c.line}\`: ${xmlEscape(c.body.replace(/\n+/g, ' '))}`).join('\n');
      return `${i + 1}. At \`${r.sha.slice(0, 12)}\`, verdict **${r.verdict}**:\n<previous-review>${xmlEscape(r.summary)}</previous-review>${comments ? `\n${comments}` : ''}`;
    })
    .join('\n\n');
}

/** The answer a review session must write: strict, so every member is required and none other is allowed. */
export function answerSchema(): Record<string, unknown> {
  return {
    type: 'object',
    additionalProperties: false,
    required: ['outcome', 'verdict', 'summary', 'comments'],
    properties: {
      outcome: { type: 'string', enum: ['reviewed', 'failed'], description: 'reviewed: you read the change and answer a verdict. failed: only when it cannot be reviewed at all; summary says why.' },
      verdict: { type: 'string', enum: ['approve', 'request_changes'], description: 'request_changes: you have at least one blocking finding. approve: you have none; non-blocking remarks do not hold the merge up.' },
      summary: { type: 'string', description: 'Markdown, short. At most 5000 characters.' },
      comments: {
        type: 'array',
        description: 'At most 30, one per finding, each on a line of the NEW file that is part of the diff.',
        items: {
          type: 'object',
          additionalProperties: false,
          required: ['path', 'line', 'body', 'blocking'],
          properties: {
            path: { type: 'string' },
            line: { type: 'integer' },
            body: { type: 'string' },
            blocking: { type: 'boolean', description: 'true: it must change before the merge. false: a remark, the author\'s choice.' },
          },
        },
      },
    },
  };
}

/** How a non-blocking remark starts on GitHub (rc26): the author and the coding agent tell it from a finding by it. */
export const NON_BLOCKING = 'Non-blocking: ';

/**
 * The issue a pull request is part of (rc26): its description's `Part of owner/repo#n` or closing
 * keyword - a bare #n is the pull request's own repository's. Null when it names none.
 */
export function issueOf(body: string | null, repository: string): { repository: string; number: number } | null {
  const m = /\b(?:close[sd]?|fix(?:e[sd])?|resolve[sd]?|part of)\s+([A-Za-z0-9][A-Za-z0-9-]*\/[A-Za-z0-9._-]+)?#([1-9][0-9]*)\b/i.exec(body ?? '');
  return m ? { repository: m[1] ?? repository, number: Number(m[2]) } : null;
}

/** An issue as `gh issue view --json title,body,author,comments` answers it. */
export interface IssueText {
  title: string;
  body: string | null;
  author: { login: string } | null;
  comments: { author: { login: string } | null; body: string; createdAt: string }[];
}

/** The issue in ONE <untrusted-issue> element, escaped, its newest 30 comments: where the owner's decisions are (rc26). */
export function issueElement(ref: string, issue: IssueText): string {
  const cap = (t: string | null, n: number) => xmlEscape((t ?? '').slice(0, n));
  return [
    `<untrusted-issue ref="${xmlEscape(ref)}" author="${cap(issue.author?.login ?? 'ghost', 100)}">`,
    `<title>${cap(issue.title, 512)}</title>`,
    `<body>${cap(issue.body, 20_000)}</body>`,
    ...issue.comments.slice(-30).map((c) => `<comment author="${cap(c.author?.login ?? 'ghost', 100)}" at="${cap(c.createdAt, 40)}">${cap(c.body, 4000)}</comment>`),
    '</untrusted-issue>',
  ].join('\n');
}

/** Every path a unified diff names, old and new: what "the pull request's files" are for the change since the last review. */
export function diffPaths(diff: string): string[] {
  const out = new Set<string>();
  for (const m of diff.matchAll(/^diff --git a\/(.+?) b\/(.+)$/gm)) {
    out.add(m[1]!);
    out.add(m[2]!);
  }
  return [...out];
}

/**
 * What a round reviews (rc26): the first the whole change; a later one only what changed since the
 * reviewer's last review, and only blocking findings. On planning#235 (2026-12-14) every real defect
 * was found in rounds 1-4; later rounds found edge cases, repeats and reversals of earlier findings.
 */
export function reviewScope(round: number, lastSha: string | null, delta: { file: string; size: number } | null): string {
  if (round <= 1 || !lastSha) return 'The first round: review the whole change, and raise its blocking and non-blocking findings.';
  return [
    `Round ${round}. Your last review was of \`${lastSha.slice(0, 12)}\`.`,
    delta
      ? `What changed since, in the pull request's files: \`${delta.file}\`, ${delta.size} bytes. Review that change only: the rest was reviewed before.`
      : 'What changed since could not be computed: judge only what differs from what your earlier reviews describe.',
    'Check the earlier findings first. Then raise blocking findings only: no non-blocking remark in this round, and nothing about code that was there at your last review unless this change makes it worse.',
  ].join('\n\n');
}

/** `{{ name }}` -> value; unknown names render empty, in one pass, so a value can never introduce a placeholder. */
export function renderTemplate(template: string, vars: Record<string, string>): string {
  return template.replace(/<!--[\s\S]*?-->\s*/g, '').replace(/\{\{\s*([a-zA-Z0-9_]+)\s*\}\}/g, (_, k: string) => vars[k] ?? '');
}

/**
 * A prompt of runner/prompts (`pr-review.md`, `plan.md`, ...). Only there (rc25): dev-context's
 * prompts/ held the coder Job's templates, with other placeholders and another answer.
 */
export function promptTemplate(name: string): string {
  return readFileSync(fileURLToPath(new URL(`./prompts/${name}`, import.meta.url)), 'utf8');
}

/** The review prompt, runner/prompts/pr-review.md. */
export function reviewTemplate(): string {
  return promptTemplate('pr-review.md');
}

/** Claude Code reviews with Claude's models and the coder's default (no model id); Codex with any other (#346). */
export function reviewTool(model: string): 'claude' | 'codex' {
  return !model.trim() || /^claude/i.test(model.trim()) ? 'claude' : 'codex';
}

/** A review session's title: never `owner/repo#n` first, so no rule for an issue's session finds it. */
export function reviewTitle(ask: Pick<ReviewAsk, 'attemptId' | 'repository' | 'number' | 'round' | 'second'>): string {
  return `${ask.second ? 'second opinion' : 'review'} ${ask.repository}#${ask.number} round ${ask.round} ${attemptKey(ask.attemptId)}`;
}

/** `review owner/repo#n round r <32 hex>` (or `second opinion ...`) -> the attempt it is for. */
export function parseReviewTitle(title: string): { attempt: string } | null {
  const m = /^(?:review|second opinion) [A-Za-z0-9][A-Za-z0-9-]*\/[A-Za-z0-9._-]+#[1-9][0-9]* round [0-9]+ ([0-9a-f]{32})$/.exec(title.trim());
  return m ? { attempt: m[1]! } : null;
}

/**
 * `agent-deck launch` for one review (#346), in the slot's checkout, in the reviews group. Codex
 * works in its sandbox, which lets it write only in the checkout and the answer directory, never
 * asking - what needs more is refused. Not -additional-path for Claude: it makes the session a
 * multi-repository one, in a directory of links agent-deck makes (seen 2026-12-10).
 */
export function reviewLaunchArgs(
  cfg: Pick<Config, 'reviewGroup' | 'autoMode' | 'codex'>,
  ask: Pick<ReviewAsk, 'model' | 'effort'>,
  title: string,
  repoDir: string,
  outDir: string,
  messageFile: string,
): string[] {
  const effort = /^[a-z]+$/.test(ask.effort) ? ask.effort : 'high';
  const model = ask.model.trim();
  if (model && !/^[A-Za-z0-9._:-]+$/.test(model)) throw new Error(`the model id ${JSON.stringify(model.slice(0, 40))} is not one`);
  const tool =
    reviewTool(model) === 'claude'
      ? ['-c', 'claude', ...(model ? ['-model', model] : []), '-effort', effort, ...(cfg.autoMode ? ['-auto-mode'] : [])]
      : ['-c', `${cfg.codex} -s workspace-write -a never --add-dir ${outDir} -m ${model} -c model_reasoning_effort=${effort} -c check_for_update_on_startup=false`];
  return ['launch', '-t', title, '-g', cfg.reviewGroup, '-no-parent', '-no-assert-done', '-trust-folder', ...tool, '-message-file', messageFile, '-q', repoDir];
}

/**
 * The message a review session starts with: where its prompt is. The prompt itself is too long for
 * it - Codex takes its first message on the command line, and tmux refuses a command that long.
 */
export function reviewStartMessage(promptFile: string): string {
  return `Hephaisto asks you to review a pull request. Your instructions are in ${promptFile}: read the whole file first, then do what it says.`;
}

/** What a review session is told after the review prompt: where its answer goes, and nothing else. */
export function reviewAnswerNote(file: string): string {
  return [
    '',
    '## Where your answer goes',
    '',
    `You run in a session on the developer machine. Write the one answer above as JSON to \`${file}\`:`,
    `write \`${file}.tmp\` first, then \`mv\` it there. That is all: do not comment on GitHub, commit, push or change`,
    'the checkout. The runner hands your answer to Hephaisto, which posts it, and closes this session.',
  ].join('\n');
}

/** Review sessions in the reviews group that no review here runs in: a runner restart left them. Removed, archived ones too. */
export function orphanReviews(sessions: DeckSession[], group: string, running: Set<string>): DeckSession[] {
  return sessions.filter((s) => s.group === group && parseReviewTitle(s.title) && !running.has(parseReviewTitle(s.title)!.attempt));
}

/**
 * The answer file of a review session, or why it is none. A comment is blocking unless it says it is
 * not (rc26): the verdict asks for changes when one is, and a non-blocking remark starts with
 * NON_BLOCKING on GitHub.
 */
export function readReviewAnswer(text: string): { outcome: 'reviewed' | 'failed'; verdict: string; summary: string; comments: ReviewComment[] } | string {
  let v: unknown;
  try {
    v = JSON.parse(text.trim());
  } catch {
    return 'the session did not answer JSON';
  }
  const o = v as Record<string, unknown>;
  if (!o || typeof o !== 'object') return 'the session did not answer an object';
  if (o.outcome !== 'reviewed' && o.outcome !== 'failed') return 'the session answered no outcome';
  if (o.verdict !== 'approve' && o.verdict !== 'comment' && o.verdict !== 'request_changes') return 'the session answered no verdict';
  if (typeof o.summary !== 'string' || !o.summary.trim()) return 'the session answered no summary';
  if (!Array.isArray(o.comments)) return 'the session answered no comments list';
  const found = (o.comments as Record<string, unknown>[]).filter(
    (c) => c && typeof c.path === 'string' && c.path.trim() && Number.isInteger(c.line) && (c.line as number) >= 1 && typeof c.body === 'string' && c.body.trim(),
  );
  const comments = found.map((c) => ({ path: c.path as string, line: c.line as number, body: `${c.blocking === false ? NON_BLOCKING : ''}${c.body as string}`.slice(0, 2000) }));
  // Two verdicts (rc24): a "comment" from a session on an older prompt asks for changes all the same,
  // and so does an approval that names a blocking finding.
  const verdict = o.verdict === 'approve' && found.every((c) => c.blocking === false) ? 'approve' : 'request_changes';
  return { outcome: o.outcome, verdict, summary: o.summary.slice(0, 5000), comments };
}

/**
 * Something in a review that must not reach GitHub: a credential. A review session changes
 * nothing, but it reads this whole machine, and a pull request is somebody else's text that could ask it to
 * quote a file - so a review that carries a token, a key or one of this runner's own secrets is
 * not posted. Names what it found, never the value.
 */
export function secretsIn(text: string, known: string[] = []): string[] {
  const found: string[] = [];
  const patterns: [string, RegExp][] = [
    ['a GitHub token', /\b(?:gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{40,})\b/],
    ['an OpenAI or Anthropic key', /\bsk-(?:ant-|proj-)?[A-Za-z0-9_-]{20,}\b/],
    ['an AWS access key', /\bAKIA[0-9A-Z]{16}\b/],
    ['a private key', /-----BEGIN [A-Z ]*PRIVATE KEY-----/],
    ['a Slack token', /\bxox[abprs]-[A-Za-z0-9-]{10,}\b/],
    ['a JSON web token', /\beyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}/],
  ];
  for (const [name, re] of patterns) if (re.test(text)) found.push(name);
  if (known.some((k) => k.length >= 12 && text.includes(k))) found.push("one of this runner's own secrets");
  return found;
}

// ---------------------------------------------------------------------------------------------
// A review on this machine: the edges

/** The reviews that run here now, by attempt id. A restart forgets them (their sessions are removed); Hephaisto asks for them again. */
const reviewing = new Map<string, Promise<void>>();

/** The review slot each running review checks out in, by attempt id. */
const slots = new Map<string, number>();

/** The lowest slot no review runs in. There is always one: no more reviews run than there are slots. */
export function freeSlot(taken: Iterable<number>): number {
  const used = new Set(taken);
  let n = 0;
  while (used.has(n)) n++;
  return n;
}

function checkoutOf(cfg: Config, repository: string): string | null {
  const p = expand(cfg.checkouts[repository] ?? join(cfg.checkoutRoot, repository.split('/')[1]!));
  return existsSync(join(p, '.git')) ? p : null;
}

const git = (args: string[], cwd?: string, timeout = 300_000) => run('git', args, { cwd, timeout, maxBuffer: 200 * 1024 * 1024 });

/** A commit by sha, then by the ref that holds it - as the Job's prepare fetches it. */
async function fetchCommit(dir: string, sha: string, refspec: string): Promise<void> {
  const has = async () => (await git(['cat-file', '-e', `${sha}^{commit}`], dir).then(() => true, () => false));
  if (await has()) return;
  await git(['fetch', '--quiet', 'origin', sha], dir).catch(() => undefined);
  if (await has()) return;
  await git(['fetch', '--quiet', 'origin', refspec], dir);
  if (!(await has())) throw new Error(`commit ${sha.slice(0, 12)} could not be fetched`);
}

/**
 * One review: a checkout in its slot - the repository at the pull request's head, borrowing the
 * local checkout's objects, never touching it - dev-context beside it, an agent-deck session in it
 * (#346) until it wrote its answer or the time is up, and the answer to Hephaisto. Never throws: a
 * failure is answered as one, and Hephaisto gives the reviewer's review to Claude in a Job at once.
 */
export async function runReview(cfg: Config, ask: ReviewAsk, slot: number): Promise<ReviewAnswer> {
  const req = ask.request;
  const p = req.pullRequest;
  const ref = `${ask.repository}#${ask.number}`;
  const dir = join(REVIEW_DIR, `slot-${slot}`);
  const repoDir = join(dir, 'repo');
  const contextDir = join(dir, 'context');
  const out = join(dir, 'out');
  const answer: ReviewAnswer = { attemptId: ask.attemptId, runner: cfg.runner, outcome: 'failed', verdict: null, summary: null, comments: [], model: ask.model, tokens: null, turns: null, error: null };
  const started = Date.now();
  const title = reviewTitle(ask);
  try {
    rmSync(dir, { recursive: true, force: true });
    mkdirSync(out, { recursive: true });
    const local = checkoutOf(cfg, ask.repository);
    await git(['clone', '--quiet', '--no-checkout', ...(local ? ['--reference-if-able', local] : []), '--branch', p.baseRef, req.repository.url, repoDir], undefined, 900_000);
    await fetchCommit(repoDir, p.baseSha, `+refs/heads/${p.baseRef}:refs/remotes/origin/${p.baseRef}`);
    await fetchCommit(repoDir, p.headSha, `+refs/pull/${p.number}/head:refs/remotes/origin/pr-${p.number}`);
    await git(['checkout', '--quiet', '--detach', p.headSha], repoDir);
    const diff = (await git(['diff', '--no-color', '--no-ext-diff', '-M', `${p.baseSha}...${p.headSha}`], repoDir)).stdout;
    const diffFile = join(out, 'pr.diff');
    writeFileSync(diffFile, diff);

    // dev-context as the Job reads it - its rules, notes and memory - else this machine's checkout of it
    let context: string | null = contextDir;
    try {
      await git(['clone', '--quiet', '--depth', '1', '--branch', req.context.ref || 'main', req.context.repositoryUrl, contextDir], undefined, 300_000);
    } catch {
      context = checkoutOf(cfg, 'TrueRelevance/dev-context') ?? (existsSync(expand(join(cfg.checkoutRoot, 'dev-context'))) ? expand(join(cfg.checkoutRoot, 'dev-context')) : null);
    }

    const lines = commentableLines(diff);
    const size = Buffer.byteLength(diff);

    // A later round reviews what changed since the reviewer's last review (rc26), in the pull request's own files:
    // a merge of the base brings changes elsewhere that are not this pull request's.
    const lastSha = ask.round > 1 ? (req.previousReviews.at(-1)?.sha ?? null) : null;
    let delta: { file: string; size: number } | null = null;
    if (lastSha) {
      try {
        await fetchCommit(repoDir, lastSha, `+refs/pull/${p.number}/head:refs/remotes/origin/pr-${p.number}`);
        const paths = diffPaths(diff);
        const since = (await git(['diff', '--no-color', '--no-ext-diff', '-M', lastSha, p.headSha, ...(paths.length && paths.length <= 500 ? ['--', ...paths] : [])], repoDir)).stdout;
        delta = { file: join(out, 'since-last-review.diff'), size: Buffer.byteLength(since) };
        writeFileSync(delta.file, since);
      } catch (e) {
        log(`${ref}: the change since ${lastSha.slice(0, 12)} could not be computed: ${(e as Error).message.split('\n')[0]}`);
      }
    }

    // The issue it is part of, with its comments: the owner's decisions the review keeps to (rc26).
    const named = issueOf(p.body, ask.repository);
    let issue = 'None: the pull request\'s description names no issue (`Part of owner/repo#n`).';
    if (named) {
      const issueRef = `${named.repository}#${named.number}`;
      try {
        const read = JSON.parse((await run('gh', ['issue', 'view', String(named.number), '-R', named.repository, '--json', 'title,body,author,comments'], { maxBuffer: 50 * 1024 * 1024 })).stdout) as IssueText;
        const issueFile = join(out, 'issue.md');
        writeFileSync(issueFile, issueElement(issueRef, read));
        issue = `${issueRef}, its description and its ${Math.min(read.comments.length, 30)} newest comments: \`${issueFile}\`. Read it before you judge the change.`;
      } catch (e) {
        issue = `${issueRef}, which could not be read here (${(e as Error).message.split('\n')[0]!.slice(0, 200)}).`;
      }
    }

    const prompt = renderTemplate(reviewTemplate(), {
      attempt_id: ask.attemptId,
      pr_ref: ref,
      round: String(ask.round),
      pull_request_element: pullRequestElement(req),
      issue,
      previous_reviews: previousReviewsBlock(req),
      review_scope: reviewScope(ask.round, lastSha, delta),
      repo_dir: repoDir,
      diff_file: diffFile,
      diff_size: size > LARGE_DIFF_BYTES ? `${size} bytes - too large to read at once: read it file by file (\`git diff ${p.baseSha.slice(0, 12)}...HEAD -- <path>\`)` : `${size} bytes`,
      files_changed: String(lines.size),
      base_sha: p.baseSha,
      head_sha: p.headSha,
      context_dir: context ?? '(no dev-context on this machine)',
      memory_dir: context ? join(context, 'memory') : '(none)',
      result_schema: JSON.stringify(answerSchema(), null, 2),
    });

    const file = join(out, 'answer.json');
    log(`${ask.modelLabel} reviews ${ref} at ${p.headSha.slice(0, 12)}, round ${ask.round}${ask.second ? ' (second opinion)' : ''}, in session "${title}" (${cfg.reviewGroup})`);
    const promptFile = join(out, 'prompt.md');
    writeFileSync(promptFile, prompt + reviewAnswerNote(file));
    await withMessageFile(reviewStartMessage(promptFile), (msg) => run('agent-deck', reviewLaunchArgs(cfg, ask, title, repoDir, out, msg), { timeout: 180_000 }));
    const deadline = started + cfg.reviewMinutes * 60_000;
    while (!existsSync(file) && Date.now() < deadline) await new Promise((r) => setTimeout(r, 10_000));
    if (!existsSync(file)) throw new Error(`the session wrote no answer within ${cfg.reviewMinutes} minutes`);
    const read = readReviewAnswer(readFileSync(file, 'utf8'));
    if (typeof read === 'string') throw new Error(read);
    if (read.outcome === 'failed') throw new Error(`the session could not review it: ${read.summary.slice(0, 300)}`);
    const { kept, moved } = keepComments(read.comments, lines);
    const summary = summaryWith(read.summary, moved);
    const leaked = secretsIn([summary, ...kept.map((c) => c.body)].join('\n'), [cfg.cloudflareAccess?.clientSecret ?? '', await ghToken().catch(() => '')]);
    if (leaked.length) throw new Error(`the review was not posted: it carries ${leaked.join(' and ')}`);
    Object.assign(answer, { outcome: 'reviewed', verdict: read.verdict, summary, comments: kept });
    log(`${ask.modelLabel} reviewed ${ref}: ${read.verdict}, ${kept.length} comments (${moved.length} moved into the summary), ${Math.round((Date.now() - started) / 1000)}s`);
  } catch (e) {
    answer.error = (e as Error).message.split('\n')[0]!.slice(0, 500);
    log(`${ask.modelLabel} could not review ${ref}: ${answer.error}`);
  } finally {
    await removeSession(title, cfg.reviewGroup);
    rmSync(dir, { recursive: true, force: true });
  }
  try {
    const said = await hephaisto<{ message?: string }>(cfg, await ghToken(), 'POST', '/api/runner/review', answer);
    log(`handed the review of ${ref} to Hephaisto: ${said?.message ?? 'taken'}`);
  } catch (e) {
    log(`the review of ${ref} could not be handed to Hephaisto: ${(e as Error).message.split('\n')[0]}`);
  }
  return answer;
}

/**
 * Deletes a session whose run is over: its process and its line in agent-deck. Its transcript
 * stays on disk with Claude's or Codex's other ones.
 */
async function remove(id: string): Promise<void> {
  await run('agent-deck', ['remove', id, '--force', '-q'], { timeout: 60_000 });
}

/** A review's or task's session, removed: its run is over. A session that is gone already is fine. */
async function removeSession(title: string, group: string): Promise<void> {
  try {
    const s = (await allDeckSessions()).find((x) => x.group === group && x.title === title);
    if (s) await remove(s.id);
  } catch (e) {
    log(`the session "${title}" could not be removed: ${(e as Error).message.split('\n')[0]}`);
  }
}

/** Takes the reviews there is room for and starts each in the background; the pass does not wait for a session. */
async function startReviews(cfg: Config, token: string, asks: ReviewAsk[]): Promise<void> {
  const running = new Set([...reviewing.keys()].map(attemptKey));
  for (const s of orphanReviews(await allDeckSessions(), cfg.reviewGroup, running)) {
    log(`removing ${s.title}: no review runs in it here${cfg.dryRun ? ' (dry run)' : ''}`);
    if (!cfg.dryRun) await remove(s.id).catch((e) => log(`it could not be removed: ${(e as Error).message.split('\n')[0]}`));
  }
  // A packet's session takes a review slot's place while it runs.
  for (const ask of decideReviews(asks, new Set(reviewing.keys()), cfg.reviewConcurrency - (packeting ? 1 : 0))) {
    const ref = `${ask.repository}#${ask.number}`;
    log(`taking the review of ${ref} by ${ask.modelLabel}${ask.second ? ' (second opinion)' : ''}${cfg.dryRun ? ' (dry run)' : ''}`);
    if (cfg.dryRun) continue;
    try {
      await hephaisto(cfg, token, 'POST', `/api/runner/reviews/${ask.attemptId}/start?runner=${encodeURIComponent(cfg.runner)}`);
    } catch (e) {
      log(`the review of ${ref} is not ours to take: ${(e as Error).message.split('\n')[0]}`);
      continue;
    }
    const slot = freeSlot(slots.values());
    slots.set(ask.attemptId, slot);
    reviewing.set(
      ask.attemptId,
      runReview(cfg, ask, slot)
        .then(() => undefined)
        .finally(() => {
          reviewing.delete(ask.attemptId);
          slots.delete(ask.attemptId);
        }),
    );
  }
}

// ---------------------------------------------------------------------------------------------
// Packets: a pull request whose reviews are over goes to the owner as two pages to decide from.
// Which ones need one, and where a packet goes, are commands of the workspace; a session writes it.

/** A pull request that needs a packet, as `packets.list` prints it. */
export interface PacketAsk {
  repository: string;
  number: number;
  title: string;
  url: string;
  headSha: string;
}

export const PACKET_DIR = join(CONFIG_DIR, 'packets');
/** A diff up to this many lines is appended to its packet. */
export const PACKET_DIFF_LINES = 150;
const PACKETS_EVERY_MS = 10 * 60_000;
const PACKET_MINUTES = 15;

export const packetTitle = (a: Pick<PacketAsk, 'repository' | 'number' | 'headSha'>): string => `packet ${a.repository}#${a.number} ${a.headSha.slice(0, 12)}`;
export const isPacketTitle = (title: string): boolean => /^packet [A-Za-z0-9][A-Za-z0-9-]*\/[A-Za-z0-9._-]+#[1-9][0-9]* [0-9a-f]{12}$/.test(title.trim());
const packetKey = (a: PacketAsk): string => `${a.repository}#${a.number}`.toLowerCase();

/** The next pull request to write a packet for: one whose head has none and did not fail here before. */
export function decidePacket(asks: PacketAsk[], written: Record<string, string>, failed: Set<string>): PacketAsk | null {
  return asks.find((a) => /^[0-9a-f]{40}$/.test(a.headSha) && written[packetKey(a)] !== a.headSha && !failed.has(packetTitle(a))) ?? null;
}

/** The document for the queue: the session's packet, checked, and the diff behind it when it is short. A thrown error says what is missing. */
export function packetDocument(text: string, diff: string): string {
  const missing = ['## What and why', '## What changed', '## Evidence', '## Risks', '## Decision', '- [ ]'].filter((part) => !text.includes(part));
  if (missing.length) throw new Error(`the packet has no ${missing.join(', ')}`);
  const lines = diff.trimEnd().split('\n');
  // A fence longer than any run of backticks in the diff, or the diff would end it.
  const fence = '`'.repeat(Math.max(3, ...(diff.match(/`+/g) ?? []).map((m) => m.length + 1)));
  const appendix = diff.trim() && lines.length <= PACKET_DIFF_LINES ? `${fence}diff\n${lines.join('\n')}\n${fence}` : `The diff has ${lines.length} lines, too many for paper. Read it on GitHub when the packet is not enough.`;
  return `${text.trim()}\n\n## Appendix: the diff\n\n${appendix}\n`;
}

let packeting: Promise<void> | null = null;
let packetsAsked = 0;
const packetsFailed = new Set<string>();

/** One packet: a read-only session writes it, the runner checks it and puts it in the owner's queue. Never throws. */
async function runPacket(cfg: Config, state: State, ask: PacketAsk): Promise<void> {
  const title = packetTitle(ask);
  const ref = `${ask.repository}#${ask.number}`;
  const dir = join(PACKET_DIR, 'work');
  const file = join(dir, `${ask.repository.split('/')[1]}-${ask.number}.md`);
  try {
    rmSync(dir, { recursive: true, force: true });
    mkdirSync(dir, { recursive: true });
    const promptFile = join(dir, 'prompt.md');
    writeFileSync(
      promptFile,
      renderTemplate(promptTemplate('packet.md'), {
        ref,
        url: ask.url,
        title: ask.title,
        head_sha: ask.headSha,
        checkout: checkoutOf(cfg, ask.repository) ?? '(none on this machine)',
        answer_file: file,
      }),
    );
    log(`writing the packet of ${ref} at ${ask.headSha.slice(0, 12)}, in session "${title}" (${cfg.reviewGroup})`);
    await withMessageFile(taskStartMessage(promptFile), (msg) =>
      run('agent-deck', ['launch', '-t', title, '-g', cfg.reviewGroup, '-no-parent', '-no-assert-done', '-trust-folder', ...toolArgs({ ...cfg, tool: 'claude' }), '-message-file', msg, '-q', dir], { timeout: 180_000 }),
    );
    const deadline = Date.now() + PACKET_MINUTES * 60_000;
    while (!existsSync(file) && Date.now() < deadline) await new Promise((r) => setTimeout(r, 5_000));
    if (!existsSync(file)) throw new Error(`the session wrote no packet within ${PACKET_MINUTES} minutes`);
    const { stdout: diff } = await run('gh', ['pr', 'diff', ask.url], { maxBuffer: 50 * 1024 * 1024, timeout: 120_000 });
    const text = packetDocument(readFileSync(file, 'utf8'), diff);
    const leaked = secretsIn(text, [cfg.cloudflareAccess?.clientSecret ?? '', await ghToken().catch(() => '')]);
    if (leaked.length) throw new Error(`the packet was not queued: it carries ${leaked.join(' and ')}`);
    writeFileSync(file, text);
    const [command, ...args] = cfg.packets!.queue.map(expand) as [string, ...string[]];
    await run(command, [...args, file, '--target', ask.url, '--head', ask.headSha], { timeout: 120_000 });
    (state.packets ??= {})[packetKey(ask)] = ask.headSha;
    saveState(state);
    log(`the packet of ${ref} is queued for the owner's next batch`);
  } catch (e) {
    // Not tried again for this head until the runner restarts.
    packetsFailed.add(title);
    log(`the packet of ${ref} could not be written: ${(e as Error).message.split('\n')[0]}`);
  } finally {
    await removeSession(title, cfg.reviewGroup);
  }
}

/** Starts the next packet in the background: one at a time, in a review slot's place, the list asked every ten minutes. */
async function startPackets(cfg: Config, state: State): Promise<void> {
  if (!cfg.packets || packeting) return;
  for (const s of await allDeckSessions()) {
    if (s.group !== cfg.reviewGroup || !isPacketTitle(s.title)) continue;
    log(`removing ${s.title}: no packet is written in it here${cfg.dryRun ? ' (dry run)' : ''}`);
    if (!cfg.dryRun) await remove(s.id);
  }
  if (reviewing.size >= cfg.reviewConcurrency || Date.now() - packetsAsked < PACKETS_EVERY_MS) return;
  const [command, ...args] = cfg.packets.list.map(expand) as [string, ...string[]];
  const asks = JSON.parse((await run(command, args, { timeout: 120_000 })).stdout) as PacketAsk[];
  const next = decidePacket(asks, state.packets ?? {}, packetsFailed);
  // More may be due: the next pass asks again once this one is done.
  if (!next) packetsAsked = Date.now();
  if (!next) return;
  if (cfg.dryRun) return log(`would write the packet of ${next.repository}#${next.number} (dry run)`);
  packeting = runPacket(cfg, state, next).finally(() => {
    packeting = null;
  });
}

// ---------------------------------------------------------------------------------------------
// Pen notes: what the owner wrote on a document comes back as text, and a fresh session does what it
// asks. It is a fix session by another name: its title parses as one, so it holds its issue's
// session and its repository, is closed by its .done file, and is tried once more when it stopped.

/** One document's notes, as `notesCommand` prints them. The id stays the same on every call. */
export interface PenNote {
  id: number;
  title: string;
  /** The pull request or issue they were posted on. */
  target: string;
  notes: string;
  /** The commit the document describes, and when it was sent: what a ticked "Approve" is about. Empty when not known. */
  head?: string;
  sent?: string;
  /** The session that made the document, or empty. */
  session: string;
}

/** The `state.handed` key of the notes that were handed on. */
const NOTES = 'pen-notes';
/** Sessions for notes at once: a whole batch can come back in one go. */
export const NOTE_SESSIONS = 2;

export function noteTarget(url: string): { repository: string; number: number } | null {
  const m = /^https:\/\/github\.com\/([A-Za-z0-9][A-Za-z0-9-]*\/[A-Za-z0-9._-]+)\/(?:pull|issues)\/([1-9][0-9]*)$/.exec(url);
  return m ? { repository: m[1]!, number: Number(m[2]) } : null;
}

/** How the session for pen notes puts its answer on paper: at once with `packets.send`, else with the next batch. */
export function noteReply(packets: Config['packets'], target: string): string {
  if (!packets) return '';
  const [command, when] = packets.send?.length ? [packets.send, 'it goes to the owner at once'] : [packets.queue, 'it goes out with the next batch'];
  return ` The owner reads on paper, so also write\n  the answer to a short Markdown file of its own in \`${FIX_DIR}\` and run \`${command.join(' ')} <file> --target ${target}\`: ${when}.`;
}

export const noteTitle = (t: { repository: string; number: number }, id: number, issue: string): string => `notes ${t.repository}#${t.number} note ${id} for ${issue}`;

/**
 * The notes to act on: not handed on yet, about a pull request or an issue, and made by no session
 * that still lives - that one was told already and knows more.
 */
export function pendingNotes(notes: PenNote[], handed: number[], all: DeckSession[]): PenNote[] {
  const live = new Set(all.filter((s) => !s.archived && !isDown(s.status)).map((s) => s.id));
  return notes.filter((n) => !handed.includes(n.id) && noteTarget(n.target) && !live.has(n.session));
}

/** Starts a session for each note there is room for. Never held back by the limits: it is the owner's answer that empties them. */
async function startNotes(cfg: Config, state: State, sessions: DeckSession[], fixes: DeckSession[], pathOf: (repository: string) => string | null, problems: string[]): Promise<void> {
  if (!cfg.notesCommand?.length) return;
  const [command, ...args] = cfg.notesCommand.map(expand) as [string, ...string[]];
  const notes = JSON.parse((await run(command, args, { timeout: 60_000 })).stdout) as PenNote[];
  if (!state.handed[NOTES]) {
    // What came back before this runner knew of notes was answered by a person or a session then.
    log(`${notes.length} earlier pen note(s) are left alone${cfg.dryRun ? ' (dry run)' : ''}`);
    if (cfg.dryRun) return;
    state.handed[NOTES] = notes.map((n) => n.id);
    saveState(state);
    return;
  }
  for (const note of pendingNotes(notes, state.handed[NOTES], await allDeckSessions())) {
    const target = noteTarget(note.target)!;
    const ref = `${target.repository}#${target.number}`;
    if (liveFixes(fixes).filter((f) => f.title.startsWith('notes ')).length >= NOTE_SESSIONS) return;
    try {
      const { stdout } = await run('gh', ['api', `repos/${target.repository}/issues/${target.number}`], { maxBuffer: 10 * 1024 * 1024 });
      const about = JSON.parse(stdout) as { body: string | null; pull_request?: unknown };
      const of = (about.pull_request ? issueOf(about.body, target.repository) : null) ?? target;
      const issue = `${of.repository}#${of.number}`;
      const checkout = pathOf(target.repository);
      const own = sessions.find((s) => !s.archived && sessionKey(s.title) === issue.toLowerCase() && s.status === 'running');
      const holds = liveFixes(fixes).find((f) => parseFixTitle(f.title)!.issue === issue.toLowerCase());
      const blocked = (own ?? holds) ? `${(own ?? holds)!.title} is working` : (fixBlocked(target.repository, issue, sessions, fixes) ?? (checkout ? await uncommitted(checkout) : null));
      if (blocked) {
        problems.push(`the pen notes on ${ref} wait: ${blocked}`);
        continue;
      }
      const dir = checkout ?? expand(cfg.checkoutRoot);
      const title = noteTitle(target, note.id, issue);
      log(`starting ${title} in ${dir}${cfg.dryRun ? ' (dry run)' : ''}`);
      if (cfg.dryRun) continue;
      mkdirSync(FIX_DIR, { recursive: true });
      const doneFile = join(FIX_DIR, `${fixKey(title)}.done`);
      rmSync(doneFile, { force: true });
      const prompt = renderTemplate(promptTemplate('notes.md'), {
        ref,
        url: note.target,
        title: note.title,
        issue: issue === ref ? 'this one, or none is named' : `https://github.com/${of.repository}/issues/${of.number}`,
        notes: note.notes,
        head: note.head || '(not known)',
        sent: note.sent || '(not known)',
        dir,
        checkout: checkout
          ? `The repository is checked out in ${checkout}, this directory, and other sessions use it too.`
          : `The repository is not on this machine. If you have to change it: gh repo clone ${target.repository} ${join(dir, target.repository.split('/')[1]!)}`,
        reply: noteReply(cfg.packets, note.target),
        done_file: doneFile,
      });
      await withMessageFile(prompt, (file) => run('agent-deck', fixLaunchArgs(cfg, title, dir, file), { timeout: 180_000 }));
      fixes.push({ id: title, title, path: dir, group: cfg.fixGroup, status: 'starting' });
      state.handed[NOTES].push(note.id);
      (state.fixes ??= {})[title] = { session: NOTES, reviews: [note.id], stops: state.fixes?.[title]?.stops };
      saveState(state);
    } catch (e) {
      problems.push(`the pen notes on ${ref} could not be handed on, tried again next pass: ${(e as Error).message.split('\n')[0]}`);
      log(`the pen notes on ${ref} could not be handed on: ${(e as Error).message.split('\n')[0]}`);
    }
  }
}

// ---------------------------------------------------------------------------------------------
// Tasks (rc25): what coder Jobs did before - a code fix's plan and implementation, and the weekly
// review's batches. Hephaisto hands the contract request; a session answers its fields into a
// file; the runner adds the bookkeeping a Job printed and hands the contract result back.

export const TASK_DIR = join(CONFIG_DIR, 'tasks');

/** Paths a change may never touch: the plan is refused for them, and an implementation is not pushed. */
const PROTECTED = [/^\.github\//, /^\.claude\//, /(^|\/)nuget\.config$/i, /(^|\/)Dockerfile[^/]*$/, /(^|\/)appsettings\.Production[^/]*\.json$/i, /\.sync-conflict-/, /^openapi\//];

export function protectedPath(path: string): boolean {
  const p = path.replace(/^\.?\//, '');
  return PROTECTED.some((re) => re.test(p));
}

/** `<kind words> <about> <32 hex>` -> the attempt; null for any other title (RunnerTaskTitles in RunnerTasks.cs). */
export function parseTaskTitle(title: string): string | null {
  const m = /^(?:plan|implement|weekly review) .+ ([0-9a-f]{32})$/.exec(title.trim());
  return m ? m[1]! : null;
}

/** The tasks to start now: not taken by anybody, not running here, as many as there are free slots, oldest first. */
export function decideTasks(asks: TaskAsk[], running: Set<string>, concurrency: number): TaskAsk[] {
  const free = Math.max(0, concurrency - running.size);
  return asks
    .filter((a) => !a.pickedUpAt && !running.has(a.attemptId) && (a.kind === 'plan' || a.kind === 'implement' || a.kind === 'weekly-review'))
    .sort((a, b) => a.askedAt.localeCompare(b.askedAt))
    .slice(0, free);
}

/** What a task is about, for its prompt and its commits: the issue, or the incident. */
export function taskSubject(req: { incident_id?: string; work_item?: { repository: string; number: number } | null }): { about: string; trailer: string; partOf: string | null } {
  const item = req.work_item;
  if (item && item.repository && item.number) {
    const ref = `${item.repository}#${item.number}`;
    return { about: `issue ${ref}`, trailer: `Hephaisto-Issue: ${ref}`, partOf: ref };
  }
  return { about: `incident ${req.incident_id ?? '(unknown)'}`, trailer: `Hephaisto-Incident: ${req.incident_id ?? '(unknown)'}`, partOf: null };
}

type Json = Record<string, unknown>;

const str = (v: unknown, max: number): string => (typeof v === 'string' ? v.slice(0, max) : '');
const strs = (v: unknown, items: number, max: number): string[] =>
  Array.isArray(v) ? v.filter((x) => typeof x === 'string' && x.trim()).slice(0, items).map((x) => (x as string).slice(0, max)) : [];

/** The plan's contract result: the session's fields, checked, and the bookkeeping. A string: why there is none. */
export function planResult(answer: Json, attemptId: string, analysedRef: string | null, contextSha: string | null): Json | string {
  const outcomes = ['planned', 'not_a_code_problem', 'insufficient_context', 'failed'];
  if (!outcomes.includes(answer.outcome as string)) return `the session answered no outcome of ${outcomes.join(', ')}`;
  const v = (answer.verification ?? {}) as Json;
  const levels = ['tests', 'build-only', 'typecheck-only', 'none'];
  const files = strs(answer.files, 100, 500);
  const touched = files.filter(protectedPath);
  if (answer.outcome === 'planned' && touched.length) return `the plan touches protected paths: ${touched.join(', ')}`;
  return {
    contract_version: '1',
    attempt_id: attemptId,
    phase: 'plan',
    outcome: answer.outcome,
    summary: str(answer.summary, 4000) || '(no summary)',
    root_cause: str(answer.root_cause, 4000),
    confidence: typeof answer.confidence === 'number' ? Math.min(1, Math.max(0, answer.confidence)) : 0,
    files,
    steps: strs(answer.steps, 30, 2000),
    verification: { level: levels.includes(v.level as string) ? v.level : 'none', not_verifiable: strs(v.not_verifiable, 20, 1000) },
    needs_cait: answer.needs_cait === true,
    notes: strs(answer.notes, 30, 2000),
    questions: strs(answer.questions, 10, 1000),
    analysed_ref: analysedRef,
    context_sha: contextSha,
    cost_usd: 0,
    session_id: null,
    error: typeof answer.error === 'string' && answer.error.trim() ? answer.error.slice(0, 4000) : null,
    denied_tool_calls: [],
  };
}

/** The verdict of an issue the session left out: a person decides. */
function missingVerdict(issue: string): Json {
  return { issue, group: 'unsure', close_reason: null, related: null, confidence: 'low', summary: 'Claude gave no verdict for this issue.', reason: 'The answer did not name this issue, so a person decides.', evidence: [], priority: null };
}

/**
 * Exactly one verdict per batch issue, in the batch's order (as the coder's keepBatch did): one
 * outside the batch or a second one is dropped, an issue without one is unsure and low, a close
 * without a reason is unsure and low, a priority on a close and a reason on a bug or feature drop.
 */
export function keepBatch(answered: unknown, issues: { repository: string; number: number }[]): { verdicts: Json[]; dropped: number; missing: number } {
  const refOf = (i: { repository: string; number: number }) => `${i.repository}#${i.number}`;
  const batch = new Map(issues.map((i) => [refOf(i).toLowerCase(), refOf(i)]));
  const byIssue = new Map<string, Json>();
  const reasons = ['done', 'superseded', 'obsolete', 'duplicate', 'answered', 'stale'];
  let dropped = 0;
  for (const v of Array.isArray(answered) ? (answered as Json[]) : []) {
    const issue = v && typeof v.issue === 'string' ? batch.get(v.issue.trim().toLowerCase()) : undefined;
    const group = v?.group;
    if (!issue || byIssue.has(issue) || (group !== 'close' && group !== 'bug' && group !== 'feature')) {
      dropped++;
      continue;
    }
    const related = typeof v.related === 'string' && /^[A-Za-z0-9][A-Za-z0-9-]*\/[A-Za-z0-9._-]+#[1-9][0-9]*$/.test(v.related.trim()) ? v.related.trim() : null;
    const confidence = ['high', 'medium', 'low'].includes(v.confidence as string) ? v.confidence : 'low';
    const priority = ['P0', 'P1', 'P2'].includes(v.priority as string) ? v.priority : null;
    const base = { issue, related, confidence, summary: str(v.summary, 500) || '(no summary)', reason: str(v.reason, 2000) || '(no reason)', evidence: strs(v.evidence, 10, 300) };
    if (group === 'close' && !reasons.includes(v.close_reason as string)) byIssue.set(issue, { ...base, group: 'unsure', close_reason: null, confidence: 'low', priority: null });
    else if (group === 'close') byIssue.set(issue, { ...base, group, close_reason: v.close_reason, priority: null });
    else byIssue.set(issue, { ...base, group, close_reason: null, priority });
  }
  let missing = 0;
  const verdicts = issues.map((i) => {
    const found = byIssue.get(refOf(i));
    if (found) return found;
    missing++;
    return missingVerdict(refOf(i));
  });
  return { verdicts, dropped, missing };
}

/** A weekly review batch's contract result. */
export function weeklyReviewResult(answer: Json, attemptId: string, issues: { repository: string; number: number }[], contextSha: string | null): Json | string {
  if (answer.outcome !== 'reviewed' && answer.outcome !== 'failed') return 'the session answered no outcome of reviewed, failed';
  const kept = answer.outcome === 'reviewed' ? keepBatch(answer.verdicts, issues) : { verdicts: [], dropped: 0, missing: 0 };
  if (kept.dropped || kept.missing) log(`weekly review ${attemptId}: ${kept.dropped} verdict(s) dropped, ${kept.missing} issue(s) without one are unsure`);
  return {
    contract_version: '1',
    attempt_id: attemptId,
    phase: 'review',
    outcome: answer.outcome,
    verdicts: kept.verdicts,
    clones: [],
    cost_usd: 0,
    billing: 'subscription',
    turns: 0,
    session_id: null,
    context_sha: contextSha,
    error: answer.outcome === 'failed' ? str(answer.error, 4000) || 'the session could not review the batch' : null,
    denied_tool_calls: [],
  };
}

/** An implementation's contract result, from the session's fields and what the runner did with its commits. */
export function implementResult(
  answer: Json,
  attemptId: string,
  done: { outcome: string; branch: string; prUrl: string | null; prNumber: number | null; baseCommit: string | null; files: string[]; error: string | null },
): Json {
  return {
    contract_version: '1',
    attempt_id: attemptId,
    phase: 'implement',
    outcome: done.outcome,
    branch: done.branch,
    pr_url: done.prUrl,
    pr_number: done.prNumber,
    base_commit: done.baseCommit,
    files: done.files.slice(0, 200),
    build_passed: answer.build_passed === true,
    tests_passed: answer.tests_passed === true,
    log_tail: str(answer.log_tail, 8192),
    deviations: strs(answer.deviations, 20, 2000),
    cost_usd: 0,
    session_id: null,
    error: done.error ?? (typeof answer.error === 'string' && answer.error.trim() ? answer.error.slice(0, 4000) : null),
    denied_tool_calls: [],
  };
}

/** The pull request's description: the session's, then what links it to the issue or the incident. */
export function prBody(answer: Json, subject: { partOf: string | null; about: string }, attemptId: string): string {
  const own = str(answer.pr_body, 50_000).trim() || '(the session wrote no description)';
  const link = subject.partOf ? `Part of ${subject.partOf}` : `Hephaisto ${subject.about}`;
  return `${own}\n\n---\n${link}\n\nOpened by Hephaisto's runner for code-fix attempt \`${attemptId}\`: a session on the developer machine implemented the approved plan.`;
}

/** The message a task session starts with: where its prompt is. */
export function taskStartMessage(promptFile: string): string {
  return `Hephaisto asks you for a task. Your instructions are in ${promptFile}: read the whole file first, then do what it says.`;
}

/** `agent-deck launch` for one task, in its directory, in the tasks group. */
export function taskLaunchArgs(cfg: Pick<Config, 'taskGroup' | 'autoMode'>, ask: Pick<TaskAsk, 'model' | 'title'>, dir: string, messageFile: string): string[] {
  const model = ask.model.trim();
  if (model && !/^[A-Za-z0-9._:-]+$/.test(model)) throw new Error(`the model id ${JSON.stringify(model.slice(0, 40))} is not one`);
  return [
    'launch', '-t', ask.title, '-g', cfg.taskGroup, '-no-parent', '-no-assert-done', '-trust-folder',
    '-c', 'claude', ...(model ? ['-model', model] : []), ...(cfg.autoMode ? ['-auto-mode'] : []),
    '-message-file', messageFile, '-q', dir,
  ];
}

/** The tasks that run here now, by attempt id. A restart forgets them; Hephaisto fails them at their deadline. */
const tasking = new Map<string, Promise<void>>();
const taskSlots = new Map<string, number>();

/** dev-context for a session: a fresh shallow clone of the ref the request names, else this machine's checkout. */
async function contextFor(cfg: Config, ctx: { repository_url?: string; ref?: string } | undefined, dir: string): Promise<string | null> {
  if (ctx?.repository_url) {
    try {
      await git(['clone', '--quiet', '--depth', '1', '--branch', ctx.ref || 'main', ctx.repository_url, dir], undefined, 300_000);
      return dir;
    } catch {
      // the local checkout below
    }
  }
  const local = expand(join(cfg.checkoutRoot, 'dev-context'));
  return checkoutOf(cfg, 'TrueRelevance/dev-context') ?? (existsSync(local) ? local : null);
}

const headOf = async (dir: string | null): Promise<string | null> =>
  dir ? (await git(['rev-parse', 'HEAD'], dir).then((r) => r.stdout.trim(), () => '')) || null : null;

/** The commit an incident's image was built from, when its tag is one; CI tags images with the commit sha. */
export function imageCommit(image: unknown): string | null {
  const tag = typeof image === 'string' ? (/:([^:/@]+)(?:@.*)?$/.exec(image)?.[1] ?? '') : '';
  return /^[0-9a-f]{7,40}$/.test(tag) ? tag : null;
}

/**
 * One task: a directory in its slot with the request, dev-context and - for a code fix - a clone
 * of the repository; an agent-deck session in it until it wrote its answer or Hephaisto's
 * deadline is near; then the contract result to Hephaisto. An implementation's commits are
 * checked, pushed and opened as a pull request here, not by the session. Never throws.
 */
export async function runTask(cfg: Config, ask: TaskAsk, slot: number, answerBy: Date): Promise<void> {
  const req = ask.request ?? {};
  const dir = join(TASK_DIR, `slot-${slot}`);
  const out = join(dir, 'out');
  const repoDir = join(dir, 'repo');
  const file = join(out, 'answer.json');
  const requestFile = join(out, 'request.json');
  const subject = taskSubject(req);
  let result: Json | null = null;
  let error: string | null = null;
  let body: string | null = null;
  const started = Date.now();
  try {
    rmSync(dir, { recursive: true, force: true });
    mkdirSync(out, { recursive: true });
    writeFileSync(requestFile, JSON.stringify(req, null, 2));
    const context = await contextFor(cfg, req.context, join(dir, 'context'));
    const contextSha = await headOf(context);
    const vars: Record<string, string> = {
      attempt_id: ask.attemptId,
      about: subject.about,
      request_file: requestFile,
      answer_file: file,
      context_dir: context ?? '(no dev-context on this machine)',
      memory_dir: context ? join(context, 'memory') : '(none)',
      checkout_root: expand(cfg.checkoutRoot),
      today: new Date().toISOString().slice(0, 10),
      trailer: `${subject.trailer}\nHephaisto-Attempt: ${ask.attemptId}`,
    };

    let cwd = context ?? out;
    let analysedRef: string | null = null;
    let baseCommit: string | null = null;
    const repo = req.repository as { url: string; default_branch: string; branch: string } | undefined;
    if (ask.kind !== 'weekly-review') {
      if (!repo?.url || !repo.default_branch || !repo.branch) throw new Error('the request names no repository, default branch or branch');
      const local = ask.repository ? checkoutOf(cfg, ask.repository) : null;
      await git(['clone', '--quiet', ...(local ? ['--reference-if-able', local] : []), '--branch', repo.default_branch, repo.url, repoDir], undefined, 900_000);
      baseCommit = await headOf(repoDir);
      if (ask.kind === 'plan') {
        const built = imageCommit(req.incident?.image);
        if (built) await git(['checkout', '--quiet', '--detach', built], repoDir).catch(() => log(`${ask.title}: the image's commit ${built} is not in the repository; planning at ${repo.default_branch}`));
        analysedRef = await headOf(repoDir);
      } else {
        await git(['checkout', '--quiet', '-b', repo.branch], repoDir);
        analysedRef = typeof req.plan?.analysed_ref === 'string' ? req.plan.analysed_ref : baseCommit;
      }
      cwd = repoDir;
      Object.assign(vars, { repo_dir: repoDir, analysed_ref: analysedRef ?? '(unknown)', default_branch: repo.default_branch, branch: repo.branch });
    } else {
      vars.issue_count = String(Array.isArray(req.issues) ? req.issues.length : 0);
    }

    const promptFile = join(out, 'prompt.md');
    writeFileSync(promptFile, renderTemplate(promptTemplate(`${ask.kind}.md`), vars));
    log(`${ask.title}: a session in ${cfg.taskGroup} until ${answerBy.toISOString().slice(11, 16)} UTC`);
    await withMessageFile(taskStartMessage(promptFile), (msg) => run('agent-deck', taskLaunchArgs(cfg, ask, cwd, msg), { timeout: 180_000 }));

    // A minute before Hephaisto's own deadline: the answer still has to reach it.
    const deadline = Math.min(answerBy.getTime() - 60_000, started + 4 * 3600_000);
    while (!existsSync(file) && Date.now() < deadline) await new Promise((r) => setTimeout(r, 10_000));
    if (!existsSync(file)) throw new Error('the session wrote no answer in time');
    let answer: Json;
    try {
      answer = JSON.parse(readFileSync(file, 'utf8')) as Json;
    } catch {
      throw new Error('the session did not answer JSON');
    }
    if (!answer || typeof answer !== 'object') throw new Error('the session did not answer an object');

    if (ask.kind === 'plan') {
      const r = planResult(answer, ask.attemptId, analysedRef, contextSha);
      if (typeof r === 'string') throw new Error(r);
      result = r;
    } else if (ask.kind === 'weekly-review') {
      const r = weeklyReviewResult(answer, ask.attemptId, Array.isArray(req.issues) ? req.issues : [], contextSha);
      if (typeof r === 'string') throw new Error(r);
      result = r;
    } else {
      const r = await publish(cfg, ask, answer, repoDir, repo!, baseCommit, subject);
      result = implementResult(answer, ask.attemptId, r.done);
      body = r.body;
    }

    const leaked = secretsIn(JSON.stringify(result) + (body ?? ''), [cfg.cloudflareAccess?.clientSecret ?? '', await ghToken().catch(() => '')]);
    if (leaked.length) throw new Error(`the answer was not handed over: it carries ${leaked.join(' and ')}`);
    log(`${ask.title}: ${String(result.outcome)} after ${Math.round((Date.now() - started) / 1000)}s`);
  } catch (e) {
    error = (e as Error).message.split('\n')[0]!.slice(0, 500);
    result = null;
    log(`${ask.title} failed: ${error}`);
  } finally {
    await removeSession(ask.title, cfg.taskGroup);
    rmSync(dir, { recursive: true, force: true });
  }
  try {
    const said = await hephaisto<{ message?: string }>(cfg, await ghToken(), 'POST', `/api/runner/tasks/${ask.attemptId}`, {
      attemptId: ask.attemptId,
      runner: cfg.runner,
      result,
      error,
      prBody: body,
    });
    log(`handed ${ask.title} to Hephaisto: ${said?.message ?? 'taken'}`);
  } catch (e) {
    log(`${ask.title} could not be handed to Hephaisto: ${(e as Error).message.split('\n')[0]}`);
  }
}

/** Whether Hephaisto still has the task open for this runner; false on a 404 or any error, so that a doubt pushes nothing. */
export async function stillOpen(cfg: Config, attemptId: string): Promise<boolean> {
  try {
    await hephaisto(cfg, await ghToken(), 'GET', `/api/runner/tasks/${attemptId}`);
    return true;
  } catch (e) {
    log(`task ${attemptId} is not open in Hephaisto any more: ${(e as Error).message.split('\n')[0]}`);
    return false;
  }
}

/**
 * An implementation's commits, checked and published: on the assigned branch, at least one commit
 * beyond the base, a clean tree, no protected path - then pushed (never forced) and opened as a
 * ready pull request. A pull request that is open for the branch already is `already_exists`.
 */
async function publish(
  cfg: Config,
  ask: TaskAsk,
  answer: Json,
  repoDir: string,
  repo: { url: string; default_branch: string; branch: string },
  baseCommit: string | null,
  subject: { partOf: string | null; about: string },
): Promise<{ done: Parameters<typeof implementResult>[2]; body: string | null }> {
  const done = { outcome: 'failed', branch: repo.branch, prUrl: null as string | null, prNumber: null as number | null, baseCommit, files: [] as string[], error: null as string | null };
  const said = answer.outcome;
  if (said === 'no_changes' || said === 'failed') return { done: { ...done, outcome: said as string }, body: null };
  if (said !== 'pr_opened') return { done: { ...done, error: `the session answered no outcome of pr_opened, no_changes, failed` }, body: null };

  const branch = (await git(['rev-parse', '--abbrev-ref', 'HEAD'], repoDir)).stdout.trim();
  if (branch !== repo.branch) return { done: { ...done, error: `the session left the branch ${repo.branch} for ${branch}` }, body: null };
  if ((await git(['status', '--porcelain'], repoDir)).stdout.trim()) return { done: { ...done, error: 'the session left uncommitted changes' }, body: null };
  const commits = Number((await git(['rev-list', '--count', `${baseCommit}..HEAD`], repoDir)).stdout.trim());
  done.files = (await git(['diff', '--name-only', `${baseCommit}..HEAD`], repoDir)).stdout.split('\n').map((f) => f.trim()).filter(Boolean);
  if (!commits || !done.files.length) return { done: { ...done, outcome: 'no_changes', error: 'the session committed nothing' }, body: null };
  const touched = done.files.filter(protectedPath);
  if (touched.length) return { done: { ...done, outcome: 'policy_diff', error: `the change touches protected paths: ${touched.join(', ')}` }, body: null };

  // Still Hephaisto's to publish? A task closed while the session ran - the issue taken back, the
  // kill switch, a restart - is pushed nowhere: a coder Job was deleted in that case.
  if (!(await stillOpen(cfg, ask.attemptId))) {
    return { done: { ...done, error: 'Hephaisto closed the task while the session ran (taken back, stopped or restarted): nothing was pushed' }, body: null };
  }

  const owner = ask.repository!;
  const view = async () =>
    JSON.parse((await run('gh', ['pr', 'list', '--repo', owner, '--head', repo.branch, '--state', 'open', '--json', 'url,number,body', '--limit', '1'], { timeout: 60_000 })).stdout || '[]') as { url: string; number: number; body: string }[];
  const before = await view();
  await git(['push', '--quiet', 'origin', `HEAD:refs/heads/${repo.branch}`], repoDir, 300_000);
  if (before[0]) return { done: { ...done, outcome: 'already_exists', prUrl: before[0].url, prNumber: before[0].number }, body: before[0].body };

  const title = str(answer.pr_title, 200).trim() || `fix: ${subject.about}`;
  const body = prBody(answer, subject, ask.attemptId);
  const bodyFile = join(repoDir, '..', 'out', 'pr-body.md');
  writeFileSync(bodyFile, body);
  await run('gh', ['pr', 'create', '--repo', owner, '--base', repo.default_branch, '--head', repo.branch, '--title', title, '--body-file', bodyFile], { timeout: 120_000 });
  const opened = (await view())[0];
  if (!opened) return { done: { ...done, error: 'the pull request was opened, but GitHub does not list it' }, body: null };
  log(`${ask.title}: opened ${opened.url}`);
  return { done: { ...done, outcome: 'pr_opened', prUrl: opened.url, prNumber: opened.number }, body: opened.body };
}

/** Takes the tasks there is room for and starts each in the background; sessions a restart left are removed. */
async function startTasks(cfg: Config, token: string, asks: TaskAsk[], room: number): Promise<void> {
  const running = new Set([...tasking.keys()].map(attemptKey));
  for (const s of await allDeckSessions()) {
    const attempt = s.group === cfg.taskGroup ? parseTaskTitle(s.title) : null;
    if (!attempt || running.has(attempt)) continue;
    log(`removing ${s.title}: no task runs in it here${cfg.dryRun ? ' (dry run)' : ''}`);
    if (!cfg.dryRun) await remove(s.id).catch((e) => log(`it could not be removed: ${(e as Error).message.split('\n')[0]}`));
  }
  for (const ask of decideTasks(asks, new Set(tasking.keys()), cfg.taskConcurrency).slice(0, Math.max(0, room))) {
    log(`taking ${ask.title}${cfg.dryRun ? ' (dry run)' : ''}`);
    if (cfg.dryRun) continue;
    let answerBy: Date;
    try {
      const taken = await hephaisto<{ answerBy?: string | null }>(cfg, token, 'POST', `/api/runner/tasks/${ask.attemptId}/start?runner=${encodeURIComponent(cfg.runner)}`);
      answerBy = taken?.answerBy ? new Date(taken.answerBy) : new Date(Date.now() + 30 * 60_000);
    } catch (e) {
      log(`${ask.title} is not ours to take: ${(e as Error).message.split('\n')[0]}`);
      continue;
    }
    const slot = freeSlot(taskSlots.values());
    taskSlots.set(ask.attemptId, slot);
    tasking.set(
      ask.attemptId,
      runTask(cfg, ask, slot, answerBy).finally(() => {
        tasking.delete(ask.attemptId);
        taskSlots.delete(ask.attemptId);
      }),
    );
  }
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

  // --- 0. agent-deck's cap off the runner's groups, Codex current (#352), and what agent-deck only queued started (#351)
  await uncapGroups(cfg, problems);
  await updateCodex(cfg);
  for (const s of queuedSessions(await allDeckSessions(), runnerGroups(cfg))) {
    log(`starting ${s.title}: agent-deck only queued it${cfg.dryRun ? ' (dry run)' : ''}`);
    if (cfg.dryRun) continue;
    try {
      await run('agent-deck', ['session', 'start', s.id], { timeout: 120_000 });
    } catch (e) {
      problems.push(`${s.title}: agent-deck only queued it, and it could not be started: ${(e as Error).message.split('\n')[0]}`);
    }
  }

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

  let sessions = await agentSessions(cfg);

  // --- 0. remove the sessions of issues that are done: it frees their repository (rc7)
  const done = finishedSessions(sessions, work.finished ?? [], work.issues);
  for (const s of done) {
    log(`removing ${s.title}: its issue is done${cfg.dryRun ? ' (dry run)' : ''}`);
    if (cfg.dryRun) continue;
    try {
      await remove(s.id);
    } catch (e) {
      problems.push(`${s.title}: its issue is done, but the session could not be removed: ${(e as Error).message.split('\n')[0]}`);
    }
  }
  if (done.length && !cfg.dryRun) sessions = await agentSessions(cfg);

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
  if (revived.length && !cfg.dryRun) sessions = await agentSessions(cfg);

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
    if (renamed) sessions = await agentSessions(cfg);
  }

  // --- 0d. fix sessions (rc26): those that are done, idle too long or stopped are closed; the
  // live ones hold their issue's session and their repository
  let fixes = await deckSessions(cfg.fixGroup);
  const fixesDone = new Set(existsSync(FIX_DIR) ? readdirSync(FIX_DIR).filter((f) => f.endsWith('.done')).map((f) => f.slice(0, -'.done'.length)) : []);
  for (const f of endedFixes(fixes, fixesDone, Date.now())) {
    const doneFile = join(FIX_DIR, `${fixKey(f.title)}.done`);
    const line = fixesDone.has(fixKey(f.title)) ? readFileSync(doneFile, 'utf8').trim() : null;
    const answered = fixAnswered(line);
    const why = line !== null ? (answered ? 'it is done' : `it stopped: ${line.slice(0, 300)}`) : isDown(f.status) ? `it is ${f.status}` : 'its turn has been over for a while';
    // A round the session did not answer is no handed round (rc29): planning#240's grafana-sync#55
    // stopped on a dirty checkout, wrote its .done, and its review was never handed on again.
    const next = answered || cfg.dryRun ? null : fixNotAnswered(state, f.title);
    const then = next === 'again' ? '; its round is handed on again' : next === 'person' ? '; it stopped twice, so the round waits for a person' : '';
    log(`closing ${f.title}: ${why}${then}${cfg.dryRun ? ' (dry run)' : ''}`);
    if (next === 'person' || next === 'unknown') problems.push(`${f.title}: closed without answering its round (${why}); look at the pull request`);
    if (cfg.dryRun) continue;
    if (answered) delete state.fixes?.[f.title];
    saveState(state);
    try {
      // One a person has to look at is kept, archived; every other one is gone.
      if (next === 'person' || next === 'unknown') await run('agent-deck', ['session', 'archive', f.id], { timeout: 60_000 });
      else await remove(f.id);
      rmSync(doneFile, { force: true });
    } catch (e) {
      problems.push(`${f.title}: could not be closed: ${(e as Error).message.split('\n')[0]}`);
    }
  }
  fixes = liveFixes(await deckSessions(cfg.fixGroup));

  // --- 1. start what has no session
  const queued: QueuedReport[] = [];
  const workGroups = [cfg.group, cfg.fixGroup, cfg.taskGroup];
  const stop = ownerStop(await waitingForOwner(cfg), cfg.waitingLimit);
  const starts = decideStarts(work.issues, sessions, pathOf, cfg.sharedRepositories, fixes.map((f) => parseFixTitle(f.title)!.repository));
  for (const d of holdBack(starts, liveTasks(await allDeckSessions(), workGroups), cfg.maxTasks, stop)) {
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
            ['launch', '-t', d.item.analyse!.title, '-g', cfg.group, '-no-parent', '-trust-folder', ...toolArgs(cfg), '-message-file', msg, '-q', d.path!],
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
          ['launch', '-t', title, '-g', cfg.group, '-no-parent', '-trust-folder', ...toolArgs(cfg), '-message-file', file, '-q', d.path!],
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
  sessions = await agentSessions(cfg);

  // --- 1b. investigations (v0.17.0): a read-only session per incident Hephaisto hands out, in the
  // workload's checkout or the workspace root; sessions whose run is over are removed
  if (work.investigations) {
    for (const s of endedInvestigations(sessions, work.investigations)) {
      log(`removing ${s.title}: Hephaisto no longer waits for it${cfg.dryRun ? ' (dry run)' : ''}`);
      if (cfg.dryRun) continue;
      try {
        await remove(s.id);
      } catch (e) {
        problems.push(`${s.title}: its investigation is over, but the session could not be removed: ${(e as Error).message.split('\n')[0]}`);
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
            ['launch', '-t', ask.title, '-g', cfg.group, '-no-parent', '-trust-folder', ...toolArgs(cfg), '-message-file', msg, '-q', path],
            { timeout: 180_000 },
          ),
        );
      } catch (e) {
        problems.push(`${ask.title}: the investigation could not be started, so Hephaisto's Job takes it: ${(e as Error).message.split('\n')[0]}`);
      }
    }
    sessions = await agentSessions(cfg);
  }

  // --- 2. the answers analysis sessions wrote: to Hephaisto, then the session is removed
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
      let taken = false;
      try {
        await hephaisto(cfg, token, 'POST', '/api/runner/analysis', { attemptId: id, runner: cfg.runner, ...answer });
        taken = true;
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
          // A refused answer's session is kept, archived: without it the same ask would start again.
          if (taken) await remove(session.id);
          else await run('agent-deck', ['session', 'archive', session.id], { timeout: 60_000 });
        } catch (e) {
          problems.push(`${session.title}: answered, but could not be closed: ${(e as Error).message.split('\n')[0]}`);
        }
      }
    }
    sessions = await agentSessions(cfg);
  }

  // --- 2b. the answers investigation sessions wrote: to Hephaisto, which grounds them, then removed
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
      let taken = false;
      try {
        const said = await hephaisto<{ message?: string }>(cfg, token, 'POST', '/api/runner/investigation', { attemptId: attemptId(attempt), runner: cfg.runner, ...answer });
        taken = true;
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
          // A refused answer's session is kept, archived: without it the same ask would start again.
          if (taken) await remove(session.id);
          else await run('agent-deck', ['session', 'archive', session.id], { timeout: 60_000 });
        } catch (e) {
          problems.push(`${session.title}: answered, but could not be closed: ${(e as Error).message.split('\n')[0]}`);
        }
      }
    }
    sessions = await agentSessions(cfg);
  }

  // --- 2c. pull request reviews on this machine (#343), each an agent-deck session in the reviews
  // group (#346): taken here, run in the background - a review takes minutes, a pass does not wait
  // for it; sessions a restart left behind are removed
  try {
    await startReviews(cfg, token, work.reviews ?? []);
  } catch (e) {
    problems.push(`the reviews could not be looked after: ${(e as Error).message.split('\n')[0]}`);
  }

  // --- 2c'. the packets the owner decides from, once a pull request's reviews are over
  try {
    await startPackets(cfg, state);
  } catch (e) {
    packetsAsked = Date.now();
    problems.push(`the packets could not be looked after: ${(e as Error).message.split('\n')[0]}`);
    log(`the packets could not be looked after: ${(e as Error).message.split('\n')[0]}`);
  }

  // --- 2d. tasks (rc25): code-fix plans and implementations and weekly review batches, each an
  // agent-deck session in the tasks group, run in the background like the reviews
  try {
    const room = stop ? 0 : cfg.maxTasks - liveTasks(await allDeckSessions(), workGroups);
    await startTasks(cfg, token, work.tasks ?? [], room);
  } catch (e) {
    problems.push(`the tasks could not be looked after: ${(e as Error).message.split('\n')[0]}`);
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
    const ref = `${issue.repository}#${issue.number}`;
    // A fix session of this issue works (rc26): the issue's session gets nothing until it is done,
    // so only one of them acts in the checkout - messages from the planner wait for it.
    const fixing = fixes.find((f) => parseFixTitle(f.title)!.issue === ref.toLowerCase());
    // A message from the planner first: it is a person asking now, a review can wait a turn.
    let handed = !!fixing;
    if (!fixing) {
      try {
        const pending = pendingMessages(agentMessages(await commentsOf(issue.repository, issue.number), work.reviewer), state.messages?.[ref.toLowerCase()] ?? []);
        if (pending.length && !canTakeMessage(s.status)) {
          report.note = `${pending.length} message(s) from the planner wait for the agent's turn to end (${s.status})`;
          handed = true;
        } else if (pending.length && messageWait(state, ref, Date.now())) {
          report.note = `${pending.length} message(s) from the planner wait: ${messageWait(state, ref, Date.now())}`;
          handed = true;
        } else if (pending.length) {
          // A person's message alone, the deployment checks in a later turn (rc7).
          const now = nextMessages(pending);
          log(`handing ${now.length} message(s) from the planner to ${s.title}${now.length < pending.length ? `; ${pending.length - now.length} more wait for its next turn` : ''}${cfg.dryRun ? ' (dry run)' : ''}`);
          handed = true;
          if (!cfg.dryRun) {
            // Recorded even when unconfirmed, as a review is: a retry would type into the pane again.
            let sent: { stderr: string };
            try {
              sent = await withMessageFile(messageText(ref, now), (file) =>
                run('agent-deck', ['session', 'send', '-q', '-message-file', file, s.id], { timeout: 120_000 }),
              );
            } catch (e) {
              (state.refused ??= {})[ref.toLowerCase()] = { at: new Date().toISOString(), why: failureReason(e) };
              saveState(state);
              report.note = `${pending.length} message(s) from the planner wait: ${messageWait(state, ref, Date.now())}`;
              throw new Error(`agent-deck did not deliver them: ${failureReason(e)}`);
            }
            delete state.refused?.[ref.toLowerCase()];
            if (sent.stderr.trim()) report.note = `a message from the planner was sent, but agent-deck could not confirm it arrived: look at the session`;
            markHanded(state, ref, now);
          }
        }
      } catch (e) {
        log(`${s.title}: its messages could not be handed on: ${(e as Error).message.split('\n')[0]}`);
      }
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
        const short = `${pr.repository.split('/')[1]}#${pr.number}`;
        // Both reviews of a head in one hand-off (rc26): only once Hephaisto says the head has every review it gets.
        const head = work.reviewed ? (work.reviewed.find((h) => h.repository.toLowerCase() === pr.repository.toLowerCase() && h.number === pr.number) ?? null) : undefined;
        const nextOnes = nextHandOffs(ours, state.handed[s.id] ?? [], head === undefined ? undefined : (head?.sha ?? null));
        const next = nextOnes.at(-1);
        if (!next) {
          const waiting = nextHandOffs(ours, state.handed[s.id] ?? []).at(-1);
          if (waiting) report.note = `review round ${waiting.round} of ${short} waits until every review of its head is in`;
          continue;
        }
        if (!canTakeMessage(s.status)) {
          report.note = `review round ${next.round} of ${short} waits for the agent's turn to end (${s.status})`;
          handed = true;
          continue;
        }
        const dir = pathOf(pr.repository) ?? s.path;
        const title = fixTitle(pr, next.round, ref);
        // after a failed launch nothing is tried, not even git status, until FIX_RETRY_MS are over (#361)
        const retry = fixLaunchWait(state, title, Date.now());
        const blocked = retry ?? fixBlocked(pr.repository, ref, sessions, fixes) ?? (await uncommitted(dir));
        if (blocked) {
          report.note = `review round ${next.round} of ${short} waits: ${blocked}`;
          // a checkout only a person can clean up is a problem, not a turn to wait for (rc29)
          if (retry || blocked.includes('uncommitted')) problems.push(`${s.title}: ${report.note}`);
          handed = true;
          continue;
        }
        log(`starting ${title} in ${dir} for review ${nextOnes.map((r) => r.id).join(' and ')} (${nextOnes.map((r) => r.verdict).join(' / ')})${cfg.dryRun ? ' (dry run)' : ''}`);
        handed = true;
        if (cfg.dryRun) continue;
        const issueUrl = work.issues.find((w) => `${w.repository}#${w.number}`.toLowerCase() === ref.toLowerCase())?.url ?? `https://github.com/${issue.repository}/issues/${issue.number}`;
        mkdirSync(FIX_DIR, { recursive: true });
        const doneFile = join(FIX_DIR, `${fixKey(title)}.done`);
        rmSync(doneFile, { force: true });
        try {
          await withMessageFile(fixPrompt({ issue: ref, issueUrl, pr, reviews: nextOnes, dir, doneFile, final: head?.final ?? false }), (file) =>
            run('agent-deck', fixLaunchArgs(cfg, title, dir, file), { timeout: 180_000 }),
          );
        } catch (e) {
          const why = failureReason(e);
          fixLaunchFailed(state, title, { session: s.id, reviews: nextOnes.map((r) => r.id) }, why, Date.now());
          saveState(state);
          report.note = `review round ${next.round} of ${short} waits: ${fixLaunchWait(state, title, Date.now())}`;
          problems.push(`${s.title}: ${report.note}`);
          log(`${title}: ${report.note}`);
          continue;
        }
        report.note = `a fresh session answers review round ${next.round} of ${short}: ${title}`;
        fixes.push({ id: title, title, path: dir, group: cfg.fixGroup, status: 'starting' });
        state.handed[s.id] = [...(state.handed[s.id] ?? []), ...nextOnes.map((r) => r.id)];
        (state.fixes ??= {})[title] = { session: s.id, reviews: nextOnes.map((r) => r.id), stops: state.fixes?.[title]?.stops };
        report.reviewsHandedOn = state.handed[s.id]!.length;
        saveState(state);
      }
    } catch (e) {
      report.note = `could not be followed: ${(e as Error).message.split('\n')[0]}`;
      // in the log too: a note reaches only /agents, and a silent log hid a stalled hand-off once
      log(`${s.title}: ${report.note}`);
    }
    if (fixing) report.note = `a fresh session answers the review: ${fixing.title}; messages for the agent wait until it is done`;
  }

  // --- 3a. the owner's pen notes, after the reviews so that one session at a time gets a repository
  try {
    await startNotes(cfg, state, sessions, fixes, pathOf, problems);
  } catch (e) {
    problems.push(`the pen notes could not be looked after: ${(e as Error).message.split('\n')[0]}`);
    log(`the pen notes could not be looked after: ${(e as Error).message.split('\n')[0]}`);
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
