using Hephaisto.Core.Domain;
using Hephaisto.Agent.Observability;

namespace Hephaisto.Agent.Web;

// One set of shapes for the JSON API and the Blazor pages, not two. The pages are the
// primary consumer and the API is the same data for a script or a curl; giving them
// separate models is how the two drift until the page shows a field the API forgot.
//
// None of these use `required`. They are built inside EF projections and inside mapping
// loops, and a projection is an expression tree the compiler cannot see through to prove a
// required member was set.

/// <summary>Flattened <see cref="TargetRef"/>. <see cref="TargetRef.WorkloadKey"/> is a
/// computed property with no column, so it is recomputed here rather than selected.</summary>
public sealed record TargetView
{
    /// <summary>The cluster the object is in. Empty for a row from before v0.10.0: this one.</summary>
    public string Cluster { get; init; } = string.Empty;

    public string Namespace { get; init; } = string.Empty;

    public string Kind { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string? OwnerKind { get; init; }

    public string? OwnerName { get; init; }

    public string? NodeName { get; init; }

    public string WorkloadKey =>
        OwnerKind is { Length: > 0 } ok && OwnerName is { Length: > 0 } on
            ? $"{Namespace}/{ok}/{on}"
            : $"{Namespace}/{Kind}/{Name}";

    public override string ToString() => $"{Namespace}/{Kind}/{Name}";

    public static TargetView From(TargetRef t) => new()
    {
        Cluster = t.Cluster,
        Namespace = t.Namespace,
        Kind = t.Kind,
        Name = t.Name,
        OwnerKind = t.OwnerKind,
        OwnerName = t.OwnerName,
        NodeName = t.NodeName,
    };
}

/// <summary>One row of the incident list.</summary>
public sealed record IncidentListItem
{
    public Guid Id { get; init; }

    public string Title { get; init; } = string.Empty;

    public SignalKind Kind { get; init; }

    public Severity Severity { get; init; }

    public IncidentState State { get; init; }

    public SuppressionReason SuppressionReason { get; init; }

    public EscalationReason EscalationReason { get; init; }

    public string Namespace { get; init; } = string.Empty;

    public string TargetKind { get; init; } = string.Empty;

    public string TargetName { get; init; } = string.Empty;

    public string? OwnerKind { get; init; }

    public string? OwnerName { get; init; }

    /// <summary>The alert that opened it, when an alert did: the incidents page groups by it (v0.17.0-rc3).</summary>
    public string? AlertName { get; init; }

    public DateTimeOffset OpenedAt { get; init; }

    public DateTimeOffset LastSignalAt { get; init; }

    public DateTimeOffset? ResolvedAt { get; init; }

    public int SignalCount { get; init; }

    public int InvestigationCount { get; init; }

    /// <summary>
    /// The column that matters most in observe mode. An incident with investigations but no
    /// findings is a different thing from one that was never investigated, and both are
    /// different from one that concluded - so this is "did it reach a conclusion", not
    /// "did it try".
    /// </summary>
    public bool HasDiagnosis { get; init; }

    /// <summary>
    /// Who acknowledged it, or null (#165). On the row because the list is where somebody
    /// decides which incident to open, and "is anyone on this" is the first thing they ask.
    /// </summary>
    public string? AcknowledgedBy { get; init; }

    /// <summary>The person an agent named when it acknowledged; see <see cref="ActorDisplay"/>.</summary>
    public string? AcknowledgedClaimedBy { get; init; }

    /// <summary>
    /// Live progress, when a worker is running this incident right now. Null when it is not.
    /// </summary>
    /// <remarks>
    /// Not derived from <see cref="State"/>, because it cannot be.
    /// <c>IncidentState.Investigating</c> is written during triage, before the incident is
    /// even queued, and the investigation row is written only when the run finishes - so the
    /// stored state cannot distinguish "a worker has this" from "this is waiting behind two
    /// others". With worker concurrency of two, most incidents showing Investigating are
    /// waiting, and a console that draws them identically looks like an idle agent while it
    /// is busy and spending money.
    /// </remarks>
    public InvestigationProgressView? InProgress { get; init; }

    public string Workload =>
        OwnerKind is { Length: > 0 } ok && OwnerName is { Length: > 0 } on
            ? $"{ok}/{on}"
            : $"{TargetKind}/{TargetName}";

