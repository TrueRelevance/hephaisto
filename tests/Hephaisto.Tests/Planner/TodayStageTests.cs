using Hephaisto.Agent.Agents;
using Hephaisto.Agent.Deployments;
using Hephaisto.Agent.GitHub;
using Hephaisto.Agent.Planner;
using Hephaisto.Agent.Reviews;
using Hephaisto.Core.Planning;
using Hephaisto.Tests.TestData;

namespace Hephaisto.Tests.Planner;

/// <summary>
/// The today view for the person (v0.16.0-rc8): one stage per issue, from what Hephaisto already
/// knows. One test per stage, and the ones that decide between two.
/// </summary>
public sealed class TodayStageTests
{
    private static readonly DateTimeOffset Now = Given.Now;

    private const string Label = "not verified";

    private static BoardItem Item(BoardPullRequest[]? pulls = null, BoardLabel[]? labels = null, DateTimeOffset? statusAt = null) =>
        new("PVTI_7", "I_7", "acme/api", 7, "Issue 7", "https://github.com/acme/api/issues/7", "Task", "reporter",
            true, Now.AddDays(-9), Now.AddHours(-1), null, null, 0, 0,
            new Dictionary<string, string> { ["Status"] = "Ready", ["Priority"] = "P1" }, labels ?? [], [], pulls ?? [],
            FieldsChangedAt: new Dictionary<string, DateTimeOffset> { ["Status"] = statusAt ?? Now.AddDays(-2) });

    private static BoardPullRequest Pull(BoardPullState state, DateTimeOffset? at = null) =>
        new("acme/api", 70, "https://github.com/acme/api/pull/70", state, at ?? Now.AddHours(-2));

    private static PullRequestReviewRow Row(PullRequestReviewState state, int rounds = 1) =>
        new("acme/api", 70, "Fix it", "https://github.com/acme/api/pull/70", "tr-agent-dev", false, "abc1234", Now.AddMinutes(-30), state, rounds,
            rounds == 0 ? null : new PostedReview(1, "abc1234", "COMMENT", rounds, "ok", Now.AddMinutes(-20), "https://github.com/acme/api/pull/70#review-1"), null);

    private static DeploymentView Deployment(string state, DateTimeOffset? rolledOut = null, DateTimeOffset? startup = null, DateTimeOffset? settled = null, string? problem = null) =>
        new("acme/api", "abc1234def", state, [new DeploymentStep("build", Now.AddMinutes(-50), "https://ci/run/1", null)], [Pull(BoardPullState.Merged)], ["acme/api#7"],
            null, rolledOut, startup, settled, problem);

    private static TriageRun Analysis(TriageState state, bool onRunner = true, string? runner = "studio") =>
        new("acme/api", 7, "https://github.com/acme/api/issues/7", Guid.NewGuid(), string.Empty, "florian", Now.AddMinutes(-3), state, null, null,
            OnRunner: onRunner, Runner: runner);

    private static TodayCard Of(
        BoardItem? item = null,
        AgentIssueState? agent = null,
        TriageRun? triage = null,
        IssueNotes? notes = null,
        PullRequestReviewRow[]? pulls = null,
        DeploymentView? deployment = null,
        bool deploymentsOn = true) =>
        TodayStages.Of(new TodayFacts(item ?? Item(), agent, triage, notes, pulls ?? [], deployment, deploymentsOn, Label, Now));

    [Fact]
    public void An_issue_nobody_works_on_is_open()
    {
        var card = Of();

        card.Stage.Should().Be(TodayStage.Open);
        card.Group.Should().Be("open");
    }

    [Fact]
    public void Claude_at_it_is_analysing_and_says_where()
    {
        var card = Of(triage: Analysis(TriageState.Running));

        card.Stage.Should().Be(TodayStage.Analysing);
        card.Detail.Should().Be("in a session on studio");
        card.Group.Should().Be("agents");

        Of(triage: Analysis(TriageState.Running, onRunner: false) with { Limited = true }).Detail.Should().Contain("without code");
    }

