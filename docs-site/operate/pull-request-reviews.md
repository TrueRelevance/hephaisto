# Pull request reviews

*New in v0.16.0. Off by default.*

Every open pull request of the listed repositories is reviewed by a model - Claude, or since #343
an OpenAI model - in a read-only session on the developer machine, **independently of whoever
wrote it** - a person, a coding agent, a bot - and the review is posted on GitHub from
Hephaisto's account. The author answers it there: fixes and pushes, or replies. A new push is
reviewed again, with the earlier reviews in hand, until a limit; after that a person takes over.

**Bigger rounds, not more of them.** A pull request is reviewed once it has been quiet for
`settleFor` (five minutes): an author answering a review pushes a fix, merges its base and replies on
the threads in a burst, and one round reviews all of it. A head that moved without changing the pull
request's own diff - its base merged in, as in a stack of pull requests where a fix lands in the one
below - is no new round: each review carries a hash of the lines the change adds and removes, and an
equal hash means it was reviewed already (rc26: hunk positions and context lines are left out, so
a base that moved them counts no more).

**A stacked pull request waits for its base** (rc26). One whose base branch is the head of another
open pull request is not reviewed until that one's newest review approves its current head, or it
is merged. Until then it shows *waits for its base* on the agents & PRs page, with the pull request
it is stacked on, and `review: waits for base` on GitHub. On planning#235 every fix of a base was
merged up into the pull request stacked on it and started a round there too.

**Review now.** When the author is done and you want the review before the five minutes are over,
a waiting pull request on the agents & PRs page has *review now* for an approver. It skips only the
wait: a head or a change that has its review is not reviewed twice, and the rounds and the places
on the developer machine still count. *Review again* is the one for a head that has its review.

## Who reviews

