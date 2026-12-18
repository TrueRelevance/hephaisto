using Hephaisto.Agent.Agents;
using Hephaisto.Agent.Deployments;
using Hephaisto.Agent.GitHub;
using Hephaisto.Agent.Planner;
using Hephaisto.Agent.Reviews;
using Hephaisto.Core.Domain;
using Hephaisto.Core.Planning;
using Hephaisto.Tests.TestData;

namespace Hephaisto.Tests.Planner;

/// <summary>
/// The today view's rows (v0.17.0): every row has a state, a turn and an action; each thing
/// shows once; the parts come in the owner's order. And the words of WorkStates, which the
/// agents page shows too.
/// </summary>
public sealed class TodayBoardTests
{
    private static readonly DateTimeOffset Now = Given.Now;
    private static readonly DateTimeOffset Yesterday = Now.UtcDateTime.Date.AddDays(-1);

    private static BoardItem Item(int number, bool open = true, DateTimeOffset? closedAt = null, BoardPullRequest[]? pulls = null) =>
        new($"PVTI_{number}", $"I_{number}", "acme/api", number, $"Issue {number}", $"https://github.com/acme/api/issues/{number}", "Task", "reporter",
            open, Now.AddDays(-9), Now.AddHours(-1), closedAt, null, 0, 0,
            new Dictionary<string, string> { ["Status"] = "Ready", ["Priority"] = "P1" }, [], [], pulls ?? []);

    private static PullRequestReviewRow Pull(int number, PullRequestReviewState state, int rounds = 1, DateTimeOffset? closedAt = null, string repository = "acme/web") =>
        new(repository, number, $"Pull {number}", $"https://github.com/{repository}/pull/{number}", "tr-agent-dev", false, "abc1234", Now.AddMinutes(-30), state, rounds,
            rounds == 0 ? null : new PostedReview(1, "abc1234", "COMMENT", rounds, "ok", Now.AddMinutes(-20), $"https://github.com/{repository}/pull/{number}#review-1"), null, closedAt);

    private static AgentSessionReport Session(string title, string status, string? repository = null, int? number = null, AgentPullRequestReport? pull = null) =>
        new(Guid.NewGuid().ToString("N"), title, status, repository, number, null, pull, 0, Now.AddMinutes(-5), null);

    private static AgentRunnerView Runner(params AgentSessionReport[] sessions) =>
        new("studio", "flo", Now.AddSeconds(-20), false, sessions, [], [new AgentQueuedReport("acme/infra", 3, "one agent per repository: acme/infra#2 has it")]);

    private static TodayIssue Issue(BoardItem item, TodayStage stage, string state, TodayTurn turn, string? link = null) =>
        new(item, new TodayCard(stage, state, null, link, link is null ? null : "#1", Now.AddMinutes(-10), turn, state), false, null);

    private static TodayInputs Inputs(
        TodayIssue[]? issues = null, BoardItem[]? closed = null, PullRequestReviewRow[]? pulls = null, AgentRunnerView[]? runners = null,
        DeploymentView[]? deployments = null, TodayIncident[]? incidents = null) =>
        new(issues ?? [], closed ?? [], pulls ?? [], runners ?? [], deployments ?? [], incidents ?? [], 5, TriageOn: true, AgentsOn: true, Yesterday);

