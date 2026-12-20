# The Hephaisto runner

Runs on the developer machine that holds the coding agents (agent-deck) and the development
cluster. Hephaisto in the cluster never reaches this machine: the runner pulls.

Every `intervalSeconds` it

1. asks Hephaisto which issues an agent should work on (`GET /api/runner/work`): the open board
   issues carrying the agents' label (`agent`), which the planner's **hand to an agent** puts on -
   and, with `github.agents.autoStart`, Ready issues labelled `agent-ready`; and, with
   `github.deployments`, an issue whose merge is in production and is to be checked (`check: true`,
   open or closed): a session started for one is told to check it read only, not to implement;
2. starts an `agent-deck` session titled `owner/repo#n` in group `hephaisto/tasks` for each issue
   that has none, in the repository's checkout - one agent per repository at a time. With a
   Hephaisto of v0.17.0-rc3 or later (`humanTitles: true` in the work) the title is the identifier,
   a space and the issue's first words (`TrueRelevance/CaitCsvExporter#58 OOM in scratch rebuild`,
   six words or 40 characters at most), and a session still titled by the identifier alone is
   renamed once per start. Sessions are matched by the identifier followed by the end or a space,
   never by the whole title, so bare titles and renamed issues keep their session;
3. hands each session the messages sent to its agent from the planner (comments of Hephaisto's
   account with the agent-message marker) that it has not handed on yet - once, when the agent's
   turn is over, or in the first message of a session it starts;
4. finds each session's pull request (the one whose description says `Part of owner/repo#n`; older ones `Closes`) and,
   when the agent's turn is over, hands the newest round's reviews on - once, together, and only
   when Hephaisto lists the head as having every review it gets (`reviewed` in the work; an older
   Hephaisto lists none and each is handed on as it comes). Since rc26 they go to a **fix
   session**, not to the issue's session: a fresh agent-deck session in group `fixGroup`
   (`hephaisto/tasks`), titled `fix owner/repo#pr round r for owner/repo#issue`, in the
   pull request's checkout, whose one message carries the pull request, the checkout and branch,
   the issue, the reviews and the rules (push once; decline with reasons; a finding against the
   owner's decisions goes back to the owner; nothing for input the data cannot produce or for
   behaviour already on main). It writes `~/.config/hephaisto-runner/fixes/<title>.done` when it
   is done, and is removed then - or once its turn has been over for 20 minutes, or it stopped.
   Since rc29 the line starts with `done:` or `stopped:`. A session that stopped, broke or went
   quiet without a `done` line did not answer its round: its reviews are handed on again, once,
   and a second stop of the same round is a problem on /agents for a person. No fix session starts
   in a checkout with uncommitted changes to tracked files - the round waits, and /agents names
   the files. A fix session that could not be launched is tried again after 10 minutes, not on
   every pass; until then the wait is one problem on /agents, with agent-deck's reason (#361).
   While it lives, the issue's session is handed nothing (planner messages wait), no other fix
   session starts in that repository, and none starts while another issue's agent runs there;
5. starts a read-only session for each incident Hephaisto investigates on this machine first
   (v0.17.0, `investigations` in the work), titled `<namespace>/<workload> investigation <attempt>`,
   in the workload's checkout or `checkoutRoot`; hands its answer file on
   (`POST /api/runner/investigation`) and removes it, and removes a session Hephaisto no longer
   waits for;
6. opens the empty sessions the owner asked for with **open in Claude Code** on an issue's or an
   incident's page (v0.17.0-rc3, `open` in the work): in group `ownerGroup`
   (`me`), titled `owner/repo#n <words>` or `incident <id8> <words>`, in the issue's
   checkout or `checkoutRoot`, with no prompt and no message. A live one for the identifier is
   left as it is; an archived or stopped one is brought back rather than doubled. The owner's group
   is not the agents': it counts toward no one-per-repository limit, gets no message or check, and
   is never removed by the runner;
