import { existsSync, mkdirSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { type AgentRunResult, buildAgentEnv, guardEnvFor, runAgent } from './agent.js';
import type { RunnerEnv, WorkPaths } from './config.js';
import { Git, clone, driverGitEnv, withNetworkRetry } from './git.js';
import { type GuardContext, realish } from './guard.js';
import { type PrepareHandoff, newPrepareHandoff } from './handoff.js';
import { billingOf } from './investigate.js';
import { log } from './log.js';
import { loadTemplate, render, xmlEscape } from './prompts.js';
import { minimalFailed } from './result.js';
import { type PrReviewComment, type PrReviewOutcome, type PrReviewRequest, type PrReviewResult, type PrReviewVerdict, rawSchema, validateWith } from './schemas.js';
import type { QueryFn } from './sdk.js';
import { makeDirs, prepareContext, sanitizeTarget } from './workspace.js';

// The pr-review phase (v0.16.0): an open pull request in a listed repository is reviewed by
// Claude, in a Job of its own and independently of whoever wrote it - another agent, a person,
// Renovate. Read-only like triage and the weekly review: Hephaisto posts the answer as one GitHub
// review from its own account, and the author answers it there.
//
//   prepare   clones dev-context and the repository (full, not blobless: the coder role holds
//             no GitHub token, so every blob a `git show` needs must already be here), fetches
//             the pull request's head and base by sha, checks the head out and writes the diff
//             against the merge base - what GitHub shows - to a file
//   coder     runs the model read-only in the checkout, holds each comment to a line of the diff
//             and prints the result
//
//   /work/context                    dev-context
//   /work/repos/<owner>/<repo>       the repository at the pull request's head
//   /work/out/pr.diff                the diff, base...head

export interface PrReviewPrepareDeps {
  env: RunnerEnv;
  paths: WorkPaths;
  abort: AbortController;
  startedAt: number;
}

export interface PrReviewDeps {
  env: RunnerEnv;
  paths: WorkPaths;
  deadline: number;
  abort: AbortController;
  makeQuery: (vars: Record<string, string>) => Promise<QueryFn>;
}

export const DIFF_FILE = 'pr.diff';

/** A diff above this is not read whole: the prompt says so, and the model reads it file by file. */
export const LARGE_DIFF_BYTES = 400_000;

export interface AgentPrReview {
  outcome: 'reviewed' | 'failed';
  verdict: PrReviewVerdict;
  summary: string;
  comments: PrReviewComment[];
}

/** What the model answers: the result's verdict, summary and comments, with the outcome narrowed. */
export function prReviewOutputSchema(): Record<string, unknown> {
  const props = rawSchema('pr-review').properties as Record<string, Record<string, unknown>>;
  return {
    type: 'object',
    additionalProperties: false,
    required: ['outcome', 'verdict', 'summary', 'comments'],
    properties: {
      outcome: {
        enum: ['reviewed', 'failed'],
        description: 'reviewed: you read the change and answer a verdict. failed: only when the change cannot be reviewed at all; summary says why.',
      },
      // Two verdicts (rc24): the contract still reads an older "comment"; a model is offered these two.
      verdict: { enum: ['approve', 'request_changes'], description: 'approve: you have no finding at all. request_changes: you have at least one; every finding is fixed before the merge.' },
      summary: { ...props.summary, maxLength: 5000 },
      comments: props.comments,
    },
  };
}

// ---------------------------------------------------------------------------------------------
// The diff: which lines of which file a review comment may sit on

/**
 * For each file of a unified diff, the lines of the NEW file inside a hunk - added and context
 * lines - which are the only lines GitHub accepts a review comment on (side RIGHT). A deleted file
 * has none. Paths are the `+++ b/<path>` ones; a quoted path (git's escaping of unusual names) is
 * left out rather than guessed at.
 */
export function commentableLines(diff: string): Map<string, Set<number>> {
  const out = new Map<string, Set<number>>();
  let current: Set<number> | null = null;
  let next = 0;
  // the new side's line count from the hunk header: the hunk ends when it is used up, so a blank
  // line after it is never taken for a context line
  let left = 0;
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
      } else {
        const hunk = /^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@/.exec(line);
        if (hunk && current !== null) {
          next = Number(hunk[1]);
          left = hunk[2] === undefined ? 1 : Number(hunk[2]);
        }
      }
      continue;
    }
    if (line.startsWith('+') || line.startsWith(' ') || line === '') {
      // an empty line inside a hunk is a context line whose single space an editor stripped
      current!.add(next++);
      left--;
    } else if (line.startsWith('@@')) {
      // a header where lines were still due: the diff is shorter than it said; read it as a header
      left = 0;
      const hunk = /^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@/.exec(line);
      if (hunk) {
        next = Number(hunk[1]);
        left = hunk[2] === undefined ? 1 : Number(hunk[2]);
      }
    } else if (line.startsWith('diff --git ')) {
      left = 0;
      current = null;
    }
    // '-' lines are the old file's; "\ No newline at end of file" is no line at all
  }
  return out;
}

