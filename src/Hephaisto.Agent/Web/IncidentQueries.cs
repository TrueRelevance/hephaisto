using System.Text.Json;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using Hephaisto.Agent.Llm;
using Hephaisto.Agent.Notifications;
using Hephaisto.Agent.Persistence;
using Hephaisto.Agent.Persistence.Repositories;
using Hephaisto.Agent.Pipeline;
using Hephaisto.Agent.Safety;
using Hephaisto.Core;
using Hephaisto.Core.Abstractions;
using Hephaisto.Core.Domain;
using Hephaisto.Core.Investigations;
using Hephaisto.Core.Notifications;
using Hephaisto.ServiceDefaults;
using Hephaisto.Agent.Observability;

namespace Hephaisto.Agent.Web;

/// <summary>What the list endpoint and the list page both narrow by.</summary>
public sealed record IncidentListQuery
{
    /// <summary>Exact state. Mutually exclusive with <see cref="OpenOnly"/>; state wins.</summary>
    public IncidentState? State { get; init; }

    /// <summary>The default view. "Open" is the seven live states, not "not resolved".</summary>
    public bool OpenOnly { get; init; }

    public SignalKind? Kind { get; init; }

    public string? Namespace { get; init; }

    /// <summary>
    /// Only incidents assigned to this person (#112).
    /// </summary>
    /// <remarks>
    /// The console's "mine" filter. Backed by a filtered index on <c>assigned_to</c>, because
    /// this runs on every page load - unlike <c>acknowledged_by</c>, which is only ever read
    /// back on a single incident and is therefore unindexed.
    /// </remarks>
    public string? AssignedTo { get; init; }

    /// <summary>
    /// Only incidents with a signal whose reason is this name - the <c>alertname</c> of an
    /// Alertmanager signal.
    /// </summary>
    public string? AlertName { get; init; }

    /// <summary>Only incidents no alert opened (v0.17.0-rc3): the incidents page's "no alert" group.</summary>
    public bool WithoutAlertName { get; init; }

    /// <summary>Only incidents whose newest signal is at or after this (v0.17.0-rc3).</summary>
    public DateTimeOffset? LastSignalAfter { get; init; }

    /// <summary>Only incidents quiet since this: their newest signal is before it (v0.17.0-rc3).</summary>
    public DateTimeOffset? LastSignalBefore { get; init; }

    public int Limit { get; init; } = 100;
}

