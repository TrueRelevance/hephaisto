using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Hephaisto.Agent.CodeFix;
using Hephaisto.Agent.CodeFix.Contract;
using Hephaisto.Agent.Llm;
using Hephaisto.Core.Abstractions;
using Hephaisto.Core.Domain;
using Hephaisto.Core.Investigations;

namespace Hephaisto.Agent.Investigations.Jobs;

/// <summary>
/// Runs an investigation's model loop as Claude Code in a Job (v0.12.0 F5), serving it the run's
/// own tools on the investigator port.
/// </summary>
/// <remarks>
/// <para>
/// <b>No table, no watcher.</b> The run holds its worker slot and polls its Job, exactly as an
/// in-process run holds the slot while it talks to a provider. A Job outlives an agent restart,
/// but its session does not: the orphan's next tool call is refused, its driver ends, and
/// <c>StrandedIncidentRequeue</c> re-runs the incident - the restart semantics of v0.11, with no
/// new state to reconcile.
/// </para>
/// <para>
/// <b>The answer is the conclude call, not the log.</b> A conclusion reaches the runner's holder
/// through the endpoint as a recorded step, and it is grounded like any other. The framed result
/// in the pod log carries only what the run cost and how it ended; a missing or forged frame after
/// a conclude costs the bookkeeping, never the diagnosis.
/// </para>
/// <para>
/// <b>Everything that goes wrong is a fallback.</b> A refused launch, a failed or vanished Job, a
/// missing credential, a subscription limit, a deadline: the runner investigates in-process
/// instead, as it would have without F5. Only a Job that ran and chose not to conclude - out of
/// turns, out of budget, or with nothing to say - ends the investigation as that.
/// </para>
/// </remarks>
public sealed class KubernetesInvestigationJobLoop(
    IInvestigationExecutorSwitch executor,
    InvestigationJobSessions sessions,
    ICodeFixJobLauncher launcher,
    IWorkloadImageReader images,
    PromptComposer prompts,
    Pipeline.InvestigationTracker tracker,
    IOptionsMonitor<InvestigationJobOptions> jobOptions,
    IOptionsMonitor<CodeFixOptions> codeFixOptions,
    IClock clock,
    ILogger<KubernetesInvestigationJobLoop> logger) : IInvestigationJobLoop
{
    /// <summary>After a conclude, how long the Job gets to print its frame before it is removed.</summary>
    internal static readonly TimeSpan FrameGrace = TimeSpan.FromSeconds(60);

    /// <summary>After a conclude, how long the Job gets to propose its plan.</summary>
    internal static readonly TimeSpan PlanGrace = TimeSpan.FromMinutes(5);

    /// <summary>How often a running Job re-reads the executor, so switching back takes effect mid-run.</summary>
    private const int ResolveEveryPolls = 10;

    private readonly ConcurrentQueue<DateTimeOffset> _launches = new();

    public async Task<JobLoopDecision> DecideAsync(Incident incident, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(incident);

        DateTimeOffset? waitingSince = null;

        while (true)
        {
            var decision = await DecideOnceAsync(incident, ct).ConfigureAwait(false);
            var j = jobOptions.CurrentValue;

            // Overflow = wait: an investigation that cannot have a Job now holds its worker slot until
            // one frees, and is never handed to the in-process model. Re-decided every poll, so an
            // executor switched to in-process ends the wait.
            if (j.Overflow != InvestigationOverflow.Wait
                || decision.Choice is not (ExecutorChoice.Overflow or ExecutorChoice.HourlyCapReached))
            {
                if (waitingSince is { } since)
                {
                    logger.LogInformation(
                        "Incident {IncidentId} waited {Seconds:F0}s for an investigator Job slot",
                        incident.Id, (clock.UtcNow - since).TotalSeconds);
                }

                return decision;
            }

            if (waitingSince is null)
            {
                waitingSince = clock.UtcNow;
                tracker.Relabel(incident.Id, "waiting for a Job slot");
                logger.LogInformation(
                    "Incident {IncidentId} waits for an investigator Job slot: {Why}", incident.Id, decision.Explanation);
            }

            await Task.Delay(j.PollInterval, ct).ConfigureAwait(false);
        }
    }

    private async Task<JobLoopDecision> DecideOnceAsync(Incident incident, CancellationToken ct)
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
            return JobLoopDecision.InProcess(resolution.Explain());

        if (!launcher.IsAvailable)
            return JobLoopDecision.InProcess("this process has no cluster client");

        var j = jobOptions.CurrentValue;
        var choice = InvestigationExecutorPolicy.Decide(
            resolution.Effective,
            j.Caps,
            sessions.ActiveCount,
            LaunchesInTheLastHour(),
            j.Overflow != InvestigationOverflow.Wait && incident.Target.IsForeignTo(prompts.AgentCluster));

        return new JobLoopDecision(choice, choice switch
        {
            ExecutorChoice.Job => "a Job slot is free",
            ExecutorChoice.Overflow => $"all {j.MaxConcurrentJobs} Job slot(s) are taken",
            ExecutorChoice.HourlyCapReached => $"{j.MaxJobsPerHour} Jobs have started in the last hour",
            ExecutorChoice.ForeignCluster => "the incident is about another cluster, and a Job's tools read only this one",
            _ => resolution.Explain(),
        });
    }

    public InvestigationBudgetOptions BudgetFor(InvestigationBudgetOptions inProcess, JobLoopDecision? decision = null)
    {
        ArgumentNullException.ThrowIfNull(inProcess);
        var j = jobOptions.CurrentValue;

        // Only the tool-call cap and the wall clock bind a Job's tools; the step, token and cost
        // caps belong to a chat client this path does not have. A turn per tool call is the
        // ceiling a Job can reach anyway.
        return new InvestigationBudgetOptions
        {
            MaxSteps = inProcess.MaxSteps,
            MaxToolCalls = Math.Max(inProcess.MaxToolCalls, j.MaxTurns),
            MaxWallClock = j.Deadline,
            MaxInputTokens = inProcess.MaxInputTokens,
            MaxCostUsd = inProcess.MaxCostUsd,
            MaxConsecutiveNoToolTurns = inProcess.MaxConsecutiveNoToolTurns,
        };
    }

    public async Task<JobLoopOutcome> RunAsync(JobLoopContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        var j = jobOptions.CurrentValue;
        var o = codeFixOptions.CurrentValue;

        var missing = new[]
        {
            (string.IsNullOrWhiteSpace(j.EndpointUrl), "Investigation:Job:EndpointUrl"),
            (string.IsNullOrWhiteSpace(o.Image), "CodeFix:Image"),
            (string.IsNullOrWhiteSpace(o.ContextRepositoryUrl), "CodeFix:ContextRepositoryUrl"),
        }.Where(m => m.Item1).Select(m => m.Item2).ToList();

        if (missing.Count > 0)
            return Fall(j, $"not configured: {string.Join(", ", missing)} is not set");

        var attemptId = Guid.CreateVersion7();
        var started = Stopwatch.GetTimestamp();

        var token = sessions.Open(new InvestigationJobSession
        {
            InvestigationId = context.InvestigationId,
            IncidentId = context.Incident.Id,
            Tools = context.Tools.ToDictionary(t => t.Name, StringComparer.Ordinal),
            Conclusion = context.Conclusion,
            ExpiresAt = clock.UtcNow + j.Deadline + FrameGrace,
        });

        _launches.Enqueue(clock.UtcNow);
        tracker.Relabel(context.Incident.Id, string.IsNullOrWhiteSpace(j.Model) ? "claude-code (Job)" : $"{j.Model} (Job)");

        string? jobName = null;

        try
        {
            var target = await WorkloadOfAsync(context.Incident, ct).ConfigureAwait(false);
            var source = j.Source.Enabled ? await SourceForAsync(target, o, ct).ConfigureAwait(false) : null;
            var request = InvestigateRequestBuilder.Build(attemptId, context, j, o, token, source, target.WorkloadKey);
            var json = JsonSerializer.Serialize(request, CodeFixContract.Json);
            var spec = InvestigateJobSpec.Job(attemptId, context.Incident.Id, context.InvestigationId, j, o);

            try
            {
                jobName = await launcher.LaunchAsync(
                        spec,
                        created => InvestigateJobSpec.RequestConfigMap(
                            attemptId, context.Incident.Id, context.InvestigationId, o, json, created),
                        ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Fall(j, $"the Job was not started: {ex.Message}");
            }

            logger.LogInformation(
                "Investigating incident {IncidentId} in Job {Job} (investigation {InvestigationId})",
                context.Incident.Id, jobName, context.InvestigationId);

            var ended = await WaitAsync(jobName, context, j, ct).ConfigureAwait(false);

            if (ended is not null)
                return ended with { Repository = source?.Url };

            var log = await launcher.ReadResultLogAsync(jobName, ct).ConfigureAwait(false);
            var parsed = CodeFixResultParser.ParseInvestigate(log, attemptId);

            return Collect(parsed, context, j, jobName, Stopwatch.GetElapsedTime(started)) with { Repository = source?.Url };
        }
        catch (OperationCanceledException) when (jobName is not null)
        {
            // The agent is stopping. The Job would outlive it only to have every call refused, so
            // it goes now rather than burning its deadline.
            await DeleteQuietlyAsync(jobName).ConfigureAwait(false);
            throw;
        }
        finally
        {
            sessions.Close(context.InvestigationId);
        }
    }

    /// <summary>Polls until the Job ends. Null when it ended in a way the log can speak for.</summary>
    private async Task<JobLoopOutcome?> WaitAsync(
        string jobName, JobLoopContext context, InvestigationJobOptions j, CancellationToken ct)
    {
        var deadline = clock.UtcNow + j.Deadline + FrameGrace;
        DateTimeOffset? concludedAt = null;
        DateTimeOffset? settledAt = null;

        for (var poll = 1; ; poll++)
        {
            await Task.Delay(j.PollInterval, ct).ConfigureAwait(false);

            var observed = await launcher.ObserveAsync(jobName, ct).ConfigureAwait(false);
            var concluded = context.Conclusion.Value is not null;

            if (concluded)
                concludedAt ??= clock.UtcNow;

            // Settled once it has also planned - or once it cannot: conclude grounded nothing to plan from.
            if (concluded && (context.Planning is not { } planning || planning.Draft is not null || NothingToPlan(planning)))
                settledAt ??= clock.UtcNow;

            switch (observed.Phase)
            {
                case CodeFixJobPhase.Succeeded or CodeFixJobPhase.Failed:
                    return null;

                case CodeFixJobPhase.Missing when concluded:
                    return Concluded(context, null, jobName, "the Job was gone before its result could be read");

                case CodeFixJobPhase.Missing:
                    return Fall(j, "the Job disappeared before it concluded");
            }

            if (settledAt is null && concludedAt is { } c && clock.UtcNow - c > PlanGrace)
            {
                await DeleteQuietlyAsync(jobName).ConfigureAwait(false);
                return Concluded(context, null, jobName, $"the Job proposed no plan within {PlanGrace.TotalMinutes:F0} minutes of concluding");
            }

            if (settledAt is { } at && clock.UtcNow - at > FrameGrace)
            {
                // The answer is in; the frame is bookkeeping, and a Job that will not print it does
                // not get to hold a slot for its whole deadline.
                await DeleteQuietlyAsync(jobName).ConfigureAwait(false);
                return Concluded(context, null, jobName, "the Job did not report within a minute of concluding");
            }

            if (clock.UtcNow > deadline)
            {
                await DeleteQuietlyAsync(jobName).ConfigureAwait(false);
                return concluded
                    ? Concluded(context, null, jobName, "the Job outlived its deadline after concluding")
                    : Fall(j, $"the Job gave no answer within its {j.Deadline.TotalMinutes:F0}-minute deadline");
            }

            if (!concluded && poll % ResolveEveryPolls == 0)
            {
                var resolution = await executor.ResolveAsync(ct).ConfigureAwait(false);

                if (resolution.Effective != InvestigationExecutor.Job)
                {
                    await DeleteQuietlyAsync(jobName).ConfigureAwait(false);
                    return Fall(j, $"the executor was switched mid-run ({resolution.Explain()})");
                }
            }
        }
    }

    private static bool NothingToPlan(InvestigationRunner.JobPlanning planning) =>
        planning.Claimed is not null && planning.Grounded == 0;

    /// <summary>Turns the frame into how the loop ended.</summary>
    private JobLoopOutcome Collect(
        CodeFixParse<InvestigateResult> parsed,
        JobLoopContext context,
        InvestigationJobOptions j,
        string jobName,
        TimeSpan elapsed)
    {
        var result = parsed.Result;

        if (result is not null)
            RecordRun(context, result, jobName, elapsed);

        if (context.Conclusion.Value is not null)
            return Concluded(context, result, jobName, parsed.Ok ? null : $"its result could not be read: {parsed.Violation}");

        if (result is null)
            return Fall(j, $"the Job gave no readable answer: {parsed.Violation}");

        return result.Outcome switch
        {
            "no_conclusion" or "concluded" => Ended(result, TerminationReason.Stalled, "the Job ended without concluding"),
            "max_turns" => Ended(result, TerminationReason.StepBudgetExhausted, "the Job ran out of turns before concluding"),
            "budget_exhausted" => Ended(result, TerminationReason.CostBudgetExhausted, "the Job ran out of budget before concluding"),
            _ => Fall(j, $"the Job ended {result.Outcome}{(result.Error is { Length: > 0 } e ? $": {e}" : string.Empty)}"),
        };
    }

    private static JobLoopOutcome Concluded(JobLoopContext context, InvestigateResult? result, string jobName, string? note) => new()
    {
        Termination = TerminationReason.Concluded,
        ModelId = result?.Model,
        Turns = result?.Turns ?? 0,
        Error = note is null ? null : $"{jobName}: {note}",
        CodeRefs = result?.Source is { Cloned: true } ? result.CodeRefs : [],
        AnalysedRef = result?.Source?.AnalysedRef,
    };

    /// <summary>
    /// The incident's target with its controller filled in. An incident an alert opened names a
    /// pod and no owner, so its own workload key is the pod: the request and the source lookup
    /// both have to ask, or one of them names a workload nothing is mapped to.
    /// </summary>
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

    /// <summary>
    /// The workload's repository at its running image, when source access is on and the workload
    /// maps through <c>codeFix.repositories</c> to an allowed host. Anything missing means no source,
    /// never a failed investigation: the investigator still has every tool.
    /// </summary>
    private async Task<InvestigateSource?> SourceForAsync(TargetRef target, CodeFixOptions o, CancellationToken ct)
    {
        if (o.BindingFor(target.WorkloadKey) is not { } binding)
            return null;

        if (!Uri.TryCreate(binding.Url, UriKind.Absolute, out var url)
            || !o.AllowedRepositoryHosts.Contains(url.Host, StringComparer.OrdinalIgnoreCase))
        {
            logger.LogInformation(
                "Not giving the investigator {Workload}'s source: {Url} is not on an allowed host", target.WorkloadKey, binding.Url);
            return null;
        }

        string? image = null;

        try
        {
            (image, _) = await images.ReadAsync(target, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Could not read the running image of {Workload}", target.WorkloadKey);
        }

        // The runner derives the commit from the image tag (tags are commit shas) and falls back to
        // the default branch when it cannot; Hephaisto does not guess one here.
        return new InvestigateSource(binding.Url, binding.DefaultBranch, binding.Path ?? string.Empty, Ref: null, Image: image);
    }

    private static JobLoopOutcome Ended(InvestigateResult result, TerminationReason termination, string why) => new()
    {
        Termination = termination,
        ModelId = result.Model,
        Turns = result.Turns,
        Error = result.Error is { Length: > 0 } e ? $"{why}: {e}" : why,
    };

    /// <summary>
    /// A fallback, or - with <see cref="InvestigationJobOptions.FallbackToInProcess"/> off - the
    /// failure itself, so an operator who chose "Job or nothing" gets an escalation that says why.
    /// </summary>
    private JobLoopOutcome Fall(InvestigationJobOptions j, string reason)
    {
        logger.LogWarning("Investigator Job gave no answer: {Reason}", reason);

        LlmInstrumentation.InvestigationJobFallbacks.Add(1, new System.Diagnostics.TagList
        {
            { "reason", FallbackKind(reason) },
            { "fallback", j.FallbackToInProcess },
        });

        return j.FallbackToInProcess
            ? JobLoopOutcome.Fallback(reason)
            : new JobLoopOutcome { Termination = TerminationReason.Faulted, Error = reason };
    }

    /// <summary>
    /// The Job's model turns as one step, so the investigation's token and cost sums include them.
    /// </summary>
    /// <remarks>
    /// On a subscription the cost the SDK reports is notional - nothing is billed per token - and
    /// charging it to the global LLM budget would trip hourly caps sized for metered API spend, and
    /// with them the runaway latch. So a subscription run is recorded at $0 with its notional cost
    /// in the step's text; an API-key run is charged what it cost.
    /// </remarks>
    private static void RecordRun(JobLoopContext context, InvestigateResult result, string jobName, TimeSpan elapsed)
    {
        var charged = result.Billing == "api" ? result.CostUsd : 0m;

        context.Recorder.RecordLlmTurn(
            result.Model,
            result.InputTokens,
            result.OutputTokens,
            charged,
            (long)elapsed.TotalMilliseconds,
            result.Outcome is "concluded" or "no_conclusion" or "max_turns" or "budget_exhausted" ? null : result.Error ?? result.Outcome,
            $"-> Claude Code in Job {jobName}: {result.Turns} turn(s), {result.Outcome}, {result.Billing}"
                + (result.Billing == "subscription" ? $" (notional ${result.CostUsd:F4}, not charged)" : string.Empty));
    }

    /// <summary>The reason as a closed vocabulary, safe as a metric label.</summary>
    internal static string FallbackKind(string reason) => reason switch
    {
        _ when reason.StartsWith("not configured", StringComparison.Ordinal) => "not_configured",
        _ when reason.StartsWith("the Job was not started", StringComparison.Ordinal) => "launch_refused",
        _ when reason.Contains("disappeared", StringComparison.Ordinal) => "vanished",
        _ when reason.Contains("deadline", StringComparison.Ordinal) => "deadline",
        _ when reason.Contains("switched mid-run", StringComparison.Ordinal) => "switched",
        _ when reason.Contains("no readable answer", StringComparison.Ordinal) => "unreadable",
        _ when reason.Contains("rate_limited", StringComparison.Ordinal) => "rate_limited",
        _ when reason.Contains("no_credential", StringComparison.Ordinal) => "no_credential",
        _ => "failed",
    };

    private int LaunchesInTheLastHour()
    {
        var since = clock.UtcNow - TimeSpan.FromHours(1);

        while (_launches.TryPeek(out var oldest) && oldest < since)
            _launches.TryDequeue(out _);

        return _launches.Count;
    }

    private async Task DeleteQuietlyAsync(string jobName)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await launcher.DeleteAsync(jobName, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not delete investigator Job {Job}; its TTL will", jobName);
        }
    }
}