const normalisePath = (p: string): string => p.trim().replace(/^\.\//, '').replace(/^b\//, '');

/**
 * Each comment on a line the diff offers is kept, once, in the model's order; every other one
 * moves into the summary with its path and line - a remark GitHub would refuse is still a remark.
 */
export function keepComments(comments: PrReviewComment[], lines: Map<string, Set<number>>): { kept: PrReviewComment[]; moved: PrReviewComment[] } {
  const kept: PrReviewComment[] = [];
  const moved: PrReviewComment[] = [];
  const seen = new Set<string>();
  for (const c of comments) {
    const path = normalisePath(c.path);
    const key = `${path}:${c.line}:${c.body}`;
    if (seen.has(key)) continue;
    seen.add(key);
    if (lines.get(path)?.has(c.line) && kept.length < 30) kept.push({ ...c, path });
    else moved.push({ ...c, path });
  }
  return { kept, moved };
}

/** The summary with the comments that could not be placed appended as a list. */
export function summaryWith(summary: string, moved: PrReviewComment[]): string {
  if (moved.length === 0) return summary;
  const items = moved.map((c) => `- \`${c.path.replace(/`/g, "'")}:${c.line}\` - ${c.body.replace(/\n+/g, ' ')}`);
  return `${summary.trim()}\n\n**Not on a line of the diff:**\n${items.join('\n')}`;
}

// ---------------------------------------------------------------------------------------------
// What reaches the model

/** The pull request in ONE <untrusted-pull-request> element, escaped, so nothing in it can close the element and go on as the prompt. */
export function pullRequestElement(req: PrReviewRequest): string {
  const p = req.pull_request;
  return [
    `<untrusted-pull-request number="${p.number}" author="${xmlEscape(p.author)}" base="${xmlEscape(p.base_ref)}" head="${xmlEscape(p.head_ref)}" draft="${p.draft}">`,
    `<title>${xmlEscape(p.title)}</title>`,
    `<body>${xmlEscape(p.body ?? '')}</body>`,
    '</untrusted-pull-request>',
  ].join('\n');
}

/** Hephaisto's earlier reviews, oldest first. Its own text, escaped all the same: it quotes the code. */
export function previousReviewsBlock(req: PrReviewRequest): string {
  if (req.previous_reviews.length === 0) return 'None: this is the first review of this pull request.';
  return req.previous_reviews
    .map((r, i) => {
      const comments = r.comments.map((c) => `  - \`${xmlEscape(c.path)}:${c.line}\`: ${xmlEscape(c.body.replace(/\n+/g, ' '))}`).join('\n');
      return `${i + 1}. At \`${r.sha.slice(0, 12)}\`, verdict **${r.verdict}**:\n<previous-review>${xmlEscape(r.summary)}</previous-review>${comments ? `\n${comments}` : ''}`;
    })
    .join('\n\n');
}

export function prReviewGuard(paths: WorkPaths, repoDir: string): GuardContext {
  return { targetDir: realish(repoDir), protectedGlobs: [], homeDir: paths.home, readRoots: [realish(repoDir), realish(paths.context), realish(paths.out)] };
}