/// <summary>
/// The read side of the human surface: every query the API endpoints and the Blazor pages
/// share, in one place.
/// </summary>
/// <remarks>
/// <para>
/// <b>Singleton over a scope factory, not a scoped service.</b> A Blazor Server component
/// lives as long as its circuit - hours, for a console left open on a wall display - and a
/// scoped dependency injected into one is captured for that entire lifetime. Injecting a
/// <see cref="HephaistoDbContext"/> into a page would therefore pin one connection and one
/// change tracker per open browser tab, and the tracker would slowly accumulate every
/// incident anyone ever looked at. Opening a scope per call gives each query a fresh context
/// that is disposed immediately, which is what a DbContext is built for.
/// </para>
/// <para>
/// Everything here is <c>AsNoTracking</c> and maps to the view records in
/// <c>ViewModels.cs</c> before the scope closes. Handing a tracked entity to a component
/// outliving its context is a lazy-load exception waiting for the first collapsed section
/// someone expands.
/// </para>
/// </remarks>
public sealed class IncidentQueries(
    IServiceScopeFactory scopes,
    IKillSwitch killSwitch,
    IIncidentNotifier notifier,
    WatchdogMonitor watchdog,
    Pipeline.InvestigationTracker tracker,
    Pipeline.InvestigationQueue queue,
    IOptionsMonitor<LlmBudgetOptions> budgetOptions,
    ConnectionHealthCache connections,
    IClock clock,
    ILogger<IncidentQueries> logger)
{
    private static readonly JsonSerializerOptions AuditJson = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<IncidentListItem>> ListAsync(IncidentListQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HephaistoDbContext>();

        var incidents = Filter(db.Incidents.AsNoTracking(), query);

        var limit = Math.Clamp(query.Limit, 1, 500);

        var rows = await incidents
            .OrderByDescending(i => i.OpenedAt)
            .Take(limit)
            .Select(i => new IncidentListItem
            {
                Id = i.Id,
                Title = i.Title,
                Kind = i.Kind,
                Severity = i.Severity,
                State = i.State,
                SuppressionReason = i.SuppressionReason,
                EscalationReason = i.EscalationReason,
                Namespace = i.Target.Namespace,
                TargetKind = i.Target.Kind,
                TargetName = i.Target.Name,
                OwnerKind = i.Target.OwnerKind,
                OwnerName = i.Target.OwnerName,
                AlertName = i.AlertName,
                OpenedAt = i.OpenedAt,
                LastSignalAt = i.LastSignalAt,
                ResolvedAt = i.ResolvedAt,
                SignalCount = i.Signals.Count,
                InvestigationCount = i.Investigations.Count,
                HasDiagnosis = i.Investigations.Any(v => v.Findings.Any()),
                AcknowledgedBy = i.AcknowledgedBy,
                AcknowledgedClaimedBy = i.AcknowledgedClaimedBy,
            })
            .ToListAsync(ct);

        // Joined after the query, not inside it: the projection above is translated to SQL,
        // and "is a worker running this right now" lives in this process's memory rather
        // than in any table.
        return [.. rows.Select(row =>
        {
            if (tracker.For(row.Id) is not { } live)
            {
                return row;
            }

            return row with
            {
                InProgress = new InvestigationProgressView
                {
                    Model = live.Model,
                    StartedAt = live.StartedAt,
                    Steps = live.Steps,
                    ToolCalls = live.ToolCalls,
                    CostUsd = live.CostUsd,
                    Activity = live.Activity,
                },
            };
        })];
    }

    /// <summary>What the list and its alert groups narrow by: <see cref="IncidentListQuery"/>.</summary>
    private static IQueryable<Incident> Filter(IQueryable<Incident> incidents, IncidentListQuery query)
    {
        if (query.State is { } state)
        {
            incidents = incidents.Where(i => i.State == state);
        }
        else if (query.OpenOnly)
        {
            // The mapped array, not Incident.IsOpen: that property has no backing column and
            // cannot appear in a translated query.
            incidents = incidents.Where(i => HephaistoDbContext.OpenStates.Contains(i.State));
        }

        if (query.Kind is { } kind)
        {
            incidents = incidents.Where(i => i.Kind == kind);
        }

        if (!string.IsNullOrWhiteSpace(query.AssignedTo))
        {
            var assignee = query.AssignedTo.Trim();
            incidents = incidents.Where(i => i.AssignedTo == assignee);
        }

        if (!string.IsNullOrWhiteSpace(query.Namespace))
        {
            var ns = query.Namespace.Trim();
            incidents = incidents.Where(i => i.Target.Namespace == ns);
        }

        if (query.AlertName is { } alertName)
        {
            // The incident's own alert (v0.17.0-rc3: indexed, what the page groups by), or any of its signals'.
            incidents = incidents.Where(i => i.AlertName == alertName || i.Signals.Any(s => s.Reason == alertName));
        }
        else if (query.WithoutAlertName)
        {
            incidents = incidents.Where(i => i.AlertName == null);
        }

        if (query.LastSignalAfter is { } signalAfter)
        {
            incidents = incidents.Where(i => i.LastSignalAt >= signalAfter);
        }

        if (query.LastSignalBefore is { } signalBefore)
        {
            incidents = incidents.Where(i => i.LastSignalAt < signalBefore);
        }

        return incidents;
    }

    /// <summary>
    /// The incidents the list's filter matches, grouped by the alert that opened them (v0.17.0-rc3),
    /// the largest first: how many, the newest signal, the oldest opening, how many escalated.
    /// What "most open incidents are noise" is checked against.
    /// </summary>
    public async Task<IReadOnlyList<IncidentAlertGroup>> AlertGroupsAsync(IncidentListQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HephaistoDbContext>();

        var groups = await Filter(db.Incidents.AsNoTracking(), query)
            .GroupBy(i => i.AlertName)
            .Select(g => new
            {
                g.Key,
                Count = g.Count(),
                Last = g.Max(i => i.LastSignalAt),
                First = g.Min(i => i.OpenedAt),
                Escalated = g.Count(i => i.State == IncidentState.Escalated),
            })
            .ToListAsync(ct);

        return [.. groups.Select(g => new IncidentAlertGroup(g.Key, g.Count, g.Last, g.First, g.Escalated))
            .OrderByDescending(g => g.Count).ThenByDescending(g => g.LastSignalAt)];
    }

    /// <summary>
    /// Closes one incident as noise or a false positive (v0.17.0-rc3): the ordinary close, with
    /// the verdict as its reason, and an entry in its alert's note when an alert opened it.
    /// </summary>
    public async Task<LifecycleResult> CloseAsNoiseAsync(Guid incidentId, string? alertName, NoiseVerdict verdict, string? text, string actor, CancellationToken ct)
    {
        var result = await CloseIncidentAsync(incidentId, actor, IncidentNoise.Reason(verdict, text), ct);

        if (result.Accepted && !string.IsNullOrWhiteSpace(alertName))
        {
            await AddAlertNoteEntryAsync(alertName, IncidentNoise.NoteEntry(verdict, 1, text), incidentId, actor, ct);
        }

        return result;
    }

    /// <summary>
    /// Closes every open incident of a filter as noise or a false positive (v0.17.0-rc3): the bulk
    /// close, a count first and then the count confirmed, and one entry in the alert's note for
    /// all of them when the filter is one alert.
    /// </summary>
    public async Task<BulkResult> CloseAsNoiseAsync(Mcp.McpIncidentFilter filter, NoiseVerdict verdict, string? text, string actor, int? expect, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var result = await CloseIncidentsAsync(filter, actor, IncidentNoise.Reason(verdict, text), expect, ct);

        if (!result.DryRun && result.Outcome == LifecycleOutcome.Applied && result.Changed > 0
            && filter.AlertName is { Length: > 0 } alert && !alert.EndsWith('*'))
        {
            await AddAlertNoteEntryAsync(alert, IncidentNoise.NoteEntry(verdict, result.Changed, text), null, actor, ct);
        }

        return result;
    }

    /// <summary>The distinct namespaces present in incident history, for the filter dropdown.</summary>
    public async Task<IReadOnlyList<string>> NamespacesAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HephaistoDbContext>();

        return await db.Incidents
            .AsNoTracking()
            .Select(i => i.Target.Namespace)
            .Distinct()
            .OrderBy(n => n)
            .ToListAsync(ct);
    }

    public async Task<IncidentDetailView?> GetDetailAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;

        var incidents = sp.GetRequiredService<IIncidentRepository>();
        var db = sp.GetRequiredService<HephaistoDbContext>();

        var incident = await incidents.GetWithDetailAsync(id, ct);

        if (incident is null)
        {
            return null;
        }

        // GetWithDetailAsync loads signals, transitions and actions. The investigation
        // aggregate is fetched separately rather than added to that method: it is four more
        // collection Includes, nobody but this page wants them, and widening a repository
        // method used on the ingest hot path to serve one screen is how a hot path gets slow.
        var investigations = await db.Investigations
            .AsNoTracking()
            .Where(v => v.IncidentId == id)
            .Include(v => v.Steps)
            .Include(v => v.Findings)
                .ThenInclude(f => f.Evidence)
            .Include(v => v.Plan!)
                .ThenInclude(p => p.Actions)
                    .ThenInclude(a => a.Verifications)
            .AsSplitQuery()
            .OrderBy(v => v.StartedAt)
            .ToListAsync(ct);

        var feedback = await db.HumanFeedback
            .AsNoTracking()
            .Where(f => f.IncidentId == id)
            .OrderByDescending(f => f.At)
            .ToListAsync(ct);

        return new IncidentDetailView
        {
            InProgress = tracker.For(incident.Id) is { } live
                ? new InvestigationProgressView
                {
                    Model = live.Model,
                    StartedAt = live.StartedAt,
                    Steps = live.Steps,
                    ToolCalls = live.ToolCalls,
                    CostUsd = live.CostUsd,
                    Activity = live.Activity,

                    // Mapped through the same MapStep the finished investigations use, so a
                    // step renders identically whether it is still running or was read back
                    // from Postgres. Two renderers for one thing is how they drift.
                    StepLog = [.. live.StepLog.Select(MapStep)],
                }
                : null,
            Id = incident.Id,
            Title = incident.Title,
            CorrelationKey = incident.CorrelationKey,
            Kind = incident.Kind,
            Severity = incident.Severity,
            State = incident.State,
            SuppressionReason = incident.SuppressionReason,
            EscalationReason = incident.EscalationReason,
            Target = TargetView.From(incident.Target),
            ModeAtOpen = incident.Mode,
            OpenedAt = incident.OpenedAt,
            LastSignalAt = incident.LastSignalAt,
            ResolvedAt = incident.ResolvedAt,
            QuarantinedUntil = incident.QuarantinedUntil,
            Resolution = incident.Resolution,
            ClosedBy = incident.ClosedBy,
            ClosedAt = incident.ClosedAt,
            AcknowledgedBy = incident.AcknowledgedBy,
            AcknowledgedAt = incident.AcknowledgedAt,
            AcknowledgedClaimedBy = incident.AcknowledgedClaimedBy,
            AssignedTo = incident.AssignedTo,
            AssignedBy = incident.AssignedBy,
            AssignedAt = incident.AssignedAt,
            AssignedClaimedBy = incident.AssignedClaimedBy,
            ClosedClaimedBy = incident.ClosedClaimedBy,
            Signals = [.. incident.Signals.OrderBy(s => s.FirstSeen).Select(MapSignal)],
            Transitions = [.. incident.Events.OrderBy(e => e.At).Select(MapTransition)],
            Investigations = [.. investigations.Select(MapInvestigation)],
            Actions = [.. incident.Actions.OrderBy(a => a.Id).Select(MapAction)],
            Feedback = [.. feedback.Select(MapFeedback)],
        };
    }

    /// <summary>
    /// Hybrid search over incident history: full text, vector similarity and trigrams.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The query embedding is generated here. It used to be passed as null on the grounds that
    /// generating one was the retrieval stream's work - which was true, and meant <b>the vector
    /// arm had never run once</b> despite the corpus being fully embedded and HNSW-indexed. The
    /// expensive half was paid for and the cheap half was missing.
    /// </para>
    /// <para>
    /// <see cref="IncidentEmbedder.EmbedAsync"/> returns null on any failure and caches by content
    /// hash, so a provider outage degrades this to the lexical and trigram arms rather than
    /// failing the page, and a repeated query costs nothing. That degradation is designed for:
    /// search returning worse results is useful, search that throws during an outage is not.
    /// </para>
    /// </remarks>
    public async Task<IncidentSearchResult> SearchAsync(
        string query,
        SearchFilter filter,
        int limit,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return IncidentSearchResult.Empty;
        }

        await using var scope = scopes.CreateAsyncScope();
        var search = scope.ServiceProvider.GetRequiredService<IncidentSearch>();
        var embedder = scope.ServiceProvider.GetRequiredService<IncidentEmbedder>();

        var queryEmbedding = await embedder.EmbedAsync(query, hash: null, ct);

        return await search.SearchAsync(query, queryEmbedding, filter, Math.Clamp(limit, 1, 100), ct);
    }

    /// <summary>
    /// The raw tool result behind a step. Null when the blob has expired.
    /// </summary>
    /// <param name="maxBytes">
    /// Clip length. The UI passes a small value because the alternative is streaming a
    /// megabyte of log through a SignalR circuit and asking the browser to lay it out as
    /// DOM, which freezes the tab on the page someone opened during an outage. The API
    /// endpoint passes the full length, because a script asking for the raw evidence wants
    /// the raw evidence.
    /// </param>
    public async Task<EvidenceBlobView?> GetBlobAsync(Guid id, int maxBytes, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HephaistoDbContext>();

        var blob = await db.EvidenceBlobs
            .AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == id, ct);

        if (blob is null)
        {
            return null;
        }

        var clipped = blob.Content.Length > maxBytes;

        return new EvidenceBlobView
        {
            Id = blob.Id,
            ContentType = blob.ContentType,
            Content = clipped ? blob.Content[..maxBytes] : blob.Content,
            TotalBytes = blob.Content.Length,
            Clipped = clipped,
            CreatedAt = blob.CreatedAt,
            ExpiresAt = blob.ExpiresAt,
        };
    }

    public async Task<AgentStatusView> GetStatusAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;

        var db = sp.GetRequiredService<HephaistoDbContext>();
        var modes = sp.GetRequiredService<IAgentModeStore>();
        var budget = sp.GetRequiredService<LlmBudgetService>();

        var mode = await modes.GetAsync(ct);
        var resolved = await killSwitch.ResolveAsync(ct);

        // Both counts hit ix_incidents_state_open, the partial index that keeps this
        // proportional to the live set rather than to all history.
        var open = await db.Incidents
            .AsNoTracking()
            .CountAsync(i => HephaistoDbContext.OpenStates.Contains(i.State), ct);

        var escalated = await db.Incidents
            .AsNoTracking()
            .CountAsync(i => i.State == IncidentState.Escalated, ct);

        var o = budgetOptions.CurrentValue;

        return new AgentStatusView
        {
            RunningInvestigations = [.. tracker.Running.Select(r => new InvestigationProgressView
            {
                Model = r.Model,
                StartedAt = r.StartedAt,
                Steps = r.Steps,
                ToolCalls = r.ToolCalls,
                CostUsd = r.CostUsd,
                Activity = r.Activity,
            })],
            QueuedInvestigations = queue.Depth,

            // The CONFIGURED ceiling - the Helm value, as it arrives on the env and ConfigMap
            // arms - and deliberately not the resolved mode, because the gap between the two
            // is the interesting part. "Configured Auto, running Observe" is the state an
            // operator most needs to see during an incident, and it is exactly what a single
            // mode field hides.
            //
            // Not the agent_mode row's mode column: nothing writes it, no arm reads it, and
            // it is seeded to Observe - so showing it would have told an operator the agent
            // was configured Observe while the chart said Auto.
            Mode = killSwitch.External.Effective,
            EffectiveMode = resolved.Effective,
            ModeDecidedBy = resolved.DecidedBy,
            ModeArms = [.. resolved.Arms.Select(a => a.Describe())],
            ModeConstrained = resolved.IsConstrained,
            RunawayLatched = mode.RunawayLatched,
            LatchReason = mode.LatchReason,
            LatchedAt = mode.LatchedAt,
            ModeChangedBy = mode.ChangedBy,
            ModeChangedAt = mode.ChangedAt,
            OpenIncidents = open,
            EscalatedIncidents = escalated,
            HourlyTokenUtilization = await budget.GetUtilizationAsync(LlmBudgetService.WindowHourTokens, ct),
            HourlyCostUtilization = await budget.GetUtilizationAsync(LlmBudgetService.WindowHourCost, ct),
            DailyCostUtilization = await budget.GetUtilizationAsync(LlmBudgetService.WindowDayCost, ct),
            WarnAtUtilization = o.WarnAtUtilization,
            WatchdogLastSeenAt = watchdog.LastSeenAt,
            WatchdogStale = watchdog.IsStale,
            WatchdogReceipts = watchdog.ReceiptCount,
            Connections = connections.Current,
            Now = clock.UtcNow,
            Version = BuildInfo.Version,
            Commit = BuildInfo.ShortCommit,
        };
    }

    /// <summary>
    /// Records a human's verdict. Returns null when the incident does not exist.
    /// </summary>
    /// <remarks>
    /// The feedback row and its audit event are staged into one <c>SaveChangesAsync</c>. The
    /// audit trail is where "who said this incident was a false positive" is answerable a
    /// year later, and a feedback row without one is a claim with no provenance.
    /// </remarks>
    public async Task<FeedbackView?> AddFeedbackAsync(
        Guid incidentId,
        bool helpful,
        bool? rootCauseCorrect,
        bool falsePositive,
        string? comment,
        string submittedBy,
        CancellationToken ct,
        AuditOrigin? origin = null)
    {
        var actor = submittedBy?.Trim() ?? string.Empty;
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        // A verdict on a diagnosis is the one quality signal not written by the model; the model
        // writing it would be grading itself.
        if (IncidentStateMachine.IsForbiddenGranter(actor))
        {
            throw new ArgumentException($"'{actor}' may not give feedback: it is a person's verdict on the agent.", nameof(submittedBy));
        }

        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;

        var db = sp.GetRequiredService<HephaistoDbContext>();
        var audit = sp.GetRequiredService<IAuditRepository>();

        // The kind comes back with the existence check rather than in a second round trip:
        // hephaisto.human.feedback carries it as a label, because "which failure mode do we
        // get wrong" is the question the false-positive rate is actually asked.
        var kind = await db.Incidents
            .Where(i => i.Id == incidentId)
            .Select(i => (SignalKind?)i.Kind)
            .FirstOrDefaultAsync(ct);

        if (kind is null)
        {
            return null;
        }

        var now = clock.UtcNow;

        var feedback = new HumanFeedback
        {
            IncidentId = incidentId,
            Helpful = helpful,
            RootCauseCorrect = rootCauseCorrect,
            FalsePositive = falsePositive,
            Comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim(),
            SubmittedBy = actor,
            At = now,
        };

        db.HumanFeedback.Add(feedback);

        audit.Enlist(new AuditEvent
        {
            At = now,
            Type = "feedback.submitted",
            IncidentId = incidentId,
            Actor = actor,
            Summary = $"{(helpful ? "helpful" : "not helpful")}"
                + (falsePositive ? ", false positive" : string.Empty)
                + (rootCauseCorrect is { } rc ? $", root cause {(rc ? "correct" : "wrong")}" : string.Empty),
            Detail = AuditOrigin.Attach(JsonSerializer.Serialize(
                new { helpful, rootCauseCorrect, falsePositive, comment = feedback.Comment },
                AuditJson), origin),
        });

        await db.SaveChangesAsync(ct);

        // After the save, not before: a counter incremented for a row that then failed to
        // commit would overstate the only externally-supplied quality signal the agent has.
        sp.GetRequiredService<HephaistoMetrics>().HumanFeedback(feedback, kind.Value);

        notifier.Publish(new IncidentLiveEvent
        {
            IncidentId = incidentId,
            Kind = IncidentLiveEventKind.FeedbackSubmitted,
            Detail = $"feedback from {actor}",
            At = now,
        });

        return MapFeedback(feedback);
    }

    /// <summary>
    /// Puts an incident that was never successfully diagnosed back on the investigation queue.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The recovery path for the outcomes that produce no answer: a provider overload, a step
    /// budget that ran out mid-thought, a stall. Before this existed those incidents were
    /// terminal - the console showed "escalated, investigation failed" and the only way to get
    /// another attempt was to make the alert fire again.
    /// </para>
    /// <para>
    /// <b>Every rejection is a distinct outcome, not a bool.</b> "Already running", "the kill
    /// switch is off" and "the queue is saturated" want three different things from the person
    /// who clicked, and collapsing them into false produces a button that does nothing and
    /// says nothing.
    /// </para>
    /// </remarks>
    public async Task<ReinvestigateResult> RequestReinvestigationAsync(
        Guid incidentId,
        string requestedBy,
        CancellationToken ct,
        AuditOrigin? origin = null)
    {
        var actor = requestedBy?.Trim() ?? string.Empty;
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        // Refused here with a reason, rather than by the state machine's exception, which reached
        // the caller as a 500.
        if (IncidentStateMachine.IsForbiddenGranter(actor))
        {
            return new ReinvestigateResult
            {
                Outcome = ReinvestigateOutcome.ForbiddenActor,
                Detail = $"'{actor}' may not request a re-investigation: a retry spends real tokens and needs a person to answer for it.",
            };
        }

        // AgentMode.Off is documented as "ingest nothing, investigate nothing. Full stop." A
        // hand-started retry is the one investigation a human can begin directly, so it is
        // also the one that would most visibly break that promise by ignoring the switch.
        var mode = await killSwitch.ResolveAsync(ct);

        if (mode.Effective == AgentMode.Off)
        {
            return new ReinvestigateResult
            {
                Outcome = ReinvestigateOutcome.Disabled,
                Detail = mode.Explain(),
            };
        }

        // Cheap and racy, and deliberately so. The authoritative guard is the state machine
        // below: an incident already Investigating is not a legal predecessor, so a retry that
        // slips past this check still cannot produce a second concurrent run. This exists to
        // give the common case a message that names the problem.
        if (tracker.IsRunning(incidentId))
        {
            return new ReinvestigateResult
            {
                Outcome = ReinvestigateOutcome.AlreadyRunning,
                Detail = "An investigation is already running for this incident.",
            };
        }

        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;

        var db = sp.GetRequiredService<HephaistoDbContext>();
        var audit = sp.GetRequiredService<IAuditRepository>();
        var stateMachine = sp.GetRequiredService<IncidentStateMachine>();

        var incident = await db.Incidents
            .Include(i => i.Events)
            .FirstOrDefaultAsync(i => i.Id == incidentId, ct);

        if (incident is null)
        {
            return new ReinvestigateResult { Outcome = ReinvestigateOutcome.NotFound };
        }

        var from = incident.State;
        var eventsBefore = incident.Events.Count;

        try
        {
            stateMachine.Reinvestigate(incident, "Re-investigation requested", actor);
        }
        catch (InvalidStateTransitionException ex)
        {
            return new ReinvestigateResult
            {
                Outcome = ReinvestigateOutcome.IllegalState,
                Detail = ex.Message,
            };
        }

        // ORDER IS LOAD-BEARING, for the same reason it is in InvestigationCoordinator. The
        // event the state machine just appended carries a client-assigned Guid.CreateVersion7
        // key, so EF concludes the row already exists and emits an UPDATE matching nothing.
        // This has to run before any save touches the graph.
        db.TrackNewIncidentChildren(incident, eventsBefore);

        audit.Enlist(new AuditEvent
        {
            At = clock.UtcNow,
            Type = "investigation.requeued",
            IncidentId = incidentId,
            Actor = actor,
            Summary = $"re-investigation requested from {from}",
            Detail = AuditOrigin.Attach(JsonSerializer.Serialize(new { from = from.ToString(), mode = mode.Effective.ToString() }, AuditJson), origin),
        });

        await db.SaveChangesAsync(ct);

        // Enqueued only after the commit. The worker resolves the incident by id from its own
        // scope, so handing it one whose Investigating state has not landed yet is a race it
        // would lose by reading the old state and doing nothing.
        if (!queue.TryEnqueue(incidentId))
        {
            // The state is already committed, so this incident is now Investigating with
            // nothing working it. That is precisely the situation StrandedIncidentRequeue
            // sweeps up on the next restart, so it is recoverable rather than lost - but say
            // so plainly instead of reporting success.
            return new ReinvestigateResult
            {
                Outcome = ReinvestigateOutcome.QueueFull,
                Detail = "The investigation queue is saturated. The incident is marked "
                    + "Investigating and will be picked up by the stranded-incident sweep.",
            };
        }

        notifier.Publish(new IncidentLiveEvent
        {
            IncidentId = incidentId,
            Kind = IncidentLiveEventKind.StateChanged,
            State = IncidentState.Investigating,
            Detail = $"re-investigation requested by {actor}",
            At = clock.UtcNow,
        });

        return new ReinvestigateResult { Outcome = ReinvestigateOutcome.Queued };
    }

    /// <summary>
    /// Approves or denies a single proposed action, and executes it if approved.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Approving goes through <see cref="IActionExecutor"/>, which goes through
    /// <see cref="IActionRepository.TryAdmitActionAsync"/>. That is not a style preference:
    /// the budget check, the cooldown check, the kill-switch check and the INSERT are one
    /// Serializable transaction, and a component that wrote <c>State = Executed</c> and called
    /// the Kubernetes API itself would bypass every one of them. Components/README.md has said
    /// so since before there was anything to approve.
    /// </para>
    /// <para>
    /// The approval is recorded and committed BEFORE the action runs, so an execution can
    /// never exist without the row saying who authorised it.
    /// </para>
    /// </remarks>
    public async Task<ApprovalResult> DecideActionAsync(
        Guid incidentId,
        Guid actionId,
        bool approve,
        string decidedBy,
        ApprovalSource source,
        CancellationToken ct)
    {
        var actor = decidedBy?.Trim() ?? string.Empty;
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        // A model must not be able to approve its own plan by putting a name in a field. The
        // state machine already refuses these as granters of a Resolved; approval is the same
        // question one step earlier.
        if (IncidentStateMachine.IsForbiddenGranter(actor))
        {
            return new ApprovalResult
            {
                Outcome = ApprovalOutcome.ForbiddenActor,
                Detail = $"'{actor}' is a model identity and may not approve an action.",
            };
        }

        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;

        var db = sp.GetRequiredService<HephaistoDbContext>();
        var audit = sp.GetRequiredService<IAuditRepository>();

        var action = await db.AgentActions.FirstOrDefaultAsync(
            a => a.Id == actionId && a.IncidentId == incidentId, ct);

        if (action is null)
        {
            return new ApprovalResult { Outcome = ApprovalOutcome.NotFound };
        }

        if (action.State != ActionState.AwaitingApproval)
        {
            // Covers the double-click and the two-operators race. Deliberately not idempotent-
            // silent: "already approved" and "approved" must not look the same to whoever is
            // pressing the button during an incident.
            return new ApprovalResult
            {
                Outcome = ApprovalOutcome.NotAwaitingApproval,
                Detail = $"This action is {action.State}, not awaiting approval.",
            };
        }

        var incident = await db.Incidents
            .Include(i => i.Events)
            .FirstOrDefaultAsync(i => i.Id == incidentId, ct);

        if (incident is null)
        {
            return new ApprovalResult { Outcome = ApprovalOutcome.NotFound };
        }

        var eventsBefore = incident.Events.Count;

        if (!approve)
        {
            action.State = ActionState.Denied;
            action.ApprovedBy = null;
            action.ApprovalSource = ApprovalSource.NotApplicable;
            action.DecisionReasons = [.. action.DecisionReasons, $"denied by {actor}"];

            try
            {
                sp.GetRequiredService<IncidentStateMachine>()
                    .Escalate(incident, EscalationReason.PolicyDenied, $"{action.Type} denied by {actor}");
            }
            catch (InvalidStateTransitionException ex)
            {
                return NoLongerDecidable(ex);
            }

            db.TrackNewIncidentChildren(incident, eventsBefore);

            audit.Enlist(new AuditEvent
            {
                At = clock.UtcNow,
                Type = "action.refused",
                IncidentId = incidentId,
                ActionId = actionId,
                Actor = actor,
                Summary = $"{action.Type} denied by a human",
            });

            await db.SaveChangesAsync(ct);

            notifier.Publish(new IncidentLiveEvent
            {
                IncidentId = incidentId,
                Kind = IncidentLiveEventKind.StateChanged,
                State = incident.State,
                Detail = $"{action.Type} denied by {actor}",
            });

            return new ApprovalResult { Outcome = ApprovalOutcome.Denied, Detail = $"{action.Type} denied." };
        }

        action.State = ActionState.Approved;
        action.ApprovedBy = actor;
        action.ApprovalSource = source;
        action.ApprovedAt = clock.UtcNow;

        try
        {
            sp.GetRequiredService<IncidentStateMachine>()
                .BeginActing(incident, $"{action.Type} approved by {actor}");
        }
        catch (InvalidStateTransitionException ex)
        {
            return NoLongerDecidable(ex);
        }

        db.TrackNewIncidentChildren(incident, eventsBefore);

        audit.Enlist(new AuditEvent
        {
            At = clock.UtcNow,
            Type = "action.approved",
            IncidentId = incidentId,
            ActionId = actionId,
            Actor = actor,
            Summary = $"{action.Type} approved via {source}",
        });

        await db.SaveChangesAsync(ct);

        // Only now. Admission re-reads the kill switch and every budget inside its own
        // transaction, so this cannot be the thing that authorises it - but the row saying a
        // human said yes is durable before anything touches the cluster.
        var result = await sp.GetRequiredService<IActionExecutor>()
            .ExecuteAsync(action, ct)
            .ConfigureAwait(false);

        notifier.Publish(new IncidentLiveEvent
        {
            IncidentId = incidentId,
            Kind = IncidentLiveEventKind.StateChanged,
            State = incident.State,
            Detail = $"{action.Type}: {result.Outcome}",
        });

        logger.LogInformation(
            "{Action} on incident {IncidentId} approved by {Actor} via {Source}: {Outcome}",
            action.Type, incidentId, actor, source, result.Outcome);

        return new ApprovalResult
        {
            Outcome = result.Outcome == ActionExecutionOutcome.Executed
                ? ApprovalOutcome.Executed
                : ApprovalOutcome.ExecutionRefused,
            Detail = result.Detail ?? $"{action.Type} {result.Outcome}",
            DryRun = result.DryRun,
        };
    }

    /// <summary>
    /// The action still says it is waiting and its incident has moved on - a person closed it,
    /// or another action of the same plan was decided first - so the state machine will not take
    /// the decision.
    /// </summary>
    /// <remarks>
    /// A person's close does not expire the incident's waiting actions the way a cleared alert
    /// does (<c>IncidentTriage</c>), so this is reachable from an ordinary sequence of clicks.
    /// Nothing has been saved when this is reached: the scope that tracked the half-made decision
    /// is discarded with it. This used to leave as the state machine's exception, which the
    /// console's API answered as a 500 and a click on a stale Teams card (#124) would have too. It
    /// is the same answer as the double-click, for the same reason: nothing is waiting any more.
    /// </remarks>
    private static ApprovalResult NoLongerDecidable(InvalidStateTransitionException ex) => new()
    {
        Outcome = ApprovalOutcome.NotAwaitingApproval,
        Detail = $"The incident is {ex.From}, so nothing on it is waiting for a decision any more.",
    };

    /// <summary>
    /// Clears the runaway latch, restoring whatever mode the deployment already grants.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the only write in the product that touches the kill switch, and it is
    /// deliberately the weakest one possible: it cannot name a mode, and it cannot raise the
    /// agent above the ceiling the Helm values set. Clearing the latch is an acknowledgement -
    /// "I have looked at why this tripped" - not a configuration change, which is why it can
    /// live behind a button while setting the mode cannot.
    /// </para>
    /// <para>
    /// It writes <c>mode.changed</c>. That audit type has been named in
    /// <c>Core/Domain/Audit.cs</c> as something the trail records since before anything wrote
    /// one; this is the first thing that does. An unaudited re-arm would be the single most
    /// important unattributed event in the system - the moment autonomy came back.
    /// </para>
    /// </remarks>
    public async Task<ReArmResult> ReArmAsync(string requestedBy, CancellationToken ct)
    {
        var actor = requestedBy?.Trim() ?? string.Empty;
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;

        var modes = sp.GetRequiredService<IAgentModeStore>();
        var audit = sp.GetRequiredService<IAuditRepository>();

        var row = await modes.GetRowOrDefaultAsync(ct);

        if (row is null or { RunawayLatched: false })
        {
            // Not an error, and not silently a success either. A button that reports "done"
            // when it did nothing teaches an operator that pressing it is meaningless.
            return new ReArmResult
            {
                Outcome = ReArmOutcome.NotLatched,
                Detail = "The runaway latch is not set; there is nothing to clear.",
            };
        }

        var reason = row.LatchReason;
        var latchedAt = row.LatchedAt;

        // Enlisted BEFORE the re-arm, because ReArmAsync is what saves. Both land in one
        // commit on the scope's shared DbContext, so there is no window in which the latch is
        // cleared and no row says who cleared it.
        audit.Enlist(new AuditEvent
        {
            At = clock.UtcNow,
            Type = "mode.changed",
            Actor = actor,
            Summary = "runaway latch cleared",
            Detail = JsonSerializer.Serialize(
                new { latchReason = reason, latchedAt, clearedBy = actor },
                AuditJson),
        });

        // Same commit again, and for a sharper reason than the audit row: an operator who
        // clears the latch is the one person who already knows. Everybody else finds out
        // because this row rides along with it.
        sp.GetRequiredService<IAgentEventNotifier>().Enlist(
            NotificationEvent.ModeChanged,
            Severity.Critical,
            "Autonomy re-armed",
            $"The runaway latch was cleared by {actor}. It was latched for: {reason ?? "unknown reason"}.",
            clock.UtcNow);

        await modes.ReArmAsync(actor, ct);

        var resolved = await killSwitch.ResolveAsync(ct);

        logger.LogWarning(
            "Runaway latch cleared by {Actor}; the agent is now {Mode}. It was latched for: {Reason}",
            actor, resolved.Effective, reason ?? "unknown reason");

        return new ReArmResult
        {
            Outcome = ReArmOutcome.ReArmed,
            Detail = $"Latch cleared. The agent is now {resolved.Effective}, bound by {resolved.DecidedBy}.",
            EffectiveMode = resolved.Effective,
        };
    }

    // ------------------------------------------------------------------
    // Mapping
    // ------------------------------------------------------------------

    private static SignalView MapSignal(Signal s) => new()
    {
        Id = s.Id,
        Source = s.Source,
        Kind = s.Kind,
        Severity = s.Severity,
        Reason = s.Reason,
        Message = s.Message,
        FirstSeen = s.FirstSeen,
        LastSeen = s.LastSeen,
        Count = s.Count,
        Labels = s.Labels,
        Target = TargetView.From(s.Target),
    };

    private static TransitionView MapTransition(IncidentEvent e) => new()
    {
        Id = e.Id,
        From = e.From,
        To = e.To,
        Reason = e.Reason,
        At = e.At,
        TraceId = e.TraceId,
    };

    private static InvestigationView MapInvestigation(Investigation v)
    {
        var steps = v.Steps.OrderBy(s => s.Ordinal).ToList();

        // Built once per investigation so evidence can name the step it cites by ordinal.
        // Resolving it per evidence item would be quadratic on the one page that renders a
        // hundred steps and a hundred citations.
        var ordinalByStepId = steps.ToDictionary(s => s.Id, s => s.Ordinal);

        return new InvestigationView
        {
            Id = v.Id,
            TraceId = v.TraceId,
            ModelId = v.ModelId,
            Executor = v.Executor ?? InvestigationExecutors.InProcess,
            StartedAt = v.StartedAt,
            CompletedAt = v.CompletedAt,
            TerminationReason = v.TerminationReason,
            StepsUsed = v.StepsUsed,
            ToolCallsUsed = v.ToolCallsUsed,
            InputTokens = v.InputTokens,
            OutputTokens = v.OutputTokens,
            CostUsd = v.CostUsd,
            Confidence = v.Confidence,
            Error = v.Error,
            Steps = [.. steps.Select(MapStep)],
            Findings =
            [
                .. v.Findings
                    .OrderByDescending(f => f.IsPrimary)
                    .ThenByDescending(f => f.Confidence)
                    .Select(f => MapFinding(f, ordinalByStepId)),
            ],
            Plan = v.Plan is { } plan ? MapPlan(plan) : null,
        };
    }

    private static StepView MapStep(InvestigationStep s) => new()
    {
        Id = s.Id,
        Ordinal = s.Ordinal,
        Kind = s.Kind,
        ToolName = s.ToolName,
        ToolServer = s.ToolServer,
        Arguments = s.Arguments,
        ResultDigest = s.ResultDigest,
        RawBlobId = s.RawBlobId,
        ResultTruncated = s.ResultTruncated,
        ResultBytes = s.ResultBytes,
        DurationMs = s.DurationMs,
        InputTokens = s.InputTokens,
        OutputTokens = s.OutputTokens,
        CostUsd = s.CostUsd,
        Failed = s.Failed,
        Error = s.Error,
        At = s.At,
    };

    private static FindingView MapFinding(Finding f, IReadOnlyDictionary<Guid, int> ordinalByStepId) => new()
    {
        Id = f.Id,
        Category = f.Category,
        Hypothesis = f.Hypothesis,
        Confidence = f.Confidence,
        IsPrimary = f.IsPrimary,
        Evidence =
        [
            .. f.Evidence.Select(e => new EvidenceView
            {
                Id = e.Id,
                StepId = e.StepId,
                StepOrdinal = ordinalByStepId.TryGetValue(e.StepId, out var ordinal) ? ordinal : null,
                Excerpt = e.Excerpt,
                SourceUri = e.SourceUri,
            }),
        ],
        CodeRefs = [.. f.CodeRefs],
    };

    private static PlanView MapPlan(ActionPlan p) => new()
    {
        Id = p.Id,
        Summary = p.Summary,
        NoActionRequired = p.NoActionRequired,
        CreatedAt = p.CreatedAt,
        Actions = [.. p.Actions.OrderBy(a => a.Id).Select(MapAction)],
    };

    private static ActionView MapAction(AgentAction a) => new()
    {
        Id = a.Id,
        Type = a.Type,
        Target = TargetView.From(a.Target),
        Arguments = a.Arguments,
        Risk = a.Risk,
        State = a.State,
        PredictedEffect = a.PredictedEffect,
        RollbackSpec = a.RollbackSpec,
        Decision = a.Decision,
        DecisionReasons = a.DecisionReasons,
        DryRun = a.DryRun,
        ModeAtExecution = a.ModeAtExecution,
        ApprovedBy = a.ApprovedBy,
        ApprovalSource = a.ApprovalSource,
        ExecutedAt = a.ExecutedAt,
        Outcome = a.Outcome,
        Error = a.Error,
        Verifications = [.. a.Verifications.OrderBy(v => v.Attempt).Select(MapVerification)],
    };

    private static VerificationView MapVerification(Verification v) => new()
    {
        Id = v.Id,
        Attempt = v.Attempt,
        DueAt = v.DueAt,
        RanAt = v.RanAt,
        Outcome = v.Outcome,
        Checks = v.Checks,
        Detail = v.Detail,
    };

    private static FeedbackView MapFeedback(HumanFeedback f) => new()
    {
        Id = f.Id,
        Helpful = f.Helpful,
        RootCauseCorrect = f.RootCauseCorrect,
        FalsePositive = f.FalsePositive,
        Comment = f.Comment,
        SubmittedBy = f.SubmittedBy,
        At = f.At,
    };
    /// <summary>
    /// Closes an incident: a human is done with it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The gap this fills (backlog #109): before <see cref="IncidentState.Closed"/> existed, the
    /// only terminal exits were <c>Resolved</c> - which only verification may grant, after an
    /// action the agent took worked - and <c>Expired</c>, which had no caller. On an Observe
    /// install the agent never acts, so every incident escalated and <c>Escalated</c> counts as
    /// open. The open count climbed for as long as the process ran and nothing could bring it
    /// down.
    /// </para>
    /// <para>
    /// No kill-switch check, unlike <see cref="RequestReinvestigationAsync"/>. That one starts
    /// work and spends tokens, so <c>AgentMode.Off</c> must be able to stop it; this one stops
    /// work. Refusing to let an operator tidy their own incident list because the agent is
    /// switched off would be the switch working against the person holding it.
    /// </para>
    /// </remarks>
    public async Task<LifecycleResult> CloseIncidentAsync(
        Guid incidentId,
        string closedBy,
        string reason,
        CancellationToken ct,
        AuditOrigin? origin = null)
    {
        var actor = closedBy?.Trim() ?? string.Empty;
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        if (IncidentStateMachine.IsForbiddenGranter(actor))
        {
            return new LifecycleResult
            {
                Outcome = LifecycleOutcome.ForbiddenActor,
                Detail = $"'{actor}' may not close an incident: closing is a human judgement.",
            };
        }

        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;

        var db = sp.GetRequiredService<HephaistoDbContext>();
        var audit = sp.GetRequiredService<IAuditRepository>();
        var stateMachine = sp.GetRequiredService<IncidentStateMachine>();

        var incident = await db.Incidents
            .Include(i => i.Events)
            .FirstOrDefaultAsync(i => i.Id == incidentId, ct);

        if (incident is null)
        {
            return new LifecycleResult { Outcome = LifecycleOutcome.NotFound };
        }

        var note = string.IsNullOrWhiteSpace(reason) ? "Closed by an operator" : reason.Trim();

        if (CloseTracked(db, audit, stateMachine, incident, actor, note, origin, bulk: null) is { } refused)
        {
            return new LifecycleResult { Outcome = LifecycleOutcome.IllegalState, Detail = refused };
        }

        await db.SaveChangesAsync(ct);

        AnnounceClosed(sp.GetRequiredService<HephaistoMetrics>(), incident, actor);

        return new LifecycleResult { Outcome = LifecycleOutcome.Applied, Detail = note };
    }

    /// <summary>
    /// Stages one closure into the unit of work: the transition, its event and its audit row.
    /// Returns why not, for an incident the state machine will not close.
    /// </summary>
    private string? CloseTracked(
        HephaistoDbContext db,
        IAuditRepository audit,
        IncidentStateMachine stateMachine,
        Incident incident,
        string actor,
        string note,
        AuditOrigin? origin,
        string? bulk)
    {
        var from = incident.State;
        var eventsBefore = incident.Events.Count;

        try
        {
            stateMachine.Close(incident, note, actor);
        }
        catch (InvalidStateTransitionException ex)
        {
            return ex.Message;
        }

        // Before any save touches the graph - the appended event carries a client-assigned
        // Guid.CreateVersion7 key, so EF would otherwise emit an UPDATE matching nothing.
        db.TrackNewIncidentChildren(incident, eventsBefore);
        incident.ClosedClaimedBy = origin?.ClaimedBy;

        audit.Enlist(new AuditEvent
        {
            At = clock.UtcNow,
            Type = "incident.closed",
            IncidentId = incident.Id,
            Actor = actor,
            Summary = bulk is null ? $"closed from {from}" : $"closed from {from}, with {bulk}",
            Detail = AuditOrigin.Attach(JsonSerializer.Serialize(new { from = from.ToString(), reason = note, bulk }, AuditJson), origin),
        });

        return null;
    }

    /// <summary>After the save: the closed counter and the live event, as every ending does.</summary>
    private void AnnounceClosed(HephaistoMetrics metrics, Incident incident, string actor)
    {
        // Every other path that ends an incident records it; this one did not, so every incident
        // a person closed stayed in hephaisto.incidents.open for good (#154).
        metrics.IncidentClosed(incident.Kind, incident.Severity, IncidentState.Closed, clock.UtcNow - incident.OpenedAt);

        notifier.Publish(new IncidentLiveEvent
        {
            IncidentId = incident.Id,
            Kind = IncidentLiveEventKind.StateChanged,
            State = IncidentState.Closed,
            Detail = $"closed by {actor}",
            At = clock.UtcNow,
        });
    }

    /// <summary>The most one bulk close takes. More than this is narrowed, not paged.</summary>
    public const int BulkCloseCeiling = 1_000;

    /// <summary>
    /// Closes every open incident a filter matches, or says how many it would (#161).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Clearing production on 2026-09-29 took 326 separate closes through a gateway, in a script.
    /// </para>
    /// <para>
    /// <b>Two calls, and the second names the first's count.</b> Without <paramref name="expect"/>
    /// nothing closes: the answer is the count and the oldest few. With it, the incidents close
    /// only if exactly that many still match - a filter typed slightly wrong, or a backlog that
    /// grew in between, is refused rather than closed. Only open incidents are ever matched.
    /// </para>
    /// <para>
    /// One audit row and one transition per incident, as the single close writes them, each
    /// carrying the filter - so the trail of any one incident says it went in a bulk close and
    /// which. One transaction: all of them close or none does.
    /// </para>
    /// </remarks>
    public async Task<BulkResult> CloseIncidentsAsync(
        Mcp.McpIncidentFilter filter,
        string closedBy,
        string reason,
        int? expect,
        CancellationToken ct,
        AuditOrigin? origin = null)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var actor = closedBy?.Trim() ?? string.Empty;
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        if (IncidentStateMachine.IsForbiddenGranter(actor))
        {
            return BulkResult.Refused(LifecycleOutcome.ForbiddenActor, $"'{actor}' may not close an incident: closing is a human judgement.");
        }

        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<HephaistoDbContext>();

        var open = filter.Apply(db.Incidents).Where(i => HephaistoDbContext.OpenStates.Contains(i.State));
        var matched = await open.CountAsync(ct);

        if (expect is null)
        {
            var sample = await open
                .AsNoTracking()
                .OrderBy(i => i.OpenedAt)
                .Take(20)
                .Select(i => new BulkRow(i.Id, i.Title, i.State, i.OpenedAt))
                .ToListAsync(ct);

            return new BulkResult { DryRun = true, Matched = matched, Sample = sample };
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            return BulkResult.Refused(LifecycleOutcome.IllegalState, "Give the reason: it is written to every one of them.", matched);
        }

        if (matched != expect)
        {
            return BulkResult.Refused(
                LifecycleOutcome.IllegalState,
                $"{matched} open incidents match now, not the {expect} that were expected. Nothing was closed; look again and name the new count.",
                matched);
        }

        if (matched > BulkCloseCeiling)
        {
            return BulkResult.Refused(
                LifecycleOutcome.IllegalState,
                $"{matched} is more than one bulk close takes ({BulkCloseCeiling}). Narrow the filter - a time range does it - and close in parts.",
                matched);
        }

        var audit = sp.GetRequiredService<IAuditRepository>();
        var stateMachine = sp.GetRequiredService<IncidentStateMachine>();
        var note = reason.Trim();
        var bulk = $"{matched - 1} others ({filter.Describe()})";

        var incidents = await open.Include(i => i.Events).OrderBy(i => i.OpenedAt).ToListAsync(ct);
        var closed = new List<Incident>(incidents.Count);

        foreach (var incident in incidents)
        {
            if (CloseTracked(db, audit, stateMachine, incident, actor, note, origin, bulk) is null)
            {
                closed.Add(incident);
            }
        }

        await db.SaveChangesAsync(ct);

        var metrics = sp.GetRequiredService<HephaistoMetrics>();

        foreach (var incident in closed)
        {
            AnnounceClosed(metrics, incident, actor);
        }

        logger.LogInformation(
            "{Actor} closed {Count} incidents at once ({Filter}): {Reason}", actor, closed.Count, filter.Describe(), note);

        return new BulkResult { DryRun = false, Matched = matched, Changed = closed.Count };
    }

    /// <summary>
    /// Acknowledges every open incident a filter matches that nobody has acknowledged yet, or
    /// says how many it would.
    /// </summary>
    /// <remarks>
    /// The shape of <see cref="CloseIncidentsAsync"/>: no <paramref name="expect"/> counts, and
    /// with it the count has to hold. <b>An incident somebody already holds is left alone.</b>
    /// Acknowledging one of those is a takeover, which is a decision about one incident and one
    /// colleague, never something to do to a list. Not behind the approver role, as the single
    /// acknowledge is not: it says "I have seen these", and changes no state.
    /// </remarks>
    public async Task<BulkResult> AcknowledgeIncidentsAsync(
        Mcp.McpIncidentFilter filter,
        string actorName,
        int? expect,
        CancellationToken ct,
        AuditOrigin? origin = null)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var actor = actorName?.Trim() ?? string.Empty;
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        if (IncidentStateMachine.IsForbiddenGranter(actor))
        {
            return BulkResult.Refused(
                LifecycleOutcome.ForbiddenActor,
                $"'{actor}' may not acknowledge an incident: the point is that a person is looking at it.");
        }

        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<HephaistoDbContext>();

        var unheld = filter.Apply(db.Incidents)
            .Where(i => HephaistoDbContext.OpenStates.Contains(i.State) && i.AcknowledgedBy == null);
        var matched = await unheld.CountAsync(ct);

        if (expect is null)
        {
            var sample = await unheld
                .AsNoTracking()
                .OrderBy(i => i.OpenedAt)
                .Take(20)
                .Select(i => new BulkRow(i.Id, i.Title, i.State, i.OpenedAt))
                .ToListAsync(ct);

            return new BulkResult { DryRun = true, Matched = matched, Sample = sample };
        }

        if (matched != expect)
        {
            return BulkResult.Refused(
                LifecycleOutcome.IllegalState,
                $"{matched} unacknowledged open incidents match now, not the {expect} that were expected. Nothing was acknowledged; look again.",
                matched);
        }

        if (matched > BulkCloseCeiling)
        {
            return BulkResult.Refused(
                LifecycleOutcome.IllegalState,
                $"{matched} is more than one bulk acknowledge takes ({BulkCloseCeiling}). Narrow the filter.",
                matched);
        }

        var audit = sp.GetRequiredService<IAuditRepository>();
        var stateMachine = sp.GetRequiredService<IncidentStateMachine>();
        var bulk = $"{matched - 1} others ({filter.Describe()})";

        var incidents = await unheld.OrderBy(i => i.OpenedAt).ToListAsync(ct);

        foreach (var incident in incidents)
        {
            stateMachine.Acknowledge(incident, actor);
            incident.AcknowledgedClaimedBy = origin?.ClaimedBy;

            audit.Enlist(new AuditEvent
            {
                At = clock.UtcNow,
                Type = "incident.acknowledged",
                IncidentId = incident.Id,
                Actor = actor,
                Summary = $"acknowledged, with {bulk}",
                Detail = AuditOrigin.Attach(JsonSerializer.Serialize(
                    new { state = incident.State.ToString(), previousHolder = (string?)null, bulk }, AuditJson), origin),
            });
        }

        await db.SaveChangesAsync(ct);

        foreach (var incident in incidents)
        {
            notifier.Publish(new IncidentLiveEvent
            {
                IncidentId = incident.Id,
                Kind = IncidentLiveEventKind.Acknowledged,
                State = incident.State,
                Detail = $"acknowledged by {actor}",
                At = clock.UtcNow,
            });
        }

        logger.LogInformation(
            "{Actor} acknowledged {Count} incidents at once ({Filter}).", actor, incidents.Count, filter.Describe());

        return new BulkResult { DryRun = false, Matched = matched, Changed = incidents.Count };
    }

    /// <summary>
    /// Makes an incident somebody's job, or hands it back to the pool.
    /// </summary>
    /// <remarks>
    /// Two actors: the assignee, who is named in the request, and the assigner, who comes from
    /// the token. Assigning does not acknowledge on the assignee's behalf - see
    /// <c>IncidentStateMachine.Assign</c> for why that separation is the feature rather than an
    /// omission.
    /// </remarks>
    public async Task<LifecycleResult> AssignIncidentAsync(
        Guid incidentId,
        string? assignee,
        string assignedBy,
        CancellationToken ct,
        AuditOrigin? origin = null)
    {
        var actor = assignedBy?.Trim() ?? string.Empty;
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        if (IncidentStateMachine.IsForbiddenGranter(actor))
        {
            return new LifecycleResult
            {
                Outcome = LifecycleOutcome.ForbiddenActor,
                Detail = $"'{actor}' may not assign an incident: whose job something is, is a human call.",
            };
        }

        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;

        var db = sp.GetRequiredService<HephaistoDbContext>();
        var audit = sp.GetRequiredService<IAuditRepository>();
        var stateMachine = sp.GetRequiredService<IncidentStateMachine>();

        var incident = await db.Incidents.FirstOrDefaultAsync(i => i.Id == incidentId, ct);

        if (incident is null)
        {
            return new LifecycleResult { Outcome = LifecycleOutcome.NotFound };
        }

        var previous = incident.AssignedTo;

        try
        {
            stateMachine.Assign(incident, assignee, actor);
        }
        catch (InvalidOperationException ex)
        {
            return new LifecycleResult { Outcome = LifecycleOutcome.IllegalState, Detail = ex.Message };
        }

        incident.AssignedClaimedBy = origin?.ClaimedBy;

        audit.Enlist(new AuditEvent
        {
            At = clock.UtcNow,
            Type = "incident.assigned",
            IncidentId = incidentId,
            Actor = actor,
            Summary = incident.AssignedTo is null
                ? $"unassigned (was {previous ?? "nobody"})"
                : $"assigned to {incident.AssignedTo}",
            Detail = AuditOrigin.Attach(JsonSerializer.Serialize(
                new { assignedTo = incident.AssignedTo, previous }, AuditJson), origin),
        });

        await db.SaveChangesAsync(ct);

        notifier.Publish(new IncidentLiveEvent
        {
            IncidentId = incidentId,
            Kind = IncidentLiveEventKind.Assigned,
            State = incident.State,
            Detail = incident.AssignedTo is null
                ? $"unassigned by {actor}"
                : $"assigned to {incident.AssignedTo} by {actor}",
            At = clock.UtcNow,
        });

        return new LifecycleResult { Outcome = LifecycleOutcome.Applied, Detail = incident.AssignedTo };
    }

    /// <summary>
    /// Records that a person has picked an incident up. Changes no state.
    /// </summary>
    /// <remarks>
    /// The first thing an on-call engineer needs and the cheapest thing to offer: "I have seen
    /// this" long before "this is dealt with". Overwriting an existing acknowledgement is
    /// allowed and is what a handover looks like, so the audit event records the previous holder
    /// rather than the write being rejected.
    /// </remarks>
    public async Task<LifecycleResult> AcknowledgeIncidentAsync(
        Guid incidentId,
        string actorName,
        CancellationToken ct,
        AuditOrigin? origin = null)
    {
        var actor = actorName?.Trim() ?? string.Empty;
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        if (IncidentStateMachine.IsForbiddenGranter(actor))
        {
            return new LifecycleResult
            {
                Outcome = LifecycleOutcome.ForbiddenActor,
                Detail = $"'{actor}' may not acknowledge an incident: the point is that a person is looking at it.",
            };
        }

        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;

        var db = sp.GetRequiredService<HephaistoDbContext>();
        var audit = sp.GetRequiredService<IAuditRepository>();
        var stateMachine = sp.GetRequiredService<IncidentStateMachine>();

        var incident = await db.Incidents.FirstOrDefaultAsync(i => i.Id == incidentId, ct);

        if (incident is null)
        {
            return new LifecycleResult { Outcome = LifecycleOutcome.NotFound };
        }

        var previous = incident.AcknowledgedBy;

        try
        {
            stateMachine.Acknowledge(incident, actor);
        }
        catch (InvalidOperationException ex)
        {
            // Terminal incidents need nobody to pick them up.
            return new LifecycleResult { Outcome = LifecycleOutcome.IllegalState, Detail = ex.Message };
        }

        incident.AcknowledgedClaimedBy = origin?.ClaimedBy;

        audit.Enlist(new AuditEvent
        {
            At = clock.UtcNow,
            Type = "incident.acknowledged",
            IncidentId = incidentId,
            Actor = actor,
            Summary = previous is null ? "acknowledged" : $"taken over from {previous}",
            Detail = AuditOrigin.Attach(JsonSerializer.Serialize(
                new { state = incident.State.ToString(), previousHolder = previous }, AuditJson), origin),
        });

        await db.SaveChangesAsync(ct);

        notifier.Publish(new IncidentLiveEvent
        {
            IncidentId = incidentId,
            Kind = IncidentLiveEventKind.Acknowledged,
            State = incident.State,
            Detail = $"acknowledged by {actor}",
            At = clock.UtcNow,
        });

        return new LifecycleResult { Outcome = LifecycleOutcome.Applied, Detail = actor };
    }

    // ------------------------------------------------------------------
    // Alert notes (#145)
    // ------------------------------------------------------------------

    /// <summary>How many entries a note shows. The rest are counted, not listed.</summary>
    public const int MaxAlertNoteEntriesShown = 50;

    /// <summary>
    /// The note for an alert name, or an empty one when nobody has written it yet; null when the
    /// name cannot key a note at all.
    /// </summary>
    public async Task<AlertNoteView?> GetAlertNoteAsync(string alertName, CancellationToken ct)
    {
        if (AlertNote.NormaliseName(alertName) is not { } name)
        {
            return null;
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HephaistoDbContext>();

        return await ReadAlertNoteAsync(db, name, ct);
    }

    /// <summary>
    /// Replaces the curated body of a note, creating the note when there is none.
    /// </summary>
    /// <remarks>
    /// The whole body is replaced rather than patched: it is a page one person edits at a time,
    /// and the audit event keeps what it said before, so an overwrite is recoverable from the
    /// trail rather than lost.
    /// </remarks>
    public async Task<AlertNoteResult> SaveAlertNoteBodyAsync(
        string alertName,
        string? body,
        string actorName,
        CancellationToken ct)
    {
        if (Refuse(alertName, actorName) is { } refused)
        {
            return refused;
        }

        var name = AlertNote.NormaliseName(alertName)!;
        var actor = actorName.Trim();

        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<HephaistoDbContext>();
        var audit = sp.GetRequiredService<IAuditRepository>();

        var now = clock.UtcNow;
        var note = await db.AlertNotes.FirstOrDefaultAsync(n => n.AlertName == name, ct);
        var previous = note?.Body;

        if (note is null)
        {
            note = new AlertNote { AlertName = name };
            db.AlertNotes.Add(note);
        }

        try
        {
            note.SetBody(body, actor, now);
        }
        catch (ArgumentException ex)
        {
            return new AlertNoteResult { Outcome = AlertNoteOutcome.Invalid, Detail = ex.Message };
        }

        audit.Enlist(new AuditEvent
        {
            At = now,
            Type = "alert-note.updated",
            Actor = actor,
            Summary = previous is null ? $"wrote the note for {name}" : $"changed the note for {name}",
            Detail = JsonSerializer.Serialize(
                new { alertName = name, previousBody = previous, body = note.Body },
                AuditJson),
        });

        await db.SaveChangesAsync(ct);

        return new AlertNoteResult
        {
            Outcome = AlertNoteOutcome.Applied,
            Detail = actor,
            Note = await ReadAlertNoteAsync(db, name, ct),
        };
    }

    /// <summary>
    /// Appends one line of "what was done", creating an empty note when there is none.
    /// </summary>
    public async Task<AlertNoteResult> AddAlertNoteEntryAsync(
        string alertName,
        string? text,
        Guid? incidentId,
        string actorName,
        CancellationToken ct,
        AuditOrigin? origin = null)
    {
        if (Refuse(alertName, actorName) is { } refused)
        {
            return refused;
        }

        var name = AlertNote.NormaliseName(alertName)!;
        var actor = actorName.Trim();

        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<HephaistoDbContext>();
        var audit = sp.GetRequiredService<IAuditRepository>();

        var now = clock.UtcNow;
        var note = await db.AlertNotes.FirstOrDefaultAsync(n => n.AlertName == name, ct);

        if (note is null)
        {
            // An entry needs a note to hang from. One made this way has no body yet, and says
            // who started it - which is somebody who was paged, and exactly who should.
            note = new AlertNote { AlertName = name, UpdatedBy = actor, UpdatedAt = now };
            db.AlertNotes.Add(note);
        }

        AlertNoteEntry entry;

        try
        {
            entry = note.AddEntry(text, incidentId, actor, now);
        }
        catch (ArgumentException ex)
        {
            return new AlertNoteResult { Outcome = AlertNoteOutcome.Invalid, Detail = ex.Message };
        }

        entry.RelayedByAgent = origin is not null;

        // Added explicitly: the entry's key is client-assigned, so change detection through the
        // navigation would state it as existing and emit an UPDATE that matches nothing.
        db.AlertNoteEntries.Add(entry);

        audit.Enlist(new AuditEvent
        {
            At = now,
            Type = "alert-note.entry-added",
            IncidentId = incidentId,
            Actor = actor,
            Summary = $"added to the note for {name}",
            Detail = AuditOrigin.Attach(JsonSerializer.Serialize(new { alertName = name, entryId = entry.Id, text = entry.Text }, AuditJson), origin),
        });

        await db.SaveChangesAsync(ct);

        return new AlertNoteResult
        {
            Outcome = AlertNoteOutcome.Applied,
            Detail = actor,
            Note = await ReadAlertNoteAsync(db, name, ct),
        };
    }

    private static AlertNoteResult? Refuse(string alertName, string actorName)
    {
        if (AlertNote.NormaliseName(alertName) is null)
        {
            return new AlertNoteResult
            {
                Outcome = AlertNoteOutcome.Invalid,
                Detail = $"'{alertName}' is not an alert name: empty, longer than {AlertNote.MaxAlertNameLength} characters, or holding a control character.",
            };
        }

        var actor = actorName?.Trim() ?? string.Empty;

        if (actor.Length == 0)
        {
            return new AlertNoteResult { Outcome = AlertNoteOutcome.Invalid, Detail = "Say who is writing this." };
        }

        if (IsAgentIdentity(actor))
        {
            return new AlertNoteResult
            {
                Outcome = AlertNoteOutcome.ForbiddenActor,
                Detail = $"'{actor}' may not write an alert note: it is what people learned, and the agent is not a person.",
            };
        }

        return null;
    }

    private static async Task<AlertNoteView> ReadAlertNoteAsync(HephaistoDbContext db, string name, CancellationToken ct)
    {
        var note = await db.AlertNotes.AsNoTracking()
            .Where(n => n.AlertName == name)
            .Select(n => new { n.Body, n.UpdatedBy, n.UpdatedAt })
            .FirstOrDefaultAsync(ct);

        if (note is null)
        {
            return new AlertNoteView { AlertName = name };
        }

        var entries = db.AlertNoteEntries.AsNoTracking().Where(e => e.AlertName == name);

        return new AlertNoteView
        {
            AlertName = name,
            Exists = true,
            Body = note.Body,
            UpdatedBy = note.UpdatedBy,
            UpdatedAt = note.UpdatedAt,
            EntryCount = await entries.CountAsync(ct),
            Entries = await entries
                .OrderByDescending(e => e.CreatedAt)
                .Take(MaxAlertNoteEntriesShown)
                .Select(e => new AlertNoteEntryView
                {
                    Id = e.Id,
                    IncidentId = e.IncidentId,
                    Author = e.Author,
                    Text = e.Text,
                    CreatedAt = e.CreatedAt,
                })
                .ToListAsync(ct),
        };
    }

    /// <summary>
    /// A note is what PEOPLE learned (#145). Any of the agent's own identities - the model, the
    /// verifier, the policy's automatic approvals - writing one would pass its own opinion off as
    /// an operator's, which is the one thing the prompt frames a note as not being.
    /// </summary>
    private static bool IsAgentIdentity(string actor) =>
        IncidentStateMachine.IsForbiddenGranter(actor)
        || actor.Trim().StartsWith("hephaisto/", StringComparison.OrdinalIgnoreCase);
}

