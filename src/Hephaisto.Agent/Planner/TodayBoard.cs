using Hephaisto.Agent.Agents;
using Hephaisto.Agent.Deployments;
using Hephaisto.Agent.Reviews;
using Hephaisto.Core.Domain;
using Hephaisto.Core.Planning;

namespace Hephaisto.Agent.Planner;

/// <summary>Who acts next on a row (v0.17.0). The order is the order of urgency for the owner.</summary>
public enum TodayTurn
{
    You = 0,
    Agent = 1,
    Claude = 2,
    Hephaisto = 3,
    CI = 4,
    Author = 5,
    Nobody = 6,
}

/// <summary>The today view's four parts, in the order they are shown (v0.17.0).</summary>
public enum TodaySection
{
    /// <summary>A review, a plan, a finding, an agent's question, an issue to mark done, an incident that pages.</summary>
    NeedsYou = 0,

    /// <summary>Agents, Claude, Hephaisto's reviewer, CI and the checks after a rollout, incidents under investigation.</summary>
    Running = 1,

    /// <summary>Issues of the day nobody works on yet.</summary>
    Planned = 2,

    /// <summary>Closed, merged and deployed today and yesterday.</summary>
    Done = 3,
}

/// <summary>What a row is about.</summary>
public enum TodayKind
{
    Issue,
    PullRequest,
    Session,
    Queued,
    Deployment,
    Incident,
}

/// <summary>The one next step a row offers as its button.</summary>
public enum TodayAction
{
    /// <summary>Open the issue's panel: everything else is there.</summary>
    Details,

    /// <summary>Review the pull request on GitHub.</summary>
    Review,

    /// <summary>Close the issue as done.</summary>
    MarkDone,

    /// <summary>Ask Claude for an analysis with an implementation plan.</summary>
    Analyse,

    /// <summary>Hand the issue to a coding agent.</summary>
    HandToAgent,

    /// <summary>Read what a check found, or the CI run that failed.</summary>
    ReadFinding,

    /// <summary>The agent waits: answer it from the issue's panel.</summary>
    AnswerAgent,

    /// <summary>Open the incident.</summary>
    OpenIncident,

    /// <summary>Follow the row's link.</summary>
    Link,
}

/// <summary>One row of the today view (v0.17.0): never without a state, a turn and an action.</summary>
/// <param name="Key">Stable across renders: <c>issue:owner/repo#n</c>, <c>pull:...</c>, <c>session:id</c>, ...</param>
/// <param name="State">One clear word or two.</param>
/// <param name="ItemId">The board item, when the row is an issue of the board: its panel.</param>
public sealed record TodayRow(
    string Key,
    TodaySection Section,
    TodayKind Kind,
    TodayTurn Turn,
    string State,
    string Title,
    string Reference,
    DateTimeOffset? Since,
    string? Detail,
    TodayAction Action,
    string? Link = null,
    string? LinkText = null,
    string? ItemId = null,
    TodayStage? Stage = null,
    DeploymentView? Deployment = null,
    Guid? IncidentId = null,
    bool CarriedOver = false);

/// <summary>An issue of the day with its stage: open and planned for today, or closed today and still deploying.</summary>
public sealed record TodayIssue(BoardItem Item, TodayCard Card, bool CarriedOver, DeploymentView? Deployment);

/// <summary>An incident that is not over.</summary>
/// <param name="LastSignalAt">Its newest signal: an incident quiet since before yesterday is not "now".</param>
/// <param name="AlertName">The alert that opened it, when one did: incidents of one alert are one row (rc3).</param>
public sealed record TodayIncident(Guid Id, string Title, IncidentState State, DateTimeOffset Since, string? Workload, DateTimeOffset LastSignalAt, string? AlertName = null);