    /// <summary>Open incidents run to now; closed ones stop at the resolution.</summary>
    public TimeSpan DurationAt(DateTimeOffset now) => (ResolvedAt ?? now) - OpenedAt;
}

public sealed record SignalView
{
    public Guid Id { get; init; }

    public SignalSource Source { get; init; }

    public SignalKind Kind { get; init; }

    public Severity Severity { get; init; }

    public string Reason { get; init; } = string.Empty;

    public string Message { get; init; } = string.Empty;

    public DateTimeOffset FirstSeen { get; init; }

    public DateTimeOffset LastSeen { get; init; }

    public int Count { get; init; }

    public IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();

    public TargetView Target { get; init; } = new();
}

public sealed record TransitionView
{
    public Guid Id { get; init; }

    public IncidentState? From { get; init; }

    public IncidentState To { get; init; }

    public string Reason { get; init; } = string.Empty;

    public DateTimeOffset At { get; init; }

    public string? TraceId { get; init; }
}

/// <summary>One row of the investigation trace. Every cost and truncation field is carried
/// through because hiding them is how a trace stops being auditable.</summary>
public sealed record StepView
{
    public Guid Id { get; init; }

    public int Ordinal { get; init; }

    public StepKind Kind { get; init; }

    public string? ToolName { get; init; }

    public string? ToolServer { get; init; }

    public string? Arguments { get; init; }

    /// <summary>What the model actually saw. The grounding check runs against this string,
    /// not against the raw blob, so this is the one a human must be able to read.</summary>
    public string? ResultDigest { get; init; }

    public Guid? RawBlobId { get; init; }

    public bool ResultTruncated { get; init; }

    public int ResultBytes { get; init; }

    public long DurationMs { get; init; }

    public long InputTokens { get; init; }

    public long OutputTokens { get; init; }

    public decimal CostUsd { get; init; }

    public bool Failed { get; init; }

    public string? Error { get; init; }

    public DateTimeOffset At { get; init; }

    public string Label => Kind == StepKind.ToolCall
        ? ToolName ?? "tool"
        : "llm turn";
}

public sealed record EvidenceView
{
    public Guid Id { get; init; }

    public Guid StepId { get; init; }

    /// <summary>
    /// Resolved from <see cref="StepId"/> at read time. Null means the cited step is not in
    /// this investigation's step list, which should be impossible - the grounding verifier
    /// rejects such evidence - so the UI renders it as a broken citation rather than hiding
    /// it. A citation that cannot be followed is the failure this whole invariant exists to
    /// make visible.
    /// </summary>
    public int? StepOrdinal { get; init; }

    public string Excerpt { get; init; } = string.Empty;

    public string? SourceUri { get; init; }
}

public sealed record FindingView
{
    public Guid Id { get; init; }

    public string Category { get; init; } = string.Empty;

    public string Hypothesis { get; init; } = string.Empty;

    public double Confidence { get; init; }

    public bool IsPrimary { get; init; }

    public IReadOnlyList<EvidenceView> Evidence { get; init; } = [];

    /// <summary>Where it points in the running revision's source (v0.12.0 F5). Never evidence.</summary>
    public IReadOnlyList<CodeRef> CodeRefs { get; init; } = [];
}

/// <summary>
/// One scheduled check on an action, and what it found.
/// </summary>
/// <remarks>
/// Backlog #96. These rows have been written since v0.2.0 and read by nothing on the way out,
/// while "everything it does is verified, then reverted if it did not work" is the safety claim
/// on the public landing page. The one screen a human looks at an action on was the one place
/// the check on that action was not shown.
/// </remarks>
public sealed record VerificationView
{
    public Guid Id { get; init; }

    /// <summary>1, 2, 3 - the T+60s, T+5m and T+15m checks.</summary>
    public int Attempt { get; init; }

    public DateTimeOffset DueAt { get; init; }

    /// <summary>Null while the check is still in the future.</summary>
    public DateTimeOffset? RanAt { get; init; }

    public VerificationOutcome Outcome { get; init; }

    /// <summary>The observations behind the verdict, as JSON.</summary>
    public string? Checks { get; init; }

    public string? Detail { get; init; }
}

public sealed record ActionView
{
    public Guid Id { get; init; }

    public ActionType Type { get; init; }

    public TargetView Target { get; init; } = new();

    public string? Arguments { get; init; }

    public RiskTier Risk { get; init; }

    public ActionState State { get; init; }

    public string? PredictedEffect { get; init; }

    public string? RollbackSpec { get; init; }

    public PolicyDecision Decision { get; init; }

