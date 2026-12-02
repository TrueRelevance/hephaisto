using System.Diagnostics;
using System.Diagnostics.Metrics;
using Hephaisto.Agent.Persistence;
using Hephaisto.Core.Domain;
using Hephaisto.Core.Notifications;
using Hephaisto.Core.Policy;
using Hephaisto.Core.Telemetry;

namespace Hephaisto.Agent;

/// <summary>
/// The concrete instruments behind the names in <see cref="HephaistoTelemetry"/>.
/// </summary>
/// <remarks>
/// The names live in Core so a dashboard panel, an alert rule and the emitting code cannot
/// drift apart; the instruments live here so Core stays free of side effects. Registered as a
/// singleton - a Meter created per request leaks instruments and produces duplicate series.
/// </remarks>
public sealed class HephaistoMetrics : IDisposable
{
    public static readonly ActivitySource ActivitySource = new(HephaistoTelemetry.ActivitySourceName);

    private readonly Meter meter;

    private readonly Counter<long> signalsReceived;
    private readonly Counter<long> signalsDropped;
    private readonly Counter<long> incidentsOpened;
    private readonly Counter<long> incidentsReopened;
    private readonly Counter<long> incidentsClosed;
    private readonly UpDownCounter<long> incidentsOpen;
    private readonly Histogram<double> detectionLatency;
    private readonly Histogram<double> incidentDuration;
    private readonly Histogram<double> investigationDuration;
    private readonly Histogram<int> investigationSteps;
    private readonly Counter<long> investigationTerminations;
    private readonly Counter<long> policyDecisions;
    private readonly Counter<long> actionsExecuted;
    private readonly Counter<long> actionsRolledBack;
    private readonly Counter<long> verificationResults;
    private readonly Counter<long> groundingRejected;
    private readonly Counter<long> humanFeedback;
    private readonly Counter<long> notificationsEnqueued;
    private readonly Counter<long> notificationsDelivered;
    private readonly Histogram<double> notificationLatency;
    private readonly Counter<long> mcpCalls;
    private readonly Histogram<double> mcpCallDuration;
    private readonly Histogram<int> mcpResponseChars;
    private readonly Counter<long> mcpAuthRefused;

    public HephaistoMetrics(IMeterFactory meterFactory)
    {
        meter = meterFactory.Create(HephaistoTelemetry.MeterName);

        signalsReceived   = meter.CreateCounter<long>(HephaistoTelemetry.Metrics.SignalsReceived);
        mcpCalls          = meter.CreateCounter<long>(HephaistoTelemetry.Metrics.McpCalls);
        mcpCallDuration   = meter.CreateHistogram<double>(HephaistoTelemetry.Metrics.McpCallDuration, unit: "s");
        mcpResponseChars  = meter.CreateHistogram<int>(HephaistoTelemetry.Metrics.McpResponseChars);
        mcpAuthRefused    = meter.CreateCounter<long>(HephaistoTelemetry.Metrics.McpAuthRefused);
        signalsDropped    = meter.CreateCounter<long>(HephaistoTelemetry.Metrics.SignalsDropped);
        incidentsOpened   = meter.CreateCounter<long>(HephaistoTelemetry.Metrics.IncidentsOpened);
        incidentsReopened = meter.CreateCounter<long>(HephaistoTelemetry.Metrics.IncidentsReopened);
        incidentsClosed   = meter.CreateCounter<long>(HephaistoTelemetry.Metrics.IncidentsClosed);

        // UpDownCounter, per the dashboard's metric-spec table. A polled gauge over the
        // database would survive a restart, which this does not - but it would also hide the
        // failure this instrument exists to expose: a close path that forgets to decrement.
        // A count that drifts upward forever is visible; a re-read count silently self-heals.
        incidentsOpen     = meter.CreateUpDownCounter<long>(
            HephaistoTelemetry.Metrics.IncidentsOpen,
            unit: "{incident}",
            description:
                "Incidents currently in an open state. Decremented on the transitions that "
                + "leave HephaistoDbContext.OpenStates - which does NOT include Escalated, so "
                + "this tracks /api/status.openIncidents rather than hephaisto.incidents.closed.");

        // Seconds, not milliseconds: MTTD and MTTR are read by humans on a dashboard, and the
        // OTel convention for duration is seconds.
        detectionLatency     = meter.CreateHistogram<double>(HephaistoTelemetry.Metrics.DetectionLatency, "s");
        incidentDuration     = meter.CreateHistogram<double>(HephaistoTelemetry.Metrics.IncidentDuration, "s");
        investigationDuration = meter.CreateHistogram<double>(HephaistoTelemetry.Metrics.InvestigationDuration, "s");
        investigationSteps   = meter.CreateHistogram<int>(HephaistoTelemetry.Metrics.InvestigationSteps);

        investigationTerminations = meter.CreateCounter<long>(HephaistoTelemetry.Metrics.InvestigationTerminations);
        policyDecisions    = meter.CreateCounter<long>(HephaistoTelemetry.Metrics.PolicyDecisions);
        actionsExecuted    = meter.CreateCounter<long>(HephaistoTelemetry.Metrics.ActionsExecuted);
        actionsRolledBack  = meter.CreateCounter<long>(HephaistoTelemetry.Metrics.ActionsRolledBack);
        verificationResults = meter.CreateCounter<long>(HephaistoTelemetry.Metrics.VerificationResult);
        groundingRejected  = meter.CreateCounter<long>(HephaistoTelemetry.Metrics.GroundingRejected);
        humanFeedback      = meter.CreateCounter<long>(HephaistoTelemetry.Metrics.HumanFeedback);

        notificationsEnqueued  = meter.CreateCounter<long>(HephaistoTelemetry.Metrics.NotificationsEnqueued);
        notificationsDelivered = meter.CreateCounter<long>(HephaistoTelemetry.Metrics.NotificationsDelivered);

        // Seconds, like every other duration here, and measured from ENQUEUE rather than
        // from the start of the HTTP call: the question a person asks after an outage is
        // "how late was I told", not "how slow was the request".
        notificationLatency    = meter.CreateHistogram<double>(HephaistoTelemetry.Metrics.NotificationLatency, "s");
    }