*New in v0.17.0 (#343).* The agents & PRs page has a **reviewer** and a **second opinion**, set by
an approver and kept in the database. They apply from the next head on: a head that has its review is
not reviewed again because the choice changed (*review again* is for that).

- **The reviewer** writes the review that counts - its verdict decides whether the pull request is
  ready. The runner takes the review, checks the pull request out in a directory of its own and
  starts a session there: **Claude Code** for a Claude model (`claude-…`, or none for Claude's
  default on that machine), the **Codex CLI signed in on that machine** for an OpenAI model
  (`gpt-…`), with the same prompt and the same rules. Nothing is billed per review; the machine's
  Claude subscription or ChatGPT sign-in pays.
- **The second opinion** is another model that reviews the pull request's **first round** - the
  same head as the reviewer - and posts its own review beside the first, headed *second opinion
  by …*, always as a comment, so it never blocks on its own. From round 2 on only the reviewer
  reviews (rc26): on planning#235's ten pull requests the second opinion found a few of the best
  defects on its first pass and new small things on every head after it. The page shows both
  verdicts and how often the two agreed. A second opinion that asks for changes keeps the first
  round's head from *ready for you*; the author's agent is handed both reviews together, only once
both are in, in a fresh session (rc26).

**Without the machine, reviews wait.** There is no other place a review is written since rc25.
With no runner reported lately, a review is not asked at all and the pull request shows
*waiting for the developer machine: no runner reported lately*. One no runner takes within
`runnerPickUpWithin` (ten minutes) is asked again on the next pass, as a new attempt. One that
fails there, or whose answer does not come within `runnerDeadline`, fails for that head: the
reviewer's is asked again after an hour, a second opinion is left out for that head.

Before a review is handed on, the runner looks for credentials in it - a GitHub token, an API key,
a private key, its own secrets - and does not hand on one that carries any: the session reads the
whole machine, and a pull request is somebody else's text that could ask it to quote a file. That
review fails for its head.

Each review carries a second marker, `<!-- hephaisto:pr-review-by model=… second=… -->`, before
the review's own, which an older Hephaisto or runner skips.

## How a review happens

1. Every `pollInterval` (two minutes) Hephaisto lists the open pull requests of each repository
   in `github.pullRequestReview.repositories`, and reads the reviews of each whose head it has not
   seen reviewed. An entry `owner/*` stands for every repository of the owner that is not
   archived: its open pull requests are ONE GraphQL search (a page per hundred), not a list per
   repository - with a hundred repositories, a list each on every poll would be more than the
   token's 5,000 requests an hour. A pull request nothing happened on for `quietFor` is skipped -
   no review, no read, its labels left alone - until it moves again.
2. A head without a review of Hephaisto's is asked of the developer machine, at most
   `maxConcurrentJobs` at once (the longest-waiting first, a pull request's first review before a
   second opinion). The runner takes it, fetches the pull request's head and base by commit into a
   directory of its own, and starts a read-only session in the review group with the prompt
   `runner/prompts/pr-review.md` (or dev-context's `prompts/pr-review.md`). Nothing it does is
   written anywhere; the runner posts nothing itself.
3. The model answers a verdict - *approve* or *request changes* - a summary, and comments on lines
   of the diff, each **blocking** or **non-blocking** (rc26). Only a blocking finding asks for
   changes; a non-blocking remark starts with *Non-blocking:* and may stand beside an approval. Never
   a finding: behaviour already on the default branch that the pull request does not make worse,
   input the stored data cannot produce, and what contradicts the owner's decisions on the issue
   the pull request is part of - the runner hands the review that issue with its comments, and
   such a point goes under *For the owner* in the summary. From round 2 on the review checks the
   earlier findings, reads only what changed since its last review in the pull request's own
   files, and raises only blocking findings. The runner keeps a comment only on a line GitHub
   accepts one on (an added or context line of a hunk); every other one moves into the summary
   with its path and line.
4. Hephaisto posts ONE review on the head that was reviewed. If GitHub refuses a comment's line
   anyway, the review is posted again with every comment in its text.

Nothing about a pull request is stored. Each review ends in a marker
(`<!-- hephaisto:pr-review sha=… verdict=… round=… -->`), and a review counts as Hephaisto's when
its account wrote it and it carries one. A restart reads the reviews again.

## What is yours to review

A pull request is **ready for you** when Hephaisto's newest review is on its current head and found
nothing blocking - or when the reviewer's rounds are used up. Hephaisto keeps the label
`ready-for-review` (`readyLabel`) on exactly those and takes it off when a new head arrives, so
`is:open label:ready-for-review` on GitHub, or a gh-dash section with that filter, is the list.

The agents & PRs page (`/agents`; `/pullrequests` shows the same page) lists every pull request
with its state in one word and whose turn it is, in the order a person works: **you** (ready for
review, or out of rounds), **Hephaisto** (review queued, in review - round *n* of 5 - or failed),
the **author** (review remarks to answer, skipped drafts and authors), and last what was merged or
closed in the past seven days, with its deployment. The navigation's badge counts the first.
Pull requests that need the owner are on the today page too.

## What the verdict does

| Verdict | Posted as |
|---|---|
| request changes | *changes requested* |
| comment | a comment |
| approve | a comment, unless `approve: true` - then an approval |

GitHub refuses *changes requested* and *approval* on a pull request the account opened itself;
there every review is a comment. Leave `approve` off unless the account may count toward a
branch protection's required approvals.

## Light review

*New in v0.17.0 (#362).* A pull request that holds only an analysis or a plan gates nothing, and
a full review of it costs time and quota. `light` names, per repository, the paths such work lives
in. A pull request whose **every** changed file (a renamed file's former name too) matches one of
its repository's paths gets a light review:

- **one round**: a push after it is no new round, and *review again* is refused;
- **no second opinion**;
- **advice**: posted as a comment whatever its verdict, headed *Hephaisto light review*, and the
  pull request is *ready for you* right after it - with the ready label, and *review: rounds used
  up* (or *approved*) for a status.

Everything else - the settle time, the labels, the statuses - is as for any pull request. One that
also touches any other file gets the normal review. A path is a glob from the repository's root,
matched whole: `*` is any part of one name, `**` any number of directories, so `*.md` is the
Markdown files at the root and `**/*.md` every one. The repository is matched without regard to
case. Empty (the default): no pull request gets a light review.

```yaml
github:
  pullRequestReview:
    light:
      - repository: TrueRelevance/planning
        paths: ["analyses/**", "docs/**", "*.md"]
```

## Configuration

```yaml
github:
  pullRequestReview:
    enabled: true
    repositories:
      - TrueRelevance/*        # every repository that is not archived; or owner/repo, one by one
    pollInterval: "00:02:00"
    maxConcurrentJobs: 2     # reviews with the developer machine at once
    maxReviewsPerPullRequest: 5
    settleFor: "00:05:00"     # quiet this long before a head is reviewed
    quietFor: "14.00:00:00"   # skipped when nothing happened for this long; "00:00:00" (default): off
    readyLabel: ready-for-review
    includeDrafts: false
    skipAuthors: [renovate[bot]]
    approve: false
```

Who reviews is not a value here but the page's choice (#343). The models it offers are Opus 5.5,
Fable 5.2, GPT-6.3 Astra (rc28), GPT-6.2 Astra and GPT-6.2 Sol - a `claude-…` id reviews in Claude Code, any other
through Codex. A session reasons at `high`; a runner has ten minutes to take a review and thirty
to answer it. These have no chart value; `GitHub__PullRequestReview__Models__<n>__Id` / `__Label`,
`__RunnerReasoningEffort`, `__RunnerPickUpWithin` and `__RunnerDeadline` in the agent's environment
change them. An OpenAI model needs `codex` signed in on the runner's machine (`codex login`).

It needs [coding agents](./agents) on (`github.agents.enabled`, and a runner that reports), the
runner's machine able to fetch each repository with its own `git` sign-in, and the agent's own
token (`secrets.github`) with **Pull requests: read and write** on each repository (classic:
`repo`).

The agents & PRs page in the console lists every open pull request with where it stands - waiting,
reviewing, reviewed, a person's turn, skipped or failed - and links to its newest review.
`GET /api/reviews` answers the same; `POST /api/reviews/pass` (approver) looks at once.
`GET /api/reviews/reviewer` names the reviewer, the second opinion and the models offered;
`PUT /api/reviews/reviewer` (approver) sets them: `{"model": "gpt-6.2-astra", "secondModel": "claude-opus-5-5"}`,
`null` for Claude's default on the developer machine and for no second opinion.

A review that fails is not asked again for the same head for an hour, so a pull request that
cannot be fetched costs one attempt an hour, not one a pass.
