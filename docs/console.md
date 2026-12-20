# The console

The pages, what feeds them, reviews and coding agents, and how its look is tested. The rules of the look are in [design.md](design.md).

## The console's pages, as of v0.17.0-rc3

The owner, 2026-12-02: "today view is by far the most important view as it represents what is
currently happening". Four tabs (`NavMenu.razor`): **today** (`/`, also `/today`), **planning**
(`/planner`), **agents & PRs** (`/agents`, also `/pullrequests`), **incidents** (`/incidents`);
health, status, search and account are in the *more* menu. The code-fix pages and the work items
are gone from the console - their backend and the MCP tools are not -
and `Pages/Moved.razor` sends `/codefixes`, `/codefixes/{id}` (an incident's attempt to
`incidents/{id}#codefix`) and `/workitems` to today; `/planner?view=today` redirects to `/`.

- **The today page is ONE pure function's rows**: `TodayBoard.Of(TodayInputs)` in
  `Planner/TodayBoard.cs` (test `TodayBoardTests`) - every issue of the day via `TodayStages.Of`,
  then sessions, queued issues, pull requests and deployments no issue of the day stands for,
  incidents with a signal since yesterday (older open ones are ONE row), and closed items since
  yesterday. Each `TodayRow` has a section (needs you, running now, planned and not started, done
  recently), ONE state word, a turn (`TodayTurn`: you, agent, Claude, Hephaisto, CI, author,
  nobody), since when and ONE action. A new kind of row goes there, never into the page.
- **A state's word and turn are ONE place each**: an issue's in `TodayCard.Word`/`Up` (set at
  each `TodayStages.Of` return), a session's, pull request's and deployment's in
  `Agents/WorkStates.cs` (`OfSession`, `OfPull`, `Deployment`). The agents & PRs page and the
  today page render the same records; a turn is a glyph, a word AND a colour (`turn-*` class).
- **An issue has a page of its own** (v0.17.0-rc3): `/issue/{owner}/{repo}/{number}`, `IssuePage` in
  `Planner.razor` - one component for today, planning and the issue page (`IsToday`, `IsIssue` by
  path) so every click handler is shared. It keeps the old drawer's testids (`planner-detail`,
  `planner-detail-stage`, `planner-detail-actions`, `planner-detail-close` - now a link back to
  today) and adds `issue-pulls`, `issue-timeline` (`Planner/IssueTimeline.cs`, pure) and
  `claude-code`. `?detail=<item>` redirects there. `PlannerService.IssueHref` builds the address;
  `DetailHrefFor` answers it for board issues, so a link inside a comment works from any page.
- **Today shows all, the work or the incidents** (`?show=work|incidents`, `TodayBoard.Show`);
  in each part the incidents come below the work, at most three before "show all", and one
  alert's current incidents are one row (`incidents:alert:<name>:<part>`) leading to
  `/incidents?alert=<name>`. Each row has a kind badge (`today-kind`, `hp-kind kind-*`).
- **Incidents page** (`Incidents.razor`): the filter is the address (`state`, `kind`, `ns`,
  `alert` - `-` for no alert - and `signal`, `IncidentNoise.SignalWindow`); groups by alert
  (`IncidentQueries.AlertGroupsAsync`); *noise* / *false positive* per group, row and incident page
  are `CloseAsNoiseAsync` - the ordinary close with a fixed first word in the reason plus one
  alert-note entry. No new state.