/// <summary>Everything the today view is made of, gathered by the page.</summary>
/// <param name="Closed">Closed issues of the board; the view takes those of today and yesterday.</param>
/// <param name="DoneSince">The start of yesterday in the viewer's zone.</param>
/// <param name="Board">The board's items by reference: a session's or a queued issue's title, and its panel.</param>
/// <param name="Notes">An issue's comments by reference: the answers to its deployment's checks (hephaisto#324).</param>
public sealed record TodayInputs(
    IReadOnlyList<TodayIssue> Issues,
    IReadOnlyList<BoardItem> Closed,
    IReadOnlyList<PullRequestReviewRow> Pulls,
    IReadOnlyList<AgentRunnerView> Runners,
    IReadOnlyList<DeploymentView> Deployments,
    IReadOnlyList<TodayIncident> Incidents,
    int MaxRounds,
    bool TriageOn,
    bool AgentsOn,
    DateTimeOffset DoneSince,
    IReadOnlyDictionary<string, BoardItem>? Board = null,
    Func<string, IssueNotes?>? Notes = null);

/// <summary>
/// The today view's rows (v0.17.0): every issue of the day at its stage, and everything else
/// that happens now - sessions, pull requests and deployments no issue of the day stands for,
/// incidents - each once, ordered by what needs the owner. Pure: <c>TodayBoardTests</c>.
/// </summary>
public static class TodayBoard
{
    /// <summary>The done part is a glance, not a log.</summary>
    public const int DoneRows = 20;

    /// <summary>
    /// A session's title for a person: the issue's own title when it is on the board, and an
    /// analysis session (<c>owner/repo#n analysis &lt;id&gt;</c>) as what it is, without its id.
    /// </summary>
    public static string SessionTitle(string title, string? reference, BoardItem? item)
    {
        var analysis = AgentBoard.AnalysisAttempt(title) is not null;

        return (item?.Title, analysis) switch
        {
            ({ } t, true) => $"{t} (analysis)",
            ({ } t, false) => t,
            (null, true) => $"analysis of {reference ?? title}",
            _ => title,
        };
    }

    /// <summary>
    /// The issues whose notes the page reads (hephaisto#333): today's, those closed today, and the
    /// issues of every followed commit. A commit stays "settled check asked" for good; only its
    /// issue's notes - the <c>Settled check: works</c> comment - make it done. After a restart the
    /// tracker takes back seven days of commits while the notes start empty, and an issue that is
    /// neither today's nor closed today had its answered checks shown as the agent's, running.
    /// </summary>
    public static IReadOnlyList<BoardItem> NotesFor(
        IEnumerable<BoardItem> today, IEnumerable<BoardItem> closedToday, IEnumerable<BoardItem>? board, IEnumerable<DeploymentView> followed)
    {
        ArgumentNullException.ThrowIfNull(today);
        ArgumentNullException.ThrowIfNull(closedToday);
        ArgumentNullException.ThrowIfNull(followed);

        var issues = followed.SelectMany(d => d.Issues).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ofCommits = (board ?? []).Where(i => issues.Contains(i.Reference));

        return [.. today.Concat(closedToday).Concat(ofCommits).DistinctBy(i => i.Reference, StringComparer.OrdinalIgnoreCase)];
    }