    public void SignalReceived(SignalSource source, SignalKind kind) =>
        signalsReceived.Add(1, new("source", source.ToString()), new("kind", kind.ToString()));

    public void SignalDropped(SignalSource source, string reason) =>
        signalsDropped.Add(1, new("source", source.ToString()), new("reason", reason));

    /// <summary>
    /// Every incident that is persisted, including one opened only to be suppressed
    /// immediately.
    /// </summary>
    /// <remarks>
    /// The flapping path opens an incident and suppresses it in the same breath, and used to
    /// skip this call. That made the count read as "incidents worth investigating" rather than
    /// "incidents opened", and - now that the same call moves an UpDownCounter - would have
    /// decremented on a suppression that never incremented, driving the gauge negative.
    /// </remarks>
    public void IncidentOpened(SignalKind kind, Severity severity)
    {
        incidentsOpened.Add(1,
            new("kind", kind.ToString()),
            new("severity", severity.ToString()));

        incidentsOpen.Add(1, new KeyValuePair<string, object?>("kind", kind.ToString()));
    }

    /// <summary>
    /// An ended incident open again. Counted apart from <see cref="IncidentOpened"/>, which would
    /// otherwise read as a new fault, and moving the open gauge back up by the one its close took
    /// away.
    /// </summary>
    public void IncidentReopened(SignalKind kind, Severity severity)
    {
        incidentsReopened.Add(1,
            new("kind", kind.ToString()),
            new("severity", severity.ToString()));

        incidentsOpen.Add(1, new KeyValuePair<string, object?>("kind", kind.ToString()));
    }

    /// <summary>Signal first seen to incident opened. The agent's own MTTD.</summary>
    public void DetectionLatency(TimeSpan latency) => detectionLatency.Record(latency.TotalSeconds);