    [Fact]
    public void A_posted_plan_with_nothing_done_since_is_the_persons_to_review()
    {
        var notes = new IssueNotes(Now.AddHours(-1), true, null, null, null);

        var card = Of(notes: notes, triage: Analysis(TriageState.Done));

        card.Stage.Should().Be(TodayStage.PlanToReview);
        card.Group.Should().Be("you");
        card.Since.Should().Be(Now.AddHours(-1));
    }

    [Fact]
    public void A_plan_is_not_to_review_when_the_status_moved_after_it_or_the_analysis_was_limited()
    {
        Of(item: Item(statusAt: Now.AddMinutes(-10)), notes: new IssueNotes(Now.AddHours(-1), true, null, null, null)).Stage.Should().Be(TodayStage.Open);
        Of(notes: new IssueNotes(Now.AddHours(-1), false, null, null, null)).Stage.Should().Be(TodayStage.Open);
    }

    [Fact]
    public void Handed_over_the_agent_implements_runs_or_waits_in_the_queue_with_the_reason()
    {
        Of(agent: new AgentIssueState("studio", "running", null, null, null, Now)).Stage.Should().Be(TodayStage.AgentImplementing);

        var queued = Of(agent: new AgentIssueState("studio", null, null, "acme/api has an agent already (acme/api#5)", null, Now));
        queued.Stage.Should().Be(TodayStage.AgentImplementing);
        queued.Words.Should().Be("queued for an agent");
        queued.Detail.Should().Contain("acme/api#5");

        Of(agent: new AgentIssueState(null, null, null, null, null, null)).Detail.Should().Contain("no runner reported lately");
    }

    [Fact]
    public void An_agent_whose_turn_ended_without_a_pull_request_waits_for_the_person()
    {
        var card = Of(agent: new AgentIssueState("studio", "waiting", null, null, null, Now));

        card.Stage.Should().Be(TodayStage.NeedsReview);
        card.Words.Should().Be("the agent waits for you");
    }

    [Fact]
    public void A_pull_request_with_its_review_pending_or_running_is_in_hephaistos_review()
    {
        var item = Item([Pull(BoardPullState.Open)]);

        Of(item: item, pulls: [Row(PullRequestReviewState.Waiting, rounds: 0)]).Stage.Should().Be(TodayStage.InHephaistoReview);

        var running = Of(item: item, pulls: [Row(PullRequestReviewState.Reviewing)]);
        running.Stage.Should().Be(TodayStage.InHephaistoReview);
        running.Words.Should().Be("Hephaisto reviews it");
        running.Link.Should().Be("https://github.com/acme/api/pull/70");
    }

    [Fact]
    public void A_pull_request_hephaistos_review_passed_or_gave_up_on_needs_the_persons_review_and_links_it()
    {
        var item = Item([Pull(BoardPullState.Open)]);

        var ready = Of(item: item, pulls: [Row(PullRequestReviewState.Ready)]);
        ready.Stage.Should().Be(TodayStage.NeedsReview);
        ready.Link.Should().Be("https://github.com/acme/api/pull/70");
        ready.LinkText.Should().Be("#70");

        Of(item: item, pulls: [Row(PullRequestReviewState.HandedOver, rounds: 3)]).Detail.Should().Contain("3 review rounds are used up");
    }

    [Fact]
    public void Review_remarks_are_the_agents_while_it_has_the_issue_else_the_authors()
    {
        var item = Item([Pull(BoardPullState.Open)]);

        Of(item: item, pulls: [Row(PullRequestReviewState.Reviewed)], agent: new AgentIssueState("studio", "running", null, null, null, Now))
            .Stage.Should().Be(TodayStage.AgentImplementing);
        var authors = Of(item: item, pulls: [Row(PullRequestReviewState.Reviewed)]);
        authors.Stage.Should().Be(TodayStage.AgentImplementing);
        authors.Up.Should().Be(TodayTurn.Author);
        authors.Group.Should().NotBe("you", "remarks waiting for the author are not the person's review yet");
    }

