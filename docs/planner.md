# The planner and the weekly review

Since v0.17.0-rc25 (2026-12-12) nothing runs in an in-cluster Job. What did - a code fix's plan and
implementation, triage, reviews, investigations - is a task or an ask the runner on the developer machine takes
(`runner/README.md`). Where an identifier or an older sentence here still says *Job*, that is what it means.

## The planner, as of v0.15.0

`github.planner`: `/planner` in the console walks ONE project's open issues with a person
(`src/Hephaisto.Core/Planning/`, `src/Hephaisto.Agent/Planner/`, `Components/Pages/Planner.razor`,
`GitHub/GitHubClient.Projects.cs`; #300). Eleven things to know before touching it:

- **Nothing in it runs by itself.** No timer, no pass: a read is a page load or the API, a write
  is a click. So the agent's mode does not gate it, and `PlannerService.cs` is the ONLY file that
  may call the client's writes for a project, a label or an assignee -
  `GitHubClientTests.Nothing_but_the_planner_calls_what_closes_or_takes_away` holds that. Do not
  call them from the poller. The weekly review below is the one part on a timer, and it writes
  nothing.
- **A click acts on the kept board and does not read again.** The kept board is patched the way
  GitHub was told to; reading first cost seconds per click and could hand back a replica that had
  not heard of the click before. A page load serves the kept board for `PlannerService.KeepFor`.
- **The board is read ahead** (#306): `PlannerWarmer` calls `PlannerService.WarmAsync` at startup
  and every `WarmEvery`. It fetches outside the gate and drops its result if `patches` moved -
  a click landed meanwhile - so it can neither block a click nor put one back.
- **The walk keeps its own order** (`_order` in `Planner.razor`): a click changes an issue's
  reason and its place in the queue, and the issue a person looks at must not move away. Today,
  not today and closing go on to the next issue; a closed issue's card is one step back, from
  `_closed`.
- **The description is the board read's, and its markdown goes through `SafeMarkdown`.** `body`
  comes with the project query, cut at `GitHubClient.MaxIssueBody`; GraphQL sends `""` where REST
  sends null. `Components/SafeMarkdown.cs` (Markdig) renders it - and comments, Claude's analysis,
  a PR body - with HTML disabled, links only to http(s)/mailto and images turned into links. Never
  hand somebody else's text to a `MarkupString` any other way.
- **The rules are facts, not column names** (`PlannerQueue`): no rule may know "In review". The
  only names it knows are the fields `Status` and `Priority`, for the order.
- **The day is two labels and their age**, from the newest `labeled` event of the issue's
  timeline. Setting a day takes BOTH labels off first, also the one that is asked for: a label
  that is already there keeps its old date, and the date is what says which day it is for.
  `active` is a third label - the one issue worked on now, for the whole board: `SetActiveAsync`
  takes it off every other open issue, and a day other than today takes it off its own. A click
  that changes more than one item goes through `ActManyAsync`, which patches all of them.
- **GraphQL answers 200 with `errors`**, its rate limit included (`GraphQlAnswer`). A read with
  an error beside a usable answer is an answer; a write with any error wrote nothing.
- **Razor drops the spaces around a conditional block.** Pieces that sit on one line go into
  `hp-planner-ids`, not next to each other with a space between them.
- **A new issue is three requests, and none is taken back.** `PlannerService.OpenIssueAsync` opens
  it, puts it on the project, sets the fields; a failure after the first says which issue was
  opened. The service method is `OpenIssueAsync` and not `CreateIssueAsync` on purpose: the write
  guard's regex matches the client's call by name.
- **Asking Claude goes to the runner** (`Planner/TriageRunner.cs`, `github.planner.triage.onRunner`). `AgentBoard.Work()`
  hands the ask as an `AgentWorkItem.Analyse`, the runner starts a session titled
  `owner/repo#n analysis <attempt N>` in the issue's checkout (not counted as the repository's
  agent), the session writes JSON to `~/.config/hephaisto-runner/analysis/<attempt>.json`, and the
  runner posts it to `POST /api/runner/analysis`. The answer on GitHub is labels the repository has and one
  comment that starts with `PlannerService.AnalysisMarker`, believed only from the agent's own account; applying it
  goes through `PlannerService.ApplyTriageAsync`. The session itself never writes on GitHub. An ask no runner
  takes within `pickUpWithin` fails and can be asked again.
- **The today view's stages (rc8).** ONE pure function, `TodayStages.Of(TodayFacts)` in
  `Planner/TodayStage.cs`, says where an issue of the day stands; the enum's order IS the view's
  order (needs you, agents at it, open) - add a stage there, with its test in
  `TodayStageTests`, never a second rule in the page. Its inputs: the board item, `AgentBoard.StateOf`,
  `TriageRunner.Run`, `PlannerService.Notes` (newest bot analysis + newest `Startup/Settled check:`
  comment, read via `ReadNotesAsync` and kept until the issue's `UpdatedAt` moves or
  `ForgetNotes` after Claude answered), the reviewer's rows of its pull requests, and
  `DeploymentTracker.ForIssue`. "Followed" means the tracker followed a commit of the
  repository lately; otherwise a merge is done after `MergedUnfollowedAfter`. Times of comments
  and steps go through `<When>` (`Display.When`, the browser's zone via `ViewerZone`, Europe/Berlin
  until it said), never `Display.Ago` alone.
- **A merge is not done (rc8, the owner).** Agents' pull requests say `Part of owner/repo#n`,
  never `Closes` - the runner's `startPrompt` and `prBody`, the v2 request schema's
  description (dev-context). `DeploymentTracker.Deploying(item)` (a followed commit not finished,
  or checks asked within `VerifyingFor` and the settled one not passed: not asked, or the verify
  label still on) suppresses `MergedStillOpen` (`PlannerRules.Deploying`, resolved lazily in
  `PlannerService.Present` - the tracker takes the planner in its constructor) and keeps
  `AgentWork.Finished` from archiving the agent's session. Hephaisto never closes the issue; *mark
  done* on the today view does.
  The runner's `sessionsToRevive` unarchives + starts an issue's dead session for a check (or
  waiting planner messages); `DeploymentTracker.DeployedAsync` drops repositories whose image runs
  nowhere (`ImageQuery`, cached `ImageKnownFor`), and a repeated `build` of a followed commit is a no-op.
- **A deployment's timeline and its restart (rc9).** `DeploymentTimeline.Of(view, notes, now)` is the
  one place that says what happened when and which check is next (`NextCheck`: due = `RolledOutAt` +
  `DeploymentView.Checks` StartupAfter / SettleFor; overdue past `Grace` = checkEvery + 1 min);
  `DeploymentTimelineLine.razor` renders it on the today row, the item card and `/agents`,
  and `McpPlanner.Deployment/NextCheck` answer it in `get_planner_issue`. A check's answer comes from
  `IssueNotes.Startup/Settled` (`CheckNote`), counted only when newer than the ask. Followed commits
  are rows of `followed_deployments` (`IDeploymentStore`: `EfDeploymentStore`, `InMemoryDeploymentStore`
  in tests, same JSON); `RestoreAsync` runs before the first tick, a restored commit finds its issues
  on the board by reference (`Followed.Restored`) before its pass does anything. A
  changed MCP tool description means `scripts/e2e/mcp/tools.golden.json` too.
- **The planner page follows the board and the agents (rc7).** `Planner.razor` subscribes to
  `PlannerService.Changed` and takes `Kept` (not while its own click runs; the walk keeps its
  order). `PlannerAgentState.razor` follows `AgentBoard.Changed` by itself: session/PR, else the
  runner's `queued` reason (`AgentRunnerReport.Queued`), else whether a runner is fresh.
  `AgentWork.Finished` names issues closed or in Done in the last 14 days and not being
  verified; the runner archives their sessions (analyses too). A Done Status leaves an open
  labelled issue out of the work. Runner config `sharedRepositories` (default
  TrueRelevance/planning) is exempt from one agent per repository. `/planner` without a view is
  the walk (v0.17.0; today is `/`); the walk's default is `newest`.
- **The analysis carries an implementation plan (rc6).** `RunnerAnalysis.Plan` -> `TriageNote.Plan`
  -> the comment's `#### Implementation plan`. The button is
  *analyse and plan*. A coding agent starts from it: the runner's `startPrompt` says so, and a
  code fix's FIRST plan gets the newest analysis as its one comment
  (`GitHubIssuePoller.Analysis`, author `AnalysisAuthor`, agent's account + marker only;
  `CodeFixCoordinator.FirstPlan` drops anything else).
- **GitHub loses items, and a board acts by itself.** An issue added to a project sometimes gets
  an item and is never listed; `auto-close issue` closes an issue whose status reaches the last
  column. Both are in `scripts/e2e/planner-live.sh` and its spec, which is why they look the way
  they do.

- **MCP (#307): `McpPlannerTools` -> `McpPlanner` -> `PlannerService`**, and `TriageRunner` for
  `analyse_planner_issue` only (the Analyse and plan button, approver role as in the console), nothing else.
  `McpPlanner` is the third facade `McpToolSurfaceTests` allows; it may not take anything from Web,
  CodeFix or Persistence. Its writes are the planner's methods with an `AuditOrigin` (the optional
  last parameter of every planner write, attached to the audit detail), authorised by
  `McpIncidentActions.Authorise`. A comment with an origin is `PlannerComment.Relayed` - NO marker,
  or a replan would pass an agent's words on as a person's. Edits of a title or description are
  `IGitHubClient.UpdateIssueAsync` (PATCH, only the fields that change). Several changes in one
  call stop at the first refusal (`StepsAsync`); a refusal of the first throws, a later one is
  `refused` in the answer beside `done`.

Locally: `"github": "stand-in"` turns the planner on against the stand-in's seeded board
(`infra/e2e/notification-receiver/GitHubStandIn.Project.cs`;
`curl http://$H:8110/github/control/project`) - and
`HEPHAISTO_URL=http://$H:8100 GITHUB_STANDIN_URL=http://$H:8110 scripts/e2e/ui/run.sh planner.spec.ts`
is how a change to it is accepted. After changing the stand-in, rebuild its image in the VM and
restart `deploy/teams-stand-in`. The MCP tools' spec, `planner-mcp.spec.ts`, also needs `"mcp": true`
and the pager tokens: `eval "$(scripts/e2e/mcp-secrets.sh --print)"`, then
`HEPHAISTO_MCP_URL=http://$H:8183/mcp HEPHAISTO_MCP_TOKEN=$PAGER_MCP_TOKEN_SHARED
HEPHAISTO_MCP_TOKEN_READONLY=$PAGER_MCP_TOKEN_READONLY` beside the two URLs above.
`scripts/e2e/planner-live.sh` is the same suite against
github.com and needs a token that can see the project - the bot's cannot; its header says how.

### The weekly review (#312)

`github.planner.review`: once a week (or on *run now*) every open issue of the planner's
organisation gets a verdict - close (with a reason), bug, feature, unsure - from read-only runner
tasks, and `/planner/review` lets a person decide each (`Planner/Review/`,
`Components/Pages/Review.razor`, `runner/prompts`, contract `review-*.schema.json` v1 in
dev-context). Things to know before touching it:

- **The run writes nothing to GitHub.** `ReviewRunner` reads (`ReviewFactsGatherer`: search,
  timeline, sub-issues, `GET /repos`; the board is the planner's kept one) and proposes. Nothing
  under `Planner/Review/` may call a client write - `ReviewRunnerTests.Nothing_of_the_review_calls_a_write_of_the_client`.
  The clicks are `ReviewActions` (agree, move, unsure, close what was decided), whose writes are
  `PlannerService` methods: Agree on a board bug is `SetFieldAsync` for Priority (skipped when the
  KEPT board shows it already), a close is `CloseReviewedAsync` - one comment signed like the
  planner's but WITHOUT the marker (the reason is Claude's), then the close by node id, always as
  completed, so it needs no board item. Then `IReviewStore.DecideAsync` / `MarkGoneAsync`. An
  archived repository is never tried; "Close N issues" is refused while a run is under way. Each
  decision click is one `planner.review` audit row - the decision's history.
- **One entry, one run.** `ReviewRunner.StartAsync` is the schedule's (`ReviewScheduler`) and
  `POST /api/planner/review/run`'s; one run at a time, in the process and in Postgres; a slot runs
  once (unique index), a missed one within the hour runs at startup; a Running run left by a dead
  process is marked Failed at startup and announced to nobody.
- **"Changed" is an `updated_at` that DIFFERS from the verdict's** (a reseeded stand-in moves it
  back). A change clears the person's decision; a recheck (`recheckAfterDays`) keeps it. A complete
  search that misses a verdict's issue marks it gone; a cut-off search (over 1000) marks nothing.
