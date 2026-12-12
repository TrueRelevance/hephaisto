using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Hephaisto.Agent.Agents;
using Hephaisto.Agent.CodeFix;
using Hephaisto.Agent.GitHub;
using Hephaisto.Agent.Investigations;
using Hephaisto.Agent.Investigations.Jobs;
using Hephaisto.Agent.Llm;
using Hephaisto.Core.CodeFix;
using Hephaisto.Core.Domain;
using Hephaisto.Core.Investigations;

namespace Hephaisto.Tests.Investigations;

/// <summary>
/// An investigation whose executor is the developer machine goes to the runner there (v0.17.0;
/// rc25: nowhere else). The session calls the run's own tools through the runner and answers with
/// conclude and propose_plan; no session in time or no answer by the deadline ends the run
/// without a conclusion. There is no Job to fall back to.
/// </summary>
public sealed class RunnerInvestigationLoopTests
{
    private const string LogLine = "FATAL: could not connect to mongo: connection refused";

    private static readonly LlmPricing FreePricing = new(new Dictionary<string, ModelPrice>());

    private static readonly Regex StepHeader = new(@"^\[step ([0-9a-fA-F-]{36})\]", RegexOptions.CultureInvariant);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestClock clock = new();

    private readonly InvestigationJobOptions options = new()
    {
        Enabled = true,
        Executor = "job",
        PollInterval = TimeSpan.FromMilliseconds(2),
    };

    private readonly CodeFixOptions codeFix = new()
    {
        Repositories = [new RepositoryBinding { Workload = "hephaisto-chaos/Deployment/api", Url = "https://github.com/acme/api.git" }],
    };

    private static Incident NewIncident() => new()
    {
        Title = "hephaisto-chaos/api is crash-looping",
        Kind = SignalKind.CrashLoopBackOff,
        Severity = Severity.Critical,
        OpenedAt = DateTimeOffset.UnixEpoch,
        LastSignalAt = DateTimeOffset.UnixEpoch,
        Target = new TargetRef
        {
            Namespace = "hephaisto-chaos",
            Kind = "Pod",
            Name = "api-7d9f8-xk2p1",
            OwnerKind = "Deployment",
            OwnerName = "api",
        },
    };

    /// <summary>The executor switch, as a test sets it.</summary>
    private sealed class Switch(InvestigationExecutor effective = InvestigationExecutor.Job) : IInvestigationExecutorSwitch
    {
        public InvestigationExecutor Effective { get; set; } = effective;

        public Task<InvestigationExecutorResolution> ResolveAsync(CancellationToken ct) =>
            Task.FromResult(new InvestigationExecutorResolution
            {
                Effective = Effective,
                Declared = Effective,
                DecidedBy = "test",
                Arms = [],
                Enabled = true,
                EmergencyStop = false,
                RunawayLatched = false,
            });
    }

    private readonly GitHubOptions github = new() { Agents = new GitHubAgentOptions { Enabled = true } };

    private sealed class Presence(string? runner) : IRunnerPresence
    {
        public string? FreshRunner() => runner;
    }

    private sealed class Images : IWorkloadImageReader
    {
        public Task<(string? Image, string? Revision)> ReadAsync(TargetRef target, CancellationToken ct) => Task.FromResult<(string?, string?)>((null, null));

        public Task<TargetRef> ResolveWorkloadAsync(TargetRef target, CancellationToken ct) => Task.FromResult(target);
    }

    private static async Task<string> LogsAsync(IReadOnlyList<AIFunction> tools)
    {
        var shown = (string)(await tools.Single(t => t.Name == "get_pod_logs").InvokeAsync(new AIFunctionArguments { ["pod"] = "api" }))!;
        return StepHeader.Match(shown).Groups[1].Value;
    }

