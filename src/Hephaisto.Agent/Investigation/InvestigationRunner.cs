using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Hephaisto.Agent.Investigations.Jobs;
using Hephaisto.Agent.Llm;
using Hephaisto.Core.Abstractions;
using Hephaisto.Core.Domain;
using Hephaisto.Core.Investigations;
using Hephaisto.Core.Telemetry;

namespace Hephaisto.Agent.Investigations;

/// <summary>
/// Everything one pass of the loop produced. Inert: the caller persists it and the policy
/// engine judges it. Nothing here has executed anything.
/// </summary>
public sealed record InvestigationOutcome
{
    public required Investigation Investigation { get; init; }

    /// <summary>Untruncated tool output, to be saved alongside the steps.</summary>
    public required IReadOnlyList<EvidenceBlob> Blobs { get; init; }

    /// <summary>The plan, after grounding. Null when none was produced or it was rejected.</summary>
    public ActionPlan? Plan { get; init; }

    /// <summary>What phase 2 emitted before mapping, kept for the audit trail.</summary>
    public ActionPlanDraft? Draft { get; init; }

    public IReadOnlyList<GroundingRejection> Rejections { get; init; } = [];

    /// <summary>
    /// Set when this incident must go to a human. Null means the caller decides from the
    /// plan and the policy engine.
    /// </summary>
    public EscalationReason? Escalation { get; init; }
}

