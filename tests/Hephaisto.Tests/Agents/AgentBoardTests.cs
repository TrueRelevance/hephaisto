using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Hephaisto.Agent.Agents;
using Hephaisto.Agent.Components;
using Hephaisto.Agent.CodeFix;
using Hephaisto.Agent.GitHub;
using Hephaisto.Agent.Planner;
using Hephaisto.Agent.Reviews;
using Hephaisto.Tests.Investigations;
using Hephaisto.Tests.Planner;

namespace Hephaisto.Tests.Agents;

/// <summary>
/// Coding agents (v0.16.0): the planner hands an issue over with a label, the board says which
/// issues are for an agent, and a runner is known by a GitHub token GitHub vouches for.
/// </summary>
public class AgentBoardTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void The_runner_is_told_which_heads_have_every_review_so_it_hands_them_on_together()
    {
        // rc26: the agent was handed the reviewer's review and pushed before the second opinion came,
        // and every push was a new head for both reviewers (planning#235).
        PullRequestReviewRow Row(int number, PullRequestReviewState state, int rounds = 1, DateTimeOffset? closedAt = null) =>
            new("acme/api", number, "t", "u", "a", false, new string('b', 40), DateTimeOffset.UnixEpoch, state, rounds,
                new PostedReview(number, new string('a', 40), "request_changes", rounds, "s", null, "u"), null, closedAt);

        var heads = AgentBoard.ReviewedHeadsOf(
        [
            Row(1, PullRequestReviewState.Reviewed),
            Row(2, PullRequestReviewState.Waiting),        // its second opinion is still to come
            Row(3, PullRequestReviewState.Reviewing),
            Row(4, PullRequestReviewState.Ready),
            Row(5, PullRequestReviewState.HandedOver, rounds: 5),
            Row(6, PullRequestReviewState.WaitingForBase),
            Row(7, PullRequestReviewState.Merged, closedAt: DateTimeOffset.UnixEpoch),
            Row(8, PullRequestReviewState.Reviewed) with { Last = null },
            Row(9, PullRequestReviewState.HandedOver) with { Light = true },   // a light review's one round (#362)
        ], maxRounds: 5);

        heads.Should().Equal(
            new AgentReviewedHead("acme/api", 1, new string('a', 40), false),
            new AgentReviewedHead("acme/api", 4, new string('a', 40), false),
            new AgentReviewedHead("acme/api", 5, new string('a', 40), true),
            new AgentReviewedHead("acme/api", 9, new string('a', 40), true));
    }

    [Fact]
    public async Task Handing_an_issue_to_an_agent_is_its_label_and_taking_it_back_takes_the_label_off()
    {
        var (planner, github, _, audit, _, options) = PlannerServiceTests.Parts(true, [], triage: false);
        options.Agents.Enabled = true;
        options.Agents.Logins.Add("Flou21");
        await planner.ReadAsync(false, Ct);
        github.Calls.Clear();

        var handed = await planner.SetAgentAsync("PVTI_431", true, "flo", Ct);

        github.Calls.Should().StartWith("label acme/api#431 agent");
        handed.Snapshot.Entry("PVTI_431")!.Item.Labels.Should().Contain(l => l.Name == "agent");
        audit.Rows.Last().Type.Should().Be(PlannerService.AuditAgent);

        github.Calls.Clear();
        var back = await planner.SetAgentAsync("PVTI_431", false, "flo", Ct);

        back.Outcome.Should().Be(PlannerActionOutcome.Done, back.Message);
        github.Calls.Should().Equal("unlabel acme/api#431 agent");
        (await planner.SetAgentAsync("PVTI_431", false, "flo", Ct)).Message.Should().Be("it was not with an agent");
    }

    [Fact]
    public async Task A_message_for_the_agent_is_posted_before_the_label_and_on_an_issue_with_an_agent_it_is_all_that_happens()
    {
        var (planner, github, _, audit, _, options) = PlannerServiceTests.Parts(true, [], triage: false);
        options.Agents.Enabled = true;
        options.Agents.Logins.Add("Flou21");
        await planner.ReadAsync(false, Ct);
        github.Calls.Clear();

        var handed = await planner.SetAgentAsync("PVTI_431", true, "flo", Ct, message: "  add a section with the last two days  ");

        handed.Outcome.Should().Be(PlannerActionOutcome.Done, handed.Message);
        handed.Message.Should().StartWith("handed to an agent with a message");
        github.Calls.Should().StartWith(["comment acme/api#431", "label acme/api#431 agent"], "the runner must find the message when it sees the label");
        github.Comments.Single().Comment.Body.Should().Be(
            "<!-- hephaisto:agent-message from=flo relayed=false -->\nadd a section with the last two days\n\n<sub>For the coding agent on this issue: written by flo in Hephaisto's planner.</sub>");
        PlannerComment.TryRead(github.Comments.Single().Comment.Body, out _, out _).Should().BeFalse("a replan never takes a message for the agent as a person's answer");

        github.Calls.Clear();
        var again = await planner.SetAgentAsync("PVTI_431", true, "flo", Ct, message: "and fix the review");

        again.Message.Should().StartWith("a message for the agent posted");
        github.Calls.Should().Equal("comment acme/api#431");
        audit.Rows.Last().Type.Should().Be(PlannerService.AuditAgent);

        github.Calls.Clear();
        (await planner.SetAgentAsync("PVTI_431", true, "flo", Ct, message: new string('x', PlannerService.MaxComment + 1))).Outcome.Should().Be(PlannerActionOutcome.NotFound);
        github.Calls.Should().BeEmpty();
    }

    [Fact]
    public void A_message_relayed_through_mcp_says_so_in_its_marker_and_signature() =>
        PlannerComment.AgentMessage("fix it", "flo", relayed: true).Should().Be(
            "<!-- hephaisto:agent-message from=flo relayed=true -->\nfix it\n\n<sub>For the coding agent on this issue: relayed by an agent through Hephaisto, for flo.</sub>");

    [Fact]
    public async Task With_agents_off_nothing_is_handed_over_and_github_is_not_asked()
    {
        var (planner, github, _, _) = PlannerServiceTests.Build();
        await planner.ReadAsync(false, Ct);
        github.Calls.Clear();

        var refused = await planner.SetAgentAsync("PVTI_431", true, "flo", Ct);

        refused.Outcome.Should().Be(PlannerActionOutcome.NotFound);
        github.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task The_work_is_every_open_issue_with_the_label()
    {
        var (planner, _, _, _, _, options) = PlannerServiceTests.Parts(true, [], triage: false);
        options.Agents.Enabled = true;
        options.Agents.Logins.Add("Flou21");
        await planner.ReadAsync(false, Ct);
        await planner.SetAgentAsync("PVTI_240", true, "flo", Ct);

        var work = Board(options, planner).Work();

        work.Enabled.Should().BeTrue();
        work.Issues.Should().ContainSingle().Which.Should().Match<AgentWorkItem>(i => i.Repository == "acme/web" && i.Number == 240 && !i.Auto);
        work.Reviewer.Should().Be("hephaisto-bot");
    }

    [Fact]
    public async Task A_hand_over_from_any_panel_is_in_the_kept_board_at_once_and_says_so_to_every_open_page()
    {
        // planning#194 (2026-12-02): handed over with a message from the details panel at 11:34,
        // which changed the kept board but not the page's own copy of it - the card said "hand to
        // an agent" until a reload. The page now listens for Changed and takes Kept.
        var (planner, _, _, _, _, options) = PlannerServiceTests.Parts(true, [], triage: false);
        options.Agents.Enabled = true;
        options.Agents.Logins.Add("Flou21");
        await planner.ReadAsync(false, Ct);
        var told = 0;
        planner.Changed += () => told++;

        await planner.SetAgentAsync("PVTI_431", true, "flo", Ct, message: "start with the export");

        told.Should().Be(1);
        planner.Kept!.Entry("PVTI_431")!.Item.Labels.Select(l => l.Name).Should().Contain("agent");

        await planner.SetAgentAsync("PVTI_431", false, "flo", Ct);

        told.Should().Be(2);
        planner.Kept!.Entry("PVTI_431")!.Item.Labels.Select(l => l.Name).Should().NotContain("agent");
    }

    [Fact]
    public async Task A_closed_issue_is_finished_work_whose_sessions_the_runner_archives()
    {
        var (planner, _, _, _, _, options) = PlannerServiceTests.Parts(true, [], triage: false);
        options.Agents.Enabled = true;
        options.Agents.Logins.Add("Flou21");
        await planner.ReadAsync(false, Ct);
        await planner.SetAgentAsync("PVTI_431", true, "flo", Ct);
        await planner.SetAgentAsync("PVTI_240", true, "flo", Ct);

        (await planner.CloseAsync("PVTI_431", false, "flo", Ct)).Done.Should().BeTrue();
        var work = Board(options, planner).Work();

        work.Issues.Select(i => i.Number).Should().Equal(240);
        work.Finished.Should().Equal("acme/api#431");
    }

    [Fact]
    public void An_issues_state_is_its_session_else_the_runners_reason_else_whether_a_runner_is_there()
    {
        var options = new GitHubOptions { Enabled = true, Agents = new GitHubAgentOptions { Enabled = true, Logins = ["Flou21"] } };
        var clock = new TestClock();
        var board = new AgentBoard(new Monitor<GitHubOptions>(options), Planner(options), Reviews(options), clock);

        PlannerAgentState.Word(board.StateOf("acme/api", 1)).Should().Be("away");

        board.Report(new AgentRunnerReport("studio",
            [new AgentSessionReport("s1", "acme/api#1", "waiting", "acme/api", 1, "/dev/api", new AgentPullRequestReport(9, "https://x/9", "open", 1, "approve"), 0, null, null)],
            null,
            [new AgentQueuedReport("acme/api", 2, "an agent already works in acme/api; one at a time")]), "Flou21");

        board.StateOf("ACME/api", 1).Should().Match<AgentIssueState>(s => s.Session == "waiting" && s.PullRequest!.Number == 9 && s.Runner == "studio");
        board.StateOf("acme/api", 2).Queued.Should().Be("an agent already works in acme/api; one at a time");
        PlannerAgentState.Word(board.StateOf("acme/api", 3)).Should().Be("waiting", "a runner is there, and has not got to it");

        clock.Advance(TimeSpan.FromMinutes(5));
        PlannerAgentState.Word(board.StateOf("acme/api", 1)).Should().Be("away", "a stale report says nothing about now");
    }

    [Fact]
    public void Reports_are_kept_per_runner_and_go_stale()
    {
        var options = new GitHubOptions { Enabled = true, Agents = new GitHubAgentOptions { Enabled = true, Logins = ["Flou21"] } };
        var clock = new TestClock();
        var board = new AgentBoard(new Monitor<GitHubOptions>(options), Planner(options), Reviews(options), clock);

        board.Report(new AgentRunnerReport("studio", [new AgentSessionReport("s1", "acme/api#1", "running", "acme/api", 1, "/dev/api", null, 0, null, null)], null), "Flou21");

        board.Runners.Should().ContainSingle().Which.Should().Match<AgentRunnerView>(r => r.Runner == "studio" && r.Login == "Flou21" && !r.Stale && r.Sessions.Count == 1);

        clock.Advance(TimeSpan.FromMinutes(5));
        board.Runners.Single().Stale.Should().BeTrue();
    }

    [Fact]
    public async Task A_runner_is_the_login_github_names_for_its_token_and_only_an_allowed_one()
    {
        var options = new GitHubOptions { Enabled = true, ApiBaseUrl = "https://github.example/api/v3", Agents = new GitHubAgentOptions { Enabled = true, Logins = ["Flou21"] } };
        var handler = new UserHandler();
        var identity = new RunnerIdentity(new Factory(handler), new Monitor<GitHubOptions>(options), new TestClock(), NullLogger<RunnerIdentity>.Instance);

        (await identity.LoginAsync("Bearer gho_allowed_0123456789abcdef", Ct)).Should().Be("Flou21");
        (await identity.LoginAsync("Bearer gho_allowed_0123456789abcdef", Ct)).Should().Be("Flou21");
        handler.Calls.Should().Be(1, "a known token is not asked about again within the cache's time");

        (await identity.LoginAsync("Bearer gho_someone_0123456789abcdef", Ct)).Should().BeNull("mallory is not in the list");
        (await identity.LoginAsync("Bearer gho_refused_0123456789abcdef", Ct)).Should().BeNull("GitHub refused the token");
        (await identity.LoginAsync("Basic abc", Ct)).Should().BeNull();
        (await identity.LoginAsync("Bearer short", Ct)).Should().BeNull();
        handler.Calls.Should().Be(3);
    }

    [Fact]
    public async Task An_ask_of_claudes_is_work_for_the_runner_and_a_session_with_its_title_takes_it()
    {
        var (planner, _, clock, _, scopes, options) = PlannerServiceTests.Parts(true, [], triage: true, presence: new FixedPresence("macstudio"));
        await planner.ReadAsync(false, Ct);
        var triage = new TriageRunner(scopes, new PlannerServiceTests.StaticOptions<GitHubOptions>(options), planner, clock, NullLogger<TriageRunner>.Instance);
        var board = new AgentBoard(new Monitor<GitHubOptions>(options), planner, Reviews(options), clock, null, triage);

        var start = await triage.StartAsync("acme/api", 431, "flo", Ct, request: "Why the lag?");

        var ask = board.Work().Issues.Should().ContainSingle(i => i.Analyse != null).Subject;
        ask.ItemId.Should().Be("PVTI_431");
        ask.Analyse!.Title.Should().StartWith($"acme/api#431 analysis {start.Run!.AttemptId:N} ", "the identifier, then the issue's title for a person (rc3)")
            .And.Be(SessionTitles.Analysis("acme/api", 431, start.Run!.AttemptId, ask.Title));
        board.Work().HumanTitles.Should().BeTrue("Hephaisto finds sessions by their identifier, so the runner may add a title");
        ask.Analyse.Request.Should().Be("Why the lag?");
        ask.Analyse.RequestedBy.Should().Be("flo");
        board.FreshRunner().Should().BeNull("no runner reported yet");

        board.Report(new AgentRunnerReport("macstudio", [new AgentSessionReport("s1", ask.Analyse.Title, "running", "acme/api", 431, "/dev/api", null, 0, null, null)], null), "flo");

        triage.Run("acme/api", 431)!.PickedUpAt.Should().NotBeNull();
        triage.Run("acme/api", 431)!.Runner.Should().Be("macstudio");
        board.FreshRunner().Should().Be("macstudio");
        AgentBoard.AnalysisAttempt("acme/api#431").Should().BeNull("an issue's own session is no ask");
        AgentBoard.AnalysisAttempt($"acme/api#431 analysis {start.Run!.AttemptId:N}").Should().Be(start.Run!.AttemptId, "a bare title of before rc3 is still found");
        AgentBoard.AnalysisAttempt("acme/api#431 analysis of the lag").Should().BeNull("no attempt id, no analysis");
    }

    [Fact]
    public void An_issues_session_is_found_by_its_identifier_with_or_without_a_human_title()
    {
        var options = new GitHubOptions { Enabled = true, Agents = new GitHubAgentOptions { Enabled = true, Logins = ["Flou21"] } };
        var clock = new TestClock();
        var board = new AgentBoard(new Monitor<GitHubOptions>(options), Planner(options), Reviews(options), clock);
        var attempt = Guid.CreateVersion7();

        board.Report(new AgentRunnerReport("studio",
        [
            new AgentSessionReport("s1", "acme/api#1 OOM in scratch rebuild", "waiting", "acme/api", 1, "/dev/api", null, 0, null, null),
            new AgentSessionReport("s2", "acme/api#2", "running", "acme/api", 2, "/dev/api", null, 0, null, null),
            new AgentSessionReport("s3", $"acme/api#3 analysis {attempt:N} Why the lag", "running", "acme/api", 3, "/dev/api", null, 0, null, null),
            new AgentSessionReport("s4", "acme/api#10 a different issue", "running", "acme/api", 10, "/dev/api", null, 0, null, null),
        ], null), "Flou21");

        board.StateOf("acme/api", 1).Session.Should().Be("waiting", "a human title follows the identifier");
        board.StateOf("acme/api", 2).Session.Should().Be("running", "a bare title of before rc3");
        board.StateOf("acme/api", 3).Session.Should().BeNull("an analysis is no agent's session");
        board.StateOf("acme/api", 1).Session.Should().NotBe("running", "acme/api#10 is not acme/api#1");
    }

    [Fact]
    public void Open_in_claude_code_asks_the_runner_once_and_shows_the_session_it_reports()
    {
        var options = new GitHubOptions { Enabled = true, Agents = new GitHubAgentOptions { Enabled = true, Logins = ["Flou21"] } };
        var clock = new TestClock();
        var board = new AgentBoard(new Monitor<GitHubOptions>(options), Planner(options), Reviews(options), clock);
        const string id = "acme/api#58";
        var title = SessionTitles.Issue("acme/api", 58, "OOM in the scratch rebuild of the 12 segments");

        board.Open(id, title, "acme/api", "flo").Outcome.Should().Be(OwnerSessionOutcome.NoRunner, "nobody would take it");
        board.Work().Open.Should().BeEmpty();

        board.Report(new AgentRunnerReport("studio", [], null), "Flou21");
        var (outcome, _) = board.Open(id, title, "acme/api", "flo", SessionTitles.IssueDraft("acme/api", 58));

        outcome.Should().Be(OwnerSessionOutcome.Asked);
        board.Work().Open.Should().ContainSingle().Which.Should().Match<AgentOpenAsk>(a => a.Title == "acme/api#58 OOM in the scratch rebuild of" && a.Repository == "acme/api" && a.RequestedBy == "flo"
            && a.Draft == "acme/api#58 (https://github.com/acme/api/issues/58): ");
        board.PendingOpen(id).Should().NotBeNull();

        var created = clock.UtcNow;
        board.Report(new AgentRunnerReport("studio", [], null, Owned: [new AgentOwnedSession("o1", title, "idle", "/dev/api", false, created, created)]), "Flou21");

        board.PendingOpen(id).Should().BeNull("the runner answered it");
        board.Work().Open.Should().BeEmpty();
        board.SessionFor(id).Should().Match<OwnerSessionView>(v => v.Live && !v.Agent && v.CreatedAt == created && v.Runner == "studio"
            && v.AttachCommand == "agent-deck session attach \"acme/api#58 OOM in the scratch rebuild of\"");
        board.Open(id, title, "acme/api", "flo").Outcome.Should().Be(OwnerSessionOutcome.Exists, "never a second session for the same issue");
        board.StateOf("acme/api", 58).Session.Should().BeNull("the owner's session is no agent's: it counts toward nothing");

        board.Report(new AgentRunnerReport("studio", [], null, Owned: [new AgentOwnedSession("o1", title, "stopped", "/dev/api", false, created, created)]), "Flou21");
        board.SessionFor(id)!.Live.Should().BeFalse();
        board.Open(id, title, "acme/api", "flo").Outcome.Should().Be(OwnerSessionOutcome.Asked, "a stopped one is brought back by the runner");

        clock.Advance(AgentBoard.OpenAskFor + TimeSpan.FromSeconds(1));
        board.Report(new AgentRunnerReport("studio", [], null), "Flou21");
        board.Work().Open.Should().BeEmpty("an ask nobody took expires");
        board.PendingOpen(id).Should().BeNull();
    }

    [Fact]
    public void Open_in_claude_code_shows_the_issues_agent_session_instead_of_making_a_second()
    {
        var options = new GitHubOptions { Enabled = true, Agents = new GitHubAgentOptions { Enabled = true, Logins = ["Flou21"] } };
        var board = new AgentBoard(new Monitor<GitHubOptions>(options), Planner(options), Reviews(options), new TestClock());

        board.Report(new AgentRunnerReport("studio", [new AgentSessionReport("s1", "acme/api#7 fix the lag", "waiting", "acme/api", 7, "/dev/api", null, 0, null, null)], null), "Flou21");

        board.SessionFor("acme/api#7").Should().Match<OwnerSessionView>(v => v.Agent && v.Live && v.Title == "acme/api#7 fix the lag");
        board.Open("acme/api#7", "acme/api#7 fix the lag", "acme/api", "flo").Outcome.Should().Be(OwnerSessionOutcome.Exists);

        var off = new AgentBoard(new Monitor<GitHubOptions>(new GitHubOptions()), Planner(options), Reviews(options), new TestClock());
        off.Open("acme/api#7", "acme/api#7", "acme/api", "flo").Outcome.Should().Be(OwnerSessionOutcome.Off);
    }

    [Fact]
    public void An_investigation_is_work_for_the_runner_without_a_board_and_a_session_with_its_title_takes_it()
    {
        var options = new GitHubOptions { Enabled = true, Agents = new GitHubAgentOptions { Enabled = true, Logins = ["Flou21"] } };
        var clock = new TestClock();
        var investigations = new Hephaisto.Agent.Investigations.Jobs.RunnerInvestigations(clock);
        var board = new AgentBoard(new Monitor<GitHubOptions>(options), Planner(options), Reviews(options), clock, investigations: investigations);
        var attempt = Guid.CreateVersion7();
        var title = Hephaisto.Agent.Investigations.Jobs.RunnerInvestigations.SessionTitle("shop", "api", attempt);

        investigations.Open(new Hephaisto.Agent.Investigations.Jobs.RunnerInvestigationRun
        {
            Ask = new Hephaisto.Agent.Investigations.Jobs.AgentInvestigationAsk(attempt, title, Guid.NewGuid(), "api is crash-looping", "CrashLoopBackOff", "Critical",
                "shop", "shop/Deployment/api", null, "acme/api", clock.UtcNow, null),
            SystemPrompt = "You are Hephaisto.",
            OpeningMessage = "Investigate.",
            Tools = new Dictionary<string, Microsoft.Extensions.AI.AIFunction>(),
        });

        var work = board.Work();

        work.Problem.Should().Be("the board has not been read yet", "an incident does not wait for the board");
        work.Issues.Should().BeEmpty("an investigation is no issue: a runner that does not know the list leaves it, and the Job takes it");
        work.Investigations.Should().ContainSingle().Which.Should().Match<Hephaisto.Agent.Investigations.Jobs.AgentInvestigationAsk>(a =>
            a.Title == $"shop/api investigation {attempt:N}" && a.Repository == "acme/api" && a.PickedUpAt == null);

        board.Report(new AgentRunnerReport("macstudio", [new AgentSessionReport("s1", title, "running", null, null, "/dev/api", null, 0, null, null)], null), "Flou21");

        investigations.Find(attempt)!.PickedUpAt.Should().Be(clock.UtcNow);
        investigations.Find(attempt)!.Runner.Should().Be("macstudio");
        board.Work().Investigations![0].PickedUpAt.Should().NotBeNull();
        AgentBoard.AnalysisAttempt(title).Should().BeNull("an investigation is no analysis");
        WorkStates.OfSession(new AgentSessionReport("s1", title, "running", null, null, null, null, 0, null, null), null, null, 3).State.Should().Be("investigating");
    }

    private sealed class FixedPresence(string? runner) : IRunnerPresence
    {
        public string? FreshRunner() => runner;
    }

    private static AgentBoard Board(GitHubOptions options, PlannerService planner) =>
        new(new Monitor<GitHubOptions>(options), planner, Reviews(options), new TestClock());

    private static PlannerService Planner(GitHubOptions options) =>
        new(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), new Monitor<GitHubOptions>(options), new TestClock(), NullLogger<PlannerService>.Instance);

    private static PullRequestReviewRunner Reviews(GitHubOptions options) =>
        new(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), new Monitor<GitHubOptions>(options),
            new Monitor<CodeFixOptions>(new CodeFixOptions()), new TestClock(), NullLogger<PullRequestReviewRunner>.Instance);

    private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class UserHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            request.RequestUri!.ToString().Should().Be("https://github.example/api/v3/user");
            var token = request.Headers.Authorization!.Parameter!;

            return Task.FromResult(token.Contains("refused", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(token.Contains("allowed", StringComparison.Ordinal) ? """{"login":"Flou21","id":1}""" : """{"login":"mallory","id":2}"""),
                });
        }
    }
}
