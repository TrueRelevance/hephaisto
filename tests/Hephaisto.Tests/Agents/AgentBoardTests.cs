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
        var triage = new TriageRunner(scopes, new PlannerServiceTests.StaticOptions<GitHubOptions>(options), new PlannerServiceTests.StaticOptions<CodeFixOptions>(new CodeFixOptions()),
            new PlannerServiceTests.TriageLauncher(), planner, clock, NullLogger<TriageRunner>.Instance);
        var board = new AgentBoard(new Monitor<GitHubOptions>(options), planner, Reviews(options), clock, null, triage);

        var start = await triage.StartAsync("acme/api", 431, "flo", Ct, request: "Why the lag?");

        var ask = board.Work().Issues.Should().ContainSingle(i => i.Analyse != null).Subject;
        ask.ItemId.Should().Be("PVTI_431");
        ask.Analyse!.Title.Should().Be($"acme/api#431 analysis {start.Run!.AttemptId:N}");
        ask.Analyse.Request.Should().Be("Why the lag?");
        ask.Analyse.RequestedBy.Should().Be("flo");
        board.FreshRunner().Should().BeNull("no runner reported yet");

        board.Report(new AgentRunnerReport("macstudio", [new AgentSessionReport("s1", ask.Analyse.Title, "running", "acme/api", 431, "/dev/api", null, 0, null, null)], null), "flo");

        triage.Run("acme/api", 431)!.PickedUpAt.Should().NotBeNull();
        triage.Run("acme/api", 431)!.Runner.Should().Be("macstudio");
        board.FreshRunner().Should().Be("macstudio");
        AgentBoard.AnalysisAttempt("acme/api#431").Should().BeNull("an issue's own session is no ask");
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
            new Monitor<CodeFixOptions>(new CodeFixOptions()), new RefusingCodeFixJobLauncher(), new TestClock(), NullLogger<PullRequestReviewRunner>.Instance);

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