    [Fact]
    public void Every_row_has_a_state_a_turn_and_an_action_and_the_parts_come_in_the_owners_order()
    {
        var rows = TodayBoard.Of(Inputs(
            issues:
            [
                Issue(Item(1), TodayStage.Open, "not started", TodayTurn.Nobody),
                Issue(Item(2), TodayStage.NeedsReview, "ready for review", TodayTurn.You, "https://github.com/acme/api/pull/20"),
                Issue(Item(3), TodayStage.AgentImplementing, "implementing", TodayTurn.Agent),
                Issue(Item(4), TodayStage.CanBeDone, "merged", TodayTurn.You),
            ],
            closed: [Item(9, open: false, closedAt: Now.AddHours(-3)), Item(10, open: false, closedAt: Yesterday.AddDays(-2))],
            pulls: [Pull(30, PullRequestReviewState.Ready), Pull(31, PullRequestReviewState.Reviewing), Pull(32, PullRequestReviewState.Reviewed),
                    Pull(33, PullRequestReviewState.Merged, closedAt: Now.AddHours(-1))],
            runners: [Runner(Session("acme/web#40", "running", "acme/web", 40), Session("acme/web#41", "waiting", "acme/web", 41))],
            incidents: [new TodayIncident(Guid.NewGuid(), "shop-api crash loop", IncidentState.Escalated, Now.AddMinutes(-7), "shop-api", Now.AddMinutes(-1)),
                        new TodayIncident(Guid.NewGuid(), "catalog-api OOM", IncidentState.Investigating, Now.AddMinutes(-2), "catalog-api", Now.AddMinutes(-1))]));

        rows.Should().OnlyContain(r => !string.IsNullOrWhiteSpace(r.State));
        rows.Select(r => r.Section).Should().BeInAscendingOrder();
        rows.Select(r => r.Key).Should().OnlyHaveUniqueItems();

        rows.Where(r => r.Section == TodaySection.NeedsYou).Select(r => r.Key).Should().BeEquivalentTo(
            "issue:acme/api#2", "issue:acme/api#4", "pull:acme/web#30", rows.Single(r => r.Reference == "acme/web#41").Key, rows.Single(r => r.Title == "shop-api crash loop").Key);
        rows.Where(r => r.Section == TodaySection.Running).Select(r => r.State).Should().BeEquivalentTo("implementing", "in review", "running", "queued", "investigating");
        rows.Where(r => r.Section == TodaySection.Planned).Select(r => r.Key).Should().Equal("issue:acme/api#1");
        rows.Where(r => r.Section == TodaySection.Done).Select(r => r.Key).Should().Equal("pull:acme/web#33", "issue:acme/api#9");

        rows.Should().NotContain(r => r.Reference == "acme/web#32", "the author's turn is the pull requests page's");
    }

    [Fact]
    public void Each_issue_offers_its_one_next_step()
    {
        var rows = TodayBoard.Of(Inputs(issues:
        [
            Issue(Item(1), TodayStage.Open, "not started", TodayTurn.Nobody),
            Issue(Item(2), TodayStage.NeedsReview, "ready for review", TodayTurn.You, "https://github.com/acme/api/pull/20"),
            Issue(Item(3), TodayStage.NeedsReview, "waiting for you", TodayTurn.You),
            Issue(Item(4), TodayStage.CanBeDone, "merged", TodayTurn.You),
            Issue(Item(5), TodayStage.PlanToReview, "plan ready", TodayTurn.You),
            Issue(Item(6), TodayStage.CheckFailed, "check failed", TodayTurn.You, "https://github.com/acme/api/issues/6#issuecomment-1"),
            Issue(Item(7), TodayStage.Deploying, "rolling out", TodayTurn.CI),
        ]));

        rows.ToDictionary(r => r.Reference, r => r.Action).Should().BeEquivalentTo(new Dictionary<string, TodayAction>
        {
            ["acme/api#1"] = TodayAction.Analyse,
            ["acme/api#2"] = TodayAction.Review,
            ["acme/api#3"] = TodayAction.AnswerAgent,
            ["acme/api#4"] = TodayAction.MarkDone,
            ["acme/api#5"] = TodayAction.HandToAgent,
            ["acme/api#6"] = TodayAction.ReadFinding,
            ["acme/api#7"] = TodayAction.Details,
        });
    }

    [Fact]
    public void A_pull_request_or_a_session_an_issue_of_the_day_stands_for_shows_once_on_the_issue()
    {
        var item = Item(1, pulls: [new BoardPullRequest("acme/api", 20, "https://github.com/acme/api/pull/20", BoardPullState.Open, Now.AddHours(-1))]);

        var rows = TodayBoard.Of(Inputs(
            issues: [Issue(item, TodayStage.NeedsReview, "ready for review", TodayTurn.You, "https://github.com/acme/api/pull/20")],
            pulls: [Pull(20, PullRequestReviewState.Ready, repository: "acme/api")],
            runners: [Runner(Session("acme/api#1", "waiting", "acme/api", 1, new AgentPullRequestReport(20, "https://github.com/acme/api/pull/20", "open", 1, "approve")))]));

        rows.Where(r => r.Kind != TodayKind.Queued).Should().ContainSingle().Which.Key.Should().Be("issue:acme/api#1");
    }