    public IReadOnlyList<string> DecisionReasons { get; init; } = [];

    public bool DryRun { get; init; }

    public AgentMode ModeAtExecution { get; init; }

    public string? ApprovedBy { get; init; }

    public ApprovalSource ApprovalSource { get; init; }

    public DateTimeOffset? ExecutedAt { get; init; }

    /// <summary>The scheduled checks on this action, earliest first.</summary>
    public IReadOnlyList<VerificationView> Verifications { get; init; } = [];

    public string? Outcome { get; init; }

    public string? Error { get; init; }
}

public sealed record PlanView
{
    public Guid Id { get; init; }

    public string Summary { get; init; } = string.Empty;

    public bool NoActionRequired { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public IReadOnlyList<ActionView> Actions { get; init; } = [];
}

public sealed record InvestigationView
{
    public Guid Id { get; init; }

    /// <summary>The join key into Tempo. Rendered as text, not a link: the Grafana base URL
    /// is deployment configuration this layer has no business inventing.</summary>
    public string? TraceId { get; init; }

    public string ModelId { get; init; } = string.Empty;

    /// <summary>
    /// Who ran the model loop: InProcess, Job, Runner (the developer machine, v0.17.0), or JobFallback (a Job gave no answer and the agent
    /// investigated itself). Rows from before v0.12.0 read as InProcess, which they were.
    /// </summary>
    public string Executor { get; init; } = Core.Investigations.InvestigationExecutors.InProcess;

    public DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    public TerminationReason TerminationReason { get; init; }

    public int StepsUsed { get; init; }

    public int ToolCallsUsed { get; init; }

    public long InputTokens { get; init; }

    public long OutputTokens { get; init; }

    public decimal CostUsd { get; init; }

    public double? Confidence { get; init; }

    public string? Error { get; init; }

    public IReadOnlyList<StepView> Steps { get; init; } = [];

    public IReadOnlyList<FindingView> Findings { get; init; } = [];

    public PlanView? Plan { get; init; }

    public FindingView? PrimaryFinding => Findings.FirstOrDefault(f => f.IsPrimary);
}

/// <summary>The untruncated result behind a step, when it still exists.</summary>
/// <remarks>
/// <see cref="InvestigationStep.RawBlobId"/> is deliberately not a foreign key: blobs expire
/// at 30 days while the step log is kept, so the pointer is allowed to dangle. A miss here
/// therefore means "expired", not "bug", and the UI has to say which - a raw expander that
/// silently shows nothing looks like the evidence was never captured.
/// </remarks>
public sealed record EvidenceBlobView
{
    public Guid Id { get; init; }

    public string ContentType { get; init; } = "text/plain";

    public string Content { get; init; } = string.Empty;

    public int TotalBytes { get; init; }

    /// <summary>True when <see cref="Content"/> is a prefix. Blobs run to about a megabyte
    /// and pushing one through a SignalR circuit to be laid out as DOM stalls the tab.</summary>
    public bool Clipped { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset ExpiresAt { get; init; }
}

public sealed record FeedbackView
{
    public Guid Id { get; init; }

    public bool Helpful { get; init; }

    public bool? RootCauseCorrect { get; init; }

    public bool FalsePositive { get; init; }

    public string? Comment { get; init; }

    public string SubmittedBy { get; init; } = string.Empty;

    public DateTimeOffset At { get; init; }
}

public sealed record IncidentDetailView
{
    /// <summary>
    /// Live progress when a worker is investigating this incident right now, else null.
    /// </summary>
    /// <remarks>
    /// The detail page is where a reader waits while an investigation runs, and until this
    /// existed it was the least informative place to do that: the investigations list stays
    /// empty for the whole run, because the row is written only at the end.
    /// </remarks>
    public InvestigationProgressView? InProgress { get; init; }

    public Guid Id { get; init; }

    public string Title { get; init; } = string.Empty;

    public string CorrelationKey { get; init; } = string.Empty;

    public SignalKind Kind { get; init; }

    public Severity Severity { get; init; }

    public IncidentState State { get; init; }

    public SuppressionReason SuppressionReason { get; init; }

    public EscalationReason EscalationReason { get; init; }

    public TargetView Target { get; init; } = new();

    /// <summary>The mode at the moment the incident opened, not the mode now. In observe
    /// mode this is why the plan section shows an empty execution column.</summary>
    public AgentMode ModeAtOpen { get; init; }

    public DateTimeOffset OpenedAt { get; init; }