- **Open in Claude Code** (`Components/ClaudeCodeSession.razor`, `AgentBoard.Open`/`SessionFor`):
  an ask in memory, handed to the runner as `open` in the work; the runner opens an empty session
  in its `ownerGroup` and reports it as `owned`. Session titles are an identifier and a few words
  (`Agents/SessionTitles.cs`, the runner's `sessionKey`): match by the identifier followed by the
  end or a space, NEVER by the whole title.
- **Planning** is *plan the day* (the walk, and below it the day's lists: planned, left over, put
  away, later - testids `planner-today-*`, `planner-leftover-*`, `planner-away-*`, `planner-later-*`),
  *backlog* (grouped or by status), *new issue*, *search*, and the weekly review's own page.
- **e2e**: `incidents.spec.ts` (fires its own alerts at the webhook, `WEBHOOK_TOKEN` when the
  install has one, and closes them again), `today.spec.ts`, `work.spec.ts`, `navigation.spec.ts`,
  `planner.spec.ts` and `devices.spec.ts` (#335: phones and a tablet - no page wider than the
  screen, the tabs a bar at the foot, 16px fields) run in CI
  (job `e2e-ui`, kind + the GitHub stand-in, `values-pager.yaml` + `values-dev-github.yaml`).
  Sessions are seeded through `POST /api/runner/report` with the stand-in's token, for issues of
  `acme/e2e-ui`, which is on no board. The stand-in has no pull requests for the reviewer and no
  deployments: those states are unit-tested only.

## The developer home, as of v0.16.0

The console was three areas - planning, implementing, monitoring - until v0.17.0's four tabs (above); every system of record
stays where it is: issues and the board on GitHub, coding agents in agent-deck on the Studio,
dashboards in Grafana. Hephaisto is the screen in front of them.

- **`/health` reads through grafana-mcp, never Prometheus directly** (`Health/HealthBoard.cs`):
  `query_prometheus` with `queryType: instant` and `endTime: now` (`startTime` is ignored for an
  instant query and an empty `endTime` is a syntax error - measured on mcp-grafana 2.0.1). The
  answer is `{"data":[{"metric":{},"value":[ts,"v"]}]}`; `HealthAnswer.Parse` is pure and its
  test is the shape. A tile's text is configuration and still rendered as text; its link only
  through `Display.HttpUrl`. The dev stack names four tiles in `values-dev.yaml`, and
  `navigation.spec.ts` holds that each has a number.
- **The nav's testids are what the e2e suite finds links by** (`nav-today`, `nav-planner`,
  `nav-agents`, `nav-incidents`, and `nav-health`/`nav-status`/`nav-search`/`nav-account` in *more*).