    [Fact]
    public void A_deployment_no_issue_of_the_day_stands_for_is_running_until_it_is_done_and_a_failed_one_is_yours()
    {
        DeploymentView D(string sha, string state) =>
            new("acme/web", sha, state, [new DeploymentStep("build", Now.AddMinutes(-20), "https://ci/run/" + sha, null)], [], [], null, null, null, null, null);

        var rows = TodayBoard.Of(Inputs(deployments: [D("aaaaaaa1", "rolling out"), D("bbbbbbb2", "failed"), D("ccccccc3", "done")]));

        rows.Single(r => r.Reference == "acme/web@aaaaaaa").Should().Match<TodayRow>(r => r.Section == TodaySection.Running && r.Turn == TodayTurn.CI && r.State == "rolling out");
        rows.Single(r => r.Reference == "acme/web@bbbbbbb").Should().Match<TodayRow>(r => r.Section == TodaySection.NeedsYou && r.State == "CI failed" && r.Action == TodayAction.ReadFinding);
        rows.Single(r => r.Reference == "acme/web@ccccccc").Section.Should().Be(TodaySection.Done);
    }

    [Theory]
    [InlineData(PullRequestReviewState.Ready, "ready for you", TodayTurn.You, "round 2 of 5")]
    [InlineData(PullRequestReviewState.HandedOver, "ready for you", TodayTurn.You, "all 5 review rounds")]
    [InlineData(PullRequestReviewState.Waiting, "review queued", TodayTurn.Hephaisto, "round 3 of 5")]
    [InlineData(PullRequestReviewState.Reviewing, "in review", TodayTurn.Hephaisto, "round 3 of 5 runs now")]
    [InlineData(PullRequestReviewState.Failed, "review failed", TodayTurn.Hephaisto, "round 3 of 5 failed")]
    [InlineData(PullRequestReviewState.WaitingForBase, "waits for its base", TodayTurn.Hephaisto, "stacked on")]
    [InlineData(PullRequestReviewState.Reviewed, "author's turn", TodayTurn.Author, "round 2 of 5")]
    [InlineData(PullRequestReviewState.Skipped, "not reviewed", TodayTurn.Author, "draft")]
    [InlineData(PullRequestReviewState.Merged, "merged", TodayTurn.Nobody, null)]
    [InlineData(PullRequestReviewState.Closed, "closed", TodayTurn.Nobody, "without a merge")]
    public void A_pull_request_says_whose_turn_it_is_and_which_round(PullRequestReviewState state, string word, TodayTurn turn, string? why)
    {
        var w = WorkStates.OfPull(Pull(70, state, rounds: 2), null, 5);

        w.State.Should().Be(word);
        w.Turn.Should().Be(turn);

        if (why is not null)
        {
            w.Why.Should().Contain(why);
        }
    }

    [Fact]
    public void A_merged_pull_request_is_CIs_while_its_deployment_runs()
    {
        var d = new DeploymentView("acme/web", "abc1234def", "rolling out", [], [], [], "1/2", null, null, null, null);

        WorkStates.OfPull(Pull(70, PullRequestReviewState.Merged), d, 5).Should().Match<WorkState>(w => w.Turn == TodayTurn.CI && !w.Done && w.State == "rolling out");
        WorkStates.OfPull(Pull(70, PullRequestReviewState.Merged), d with { State = "done" }, 5).Done.Should().BeTrue();
    }

    [Theory]
    [InlineData("running", null, null, "running", TodayTurn.Agent)]
    [InlineData("waiting", null, null, "waiting for you", TodayTurn.You)]
    [InlineData("idle", null, null, "waiting for you", TodayTurn.You)]
    [InlineData("error", null, null, "stopped", TodayTurn.You)]
    [InlineData("waiting", "open", PullRequestReviewState.Ready, "waiting for your review", TodayTurn.You)]
    [InlineData("waiting", "open", PullRequestReviewState.Reviewing, "waiting for Hephaisto's review", TodayTurn.Hephaisto)]
    [InlineData("running", "open", PullRequestReviewState.Reviewed, "answering review", TodayTurn.Agent)]
    [InlineData("waiting", "open", PullRequestReviewState.Reviewed, "review to answer", TodayTurn.Agent)]
    [InlineData("waiting", "merged", PullRequestReviewState.Merged, "done", TodayTurn.Nobody)]
    public void A_session_says_what_the_agent_does_or_what_it_waits_for(string status, string? prState, PullRequestReviewState? review, string word, TodayTurn turn)
    {
        var pr = prState is null ? null : new AgentPullRequestReport(70, "https://github.com/acme/web/pull/70", prState, 1, null);
        var row = review is { } r ? Pull(70, r) : null;

        var w = WorkStates.OfSession(Session("acme/web#7", status, "acme/web", 7, pr), row, null, 5);

        w.State.Should().Be(word);
        w.Turn.Should().Be(turn);
    }