    private static Task<object?> ConcludeAsync(IReadOnlyList<AIFunction> tools, string stepId) =>
        tools.Single(t => t.Name == "conclude").InvokeAsync(new AIFunctionArguments
        {
            ["summary"] = "The container cannot reach mongo and exits.",
            ["confidence"] = 0.8,
            ["findings"] = JsonSerializer.SerializeToElement(new[]
            {
                new FindingDraft
                {
                    Category = "dependency", Hypothesis = "api cannot reach mongo.", Confidence = 0.8, Primary = true,
                    Evidence = [new EvidenceDraft { StepId = stepId, Excerpt = LogLine }],
                },
            }),
        }).AsTask();

    private RunnerInvestigationLoop Loop(Switch executor, RunnerInvestigations runs, string? runner) => new(
        executor,
        runs,
        new ServiceCollection().AddSingleton<IRunnerPresence>(new Presence(runner)).BuildServiceProvider(),
        new Images(),
        new Hephaisto.Agent.Pipeline.InvestigationTracker(clock),
        new TestOptionsMonitor<InvestigationJobOptions>(options),
        new TestOptionsMonitor<CodeFixOptions>(codeFix),
        new TestOptionsMonitor<GitHubOptions>(github),
        clock,
        NullLogger<RunnerInvestigationLoop>.Instance);

    private (InvestigationRunner Runner, RunnerInvestigations Runs, Switch Executor) Build(string? runner = "macstudio", InvestigationExecutor effective = InvestigationExecutor.Job)
    {
        var executor = new Switch(effective);
        var runs = new RunnerInvestigations(clock);
        var loop = Loop(executor, runs, runner);

        var investigator = new InvestigationRunner(
            new FakeChatClientFactory(FreePricing, new FakeChatClient((_, _) => FakeChatClient.Text("in-process must not run"))),
            new PromptComposer(Options.Create(new EnvironmentCardOptions())),
            [AIFunctionFactory.Create((string pod) => LogLine, "get_pod_logs", "Reads a pod's logs.")],
            new GrafanaMcpToolProvider(new TestOptionsMonitor<GrafanaOptions>(new GrafanaOptions()), clock, NullLoggerFactory.Instance),
            new NullGlobalLlmBudget(),
            new Hephaisto.Agent.Pipeline.InvestigationTracker(clock),
            clock,
            new TestOptionsMonitor<LlmOptions>(new LlmOptions()),
            new TestOptionsMonitor<InvestigationOptions>(new InvestigationOptions()),
            NullLogger<InvestigationRunner>.Instance,
            loop);

        return (investigator, runs, executor);
    }

    private static async Task<AgentInvestigationAsk> AskedAsync(RunnerInvestigations runs)
    {
        for (var i = 0; i < 2000; i++)
        {
            if (runs.ForRunner is [var ask, ..])
            {
                return ask;
            }

            await Task.Delay(5, Ct);
        }

        throw new TimeoutException("the run never went to the runner");
    }

    private static RunnerInvestigationAnswer Answer(Guid attempt, string stepId, string? excerpt = null, bool plan = true) => new(
        attempt,
        JsonSerializer.SerializeToElement(new
        {
            summary = "The container cannot reach mongo and exits.",
            confidence = 0.8,
            findings = new[]
            {
                new
                {
                    category = "dependency",
                    hypothesis = "api cannot reach mongo.",
                    confidence = 0.8,
                    primary = true,
                    evidence = new[] { new { step_id = stepId, excerpt = excerpt ?? LogLine } },
                },
            },
            code_refs = new[] { new { finding = 0, path = "src/Api/Mongo.cs", line = 42, end_line = 48, note = "the connection string" } },
        }),
        plan
            ? JsonSerializer.SerializeToElement(new
            {
                summary = "Restart the rollout so api reconnects.",
                no_action_required = false,
                actions = new[]
                {
                    new
                    {
                        type = "RolloutRestart",
                        @namespace = "hephaisto-chaos",
                        kind = "Deployment",
                        name = "api",
                        predicted_effect = "api reconnects and stays Ready for 5 minutes",
                        evidence_finding_ids = new[] { "0" },
                        risk = "Low",
                    },
                },
            })
            : null,
        "macstudio",
        Model: "claude-opus-5-5",
        Repository: "acme/api",
        Ref: "583b1e5b75add2ba341319eef1ae438e8346c4b0");