    public static IReadOnlyList<TodayRow> Of(TodayInputs x)
    {
        ArgumentNullException.ThrowIfNull(x);

        var rows = new List<TodayRow>();
        var issues = x.Issues.Select(i => i.Item.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pulls = x.Issues.SelectMany(i => i.Item.PullRequests).Select(p => p.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var issue in x.Issues)
        {
            rows.Add(IssueRow(issue, x));
        }

        // Sessions for issues that are not of today: the freshest runner's word on each title.
        var titles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var runner in x.Runners.Where(r => !r.Stale).OrderByDescending(r => r.SeenAt))
        {
            foreach (var s in runner.Sessions)
            {
                var reference = s.Repository is { } repo && s.Number is { } n ? $"{repo}#{n}" : null;

                if (!titles.Add(s.Title.Trim()) || (reference is not null && issues.Contains(reference)))
                {
                    continue;
                }

                var pullReference = reference is not null && s.PullRequest is { } pr ? $"{s.Repository}#{pr.Number}" : null;
                var pull = pullReference is null ? null : x.Pulls.FirstOrDefault(p => string.Equals(p.Reference, pullReference, StringComparison.OrdinalIgnoreCase));
                var deployment = reference is null ? null : x.Deployments.FirstOrDefault(d => d.Issues.Contains(reference, StringComparer.OrdinalIgnoreCase));
                var w = WorkStates.OfSession(s, pull, deployment, x.MaxRounds, deployment is null ? null : WorkStates.NotesOf(deployment, x.Notes));

                if (pullReference is not null)
                {
                    pulls.Add(pullReference);
                }

                if (w.Done && (s.LastActivityAt ?? runner.SeenAt) < x.DoneSince)
                {
                    continue;
                }

                var item = reference is null ? null : x.Board?.GetValueOrDefault(reference);
                var url = s.PullRequest?.Url ?? (reference is null ? null : $"https://github.com/{s.Repository}/issues/{s.Number}");
                var linkText = s.PullRequest is { } link ? $"#{link.Number}" : "the issue";
                var action = w.Turn == TodayTurn.You && pull?.Group == PullRequestReviewGroup.ReadyForYou ? TodayAction.Review
                    : w.Turn == TodayTurn.You && item is not null && s.PullRequest is null ? TodayAction.AnswerAgent
                    : url is null ? TodayAction.Details : TodayAction.Link;
                rows.Add(new TodayRow(
                    $"session:{runner.Runner}:{s.Id}", w.Done ? TodaySection.Done : w.Turn == TodayTurn.You ? TodaySection.NeedsYou : TodaySection.Running,
                    TodayKind.Session, w.Turn, w.State, SessionTitle(s.Title, reference, item), reference ?? s.Title, s.LastActivityAt ?? runner.SeenAt, w.Why,
                    action, url, linkText, ItemId: item?.ItemId, Deployment: deployment));
            }

            foreach (var q in runner.Queued ?? [])
            {
                var reference = $"{q.Repository}#{q.Number}";

                if (issues.Contains(reference) || !titles.Add(reference))
                {
                    continue;
                }

                var item = x.Board?.GetValueOrDefault(reference);
                rows.Add(new TodayRow($"queued:{reference}", TodaySection.Running, TodayKind.Queued, TodayTurn.Agent, "queued", item?.Title ?? reference, reference,
                    runner.SeenAt, q.Reason, TodayAction.Link, $"https://github.com/{q.Repository}/issues/{q.Number}", "the issue", ItemId: item?.ItemId));
            }
        }

        // Pull requests no row above stands for: the owner's to review, Hephaisto's rounds, merges of the last two days.
        foreach (var p in x.Pulls.Where(p => !pulls.Contains(p.Reference)))
        {
            var deployment = x.Deployments.FirstOrDefault(d => d.PullRequests.Any(r => string.Equals(r.Reference, p.Reference, StringComparison.OrdinalIgnoreCase)));
            var w = WorkStates.OfPull(p, deployment, x.MaxRounds, deployment is null ? null : WorkStates.NotesOf(deployment, x.Notes));
            var since = p.ClosedAt ?? p.Last?.At ?? p.UpdatedAt;

            TodaySection? section = w switch
            {
                { Done: true } when since >= x.DoneSince && p.State == PullRequestReviewState.Merged => TodaySection.Done,
                { Done: true } => null,
                { Turn: TodayTurn.You } => TodaySection.NeedsYou,
                { Turn: TodayTurn.Hephaisto or TodayTurn.CI or TodayTurn.Agent } => TodaySection.Running,
                _ => null, // the author's turn, or not reviewed: the pull requests page has them
            };

            if (section is { } s)
            {
                rows.Add(new TodayRow($"pull:{p.Reference}", s, TodayKind.PullRequest, w.Turn, w.State, p.Title, p.Reference, since, w.Why,
                    w.Turn == TodayTurn.You ? TodayAction.Review : TodayAction.Link, p.Url, $"#{p.Number}", Deployment: deployment));
            }

            if (deployment is not null)
            {
                pulls.Add(p.Reference);
            }
        }

        // Followed commits nothing above stands for.
        foreach (var d in x.Deployments.Where(d => !d.Issues.Any(issues.Contains) && !d.PullRequests.Any(r => pulls.Contains(r.Reference))))
        {
            var w = WorkStates.Deployment(d, WorkStates.NotesOf(d, x.Notes));
            var at = d.Steps.Count > 0 ? d.Steps[^1].At : (DateTimeOffset?)null;

            if (at is { } last && last < x.DoneSince)
            {
                continue;
            }

            var url = d.Steps.LastOrDefault(s => s.Url is not null)?.Url;
            rows.Add(new TodayRow($"deployment:{d.Repository}@{d.Sha}", w.Done ? TodaySection.Done : w.Turn == TodayTurn.You ? TodaySection.NeedsYou : TodaySection.Running,
                TodayKind.Deployment, w.Turn, w.State, d.PullRequests.FirstOrDefault()?.Reference ?? $"{d.Repository}@{d.Short}", $"{d.Repository}@{d.Short}", at, w.Why,
                w.Turn == TodayTurn.You && url is not null ? TodayAction.ReadFinding : url is null ? TodayAction.Details : TodayAction.Link, url, "CI", Deployment: d));
        }

        // Incidents: while they are current - a signal since yesterday, or an action that waits
        // for approval - one row each, but one row per alert when an alert opened several (rc3:
        // twenty incidents of one noisy alert are one thing to look at, not twenty). The open
        // ones nobody touched for longer are one row. An action to approve is always its own row.
        var current = x.Incidents.Where(i => i.State == IncidentState.AwaitingApproval || i.LastSignalAt >= x.DoneSince).ToList();

        foreach (var part in current.GroupBy(i => (Pages: Pages(i.State), Alert: i.State == IncidentState.AwaitingApproval ? null : i.AlertName)))
        {
            var section = part.Key.Pages ? TodaySection.NeedsYou : TodaySection.Running;
            var turn = part.Key.Pages ? TodayTurn.You : TodayTurn.Hephaisto;

            if (part.Key.Alert is { } alert && part.Count() > 1)
            {
                var all = part.ToList();
                var workloads = all.Select(i => i.Workload).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var state = all.GroupBy(i => IncidentWord(i.State)).OrderByDescending(g => g.Count()).First().Key;
                rows.Add(new TodayRow($"incidents:alert:{alert}:{(part.Key.Pages ? "you" : "running")}", section, TodayKind.Incident, turn, state,
                    alert, $"{all.Count} incidents", all.Min(i => i.Since),
                    $"{all.Count} open incidents of one alert, the last signal {Ago(all.Max(i => i.LastSignalAt), x.DoneSince)}"
                        + (workloads.Count == 0 ? string.Empty : $": {string.Join(", ", workloads.Take(3))}{(workloads.Count > 3 ? $" and {workloads.Count - 3} more" : string.Empty)}"),
                    TodayAction.OpenIncident, IncidentsHref(alert: alert), "the alert's incidents"));
                continue;
            }

            foreach (var i in part)
            {
                rows.Add(new TodayRow($"incident:{i.Id}", section, TodayKind.Incident, turn, IncidentWord(i.State), i.Title, i.Workload ?? "incident", i.Since,
                    i.State switch
                    {
                        IncidentState.AwaitingApproval => "an action waits for your approval",
                        IncidentState.Escalated => "Hephaisto escalated it: a person decides",
                        _ => "Hephaisto is on it",
                    },
                    TodayAction.OpenIncident, IncidentId: i.Id));
            }
        }

        if (x.Incidents.Count > current.Count)
        {
            var older = x.Incidents.Except(current).ToList();
            var alerts = older.Select(i => i.AlertName).OfType<string>().Distinct(StringComparer.Ordinal).Count();
            rows.Add(new TodayRow("incidents:older", TodaySection.Running, TodayKind.Incident, TodayTurn.Nobody, "quiet",
                $"{older.Count} older open incidents", "incidents", older.Max(i => i.LastSignalAt),
                $"open, and no signal since yesterday{(alerts > 0 ? $", of {alerts} alerts" : string.Empty)}: the incidents tab groups them by alert, to close what is over or noise",
                TodayAction.OpenIncident, IncidentsHref(quiet: true), "the quiet ones"));
        }

        foreach (var item in x.Closed.Where(i => !i.Open && i.ClosedAt >= x.DoneSince && !issues.Contains(i.Reference)))
        {
            rows.Add(new TodayRow($"issue:{item.Reference}", TodaySection.Done, TodayKind.Issue, TodayTurn.Nobody, "closed", item.Title, item.Reference,
                item.ClosedAt, null, TodayAction.Details, ItemId: item.ItemId));
        }

        // In each part the work comes first and the incidents below it (rc3): they must not drown it.
        var open = rows.Where(r => r.Section != TodaySection.Done)
            .OrderBy(r => r.Section)
            .ThenBy(r => r.Kind == TodayKind.Incident)
            .ThenBy(r => r.Stage ?? TodayStage.Open)
            .ThenBy(r => r.Turn)
            .ThenBy(r => r.Since ?? DateTimeOffset.MaxValue);
        var done = rows.Where(r => r.Section == TodaySection.Done)
            .OrderByDescending(r => r.Since ?? DateTimeOffset.MinValue)
            .Take(DoneRows);

        return [.. open, .. done];
    }