    [Fact]
    public void A_session_checking_a_deployment_or_writing_an_analysis_says_so()
    {
        var checking = new DeploymentView("acme/web", "abc1234def", "settled check asked", [], [], ["acme/web#7"], null, Now.AddMinutes(-30), Now.AddMinutes(-25), Now.AddMinutes(-1), null);

        WorkStates.OfSession(Session("acme/web#7", "running", "acme/web", 7), null, checking, 5).State.Should().Be("checking a deployment");
        WorkStates.OfSession(Session($"acme/web#7 analysis {Guid.NewGuid():N}", "running", "acme/web", 7), null, null, 5)
            .Should().Match<WorkState>(w => w.State == "analysing" && w.Turn == TodayTurn.Claude);
    }

    [Fact]
    public void An_answered_check_is_no_longer_the_agents_the_settled_works_is_done_and_anything_else_is_the_owners()
    {
        // planning#162 on 2026-12-03: both checks of CaitApi@db400c8 said works, and today still said "settled check, agent".
        var settled = new DeploymentView("acme/web", "abc1234def", "settled check asked", [], [], ["acme/web#7"], "1 of 1", Now.AddMinutes(-30), Now.AddMinutes(-25), Now.AddMinutes(-5), null);
        var works = new IssueNotes(null, false, "Settled check: works", Now.AddMinutes(-1), null, new CheckNote("works", Now.AddMinutes(-20), null), new CheckNote("works", Now.AddMinutes(-1), null));

        WorkStates.Deployment(settled).Should().Match<WorkState>(w => w.Turn == TodayTurn.Agent && !w.Done, "without its comments the answer is not known");
        WorkStates.Deployment(settled, works).Should().Match<WorkState>(w => w.Done && w.State == "deployed");
        WorkStates.Deployment(settled, works with { Settled = new CheckNote("looks wrong", Now.AddMinutes(-1), null) })
            .Should().Match<WorkState>(w => w.Turn == TodayTurn.You && w.Why!.Contains("looks wrong"));
        WorkStates.Deployment(settled, works with { Settled = new CheckNote("works", Now.AddMinutes(-10), null) })
            .Should().Match<WorkState>(w => w.Turn == TodayTurn.Agent, "an answer from before the check was asked is the last rollout's");
        WorkStates.Deployment(settled with { State = "startup check asked", SettledAskedAt = null }, works with { Settled = null })
            .Turn.Should().Be(TodayTurn.Hephaisto, "the startup check passed; the settled one is Hephaisto's to ask");

        WorkStates.OfSession(Session("acme/web#7", "waiting", "acme/web", 7), null, settled, 5, works).Done.Should().BeTrue();

        var row = Pull(9, PullRequestReviewState.Merged, closedAt: Now.AddHours(-1));
        var withPull = settled with { PullRequests = [new BoardPullRequest("acme/web", 9, "https://github.com/acme/web/pull/9", BoardPullState.Merged, Now.AddHours(-1))] };
        var rows = TodayBoard.Of(Inputs(pulls: [row], deployments: [withPull]) with { Notes = r => r == "acme/web#7" ? works : null });
        rows.Should().NotContain(r => r.Section == TodaySection.Running);
    }

    [Fact]
    public void The_newest_answered_check_decides_a_startup_check_too_early_to_tell_is_over_once_the_settled_one_works()
    {
        // hephaisto#353: three merged pull requests stayed under "needs you" for days, their startup
        // check "too early to tell", their settled check "works".
        var settled = new DeploymentView("acme/web", "abc1234def", "settled check asked", [], [], ["acme/web#7"], "1 of 1", Now.AddMinutes(-30), Now.AddMinutes(-25), Now.AddMinutes(-5), null);
        var early = new IssueNotes(null, false, "Settled check: works", Now.AddMinutes(-1), null,
            new CheckNote("too early to tell. Started cleanly", Now.AddMinutes(-20), null), new CheckNote("works", Now.AddMinutes(-1), null));

        WorkStates.Deployment(settled, early).Should().Match<WorkState>(w => w.Done && w.State == "deployed");
        WorkStates.OfPull(Pull(9, PullRequestReviewState.Merged), settled, 5, early).Done.Should().BeTrue();
        WorkStates.Deployment(settled, early with { Settled = null })
            .Should().Match<WorkState>(w => w.Turn == TodayTurn.You && w.Why!.Contains("startup check"), "while the settled check is not answered, the startup answer stands");
        WorkStates.Deployment(settled, early with { Startup = new CheckNote("works", Now.AddMinutes(-20), null), Settled = new CheckNote("looks wrong", Now.AddMinutes(-1), null) })
            .Should().Match<WorkState>(w => w.Turn == TodayTurn.You && w.Why!.Contains("settled check"));
    }

