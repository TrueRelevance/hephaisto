# GitHub issues as work

Since v0.17.0-rc25 (2026-12-12) nothing runs in an in-cluster Job. What did - a code fix's plan and
implementation, triage, reviews, investigations - is a task or an ask the runner on the developer machine takes
(`runner/README.md`). Where an identifier or an older sentence here still says *Job*, that is what it means.

## GitHub issues as work, as of v0.14.0

`github.enabled`: an issue assigned to the agent's account, in a listed repository, is a
`WorkItem` (`src/Hephaisto.Agent/GitHub/`, `src/Hephaisto.Agent/WorkItems/`, table `work_items`).
Built: the client, the poller, the work item, `github` in `/api/status` (#245); a code fix
without an incident (#246) - a taken work item gets a plan, and the plan is a comment
on the issue; the answer on the issue, the pull request followed to its end, `Done` (#247);
the console, MCP and notifications for a work item (#248); and the issue as a conversation -
the planner's questions on the issue, `/replan`, a fresh assignment known by its time (#286,
#252, #285). Five things to know about the poller:

- **The poller is level-triggered: no queue, no retry state.** A pass states what should be true
  and makes it so; the next pass is the retry. Do not add "remember what failed". What comes
  after taking an issue belongs in the same pass, asked every time ("every taken work item has
  an attempt"), never hung on the moment a row is created.
- **A 304 skips the comparison, and one rule makes that sound:** a list's ETag is kept only when
  everything the list called for was done. Keep the tag after a write or a read failed and the
  failure waits until somebody touches an issue.
- **A rate limit is honoured in the client** (`GitHubRateLimit`, one per process), and the
  client's resilience handler is removed on purpose. Never wrap a call in a retry.
- **`Body` is a snapshot.** A later edit of the issue is not copied, and an issue assigned again
  after a cancel is a NEW row - the partial unique index allows one `Taken` row per issue. It is
  read again at exactly one kind of moment: a person asks for a new plan on purpose (`/replan`,
  a fresh assignment), inside the transaction that records the request.
- **A connection probe must be registered in `AddHephaistoWeb`.** The first one there is a
  `TryAdd` on the service type, so a probe registered earlier makes Postgres's row vanish.

And six about an attempt that is for a work item (`GitHubIssuePoller.Work.cs`,
`CodeFixCoordinator.EvaluateWorkItemAsync`, `WorkItems/IssueComments.cs`, the runner's `taskSubject`):

- **An attempt has exactly one subject**, `IncidentId` or `WorkItemId` - a check constraint, and
  one partial unique index each. Everything after the start asks `CodeFixSubject`, never
  `attempt.IncidentId`: a new path that loads `db.Incidents.First(...)` for an attempt throws for
  every issue. Since #248 every surface shows both kinds - except the Teams BOARD, which stays a
  board of incidents on purpose.
- **One OPEN attempt per work item, at most `WorkItem.MaxAttempts` in a row, and the next one
  only when a person asked.** Asking is a pointer, not a queue: `WorkItem.ReplanAfterAttemptId`
  names the attempt a new plan is wanted AFTER, written by `CodeFixCoordinator.ReplanWorkItemAsync`
  (an approver's `/replan`) or `HandOverAgainAsync` (a fresh assignment) under the work item's
  row lock, and "wanted" is true while that attempt is still the newest - so the poller's
  `PlanAsync` makes it true on any pass, like a first plan. Do not start the Job from the door.
  "Not now" (a cap, a switch) is no attempt at all: it is asked again on every pass and written
  down - audit row, `WorkItem.DeclineReason`, the status comment - only when the reason CODES
  change. A replanned WAITING plan ends as `Denied` ("replanned by github:<login>"), never
  `Cancelled`: Cancelled tells every route that a code fix failed.
- **The newest attempt is the one that counts**, by `(CreatedAt, Id)` - never `Single()` over a
  work item's attempts, and never the first. A new attempt inherits the old one's comment
  cursor (`CommandCommentId`), which is why the door writes the `/replan` comment's id itself:
  read again by the attempt it started, that comment would be answered "a Job is running".
- **Two comments, and the text is a function of the row.** The status comment is edited when its
  digest differs from `WorkItem.StatusCommentDigest`, so nothing that changes by itself (a clock,
  the mode, a counter) may go into `IssueComments.Status`. The plan comment is written once and
  never edited. Both end in a marker with their id, by which a restart finds what it wrote.
  GitHub first, the ids afterwards - `planCommentId` is visible only once both writes happened.
  The one thing of the plan the STATUS carries is a failed attempt's questions and notes: it
  has no plan comment.
- **Nothing of the issue's text is repeated in a comment, and a model's text goes through
  `IssueComments.Neutralise`**, which
  leaves a code span as it was written - GitHub acts on nothing inside one - except a span that
  holds `<!--`: no model may write one of the markers. A plan's `questions` are a numbered list
  and its `notes` a `<details>` fold (`AskedAndNoted`), but a note that speaks of injection
  (`CodeFixQueries.IsInjectionNote`) is counted and NOT quoted: that is where a model quotes
  what it was told to ignore. The one exception is a short note that only says there was none
  (it starts with a denial and holds no quotation mark, backtick, colon or line break) - widen
  it and a note that quotes gets through. A plan's summary and root cause keep their paragraphs
  and list items (`NeutraliseBlock`), and so does a step, indented under its number
  (`ItemBlock`); a note, a question and a file are one line. Nothing of a plan is cut below the
  plan result's own limits - `MaxBody` is what bounds a comment.
- **The request is contract version 2** (`codefix-request-v2.schema.json`, a file of its own;
  version 1 is byte for byte what it was, and a test holds it). The body is `WorkItem.Body`, the
  snapshot. It is written with the attempt's ROW (`RequestJson`), not when the Job is created:
  a relaunch sends the same document, and an implementing Job is told the comments its plan was
  told. A first plan carries no comment and no `previous`; a later one carries what the issue's
  AUTHOR and the APPROVERS wrote since the hand-over (`ConversationAsync` - nobody else's text
  reaches a Job, never the bot's own) and the earlier plan. `questions` and `previous` are
  OPTIONAL members and left out when null: do not make either required, every stored plan would
  stop parsing.

And seven about what is said on the issue, and the pull request (`GitHubIssuePoller.Answers.cs`,
`GitHubIssuePoller.Assignments.cs`, `GitHubIssuePoller.PullRequests.cs`, `WorkItems/IssueCommands.cs`):

- **A command is a comment's first non-blank line**: exactly `/approve`, exactly `/replan`, or
  `/reject` alone or followed by white space and a reason. Lower case, nothing before it, not
  indented into a code block. `IssueCommands.Parse` is pure and its test is a table - add the
  row before the rule. Strict in one direction on purpose: a comment wrongly read as a command
  pushes a branch. What follows a `/replan` line is an answer, and reaches the Job as the
  comment's text.
- **The comments of every taken work item's NEWEST attempt are read on every pass**, in every
  state, because `/replan` has to be refused in words while a Job runs and after a pull request.
  `/approve` and `/reject` outside a waiting plan are passed over in silence. The pass reads
  commands, then assignments, then plans, then puts the comments right.
- **The number decides, the login is shown.** `GitHub:Approvers` holds account ids; the actor is
  `github:<login>`, the source `ApprovalSource.GitHub`. With the list empty no comment is read
  at all and the plan comment says so. The poller's own audit row (`workitem.command`) is where
  the account's number and the comment's id are.
- **Once, without a queue.** The decision is the attempt's own state (not `PlanReady`: not asked
  about); `CodeFixAttempt.CommandCommentId` is the newest comment looked at, and a comment is
  never looked at twice - so a command counts by its text when first seen;
  `CommandAnswers` holds the keys of the one-time answers, each of which also carries a marker
  (`<!-- hephaisto:answer:<attempt>:<key> -->`) that a process which died after writing finds.
  The tags and `since` of the comment reads are memory only. Do not move any of it into memory.
- **It answers rarely, and never past `IssueComments.MaxPerAttempt`** for one attempt (five: its
  plan and four answers; with at most five attempts and the status comment that is
  `MaxPerWorkItem`, 26). One answer per attempt to non-approvers, one per attempt and cause for
  a refusal of a door's (`CodeFixRefusal` on the decision result - the console's message names
  arms and ConfigMaps and is never put on an issue). A new cause is a new member there, a key in
  `IssueComments.AnswerKey` and a sentence in `IssueComments.Refused`.
- **A fresh assignment is known by its time, and only for an attempt that ENDED**
  (`GitHubIssuePoller.Assignments.cs`, `IsNewHandOver`): the timeline is read for a taken work
  item whose newest attempt failed, was denied, expired or was cancelled, and for nothing else -
  a waiting plan is left alone. Two clocks are compared, so `WorkItem.AssignmentSeenAt` is what
  makes one assignment one hand-over; do not replace it with "newer than the attempt's end"
  alone. A timeline of more than a page comes without an ETag on purpose.
- **The pull request is read BEFORE the list of assigned issues**, and once more, without a
  tag, for a work item the list says is gone: a merge closes the issue it names, and read the
  other way round that is a cancellation. A work item that ends by its pull request is marked
  `StillAssigned`, and its issue is not taken again until one complete list did not hold it -
  remove that and a merged issue GitHub did not close is planned again on every pass, for ever.

And five about where a work item shows besides its issue (#248: `Mcp/McpIncidentReader.WorkItems.cs`,
`CodeFix/CodeFixNotifier.cs`; its console pages were removed in v0.17.0):

- **An attempt's own page and `/workitems` were removed in v0.17.0** (both redirect). The plan is
  ONE component, `CodeFixPlan.razor`, used by the incident page's `CodeFixSection` - change the
  plan's rendering there and nowhere else. Why
  approve is unavailable is `CodeFixDoor.BlockedBecause`, also shared; the guard is still the
  coordinator's, by the attempt's subject (`DecideAsync` or `DecideForWorkItemAsync`).
- **Somebody else's text is text.** An issue's title, a plan, `prBody` and a rejection's reason
  are a stranger's, a model's or an approver's. Razor's encoding only: never `MarkupString`,
  never a markdown renderer, never a link built from them. An address becomes a link only
  through `Display.HttpUrl`. `codefix.spec.ts` compares `textContent` with the stored string
  and counts the elements inside: none.
- **The history is the row's own timestamps** (`CodeFixHistory.Of`), not an audit query - a work
  item's audit rows carry no incident id to be found by. That is why `Deny` records
  `ApprovalSource` now: "through what" for a denial was only in its audit row.
- **A work item's notification has no incident, and invents none.** `CodeFixNotifier.Enlist`
  has an overload per subject. The work item's snapshot leaves `IncidentId`, kind, namespace,
  cluster and labels empty and the severity at `Info`, so only an UNSCOPED route that lists the
  event takes it - the router is unchanged, do not teach it about work items. Its link is the
  attempt's page (`NotificationLinks.For`, `NotificationMessage.CodeFixUrl`). On a card its
  title and summary are TextRuns (`Plain`), never TextBlocks: a TextBlock renders markdown.
- **MCP: two reads, no write.** `list_work_items` and `get_work_item` are in
  `McpWorkItemTools`; `list_code_fixes` and `get_code_fix` show both kinds, and a row names
  `incidentId` OR `workItemId`/`issue`. `issue` is the one `[ServerAuthored]` string there - a
  validated repository name and a number; everything else of an issue is `McpText`. A third
  partial file of the reader means `McpToolSurfaceTests.The_reader_writes_nothing` has to read
  it, and it counts the files so that a fourth cannot be forgotten.

And two smaller ones:

- **`hephaisto.workitems.commands`** (`verb`, `outcome`) counts a command where its comment is
  put behind the cursor - once. `hephaisto.workitems.closed` carries `state` and `reason`.
  `workitem.command` and `workitem.done` are audit types with no incident id.
- **A commit message is the one text nobody neutralises.** A closing keyword there closes an
  issue on merge; the implement prompt forbids it and nothing checks.

A plan is also answered by a reaction on its comment (#298, `GitHubIssuePoller.Reactions.cs`): an approver's 🚀
approves, 👎 rejects, each reaction is read once (`CommandReactionId`), and Hephaisto sets both on its plan
comment itself.

Locally: `"github": "stand-in"` layers `charts/hephaisto/values-dev-github.yaml`;
`curl "http://$H:8100/api/workitems?state=any"` and `curl http://$H:8110/github/control/state` show both sides.
After changing `infra/e2e/notification-receiver` the stand-in's pod forgets every issue; and a hot reload applies
code and NOT a migration - after adding one, replace the agent's pod. `values-dev-github.yaml` raises
`notifications.maxPerChannelPerHour` to the pager suite's 1000 - it is layered AFTER `values-pager.yaml`, so
nothing in it may be lower. The `github` row follows the poller by up to a minute: it is served from
`ConnectionHealthCache`. A plan is answered by hand with
`curl -X POST "http://$H:8110/github/control/repos/<owner>/<repo>/issues/<n>/comments" -H 'content-type: application/json' -d '{"body":"/approve","login":"maintainer","id":1001}'`
(1001 is the approver `values-dev-github.yaml` names; `"/replan"` the same way, and
`POST .../issues/<n>/reassign` is off and on again in one request), or through the API:
`curl -X POST "http://$H:8100/api/workitems/<id>/codefix/<attemptId>/approve" -H 'content-type: application/json' -d '{"decidedBy":"you"}'`.

## What github.com taught

The suites that drove an issue end to end (`issues-local.sh`, `github-live.sh`) went with the Jobs. These were
learned there:

- **`/issues/12` is a reference by itself** (and `/pull/12`, `/discussions/12`, `owner/repo/issues/12`), so a
  broken scheme never made an address inert: `IssueComments.Neutralise` breaks the slash before a digit.
- `POST /markdown` with `mode=gfm` and a `context` repository renders text as a comment would be, without writing
  one: ask it before believing a neutralisation.
- GitHub fails for minutes at a time - an empty-bodied error on a write, a 500 on a comment,
  `closingIssuesReferences` empty for eight minutes - so a red live run is read request by request.
- **Never read the bot's tokens.** They see more than the sandbox, and nothing here needs their value.