    private static TodayRow IssueRow(TodayIssue i, TodayInputs x)
    {
        var c = i.Card;
        var item = i.Item;

        var section = !item.Open && c.Stage is not (TodayStage.Deploying or TodayStage.CheckFailed)
            ? TodaySection.Done
            : c.Group switch
            {
                "you" => TodaySection.NeedsYou,
                "agents" => TodaySection.Running,
                _ => TodaySection.Planned,
            };

        var action = c.Stage switch
        {
            TodayStage.CanBeDone when item.Open => TodayAction.MarkDone,
            TodayStage.PlanToReview when x.AgentsOn => TodayAction.HandToAgent,
            TodayStage.Open when x.TriageOn => TodayAction.Analyse,
            TodayStage.Open when x.AgentsOn => TodayAction.HandToAgent,
            TodayStage.CheckFailed when c.Link is not null => TodayAction.ReadFinding,
            TodayStage.NeedsReview when c.Up == TodayTurn.You && c.Link is not null => TodayAction.Review,
            TodayStage.NeedsReview when c.Up == TodayTurn.You => TodayAction.AnswerAgent,
            _ => TodayAction.Details,
        };

        return new TodayRow($"issue:{item.Reference}", section, TodayKind.Issue, c.Up, c.Word, item.Title, item.Reference, c.Since,
            c.Words == c.Word ? c.Detail : c.Detail is { } d ? $"{c.Words}: {d}" : c.Words,
            action, c.Link, c.LinkText, item.ItemId, c.Stage, c.Stage is TodayStage.Deploying or TodayStage.CheckFailed ? i.Deployment : null, CarriedOver: i.CarriedOver);
    }