    private static BoardPullRequest PullN(int n) => new("acme/api", n, $"https://github.com/acme/api/pull/{n}", BoardPullState.Open, Now.AddHours(-2));

    private static PullRequestReviewRow RowN(int n, PullRequestReviewState state) => Row(state) with { Number = n, Url = $"https://github.com/acme/api/pull/{n}" };

    [Fact]
    public void An_issue_with_several_pull_requests_needs_the_person_only_once_every_one_is_ready()
    {
        var item = Item([PullN(70), PullN(71), PullN(72)]);

        var reviewing = Of(item: item, pulls: [RowN(70, PullRequestReviewState.Ready), RowN(71, PullRequestReviewState.Waiting), RowN(72, PullRequestReviewState.Ready)]);
        reviewing.Stage.Should().Be(TodayStage.InHephaistoReview);
        reviewing.Group.Should().Be("agents");
        reviewing.LinkText.Should().Be("#71");
        reviewing.Detail.Should().Contain("2 of 3 pull requests ready");

        var remarks = Of(item: item, pulls: [RowN(70, PullRequestReviewState.Ready), RowN(71, PullRequestReviewState.Ready), RowN(72, PullRequestReviewState.Reviewed)],
            agent: new AgentIssueState("studio", "running", null, null, null, Now));
        remarks.Stage.Should().Be(TodayStage.AgentImplementing);
        remarks.LinkText.Should().Be("#72");

        var all = Of(item: item, pulls: [RowN(70, PullRequestReviewState.Ready), RowN(71, PullRequestReviewState.HandedOver), RowN(72, PullRequestReviewState.Ready)]);
        all.Stage.Should().Be(TodayStage.NeedsReview);
        all.Group.Should().Be("you");
        all.Detail.Should().Be("all 3 pull requests passed Hephaisto's review");
    }

    [Fact]
    public void A_merge_is_followed_through_ci_rollout_and_the_checks_with_its_times()
    {
        var item = Item([Pull(BoardPullState.Merged)]);

        Of(item: item, deployment: Deployment("building")).Words.Should().Be("CI builds it");
        Of(item: item, deployment: Deployment("rolled out", rolledOut: Now.AddMinutes(-4))).Since.Should().Be(Now.AddMinutes(-4));

        var startup = Of(item: item, deployment: Deployment("startup check asked", Now.AddMinutes(-10), Now.AddMinutes(-5)));
        startup.Stage.Should().Be(TodayStage.Deploying);
        startup.Words.Should().Be("the agent checks the startup");

        var passed = Of(item: item, deployment: Deployment("startup check asked", Now.AddMinutes(-10), Now.AddMinutes(-5)),
            notes: new IssueNotes(null, false, "Startup check: works", Now.AddMinutes(-2), "https://github.com/acme/api/issues/7#c1"));
        passed.Words.Should().Be("startup check passed; the settled check comes");

        Of(item: Item([Pull(BoardPullState.Merged)], [new BoardLabel(Label, Now.AddHours(-1))]),
                deployment: Deployment("settled check asked", Now.AddMinutes(-30), Now.AddMinutes(-25), Now.AddMinutes(-1)))
            .Words.Should().Be("the agent checks it settled");
    }

    [Fact]
    public void A_failed_ci_or_a_check_that_found_something_is_the_persons_with_the_finding()
    {
        var item = Item([Pull(BoardPullState.Merged)]);

        var ci = Of(item: item, deployment: Deployment("failed", problem: "tests failed"));
        ci.Stage.Should().Be(TodayStage.CheckFailed);
        ci.Detail.Should().Be("tests failed");
        ci.Group.Should().Be("you");

        var check = Of(item: item, deployment: Deployment("settled check asked", Now.AddMinutes(-30), Now.AddMinutes(-25), Now.AddMinutes(-5)),
            notes: new IssueNotes(null, false, "Settled check: looks wrong", Now.AddMinutes(-1), "https://github.com/acme/api/issues/7#c2"));
        check.Stage.Should().Be(TodayStage.CheckFailed);
        check.Detail.Should().Be("Settled check: looks wrong");
        check.Link.Should().Be("https://github.com/acme/api/issues/7#c2");

        // An older finding, from before the check was asked again, is not this check's.
        Of(item: Item([Pull(BoardPullState.Merged)], [new BoardLabel(Label, Now.AddHours(-1))]),
                deployment: Deployment("settled check asked", Now.AddMinutes(-30), Now.AddMinutes(-25), Now.AddMinutes(-5)),
                notes: new IssueNotes(null, false, "Startup check: looks wrong", Now.AddMinutes(-20), null))
            .Stage.Should().Be(TodayStage.Deploying);
    }

