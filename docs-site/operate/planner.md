# The planner

*New in v0.15.0. Off by default.*

A project board drifts because nobody walks it. Statuses are set by hand, finished work stays
open, and the question "what do I do today" is answered by scrolling. The planner is a page of the
console, `/planner`, that goes through the open issues of **one GitHub project** with a person:
one issue at a time, with the reason it is in front of them and every action it can take.

It needs [GitHub issues as work](./github-issues) to be enabled, because it uses the agent's GitHub
token. It reads the board at startup and every two minutes after, so opening the page takes the
board it already has instead of waiting for GitHub (a board of 170 issues is about 13 seconds of
paged GraphQL, roughly four points of the token's GraphQL budget). Those reads are the only thing
it does by itself: every write is one click of a person who holds the console's approver role, and
"refresh" reads while you wait.

## The today page, and planning

Since v0.17.0 the console opens on **today** (`/`): everything happening now, in four parts -
*needs you*, *running now*, *planned today, not started*, *done recently* (today and yesterday).
The issues of the day are there at their stage (below), and beside them everything no issue of
the day stands for: agent sessions and queued issues ([coding agents](./agents)), pull requests in
Hephaisto's review ([pull request reviews](./pull-request-reviews)), deployments being followed
([deployments](./deployments)) and incidents with a signal since yesterday (open ones that went
quiet before that are one row, leading to the incident list). Every row has one state word, who is
up - *you*, *agent*, *Claude*, *Hephaisto*, *CI*, *author* or *nobody*, as a glyph, a word and a
colour - since when, and one next action. The page follows all of them as they change.

*Planning* (`/planner`) opens on **plan the day**; *backlog*, *new issue* and *search* are beside
it, and the weekly review has [its own page](./planner#the-weekly-review). `/planner?view=today`,
the planner's today view until v0.16.0, leads to the today page.

**Plan the day.** One issue: why it is here, what its author wrote, the facts a person decides by,
and a button for everything that can be done about it. *Today*, *not today* and closing go on to
the next issue; a closed issue's card is one step back and says what was done. Beside it the day
as it stands — what is planned, what was put away, what comes next — and below it the day's lists:
the issue worked on now, what is planned for today, what is left over, what was put away and what
is planned for a later day, each with its buttons.

The issue's description is shown under its title as rendered markdown, with its comment count and
its labels. Somebody else wrote it, so the rendering has three rules: none of the author's own
HTML (it shows as the characters it is), a link only to http(s) or mailto (opening in a new tab,
without an opener), and no image loaded - an image becomes a link to it. The same holds for
comments, Claude's analysis and a pull request's description.

Issue references are links, as on GitHub: `#12` in the issue's own repository, `owner/repo#12`,
and the address of an issue or a pull request. One that is on the board opens its page in the
console, in the same tab - an epic's list of work leads to each piece of it; any other goes to
GitHub. Inside code and inside a link nothing becomes one. The card lists an issue's sub-issues
the same way, each a link, and its parent is a link back up. *Hide description* puts
it away for the whole walk, and the browser remembers that.

**The day's lists.** At the top is what is **active**: the one issue being worked on right now, with
*details*, *close: done*, *stop working on it* and *not today*. *Work on it* on any row planned
for today makes that one active and stops the one before - there is only ever one, for the whole
board, as the day is the board's. A left-over issue is planned for today again when it is started.
The active issue is in no list below it. Then what is **left over**: planned on an earlier day and still open, the oldest
first, each saying when it was planned (*yesterday*, or the day) with *today* (keep it for today),
*not today* (until tomorrow), *off the plan* (neither label), *close: done* and *details*. Then
what is planned today, with its state, *work on it*, *close* and *not today* on each row; what was
put away, each with *back to today*. Every comment, analysis and step in the
details says when: `14:05` today, `yesterday 14:05`, else `2026-11-28 14:05`, in the browser's
time zone (Europe/Berlin until the browser said its own), with the full UTC time as its title. A row reads by the issue's title, which
leads to its details; the reference, type and reason are small beneath it. *Details* on a row - on the today page, a row's title - opens
**the issue's own page** (v0.17.0-rc3), `/issue/owner/repo/n`: its state and its actions (*mark done*, *analyse and plan*,
*hand to an agent*, *work on it*), its description, its labels, the same buttons as *plan the day*, its coding agent,
its pull requests with Hephaisto's review rounds (*2 of 5 review rounds*, the last verdict), the deployment's timeline
with the next check due, a timeline of everything that happened to it - opened, handed to an agent, Claude asked and
answered, pull requests, reviews, deployment steps and checks, closed - each with whose turn it was, below it the labels the issue and each of its pull requests have on GitHub with their
colours (rc27; a pull request's as Hephaisto's reviewer last read it), the comments with
their times, Claude's newest analysis and plan, the line that hands it to Claude Code - `Execute github issue
owner/repo#n` - with a copy button, and [**open in Claude Code**](./agents#open-in-claude-code-v0-17-0-rc3). An issue
that is not on the board has a page too, with what the agents, the reviewer and the deployments know of it. The side
panel of v0.17.0 is gone: its address, `/?detail=<item>`, leads to the issue's page.

**New issue.** A title, a description in markdown, a button per repository it may be opened in, one
per issue type of the organisation, one per option of every field of the board, and its day:
none, today, not today, tomorrow, next week or backlog. *Open issue*
opens it as the agent's account, puts it on the project and sets the fields chosen; with *ask
Claude* ticked, Claude is asked about it next. The form keeps the repository and the type for the
next issue.

**Search.** The board's issues, open, closed or both, by every word of a title, a description, a
label or a reference (`#88` for a number). A hit opens in detail like an issue of the day; a
closed issue's card offers no button, and it can still be commented on. `?q=` and `?state=` are in
the address, so a search can be linked.

Every detail view shows the issue's **comments**, rendered the same way, and a box to write one.
It is posted by the agent's account and ends with *Written by &lt;name&gt; in Hephaisto's planner*;
the audit row is `planner.comment`.

When Hephaisto was handed the issue as work ([GitHub issues as work](./github-issues)), the box has
the three things an approver says on the issue as buttons beside *post comment*:

| Button | Is | With what is written in the box |
|---|---|---|
| **approve plan** | `/approve` | - |
| **reject plan** | `/reject` | the reason |
| **replan** | `/replan` | the answer: posted on the issue first, and given to the new plan |

They go through the same doors as the code-fix page and the API, with the same refusals: approve
and reject only while a plan waits, replan not while a session plans or implements or once a pull request is open. A
comment written in the planner is given to a replan as that person's: it begins with a hidden
marker only the agent's account can write, and the planner writes it only for an approver.

**All open.** Everything that is open, grouped under its top-level issue with that issue's
progress, sub-issues one step in under their parent, a *today / not today* switch on every row and
a filter per field of the board.

## Why an issue is in front of you

Four reasons, from facts GitHub states. None of them knows what your board calls its columns.

| Reason | When |
|---|---|
| **merged, still open** | every pull request that names the issue is merged, none is open, and the issue is open |
| **every sub-issue done** | the issue has sub-issues, all of them are closed, and it is open |
| **pull request quiet** | a pull request that names the issue is open and nothing happened on either for `staleAfterDays` |
| **a required field is empty** | one of `requiredFields` has no value on the item |

A pull request *names* an issue when GitHub lists it as closing the issue, or when its description
says `Closes`, `Fixes`, `Resolves` or `Part of` followed by the issue (`#12` in the same
repository, `owner/repo#12`, or the issue's address). A pull request that merely mentions an issue
does not count. An issue that has sub-issues is judged by them, not by pull requests.

The walk goes through what asks for a decision first, in the order of the table; then everything
else, by the options of the field named **Priority** (the first option first) and by the columns
of the field named **Status** from the last to the first. A board without fields of those names is
walked by repository and number.

*Walk through* chooses what the walk holds and in which order:

| Walk | Holds | Order |
|---|---|---|
| newest first (the default since rc7) | all open issues | by when the issue was opened, the newest first |
| newest first, not planned yet | those with neither `today` nor `not today` | the same |
| every open item | all open issues | the planner's, as above (`/planner?walk=all`) |
| needs a decision, then the top priorities | those with a reason, and the two highest priorities | the planner's |
| needs a decision only | those with a reason | the planner's |

A newest walk begins at the newest issue whenever it is chosen; the others stay on the issue in
front of the person. `/planner?walk=newest` (or `newest-unplanned`) opens the page on it.

## What a click does on GitHub

| Button | On GitHub | Status |
|---|---|---|
| an option of a field | sets that single-select field of the project item | the option, when the field is Status |
| **← / →** on the *board* view | moves the card one column | the column next to it |
| **close: done**, **close: not planned** | closes the issue, with that reason | Done |
| **today** | puts the label `today` on the issue, and takes `not today` off | Ready |
| **not today** | puts the label `not today` on the issue, and takes `today` off | unchanged |
| the marked one of the two, again | takes the label off | unchanged |
| **tomorrow**, **next week** | sets the board's day field | Ready |
| **backlog** | empties the day field, takes the labels off | Backlog |
| **work on it** | puts the label `active` on the issue and takes it off every other open issue of the board; on a left-over issue, sets `today` again first | In progress |
| **stop working on it** | takes `active` off; not today, tomorrow, next week and backlog take it off too | Ready, from In progress |
| an account under *assignee* | assigns the issue to it, or takes it off | In progress, for the agent's own account |

A click moves the Status **forward only** - today never takes an issue in review back to Ready -
and never out of a column that `github.planner.statuses` does not name; a column the board does
not have is skipped. Backlog and Done are the exceptions a person asks for by name.

**Every click is a line on the issue.** One comment per issue, by the agent's account, holds what
was done to it through Hephaisto, newest last - who, when, what, and the Status move:

```
2026-11-16 14:02 UTC · **flo** · today; Status Backlog → Ready
2026-11-16 14:30 UTC · **flo** · worked on now; Status Ready → In progress
2026-11-16 16:10 UTC · **Hephaisto board rules** · Status In progress → In review: pull request acme/api#433 is open
```

The first line is a new comment and notifies the issue's watchers once; every line after it is an
edit, which notifies nobody. The project's own timeline entries ("moved this to Ready") say which
account moved a card; this says whose click it was. `github.planner.activityComment: false`
turns it off. Only the agent's own comment counts - anybody can type its marker.

Everything is done by the **agent's account**. The audit trail records the person who clicked: a
row `planner.field`, `planner.close`, `planner.day`, `planner.active` or `planner.assign` is written *before* GitHub
is called, and a refusal is a second row, `planner.refused`. Nothing here can be clicked by
somebody without the approver role, or — where sign-in is off — without a name.

### A new issue

| Step | On GitHub |
|---|---|
| **open issue** | opens the issue in the chosen repository, with the chosen type |
| | adds it to the project |
| | sets each field that was chosen |

Three requests, and none is taken back: when a later one is refused, the page says which issue
was opened and what is missing, and the issue is on GitHub to be finished by hand. The audit row
is `planner.create`.

The repositories are `github.planner.repositories`, the first chosen by default, followed by the
repositories of the board's issues, the one with the most first. The types are the
organisation's enabled issue types; a token that may not read them leaves the type out.

### Asking Claude

*Analyse and plan* (*ask Claude* until v0.16.0-rc5) on an issue's details, or the tick on a new
issue, asks Claude in a read-only session on the developer machine (since rc25 only there; a coder
Job could answer before). It answers labels, a summary, an analysis, an implementation plan and
open questions.

What the agent does with the answer:

| | On GitHub |
|---|---|
| labels | puts on those of Claude's labels the repository has - never another, never `today` or `not today`; nothing is taken off |
| the rest | posts one comment: *Claude's analysis*, the plan, the questions, and the line for Claude Code |

The comment is what the details show, read back from the issue: the newest that begins with
Hephaisto's marker **and** was written by the agent's account - anybody can type the marker. A
model wrote it about somebody else's text: it is rendered under the rules above, and on GitHub it
mentions nobody and links nothing.

The audit trail names the person who asked: `planner.triage` when it is asked,
`planner.triaged` when its answer is applied. Claude is at one issue once: a second click on the
same issue while an ask runs says so.

#### On the developer machine (v0.16.0-rc5)

It needs [coding agents](./agents) on (`github.agents.enabled`; the chart refuses
`triage.enabled` without it):

1. The box beside the button takes what Claude should look at (optional, up to 2000 characters);
   the comment quotes it at the top as **Asked.**
2. The runner starts a session titled `owner/repo#n analysis <attempt>` in the issue's checkout.
   It does not count as the repository's agent, and shows on `/agents` as an analysis.
3. The session reads the issue with its comments and investigates read-only - the code, the
   memory, Grafana and the other MCP endpoints - and writes its answer to a file. It changes
   nothing, opens no pull request and does not comment on GitHub itself.
4. The runner hands the answer to `POST /api/runner/analysis`; Hephaisto puts the labels on and
   posts the comment from the agent's account, and the runner archives the session.

| value | default | |
|---|---|---|
| `triage.pickUpWithin` | `00:30:00` | no session took the ask by then: it fails, nothing is put on the issue, and *analyse and plan* asks again |
| `triage.runnerDeadline` | `00:30:00` | a session that took the ask and has not answered by then: given up, nothing on the issue |

Until a runner takes it, the panel says it waits for the developer machine. A session runs on the
machine's subscription and spends nothing of the model budget.

#### A page that follows the board (v0.16.0-rc7)

An open planner page shows what changes the kept board without a reload: a click in its
details panel or on another page, the warm read seeing a pull request or a Status, an issue
handed to an agent or taken back. A card with an agent also follows the runner's reports
([coding agents](./agents)): its session, its pull request, or why it is queued.

#### One stage per issue of the day (v0.16.0-rc8)

The today page shows each issue of the day where it stands, in one row, with what the person can
do there; *needs you* is the first part below, *agents at it* is *running now*, *open* is
*planned today, not started*. The stage is derived from what Hephaisto already knows, by one
function (`TodayStages.Of`); the comments it needs - Claude's newest analysis, the newest
check after a rollout - are read once per change of the issue.

| part | stage | when | buttons |
|---|---|---|---|
| needs you | **needs your review** | a linked pull request Hephaisto's review found nothing blocking on, or whose rounds are used up (linked); review remarks with no agent at the issue; the agent's session waits, stopped or failed with no pull request | the link, *details* |
| | **a check found something** | the CI failed, the deployment was given up, or the startup or settled check said anything but *works* (the finding, linked) | |
| | **Claude's plan to review** | the newest analysis has an implementation plan and nothing happened since (no pull request, Status not moved) | *hand to an agent*, *with a message*, *analyse and plan again* |
| | **can be marked done** | merged and the settled check passed (it said *works*, or took `not verified` off); or merged and nothing follows it - no deployment of the repository followed lately, or none within an hour | *mark done*: close, Status Done |
| agents at it | **Claude analyses it** | an analysis runs on the developer machine, or waits for it | |
| | **the agent implements it** | handed over: the session runs, is *queued* (with the reason), or waits for a runner; also the agent answering review remarks | *take back* |
| | **Hephaisto reviews it** | a linked pull request waits for, or is in, a review round | the link |
| | **deploying** | merged: CI builds it, promoted, rolling out, rolled out, the startup and the settled check asked; below it the [timeline](./deployments#what-hephaisto-does-with-it) in one line, ending in the next check's due time - `settled check due 14:35 (in 11 min)`, or *overdue* | the CI run |
| open | **open** | none of the above | *analyse and plan*, *hand to an agent* |

An issue closed today whose deployment is still followed stays at its stage until the settled
check; then it is *done recently*. Pull requests the reviewer passed on to a person that link no
issue of the day are rows of their own in *needs you*. The page follows the runner, the reviewer
and Claude as they change, and every 30 seconds for the deployments.

#### The implementation plan (v0.16.0-rc6)

The session also writes an **implementation plan**, its own section of the comment: the
repositories in order (Cait first when a shared model changes), the files and what changes in
each, the smallest option, risks, tests, and how the owner verifies it locally. For a question
the plan is *None needed*.

When the issue is later handed to a coding agent, the agent starts from the newest analysis's
plan: the runner's session is told to (and to say in its pull request where it deviated), and a
code fix's first plan for the issue is given that comment - believed only from the agent's account
with the marker, as the planner believes it - and says in its summary where it differs.

### A later day is a date on the board

*Tomorrow* and *next week* (the next Monday) take both labels of the day off and set the board's
date field `dayField` (default **Planned for**) to that day. On that day the issue is planned for
today without anybody writing anything; a day that passed with the issue open makes it left over.
Plan the day lists what is planned for a later day, the soonest first, with *today* to bring it
forward. *Backlog* takes the labels and the date off and sets Status to `backlogStatus` (default
**Backlog**). A label set today wins over the date, and setting today, not today or taking the day
back empties the date.

The field is the board's own: create a field of type **Date** with that name on the project.
Without it, *tomorrow* and *next week* are refused and say why; today, not today and backlog work.

### The day is two labels

`today` stays on an issue until somebody takes it off or closes the issue. An issue that was
planned on an earlier day and is still open says so, *from an earlier day*, and a click on *today*
keeps it for today. `not today` counts only on the day it was set: an issue that was put away
comes back the next morning by itself, and the old label is replaced the next time the issue is
planned. A day is a UTC day.

What is worked on right now is a third label, `active`. It counts only on an issue planned for
today; should GitHub show it on more than one - somebody put it on by hand - the newest counts,
and the next *work on it* takes it off the others.

GitHub creates a label a repository does not have, so nobody has to prepare the repositories.

### Assigning the agent's account hands the issue over

The agent's own account is the first under *assignee*. In a repository listed in
`github.issues.repositories`, assigning an issue to it is what
[GitHub issues as work](./github-issues) means: the issue becomes a work item and is planned.
Anywhere else it is an assignment and nothing more.

### The board's rules keep the Status

With `github.planner.keepStatus` on, every read of the board - every two minutes - moves what
GitHub's facts say has moved, and nobody has to run a checkup:

| When | Status |
|---|---|
| the issue is closed | Done |
| a pull request that names it is open | In review, from anything before it |
| it is In progress, every pull request is merged and nothing happened for a day | In review: it waits for verification and deploy |
| it is assigned to the agent's account | In progress, from anything before it |
| it is a parent in Backlog or Ready and a sub-issue began or is done | In progress |
| it is in the Inbox, or has no Status, and has a type and every `requiredFields` | Backlog |

A rule fires on **news**: only when the fact behind it is newer than the item's last Status
change. A card a person put back where they want it stays there until the next fact. A column
`statuses` does not name is never touched. At most 25 moves a read, each an audit row
`planner.status` under *Hephaisto (board rules)* and a line on the issue.

### The board view

*board* shows the project's Status columns side by side, in the board's own order, each with its
open issues by priority and the last week's closed ones that still stand in it. A card says who
is assigned, its pull requests, how long it has been in its column and whether it is planned for
today or being worked on; ← and → move it a column, which is a move on GitHub with a line on the
issue. The field filters of *all open* work here too, Status aside.

### A board may act too

A project's own workflows keep running. On a board with GitHub's *auto-close issue* workflow,
setting Status to the last column closes the issue; with *item closed*, closing an issue moves it
there. The planner shows what GitHub says after the click, not what it expected.

## The weekly review

*`github.planner.review`, off by default* ([#312](https://github.com/TrueRelevance/hephaisto/issues/312)).
Once a week Hephaisto goes through **every open issue of the organisation** - on the board or not,
opened before the board existed - and sorts each into one of three groups, with the evidence. An
issue in an **archived repository** is left out: GitHub refuses every change there, so there is
nothing to decide until somebody unarchives the repository, and then it is reviewed again.

- **Can be closed**: done (a merged pull request, a commit on the default branch, every sub-issue
  closed), superseded, obsolete (the component or the repository is gone), a duplicate, answered,
  or stale.
- **A real bug**: a problem that still exists, with a suggested priority.
- **Still to build**: a feature or a task worth doing, with a suggested priority.

Each verdict has a one-line summary, the reason, its evidence and a confidence. A low confidence,
or an issue Claude gave no usable verdict for, is put under **unsure** for a person.

**It proposes, and writes nothing to GitHub.** Hephaisto gathers the facts first - the issue's
timeline with the state of every pull request that mentions it, its sub-issues - and hands them, in
batches, to read-only sessions on the developer machine: each batch is a
[runner task](./agents#tasks-rc25) of the kind `weekly-review`. A batch waits until a runner takes
it, then has `deadline`; a restart forgets the batches still open. A verdict whose evidence the gathered facts do not bear out says so on its card. The
verdicts are kept in Postgres, so a review can be worked through over the week.

**A person decides, on `/planner/review`.** Four tabs - close, bugs, to build, unsure - and on
every card: *agree*, *move* to another group (a move to close asks for the reason), or *unsure*.
Agreeing with a bug or something to build puts it where work is: on the board when it is not,
in the backlog when it stands before it, and a bug with its suggested Priority; **→ Ready** does
the same and makes it next up. Every decision - agree, move, unsure - is a line on the issue,
so what was decided is on GitHub before anything is closed. *Close N issues* then closes what was decided as closed: on each issue one comment with
the reason and the evidence, signed with the person's name, then the close. While it runs, every
open review page shows how far it is and which issue it is on, and each card goes as its issue
closes; the other buttons wait until it is through. Every close is
recorded as *completed* on GitHub, also for an obsolete, stale or duplicate one. Each click is one `planner.review` audit row, each
close a `planner.close` row, both under the person's name. Clicks need the approver role.

**Incremental.** A run asks only about an issue that is new, changed since its verdict (its
`updated_at` is not the verdict's), or whose verdict is older than `recheckAfterDays`. An issue that
changed is shown undecided again; one that is only rechecked keeps what a person decided. *Run
now* on the page starts the same run the schedule does. One run at a time, at most
`maxConcurrentJobs` batches with the runner at once. `maxCostUsd` bounds a whole run by what its
batches report; a session on the subscription reports nothing, so with the runner it does not bind.

**Who hears of it.** The end of every run is **one new message**, through `notifications.routes`
like every other event: a route that lists `PlannerReviewFinished` gets *"Weekly review: 5 to close,
8 bugs, 8 to build, 1 unsure"*, how many issues were reviewed and how many wait for a person, and a
button to the review page. A run that failed says so and why, in one message too. On the Teams bot
it is a personal chat message to the route's recipients, or the bot's own list when the route
names nobody. No route lists the event unless you add it:

```yaml
notifications:
  baseUrl: https://hephaisto.example.com     # the button's address
  routes:
    - channel: teamsBot
      events: [PlannerReviewFinished]
      recipients: [lead@example.com]
```

The console's navigation shows how many verdicts wait for a person beside *review*.

## Through the MCP endpoint

With the MCP endpoint on (`mcp.enabled`, `/mcp` on port 8083), a coding agent reads and drives the planner
with ten tools ([#307](https://github.com/TrueRelevance/hephaisto/issues/307)). An issue opened
this way is on the board, has its fields and is planned for its day when the call returns -
one opened with `gh issue create` waits for the next board read, and for somebody to plan it.

| Tool | Who | What |
|---|---|---|
| `list_planner_issues` | any token | what is left for today, the backlog (Status `github.planner.backlogStatus`), later days, what needs a decision, every open issue, what was closed today; filtered by status, priority, repository, assignee, words |
| `get_planner_issue` | any token | one issue: description, the newest ten comments, Claude's analysis, its page in the console |
| `lookup_planner_fields` | any token | the fields and their options, which are required, issue types, repositories, assignees, days |
| `create_planner_issue` | may write | open an issue with type, fields, a day and an assignee |
| `update_planner_issue` | may write | day, fields, assignee, worked on now, title, description |
| `close_planner_issue` | may write | close as done or not planned, after an optional comment |
| `comment_on_planner_issue` | may write | a comment, open or closed |
| `analyse_planner_issue` | approver | analyse and plan: the planner's button, for an open issue - also to ask again after an ask failed; `request` is the box beside the button |
| `message_planner_agent` | approver | a message for the coding agent on an open issue, handed to its session once by the runner; hands the issue to an agent first when it is not with one |
| `get_weekly_review` | any token | the weekly review ([#312](https://github.com/TrueRelevance/hephaisto/issues/312)): the newest run, the counts, and the verdicts - reason, evidence, confidence, suggested priority, a person's decision - by tab and repository |

Each write is the planner's own click: the audit row first, written as the token (`mcp/litellm`
for a gateway's) with `origin.source: mcp` and the `onBehalfOf` name as an unverified claim; then
GitHub; then the board in memory and every open planner page. Several changes in one call are made
in order and stop at the first one GitHub refuses, and the answer says what was made.

A comment from an agent ends with *Relayed by an agent through Hephaisto* and carries no planner
marker, so a replan never passes it on as a person's answer to a plan. Nothing here approves or
rejects an issue's plan - that is a comment on the issue, or the console.

The weekly review is read here and decided only on its page: no tool agrees, moves or closes.

Asked through a gateway, *"create a github issue for today about X"* finds `create_planner_issue`;
*"which issues are left for today"* and *"what is in the backlog"* find `list_planner_issues`.

## Chart values

```yaml
github:
  enabled: true              # the planner has no token of its own
  # ... see GitHub issues as work

  planner:
    enabled: true
    owner: example           # github.com/orgs/<owner>/projects/<number>
    number: 3
    requiredFields:          # fields an item should not leave empty; default: none
      - Priority
      - Area
    staleAfterDays: 5        # the quiet period for an open pull request
    assignees:               # logins besides the agent's own account
      - octocat
    repositories:            # where a new issue is opened; the first is the default
      - example/planning
    dayField: Planned for    # the board's Date field tomorrow / next week set
    backlogStatus: Backlog   # the Status option backlog sets
    statuses:                # the other columns, by what they mean
      inbox: Inbox
      ready: Ready
      inProgress: In progress
      inReview: In review
      done: Done
    keepStatus: true         # the board's rules on every read; default false
    activityComment: true    # a line on the issue for every click; default true
    triage:                  # Claude labels and analyses an issue when asked
      enabled: true          # needs github.agents.enabled
      pickUpWithin: "00:30:00"
      runnerDeadline: "00:30:00"
    review:                  # the weekly review; needs github.agents.enabled
      enabled: true
      schedule: "0 6 * * 1"  # cron: minute hour day-of-month month day-of-week
      timeZone: Europe/Berlin
      issuesPerJob: 25       # issues per batch, 1 to 40
      recheckAfterDays: 28
      maxCostUsd: 10         # the whole run, by what its batches report
      maxConcurrentJobs: 2   # batches with the runner at once
      deadline: "00:30:00"   # one batch's, from when a runner took it
      maxTurns: 60
  agents:
    enabled: true            # the runner on the developer machine; see Coding agents

codeFix:
  contextRepository:         # dev-context, which the sessions read; codeFix.model is the review's model
    url: https://github.com/example/dev-context
```

The chart refuses `planner.enabled` without `github.enabled`, without an owner or without a
number, and `planner.triage.enabled` or `planner.review.enabled` without `github.agents.enabled`;
the agent refuses the first three at startup.

## What the token needs

More than issues as work does: a project is not a repository, and the board holds issues of
repositories the agent was never asked to work in.

| | Classic token | Fine-grained token |
|---|---|---|
| read the project, set its fields | `project` | organisation permission **Projects: read and write** |
| close, label, assign | `repo` | **Issues: read and write** on every repository whose issues are on the board |
| open a new issue | `repo` | **Issues: read and write** on every repository in `repositories` |
| put it on the project | `project` | organisation permission **Projects: read and write** |
| comment on an issue | `repo` | **Issues: read and write** on its repository |
| the weekly review: search the organisation's open issues, read their timelines and sub-issues, see whether a repository is archived | `repo` | **Issues: read** and **Metadata: read** on *every* repository of the organisation |
| the weekly review's close | `repo` | **Issues: read and write** on the issue's repository |

The classic column is what was measured against github.com (`scripts/e2e/planner-live.sh`, every
button, read back from GitHub). The fine-grained column is GitHub's documentation and was **not**
measured.

Without the first, the page says that the board could not be read, in GitHub's words. Without the
second for some repository, a click on one of its issues is refused, the page says so, and nothing
changed. An issue of a repository the token cannot see is not on the page at all - nor in the
weekly review, whose search finds only what the token can read. The sessions read code with the
developer machine's own checkouts and `gh` sign-in.

## Seeing it work

```sh
curl -s https://hephaisto.example.com/api/planner | jq '{state, problem, title, open: (.items | length)}'
```

`state` is `Off`, `Read`, or `Unreadable` with `problem` saying why. With `Read` and a `problem`,
the newest read failed and the items are an older board's: the page keeps the last good one and
says that it is old. `?refresh=true` asks GitHub now; otherwise the answer is the board read in the
background, at most about three minutes old.

The writes are `POST /api/planner/items/{itemId}/field`, `/close`, `/day` and `/assignee`, behind
the approver policy, with `decidedBy` in the body where nobody is signed in. A new issue is
`POST /api/planner/issues` (`repository`, `title`, `body`, `type`, `fields`, `triage`), asking
Claude `POST /api/planner/triage` (`repository`, `number`), and what Claude said
`GET /api/planner/analysis?repository=&number=` - the run as far as the agent knows it, the
newest analysis on the issue, and the line for Claude Code. A later day is
`POST /api/planner/items/{itemId}/schedule` (`when`: `tomorrow`, `next week`, `backlog`); a new
issue takes `day` with any of those or `today` / `not today`. `GET /api/planner/search?q=&state=`
searches the board, `GET` and `POST /api/planner/comments` read and write an issue's comments.
`POST /api/workitems/{id}/codefix/{attemptId}/replan` asks for a new plan, beside `/approve` and `/deny`.
`POST /api/planner/items/{itemId}/active` (`active`: true or false) starts or stops working on an
issue; one not planned for today is refused with 404 before GitHub hears of it.

An ask in progress shows on `/agents` as an analysis, and in agent-deck as its session.

The weekly review is `GET /api/planner/review`: `state` (`Off` with `problem`, `Ready`,
`Running`), the newest `run` with its `counts`, `nextRunAt`, `pending` and every open issue's
verdict. `POST /api/planner/review/run` starts a run; a person's clicks are
`POST /api/planner/review/verdicts/{owner}/{repo}/{number}/agree`, `/move` (`group`,
`closeReason`) and `/unsure`, and `POST /api/planner/review/close` closes what was decided - all
behind the approver policy, with `decidedBy` where nobody is signed in.

```sh
curl -s https://hephaisto.example.com/api/planner/review | jq '{state, problem, run: .run.counts, pending}'
```

A run's batches are sessions titled `weekly review batch <n> of <m> <attempt>` in the runner's
tasks group.

## Limits, and what is not built

- **One project, of an organisation.** A project owned by a user account is not read.
- **Single-select fields only.** Text, number, date and iteration fields are not shown.
- **Issues only.** Drafts and pull requests on the board are left out.
- **GitHub can lose an item.** An issue added to a project sometimes gets an item and never
  appears in the project's items — not on the planner, and not on the board either. Taking it off
  the project and adding it again lists it. Seen three times in seven on 2026-10-13.
- **The label's date comes from the issue's timeline**, of which the newest forty label and
  cross-reference events are read. On an issue with more, an old `today` is taken to be from an
  earlier day and an old `not today` to have expired — which is what they are.
- **A thousand items.** A larger project is read up to that, and the log says so.
- **Through MCP, issues are not deleted** - closing as *not planned* is how one goes - and a
  closed issue can be commented on, not changed. An issue opened elsewhere a minute ago is found
  after the next read, or with `refresh: true`.
- **A run of Claude's lives in the agent's memory**, its answer on GitHub. A restart forgets a run
  that was still going: the session's answer is refused, nothing is put on the issue, and *analyse
  and plan* asks again. The analysis shown is read from the issue's first hundred comments.
- **Claude labels, and does not set fields.** Priority, area and status are the person's buttons.
- **The weekly review reads at most a thousand open issues** - GitHub's search stops there. A run
  over more says so, and then marks nothing as gone, so an issue it did not list keeps its verdict.
- **A restart forgets a review run that was going.** It is marked failed at the next start and
  announces nothing; what its finished batches answered is kept, and the next run asks again.
- **The weekly review waits for the developer machine.** A batch no runner takes stays open, and
  so does the run, until a runner comes.
- **The weekly review closes as completed.** An obsolete, stale or duplicate issue is closed as
  completed too, with the reason in the comment, not as *not planned*.
- **A quiet issue without a pull request is not noticed.** "In progress and nothing happens" would
  need to know which column means in progress.