    [Fact]
    public async Task The_session_investigates_and_its_answer_is_grounded_against_the_runs_own_tools()
    {
        var (investigator, runs, _) = Build();
        var running = investigator.RunAsync(NewIncident(), Ct);

        var ask = await AskedAsync(runs);

        ask.Title.Should().Be($"hephaisto-chaos/api investigation {ask.AttemptId:N}");
        ask.Repository.Should().Be("acme/api", "the session starts in the workload's checkout");
        ask.Workload.Should().Be("hephaisto-chaos/Deployment/api");

        var brief = runs.Brief(ask.AttemptId)!;
        brief.SystemPrompt.Should().Contain("hephaisto-chaos");
        brief.Tools.Select(t => t.Name).Should().Equal(["get_pod_logs"], "conclude and propose_plan are the answer, not tools the session calls");
        brief.ConcludeSchema.Should().NotBeNull();
        brief.PlanSchema.Should().NotBeNull();

        // The session: Hephaisto's own tool through the runner - a recorded step - then the answer.
        var shown = await runs.CallAsync(ask.AttemptId, "macstudio", new JsonObject { ["name"] = "get_pod_logs", ["arguments"] = new JsonObject { ["pod"] = "api" } }, Ct);
        var text = shown!["content"]![0]!["text"]!.GetValue<string>();
        var refused = await runs.CallAsync(ask.AttemptId, "macstudio", new JsonObject { ["name"] = "conclude" }, Ct);
        refused!["isError"]!.GetValue<bool>().Should().BeTrue();
        runs.Find(ask.AttemptId)!.PickedUpAt.Should().NotBeNull("a tool call takes the run");

        var (said, message) = await runs.AnswerAsync(Answer(ask.AttemptId, StepHeader.Match(text).Groups[1].Value), TimeSpan.FromSeconds(10), Ct);
        var outcome = await running;

        said.Should().Be(RunnerInvestigationOutcome.Applied);
        message.Should().Be("1 of 1 finding(s) survived grounding; the plan is with the policy engine");
        runs.Count.Should().Be(0);

        outcome.Investigation.Executor.Should().Be(InvestigationExecutors.Runner);
        outcome.Investigation.ModelId.Should().Be("claude-opus-5-5 (developer machine)");
        outcome.Investigation.TerminationReason.Should().Be(TerminationReason.Concluded);
        outcome.Investigation.Steps.Should().Contain(s => s.ToolName == "get_pod_logs" && s.ToolServer == "kubernetes");
        outcome.Investigation.Steps.Should().Contain(s => s.Kind == StepKind.LlmTurn && s.ResultDigest!.Contains("developer machine") && s.ResultDigest.Contains("read-only"));
        var finding = outcome.Investigation.Findings.Should().ContainSingle().Subject;
        finding.Evidence.Should().ContainSingle();
        finding.CodeRefs.Should().ContainSingle().Which.Should().Match<CodeRef>(c => c.Repository == "acme/api" && c.Path == "src/Api/Mongo.cs" && c.Line == 42);
        outcome.Plan.Should().NotBeNull("the plan cites the finding by its index, and grounding knows it by its id");
        outcome.Plan!.Actions.Should().ContainSingle().Which.Type.Should().Be(ActionType.RolloutRestart);
        outcome.Escalation.Should().BeNull();
    }