7. reviews pull requests (#343, `reviews` in the work), every model's since #346: takes each review
   (`POST /api/runner/reviews/<attempt>/start`), clones the repository into a review slot,
   `~/.config/hephaisto-runner/reviews/slot-<n>/repo` - borrowing the local checkout's objects,
   never touching it - with dev-context beside it, and starts an agent-deck session there in group
   `reviewGroup` (`hephaisto/reviews`), titled `review owner/repo#n round r <attempt>` or
   `second opinion ...`: Claude Code for Claude's models and the coder's default, Codex (sandboxed
   to the checkout and the answer directory, never asking) for OpenAI's. The session reads
   Hephaisto's review prompt (`runner/prompts/pr-review.md`) from
   `slot-<n>/out/prompt.md` and writes its answer to `slot-<n>/out/answer.json`; the runner holds
   each comment to a line of the diff and hands the answer back (`POST /api/runner/review`), then
   removes the session and empties the slot. Hephaisto posts it. `reviewConcurrency` reviews run at
   a time, a pass does not wait for them, and a restart removes the sessions it left. A review that
   carries a credential is not handed on. There is no other place it runs (rc25): one nobody
   takes in time is asked again, one that failed here fails its head until it is retried.
   A slot's path never changes, so each is trusted once: agent-deck does it for Claude; Codex asks
   "Trust this folder?" the first time it reviews in a slot - answer it in the session once;
8. runs Hephaisto's tasks (rc25, `tasks` in the work): what in-cluster coder Jobs did before - a
   code fix's **plan** and **implement** phases and the **weekly review**'s batches (#312). It takes
   each (`POST /api/runner/tasks/<attempt>/start`, which answers the deadline) and starts a Claude
   session in group `taskGroup` (`hephaisto/tasks`), titled by Hephaisto
   (`plan owner/repo#n <attempt>`, `implement ...`, `weekly review batch i of n <attempt>`), in
   `~/.config/hephaisto-runner/tasks/slot-<n>`: the request in `out/request.json`, dev-context in
   `context/`, and for a plan or an implementation a clone of the repository in `repo/` (borrowing
   the local checkout's objects) - a plan at the commit the incident's image was built from when
   its tag names one, an implementation on its assigned branch `hephaisto/codefix-<id12>`. The
   prompt (`runner/prompts/<kind>.md`) tells the session to write
   `out/answer.json`; the runner adds the contract's bookkeeping and answers
   (`POST /api/runner/tasks/<attempt>`). For an implementation the session only commits: the
   runner checks the branch, a clean tree, at least one commit and no protected path
   (`.github/**`, `.claude/**`, `Dockerfile*`, ...), then pushes that one branch and opens the pull
   request, ready for review, with the session's description and `Part of owner/repo#n`.
   `taskConcurrency` tasks run at once. A task waits in Hephaisto until a runner takes it; a
   Hephaisto restart forgets it, and the attempt or batch fails;
9. writes a **packet** for each pull request `packets.list` names: the two pages the owner decides from
   on the e-reader. A read-only Claude session in `reviewGroup`, titled `packet owner/repo#n <head>`, writes it from
   the pull request, its reviews, its issue and its checks (`prompts/packet.md`); the runner checks that every part
   is there, appends a diff of up to 150 lines, refuses one that carries a credential, and gives it to
   `packets.queue`. One per head, one at a time, in a review slot's place;
10. does what the **owner's pen notes** ask: `notesCommand` names the notes that came back, and for each
   a fresh session starts in group `fixGroup`, titled `notes owner/repo#n note <id> for <issue>`, with
   the notes as they were written (`prompts/notes.md`). It follows the rules of a fix session: one per
   repository, closed by its `.done` file, tried once more when it stopped. At most two at once, held back
   by no limit. The session that made the document gets the notes itself while it lives. A ticked
   "Approve" that names the merge merges the commit the packet was written for, once its checks are green. Notes from before the runner first asked are left alone;
11. reports the sessions to Hephaisto (`POST /api/runner/report`), shown on `/agents` - the
   owner's group as `owned`.

An investigation session calls the investigation's own tools through the runner:

```sh
node runner/hephaisto-runner.ts call <attempt, 32 hex> <tool> '{"namespace": "shop", "name": "api"}'
node runner/hephaisto-runner.ts call <attempt> <tool> -      # the arguments on stdin
```

It prints the tool's answer (`[step <id>] <tool>` first) and fails on a refusal. It reads the same
`config.json`, so put `cloudflareAccess` there rather than only in the environment.

It never merges and never closes anything, and it pushes only an implementation task's own
branch. Each agent is told the same: a person merges.

## Setup

Needs Node 22.6+ (it runs `hephaisto-runner.ts` as it is, with no dependencies), `gh` signed in
as an account in `github.agents.logins`, `agent-deck`, and `tmux` - and for reviews by an OpenAI
model the Codex CLI signed in (`codex login`; `codex exec` reads `~/.codex/auth.json`). It runs from
its place in the repository: the review and task prompts are read from `prompts/` beside it.

```sh
mkdir -p ~/.config/hephaisto-runner
cp runner/config.example.json ~/.config/hephaisto-runner/config.json   # then edit it
node runner/hephaisto-runner.ts --once     # one pass, to see it work
runner/start.sh                            # in tmux, for good
```

| Key | |
|---|---|
| `hephaistoUrl` | the console's address |
| `runner` | the name `/agents` shows; the host name by default |
| `group` | the agent-deck group its sessions live in; only those are its own |
| `ownerGroup` | the agent-deck group of the owner's empty sessions (default `me`, which may hold their other sessions too); the runner opens the empty ones, reports those of an issue or incident, and does nothing else with them |
| `checkoutRoot`, `checkouts` | where a repository is checked out: `checkouts[owner/repo]`, else `<checkoutRoot>/<repo>`. No checkout, no agent - `/agents` says so |
| `sharedRepositories` | repositories whose issues are worked on elsewhere - a planning repository (default `["TrueRelevance/planning"]`): their agents are not held to one per repository (rc7) |
| `model` | the model of a Claude session Hephaisto names none for: investigations, analyses, issues, fixes, packets (default `claude-opus-5-5`); the owner's empty sessions keep the machine's default |
| `autoMode` | start Claude with `--permission-mode auto` (default true) |
| `dryRun` | decide and log, start and send nothing (also `HEPHAISTO_RUNNER_DRY_RUN=1`) |
| `codex` | the Codex CLI that reviews with an OpenAI model (default `codex`, from `PATH`) |
| `reviewGroup` | the agent-deck group of the review sessions (default `hephaisto/reviews`); none of the agents' rules reaches it |
| `reviewConcurrency` | reviews that run here at once, and so the number of review slots (default 2) |
| `reviewMinutes` | how long one review may take before it is given up (default 25, within Hephaisto's 30) |
| `taskGroup` | the agent-deck group of the task sessions (default: `group`); their titles keep the agents' rules off them |
| `fixGroup` | the agent-deck group of the fix sessions that answer a round of reviews (default: `group`, rc26); their titles keep the agents' rules off them |
| `maxTasks` | live sessions of work - issues, fixes, tasks - above which no new issue and no new task starts (default 4). Fixes, deployment checks, analyses and investigations are never held back |
| `waitingCommand`, `waitingLimit` | a command that prints how many things wait for the owner (`["~/work/scripts/today", "--waiting"]`), asked every ten minutes; above the limit (default 10) no new issue and no new task starts |
| `packets` | `{"list": [...], "queue": [...], "send": [...]}`: the commands that name the pull requests needing a packet, take a finished one for the next batch, and (`send`, optional) put the answer to pen notes in front of the owner at once. Without it none are written; without `send` the answer is queued too |
| `notesCommand` | the command that prints the owner's pen notes as JSON (`["~/work/scripts/boox", "notes"]`). Without it nobody acts on them |
| `taskConcurrency` | Hephaisto's tasks (plans, implementations, weekly review batches) that run here at once (default 2). A task session runs in auto mode, so its model (`codeFix.model`) has to have it: a Haiku session stops at its first permission prompt and answers nothing |
| `cloudflareAccess` | `{"clientId": "…", "clientSecret": "…"}`: a Cloudflare Access service token, when the console's host is behind Access (also `CF_ACCESS_CLIENT_ID` / `CF_ACCESS_CLIENT_SECRET`). Without it every request is a redirect to the Access login, and the runner says so |

agent-deck has a cap of its own per group (`max_concurrent`, 1 for a new group), and an issue's
session holds a place while its issue is open, idle too. A launch into a full group is only
queued, and a queued session never starts by itself (#351). So the runner keeps the limits above
and lifts agent-deck's cap on its groups (`group`, `taskGroup`, `fixGroup`, `reviewGroup`: 0, no
cap) when it starts. A group that does not exist yet is lifted on a later pass. A session that is
queued anyway is started on the next pass, with its launch message. The owner's group is left alone.

Its credential is `gh auth token`, sent to Hephaisto as a bearer token. Hephaisto asks GitHub
whose it is and accepts the login only when it is in `github.agents.logins`; it keeps no token.

What it remembers - which reviews each session was handed - is
`~/.config/hephaisto-runner/state.json`. Delete it and every newest review is handed on again.

Tests: `node --test runner/test/runner.test.ts`.

The review prompt end to end, with real models (rc24): `node runner/e2e/review-verdicts.ts`. It
builds a small fixture repository - a change with a planted last-day defect, a copied helper and a
test that passes regardless; a clean change; and two second rounds, one with a wrong finding the
author answered rightly and one with a defect the author answered wrongly - and has every model
review each through `runReview`, in review slots 90-97 and the agent-deck profile
`hephaisto-e2e`. Nothing reaches GitHub or Hephaisto. Codex must trust those slots'
`repo` folders in `~/.codex/config.toml`, as it trusts slots 0-3. About ten minutes.