    public DateTimeOffset LastSignalAt { get; init; }

    public DateTimeOffset? ResolvedAt { get; init; }

    public DateTimeOffset? QuarantinedUntil { get; init; }

    public string? Resolution { get; init; }

    /// <summary>Who closed it, and when. Null unless <see cref="State"/> is Closed.</summary>
    public string? ClosedBy { get; init; }

    public DateTimeOffset? ClosedAt { get; init; }

    /// <summary>Who has picked it up. Independent of <see cref="State"/>.</summary>
    /// <remarks>
    /// Acknowledging changes no state, so this can be set on an incident in any open state -
    /// including Escalated, which is where an Observe install leaves all of them.
    /// </remarks>
    public string? AcknowledgedBy { get; init; }

    public DateTimeOffset? AcknowledgedAt { get; init; }

    /// <summary>Whose job this is, who said so, and when (#112).</summary>
    /// <remarks>
    /// Separate from <see cref="AcknowledgedBy"/> on purpose: assigning is second person and
    /// acknowledging is first, and the gap between them - assigned an hour ago, still not picked
    /// up - is the signal a single field cannot carry.
    /// </remarks>
    public string? AssignedTo { get; init; }

    public string? AssignedBy { get; init; }

    public DateTimeOffset? AssignedAt { get; init; }

    /// <summary>Who an agent said it acted for, beside a shared MCP token's actor (#157). Unverified.</summary>
    public string? AcknowledgedClaimedBy { get; init; }

    public string? AssignedClaimedBy { get; init; }

    public string? ClosedClaimedBy { get; init; }

    /// <summary>
    /// Mirrors <c>Incident.IsOpen</c>, projected because the view model is not the entity and the
    /// console needs the same answer.
    /// </summary>
    /// <remarks>
    /// A fifth place that answers "is this open" - see <c>IncidentStateDefinitionsAgreeTests</c>
    /// for the other four and why they do not all agree. This one is computed from
    /// <see cref="State"/> rather than carried, so it cannot drift from the enum it reads.
    /// </remarks>
    public bool IsOpen => State is not (
        IncidentState.Resolved
        or IncidentState.Expired
        or IncidentState.Suppressed
        or IncidentState.Closed);

    public IReadOnlyList<SignalView> Signals { get; init; } = [];

    public IReadOnlyList<TransitionView> Transitions { get; init; } = [];

    public IReadOnlyList<InvestigationView> Investigations { get; init; } = [];

    public IReadOnlyList<ActionView> Actions { get; init; } = [];

    public IReadOnlyList<FeedbackView> Feedback { get; init; } = [];

    public TimeSpan DurationAt(DateTimeOffset now) => (ResolvedAt ?? now) - OpenedAt;
}

/// <summary>What <c>/api/status</c> and the status page both render.</summary>
/// <summary>What a running investigation is doing, sampled at request time.</summary>
public sealed record InvestigationProgressView
{
    public string Model { get; init; } = string.Empty;

    public DateTimeOffset StartedAt { get; init; }

    public int Steps { get; init; }

    public int ToolCalls { get; init; }

    public decimal CostUsd { get; init; }

    /// <summary>The last tool it called, which is the most legible "what is it doing".</summary>
    public string? Activity { get; init; }

    /// <summary>
    /// The steps taken so far, in order. Populated on the detail view only.
    /// </summary>
    /// <remarks>
    /// Left empty by the list projection on purpose. A digest runs to a few kilobytes, and
    /// attaching every step of every running investigation to a page that renders fifty rows
    /// would push a lot of text over the circuit for something no one is reading at that
    /// zoom level. The counters are what the list needs; the log is what the detail page is.
    /// </remarks>
    public IReadOnlyList<StepView> StepLog { get; init; } = [];
}

public sealed record AgentStatusView
{
    /// <summary>Investigations a worker is running right now, with their live progress.</summary>
    /// <remarks>
    /// The answer to "is it doing anything". Neither <c>openIncidents</c> nor the incident
    /// states can give it: both count things that have been queued, not things being worked
    /// on, and the difference is invisible in the database.
    /// </remarks>
    public IReadOnlyList<InvestigationProgressView> RunningInvestigations { get; init; } = [];

    /// <summary>Incidents waiting for a worker slot. Worker concurrency is 2.</summary>
    public int QueuedInvestigations { get; init; }