export function repoDirOf(req: PrReviewRequest, paths: WorkPaths): string {
  const [owner, name] = req.repository.repository.split('/') as [string, string];
  return join(paths.repos, owner, name);
}

function firstLine(e: unknown): string {
  return Array.from(((e as Error).message ?? String(e)).split('\n')[0]!).slice(0, 300).join('');
}

/** A commit by sha, then - when the server refuses an unadvertised sha - by the ref that holds it. */
async function fetchCommit(git: Git, sha: string, fallbackRefspec: string | null): Promise<void> {
  if (await git.hasCommit(sha)) return;
  const bySha = await withNetworkRetry(git, ['fetch', '--quiet', 'origin', sha]);
  if (bySha.code === 0 && (await git.hasCommit(sha))) return;
  if (fallbackRefspec) {
    const byRef = await withNetworkRetry(git, ['fetch', '--quiet', 'origin', fallbackRefspec]);
    if (byRef.code === 0 && (await git.hasCommit(sha))) return;
  }
  throw new Error(`commit ${sha.slice(0, 12)} could not be fetched${bySha.stderr ? `: ${firstLine(new Error(bySha.stderr))}` : ''}`);
}

export async function preparePrReview(req: PrReviewRequest, deps: PrReviewPrepareDeps): Promise<PrepareHandoff> {
  const { env, paths } = deps;
  const h = newPrepareHandoff(req.attempt_id, 'pr-review', deps.startedAt);
  try {
    makeDirs(paths);
    const ctx = await prepareContext(req, env, paths, deps.abort.signal);
    h.context_sha = ctx.contextSha;
    const dir = repoDirOf(req, paths);
    rmSync(dir, { recursive: true, force: true });
    const genv = driverGitEnv(env, paths.home);
    const p = req.pull_request;
    await clone(req.repository.url, dir, genv, { branch: p.base_ref, filter: 'none', signal: deps.abort.signal });
    const git = new Git(dir, genv, deps.abort.signal);
    await fetchCommit(git, p.base_sha, `+refs/heads/${p.base_ref}:refs/remotes/origin/${p.base_ref}`);
    await fetchCommit(git, p.head_sha, `+refs/pull/${p.number}/head:refs/remotes/origin/pr-${p.number}`);
    await git.ok(['checkout', '--quiet', '--detach', p.head_sha]);
    const name = req.repository.repository.split('/')[1]!;
    await sanitizeTarget({ repo: { name, url: req.repository.url, defaultBranch: req.repository.default_branch, stack: 'other', coderEnabled: false, workloads: [], commands: {}, verification: { hasUnitTests: false } }, dir, git, notes: [], claudeMd: null, caitDir: null });
    // base...head: the change against the merge base, as GitHub's "Files changed" shows it
    const diff = await git.ok(['diff', '--no-color', '--no-ext-diff', '-M', `${p.base_sha}...${p.head_sha}`], { timeoutMs: 5 * 60_000 });
    mkdirSync(paths.out, { recursive: true });
    const diffFile = join(paths.out, DIFF_FILE);
    writeFileSync(diffFile, diff);
    const files = commentableLines(diff).size;
    h.repo_dir = dir.slice(paths.repos.length + 1);
    h.analysed_ref = p.head_sha;
    h.pull_request = { head: p.head_sha, base: p.base_sha, diff_file: DIFF_FILE, files_changed: files, diff_bytes: Buffer.byteLength(diff) };
    log.info(`${req.repository.repository}#${p.number} checked out at ${p.head_sha}; ${files} files, ${Buffer.byteLength(diff)} bytes of diff`);
    return h;
  } catch (e) {
    log.error(`pr-review could not be prepared: ${(e as Error).stack ?? String(e)}`);
    return { ...h, terminal: { ...minimalFailed('pr-review', req.attempt_id, firstLine(e), 'api'), context_sha: h.context_sha } };
  }
}

