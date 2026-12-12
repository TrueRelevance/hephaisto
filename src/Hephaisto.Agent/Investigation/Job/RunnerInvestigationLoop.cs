using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Hephaisto.Agent.CodeFix;
using Hephaisto.Agent.CodeFix.Contract;
using Hephaisto.Agent.Llm;
using Hephaisto.Core.Abstractions;
using Hephaisto.Core.Domain;
using Hephaisto.Core.Investigations;

namespace Hephaisto.Agent.Investigations.Jobs;

/// <summary>
/// An investigation whose executor is the developer machine goes to the runner there (v0.17.0;
/// rc25: nowhere else - the coder Job it fell back to is gone). It waits for a runner to take it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why.</b> A session on the developer machine has the code, the memory, Grafana and the MCP
/// endpoints. It is read-only: it changes nothing in the cluster, on GitHub or in the code.
/// </para>
/// <para>
/// <b>Only the model loop moves.</b> The session calls this run's own wrapped tools through the
/// runner (<see cref="RunnerInvestigations.CallAsync"/>) - each call a recorded step - and its
/// answer is the arguments of its last two calls, <c>conclude</c> and <c>propose_plan</c>, applied
/// here through those same tools. So its findings are grounded against what Hephaisto's tools
/// returned, never against anything the session reports about itself.
/// </para>
/// <para>
/// <b>When.</b> The executor resolves to <see cref="InvestigationExecutor.Job"/> (the developer
/// machine) and coding agents are on. At most <see cref="InvestigationJobOptions.MaxOnRunner"/>
/// runs are with the runner; one beyond it waits for a place, holding its worker slot, as
/// <c>overflow: wait</c> did. A run no session took within
/// <see cref="InvestigationJobOptions.PickUpWithin"/>, or whose session did not answer within
/// <see cref="InvestigationJobOptions.RunnerDeadline"/>, ends without a conclusion and escalates.
/// </para>
/// </remarks>
public sealed class RunnerInvestigationLoop(
    IInvestigationExecutorSwitch executor,
    RunnerInvestigations runs,
    IServiceProvider services,
    IWorkloadImageReader images,
    Pipeline.InvestigationTracker tracker,
    IOptionsMonitor<InvestigationJobOptions> jobOptions,
    IOptionsMonitor<CodeFixOptions> codeFixOptions,
    IOptionsMonitor<GitHub.GitHubOptions> github,
    IClock clock,
    ILogger<RunnerInvestigationLoop> logger) : IInvestigationJobLoop
{
    /// <summary>What the investigation's model is called while the runner has it, and in its row once answered.</summary>
    public const string ModelLabel = "claude-code (developer machine)";

    /// <summary>Beyond the session's deadline, for its answer to arrive and be applied.</summary>
    internal static readonly TimeSpan FrameGrace = TimeSpan.FromSeconds(60);

    public async Task<JobLoopDecision> DecideAsync(Incident incident, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(incident);

        DateTimeOffset? waitingSince = null;

        while (true)
        {
            InvestigationExecutorResolution resolution;

            try
            {
                resolution = await executor.ResolveAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A switch that cannot be read reads as in-process: the path that needs nothing.
                logger.LogWarning(ex, "Could not resolve the investigation executor; investigating in-process");
                return JobLoopDecision.InProcess("the executor could not be resolved");
            }

            if (resolution.Effective != InvestigationExecutor.Job)
            {
                return JobLoopDecision.InProcess(resolution.Explain());
            }

            if (!github.CurrentValue.Agents.Enabled)
            {
                return JobLoopDecision.InProcess("the developer machine investigates, and coding agents are off on this install");
            }

            var j = jobOptions.CurrentValue;

            if (runs.Count < j.MaxOnRunner)
            {
                if (waitingSince is { } since)
                {
                    logger.LogInformation("Incident {IncidentId} waited {Seconds:F0}s for a place on the developer machine", incident.Id, (clock.UtcNow - since).TotalSeconds);
                }

                var runner = services.GetService<Agents.IRunnerPresence>()?.FreshRunner();

                return new JobLoopDecision(ExecutorChoice.Job, runner is null
                    ? "a session on the developer machine investigates, once a runner is there"
                    : $"a session on the developer machine investigates; the runner on {runner} reported lately")
                {
                    Runner = runner,
                };
            }

            if (waitingSince is null)
            {
                waitingSince = clock.UtcNow;
                tracker.Relabel(incident.Id, "waiting for the developer machine");
                logger.LogInformation("Incident {IncidentId} waits: {Count} investigation(s) are with the developer machine already", incident.Id, runs.Count);
            }

            await Task.Delay(j.PollInterval, ct).ConfigureAwait(false);
        }
    }

    public InvestigationBudgetOptions BudgetFor(InvestigationBudgetOptions inProcess, JobLoopDecision? decision = null)
    {
        ArgumentNullException.ThrowIfNull(inProcess);
        var j = jobOptions.CurrentValue;

        // Only the tool-call cap and the wall clock bind the session's calls; the step, token and
        // cost caps belong to a chat client this path does not have. The tools' clock starts now,
        // so the wait for a runner is on it too.
        return new InvestigationBudgetOptions
        {
            MaxSteps = inProcess.MaxSteps,
            MaxToolCalls = Math.Max(inProcess.MaxToolCalls, j.MaxTurns),
            MaxWallClock = j.PickUpWithin + j.RunnerDeadline + FrameGrace,
            MaxInputTokens = inProcess.MaxInputTokens,
            MaxCostUsd = inProcess.MaxCostUsd,
            MaxConsecutiveNoToolTurns = inProcess.MaxConsecutiveNoToolTurns,
        };
    }

    public async Task<JobLoopOutcome> RunAsync(JobLoopContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        var j = jobOptions.CurrentValue;
        var target = await WorkloadOfAsync(context.Incident, ct).ConfigureAwait(false);
        var attemptId = Guid.CreateVersion7();
        var asked = clock.UtcNow;

        var run = new RunnerInvestigationRun
        {
            Ask = new AgentInvestigationAsk(
                attemptId,
                RunnerInvestigations.SessionTitle(target.Namespace, target.OwnerName ?? target.Name, attemptId),
                context.Incident.Id,
                context.Incident.Title,
                context.Incident.Kind.ToString(),
                context.Incident.Severity.ToString(),
                target.Namespace,
                target.WorkloadKey,
                string.IsNullOrWhiteSpace(target.Cluster) ? null : target.Cluster,
                RepositoryOf(target),
                asked,
                null),
            SystemPrompt = context.SystemPrompt,
            OpeningMessage = context.OpeningMessage,
            Tools = context.Tools.Where(t => !RunnerInvestigations.Withheld.Contains(t.Name)).ToDictionary(t => t.Name, StringComparer.Ordinal),
            AnswerBy = asked + j.PickUpWithin,
            Deadline = j.RunnerDeadline,
            ConcludeSchema = context.Tools.FirstOrDefault(t => t.Name == "conclude")?.JsonSchema,
            PlanSchema = context.Tools.FirstOrDefault(t => t.Name == InvestigationRunner.ProposePlanToolName)?.JsonSchema,
        };

        runs.Open(run);
        tracker.Relabel(context.Incident.Id, ModelLabel);
        logger.LogInformation(
            "Incident {IncidentId} goes to the developer machine (attempt {AttemptId}); it waits up to {Within} for a runner to take it",
            context.Incident.Id, attemptId, j.PickUpWithin);

        try
        {
            while (true)
            {
                if (run.Answer.Task.IsCompleted)
                {
                    var (answer, applied) = await run.Answer.Task.ConfigureAwait(false);

                    try
                    {
                        var outcome = await ApplyAsync(context, run, answer, asked, ct).ConfigureAwait(false);
                        applied.TrySetResult(outcome.Said);
                        return outcome.Outcome;
                    }
                    catch (Exception ex)
                    {
                        applied.TrySetResult($"the answer could not be applied: {ex.Message}");
                        throw;
                    }
                }

                if (run.PickedUpAt is { } picked)
                {
                    run.AnswerBy = picked + j.RunnerDeadline;
                }

                if (clock.UtcNow > run.AnswerBy)
                {
                    var why = run.PickedUpAt is null
                        ? $"no session on the developer machine took it within {j.PickUpWithin.TotalMinutes:0} minutes"
                        : $"the session on {run.Runner} did not answer within {j.RunnerDeadline.TotalMinutes:0} minutes";

                    // Closed first: a late answer is refused, and the session's calls too. An
                    // answer that arrived this very moment wins instead.
                    if (!run.Answer.TrySetCanceled(CancellationToken.None))
                    {
                        continue;
                    }

                    logger.LogWarning("Incident {IncidentId}: {Why}", context.Incident.Id, why);
                    return new JobLoopOutcome { Termination = TerminationReason.WallClockExhausted, Error = why, Executor = InvestigationExecutors.Runner, ModelId = ModelLabel };
                }

                await Task.WhenAny(run.Answer.Task, Task.Delay(j.PollInterval, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            runs.Close(attemptId);
        }
    }

    /// <summary>
    /// The session's answer, through its last two calls: <c>conclude</c> grounds the
    /// findings against the steps of the tools it called, <c>propose_plan</c> records the plan.
    /// </summary>
    private async Task<(JobLoopOutcome Outcome, string Said)> ApplyAsync(
        JobLoopContext context, RunnerInvestigationRun run, RunnerInvestigationAnswer answer, DateTimeOffset asked, CancellationToken ct)
    {
        var name = !string.IsNullOrWhiteSpace(answer.Runner) ? answer.Runner.Trim() : run.Runner ?? "the developer machine";
        var concludeArgs = JsonNode.Parse(answer.Conclude!.Value.GetRawText()) as JsonObject ?? [];

        var conclude = context.Tools.Single(t => t.Name == "conclude");
        await conclude.InvokeAsync(RunnerInvestigations.Arguments(concludeArgs), ct).ConfigureAwait(false);

        var planning = context.Planning;
        var said = planning?.Claimed is { } claimed
            ? $"{planning.Grounded} of {claimed.Count} finding(s) survived grounding"
            : "concluded";

        if (planning is { Claimed: { } found, Grounded: > 0 }
            && answer.Plan is { ValueKind: JsonValueKind.Object } plan
            && context.Tools.FirstOrDefault(t => t.Name == InvestigationRunner.ProposePlanToolName) is { } propose)
        {
            var planArgs = JsonNode.Parse(plan.GetRawText()) as JsonObject ?? [];
            CiteFindingsById(planArgs, concludeArgs, found);
            await propose.InvokeAsync(RunnerInvestigations.Arguments(planArgs), ct).ConfigureAwait(false);
            said += planning.Draft is null ? "; the plan was not recorded" : "; the plan is with the policy engine";
        }

        var elapsed = clock.UtcNow - asked;

        // The origin, in the investigation's own steps: what ran it, with what, and that it was read-only.
        context.Recorder.RecordLlmTurn(
            string.IsNullOrWhiteSpace(answer.Model) ? ModelLabel : answer.Model.Trim(),
            0,
            0,
            0m,
            (long)elapsed.TotalMilliseconds,
            null,
            $"-> Claude Code on the developer machine ({name}): a read-only session with the code, the memory, Grafana and the MCP endpoints; "
                + $"{run.Calls} call(s) of this investigation's tools through the runner, subscription (not charged)");

        logger.LogInformation(
            "The runner on {Runner} answered incident {IncidentId} after {Minutes:F1} min: {Said}", name, context.Incident.Id, elapsed.TotalMinutes, said);

        var concluded = context.Conclusion.Value is not null;

        return (new JobLoopOutcome
        {
            Termination = concluded ? TerminationReason.Concluded : TerminationReason.Stalled,
            ModelId = string.IsNullOrWhiteSpace(answer.Model) ? ModelLabel : $"{answer.Model.Trim()} (developer machine)",
            Turns = Math.Max(0, answer.Turns ?? 0),
            CodeRefs = CodeRefs(concludeArgs),
            Repository = string.IsNullOrWhiteSpace(answer.Repository) ? run.Ask.Repository : answer.Repository.Trim(),
            AnalysedRef = string.IsNullOrWhiteSpace(answer.Ref) ? null : answer.Ref.Trim(),
            Executor = InvestigationExecutors.Runner,
            Error = concluded ? null : $"the session on {name} answered without concluding",
        }, said);
    }

    /// <summary>
    /// A plan's <c>evidence_finding_ids</c> name findings by their index in the answer's
    /// <c>conclude.findings</c>; grounding gave them ids, in the same order. An index that names
    /// no finding stays as it was, and the plan's grounding rejects it.
    /// </summary>
    internal static void CiteFindingsById(JsonObject plan, JsonObject conclude, IReadOnlyList<Finding> claimed)
    {
        // ConcludeMapper skips a null draft; the claimed list is the drafts that were not null.
        var drafts = conclude["findings"] as JsonArray ?? [];
        var byIndex = new Dictionary<string, string>(StringComparer.Ordinal);
        var next = 0;

        for (var i = 0; i < drafts.Count && next < claimed.Count; i++)
        {
            if (drafts[i] is null)
            {
                continue;
            }

            byIndex[i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = claimed[next++].Id.ToString();
        }

        foreach (var action in (plan["actions"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (action["evidence_finding_ids"] is not JsonArray ids)
            {
                continue;
            }

            for (var i = 0; i < ids.Count; i++)
            {
                var cited = ids[i] is JsonValue v && v.TryGetValue<int>(out var number)
                    ? number.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : ids[i]?.ToString();

                if (cited is not null && byIndex.TryGetValue(cited.Trim(), out var id))
                {
                    ids[i] = id;
                }
                else if (ids[i] is JsonValue { } other && !other.TryGetValue<string>(out _))
                {
                    ids[i] = other.ToString();
                }
            }
        }
    }

    /// <summary>The conclude call's code references: pointers for a human and a code fix, never evidence.</summary>
    private static IReadOnlyList<InvestigateCodeRef> CodeRefs(JsonObject conclude)
    {
        if (conclude["code_refs"] is not JsonArray refs)
        {
            return [];
        }

        var list = new List<InvestigateCodeRef>();

        foreach (var r in refs.OfType<JsonObject>().Take(20))
        {
            try
            {
                var path = r["path"]?.GetValue<string>();
                var line = r["line"]?.GetValue<int>() ?? 0;

                if (string.IsNullOrWhiteSpace(path) || line < 1 || path.Length > 400)
                {
                    continue;
                }

                list.Add(new InvestigateCodeRef(r["finding"]?.GetValue<int>() ?? 0, path.Trim(), line, r["end_line"]?.GetValue<int?>(), r["note"]?.GetValue<string>()));
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException)
            {
                // A reference of the wrong shape is a missing pointer, not a failed answer.
            }
        }

        return list;
    }

    /// <summary><c>owner/repo</c> of the workload's code, when <c>codeFix.repositories</c> maps it.</summary>
    private string? RepositoryOf(TargetRef target)
    {
        if (codeFixOptions.CurrentValue.BindingFor(target.WorkloadKey) is not { } binding
            || CodeFixResultParser.RepositoryPath(binding.Url) is not { } path)
        {
            return null;
        }

        var parts = path.Trim('/').Split('/');

        return parts.Length >= 2 ? $"{parts[^2]}/{parts[^1]}" : null;
    }

    /// <summary>The incident's target with its controller filled in.</summary>
    private async Task<TargetRef> WorkloadOfAsync(Incident incident, CancellationToken ct)
    {
        try
        {
            return await images.ResolveWorkloadAsync(incident.Target, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Could not resolve the workload of incident {IncidentId}", incident.Id);
            return incident.Target;
        }
    }
}