    /// <summary>
    /// The mode CONFIGURED by the deployment - the Helm value, as it reaches the pod on the
    /// environment variable and the projected ConfigMap.
    /// </summary>
    /// <remarks>
    /// Changing this is a git commit and a rollout, not a click: the database arm can lower
    /// the mode via the runaway latch but can never raise it, so this value is the ceiling
    /// everything else operates under.
    /// </remarks>
    public AgentMode Mode { get; init; }

    /// <summary>
    /// The mode actually in force: the most restrictive of the env var, the switch ConfigMap
    /// and the database row.
    /// </summary>
    /// <remarks>
    /// Shown next to <see cref="Mode"/> rather than instead of it, because the gap between
    /// the two is the interesting part. "Configured Auto, running Observe" is the state an
    /// operator most needs to see and the one a single mode field hides - it is what you get
    /// after someone hits the ConfigMap and before anyone updates the row.
    /// </remarks>
    public AgentMode EffectiveMode { get; init; }

    /// <summary>Which arm bound <see cref="EffectiveMode"/> - the one a human has to change.</summary>
    public string ModeDecidedBy { get; init; } = "default";

    /// <summary>Every arm, rendered, so the status page can show why without a debugger.</summary>
    public IReadOnlyList<string> ModeArms { get; init; } = [];

    /// <summary>True when some arm is holding the agent below what another arm asked for.</summary>
    public bool ModeConstrained { get; init; }

    /// <summary>True means the mode column is a lie: the agent is running as
    /// <see cref="AgentMode.Observe"/> regardless, until a human re-arms it.</summary>
    public bool RunawayLatched { get; init; }

    public string? LatchReason { get; init; }

    public DateTimeOffset? LatchedAt { get; init; }

    public string? ModeChangedBy { get; init; }

    public DateTimeOffset ModeChangedAt { get; init; }

    public int OpenIncidents { get; init; }

    public int EscalatedIncidents { get; init; }

    // Deliberately not clamped to 1. A window sitting at 1.4 is a different fact from one
    // sitting at 1.0, and clamping it in the view is how that difference disappears.
    public double HourlyTokenUtilization { get; init; }

    public double HourlyCostUtilization { get; init; }

    public double DailyCostUtilization { get; init; }

    public double WarnAtUtilization { get; init; }

    public DateTimeOffset? WatchdogLastSeenAt { get; init; }

    public bool WatchdogStale { get; init; }

    public long WatchdogReceipts { get; init; }

    /// <summary>
    /// Every dependency, with how it is doing and when that was last checked (#111).
    /// </summary>
    /// <remarks>
    /// Carried on the status payload rather than given its own endpoint, because it answers the
    /// same question the rest of this record does - "is it working" - one layer down, and
    /// splitting it across two URLs means checking both.
    /// </remarks>
    public IReadOnlyList<ConnectionReport> Connections { get; init; } = [];

    public DateTimeOffset Now { get; init; }

    /// <summary>The running build, so the console itself says which version drew it.</summary>
    /// <remarks>
    /// Duplicated from <c>/api/version</c> on purpose. Someone reading the status page during
    /// an incident should not have to open a second endpoint to answer "is this the build we
    /// rolled out?", and the two cannot disagree - both read the same assembly attribute.
    /// </remarks>
    public string Version { get; init; } = "unknown";

    public string Commit { get; init; } = "unknown";
}

/// <summary>One of the incidents a bulk close or acknowledge would take, for the dry run's sample (#161).</summary>
public sealed record BulkRow(Guid Id, string Title, IncidentState State, DateTimeOffset OpenedAt);

/// <summary>What a bulk close or a bulk acknowledge did, or would do.</summary>
public sealed record BulkResult
{
    public LifecycleOutcome Outcome { get; init; } = LifecycleOutcome.Applied;

    /// <summary>Why nothing was closed, when <see cref="Outcome"/> is not Applied.</summary>
    public string? Detail { get; init; }

    /// <summary>True when nothing was asked to close: the count and the sample are the answer.</summary>
    public bool DryRun { get; init; }

    /// <summary>Open incidents the filter matches now.</summary>
    public int Matched { get; init; }

    /// <summary>How many were closed, or acknowledged.</summary>
    public int Changed { get; init; }

    /// <summary>The oldest few of a dry run.</summary>
    public IReadOnlyList<BulkRow> Sample { get; init; } = [];

    public static BulkResult Refused(LifecycleOutcome outcome, string detail, int matched = 0) =>
        new() { Outcome = outcome, Detail = detail, Matched = matched };
}