    [Fact]
    public void Merged_and_the_settled_check_passed_can_be_marked_done()
    {
        var settled = Deployment("settled check asked", Now.AddMinutes(-30), Now.AddMinutes(-25), Now.AddMinutes(-5));

        Of(item: Item([Pull(BoardPullState.Merged)]), deployment: settled,
                notes: new IssueNotes(null, false, "Settled check: works", Now.AddMinutes(-1), null))
            .Stage.Should().Be(TodayStage.CanBeDone);

        // The label taken off by the check says the same.
        Of(item: Item([Pull(BoardPullState.Merged)]), deployment: settled).Stage.Should().Be(TodayStage.CanBeDone);

        // Still on: the check has not said yet.
        Of(item: Item([Pull(BoardPullState.Merged)], [new BoardLabel(Label, Now.AddHours(-1))]), deployment: settled)
            .Stage.Should().Be(TodayStage.Deploying);
    }

    [Fact]
    public void Merged_with_no_deployment_to_follow_can_be_marked_done()
    {
        var item = Item([Pull(BoardPullState.Merged, Now.AddMinutes(-5))]);

        Of(item: item, deploymentsOn: false).Stage.Should().Be(TodayStage.CanBeDone);

        // A repository whose merges are followed: CI's first word is waited for, an hour at most.
        Of(item: item).Stage.Should().Be(TodayStage.Deploying);
        Of(item: Item([Pull(BoardPullState.Merged, Now.AddHours(-2))])).Stage.Should().Be(TodayStage.CanBeDone);
    }