    /// <summary>
    /// An incident reached an outcome: the closed counter and the MTTR histogram, together,
    /// because recording one without the other is how MTTR came to be undrawn.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Escalated counts as an outcome but not as a close.</b> In Observe mode nothing is
    /// fixed, so almost every incident ends <c>Suppressed</c> or <c>Escalated</c>; scoring MTTR
    /// only on <c>Resolved</c> would measure a transition that
    /// <see href="../../docs/backlog.md">backlog #11</see> says no production path reaches, and
    /// the histogram would stay empty exactly as it is today.
    /// </para>
    /// <para>
    /// But <c>Escalated</c> is still an <i>open</i> state - both <see cref="Incident.IsOpen"/>
    /// and <see cref="HephaistoDbContext.OpenStates"/> say so - because a human still has it.
    /// So the gauge is decremented from the same authority rather than from this method's
    /// argument, and <c>opened - closed</c> deliberately does not equal <c>open</c>.
    /// </para>
    /// </remarks>
    public void IncidentClosed(SignalKind kind, Severity severity, IncidentState outcome, TimeSpan duration)
    {
        incidentsClosed.Add(1,
            new("kind", kind.ToString()),
            new("severity", severity.ToString()),
            new("outcome", outcome.ToString()));

        incidentDuration.Record(duration.TotalSeconds,
            new("kind", kind.ToString()),
            new("outcome", outcome.ToString()));

        if (!HephaistoDbContext.OpenStates.Contains(outcome))
        {
            incidentsOpen.Add(-1, new KeyValuePair<string, object?>("kind", kind.ToString()));
        }
    }

    /// <param name="executor">
    /// Who ran the model loop (v0.12.0 F5): InProcess, Job, JobFallback or (v0.17.0) Runner. A closed vocabulary, so it
    /// is safe as a label.
    /// </param>
    /// <param name="kind">
    /// What the incident is about. The dashboard's duration, steps and termination panels all
    /// filter by <c>kind</c>, and until backlog #15 was fixed the only series that carried one was
    /// a second registration of the duration, in milliseconds, under <c>signal_kind</c>.
    /// </param>
    public void InvestigationCompleted(
        SignalKind kind,
        TimeSpan duration,
        int steps,
        TerminationReason reason,
        string? executor = null)
    {
        var about = new KeyValuePair<string, object?>("kind", kind.ToString());

        // The two labels the dashboard's metric-spec table gives both histograms.
        var how = new KeyValuePair<string, object?>("termination_reason", reason.ToString());

        investigationDuration.Record(duration.TotalSeconds, about, how);
        investigationSteps.Record(steps, about, how);
        investigationTerminations.Add(
            1,
            about,
            new KeyValuePair<string, object?>("reason", reason.ToString()),
            new KeyValuePair<string, object?>("executor", executor ?? Core.Investigations.InvestigationExecutors.InProcess));
    }

    /// <summary>
    /// A policy verdict. Labels are closed vocabularies only.
    /// </summary>
    /// <remarks>
    /// This used to carry the verdict's first reason as a label, and those reasons are prose
    /// built for a human on the action row - "workload is quarantined until 2026-08-30T...",
    /// "pod is 45s old, younger than the 120s minimum". Timestamps and ages in a label value
    /// are unbounded cardinality on a counter that fires for every proposed action, which is
    /// the failure backlog #12 records against grounding.rejected and a worse instance of it:
    /// that one fires rarely, this one fires constantly. The dashboard's own spec says it -
    /// "free-text label values ... will blow up cardinality - keep them on spans".
    ///
    /// So the reason stays where it is useful and safe: on the action row, in the audit
    /// trail, and on the policy.evaluate span. <c>downgraded</c> replaces it here because it
    /// is the one thing the verdict alone cannot tell you - whether this was refused outright
    /// or was allow-eligible until a budget or a missing rollback spec pulled it back.
    /// </remarks>
    /// <param name="reason">
    /// The gate that decided it, as a closed enum. This is the per-gate breakdown backlog #12
    /// took away and backlog #40 asked back: the label used to be the verdict's first reason,
    /// which is prose written for a human - "workload is quarantined until
    /// 2026-08-30T12:34:56.789Z" - and timestamps in a label on a counter that fires for every
    /// proposed action are unbounded series. An enum member is bounded by construction, and the
    /// prose still lives on the action row, the audit trail and the policy.evaluate span.
    /// </param>
    public void PolicyDecision(
        PolicyDecision decision,
        ActionType type,
        bool downgraded,
        PolicyReasonCode reason) =>
        policyDecisions.Add(1,
            new("decision", decision.ToString()),
            new("action_type", type.ToString()),
            new("downgraded", downgraded ? "true" : "false"),
            new("reason", reason.ToString()));