    [Fact]
    public async Task A_session_citing_what_no_tool_returned_is_rejected_by_grounding()
    {
        var (investigator, runs, _) = Build();
        var running = investigator.RunAsync(NewIncident(), Ct);
        var ask = await AskedAsync(runs);

        var shown = await runs.CallAsync(ask.AttemptId, "macstudio", new JsonObject { ["name"] = "get_pod_logs", ["arguments"] = new JsonObject { ["pod"] = "api" } }, Ct);
        var stepId = StepHeader.Match(shown!["content"]![0]!["text"]!.GetValue<string>()).Groups[1].Value;
        var (_, message) = await runs.AnswerAsync(Answer(ask.AttemptId, stepId, excerpt: "what my own Grafana query said"), TimeSpan.FromSeconds(10), Ct);
        var outcome = await running;

        message.Should().StartWith("0 of 1 finding(s)");
        outcome.Investigation.Findings.Should().BeEmpty();
        outcome.Plan.Should().BeNull();
        outcome.Escalation.Should().NotBeNull();
    }

    [Fact]
    public async Task No_session_within_the_pick_up_window_ends_the_run_without_a_conclusion()
    {
        var (investigator, runs, _) = Build();
        var running = investigator.RunAsync(NewIncident(), Ct);
        var ask = await AskedAsync(runs);

        clock.Advance(options.PickUpWithin + TimeSpan.FromSeconds(1));
        var outcome = await running;

        outcome.Investigation.Executor.Should().Be(InvestigationExecutors.Runner);
        outcome.Investigation.TerminationReason.Should().Be(TerminationReason.WallClockExhausted);
        outcome.Investigation.Error.Should().Contain("no session on the developer machine took it");
        outcome.Investigation.Findings.Should().BeEmpty();
        outcome.Escalation.Should().NotBeNull("a person looks at it");
        (await runs.AnswerAsync(Answer(ask.AttemptId, Guid.NewGuid().ToString()), TimeSpan.FromSeconds(1), Ct)).Outcome.Should().Be(RunnerInvestigationOutcome.NotWaiting);
        (await runs.CallAsync(ask.AttemptId, "macstudio", new JsonObject { ["name"] = "get_pod_logs" }, Ct)).Should().BeNull("a late session's calls are refused");
    }

    [Fact]
    public async Task A_session_that_took_it_has_its_deadline_and_not_the_pick_up_window()
    {
        var (investigator, runs, _) = Build();
        var running = investigator.RunAsync(NewIncident(), Ct);
        var ask = await AskedAsync(runs);

        // Taken late in the window: past the window it still runs, until its own deadline.
        clock.Advance(options.PickUpWithin - TimeSpan.FromMinutes(5));
        runs.PickedUp(ask.AttemptId, "macstudio");
        clock.Advance(TimeSpan.FromMinutes(10));
        await Task.Delay(50, Ct);

        running.IsCompleted.Should().BeFalse("a session that took the run is not held to the pick-up window");

        clock.Advance(options.RunnerDeadline);
        var outcome = await running;

        outcome.Investigation.Error.Should().Contain("did not answer within");
        runs.Count.Should().Be(0);
    }

    [Fact]
    public async Task Without_a_runner_around_the_run_still_waits_for_one()
    {
        var (investigator, runs, _) = Build(runner: null);
        var running = investigator.RunAsync(NewIncident(), Ct);

        var ask = await AskedAsync(runs);

        ask.Should().NotBeNull("the developer machine may come back within the pick-up window");
        running.IsCompleted.Should().BeFalse();
        clock.Advance(options.PickUpWithin + TimeSpan.FromSeconds(1));
        (await running).Investigation.Executor.Should().Be(InvestigationExecutors.Runner);
    }

