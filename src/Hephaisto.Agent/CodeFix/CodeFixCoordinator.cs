using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Hephaisto.Agent.CodeFix.Contract;
using Hephaisto.Agent.Llm;
using Hephaisto.Agent.Observability;
using Hephaisto.Agent.Options;
using Hephaisto.Agent.Persistence;
using Hephaisto.Agent.Persistence.Repositories;
using Hephaisto.Core;
using Hephaisto.Core.Abstractions;
using Hephaisto.Core.CodeFix;
using Hephaisto.Core.Domain;
using Hephaisto.Core.Notifications;
using Hephaisto.Core.Telemetry;

namespace Hephaisto.Agent.CodeFix;

/// <summary>How a human's decision on a plan came out.</summary>
public enum CodeFixDecisionOutcome
{
    Done = 0,
    NotFound = 1,

    /// <summary>The attempt is not waiting on a decision (already decided, still planning, finished).</summary>
    Conflict = 2,

    /// <summary>The actor may not decide: a machine identity, or unauthenticated approval where Pr needs a login.</summary>
    Forbidden = 3,

    /// <summary>The effective code-fix mode is not Pr, or the kill switch is engaged.</summary>
    ModeRefused = 4,
}

/// <summary>
/// Why the door stayed shut, for a caller that has to say so in words of its own. The console
/// shows <see cref="CodeFixDecisionResult.Message"/>, which names arms and switches; an issue
/// anybody can read is told one sentence per cause instead (<c>IssueComments.Refused</c>).
/// </summary>
public enum CodeFixRefusal
{
    None = 0,

    /// <summary>The actor may not decide: a machine identity, or an approval nobody authenticated.</summary>
    ActorForbidden = 1,

    NotFound = 2,

    /// <summary>The attempt is not waiting for an answer: decided already, expired, cancelled.</summary>
    NotWaiting = 3,

    /// <summary>
    /// The code-fix mode itself is below Pr. <see cref="CodeFixDecisionResult.Mode"/> is what its
    /// arms say - Plan or Off.
    /// </summary>
    ModeBelowPr = 4,

    /// <summary>The mode would be Pr, and the agent's emergency stop is engaged.</summary>
    EmergencyStop = 5,

    /// <summary>The mode would be Pr, and the agent's kill switch holds it down another way: the runaway latch, an unreadable arm.</summary>
    KillSwitch = 6,

    /// <summary>The plan needs a change in a second repository first, which a person makes.</summary>
    NeedsSecondRepository = 7,

    /// <summary>The issue was taken back between the pass that read it and this decision.</summary>
    SubjectTakenBack = 8,

    /// <summary><c>/replan</c>: a Job is running for the issue. There is nothing to plan again yet.</summary>
    JobRunning = 9,

    /// <summary><c>/replan</c>: a pull request was opened. The work is reviewed there.</summary>
    PullRequestOpen = 10,

    /// <summary><c>/replan</c>: the work item has had <see cref="WorkItem.MaxAttempts"/> attempts.</summary>
    TooManyAttempts = 11,
}

/// <summary>An issue's title and text as GitHub has them now: what a replan replaces the snapshot with.</summary>
public sealed record IssueText(string Title, string? Body);

/// <param name="Refusal">Why, when <paramref name="Outcome"/> is not <see cref="CodeFixDecisionOutcome.Done"/>.</param>
/// <param name="Mode">For <see cref="CodeFixRefusal.ModeBelowPr"/>: the mode the code-fix arms declare.</param>
public sealed record CodeFixDecisionResult(
    CodeFixDecisionOutcome Outcome,
    string Message,
    CodeFixAttempt? Attempt = null,
    CodeFixRefusal Refusal = CodeFixRefusal.None,
    CodeFixMode? Mode = null);

/// <summary>
/// What asking about a work item came to. Neither: there is no such work item. An attempt and
/// no verdict: it already has one, and was not judged again. A verdict and no attempt: not now,
/// for the verdict's reasons. Both: a plan was started.
/// </summary>
public sealed record WorkItemEvaluation(CodeFixVerdict? Verdict, CodeFixAttempt? Attempt);

/// <summary>
/// What an attempt is for: an incident, or a piece of work somebody handed over. Exactly one.
/// </summary>
/// <remarks>
/// Everything after the decision to start is the same for both - the Job, the result, the cost,
/// the cancel - and what differs is who is told and what a row is filed under. That difference is
/// this type, so the paths below ask it instead of each asking "is there an incident".
/// </remarks>
public sealed record CodeFixSubject
{
    private CodeFixSubject(Incident? incident, WorkItem? workItem)
    {
        Incident = incident;
        WorkItem = workItem;
    }

    public Incident? Incident { get; }

    public WorkItem? WorkItem { get; }

    public Guid? IncidentId => Incident?.Id;

    public Guid? WorkItemId => WorkItem?.Id;

    /// <summary><c>owner/repo#12</c> for a work item; null for an incident.</summary>
    public string? Issue => WorkItem is { } w ? $"{w.Repository}#{w.Number}" : null;

    public static CodeFixSubject Of(Incident incident)
    {
        ArgumentNullException.ThrowIfNull(incident);
        return new(incident, null);
    }

    public static CodeFixSubject Of(WorkItem workItem)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        return new(null, workItem);
    }
}