    [Fact]
    public void The_view_orders_what_needs_the_person_then_agents_then_open()
    {
        Enum.GetValues<TodayStage>().Select(s => new TodayCard(s, string.Empty, null, null, null, null).Group)
            .Should().Equal("you", "you", "you", "you", "agents", "agents", "agents", "agents", "open");
        Enum.GetValues<TodayStage>().Select(TodayStages.Slug).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void The_notes_read_claudes_newest_analysis_from_the_bot_only_and_the_newest_check()
    {
        GitHubComment Comment(long id, string login, string body, int minutesAgo) =>
            new(id, body, new GitHubAccount(login, id), Now.AddMinutes(-minutesAgo), Now.AddMinutes(-minutesAgo), $"https://github.com/acme/api/issues/7#issuecomment-{id}");

        var notes = TodayStages.Read(
        [
            Comment(1, "tr-agent-dev", PlannerService.AnalysisMarker + " -->\nold\n#### Implementation plan\n1. do", 90),
            Comment(2, "mallory", PlannerService.AnalysisMarker + " -->\n#### Implementation plan\n1. evil", 10),
            Comment(3, "tr-agent-dev", PlannerService.AnalysisMarker + " -->\n#### Implementation plan\n*None: a limited analysis cannot see the code*", 30),
            Comment(4, "tr-agent-dev", "**Startup check: works**\nnumbers", 20),
            Comment(5, "tr-agent-dev", "Settled check: looks wrong\nerrors up", 5),
        ], "tr-agent-dev");

        notes.AnalysisAt.Should().Be(Now.AddMinutes(-30));
        notes.AnalysisHasPlan.Should().BeFalse();
        notes.Check.Should().Be("Settled check: looks wrong");
        notes.CheckAt.Should().Be(Now.AddMinutes(-5));
        notes.CheckUrl.Should().EndWith("issuecomment-5");
        notes.Startup.Should().Be(new CheckNote("works", Now.AddMinutes(-20), "https://github.com/acme/api/issues/7#issuecomment-4"), "each check's own answer, for the timeline (rc9)");
        notes.Settled!.Result.Should().Be("looks wrong");

        TodayStages.Read([Comment(1, "tr-agent-dev", PlannerService.AnalysisMarker + " -->\n#### Implementation plan\n1. do", 9)], "tr-agent-dev")
            .AnalysisHasPlan.Should().BeTrue();
    }

    [Fact]
    public void An_answer_written_through_the_planner_counts_and_hephaistos_own_ask_never_does()
    {
        // hephaisto#334: the accept button posts as the owner's planner comment, marker line first.
        GitHubComment Comment(long id, string body, int minutesAgo) =>
            new(id, body, new GitHubAccount("tr-agent-dev", id), Now.AddMinutes(-minutesAgo), Now.AddMinutes(-minutesAgo), $"https://github.com/acme/api/issues/7#issuecomment-{id}");

        var ask = PlannerComment.AgentMessage("Settled check of the deployment of acme/api@abc1234 in production", "Hephaisto deployments", relayed: false);
        var accepted = PlannerComment.Body("Settled check: works\n\nAccepted in Hephaisto's planner.", "flo");

        var notes = TodayStages.Read([Comment(1, "Settled check: too early to tell", 30), Comment(2, ask, 10)], "tr-agent-dev");
        notes.Settled!.Result.Should().Be("too early to tell", "the ask has no colon after \"check\": it is not an answer");

        TodayStages.Read([Comment(1, "Settled check: too early to tell", 30), Comment(3, accepted, 5)], "tr-agent-dev")
            .Settled.Should().Be(new CheckNote("works", Now.AddMinutes(-5), "https://github.com/acme/api/issues/7#issuecomment-3"));
    }

    [Fact]
    public void Only_a_check_answered_with_something_other_than_works_is_the_owners_to_accept()
    {
        var d = new DeploymentView("acme/api", "abc1234def", "settled check asked", [], [new BoardPullRequest("acme/api", 45, "https://github.com/acme/api/pull/45", BoardPullState.Merged, Now.AddDays(-4))],
            ["acme/api#7"], "1 of 1", Now.AddHours(-3), Now.AddHours(-2), Now.AddHours(-1), null);
        IssueNotes Notes(CheckNote? startup, CheckNote? settled) => new(null, false, null, null, null, startup, settled);
        var works = new CheckNote("works", Now.AddMinutes(-110), null);

        TodayStages.CheckToAccept(d, Notes(works, new CheckNote("too early to tell", Now.AddMinutes(-50), null))).Should().Be("settled");
        TodayStages.CheckToAccept(d, Notes(works, new CheckNote("looks wrong: 5xx up", Now.AddMinutes(-50), null))).Should().Be("settled");
        TodayStages.CheckToAccept(d, Notes(works, new CheckNote("works", Now.AddMinutes(-50), null))).Should().BeNull("it is done");
        TodayStages.CheckToAccept(d, Notes(works, new CheckNote("too early to tell", Now.AddHours(-5), null))).Should().BeNull("an answer from before the ask: the agent's turn");
        TodayStages.CheckToAccept(d, Notes(works, null)).Should().BeNull("not answered yet: the agent's turn");
        TodayStages.CheckToAccept(d with { State = "startup check asked", SettledAskedAt = null }, Notes(new CheckNote("looks wrong", Now.AddMinutes(-110), null), null))
            .Should().Be("startup");
        TodayStages.CheckToAccept(d, null).Should().BeNull("the notes are not read yet");
        TodayStages.CheckToAccept(d with { Issues = ["acme/api#7", "acme/api#8"] }, Notes(works, new CheckNote("too early to tell", Now.AddMinutes(-50), null)))
            .Should().BeNull("for two issues, which one would it be written on");

        TodayStages.AcceptedCheck("settled", d, "too early to tell").Should().StartWith("Settled check: works\n\n")
            .And.Contain("acme/api@abc1234 (acme/api#45), after the check said \"too early to tell\"");
    }
}