    [Fact]
    public async Task The_developer_machine_investigates_only_while_it_is_switched_on_and_waits_for_room()
    {
        var executor = new Switch(InvestigationExecutor.InProcess);
        var runs = new RunnerInvestigations(clock);
        var loop = Loop(executor, runs, "macstudio");

        (await loop.DecideAsync(NewIncident(), Ct)).UseJob.Should().BeFalse("in-process, the emergency stop and the latch keep it off the developer machine");

        executor.Effective = InvestigationExecutor.Job;
        var decided = await loop.DecideAsync(NewIncident(), Ct);
        decided.UseJob.Should().BeTrue();
        decided.Runner.Should().Be("macstudio");
        loop.BudgetFor(new InvestigationBudgetOptions(), decided).MaxWallClock.Should().Be(
            options.PickUpWithin + options.RunnerDeadline + RunnerInvestigationLoop.FrameGrace);

        github.Agents.Enabled = false;
        (await loop.DecideAsync(NewIncident(), Ct)).UseJob.Should().BeFalse("without coding agents there is no runner to ask");
        github.Agents.Enabled = true;

        options.MaxOnRunner = 1;
        var other = Guid.NewGuid();
        runs.Open(new RunnerInvestigationRun
        {
            Ask = new AgentInvestigationAsk(other, "a/b investigation x", Guid.NewGuid(), "x", "Unknown", "Info", "a", "a/Pod/b", null, null, clock.UtcNow, null),
            SystemPrompt = string.Empty,
            OpeningMessage = string.Empty,
            Tools = new Dictionary<string, AIFunction>(),
        });
        var waiting = loop.DecideAsync(NewIncident(), Ct);
        await Task.Delay(50, Ct);
        waiting.IsCompleted.Should().BeFalse("at most maxOnRunner at once; the next waits for a place");

        runs.Close(other);
        (await waiting).UseJob.Should().BeTrue();
    }

    [Fact]
    public void An_answer_needs_conclude_with_findings_and_a_summary()
    {
        var id = Guid.NewGuid();
        RunnerInvestigations.Problem(new(id, null, null, null)).Should().Contain("conclude");
        RunnerInvestigations.Problem(new(id, JsonSerializer.SerializeToElement(new { summary = "x" }), null, null)).Should().Contain("findings");
        RunnerInvestigations.Problem(new(id, JsonSerializer.SerializeToElement(new { findings = Array.Empty<int>(), summary = " " }), null, null)).Should().Contain("summary");
        RunnerInvestigations.Problem(new(id, JsonSerializer.SerializeToElement(new { findings = Array.Empty<int>(), summary = "nothing found" }), JsonSerializer.SerializeToElement(3), null))
            .Should().Contain("plan");
        RunnerInvestigations.Problem(new(id, JsonSerializer.SerializeToElement(new { findings = Array.Empty<int>(), summary = "nothing found" }), null, null)).Should().BeNull();
    }

    [Fact]
    public void A_plan_cites_findings_by_index_and_gets_the_ids_grounding_gave_them()
    {
        var claimed = new List<Finding> { new() { Hypothesis = "a" }, new() { Hypothesis = "b" } };
        var conclude = JsonNode.Parse("""{"findings":[{"hypothesis":"a"},null,{"hypothesis":"b"}]}""")!.AsObject();
        var plan = JsonNode.Parse("""{"actions":[{"evidence_finding_ids":["0", 2, "7", "x"]}]}""")!.AsObject();

        RunnerInvestigationLoop.CiteFindingsById(plan, conclude, claimed);

        plan["actions"]![0]!["evidence_finding_ids"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal(
            claimed[0].Id.ToString(), claimed[1].Id.ToString(), "7", "x");
    }

    [Fact]
    public void A_session_title_names_the_workload_and_the_attempt()
    {
        var attempt = Guid.CreateVersion7();
        var title = RunnerInvestigations.SessionTitle("shop", "api server", attempt);

        title.Should().Be($"shop/apiserver investigation {attempt:N}");
        RunnerInvestigations.Attempt(title).Should().Be(attempt);
        RunnerInvestigations.Attempt("acme/api#12 analysis " + attempt.ToString("N")).Should().BeNull();
        RunnerInvestigations.Attempt("acme/api#12").Should().BeNull();
    }
}