/// <summary>
/// Joins the code-fix stage to the database, the kill switch and the runner on the developer machine
/// (rc25: a plan and an implementation are runner tasks, no longer coder Jobs). Everything that
/// changes a <see cref="CodeFixAttempt"/> goes through here.
/// </summary>
/// <remarks>
/// <para>
/// <b>Evaluation always leaves a record; a Job only when eligible.</b> Every escalation is judged and
/// the verdict audited as <c>codefix.evaluated</c>, including "would have started, but the mode is
/// Off" - the same honesty as the would-have panel, and what lets an operator decide to turn the mode
/// on from evidence rather than hope.
/// </para>
/// <para>
/// <b>Nothing here can fail an investigation.</b> The stage runs after the investigation has
/// committed, and every exit path is caught: a broken coder must never cost a diagnosis.
/// </para>
/// </remarks>
public sealed class CodeFixCoordinator(
    HephaistoDbContext db,
    IAuditRepository audit,
    ICodeFixSwitch codeFixSwitch,
    Agents.RunnerTasks tasks,
    IWorkloadImageReader images,
    CodeFixRequestBuilder requests,
    CodeFixStateMachine machine,
    CodeFixNotifier notifier,
    CodeFixMetrics metrics,
    IGlobalLlmBudget globalBudget,
    IGrafanaAnnotator annotator,
    IOptionsMonitor<CodeFixOptions> options,
    IOptionsMonitor<IngestOptions> ingest,
    IClock clock,
    ILogger<CodeFixCoordinator> logger)
{
    public const string AuditEvaluated = "codefix.evaluated";
    public const string AuditRequested = "codefix.requested";
    public const string AuditLaunched = "codefix.launched";
    public const string AuditPlanReady = "codefix.plan_ready";
    public const string AuditApproved = "codefix.approved";
    public const string AuditDenied = "codefix.denied";
    public const string AuditPrOpened = "codefix.pr_opened";
    public const string AuditFailed = "codefix.failed";
    public const string AuditExpired = "codefix.expired";
    public const string AuditCancelled = "codefix.cancelled";

    /// <summary>A person asked for a work item to be planned again. No incident id; the row names the work item and the attempt it follows.</summary>
    public const string AuditReplanRequested = "codefix.replan_requested";

    private const string SubjectGone = "the incident or work item this attempt is for no longer exists";

    /// <summary>
    /// How long an approved attempt may be without its implementing Job before that is a
    /// failure. Creating a Job is two calls to the API server; the watcher's own patience with
    /// an attempt that never got its plan Job is the same two minutes.
    /// </summary>
    public static readonly TimeSpan LaunchGrace = TimeSpan.FromMinutes(2);

    /// <summary>
    /// After an escalation has committed. Never throws: the investigation this follows is already
    /// safe, and a code-fix problem must stay a code-fix problem.
    /// </summary>
    public async Task<CodeFixVerdict?> EvaluateAsync(Incident incident, Investigation? investigation, CancellationToken ct)
    {
        try
        {
            return (await EvaluateCoreAsync(incident, investigation, IncidentStateMachine.SystemActor, false, ct)
                .ConfigureAwait(false)).Verdict;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Code-fix evaluation of incident {IncidentId} failed; the investigation is unaffected.", incident.Id);
            return null;
        }
    }

    /// <summary>
    /// The manual door: a human asks for a code fix on an escalated incident. Their judgement replaces
    /// the model's on category and confidence; nothing else relaxes.
    /// </summary>
    public async Task<(CodeFixVerdict? Verdict, CodeFixAttempt? Attempt, string? Refusal)> RequestAsync(
        Guid incidentId, string actor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(actor) || IncidentStateMachine.IsForbiddenGranter(actor)
            || actor.Trim().StartsWith("hephaisto/", StringComparison.OrdinalIgnoreCase))
        {
            return (null, null, $"'{actor}' may not request a code fix; that is a human act.");
        }

        var incident = await db.Incidents
            .Include(i => i.CodeFixAttempts)
            .FirstOrDefaultAsync(i => i.Id == incidentId, ct)
            .ConfigureAwait(false);

        if (incident is null)
            return (null, null, "no such incident");

        var investigation = await LatestInvestigationAsync(incident.Id, ct).ConfigureAwait(false);
        var (verdict, attempt) = await EvaluateCoreAsync(incident, investigation, actor.Trim(), true, ct).ConfigureAwait(false);

        return (verdict, attempt, verdict.Eligible ? null : verdict.Describe());
    }

    private async Task<(CodeFixVerdict Verdict, CodeFixAttempt? Attempt)> EvaluateCoreAsync(
        Incident incident, Investigation? investigation, string actor, bool requestedByHuman, CancellationToken ct)
    {
        using var span = HephaistoMetrics.ActivitySource.StartActivity(HephaistoTelemetry.Spans.CodeFixEvaluate);
        span?.SetTag("incident.id", incident.Id);

        var o = options.CurrentValue;
        var mode = await codeFixSwitch.ResolveAsync(ct).ConfigureAwait(false);
        var target = await images.ResolveWorkloadAsync(incident.Target, ct).ConfigureAwait(false);
        var workload = target.WorkloadKey;
        var binding = o.BindingFor(workload);
        var now = clock.UtcNow;
        var dayAgo = now.AddDays(-1);

        var primary = investigation?.Findings.FirstOrDefault(f => f.IsPrimary);
        var ns = incident.Target.Namespace;

        var candidate = new CodeFixCandidate
        {
            State = incident.State,
            EscalationReason = incident.EscalationReason,
            Kind = incident.Kind,
            SelfSignal = incident.EscalationReason == EscalationReason.SelfSignal
                || ingest.CurrentValue.SelfNamespaces.Contains(ns),
            Termination = investigation?.TerminationReason,
            WorkloadKey = workload,
            PrimaryCategory = primary?.Category,
            PrimaryConfidence = primary?.Confidence,
            GroundedEvidenceCount = primary?.Evidence.Count ?? 0,
            Binding = binding,
            RequestedByHuman = requestedByHuman,
        };

        var open = CodeFixStates.Open.ToArray();
        var running = CodeFixStates.Running.ToArray();

        var facts = new CodeFixFacts
        {
            Mode = mode.Declared,
            AgentMode = mode.AgentMode,
            EmergencyStop = mode.EmergencyStop,
            RunawayLatched = mode.RunawayLatched || mode.AgentArmFailed,
            IncidentAttemptOpen = await db.CodeFixAttempts
                .AnyAsync(a => a.IncidentId == incident.Id && open.Contains(a.State), ct).ConfigureAwait(false),
            // An attempt for a work item has no workload, and an empty one is nobody's.
            WorkloadAttemptOpen = workload.Length > 0 && await db.CodeFixAttempts
                .AnyAsync(a => a.Workload == workload && a.IncidentId != incident.Id && open.Contains(a.State), ct)
                .ConfigureAwait(false),
            RepositoryAttemptsToday = binding is null
                ? 0
                : await db.CodeFixAttempts
                    .CountAsync(a => a.RepositoryUrl == binding.Url && a.CreatedAt >= dayAgo, ct).ConfigureAwait(false),
            JobsInFlight = await db.CodeFixAttempts.CountAsync(a => running.Contains(a.State), ct).ConfigureAwait(false),
            CostTodayUsd = await db.LlmUsage
                .Where(u => u.CodeFixAttemptId != null && u.At >= dayAgo)
                .SumAsync(u => u.CostUsd, ct).ConfigureAwait(false),
            LlmBudgetExhausted = !(await globalBudget.CheckAsync(incident.Id, ct).ConfigureAwait(false)).Allowed,
        };

        var verdict = CodeFixEligibility.Evaluate(candidate, facts, o.ToEligibilityOptions());

        metrics.Evaluated(verdict, requestedByHuman);
        span?.SetTag("codefix.eligible", verdict.Eligible);
        span?.SetTag("codefix.reason", verdict.PrimaryCode?.ToString());

        var subject = CodeFixSubject.Of(incident);

        audit.Enlist(Audit(subject, investigation?.Id, null, requestedByHuman ? AuditRequested : AuditEvaluated, actor,
            verdict.Eligible
                ? $"code fix eligible for {workload} -> {binding!.Url}"
                : verdict.WouldHaveStarted
                    ? $"would have started a code fix for {workload}, but the code-fix mode is Off"
                    : $"no code fix: {verdict.Describe()}",
            new
            {
                eligible = verdict.Eligible,
                would_have_started = verdict.WouldHaveStarted,
                codes = verdict.Codes.Select(c => c.ToString()),
                reasons = verdict.Reasons,
                mode = mode.Explain(),
                workload,
                repository = binding?.Url,
                category = primary?.Category,
                confidence = primary?.Confidence,
            }));

        if (!verdict.Eligible)
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return (verdict, null);
        }

        var attempt = new CodeFixAttempt
        {
            IncidentId = incident.Id,
            InvestigationId = investigation?.Id,
            Workload = workload,
            RepositoryUrl = binding!.Url,
            DefaultBranch = string.IsNullOrWhiteSpace(binding.DefaultBranch) ? "main" : binding.DefaultBranch,
            RequestedBy = actor,
            CreatedAt = now,
            TraceId = System.Diagnostics.Activity.Current?.TraceId.ToString(),
        };

        attempt.Branch = BranchName(attempt.Id);
        db.CodeFixAttempts.Add(attempt);

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Two escalations of one incident in the same instant: both passed the in-memory check and
            // the partial unique index let exactly one through. This is the other one.
            db.Entry(attempt).State = EntityState.Detached;
            logger.LogInformation("A code fix for incident {IncidentId} is already open; not starting a second.", incident.Id);

            var refused = verdict with
            {
                Eligible = false,
                Codes = [CodeFixReasonCode.AttemptAlreadyOpen],
                Reasons = ["a code fix is already open for this incident"],
            };

            return (refused, null);
        }

        await StartPhaseAsync(attempt, CodeFixPhase.Plan, subject, investigation, null, ct).ConfigureAwait(false);
        return (verdict, attempt);
    }

    /// <summary>
    /// A work item's way in (v0.14.0): an issue assigned to Hephaisto's account is planned by the
    /// same Job an escalation's is. Asked by the poller on every pass for every taken work item,
    /// so it answers three things and only one of them starts anything.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>One OPEN attempt per work item, and the next one only when a person asked for it.</b>
    /// A work item that has an attempt - running, waiting, denied, failed - is not judged again
    /// by itself: what became of its plan is on the issue. It IS judged again while
    /// <see cref="WorkItem.ReplanAfterAttemptId"/> names its newest attempt
    /// (<see cref="ReplanWorkItemAsync"/>): an approver replied <c>/replan</c>, or the issue was
    /// assigned afresh. The attempt that follows is planned with the conversation - what the
    /// issue's author and the approvers wrote since the hand-over - and with what the earlier
    /// attempt planned and asked. Never more than <see cref="WorkItem.MaxAttempts"/>.
    /// </para>
    /// <para>
    /// <b>"Not now" is asked again, and written down once.</b> A cap that is reached, a switch
    /// that is down: the work item stays taken and the next pass asks again. The audit row
    /// (<c>codefix.evaluated</c>, with the reason codes, as for an incident) and
    /// <see cref="WorkItem.DeclineReason"/> are written when the codes are different from the last
    /// ones - not every five seconds for as long as a cap holds.
    /// </para>
    /// <para>Throws on a database failure: the caller's next pass is the retry.</para>
    /// </remarks>
    public Task<WorkItemEvaluation> EvaluateWorkItemAsync(
        Guid workItemId, RepositoryBinding? repository, bool repositoryListed, CancellationToken ct) =>
        EvaluateWorkItemAsync(workItemId, repository, repositoryListed, null, ct);

    /// <inheritdoc cref="EvaluateWorkItemAsync(Guid, RepositoryBinding?, bool, CancellationToken)"/>
    /// <param name="repository">Where the code is and which branch a plan is made on; null when nothing says.</param>
    /// <param name="repositoryListed">The work item's repository is one the install lists for issues.</param>
    /// <param name="conversation">
    /// For a work item that is planned AGAIN: the comments on its issue that are passed on, as
    /// the caller read and chose them. For a first attempt (rc6): Claude's newest analysis of the
    /// issue only, when there is one - the plan starts from its implementation plan.
    /// </param>
    /// <summary>What a first plan is given of the comments: Claude's analysis, passed on as such, and nothing else.</summary>
    private static IReadOnlyList<CodeFixWorkItemComment>? FirstPlan(IReadOnlyList<CodeFixWorkItemComment>? conversation) =>
        conversation?.Where(c => c.Author == GitHub.GitHubIssuePoller.AnalysisAuthor).TakeLast(1).ToList() is { Count: > 0 } kept ? kept : null;

    public async Task<WorkItemEvaluation> EvaluateWorkItemAsync(
        Guid workItemId,
        RepositoryBinding? repository,
        bool repositoryListed,
        IReadOnlyList<CodeFixWorkItemComment>? conversation,
        CancellationToken ct)
    {
        var item = await db.WorkItems.FirstOrDefaultAsync(w => w.Id == workItemId, ct).ConfigureAwait(false);

        if (item is null)
            return new(null, null);

        var earlier = await db.CodeFixAttempts.AsNoTracking()
            .Where(a => a.WorkItemId == item.Id)
            .OrderByDescending(a => a.CreatedAt)
            .ThenByDescending(a => a.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // It has an attempt, and nobody asked for another after it. Or it has had as many as
        // one hand-over gets - which the door refuses before it records a request, so this is
        // the same rule where a Job would start.
        if (earlier.Count > 0 && (item.ReplanAfterAttemptId != earlier[0].Id || earlier[0].State.IsOpen() || earlier.Count >= WorkItem.MaxAttempts))
            return new(null, earlier[0]);

        var existing = earlier.Count > 0 ? earlier[0] : null;

        var o = options.CurrentValue;
        var mode = await codeFixSwitch.ResolveAsync(ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        var dayAgo = now.AddDays(-1);
        var running = CodeFixStates.Running.ToArray();
        var url = repository?.Url ?? string.Empty;

        var facts = new CodeFixFacts
        {
            Mode = mode.Declared,
            AgentMode = mode.AgentMode,
            EmergencyStop = mode.EmergencyStop,
            RunawayLatched = mode.RunawayLatched || mode.AgentArmFailed,
            RepositoryAttemptsToday = url.Length == 0
                ? 0
                : await db.CodeFixAttempts.CountAsync(a => a.RepositoryUrl == url && a.CreatedAt >= dayAgo, ct).ConfigureAwait(false),
            JobsInFlight = await db.CodeFixAttempts.CountAsync(a => running.Contains(a.State), ct).ConfigureAwait(false),
            CostTodayUsd = await db.LlmUsage
                .Where(u => u.CodeFixAttemptId != null && u.At >= dayAgo)
                .SumAsync(u => u.CostUsd, ct).ConfigureAwait(false),
            LlmBudgetExhausted = !(await globalBudget.CheckAsync(null, ct).ConfigureAwait(false)).Allowed,
        };

        var verdict = CodeFixEligibility.EvaluateWorkItem(
            new WorkItemCandidate
            {
                Repository = item.Repository,
                Taken = item.State == WorkItemState.Taken,
                RepositoryListed = repositoryListed,
                Binding = repository,
            },
            facts,
            o.ToEligibilityOptions());

        var subject = CodeFixSubject.Of(item);
        var codes = verdict.Eligible ? null : string.Join(",", verdict.Codes);

        // The same answer as last time is not news: no row, no metric, no span, nothing for the
        // issue. This is asked on every pass for as long as a cap holds.
        if (!verdict.Eligible && string.Equals(codes, item.DeclineCodes, StringComparison.Ordinal))
            return new(verdict, null);

        using var span = HephaistoMetrics.ActivitySource.StartActivity(HephaistoTelemetry.Spans.CodeFixEvaluate);
        span?.SetTag("work_item.id", workItemId);
        span?.SetTag("codefix.eligible", verdict.Eligible);
        span?.SetTag("codefix.reason", verdict.PrimaryCode?.ToString());

        metrics.Evaluated(verdict, "work_item");

        audit.Enlist(Audit(subject, null, null, AuditEvaluated, IncidentStateMachine.SystemActor,
            verdict.Eligible
                ? $"code fix eligible for {subject.Issue} -> {url}"
                : verdict.WouldHaveStarted
                    ? $"would have planned {subject.Issue}, but the code-fix mode is Off"
                    : $"no plan for {subject.Issue}: {verdict.Describe()}",
            new
            {
                eligible = verdict.Eligible,
                would_have_started = verdict.WouldHaveStarted,
                codes = verdict.Codes.Select(c => c.ToString()),
                reasons = verdict.Reasons,
                mode = mode.Explain(),
                repository = url.Length == 0 ? null : url,
            }));

        item.DeclineCodes = codes;
        item.DeclineReason = verdict.Eligible ? null : Trim(verdict.Describe(), HephaistoDbContext.MaxErrorLength - 1);
        item.UpdatedAt = now;

        if (!verdict.Eligible)
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new(verdict, null);
        }

        var attempt = new CodeFixAttempt
        {
            WorkItemId = item.Id,
            RepositoryUrl = url,
            DefaultBranch = string.IsNullOrWhiteSpace(repository!.DefaultBranch) ? "main" : repository.DefaultBranch,

            // Who started it: the system for a first plan, the person who asked for another.
            RequestedBy = existing is null || string.IsNullOrWhiteSpace(item.ReplanRequestedBy) ? IncidentStateMachine.SystemActor : item.ReplanRequestedBy,
            CreatedAt = now,
            TraceId = System.Diagnostics.Activity.Current?.TraceId.ToString(),

            // What the attempt before it has looked at on the issue is not looked at again for
            // this one: the /replan that asked for it is behind that cursor, and read a second
            // time it would be refused - "a Job is running" - in answer to itself.
            CommandCommentId = existing is null ? null : Newest(existing.CommandCommentId, existing.PlanCommentId),
        };

        attempt.Branch = BranchName(attempt.Id);

        // The request is decided here, with the row, and not when the Job is created: a
        // process that dies between the two relaunches the SAME request two minutes later
        // (CodeFixJobWatcher), with the conversation as it was read for this attempt.
        attempt.RequestJson = JsonSerializer.Serialize(
            requests.BuildForWorkItem(
                attempt,
                CodeFixPhase.Plan,
                item,
                null,
                existing is null ? FirstPlan(conversation) : conversation,
                existing is null ? null : PreviousPlan(earlier)),
            CodeFixContract.Json);

        // Asked for, and now there: the same save, though nothing depends on it - a request
        // that names an attempt which is no longer the newest asks for nothing.
        item.ReplanAfterAttemptId = null;
        item.ReplanRequestedBy = null;

        db.CodeFixAttempts.Add(attempt);

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Two passes - one on either side of a restart - both read "no attempt"; the partial
            // unique index let one through, and this is the other. Nothing of this one was saved.
            db.ChangeTracker.Clear();
            logger.LogInformation("A code fix for {Issue} is already open; not starting a second.", subject.Issue);

            return new(verdict with
            {
                Eligible = false,
                Codes = [CodeFixReasonCode.AttemptAlreadyOpen],
                Reasons = ["a code fix is already open for this issue"],
            }, null);
        }

        await StartPhaseAsync(attempt, CodeFixPhase.Plan, subject, null, null, ct).ConfigureAwait(false);
        return new(verdict, attempt);
    }

    /// <summary>
    /// Builds the request, creates the Job and records the transition. A launch failure fails the
    /// attempt with the reason rather than leaving it waiting for a Job that will never exist.
    /// </summary>
    private async Task StartPhaseAsync(
        CodeFixAttempt attempt,
        CodeFixPhase phase,
        CodeFixSubject subject,
        Investigation? investigation,
        CodeFixPlanResult? plan,
        CancellationToken ct)
    {
        using var span = HephaistoMetrics.ActivitySource.StartActivity(HephaistoTelemetry.Spans.CodeFixLaunch);
        span?.SetTag("codefix.phase", phase.ToString());

        string json;

        try
        {
            string? image = null;

            if (subject.Incident is { } incident)
            {
                var target = await images.ResolveWorkloadAsync(incident.Target, ct).ConfigureAwait(false);
                (image, var revision) = await images.ReadAsync(target, ct).ConfigureAwait(false);
                json = JsonSerializer.Serialize(
                    requests.Build(attempt, phase, incident, investigation, image, revision, plan), CodeFixContract.Json);
            }
            else
            {
                // No image and no analysed commit: an issue names a repository, not something that
                // runs. The runner plans on the default branch's HEAD.
                //
                // A plan is asked for with the request the attempt was created with - the
                // issue and the conversation as they were read then. An implementation is told
                // what its plan was told: the same comments, read out of that request, never a
                // second read of the issue after somebody approved.
                var asked = StoredRequest(attempt);

                json = JsonSerializer.Serialize(
                    phase == CodeFixPhase.Plan && asked is not null
                        ? asked
                        : requests.BuildForWorkItem(attempt, phase, subject.WorkItem!, plan, asked?.WorkItem.Comments, null),
                    CodeFixContract.Json);
            }

            if (phase == CodeFixPhase.Plan)
                attempt.RequestJson = json;

            var job = OpenTask(attempt, phase, subject, json);

            if (phase == CodeFixPhase.Plan)
                machine.BeginPlanning(attempt, job);
            else
                machine.BeginImplementing(attempt, job);

            metrics.JobStarted();
            audit.Enlist(Audit(subject, attempt.InvestigationId, attempt.Id, AuditLaunched, IncidentStateMachine.SystemActor,
                $"{phase} handed to the developer machine for {attempt.RepositoryUrl}", new { task = job, phase = phase.ToString(), image }));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not hand the {Phase} of code fix {AttemptId} to the developer machine.", phase, attempt.Id);

            FailInternal(attempt, subject, $"the {phase.ToString().ToLowerInvariant()} could not be handed to the developer machine: {ex.Message}");
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        notifier.Publish(attempt);
    }

    /// <summary>
    /// A human approves or denies a plan. Approve is the one door from a read-only analysis to a
    /// session that writes to a repository, so it re-checks everything at the moment of opening it.
    /// </summary>
    public Task<CodeFixDecisionResult> DecideAsync(
        Guid incidentId,
        Guid attemptId,
        bool approve,
        string actor,
        ApprovalSource source,
        bool authenticated,
        string? reason,
        CancellationToken ct) =>
        DecideCoreAsync(a => a.IncidentId == incidentId, "no such code fix on this incident", attemptId, approve, actor, source, authenticated, reason, ct);

    /// <summary>
    /// The same door for a work item's attempt: the same refusals, the same row lock, the same
    /// order - the approval is durable before a Job exists. What an approver approves is the plan
    /// in the database, by the attempt's id; nothing a caller sends can stand in for it.
    /// </summary>
    public Task<CodeFixDecisionResult> DecideForWorkItemAsync(
        Guid workItemId,
        Guid attemptId,
        bool approve,
        string actor,
        ApprovalSource source,
        bool authenticated,
        string? reason,
        CancellationToken ct) =>
        DecideCoreAsync(a => a.WorkItemId == workItemId, "no such code fix on this work item", attemptId, approve, actor, source, authenticated, reason, ct);

    private async Task<CodeFixDecisionResult> DecideCoreAsync(
        Func<CodeFixAttempt, bool> belongs,
        string notFound,
        Guid attemptId,
        bool approve,
        string actor,
        ApprovalSource source,
        bool authenticated,
        string? reason,
        CancellationToken ct)
    {
        using var span = HephaistoMetrics.ActivitySource.StartActivity(HephaistoTelemetry.Spans.CodeFixApprove);

        if (string.IsNullOrWhiteSpace(actor) || IncidentStateMachine.IsForbiddenGranter(actor)
            || actor.Trim().StartsWith("hephaisto/", StringComparison.OrdinalIgnoreCase))
        {
            return new(CodeFixDecisionOutcome.Forbidden, $"'{actor}' may not decide a code fix; that is a human act.", Refusal: CodeFixRefusal.ActorForbidden);
        }

        var o = options.CurrentValue;

        if (approve && !authenticated && !o.AllowUnauthenticatedApproval)
        {
            return new(CodeFixDecisionOutcome.Forbidden,
                "approving a code fix opens a repository to a coder and needs an authenticated human; "
                + "enable Auth, or set CodeFix:AllowUnauthenticatedApproval on a throwaway cluster",
                Refusal: CodeFixRefusal.ActorForbidden);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // The row lock is what makes a double click, or two approvers, produce one Job: the second
        // waits here, then reads Implementing and gets a conflict.
        var attempt = await db.CodeFixAttempts
            .FromSql($"SELECT * FROM code_fix_attempts WHERE id = {attemptId} FOR UPDATE")
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (attempt is null || !belongs(attempt) || await SubjectAsync(attempt, ct).ConfigureAwait(false) is not { } subject)
            return new(CodeFixDecisionOutcome.NotFound, notFound, Refusal: CodeFixRefusal.NotFound);

        if (attempt.State != CodeFixState.PlanReady)
        {
            return new(CodeFixDecisionOutcome.Conflict, $"the code fix is {attempt.State}; only a plan that is ready can be decided", attempt,
                CodeFixRefusal.NotWaiting);
        }

        if (approve)
        {
            var mode = await codeFixSwitch.ResolveAsync(ct).ConfigureAwait(false);

            if (mode.Effective != CodeFixMode.Pr)
            {
                // Which of the things that hold the mode down is the one to name: the code-fix
                // arms when they say less than Pr by themselves, else the agent's own switch.
                var why = mode.Declared != CodeFixMode.Pr
                    ? CodeFixRefusal.ModeBelowPr
                    : mode.EmergencyStop ? CodeFixRefusal.EmergencyStop : CodeFixRefusal.KillSwitch;

                return new(CodeFixDecisionOutcome.ModeRefused, $"approval needs code-fix mode Pr; {mode.Explain()}", attempt,
                    why, why == CodeFixRefusal.ModeBelowPr ? mode.Declared : null);
            }

            if (attempt.NeedsCait)
            {
                return new(CodeFixDecisionOutcome.Conflict,
                    "this fix needs a Cait change first; that is staged delivery by a human, Cait first", attempt,
                    CodeFixRefusal.NeedsSecondRepository);
            }

            // Between the issue being taken back and the pass that cancels its attempt.
            if (subject.WorkItem is { State: not WorkItemState.Taken } gone)
            {
                return new(CodeFixDecisionOutcome.Conflict,
                    $"the issue is no longer Hephaisto's ({gone.StateReason ?? gone.State.ToString()}); its plan cannot be approved", attempt,
                    CodeFixRefusal.SubjectTakenBack);
            }

            machine.Approve(attempt, actor, source);
        }
        else
        {
            machine.Deny(attempt, actor, reason, source);
        }

        audit.Enlist(Audit(subject, attempt.InvestigationId, attempt.Id, approve ? AuditApproved : AuditDenied, actor.Trim(),
            approve ? $"approved code fix {attempt.Id} for {attempt.RepositoryUrl}" : $"denied code fix {attempt.Id}: {attempt.FailureReason}",
            new { source = source.ToString(), reason }));

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        metrics.AwaitingApproval(-1);

        if (!approve)
        {
            notifier.Publish(attempt);
            return new(CodeFixDecisionOutcome.Done, "denied", attempt);
        }

        // The Job starts only after the approval is durable: a Job can never exist without the
        // record of the human who let it.
        var investigation = subject.IncidentId is { } incidentId
            ? await LatestInvestigationAsync(incidentId, ct).ConfigureAwait(false)
            : null;
        var plan = attempt.PlanResultJson is null
            ? null
            : JsonSerializer.Deserialize<CodeFixPlanResult>(attempt.PlanResultJson, CodeFixContract.Json);

        await StartPhaseAsync(attempt, CodeFixPhase.Implement, subject, investigation, plan, ct).ConfigureAwait(false);

        return new(CodeFixDecisionOutcome.Done, attempt.State == CodeFixState.Implementing ? "approved; implementing" : $"approved, but {attempt.FailureReason}", attempt);
    }

    /// <summary>
    /// The third thing an approver can say about a work item's plan (v0.14.0): plan it again.
    /// Records the request - and ends a plan that was waiting - and starts nothing itself: the
    /// poller's pass starts the new attempt, as it starts a first one, when the caps allow.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Accepted</b> for the work item's NEWEST attempt, when its plan is waiting or it has
    /// ended without a pull request (failed, denied, expired, cancelled). A waiting plan ends as
    /// <see cref="CodeFixState.Denied"/> with the reason <c>replanned by &lt;actor&gt;</c>: a
    /// person decided against it, and Denied is the edge that keeps who decided and through
    /// what. Cancelled is the system's - a switch, an issue taken back - and tells a route that
    /// something failed.
    /// </para>
    /// <para>
    /// <b>Refused</b> while a Job is running for the issue, once a pull request is open, after
    /// <see cref="WorkItem.MaxAttempts"/> attempts, and for an issue that was taken back.
    /// </para>
    /// <para>
    /// <b>One transaction, under the work item's row lock:</b> the plan that is given up, the
    /// request for a new one, the issue's text as it reads now, and the comment that asked -
    /// put behind the attempt's cursor here and not by the caller afterwards, so that a process
    /// that dies right after this cannot read the same <c>/replan</c> as a command to the
    /// attempt it started. Twice is once: a second request after the same attempt changes
    /// nothing but the text.
    /// </para>
    /// </remarks>
    /// <param name="commentId">The comment on the issue that asked, when one did.</param>
    /// <param name="fresh">The issue as it reads now. Replaces the snapshot: replanning is an explicit act.</param>
    public async Task<CodeFixDecisionResult> ReplanWorkItemAsync(
        Guid workItemId, Guid attemptId, string actor, ApprovalSource source, long? commentId, IssueText? fresh, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(actor) || IncidentStateMachine.IsForbiddenGranter(actor)
            || actor.Trim().StartsWith("hephaisto/", StringComparison.OrdinalIgnoreCase))
        {
            return new(CodeFixDecisionOutcome.Forbidden, $"'{actor}' may not ask for a new plan; that is a human act.", Refusal: CodeFixRefusal.ActorForbidden);
        }

        return await NextAttemptAsync(workItemId, attemptId, actor.Trim(), source, commentId, fresh, $"replanned by {actor.Trim()}", null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The issue was assigned to Hephaisto AGAIN, after the work item's newest attempt had
    /// ended (v0.14.0): a new hand-over, known by its time on GitHub because no poll saw the
    /// issue unassigned in between. Asks for a new plan the way <see cref="ReplanWorkItemAsync"/>
    /// does, with two differences.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A waiting plan is left alone.</b> Assigning an issue again does not answer its plan,
    /// and a second Job for a plan nobody has read would be a way to spend money by clicking.
    /// Only an attempt that has ENDED is followed by another one this way.
    /// </para>
    /// <para>
    /// <b>The assignment's time is written with the request</b>
    /// (<see cref="WorkItem.AssignmentSeenAt"/>), in the same transaction, so that it is acted
    /// on once - however this process's clock and GitHub's differ.
    /// </para>
    /// </remarks>
    /// <param name="assignedBy">The login GitHub names as having assigned it, when it names one.</param>
    public Task<CodeFixDecisionResult> HandOverAgainAsync(
        Guid workItemId, Guid attemptId, string? assignedBy, DateTimeOffset assignedAt, IssueText? fresh, CancellationToken ct) =>
        NextAttemptAsync(
            workItemId, attemptId, string.IsNullOrWhiteSpace(assignedBy) ? IncidentStateMachine.SystemActor : $"github:{assignedBy.Trim()}",
            ApprovalSource.NotApplicable, null, fresh, null, assignedAt, ct);

    /// <param name="reason">Why a WAITING plan ends. Null: a waiting plan is not ended, and nothing is asked for.</param>
    /// <param name="assignedAt">For a fresh assignment: its time on GitHub.</param>
    private async Task<CodeFixDecisionResult> NextAttemptAsync(
        Guid workItemId, Guid attemptId, string actor, ApprovalSource source, long? commentId, IssueText? fresh, string? reason, DateTimeOffset? assignedAt,
        CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // The work item first, then its attempt: two requests for one issue wait here, and the
        // second reads what the first wrote.
        var item = await db.WorkItems
            .FromSql($"SELECT * FROM work_items WHERE id = {workItemId} FOR UPDATE")
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var attempt = item is null
            ? null
            : await db.CodeFixAttempts
                .FromSql($"SELECT * FROM code_fix_attempts WHERE id = {attemptId} FOR UPDATE")
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);

        if (item is null || attempt is null || attempt.WorkItemId != item.Id)
            return new(CodeFixDecisionOutcome.NotFound, "no such code fix on this work item", Refusal: CodeFixRefusal.NotFound);

        if (item.State != WorkItemState.Taken)
        {
            return new(CodeFixDecisionOutcome.Conflict,
                $"the issue is no longer Hephaisto's ({item.StateReason ?? item.State.ToString()}); it is not planned again", attempt,
                CodeFixRefusal.SubjectTakenBack);
        }

        var all = await db.CodeFixAttempts.AsNoTracking()
            .Where(a => a.WorkItemId == item.Id)
            .OrderByDescending(a => a.CreatedAt)
            .ThenByDescending(a => a.Id)
            .Select(a => a.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (all[0] != attempt.Id)
        {
            return new(CodeFixDecisionOutcome.Conflict, "a newer attempt exists for this issue; that one is asked", attempt, CodeFixRefusal.NotWaiting);
        }

        if (attempt.State.IsRunning() || attempt.State == CodeFixState.Eligible)
        {
            return new(CodeFixDecisionOutcome.Conflict, $"the code fix is {attempt.State}; a Job is running for the issue", attempt, CodeFixRefusal.JobRunning);
        }

        if (attempt.State == CodeFixState.PrOpened)
        {
            return new(CodeFixDecisionOutcome.Conflict, "a pull request was opened for the issue; it is not planned again", attempt, CodeFixRefusal.PullRequestOpen);
        }

        if (all.Count >= WorkItem.MaxAttempts)
        {
            return new(CodeFixDecisionOutcome.Conflict,
                $"the issue has had {all.Count} attempts, the most for one hand-over", attempt, CodeFixRefusal.TooManyAttempts);
        }

        var subject = CodeFixSubject.Of(item);
        var wasWaiting = attempt.State == CodeFixState.PlanReady;

        if (wasWaiting && reason is null)
        {
            return new(CodeFixDecisionOutcome.Conflict, "a plan is waiting for an answer; assigning the issue again does not answer it", attempt, CodeFixRefusal.NotWaiting);
        }

        if (wasWaiting)
        {
            machine.Deny(attempt, actor, reason, source);

            audit.Enlist(Audit(subject, null, attempt.Id, AuditDenied, actor,
                $"denied code fix {attempt.Id}: {attempt.FailureReason}", new { source = source.ToString(), reason }));
        }

        if (commentId is { } asked && asked > (attempt.CommandCommentId ?? 0))
            attempt.CommandCommentId = asked;

        item.ReplanAfterAttemptId = attempt.Id;
        item.ReplanRequestedBy = Trim(actor, 127);

        if (assignedAt is { } at && (item.AssignmentSeenAt is null || at > item.AssignmentSeenAt))
            item.AssignmentSeenAt = at;
        item.DeclineCodes = null;
        item.DeclineReason = null;
        item.UpdatedAt = clock.UtcNow;

        if (fresh is not null)
        {
            item.Title = fresh.Title;
            item.Body = fresh.Body ?? string.Empty;
        }

        audit.Enlist(Audit(subject, null, attempt.Id, AuditReplanRequested, actor,
            $"a new plan was asked for {subject.Issue} after attempt {attempt.Id}",
            new
            {
                source = assignedAt is null ? source.ToString() : "assignment",
                comment_id = commentId,
                assigned_at = assignedAt,
                ended = wasWaiting ? attempt.State.ToString() : null,
                reread = fresh is not null,
            }));

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);

        if (wasWaiting)
        {
            metrics.AwaitingApproval(-1);
            notifier.Publish(attempt);
        }

        return new(CodeFixDecisionOutcome.Done, wasWaiting ? "the waiting plan was given up; a new one is asked for" : "a new plan is asked for", attempt);
    }

    /// <summary>
    /// What the newest earlier attempt that stored a plan result had planned and asked - a
    /// failed one too: <c>insufficient_context</c> is a result, and its questions are what the
    /// answers on the issue refer to. Null when no earlier attempt got that far.
    /// </summary>
    private static CodeFixPreviousPlan? PreviousPlan(IReadOnlyList<CodeFixAttempt> newestFirst)
    {
        foreach (var earlier in newestFirst)
        {
            if (CodeFixQueries.Plan(earlier) is { } plan)
            {
                return new CodeFixPreviousPlan { Summary = plan.Summary, Questions = CodeFixContract.Questions(plan.Questions), Steps = plan.Steps };
            }
        }

        return null;
    }

    /// <summary>The request an attempt for a work item was created with, or null: none stored, or one from another contract.</summary>
    private static CodeFixWorkItemRequest? StoredRequest(CodeFixAttempt attempt)
    {
        try
        {
            return attempt.RequestJson is { } json ? JsonSerializer.Deserialize<CodeFixWorkItemRequest>(json, CodeFixContract.Json) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static long? Newest(long? a, long? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);

    /// <summary>The runner task's name, as the attempt records it where it recorded a Job's.</summary>
    public static string TaskName(CodeFixPhase phase, Guid attemptId) => $"runner-{phase.ToString().ToLowerInvariant()}-{attemptId:N}";

    /// <summary>
    /// Hands a phase to the runner on the developer machine: the request a coder Job got, the model
    /// and the phase's deadline, which counts from the moment a runner takes it. Until then it waits.
    /// </summary>
    private string OpenTask(CodeFixAttempt attempt, CodeFixPhase phase, CodeFixSubject subject, string requestJson)
    {
        var o = options.CurrentValue;
        var repository = CodeFixResultParser.RepositoryPath(attempt.RepositoryUrl)?.Trim('/') ?? attempt.RepositoryUrl;
        var about = subject.WorkItem is { } item ? $"{item.Repository}#{item.Number}" : $"{repository} incident {subject.IncidentId:N}"[..Math.Min(80, repository.Length + 42)];
        var kind = phase == CodeFixPhase.Plan ? Agents.RunnerTaskKinds.Plan : Agents.RunnerTaskKinds.Implement;
        using var request = JsonDocument.Parse(requestJson);

        tasks.Open(attempt.Id, kind, Agents.RunnerTaskTitles.Title(kind, about, attempt.Id), repository, o.Model, request.RootElement.Clone(),
            phase == CodeFixPhase.Plan ? o.PlanDeadline : o.ImplementDeadline);

        return TaskName(phase, attempt.Id);
    }

    /// <summary>One watcher pass over one running attempt: its runner task, waiting, taken, answered or gone.</summary>
    public async Task CollectAsync(CodeFixAttempt attempt, CancellationToken ct)
    {
        var phase = attempt.State == CodeFixState.Implementing ? CodeFixPhase.Implement : CodeFixPhase.Plan;
        var job = phase == CodeFixPhase.Plan ? attempt.PlanJobName : attempt.ImplementJobName;
        var subject = await RequireSubjectAsync(attempt, ct).ConfigureAwait(false);

        if (job is null)
        {
            // An approval is durable BEFORE its task is opened (DecideCoreAsync), so for the moment
            // between the two an attempt is Implementing and names no task. That moment is not a
            // failure; only an attempt that stayed so for longer was left by a process that died in between.
            if (phase == CodeFixPhase.Implement && clock.UtcNow - (attempt.DecidedAt ?? attempt.CreatedAt) <= LaunchGrace)
                return;

            Finish(attempt, subject, phase, "failed", $"the {phase} phase has no task recorded");
            await SaveAndPublishAsync(attempt, ct).ConfigureAwait(false);
            return;
        }

        var observed = tasks.Observe(attempt.Id);

        if (observed.State is Agents.RunnerTaskState.Waiting or Agents.RunnerTaskState.Taken)
            return;

        tasks.Close(attempt.Id);

        if (observed.State is Agents.RunnerTaskState.Missing or Agents.RunnerTaskState.Failed)
        {
            Finish(attempt, subject, phase, "failed", $"the {phase.ToString().ToLowerInvariant()} on the developer machine ended without a result: {observed.Error}");
            await SaveAndPublishAsync(attempt, ct).ConfigureAwait(false);
            return;
        }

        using var span = HephaistoMetrics.ActivitySource.StartActivity(HephaistoTelemetry.Spans.CodeFixCollect);
        span?.SetTag("codefix.phase", phase.ToString());

        if (phase == CodeFixPhase.Plan)
            ApplyPlan(attempt, subject, CodeFixResultParser.ParsePlan(observed.Result, attempt.Id), observed.Runner);
        else
            await ApplyImplementAsync(attempt, subject, CodeFixResultParser.ParseImplement(observed.Result, attempt.Id), observed, ct).ConfigureAwait(false);

        await SaveAndPublishAsync(attempt, ct).ConfigureAwait(false);
    }

    private void ApplyPlan(CodeFixAttempt attempt, CodeFixSubject subject, CodeFixParse<CodeFixPlanResult> parse, string? runner)
    {
        var o = options.CurrentValue;

        if (!parse.Ok)
        {
            ContractViolation(attempt, subject, CodeFixPhase.Plan, parse.Violation!, runner);
            return;
        }

        var plan = parse.Result!;
        attempt.PlanResultJson = parse.Json;
        attempt.Summary = plan.Summary;
        attempt.RootCause = plan.RootCause;
        attempt.Confidence = plan.Confidence;
        attempt.VerificationLevel = plan.Verification.Level;
        attempt.NeedsCait = plan.NeedsCait;
        attempt.AnalysedRef = plan.AnalysedRef;
        attempt.ContextSha = plan.ContextSha;
        attempt.PlanSessionId = plan.SessionId;
        Charge(attempt, CodeFixPhase.Plan, plan.CostUsd);

        if (plan.Outcome != "planned")
        {
            Finish(attempt, subject, CodeFixPhase.Plan, plan.Outcome,
                $"the coder returned {plan.Outcome}" + (string.IsNullOrWhiteSpace(plan.Error) ? string.Empty : $": {plan.Error}"));
            return;
        }

        machine.PlanReady(attempt);
        metrics.JobEnded();
        metrics.AwaitingApproval(1);
        metrics.PhaseFinished(CodeFixPhase.Plan, "planned", clock.UtcNow - (attempt.PlanStartedAt ?? attempt.CreatedAt), plan.CostUsd);

        audit.Enlist(Audit(subject, attempt.InvestigationId, attempt.Id, AuditPlanReady, IncidentStateMachine.SystemActor,
            $"plan ready for {attempt.RepositoryUrl}: {Trim(plan.Summary, 300)}",
            new
            {
                files = plan.Files,
                confidence = plan.Confidence,
                verification = plan.Verification.Level,
                needs_cait = plan.NeedsCait,
                denied_tool_calls = plan.DeniedToolCalls.Count,
                analysed_ref = plan.AnalysedRef,
            }));

        Notify(NotificationEvent.CodeFixPlanReady, attempt, subject, Trim(plan.Summary, 500));
    }

    private async Task ApplyImplementAsync(
        CodeFixAttempt attempt, CodeFixSubject subject, CodeFixParse<CodeFixImplementResult> parse, Agents.RunnerTaskObservation observed, CancellationToken ct)
    {
        var o = options.CurrentValue;

        if (!parse.Ok)
        {
            ContractViolation(attempt, subject, CodeFixPhase.Implement, parse.Violation!, observed.Runner);
            return;
        }

        var result = parse.Result!;
        attempt.ImplementResultJson = parse.Json;
        attempt.ImplementSessionId = result.SessionId;
        Charge(attempt, CodeFixPhase.Implement, result.CostUsd);

        var violation = CodeFixResultParser.CheckImplementPostConditions(
            result, attempt.Branch, attempt.RepositoryUrl, o.AllowedRepositoryHosts, o.RequireGreenBuild,
            requireTests: string.Equals(attempt.VerificationLevel, "tests", StringComparison.Ordinal));

        if (violation is not null)
        {
            ContractViolation(attempt, subject, CodeFixPhase.Implement, violation, observed.Runner);
            return;
        }

        if (result.Outcome is not ("pr_opened" or "already_exists"))
        {
            Finish(attempt, subject, CodeFixPhase.Implement, result.Outcome,
                $"no PR: the coder returned {result.Outcome}" + (string.IsNullOrWhiteSpace(result.Error) ? string.Empty : $": {result.Error}"));
            return;
        }

        machine.PrOpened(attempt, result.PrUrl!, result.PrNumber);

        // The description the session gave the pull request, as the runner read it back from
        // GitHub. Kept only for a pull request that was believed - the checks above.
        attempt.PrBody = observed.PrBody is { } body ? Trim(body, CodeFixResultParser.MaxPrBodyChars) : null;

        metrics.JobEnded();
        metrics.PhaseFinished(CodeFixPhase.Implement, result.Outcome,
            clock.UtcNow - (attempt.ImplementStartedAt ?? attempt.CreatedAt), result.CostUsd);

        audit.Enlist(Audit(subject, attempt.InvestigationId, attempt.Id, AuditPrOpened, IncidentStateMachine.SystemActor,
            $"pull request opened: {result.PrUrl}",
            new { pr = result.PrUrl, branch = result.Branch, files = result.Files, result.BuildPassed, result.TestsPassed }));

        Notify(NotificationEvent.CodeFixPrOpened, attempt, subject, $"Pull request {result.PrUrl}");

        // An annotation is on a workload's dashboards; an issue has no workload to put one on.
        if (subject.Incident is { } incident)
            await annotator.CodeFixPrOpenedAsync(incident, attempt, ct).ConfigureAwait(false);
    }

    /// <summary>Cancels an open attempt, closing its runner task if one runs. The kill switch's path.</summary>
    public async Task CancelAsync(CodeFixAttempt attempt, string reason, CancellationToken ct)
    {
        var wasRunning = attempt.State.IsRunning();
        var wasWaiting = attempt.State == CodeFixState.PlanReady;
        var job = attempt.State == CodeFixState.Implementing ? attempt.ImplementJobName : attempt.PlanJobName;

        // A session that already took it runs on; its answer is refused. It changes nothing a person did not approve.
        if (wasRunning)
            tasks.Close(attempt.Id);

        var subject = await RequireSubjectAsync(attempt, ct).ConfigureAwait(false);

        machine.Cancel(attempt, reason);

        if (wasRunning)
            metrics.JobEnded();

        if (wasWaiting)
            metrics.AwaitingApproval(-1);

        audit.Enlist(Audit(subject, attempt.InvestigationId, attempt.Id, AuditCancelled, IncidentStateMachine.SystemActor,
            $"code fix cancelled: {reason}", new { job }));
        Notify(NotificationEvent.CodeFixFailed, attempt, subject, $"cancelled: {reason}");

        await SaveAndPublishAsync(attempt, ct).ConfigureAwait(false);
    }

    public async Task ExpireAsync(CodeFixAttempt attempt, CancellationToken ct)
    {
        var subject = await RequireSubjectAsync(attempt, ct).ConfigureAwait(false);

        machine.Expire(attempt);
        metrics.AwaitingApproval(-1);

        audit.Enlist(Audit(subject, attempt.InvestigationId, attempt.Id, AuditExpired, IncidentStateMachine.SystemActor,
            "nobody approved or denied the plan in time", null));
        Notify(NotificationEvent.CodeFixFailed, attempt, subject, "expired: nobody decided on the plan in time");

        await SaveAndPublishAsync(attempt, ct).ConfigureAwait(false);
    }

    /// <summary>Retries the launch of an attempt that was saved but never got its Job (a crash in between).</summary>
    public async Task RelaunchAsync(CodeFixAttempt attempt, CancellationToken ct)
    {
        var subject = await RequireSubjectAsync(attempt, ct).ConfigureAwait(false);
        var investigation = subject.IncidentId is { } incidentId
            ? await LatestInvestigationAsync(incidentId, ct).ConfigureAwait(false)
            : null;

        await StartPhaseAsync(attempt, CodeFixPhase.Plan, subject, investigation, null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// What an attempt is for, loaded: its incident, or its work item. Null only for a row whose
    /// subject is gone, which the foreign keys' cascade makes a row that is gone too.
    /// </summary>
    public async Task<CodeFixSubject?> SubjectAsync(CodeFixAttempt attempt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(attempt);

        if (attempt.IncidentId is { } incidentId)
        {
            return await db.Incidents.FirstOrDefaultAsync(i => i.Id == incidentId, ct).ConfigureAwait(false) is { } incident
                ? CodeFixSubject.Of(incident)
                : null;
        }

        return attempt.WorkItemId is { } workItemId
            && await db.WorkItems.FirstOrDefaultAsync(w => w.Id == workItemId, ct).ConfigureAwait(false) is { } item
                ? CodeFixSubject.Of(item)
                : null;
    }

    private async Task<CodeFixSubject> RequireSubjectAsync(CodeFixAttempt attempt, CancellationToken ct) =>
        await SubjectAsync(attempt, ct).ConfigureAwait(false)
        ?? throw new InvalidOperationException($"code fix {attempt.Id}: {SubjectGone}");

    public Task<Investigation?> LatestInvestigationAsync(Guid incidentId, CancellationToken ct) =>
        db.Investigations
            .Include(i => i.Findings).ThenInclude(f => f.Evidence)
            .Include(i => i.Steps)
            .Include(i => i.Plan)
            .AsSplitQuery()
            .Where(i => i.IncidentId == incidentId)
            .OrderByDescending(i => i.StartedAt)
            .FirstOrDefaultAsync(ct);

    private void ContractViolation(CodeFixAttempt attempt, CodeFixSubject subject, CodeFixPhase phase, string violation, string? runner)
    {
        logger.LogWarning("Code fix {AttemptId} {Phase}: {Violation} (runner {Runner})", attempt.Id, phase, violation, runner);

        Finish(attempt, subject, phase, "contract_violation", $"contract violation: {violation}" + (runner is { Length: > 0 } r ? $" (from {r})" : string.Empty));
    }

    private void Finish(CodeFixAttempt attempt, CodeFixSubject subject, CodeFixPhase phase, string outcome, string reason)
    {
        metrics.JobEnded();
        metrics.PhaseFinished(phase, outcome,
            clock.UtcNow - ((phase == CodeFixPhase.Plan ? attempt.PlanStartedAt : attempt.ImplementStartedAt) ?? attempt.CreatedAt),
            phase == CodeFixPhase.Plan ? attempt.PlanCostUsd : attempt.ImplementCostUsd);

        FailInternal(attempt, subject, reason);
    }

    private void FailInternal(CodeFixAttempt attempt, CodeFixSubject subject, string reason)
    {
        machine.Fail(attempt, reason);

        audit.Enlist(Audit(subject, attempt.InvestigationId, attempt.Id, AuditFailed, IncidentStateMachine.SystemActor,
            $"code fix failed: {Trim(reason, 400)}", new { reason }));
        Notify(NotificationEvent.CodeFixFailed, attempt, subject, Trim(reason, 500));
    }

    /// <summary>
    /// The outbox, for both kinds of attempt. An incident's is announced as part of it; a work
    /// item's has no incident, and its snapshot says so by leaving every incident field out
    /// (<see cref="CodeFixNotifier.Enlist(NotificationEvent, CodeFixAttempt, WorkItem, string?)"/>).
    /// The issue is still told by the comment the poller keeps true - this is for the people a
    /// route names, who are not watching an issue.
    /// </summary>
    private void Notify(NotificationEvent kind, CodeFixAttempt attempt, CodeFixSubject subject, string? reason)
    {
        if (subject.Incident is { } incident)
            notifier.Enlist(kind, attempt, incident, reason);
        else if (subject.WorkItem is { } item)
            notifier.Enlist(kind, attempt, item, reason);
    }

    /// <summary>
    /// What a phase reported it spent enters the same ledger as every investigation's, so the global
    /// budget sees it. A session on the developer machine runs on its subscription and reports none.
    /// </summary>
    private void Charge(CodeFixAttempt attempt, CodeFixPhase phase, decimal costUsd)
    {
        if (phase == CodeFixPhase.Plan)
            attempt.PlanCostUsd = costUsd;
        else
            attempt.ImplementCostUsd = costUsd;

        db.LlmUsage.Add(new LlmUsageRecord
        {
            IncidentId = attempt.IncidentId,
            CodeFixAttemptId = attempt.Id,
            At = clock.UtcNow,
            CostUsd = costUsd,
        });
    }

    /// <summary>
    /// <c>hephaisto/codefix-&lt;id12&gt;</c>: the one branch the session may push. The last twelve hex
    /// digits: a version-7 guid's first twelve are its millisecond timestamp, the tail is random.
    /// </summary>
    public static string BranchName(Guid attemptId) => $"hephaisto/codefix-{attemptId.ToString("N")[^12..]}";

    private async Task SaveAndPublishAsync(CodeFixAttempt attempt, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        notifier.Publish(attempt);
    }

    private AuditEvent Audit(CodeFixSubject subject, Guid? investigationId, Guid? attemptId, string type, string actor, string summary, object? detail) =>
        new()
        {
            At = clock.UtcNow,
            Type = type,
            IncidentId = subject.IncidentId,
            InvestigationId = investigationId,
            Actor = actor,
            Summary = summary,

            // A row about a work item has no incident column to be found by; it names the work
            // item and its issue where the poller's own rows do. An incident's row is as it was.
            Detail = subject.WorkItem is { } item
                ? JsonSerializer.Serialize(new { attempt_id = attemptId, work_item_id = item.Id, repository = item.Repository, number = item.Number, detail })
                : JsonSerializer.Serialize(new { attempt_id = attemptId, detail }),
            TraceId = System.Diagnostics.Activity.Current?.TraceId.ToString(),
            SpanId = System.Diagnostics.Activity.Current?.SpanId.ToString(),
        };

    private static string Trim(string? s, int max) =>
        string.IsNullOrEmpty(s) ? string.Empty : s.Length <= max ? s : s[..max] + "…";
}
