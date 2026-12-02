using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Hephaisto.Agent.Agents;
using Hephaisto.Agent.CodeFix;
using Hephaisto.Agent.Investigations;
using Hephaisto.Agent.Investigations.Jobs;
using Hephaisto.Agent.Llm;
using Hephaisto.Core.CodeFix;
using Hephaisto.Core.Domain;
using Hephaisto.Core.Investigations;

namespace Hephaisto.Tests.Investigations;

/// <summary>
/// v0.17.0: an investigation that would start a Job goes to the runner on the developer machine
/// first, the way the planner's analysis does since v0.16.0-rc5. The session calls the run's own
/// tools through the runner and answers with the Job's last two calls; no session in time, no
/// answer by the deadline, or no runner at all - the same run goes to the Job.
/// </summary>
public sealed class RunnerFirstInvestigationTests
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

    /// <summary>The Job path, as a test sees it: what it was asked, and a Job that concludes like one.</summary>
    private sealed class JobPath(InvestigationExecutor effective = InvestigationExecutor.Job) : IInvestigationJobLoop, IInvestigationExecutorSwitch
    {
        public int Decided { get; private set; }

        public int Ran { get; private set; }

        public InvestigationExecutor Effective { get; set; } = effective;

        public Task<JobLoopDecision> DecideAsync(Incident incident, CancellationToken ct)
        {
            Decided++;
            return Task.FromResult(new JobLoopDecision(ExecutorChoice.Job, "a Job slot is free"));
        }

        public InvestigationBudgetOptions BudgetFor(InvestigationBudgetOptions inProcess, JobLoopDecision? decision = null) =>
            new() { MaxToolCalls = 40, MaxWallClock = TimeSpan.FromMinutes(15) };

        public async Task<JobLoopOutcome> RunAsync(JobLoopContext context, CancellationToken ct)
        {
            Ran++;
            context.Decision!.OnRunner.Should().BeFalse("the Job is handed its own decision, not the runner's");
            await ConcludeAsync(context.Tools, await LogsAsync(context.Tools));
            return new JobLoopOutcome { Termination = TerminationReason.Concluded, ModelId = "claude-job", Turns = 3 };
        }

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

    private (InvestigationRunner Runner, RunnerInvestigations Runs, JobPath Job) Build(string? runner = "macstudio", InvestigationExecutor effective = InvestigationExecutor.Job)
    {
        var job = new JobPath(effective);
        var runs = new RunnerInvestigations(clock);
        var services = new ServiceCollection().AddSingleton<IRunnerPresence>(new Presence(runner)).BuildServiceProvider();

        var loop = new RunnerFirstInvestigationJobLoop(
            job,
            job,
            runs,
            services,
            new Images(),
            new Hephaisto.Agent.Pipeline.InvestigationTracker(clock),
            new TestOptionsMonitor<InvestigationJobOptions>(options),
            new TestOptionsMonitor<CodeFixOptions>(codeFix),
            clock,
            NullLogger<RunnerFirstInvestigationJobLoop>.Instance);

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

        return (investigator, runs, job);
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
    public async Task With_a_runner_around_the_session_investigates_no_Job_starts_and_its_answer_is_grounded_like_a_Jobs()
    {
        var (investigator, runs, job) = Build();
        var running = investigator.RunAsync(NewIncident(), Ct);

        var ask = await AskedAsync(runs);

        job.Decided.Should().Be(0, "no Job is even asked for while a runner is around");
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
        job.Ran.Should().Be(0);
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
    public async Task A_session_citing_what_no_tool_returned_is_rejected_by_grounding_as_a_Job_is()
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
    public async Task No_session_within_the_pick_up_window_hands_the_same_run_to_the_Job()
    {
        var (investigator, runs, job) = Build();
        var running = investigator.RunAsync(NewIncident(), Ct);
        var ask = await AskedAsync(runs);

        clock.Advance(options.PickUpWithin + TimeSpan.FromSeconds(1));
        var outcome = await running;

        job.Decided.Should().Be(1);
        job.Ran.Should().Be(1);
        outcome.Investigation.Executor.Should().Be(InvestigationExecutors.Job);
        outcome.Investigation.ModelId.Should().Be("claude-job");
        outcome.Investigation.Findings.Should().ContainSingle();
        (await runs.AnswerAsync(Answer(ask.AttemptId, Guid.NewGuid().ToString()), TimeSpan.FromSeconds(1), Ct)).Outcome.Should().Be(RunnerInvestigationOutcome.NotWaiting);
        (await runs.CallAsync(ask.AttemptId, "macstudio", new JsonObject { ["name"] = "get_pod_logs" }, Ct)).Should().BeNull("a late session's calls are refused");
    }

    [Fact]
    public async Task A_session_that_took_it_has_its_deadline_and_then_the_Job_takes_it()
    {
        var (investigator, runs, job) = Build();
        var running = investigator.RunAsync(NewIncident(), Ct);
        var ask = await AskedAsync(runs);

        runs.PickedUp(ask.AttemptId, "macstudio");
        clock.Advance(options.PickUpWithin + TimeSpan.FromMinutes(1));
        await Task.Delay(50, Ct);

        running.IsCompleted.Should().BeFalse("a session that took the run is not held to the pick-up window");
        job.Ran.Should().Be(0);

        clock.Advance(options.RunnerDeadline);
        var outcome = await running;

        job.Ran.Should().Be(1);
        outcome.Investigation.Executor.Should().Be(InvestigationExecutors.Job);
        runs.Count.Should().Be(0);
    }

    [Fact]
    public async Task Without_a_runner_the_Job_decides_as_before()
    {
        var (investigator, runs, job) = Build(runner: null);

        var outcome = await investigator.RunAsync(NewIncident(), Ct);

        job.Decided.Should().Be(1);
        job.Ran.Should().Be(1);
        runs.Count.Should().Be(0);
        outcome.Investigation.Executor.Should().Be(InvestigationExecutors.Job);
    }

    [Fact]
    public async Task The_runner_goes_only_where_a_Job_would_and_only_while_it_is_switched_on_and_has_room()
    {
        var (_, runs, job) = Build(effective: InvestigationExecutor.InProcess);
        var loop = new RunnerFirstInvestigationJobLoop(job, job, runs,
            new ServiceCollection().AddSingleton<IRunnerPresence>(new Presence("macstudio")).BuildServiceProvider(), new Images(),
            new Hephaisto.Agent.Pipeline.InvestigationTracker(clock), new TestOptionsMonitor<InvestigationJobOptions>(options),
            new TestOptionsMonitor<CodeFixOptions>(codeFix), clock, NullLogger<RunnerFirstInvestigationJobLoop>.Instance);

        (await loop.DecideAsync(NewIncident(), Ct)).OnRunner.Should().BeFalse("in-process, the emergency stop and the latch keep it off the runner too");

        job.Effective = InvestigationExecutor.Job;
        var decided = await loop.DecideAsync(NewIncident(), Ct);
        decided.OnRunner.Should().BeTrue();
        decided.Runner.Should().Be("macstudio");
        loop.BudgetFor(new InvestigationBudgetOptions(), decided).MaxWallClock.Should().Be(
            options.PickUpWithin + options.RunnerDeadline + TimeSpan.FromMinutes(15) + KubernetesInvestigationJobLoop.FrameGrace,
            "a Job the run falls back to still has its own time for the tools");

        options.OnRunner = false;
        (await loop.DecideAsync(NewIncident(), Ct)).OnRunner.Should().BeFalse();
        options.OnRunner = true;

        options.MaxOnRunner = 1;
        runs.Open(new RunnerInvestigationRun
        {
            Ask = new AgentInvestigationAsk(Guid.NewGuid(), "a/b investigation x", Guid.NewGuid(), "x", "Unknown", "Info", "a", "a/Pod/b", null, null, clock.UtcNow, null),
            SystemPrompt = string.Empty,
            OpeningMessage = string.Empty,
            Tools = new Dictionary<string, AIFunction>(),
        });
        (await loop.DecideAsync(NewIncident(), Ct)).OnRunner.Should().BeFalse("at most maxOnRunner at once; the next goes to the Job path");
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

        RunnerFirstInvestigationJobLoop.CiteFindingsById(plan, conclude, claimed);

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