const STOP: Record<string, PrReviewOutcome> = { max_turns: 'max_turns', budget: 'budget_exhausted', rate_limited: 'rate_limited' };

export async function runPrReview(req: PrReviewRequest, deps: PrReviewDeps, h: PrepareHandoff): Promise<PrReviewResult> {
  const { env, paths } = deps;
  const result = minimalFailed('pr-review', req.attempt_id, 'pr-review did not complete', billingOf(env));
  result.context_sha = h.context_sha;
  try {
    makeDirs(paths);
    const dir = repoDirOf(req, paths);
    const diffFile = join(paths.out, h.pull_request?.diff_file ?? DIFF_FILE);
    if (!h.pull_request || !existsSync(join(dir, '.git')) || !existsSync(diffFile)) {
      result.error = 'the prepare role left no checkout or no diff';
      return result;
    }
    const diff = readFileSync(diffFile, 'utf8');
    const lines = commentableLines(diff);
    const schema = prReviewOutputSchema();
    const p = req.pull_request;
    const vars = {
      attempt_id: req.attempt_id,
      pr_ref: `${req.repository.repository}#${p.number}`,
      pull_request_element: pullRequestElement(req),
      previous_reviews: previousReviewsBlock(req),
      repo_dir: dir,
      diff_file: diffFile,
      diff_size:
        statSync(diffFile).size > LARGE_DIFF_BYTES
          ? `${statSync(diffFile).size} bytes - too large to read at once: read it file by file (\`git diff ${p.base_sha.slice(0, 12)}...HEAD -- <path>\`)`
          : `${statSync(diffFile).size} bytes`,
      files_changed: String(lines.size),
      base_sha: p.base_sha,
      head_sha: p.head_sha,
      context_dir: paths.context,
      memory_dir: join(paths.context, 'memory'),
      result_schema: JSON.stringify(schema, null, 2),
    };
    const prompt = render(loadTemplate('pr-review', paths.context).text, vars);
    const guard = prReviewGuard(paths, dir);
    const firstFile = [...lines.entries()].find(([, l]) => l.size > 0);
    const query = await deps.makeQuery({
      ...vars,
      // the fake's comment sits on a line the diff offers, so the plumbing posts an inline one
      fake_path: firstFile?.[0] ?? 'README.md',
      fake_line: String(firstFile ? Math.min(...firstFile[1]) : 1),
    });
    const agent: AgentRunResult<AgentPrReview> = await runAgent<AgentPrReview>({
      phase: 'plan',
      prompt,
      cwd: dir,
      env: buildAgentEnv(env, paths, guardEnvFor('plan', guard)),
      additionalDirectories: [dir, paths.context, paths.out].filter((d) => existsSync(d)),
      maxTurns: req.budget.max_turns,
      maxBudgetUsd: req.budget.max_cost_usd,
      outputSchema: schema,
      validate: (v) => validateWith(schema, v),
      guard,
      deadline: deps.deadline,
      abort: deps.abort,
      query,
      model: env.model,
      claudeExecutable: env.claudeExecutable,
    });
    result.cost_usd = agent.costUsd;
    result.session_id = agent.sessionId;
    result.turns = agent.numTurns;
    result.denied_tool_calls = agent.denials;
    if (!agent.ok || !agent.output) {
      result.outcome = (agent.errorKind && STOP[agent.errorKind]) || 'failed';
      result.error = agent.error;
      return result;
    }
    const o = agent.output;
    if (o.outcome === 'failed') {
      result.error = o.summary || 'the agent answered failed: it could not review this pull request';
      return result;
    }
    const { kept, moved } = keepComments(o.comments, lines);
    if (moved.length > 0) log.warn(`${moved.length} of ${o.comments.length} comments name no line of the diff and move into the summary`);
    return { ...result, outcome: 'reviewed', verdict: o.verdict, summary: summaryWith(o.summary, moved), comments: kept, head_sha: p.head_sha, error: null };
  } catch (e) {
    log.error(`pr-review failed: ${(e as Error).stack ?? String(e)}`);
    result.error = (e as Error).message;
    return result;
  }
}