/// <summary>
/// The three-phase loop: investigate with read-only tools, verify the citations, then plan
/// with no tools at all.
/// </summary>
/// <remarks>
/// <para>
/// <b>The LLM never holds a mutating tool handle.</b> Phase 1's tools are read-only and every
/// one of them passes through <see cref="SafeToolDecorator"/>. Phase 2 is a separate model
/// call whose client has no function-invocation link in its chain and whose output is
/// constrained to a JSON schema over a closed <see cref="ActionType"/> vocabulary. Phase 3 -
/// which is not in this file, and whose absence here is the point - is pure C# over that
/// typed result.
/// </para>
/// <para>
/// So the worst a prompt injection in a log line can do is produce a <i>plan</i>. It then
/// meets a deterministic, default-deny policy engine. It cannot reach the Kubernetes API,
/// because at no point in this file does anything holding a Kubernetes write handle exist.
/// </para>
/// <para>
/// The split also sidesteps Gemini's historical "tools XOR responseSchema" restriction, which
/// is a convenient second reason for a decision that was already correct on security grounds.
/// </para>
/// </remarks>
public sealed class InvestigationRunner(
    IChatClientFactory clients,
    PromptComposer prompts,
    IEnumerable<AIFunction> clusterTools,
    IGrafanaToolProvider grafana,
    IGlobalLlmBudget globalBudget,
    Pipeline.InvestigationTracker tracker,
    IClock clock,
    IOptionsMonitor<LlmOptions> llmOptions,
    IOptionsMonitor<InvestigationOptions> options,
    ILogger<InvestigationRunner> logger,
    IInvestigationJobLoop? jobLoop = null)
{
    private static readonly JsonSerializerOptions PlanJson = new(JsonSerializerDefaults.Web);

    /// <summary>The model this runner investigates with, for callers that report on a run.</summary>
    public string ModelId => clients.InvestigationModelId;

    /// <param name="rollout">
    /// A rollout that preceded this incident, when one did. Passed in rather than read here on
    /// purpose: this runner is also constructed by <c>hephaisto-eval run</c> to replay a
    /// cassette, where there is no cluster to ask. A caller with a cluster supplies it; replay
    /// supplies null and the incident card simply goes without the line.
    /// </param>
    /// <param name="note">
    /// What people wrote about this alert name (#145), when they have. Passed in for the same
    /// reason as <paramref name="rollout"/>: replay has no database to read it from.
    /// </param>
    public async Task<InvestigationOutcome> RunAsync(
        Incident incident,
        CancellationToken ct,
        RolloutCorrelation? rollout = null,
        AlertNote? note = null)
    {
        ArgumentNullException.ThrowIfNull(incident);

        var opts = options.CurrentValue;
        var llm = llmOptions.CurrentValue;

        var investigation = new Investigation
        {
            IncidentId = incident.Id,
            ModelId = clients.InvestigationModelId,
            StartedAt = clock.UtcNow,
            Executor = InvestigationExecutors.InProcess,
        };

        var global = await globalBudget.CheckAsync(incident.Id, ct).ConfigureAwait(false);

        if (!global.Allowed)
        {
            // Nothing was spent, so no per-investigation budget was breached; Cancelled is
            // the honest reason. The escalation is what carries "we ran out of money", and
            // an incident that visibly escalated for budget is a legible outcome where
            // silence would not be.
            logger.LogWarning("Not investigating incident {IncidentId}: {Reason}", incident.Id, global.Reason);

            investigation.TerminationReason = TerminationReason.Cancelled;
            investigation.CompletedAt = clock.UtcNow;
            investigation.Error = global.Reason;

            return new InvestigationOutcome
            {
                Investigation = investigation,
                Blobs = [],
                Escalation = EscalationReason.BudgetExhausted,
            };
        }

        using var activity = LlmInstrumentation.Source.StartActivity(
            HephaistoTelemetry.Spans.Investigation,
            ActivityKind.Internal);

        activity?.SetTag("investigation.id", investigation.Id);
        activity?.SetTag("incident.id", incident.Id);
        activity?.SetTag("signal.kind", incident.Kind.ToString());
        activity?.SetTag("k8s.namespace", incident.Target.Namespace);
        activity?.SetTag("workload", incident.Target.WorkloadKey);
        activity?.SetTag("gen_ai.request.model", clients.InvestigationModelId);
        activity?.SetTag("budget.steps", llm.Investigation.MaxSteps);
        activity?.SetTag("budget.usd", llm.Investigation.MaxCostUsd);

        // The join key between the database and Tempo: an investigation row links straight to
        // its trace, and a trace links back to the row that explains it.
        investigation.TraceId = activity?.TraceId.ToString();

        var recorder = new InvestigationRecorder(
            investigation.Id,
            clock,
            opts.EvidenceBlobRetention,
            (rec, activity) => tracker.Report(
                incident.Id, rec.ToolCallCount, rec.TotalCostUsd, activity, rec.Steps));
        var budget = new InvestigationBudget(llm.Investigation, clock);
        var conclusion = new ConclusionHolder();

        var termination = TerminationReason.Faulted;
        string? error = null;
        int? jobTurns = null;
        JobLoopOutcome? jobResult = null;
        var jobPlanning = new JobPlanning();

        try
        {
            // v0.12.0 F5: the model loop may run in a Job. Everything around it - the tools, the
            // recorder, the conclusion holder, grounding and phase 2 - is this file's either way.
            var decision = jobLoop is null
                ? null
                : await jobLoop.DecideAsync(incident, ct).ConfigureAwait(false);

            JobLoopOutcome? job = null;

            if (decision is { UseJob: true })
            {
                activity?.SetTag("investigation.executor", decision.OnRunner ? InvestigationExecutors.Runner : InvestigationExecutors.Job);

                var tools = await BuildToolsAsync(
                    llm, new InvestigationBudget(jobLoop!.BudgetFor(llm.Investigation, decision), clock),
                    recorder, conclusion, incident, ct, forJob: true, planning: jobPlanning).ConfigureAwait(false);

                jobResult = job = await jobLoop.RunAsync(new JobLoopContext
                {
                    Incident = incident,
                    InvestigationId = investigation.Id,
                    SystemPrompt = prompts.ComposeInvestigationPrompt(incident, rollout: rollout, note: note),
                    OpeningMessage = opts.OpeningMessage,
                    Tools = tools,
                    Recorder = recorder,
                    Conclusion = conclusion,
                    Planning = jobPlanning,
                    Decision = decision,
                }, ct).ConfigureAwait(false);
            }
            else if (decision is not null && decision.Choice != Core.Investigations.ExecutorChoice.InProcessByMode)
            {
                logger.LogInformation(
                    "Investigating incident {IncidentId} in-process rather than in a Job: {Why}",
                    incident.Id, decision.Explanation);
            }

            if (job is { FellBack: false })
            {
                // A Job, or a session on the developer machine (v0.17.0): the same tools, the same grounding.
                investigation.Executor = job.Executor ?? InvestigationExecutors.Job;
                investigation.ModelId = job.ModelId ?? investigation.ModelId;
                termination = job.Termination;
                error = job.Error;
                jobTurns = job.Turns;
            }
            else
            {
                if (job is { FellBack: true })
                {
                    // A fresh budget: the Job's time must not be charged to the loop that replaces it.
                    investigation.Executor = InvestigationExecutors.JobFallback;
                    budget = new InvestigationBudget(llm.Investigation, clock);
                    logger.LogWarning(
                        "The investigator Job for incident {IncidentId} gave no answer ({Reason}); investigating in-process",
                        incident.Id, job.FallbackReason);
                }

                termination = await InvestigateAsync(
                    incident, opts, llm, recorder, budget, conclusion, rollout, note, ct).ConfigureAwait(false);
            }
        }
        catch (BudgetExhaustedException ex)
        {
            logger.LogInformation("Investigation {Id} stopped: {Message}", investigation.Id, ex.Message);
            termination = ex.Reason;
        }
        catch (OperationCanceledException) when (clock.UtcNow >= budget.Deadline)
        {
            termination = TerminationReason.WallClockExhausted;
        }
        catch (OperationCanceledException)
        {
            termination = TerminationReason.Cancelled;
        }
        catch (Exception ex)
        {
            // Recorded, not retried blindly. A loop that failed once on a malformed tool
            // schema will fail again on the next incident, and a silent retry turns one
            // visible defect into a doubled bill.
            logger.LogError(ex, "Investigation {Id} faulted", investigation.Id);
            termination = TerminationReason.Faulted;
            error = ex.Message;
        }

        var steps = recorder.Steps;

        investigation.TerminationReason = termination;
        investigation.Steps = [.. steps];
        investigation.StepsUsed = jobTurns ?? budget.Steps;
        investigation.ToolCallsUsed = recorder.ToolCallCount;
        investigation.InputTokens = recorder.TotalInputTokens;
        investigation.OutputTokens = recorder.TotalOutputTokens;
        investigation.CostUsd = recorder.TotalCostUsd;
        investigation.Error = error;

        activity?.SetTag("investigation.termination", termination.ToString());
        activity?.SetTag("investigation.steps", investigation.StepsUsed);
        activity?.SetTag("investigation.tool_calls", investigation.ToolCallsUsed);
        activity?.SetTag("investigation.cost_usd", investigation.CostUsd);

        // ---- grounding, between the phases ----

        // A Job's conclude grounded its findings already, and its plan cites their ids: keep those.
        var remote = jobResult is { FellBack: false };
        var claimed = remote && jobPlanning.Claimed is { } jobClaimed
            ? jobClaimed
            : conclusion.Value is { } request
                ? ConcludeMapper.ToFindings(request, investigation.Id, steps)
                : [];

        var grounding = GroundingVerifier.Verify(investigation.Id, steps, claimed);
        RecordRejections(grounding.Rejections);

        investigation.Findings = [.. grounding.Findings];

        if (jobResult is { FellBack: false, CodeRefs.Count: > 0 } withRefs && conclusion.Value is { } concluded)
        {
            AttachCodeRefs(investigation.Findings, concluded, withRefs);
        }
        investigation.Confidence = grounding.Findings.FirstOrDefault(f => f.IsPrimary)?.Confidence;

        activity?.SetTag("investigation.findings", grounding.Findings.Count);
        activity?.SetTag("grounding.rejected", grounding.Rejections.Count);

        investigation.CompletedAt = clock.UtcNow;

        var escalation = Escalate(termination, claimed, grounding, investigation, opts);

        if (escalation is not null || termination != TerminationReason.Concluded)
        {
            return new InvestigationOutcome
            {
                Investigation = investigation,
                Blobs = recorder.Blobs,
                Rejections = grounding.Rejections,
                Escalation = escalation,
            };
        }

        // ---- phase 2 ----

        // A Job investigation planned in the Job; the in-process model is never called for it.
        var (draft, plan, planRejections) = remote
            ? PlanFromJob(incident, investigation, grounding.Findings, jobPlanning.Draft)
            : await PlanAsync(
                incident, investigation, recorder, grounding.Findings, conclusion.Value?.Summary, opts, ct)
                .ConfigureAwait(false);

        var allRejections = planRejections.Count == 0
            ? grounding.Rejections
            : [.. grounding.Rejections, .. planRejections];

        investigation.Plan = plan;
        investigation.CostUsd = recorder.TotalCostUsd;
        investigation.InputTokens = recorder.TotalInputTokens;
        investigation.OutputTokens = recorder.TotalOutputTokens;
        investigation.Steps = [.. recorder.Steps];
        investigation.CompletedAt = clock.UtcNow;

        return new InvestigationOutcome
        {
            Investigation = investigation,
            Blobs = recorder.Blobs,
            Plan = plan,
            Draft = draft,
            Rejections = allRejections,
            Escalation = plan is null && draft is not null ? EscalationReason.GroundingRejected : null,
        };
    }

    // ------------------------------------------------------------------
    // Phase 1
    // ------------------------------------------------------------------

    private async Task<TerminationReason> InvestigateAsync(
        Incident incident,
        InvestigationOptions opts,
        LlmOptions llm,
        InvestigationRecorder recorder,
        InvestigationBudget budget,
        ConclusionHolder conclusion,
        RolloutCorrelation? rollout,
        AlertNote? note,
        CancellationToken ct)
    {
        var tools = await BuildToolsAsync(llm, budget, recorder, conclusion, incident, ct).ConfigureAwait(false);

        using var chat = clients.CreateInvestigationClient(budget, recorder, incident.Id);

        var chatOptions = new ChatOptions
        {
            Tools = [.. tools],
            ToolMode = ChatToolMode.Auto,
            Temperature = (float)llm.Temperature,
            MaxOutputTokens = llm.MaxOutputTokens,
            AllowMultipleToolCalls = true,
        };

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, prompts.ComposeInvestigationPrompt(incident, rollout: rollout, note: note)),
            new(ChatRole.User, opts.OpeningMessage),
        };

        // The wall-clock budget is enforced in two places: here, so a single very slow
        // provider call cannot outlive the deadline, and in EnsureCanStartStep, so a run
        // whose deadline passed between turns stops with the right reason rather than
        // starting one more.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(llm.Investigation.MaxWallClock);

        var idleTurns = 0;

        try
        {
            for (var turn = 0; turn < opts.MaxOuterTurns; turn++)
            {
                var toolCallsBefore = recorder.ToolCallCount;

                var response = await chat.GetResponseAsync(messages, chatOptions, deadline.Token)
                    .ConfigureAwait(false);

                messages.AddMessages(response);

                if (conclusion.Value is not null)
                {
                    return TerminationReason.Concluded;
                }

                // Counted from the recorder rather than by scanning the response, because
                // FunctionInvokingChatClient has already executed and folded away the tool calls
                // by the time we see it, and what it chooses to leave in Messages is an
                // implementation detail. The recorder saw every invocation.
                if (recorder.ToolCallCount > toolCallsBefore)
                {
                    idleTurns = 0;
                    continue;
                }

                if (++idleTurns >= llm.Investigation.MaxConsecutiveNoToolTurns)
                {
                    // Two turns of narration with no query and no conclusion. Nudging again
                    // costs a full turn's tokens to re-read the whole transcript and has already
                    // failed once.
                    logger.LogInformation(
                        "Investigation stalled after {Turns} turns with no tool call", idleTurns);

                    return TerminationReason.Stalled;
                }

                messages.Add(new ChatMessage(ChatRole.User, opts.StallNudge));
            }

            return TerminationReason.Stalled;
        }
        catch (BudgetExhaustedException ex)
            when (conclusion.Value is null && budget.TryGrantConcludingStep())
        {
            // The last word. Running out of budget is not a reason to throw away what was
            // already learned - and until this existed, it was exactly that. Every run that
            // survived the provider spent all twelve steps asking and had none left to
            // answer with, so it returned nothing.
            //
            // Tools are stripped to `conclude` alone rather than merely asking nicely for a
            // conclusion. On the reserved step the model gets one chance, and a model that
            // answers a "please conclude" by calling one more diagnostic tool would spend it
            // and leave the run exactly where it was.
            logger.LogInformation(
                "Investigation budget reached ({Reason}); spending the reserved step on a "
                + "conclusion rather than discarding the run.",
                ex.Reason);

            messages.Add(new ChatMessage(ChatRole.User, opts.FinalConclusionNudge));

            var concludeOnly = new ChatOptions
            {
                Tools = [.. tools.Where(t => t.Name == "conclude")],
                ToolMode = ChatToolMode.Auto,
                Temperature = (float)llm.Temperature,
                MaxOutputTokens = llm.MaxOutputTokens,
            };

            try
            {
                await chat.GetResponseAsync(messages, concludeOnly, deadline.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception finalEx)
            {
                // Never let the rescue attempt replace the real termination reason. The run
                // ended because its budget ran out; that this last call also failed is a
                // detail, and reporting it as the cause would hide the actual constraint.
                logger.LogWarning(
                    finalEx,
                    "The reserved concluding step failed. Reporting the original budget "
                    + "termination.");
            }

            return conclusion.Value is not null ? TerminationReason.Concluded : ex.Reason;
        }
    }

    private async Task<List<AIFunction>> BuildToolsAsync(
        LlmOptions llm,
        InvestigationBudget budget,
        InvestigationRecorder recorder,
        ConclusionHolder conclusion,
        Incident incident,
        CancellationToken ct,
        bool forJob = false,
        JobPlanning? planning = null)
    {
        var tools = new List<AIFunction>();

        // Kubernetes tools arrive from DI as plain AIFunctions. This layer deliberately knows
        // nothing about how they are implemented - it depends on the abstraction so that the
        // stream that owns them can change them freely.
        //
        // Not for an incident about another cluster (#131). They read the cluster the agent runs
        // in, and for another cluster's incident they would return a same-named workload's pods,
        // events and rollouts with nothing marking them as being from somewhere else. The model
        // is told so in the environment card; metrics and logs are central and stay.
        if (!incident.Target.IsForeignTo(prompts.AgentCluster))
        {
            tools.AddRange(SafeToolDecorator.WrapAll(
                clusterTools, "kubernetes", llm.Tools, budget, recorder));
        }

        var grafanaTools = await grafana.GetToolsAsync(ct).ConfigureAwait(false);

        if (grafanaTools.Count > 0)
        {
            tools.AddRange(SafeToolDecorator.WrapAll(
                grafanaTools, "grafana-mcp", llm.Tools, budget, recorder));
        }

        // Wrapped like everything else - the span, the argument redaction and the step record
        // are wanted here too - but deliberately with no budget. A run whose tool budget is
        // exhausted is told to conclude with what it has, and a `conclude` that the same
        // budget then refuses would leave it no way to say anything at all.
        tools.Add(new SafeToolDecorator(
            forJob
                ? CreateJobConcludeTool(
                    conclusion,
                    planning,
                    () => recorder.Steps,
                    recorder.InvestigationId,
                    (grounded, summary) => prompts.ComposePlanningPrompt(incident, grounded, summary))
                : CreateConcludeTool(conclusion),
            "internal", forJob ? JobConcludeLimits(llm.Tools) : llm.Tools, budget: null, recorder));

        if (forJob && planning is not null)
        {
            tools.Add(new SafeToolDecorator(CreateProposePlanTool(planning), "internal", llm.Tools, budget: null, recorder));
        }

        return tools;
    }

    /// <summary>
    /// The virtual <c>conclude</c> tool. Calling it reaches nothing: it writes into this
    /// run's own state and returns an acknowledgement.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The parameters are flat, and that is load-bearing.</b> Declaring this as
    /// <c>(ConcludeRequest request)</c> reads better in C# and generates a schema with one
    /// property called <c>request</c> wrapping the whole payload. Models do not reliably
    /// emit that wrapper: <c>gpt-oss:120b</c> sends <c>{"findings":[...],"summary":"..."}</c>
    /// on its first attempt <b>every time</b> - 10 of 10 published demo transcripts and every
    /// c12 replay - and the binder answers
    /// <c>"missing a value for the required parameter 'request'"</c>. The model then spends a
    /// turn reading the error and a second call getting it right, so the wrapper cost two
    /// steps and their tokens on every single investigation. See <c>docs/backlog.md</c> #86.
    /// </para>
    /// <para>
    /// <b>The binder still accepts the wrapper</b>, because a schema change cannot be
    /// verified against DeepSeek or Gemini here - both cost real money, and the local model
    /// is the only one this machine may drive. A model that wraps out of habit must not
    /// start failing to conclude on the strength of an untested assumption, so each parameter
    /// is looked up flat first and inside a <c>request</c> object second.
    /// <c>ConcludeToolTests</c> pins both shapes.
    /// </para>
    /// </remarks>
    internal static AIFunction CreateConcludeTool(ConclusionHolder holder) =>
        AIFunctionFactory.Create(
            (
                [System.ComponentModel.Description(
                    "One or more hypotheses. Exactly one must have primary set to true.")]
                List<FindingDraft>? findings,
                [System.ComponentModel.Description(
                    "A short paragraph an on-call engineer can read in ten seconds and act on.")]
                string? summary,
                [System.ComponentModel.Description(
                    "Your confidence in the primary finding, 0.0 to 1.0. Be calibrated; this is "
                    + "scored against human feedback.")]
                double confidence) =>
            {
                holder.Value = new ConcludeRequest
                {
                    Findings = findings ?? [],
                    Summary = summary ?? string.Empty,
                    Confidence = confidence,
                };

                return "Conclusion recorded. Your citations are now checked against what the tools "
                    + "actually returned; any that do not match are discarded. Stop here.";
            },
            new AIFunctionFactoryOptions
            {
                Name = "conclude",
                Description =
                    "Ends the investigation and records your findings. Call this when you have "
                    + "enough to state a cause, or enough to be sure you cannot. Do not simply "
                    + "stop talking.",
                ConfigureParameterBinding = _ => new AIFunctionFactoryOptions.ParameterBindingOptions
                {
                    BindParameter = BindConcludeParameter,
                },
            });

    /// <summary>
    /// The <c>conclude</c> a Job sees (v0.12.0 F5): the same, plus <c>code_refs</c> - where in the
    /// running revision's source each finding points. A separate function, so the in-process tool's
    /// schema, and with it every cassette's prompt fingerprint, does not change.
    /// </summary>
    /// <remarks>
    /// The references are not kept from here. The investigator's runner reads them off this call,
    /// keeps only those whose file and line exist in its checkout, and reports those; the runner
    /// here attaches the reported ones. Recorded in the step's arguments either way.
    /// </remarks>
    internal static AIFunction CreateJobConcludeTool(
        ConclusionHolder holder,
        JobPlanning? planning = null,
        Func<IReadOnlyList<InvestigationStep>>? steps = null,
        Guid investigationId = default,
        Func<IReadOnlyList<Finding>, string?, string>? planningPrompt = null) =>
        AIFunctionFactory.Create(
            (
                [System.ComponentModel.Description(
                    "One or more hypotheses. Exactly one must have primary set to true.")]
                List<FindingDraft>? findings,
                [System.ComponentModel.Description(
                    "A short paragraph an on-call engineer can read in ten seconds and act on.")]
                string? summary,
                [System.ComponentModel.Description(
                    "Your confidence in the primary finding, 0.0 to 1.0. Be calibrated; this is "
                    + "scored against human feedback.")]
                double confidence,
                [System.ComponentModel.Description(
                    "Optional, only when you read the workload's source: where each finding points in "
                    + "it. finding is the index into findings; path is relative to the repository "
                    + "root. These are pointers for a human and a code fix, never evidence - cite "
                    + "tool steps as evidence.")]
                List<CodeRefDraft>? code_refs) =>
            {
                var request = new ConcludeRequest
                {
                    Findings = findings ?? [],
                    Summary = summary ?? string.Empty,
                    Confidence = confidence,
                };

                holder.Value = request;

                if (planning is null || steps is null || planningPrompt is null)
                {
                    return "Conclusion recorded. Your citations are now checked against what the tools "
                        + "actually returned; any that do not match are discarded. Stop here.";
                }

                // Grounded now rather than after the Job ends, so phase 2 can run in the Job against
                // the findings that survive - and never in-process (v0.12.0). The runner keeps these
                // same Finding objects, so the ids the plan cites are the ids it grounds against.
                var recorded = steps();
                var claimed = ConcludeMapper.ToFindings(request, investigationId, recorded);
                var grounded = GroundingVerifier.Verify(investigationId, recorded, claimed);

                planning.Grounded = grounded.Findings.Count;
                planning.Claimed = claimed;

                if (grounded.Findings.Count == 0)
                {
                    return "Conclusion recorded, but none of your findings survived grounding: no "
                        + "excerpt you cited appears in the tool result it names. There is nothing to "
                        + "plan from. Stop here.";
                }

                return string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"Conclusion recorded. {grounded.Findings.Count} finding(s) survived grounding. ")
                    + "Now decide whether anything should be done in the cluster, and call "
                    + "propose_plan exactly once. Cite findings by the ids below. If nothing in the "
                    + "cluster should change, set no_action_required and give no actions. Then stop. "
                    + "Where the notes below say you have no tools and must answer in JSON: here your "
                    + "answer is the propose_plan call, with the fields they describe, and no other "
                    + "tool is served any more."
                    + Environment.NewLine + Environment.NewLine
                    + planningPrompt(grounded.Findings, request.Summary);
            },
            new AIFunctionFactoryOptions
            {
                Name = "conclude",
                Description =
                    "Ends the investigation and records your findings. Call this when you have "
                    + "enough to state a cause, or enough to be sure you cannot. Do not simply "
                    + "stop talking.",
                ConfigureParameterBinding = _ => new AIFunctionFactoryOptions.ParameterBindingOptions
                {
                    BindParameter = BindConcludeParameter,
                },
            });

    /// <summary>
    /// A Job's phase 2 (v0.12.0): the plan its model proposes from the findings conclude grounded.
    /// Recording only - the runner grounds it against those findings and the policy engine judges it,
    /// exactly as it does a plan from the in-process planner.
    /// </summary>
    internal const string ProposePlanToolName = "propose_plan";

    /// <summary>
    /// A Job's conclude answers with the whole planning prompt, finding ids included. Digested at
    /// the tools' 8 KiB it would lose exactly the ids the plan has to cite.
    /// </summary>
    private static SafeToolOptions JobConcludeLimits(SafeToolOptions tools) => new()
    {
        Timeout = tools.Timeout,
        MaxResultBytes = Math.Max(tools.MaxResultBytes, 64 * 1024),
        Verbatim = true,
        MaxRawBytes = tools.MaxRawBytes,
        MaxQueryRange = tools.MaxQueryRange,
        RequireTimeRange = tools.RequireTimeRange,
        RedactedArgumentNames = tools.RedactedArgumentNames,
    };

    internal static AIFunction CreateProposePlanTool(JobPlanning planning) =>
        AIFunctionFactory.Create(
            (
                [System.ComponentModel.Description(
                    "One or two sentences: what should happen, or why nothing in the cluster should.")]
                string? summary,
                [System.ComponentModel.Description(
                    "True when no cluster action would help - a code bug, a dependency outside the "
                    + "cluster, or not enough evidence. Then give no actions.")]
                bool no_action_required,
                [System.ComponentModel.Description(
                    "Cluster actions, only when one would help. Each cites evidence_finding_ids from "
                    + "the findings conclude returned, and names the namespace, kind and name it acts on.")]
                List<ActionDraft>? actions) =>
            {
                if (planning.Claimed is null)
                {
                    return "REFUSED: call conclude first; a plan is made from the findings it grounds.";
                }

                if (planning.Draft is not null)
                {
                    return "REFUSED: a plan is already recorded. Stop here.";
                }

                planning.Draft = new ActionPlanDraft
                {
                    Summary = summary ?? string.Empty,
                    NoActionRequired = no_action_required,
                    Actions = actions ?? [],
                };

                return "Plan recorded. It is checked against the grounded findings and judged by the "
                    + "policy engine; you execute nothing. Stop here.";
            },
            new AIFunctionFactoryOptions
            {
                Name = ProposePlanToolName,
                Description =
                    "After conclude: propose what, if anything, should be done in the cluster. Call "
                    + "it once. Nothing you propose is executed by you.",
                ConfigureParameterBinding = _ => new AIFunctionFactoryOptions.ParameterBindingOptions
                {
                    BindParameter = BindConcludeParameter,
                },
            });

    /// <summary>
    /// Attaches the Job's confirmed code references to the findings that survived grounding. A
    /// reference names a finding by its index in the conclude call; it is matched to the grounded
    /// finding with that hypothesis, and dropped with its finding.
    /// </summary>
    private static void AttachCodeRefs(
        IReadOnlyList<Finding> grounded, ConcludeRequest concluded, JobLoopOutcome job)
    {
        var drafts = concluded.Findings ?? [];

        foreach (var reference in job.CodeRefs)
        {
            if (reference.Finding < 0 || reference.Finding >= drafts.Count || drafts[reference.Finding] is not { } draft)
                continue;

            var finding = grounded.FirstOrDefault(f =>
                string.Equals(f.Hypothesis, draft.Hypothesis ?? string.Empty, StringComparison.Ordinal));

            finding?.CodeRefs.Add(new CodeRef
            {
                Repository = job.Repository ?? string.Empty,
                Ref = job.AnalysedRef,
                Path = reference.Path,
                Line = reference.Line,
                EndLine = reference.EndLine,
                Note = reference.Note,
            });
        }
    }

    /// <summary>
    /// Reads one <c>conclude</c> parameter out of whatever shape the model sent.
    /// </summary>
    /// <remarks>
    /// Flat first, then the <c>request</c> wrapper. A parameter present in neither binds to
    /// its default rather than throwing: a conclusion that named findings and forgot the
    /// summary is worth grounding, and <see cref="GroundingVerifier"/> is what decides
    /// whether it survives. Refusing it here would turn one missing field into a whole
    /// investigation with no findings at all.
    /// </remarks>
    private static object? BindConcludeParameter(
        System.Reflection.ParameterInfo parameter, AIFunctionArguments arguments)
    {
        var name = parameter.Name!;

        if (arguments.TryGetValue(name, out var flat) && Convert(flat, parameter.ParameterType) is { } bound)
        {
            return bound;
        }

        if (arguments.TryGetValue("request", out var wrapper)
            && wrapper is JsonElement { ValueKind: JsonValueKind.Object } element
            && element.TryGetProperty(name, out var inner)
            && Convert(inner, parameter.ParameterType) is { } wrapped)
        {
            return wrapped;
        }

        return parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType) : null;
    }

    private static object? Convert(object? value, Type target)
    {
        try
        {
            return value switch
            {
                null => null,
                JsonElement { ValueKind: JsonValueKind.Null } => null,
                JsonElement element => element.Deserialize(target, ConcludeJson),
                _ when target.IsInstanceOfType(value) => value,
                _ => JsonSerializer.SerializeToElement(value, ConcludeJson).Deserialize(target, ConcludeJson),
            };
        }
        catch (JsonException)
        {
            // A malformed field is not a malformed conclusion. Binding it to null lets the
            // rest of the call through to grounding, which reports what actually survived.
            return null;
        }
    }

    private static readonly JsonSerializerOptions ConcludeJson =
        new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

    // ------------------------------------------------------------------
    // Phase 2
    // ------------------------------------------------------------------

    private async Task<(ActionPlanDraft? Draft, ActionPlan? Plan, IReadOnlyList<GroundingRejection> Rejections)>
        PlanAsync(
            Incident incident,
            Investigation investigation,
            InvestigationRecorder recorder,
            IReadOnlyList<Finding> findings,
            string? summary,
            InvestigationOptions opts,
            CancellationToken ct)
    {
        using var activity = LlmInstrumentation.Source.StartActivity(
            HephaistoTelemetry.Spans.Plan,
            ActivityKind.Internal);

        activity?.SetTag("investigation.id", investigation.Id);
        activity?.SetTag("gen_ai.request.model", clients.PlanningModelId);

        var planBudget = new InvestigationBudget(
            new InvestigationBudgetOptions
            {
                MaxSteps = 2,
                MaxToolCalls = 0,
                MaxWallClock = opts.PlanningTimeout,
                MaxInputTokens = opts.PlanningMaxInputTokens,
                MaxCostUsd = opts.PlanningCostUsd,
            },
            clock);

        try
        {
            using var chat = clients.CreatePlanningClient(planBudget, recorder, incident.Id);

            // Derived from the CLR type either way, so the schema the model is shown and the
            // schema the response is parsed against cannot drift apart.
            var schema = ChatResponseFormat.ForJsonSchema<ActionPlanDraft>(PlanJson);
            var carrySchemaInPrompt =
                llmOptions.CurrentValue.PlanningStructuredOutput == StructuredOutputMode.JsonObject;

            var chatOptions = new ChatOptions
            {
                // No Tools, and the client has no function-invocation link anyway. Two
                // independent reasons phase 2 cannot call anything, because one of them is a
                // property of a config object that somebody could edit by accident.
                ResponseFormat = carrySchemaInPrompt ? ChatResponseFormat.Json : schema,
                Temperature = 0f,
            };

            // A provider that cannot enforce a schema is told the shape instead. Weaker, and
            // deliberately so: the reply is still parsed leniently, still grounded against the
            // findings, and still stripped of any action missing a target, so a model that
            // ignores the shape produces no plan rather than a wrong one.
            var instruction = carrySchemaInPrompt
                ? "Decide whether anything should be done. Respond only with JSON conforming "
                    + $"exactly to this JSON Schema:{Environment.NewLine}{Environment.NewLine}{schema.Schema}"
                : "Decide whether anything should be done. Respond only with the JSON structure.";

            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, prompts.ComposePlanningPrompt(incident, findings, summary)),
                new(ChatRole.User, instruction),
            };

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(opts.PlanningTimeout);

            var response = await chat.GetResponseAsync(messages, chatOptions, deadline.Token)
                .ConfigureAwait(false);

            var draft = Deserialise(response.Text);

            if (draft is null)
            {
                logger.LogWarning("Planning produced no parseable plan for investigation {Id}", investigation.Id);
                activity?.SetStatus(ActivityStatusCode.Error, "unparseable plan");

                return (null, null, []);
            }

            return Judge(draft, incident, investigation, findings, activity);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || ct.IsCancellationRequested)
        {
            // A failed plan is not a failed investigation. The findings are grounded and
            // worth showing to a human regardless of whether a plan came out of them.
            logger.LogError(ex, "Planning failed for investigation {Id}", investigation.Id);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);

            return (null, null, []);
        }
    }

    /// <summary>
    /// A Job's plan, from its propose_plan call. No model call: the Job's model made it, against the
    /// findings its conclude grounded. None proposed is no plan - a diagnosis for a human.
    /// </summary>
    private (ActionPlanDraft? Draft, ActionPlan? Plan, IReadOnlyList<GroundingRejection> Rejections)
        PlanFromJob(Incident incident, Investigation investigation, IReadOnlyList<Finding> findings, ActionPlanDraft? draft)
    {
        using var activity = LlmInstrumentation.Source.StartActivity(HephaistoTelemetry.Spans.Plan, ActivityKind.Internal);

        activity?.SetTag("investigation.id", investigation.Id);
        activity?.SetTag("investigation.executor", InvestigationExecutors.Job);

        if (draft is null)
        {
            logger.LogInformation("The investigator Job proposed no plan for investigation {Id}", investigation.Id);
            return (null, null, []);
        }

        return Judge(draft, incident, investigation, findings, activity);
    }

    /// <summary>
    /// A proposed plan, grounded against the findings and mapped to the domain - the same for the
    /// in-process planner's reply and a Job's propose_plan.
    /// </summary>
    private (ActionPlanDraft? Draft, ActionPlan? Plan, IReadOnlyList<GroundingRejection> Rejections) Judge(
        ActionPlanDraft draft,
        Incident incident,
        Investigation investigation,
        IReadOnlyList<Finding> findings,
        Activity? activity)
    {
        var verdict = GroundingVerifier.VerifyPlan(draft, findings);
        RecordRejections(verdict.Rejections);

        if (!verdict.Accepted)
        {
            // Whole-plan rejection, not per-action. An action justified by a finding that
            // turned out to be invented says this investigation's reasoning is not
            // trustworthy, and the right response is a human, not a tidied-up plan.
            logger.LogWarning(
                "Plan for investigation {Id} rejected: {Reasons}",
                investigation.Id,
                string.Join("; ", verdict.Rejections.Select(r => r.Detail)));

            activity?.SetStatus(ActivityStatusCode.Error, "grounding rejected");

            return (draft, null, verdict.Rejections);
        }

        var plan = ActionPlanDraftMapper.TryToDomain(draft, investigation.Id, incident.Id, clock.UtcNow, incident.Target);

        // TryToDomain drops actions the model gave no usable target. Say so: an action
        // that silently vanishes between the model proposing it and a human reading the
        // plan is indistinguishable from one that was never proposed.
        var dropped = draft.Actions.Count - plan.Actions.Count;
        if (dropped > 0)
        {
            logger.LogWarning(
                "Dropped {Dropped} of {Total} proposed actions for investigation {Id}: "
                + "the model gave no namespace, kind or name.",
                dropped, draft.Actions.Count, investigation.Id);
        }

        activity?.SetTag("plan.actions_dropped", dropped);
        activity?.SetTag("plan.action_count", plan.Actions.Count);
        activity?.SetTag(
            "plan.max_risk",
            plan.Actions.Count == 0 ? "none" : plan.Actions.Max(a => a.Risk).ToString());
        activity?.SetTag("plan.no_action_required", plan.NoActionRequired);

        return (draft, plan, verdict.Rejections);
    }

    /// <summary>
    /// Gemini honours the response schema, but a fenced code block still turns up
    /// occasionally - usually when the model also decided to explain itself. Stripping it is
    /// two lines; not stripping it throws away an entire investigation's work.
    /// </summary>
    public static ActionPlanDraft? Deserialise(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var json = text.Trim();

        if (json.StartsWith("```", StringComparison.Ordinal))
        {
            var start = json.IndexOf('\n');
            var end = json.LastIndexOf("```", StringComparison.Ordinal);

            if (start > 0 && end > start)
            {
                json = json[(start + 1)..end].Trim();
            }
        }

        try
        {
            return JsonSerializer.Deserialize<ActionPlanDraft>(json, PlanJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------

    /// <summary>
    /// Maps how the loop ended onto whether a human is needed.
    /// </summary>
    /// <remarks>
    /// <b>A budget hit escalates; it never resolves.</b> Running out of steps, time or money
    /// is not a green light - it is the agent being interrupted mid-thought, and whatever it
    /// had reached at that moment was not what it considered its answer. Treating an
    /// exhausted budget as a conclusion is how an agent ends up acting on half an
    /// investigation.
    /// </remarks>
    private static EscalationReason? Escalate(
        TerminationReason termination,
        IReadOnlyList<Finding> claimed,
        GroundingResult grounding,
        Investigation investigation,
        InvestigationOptions opts) => termination switch
        {
            TerminationReason.StepBudgetExhausted
                or TerminationReason.ToolCallBudgetExhausted
                or TerminationReason.WallClockExhausted
                or TerminationReason.TokenBudgetExhausted
                or TerminationReason.CostBudgetExhausted => EscalationReason.BudgetExhausted,

            TerminationReason.Faulted => EscalationReason.InvestigationFailed,

            TerminationReason.Stalled or TerminationReason.Cancelled => EscalationReason.NoPlanProduced,

            // Concluded, but every citation failed: the model reported a cause it cannot
            // show. That is the case the whole grounding mechanism exists for, and it is
            // worth a human's attention rather than a quiet "no findings".
            _ when claimed.Count > 0 && !grounding.HasGroundedFindings => EscalationReason.GroundingRejected,

            _ when grounding.Findings.Count == 0 => EscalationReason.NoPlanProduced,

            _ when investigation.Confidence < opts.MinConfidenceForPlan => EscalationReason.LowConfidence,

            _ => null,
        };

    private void RecordRejections(IReadOnlyList<GroundingRejection> rejections)
    {
        foreach (var rejection in rejections)
        {
            // Counted by InvestigationCoordinator, once, with the rest of the outcome (#15).
            // The detail was in no log line (#160): an investigation ended GroundingRejected and
            // the only way to learn which citation failed, and why, was to re-run it.
            logger.LogWarning("Grounding rejected ({Reason}): {Detail}", rejection.Reason, rejection.Detail);
        }
    }

    /// <summary>
    /// A class rather than a captured local so the write from inside the tool invocation is
    /// visible to the loop: <c>FunctionInvokingChatClient</c> may invoke tools on a different
    /// thread, and it may invoke several concurrently.
    /// </summary>
    public sealed class ConclusionHolder
    {
        private ConcludeRequest? _value;

        public ConcludeRequest? Value
        {
            get => Volatile.Read(ref _value);
            set => Volatile.Write(ref _value, value);
        }
    }

    /// <summary>
    /// What a Job's conclude grounded and what its propose_plan proposed. Phase 2 of a Job
    /// investigation happens in the Job, against the findings grounded here - so the ids the
    /// Job's model cites are the ids of the findings the runner keeps.
    /// </summary>
    public sealed class JobPlanning
    {
        private List<Finding>? _claimed;
        private ActionPlanDraft? _draft;
        private int _grounded;

        /// <summary>How many of <see cref="Claimed"/> survived grounding at conclude; set before it.</summary>
        public int Grounded
        {
            get => Volatile.Read(ref _grounded);
            set => Volatile.Write(ref _grounded, value);
        }

        public List<Finding>? Claimed
        {
            get => Volatile.Read(ref _claimed);
            set => Volatile.Write(ref _claimed, value);
        }

        public ActionPlanDraft? Draft
        {
            get => Volatile.Read(ref _draft);
            set => Volatile.Write(ref _draft, value);
        }
    }
}