- **Pull request reviews are level-triggered and store nothing** (`Reviews/`, `runner/prompts/pr-review.md`,
  contract `pr-review-*.schema.json`). A review of Hephaisto's is known by its account AND its
  marker (`PullRequestReviewText`); a head with one is done, a head without one is offered to the runner, and
  `MaxReviewsPerPullRequest` ends the loop. Running reviews, failed heads (an hour's pause) and the
  page's snapshot are memory. `PullRequestReviewRunner.cs` is the ONLY caller of
  `CreatePullRequestReviewAsync` - a test holds it: a review is the one thing Hephaisto writes on
  GitHub unasked, and it is advice.
- **Rounds are bigger, not more** (rc2): a head is reviewed only after the pull request was quiet
  for `SettleFor` (its `updated_at`, which a reply or a push moves), and the marker carries
  `diff=<12 hex>`, `PullRequestReviewText.DiffHash` of the pull request's own files - a new head with
  the last review's hash is marked reviewed without another round. Found on the first real session
  (CaitMediaScraper#89): a stacked pull request spent a round on every merge of its base. A marker
  without `diff=` (before rc2) parses, and only never matches. Since rc26 the hash is of the added and
  removed lines only, so a merged base that moved a hunk or its context is no new round either (a
  review from before rc26 matches no new hash: one round more, once), and a pull request whose base
  branch is another open pull request's head is `WaitingForBase` - nothing read, nothing started -
  until that one is approved on its head or merged (`ApprovedAtHead`, from what `seen` holds).
- **The ready label is the reviewer's only other GitHub write** (rc3): `KeepReadyLabelAsync` puts
  `ReadyLabel` on a pull request that is `Ready` (approve on its head) or `HandedOver`, and takes it
  off otherwise - only when that differs from the labels GitHub listed. It is why
  `PullRequestReviewRunner.cs` is the second allowed caller of `AddLabelAsync`/`RemoveLabelAsync` in
  `GitHubClientTests.Nothing_but_the_planner_calls_what_closes_or_takes_away` (owner's decision,
  2026-12-01). Approvals are still posted as comments (`approve: false`), so the label is the
  only way GitHub shows what is ready.
- **`owner/*` is a search, not a list** (rc4): `SearchOpenPullRequestsAsync` / `SearchFinishedPullRequestsAsync`
  are GraphQL searches (`org:<owner> is:pr ... archived:false`), a point of the GraphQL budget per
  hundred, because a REST list per repository on every poll does not fit 5,000 requests an hour
  for an organisation. GraphQL names an app `slug`, REST `slug[bot]`: `FoundPullRequest` appends
  `[bot]` so `SkipAuthors` and every login comparison stay REST's. An `owner/repo` beside its
  `owner/*` is covered (`SingleRepositories`). `QuietFor` skips a pull request before its reviews
  are read and leaves its labels alone - a ready pull request keeps its label while it waits.
- **Coding agents are pulled, never pushed to** (`Agents/`, `runner/`). The runner on the Studio
  asks `/api/runner/work`, starts agent-deck sessions titled `owner/repo#n` in group
  `hephaisto/tasks`, hands reviews on, and reports; Hephaisto stores the reports in memory and
  the hand-off as a LABEL on the issue (`github.agents.label`). `/api/runner` is outside the
  console's sign-in and checks a GitHub token with GitHub (`RunnerIdentity`, a login in
  `github.agents.logins`, the token's hash cached ten minutes); it is 404 while agents are off.
  `SetAgentAsync` is a planner write like any other, so it lives in `PlannerService`.
- **The runner is one TypeScript file Node runs as it is** (type stripping: no enums, no
  parameter properties, no dependencies). Its decisions are pure exports with a table test
  (`node --test runner/test/runner.test.ts`). Against the stand-in, whose `/user` answers the bot for any
  token, run it with `HEPHAISTO_RUNNER_TOKEN=<20+ characters>` and `HEPHAISTO_RUNNER_DRY_RUN=1` -
  never send the owner's `gh` token to the dev cluster.
- **A light review is decided per head from the change's files** (#362): a repository with `Light`
  paths has its pull request's files read for every new head (one that cannot be read waits); when
  every file matches, the round limit is 1 (`MaxRounds(light)`), `SecondWanted` is false and the
  verdict is posted as a comment. Nothing new is stored: `KnownReviews.Light` holds it for the head,
  and a restart reads the files again. A light review that asks for changes is `HandedOver`.
- **A review's comments are held to the diff's new-side lines** by the hunk header's counts (the runner's
  `commentableLines`), and what does not fit moves into the summary.

## The console has a design language, as of v0.4.0

**Read [`docs/design.md`](design.md) before changing any CSS.** Four rules there are enforced
by tests rather than by goodwill, and the first two will fail your build:

- **Colours live in `src/Hephaisto.Agent/wwwroot/tokens.css` and nowhere else.** A hex, `rgb()` or
  `hsl()` literal in `app.css` or `website/site.css` fails `./scripts/test.sh`. Two colours escaped
  before the rule existed and rendered near-black on dark red in light mode for three releases.
- **A token needs a consumer in the same commit** - the design form of the config rule above.
- Both themes are held to the same contrast bar, asserted in tests.
- State is never colour alone: glyph, word, then colour.
- **Since v0.15.0 the language is True Relevance v3** (docs/design.md says what that means): brand
  hues only as `--wash-*` fields, solid only as `--brand-*` circles behind a glyph; controls are
  pills, cards are `--radius-lg` with `--shadow-card`, no coloured left stripes and no rule under a
  heading. `.hp-submit` is ink as a form's primary and the yellow wash inside an `.hp-field` row.

Half the system is in C#. `Components/Display.cs` owns the glyph vocabulary, the enum-to-class
mapping and every number format; changing what a state looks like usually means touching both files.

### There is a visual safety net, and it is not the console suite

```sh
scripts/visual-test.sh            # compare against the committed baselines
scripts/visual-test.sh --update   # regenerate them, then LOOK at the diff
```

`scripts/e2e/ui` asserts BEHAVIOUR against a live agent and every one of its assertions passes
against a console whose layout has collapsed. The visual baselines are separate, need no cluster,
and photograph [`design/gallery.html`](../design/gallery.html) - every component the language has to
keep working, rendered from the shipping stylesheet with frozen data.

**If you change a component, change it in the gallery too**, or the net stops covering it.

Always runs in the pinned Playwright container, including on this machine. Font rasterisation is
not portable, and baselines that fail in CI on antialiasing are baselines people learn to
re-baseline past. Requires docker.

### `website/` is the second consumer

`website/tokens.css` and the two font binaries are byte-identical copies of the console's, and a
test fails if they ever differ. Update them with `cp`, never by editing:

```sh
cp src/Hephaisto.Agent/wwwroot/tokens.css website/tokens.css
```