- **One batch, one verdict per issue.** The runner keeps only verdicts for issues in its batch (`keepBatch`); one
  left out is `unsure`, low. `tab` is the
  decision, else unsure for low confidence or group unsure, else the group. Counts on the run row
  are the tabs of all open verdicts at the end, decisions included.
- **The end of a run is ONE new message** (`ReviewAnnouncement`, event `PlannerReviewFinished`),
  staged in the same save as the run's end (`IReviewStore.EndRunAsync`) and sent by the outbox to
  every route that lists the event - recipients are the routing table's, as for every event; no
  setting of its own. Finished: "Weekly review: N to close, N bugs, N to build, N unsure", Info;
  failed: "Weekly review failed" and why, Warning. Its only link is `NotificationLinks.Review`
  (`<baseUrl>/planner/review`); the Teams bot renders `TeamsBotCards.ReviewEvent`, the problem as a
  plain text run. Never an edit (see the Teams bot below).
- **MCP is read-only for it**: `get_weekly_review` -> `McpPlanner.ReviewAsync` ->
  `ReviewReader.ReadAsync`, any token, filtered by tab and repository. The owner chose that every
  write is a person's click: do not add a review write tool.

Locally: `"github": "stand-in"` turns it on against the stand-in's `acme` (`GitHubStandIn.Review.cs`, seeded with
the board), and `"teams-bot": "stand-in"` routes the message (`values-dev-teams-bot.yaml`). The stand-in's
`GET /github/control/writes` shows that a run writes nothing, `/teams/messages` the message.