    [Fact]
    public void A_failed_or_given_up_commit_is_done_once_a_newer_commit_of_its_repository_rolled_out()
    {
        // hephaisto#353: one overtaken by the next merge within minutes never ran in a pod of its
        // own and was given up; a CI failure a later build fixed stayed the owner's.
        static DeploymentView At(string repository, string sha, string state, DateTimeOffset first, DateTimeOffset? rolledOut = null) =>
            new(repository, sha, state, [new DeploymentStep("build", first, null, null)], [], [], null, rolledOut, null, null, state is "failed" or "given up" ? "not rolled out in time" : null);

        var givenUp = At("acme/web", "aaaaaaa1", "given up", Now.AddHours(-10));
        var failed = At("acme/web", "bbbbbbb2", "failed", Now.AddHours(-9));
        var newer = At("ACME/web", "ccccccc3", "settled check asked", Now.AddHours(-8), Now.AddHours(-7));
        var older = At("acme/web", "ddddddd4", "done", Now.AddHours(-12), Now.AddHours(-11));
        var other = At("acme/api", "eeeeeee5", "failed", Now.AddHours(-10));

        var views = DeploymentTracker.Overtaken([givenUp, failed, newer, older, other]);

        views.Where(v => v.Repository == "acme/web" && v.Sha is "aaaaaaa1" or "bbbbbbb2").Should().AllSatisfy(v =>
        {
            v.State.Should().Be("done");
            v.Problem.Should().Contain("ccccccc");
        });
        views.Single(v => v.Sha == "eeeeeee5").State.Should().Be("failed", "no newer commit of its own repository rolled out");
        DeploymentTracker.Overtaken([failed, At("acme/web", "fffffff6", "building", Now.AddHours(-1))]).Single(v => v.Sha == "bbbbbbb2").State
            .Should().Be("failed", "a newer commit only counts once it rolled out");
        DeploymentTracker.Overtaken([failed, older]).Single(v => v.Sha == "bbbbbbb2").State.Should().Be("failed", "an older rollout does not carry its change");
        WorkStates.OfPull(Pull(9, PullRequestReviewState.Merged), views.Single(v => v.Sha == "aaaaaaa1"), 5).Done.Should().BeTrue();
    }

    [Fact]
    public void The_notes_are_read_for_the_issues_of_every_followed_commit_not_only_todays()
    {
        // hephaisto#333, rc8's rollout on 2026-12-07: the tracker took back 27 commits of the week, the
        // notes started empty, and CaitUrlScraper#37 - planning#203, closed 2026-12-04, its settled check
        // answered works - sat in "running now" as a settled check, because #203's notes were never read.
        var today = Item(1);
        var closedToday = Item(2, open: false, closedAt: Now.AddHours(-2));
        var closedEarlier = Item(3, open: false, closedAt: Now.AddDays(-3));
        var unrelated = Item(4, open: false, closedAt: Now.AddDays(-3));
        var followed = new DeploymentView("acme/web", "abc1234def", "settled check asked", [], [], ["ACME/api#3", "acme/api#2"], "1 of 1",
            Now.AddDays(-3), Now.AddDays(-3), Now.AddDays(-3), null);

        TodayBoard.NotesFor([today], [closedToday], [today, closedToday, closedEarlier, unrelated], [followed])
            .Select(i => i.Reference).Should().Equal("acme/api#1", "acme/api#2", "acme/api#3");
        TodayBoard.NotesFor([today], [], null, [followed]).Select(i => i.Reference).Should().Equal(["acme/api#1"], "no board read yet: only today's");
    }