/// <summary>What happened to a close or acknowledge request.</summary>
/// <remarks>
/// Shared by both because the answers are the same four and the console renders them the same
/// way. Deliberately NOT shared with <see cref="ReinvestigateOutcome"/>, which has two outcomes
/// these cannot have - a saturated queue and an Off kill switch - because neither of these starts
/// any work.
/// </remarks>
public enum LifecycleOutcome
{
    /// <summary>It took.</summary>
    Applied = 0,

    NotFound = 1,

    /// <summary>Not a state this can be done from. Already closed, or already terminal.</summary>
    IllegalState = 2,

    /// <summary>A model identity tried to pass itself off as a person.</summary>
    ForbiddenActor = 3,
}

public sealed record LifecycleResult
{
    public required LifecycleOutcome Outcome { get; init; }

    public string? Detail { get; init; }

    public bool Accepted => Outcome == LifecycleOutcome.Applied;
}

/// <summary>Why a re-investigation request did or did not take.</summary>
public enum ReinvestigateOutcome
{
    Queued = 0,

    NotFound = 1,

    /// <summary>An investigation is already in flight; a second would double-spend.</summary>
    AlreadyRunning = 2,

    /// <summary>Not a state a retry can start from - Suppressed, Resolved, or mid-flow.</summary>
    IllegalState = 3,