    private static bool Pages(IncidentState state) => state is IncidentState.AwaitingApproval or IncidentState.Escalated;

    private static string Ago(DateTimeOffset at, DateTimeOffset doneSince) => at >= doneSince.AddDays(1) ? "today" : at >= doneSince ? "yesterday" : "before yesterday";

    /// <summary>The incidents page narrowed to one alert, or to the open incidents quiet for a day (rc3).</summary>
    public static string IncidentsHref(string? alert = null, bool quiet = false) =>
        "incidents?" + string.Join('&', new[]
        {
            alert is null ? null : $"alert={Uri.EscapeDataString(alert)}",
            quiet ? "signal=quiet" : null,
        }.OfType<string>().DefaultIfEmpty("state=open"));

    /// <summary>What the today view shows (rc3): everything, the work alone, or the incidents alone.</summary>
    public static IReadOnlyList<TodayRow> Show(IReadOnlyList<TodayRow> rows, string? show) => (show ?? string.Empty).ToLowerInvariant() switch
    {
        ShowWork => [.. rows.Where(r => r.Kind != TodayKind.Incident)],
        ShowIncidents => [.. rows.Where(r => r.Kind == TodayKind.Incident)],
        _ => rows,
    };

    /// <summary>The today view's filters, as <c>?show=</c> has them.</summary>
    public const string ShowAll = "all";

    public const string ShowWork = "work";

    public const string ShowIncidents = "incidents";

    /// <summary>An incident's state as one word.</summary>
    public static string IncidentWord(IncidentState state) => state switch
    {
        IncidentState.Detected or IncidentState.Triaging => "detected",
        IncidentState.Investigating => "investigating",
        IncidentState.AwaitingApproval => "needs approval",
        IncidentState.Acting => "acting",
        IncidentState.Verifying => "verifying",
        IncidentState.Escalated => "escalated",
        _ => state.ToString().ToLowerInvariant(),
    };

    /// <summary>The section's heading on the page.</summary>
    public static string Heading(TodaySection section) => section switch
    {
        TodaySection.NeedsYou => "needs you",
        TodaySection.Running => "running now",
        TodaySection.Planned => "planned today, not started",
        _ => "done recently",
    };
}