    [Fact]
    public void Incidents_quiet_since_before_yesterday_are_one_row_and_an_approval_is_always_its_own()
    {
        var old = Yesterday.AddDays(-20);
        var rows = TodayBoard.Of(Inputs(incidents:
        [
            new TodayIncident(Guid.NewGuid(), "old one", IncidentState.Escalated, old, "a", old),
            new TodayIncident(Guid.NewGuid(), "old two", IncidentState.Escalated, old, "b", old.AddHours(1)),
            new TodayIncident(Guid.NewGuid(), "waits", IncidentState.AwaitingApproval, old, "c", old),
        ]));

        rows.Single(r => r.Title == "waits").Section.Should().Be(TodaySection.NeedsYou);
        rows.Single(r => r.Key == "incidents:older").Should().Match<TodayRow>(r => r.Title == "2 older open incidents" && r.Section == TodaySection.Running);
        rows.Should().HaveCount(2);
    }

    [Fact]
    public void One_alerts_incidents_are_one_row_below_the_work_and_the_filter_shows_either_part()
    {
        var recent = Now.AddMinutes(-3);
        var rows = TodayBoard.Of(Inputs(
            issues: [Issue(Item(3), TodayStage.AgentImplementing, "implementing", TodayTurn.Agent)],
            incidents:
            [
                new TodayIncident(Guid.NewGuid(), "api crash loop", IncidentState.Investigating, Now.AddHours(-2), "api", recent, "KubePodCrashLooping"),
                new TodayIncident(Guid.NewGuid(), "worker crash loop", IncidentState.Investigating, Now.AddHours(-1), "worker", recent.AddMinutes(-1), "KubePodCrashLooping"),
                new TodayIncident(Guid.NewGuid(), "web crash loop", IncidentState.Detected, Now.AddHours(-3), "web", recent, "KubePodCrashLooping"),
                new TodayIncident(Guid.NewGuid(), "one of its own", IncidentState.Investigating, Now.AddHours(-1), "db", recent, "PostgresDown"),
                new TodayIncident(Guid.NewGuid(), "approve me", IncidentState.AwaitingApproval, Now.AddHours(-1), "api", recent, "KubePodCrashLooping"),
            ]));

        var grouped = rows.Single(r => r.Key == "incidents:alert:KubePodCrashLooping:running");
        grouped.Should().Match<TodayRow>(r => r.Title == "KubePodCrashLooping" && r.Reference == "3 incidents" && r.State == "investigating"
            && r.Link == "incidents?alert=KubePodCrashLooping" && r.IncidentId == null && r.Since == Now.AddHours(-3));
        grouped.Detail.Should().Contain("api, worker, web");
        rows.Single(r => r.Title == "one of its own").IncidentId.Should().NotBeNull("one incident of an alert is its own row");
        rows.Single(r => r.Title == "approve me").Section.Should().Be(TodaySection.NeedsYou, "an action to approve is never folded into its alert");

        var running = rows.Where(r => r.Section == TodaySection.Running).ToList();
        running[0].Kind.Should().Be(TodayKind.Issue, "the work comes first");
        running.Skip(1).Should().OnlyContain(r => r.Kind == TodayKind.Incident, "the incidents below it");

        TodayBoard.Show(rows, "work").Should().OnlyContain(r => r.Kind != TodayKind.Incident).And.HaveCount(1);
        TodayBoard.Show(rows, "incidents").Should().OnlyContain(r => r.Kind == TodayKind.Incident).And.HaveCount(3);
        TodayBoard.Show(rows, null).Should().HaveCount(rows.Count);
        TodayBoard.Show(rows, "nonsense").Should().HaveCount(rows.Count, "an unknown filter shows everything");
    }

    [Fact]
    public void The_quiet_row_leads_to_the_quiet_incidents()
    {
        var old = Yesterday.AddDays(-3);
        var row = TodayBoard.Of(Inputs(incidents: [new TodayIncident(Guid.NewGuid(), "old", IncidentState.Escalated, old, "a", old, "Noisy")])).Single();

        row.Key.Should().Be("incidents:older");
        row.Link.Should().Be("incidents?signal=quiet");
        row.Detail.Should().Contain("of 1 alerts");
        TodayBoard.IncidentsHref().Should().Be("incidents?state=open");
        TodayBoard.IncidentsHref(alert: "a b").Should().Be("incidents?alert=a%20b");
    }
}