    /// <summary>The incident is Investigating but nothing is working it. Recoverable.</summary>
    QueueFull = 4,

    /// <summary>The kill switch is Off.</summary>
    Disabled = 5,

    /// <summary>The requester is the agent or the model, which may not start its own retry.</summary>
    ForbiddenActor = 6,
}

/// <summary>What happened to an approve or deny request.</summary>
public enum ApprovalOutcome
{
    Executed = 0,

    Denied = 1,

    NotFound = 2,

    /// <summary>Already decided, or never awaiting a decision. Covers the double-click.</summary>
    NotAwaitingApproval = 3,

    /// <summary>Approved, and then admission or the API call refused it.</summary>
    ExecutionRefused = 4,

    /// <summary>A model identity tried to approve a plan.</summary>
    ForbiddenActor = 5,
}

public sealed record ApprovalResult
{
    public required ApprovalOutcome Outcome { get; init; }

    public string? Detail { get; init; }

    public bool DryRun { get; init; }

    public bool Accepted => Outcome is ApprovalOutcome.Executed or ApprovalOutcome.Denied;
}

/// <summary>Whether clearing the runaway latch did anything.</summary>
public enum ReArmOutcome
{
    ReArmed = 0,

    /// <summary>Nothing was latched. Reported rather than treated as success.</summary>
    NotLatched = 1,
}

public sealed record ReArmResult
{
    public required ReArmOutcome Outcome { get; init; }

    public string? Detail { get; init; }

    public AgentMode? EffectiveMode { get; init; }

    public bool Accepted => Outcome == ReArmOutcome.ReArmed;
}

public sealed record ReinvestigateResult
{
    public required ReinvestigateOutcome Outcome { get; init; }

    public string? Detail { get; init; }

    public bool Accepted => Outcome == ReinvestigateOutcome.Queued;
}
