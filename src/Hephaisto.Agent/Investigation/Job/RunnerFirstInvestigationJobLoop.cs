using System.Diagnostics;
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
/// An investigation that would start a Job goes to the runner on the developer machine first
/// (v0.17.0), the way the planner's analysis does since v0.16.0-rc5. The Job is the fallback.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why.</b> An investigator Job has no checkout, no memory and only the run's own tools; a
/// session on the developer machine has the code, the memory, Grafana and the MCP endpoints. It is
/// read-only like the Job: it changes nothing in the cluster, on GitHub or in the code.
/// </para>
/// <para>
/// <b>Only the model loop moves, as for a Job.</b> The session calls this run's own wrapped tools
/// through the runner (<see cref="RunnerInvestigations.CallAsync"/>) - each call a recorded step -
/// and its answer is the arguments of the Job's last two calls, <c>conclude</c> and
/// <c>propose_plan</c>, applied here through those same tools. So its findings are grounded against
/// what Hephaisto's tools returned, never against anything the session reports about itself.
/// </para>
/// <para>
/// <b>When.</b> The executor resolves to Job, <see cref="InvestigationJobOptions.OnRunner"/> is on,
/// coding agents are on and a runner reported lately (<see cref="Agents.IRunnerPresence"/>), and
/// fewer than <see cref="InvestigationJobOptions.MaxOnRunner"/> runs are with it. No session for
/// the run within <see cref="InvestigationJobOptions.PickUpWithin"/>, or none answered within
/// <see cref="InvestigationJobOptions.RunnerDeadline"/> of taking it: the same run goes to the Job,
/// exactly as it would have without a runner.
/// </para>
/// </remarks>
public sealed class RunnerFirstInvestigationJobLoop(
    IInvestigationJobLoop job,
    IInvestigationExecutorSwitch executor,
    RunnerInvestigations runs,
    IServiceProvider services,
    IWorkloadImageReader images,
    Pipeline.InvestigationTracker tracker,
    IOptionsMonitor<InvestigationJobOptions> jobOptions,
    IOptionsMonitor<CodeFixOptions> codeFixOptions,
    IClock clock,
    ILogger<RunnerFirstInvestigationJobLoop> logger) : IInvestigationJobLoop
{
    /// <summary>What the investigation's model is called while the runner has it, and in its row once answered.</summary>
    public const string ModelLabel = "claude-code (developer machine)";

    public async Task<JobLoopDecision> DecideAsync(Incident incident, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(incident);

        if (await RunnerAroundAsync(ct).ConfigureAwait(false) is { } runner)
        {
            return new JobLoopDecision(ExecutorChoice.Job, $"the runner on {runner} reported lately: a session on the developer machine investigates first")
            {
                Runner = runner,
            };
        }

        return await job.DecideAsync(incident, ct).ConfigureAwait(false);
    }

    public InvestigationBudgetOptions BudgetFor(InvestigationBudgetOptions inProcess, JobLoopDecision? decision = null)
    {
        var budget = job.BudgetFor(inProcess, decision);

        if (decision is not { OnRunner: true })
        {
            return budget;
        }

        // The tools' clock starts now: a session's calls and a Job it falls back to both need theirs.
        var j = jobOptions.CurrentValue;

        return new InvestigationBudgetOptions
        {
            MaxSteps = budget.MaxSteps,
            MaxToolCalls = budget.MaxToolCalls,
            MaxWallClock = j.PickUpWithin + j.RunnerDeadline + budget.MaxWallClock + KubernetesInvestigationJobLoop.FrameGrace,
            MaxInputTokens = budget.MaxInputTokens,
            MaxCostUsd = budget.MaxCostUsd,
            MaxConsecutiveNoToolTurns = budget.MaxConsecutiveNoToolTurns,
        };
    }

    public async Task<JobLoopOutcome> RunAsync(JobLoopContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Decision is not { OnRunner: true } decision)
        {
            return await job.RunAsync(context, ct).ConfigureAwait(false);
        }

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
            "Incident {IncidentId} goes to the runner on {Runner} first (attempt {AttemptId}); the Job takes it if no session does within {Within}",
            context.Incident.Id, decision.Runner, attemptId, j.PickUpWithin);

        try
        {
            var poll = j.PollInterval;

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

                var now = clock.UtcNow;

                if (run.PickedUpAt is { } picked)
                {
                    run.AnswerBy = picked + j.RunnerDeadline;
                }

                if (now > run.AnswerBy)
                {
                    var why = run.PickedUpAt is null
                        ? $"no session on the developer machine took it within {j.PickUpWithin.TotalMinutes:0} minutes"
                        : $"the session on {run.Runner} did not answer within {j.RunnerDeadline.TotalMinutes:0} minutes";

                    // Closed before the Job starts: a late answer is refused, and the session's calls too.
                    // An answer that arrived this very moment wins instead.
                    if (!run.Answer.TrySetCanceled(CancellationToken.None))
                    {
                        continue;
                    }

                    runs.Close(attemptId);
                    return await JobAsync(context, why, ct).ConfigureAwait(false);
                }

                await Task.WhenAny(run.Answer.Task, Task.Delay(poll, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            runs.Close(attemptId);
        }
    }

    /// <summary>The run goes the way it would have without a runner: a Job if one may start now, else the fallback.</summary>
    private async Task<JobLoopOutcome> JobAsync(JobLoopContext context, string why, CancellationToken ct)
    {
        LlmInstrumentation.InvestigationJobFallbacks.Add(1, new TagList
        {
            { "reason", "runner" },
            { "fallback", "job" },
        });

        var decision = await job.DecideAsync(context.Incident, ct).ConfigureAwait(false);

        if (!decision.UseJob)
        {
            logger.LogWarning("Incident {IncidentId}: {Why}, and no Job takes it ({Explanation})", context.Incident.Id, why, decision.Explanation);
            return JobLoopOutcome.Fallback($"{why}, and no Job could take it: {decision.Explanation}");
        }

        logger.LogInformation("Incident {IncidentId}: {Why}; a Job investigates it", context.Incident.Id, why);
        var outcome = await job.RunAsync(context with { Decision = decision }, ct).ConfigureAwait(false);

        return outcome.FellBack || outcome.Error is not null
            ? outcome with { FallbackReason = outcome.FallbackReason is null ? null : $"{why}; then {outcome.FallbackReason}", Error = outcome.Error is null ? null : $"{why}; then {outcome.Error}" }
            : outcome;
    }

    /// <summary>
    /// The session's answer, through the Job's own last two calls: <c>conclude</c> grounds the
    /// findings against the steps of the tools it called, <c>propose_plan</c> records the plan.
    /// </summary>
    private async Task<(JobLoopOutcome Outcome, string Said)> ApplyAsync(
        JobLoopContext context, RunnerInvestigationRun run, RunnerInvestigationAnswer answer, DateTimeOffset asked, CancellationToken ct)
    {
        var name = !string.IsNullOrWhiteSpace(answer.Runner) ? answer.Runner.Trim() : run.Runner ?? "the developer machine";
        var concludeArgs = JsonNode.Parse(answer.Conclude!.Value.GetRawText()) as JsonObject ?? [];

        var conclude = context.Tools.Single(t => t.Name == "conclude");
        await conclude.InvokeAsync(InvestigatorEndpoint.Arguments(concludeArgs), ct).ConfigureAwait(false);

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
            await propose.InvokeAsync(InvestigatorEndpoint.Arguments(planArgs), ct).ConfigureAwait(false);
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

    /// <summary>The runner that may take a run now, or null: the Job path decides as before.</summary>
    private async Task<string?> RunnerAroundAsync(CancellationToken ct)
    {
        var j = jobOptions.CurrentValue;

        if (!j.OnRunner || runs.Count >= j.MaxOnRunner)
        {
            return null;
        }

        if (services.GetService<Agents.IRunnerPresence>()?.FreshRunner() is not { } runner)
        {
            return null;
        }

        try
        {
            // The runner stands in for a Job, so it goes only where a Job would: the kill switch,
            // the emergency stop and the investigationExecutor key take it back to in-process too.
            var resolution = await executor.ResolveAsync(ct).ConfigureAwait(false);
            return resolution.Effective == InvestigationExecutor.Job ? runner : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not resolve the investigation executor; not asking the runner");
            return null;
        }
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

    /// <summary>The incident's target with its controller filled in, as the Job's request names it.</summary>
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