    public void ActionExecuted(ActionType type, AgentMode mode, string outcome) =>
        actionsExecuted.Add(1,
            new("type", type.ToString()),
            new("mode", mode.ToString()),
            new("outcome", outcome));

    public void ActionRolledBack(ActionType type) =>
        actionsRolledBack.Add(1, new KeyValuePair<string, object?>("type", type.ToString()));

    public void VerificationResult(VerificationOutcome outcome, int attempt) =>
        verificationResults.Add(1,
            new("result", outcome.ToString()),
            new("attempt", attempt.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>A rising rate here is the earliest available signal of prompt drift.</summary>
    public void GroundingRejected(string reason) =>
        groundingRejected.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>The only honest false-positive rate the system will ever have.</summary>
    /// <remarks>
    /// <para>
    /// The <c>verdict</c> values are <c>correct</c> / <c>incorrect</c> / <c>partial</c> /
    /// <c>unclear</c>, which is the vocabulary the dashboard's metric-spec table declares and
    /// the "Feedback precision" panel divides by. This method previously emitted
    /// <c>helpful</c> / <c>unhelpful</c>, so had it ever been called, the precision panel's
    /// denominator - <c>verdict=~"correct|incorrect|partial"</c> - would have matched nothing
    /// and drawn a division by zero. Recording an unreadable metric is not fixing the metric.
    /// </para>
    /// <para>
    /// <c>unclear</c> is the unjudged case and is deliberately outside that denominator: a
    /// reviewer who rated usefulness without ruling on the root cause has not supplied
    /// evidence either way, and folding them in would quietly deflate precision.
    /// </para>
    /// </remarks>
    public void HumanFeedback(Core.Domain.HumanFeedback feedback, SignalKind kind)
    {
        ArgumentNullException.ThrowIfNull(feedback);

        var verdict = feedback.RootCauseCorrect switch
        {
            true => "correct",

            // Useful, but it named the wrong cause. The domain keeps these separate on
            // purpose - "a useful investigation can still name the wrong cause".
            false when feedback.Helpful => "partial",
            false => "incorrect",
            null => "unclear",
        };

        humanFeedback.Add(1,
            new("verdict", verdict),
            new("kind", kind.ToString()),
            new("false_positive", feedback.FalsePositive ? "true" : "false"));
    }

    /// <summary>An outbox row was written for one channel.</summary>
    public void NotificationEnqueued(NotificationEvent kind, string channel) =>
        notificationsEnqueued.Add(1, new("event", kind.ToString()), new("channel", channel));

    /// <summary>
    /// One outbox row reached a terminal state.
    /// </summary>
    /// <remarks>
    /// <paramref name="channel"/> is the only label here that is not an enum, and it is bounded
    /// by configuration rather than by the type system - a routing table naming a thousand
    /// channels would be a thousand series. That is acceptable where a free-text reason was not,
    /// because a channel is something a person configured deliberately and an error string is
    /// whatever an endpoint happened to return. The reason text lives on the row and the span.
    /// </remarks>
    public void NotificationDelivered(string channel, DeliveryStatus outcome) =>
        notificationsDelivered.Add(
            1,
            new("channel", channel),
            new("outcome", outcome.ToString().ToLowerInvariant()));

    /// <summary>Enqueue to delivery. How late the news was.</summary>
    public void NotificationLatency(string channel, TimeSpan elapsed) =>
        notificationLatency.Record(
            elapsed.TotalSeconds,
            new KeyValuePair<string, object?>("channel", channel));

    /// <summary>One MCP tool call, when it answered.</summary>
    public void McpCall(string tool, string outcome, string tokenKind, TimeSpan elapsed, int chars)
    {
        mcpCalls.Add(1, new("tool", tool), new("outcome", outcome), new("token_kind", tokenKind));
        mcpCallDuration.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("tool", tool));
        mcpResponseChars.Record(chars, new KeyValuePair<string, object?>("tool", tool));
    }

    /// <summary>A request whose credential did not get in. Never tagged with the credential.</summary>
    public void McpAuthRefused(string reason) =>
        mcpAuthRefused.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public void Dispose() => meter.Dispose();
}
