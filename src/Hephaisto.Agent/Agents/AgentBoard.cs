using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Hephaisto.Agent.GitHub;
using Hephaisto.Agent.Investigations.Jobs;
using Hephaisto.Agent.Planner;
using Hephaisto.Agent.Reviews;
using Hephaisto.Core.Abstractions;
using Hephaisto.Core.Planning;

namespace Hephaisto.Agent.Agents;

/// <summary>One agent-deck session as a runner reports it.</summary>
/// <param name="Status">agent-deck's word: <c>running</c>, <c>waiting</c>, <c>idle</c>, <c>stopped</c>, <c>error</c>.</param>
/// <param name="Repository"><c>owner/repo</c> of the issue it works on, when its title names one.</param>
/// <param name="PullRequest">The pull request that closes the issue, when one is open or merged.</param>
/// <param name="ReviewsHandedOn">How many of the reviewer's reviews the runner passed to the agent.</param>
/// <param name="Note">The runner's own word on it: why it was not started, what it is waiting for.</param>
public sealed record AgentSessionReport(
    string Id,
    string Title,
    string Status,
    string? Repository,
    int? Number,
    string? Path,
    AgentPullRequestReport? PullRequest,
    int ReviewsHandedOn,
    DateTimeOffset? LastActivityAt,
    string? Note);

/// <param name="State"><c>open</c>, <c>closed</c> or <c>merged</c>.</param>
/// <param name="LastVerdict">The newest review of Hephaisto's, <c>approve</c>, <c>comment</c> or <c>request_changes</c>.</param>
public sealed record AgentPullRequestReport(int Number, string Url, string State, int Reviews, string? LastVerdict);

/// <summary>What a runner sends on every pass.</summary>
/// <param name="Runner">A name for the machine, e.g. its host name.</param>
/// <param name="Problems">What the runner could not do, in its own words: a missing checkout, a failed launch.</param>
/// <param name="Queued">The issues for an agent it did not start one for, and why (rc7): shown on the planner's card.</param>
/// <param name="Owned">The sessions of the owner's group (v0.17.0-rc3): the empty ones "open in Claude Code" asked for. Never an agent's.</param>
public sealed record AgentRunnerReport(string Runner, IReadOnlyList<AgentSessionReport> Sessions, IReadOnlyList<string>? Problems, IReadOnlyList<AgentQueuedReport>? Queued = null,
    IReadOnlyList<AgentOwnedSession>? Owned = null);

/// <summary>
/// A session of the owner's own agent-deck group (v0.17.0-rc3), as the runner lists it. The runner
/// made it empty for the owner to type into; Hephaisto sends it nothing, counts it toward no limit,
/// and never archives it.
/// </summary>
/// <param name="Title">The identifier (<c>owner/repo#n</c>, <c>incident &lt;id8&gt;</c>), a space and a short title: <see cref="SessionTitles"/>.</param>
public sealed record AgentOwnedSession(string Id, string Title, string Status, string? Path, bool Archived, DateTimeOffset? CreatedAt, DateTimeOffset? LastActivityAt);

/// <summary>
/// An ask for an empty Claude Code session (v0.17.0-rc3): somebody pressed "open in Claude Code"
/// on an issue or an incident. The runner makes sure a session titled <paramref name="Title"/>
/// lives in the owner's group - a new one, or the newest archived or stopped one brought back -
/// and sends it no prompt and no message.
/// </summary>
/// <param name="Identifier"><c>owner/repo#n</c> or <c>incident &lt;id8&gt;</c>: what the session's title starts with.</param>
/// <param name="Repository"><c>owner/repo</c> whose checkout it starts in; null: the workspace root.</param>
public sealed record AgentOpenAsk(string Identifier, string Title, string? Repository, string RequestedBy, DateTimeOffset AskedAt, string? Draft = null);

/// <summary>A session for an issue or an incident, as a page shows it beside "open in Claude Code".</summary>
/// <param name="Agent">The issue's coding agent's session, not the owner's own: what is typed there reaches the agent.</param>
/// <param name="Live">Not archived, and neither stopped nor ended in an error.</param>
public sealed record OwnerSessionView(string Title, string Status, DateTimeOffset? CreatedAt, DateTimeOffset? LastActivityAt, string Runner, bool Archived, bool Agent)
{
    public bool Live => !Archived && Status is not ("stopped" or "error");

    /// <summary>What the owner types on the developer machine to reach it.</summary>
    public string AttachCommand => $"agent-deck session attach \"{Title.Replace("\"", string.Empty, StringComparison.Ordinal)}\"";
}

/// <summary>How an ask for an empty session went.</summary>
public enum OwnerSessionOutcome
{
    /// <summary>Asked: the runner opens it within its next pass.</summary>
    Asked,

    /// <summary>A live session for it exists: open that one, no second is made.</summary>
    Exists,

    /// <summary>Coding agents are off on this install: there is no runner to ask.</summary>
    Off,

    /// <summary>No runner reported lately: nobody would take the ask.</summary>
    NoRunner,
}

/// <summary>An issue for an agent that has none yet, and the runner's reason (rc7).</summary>
public sealed record AgentQueuedReport(string Repository, int Number, string Reason);

/// <summary>A runner as last heard from.</summary>
public sealed record AgentRunnerView(string Runner, string Login, DateTimeOffset SeenAt, bool Stale, IReadOnlyList<AgentSessionReport> Sessions, IReadOnlyList<string> Problems,
    IReadOnlyList<AgentQueuedReport>? Queued = null, IReadOnlyList<AgentOwnedSession>? Owned = null);

/// <summary>
/// Where an issue handed to an agent stands, as the freshest runner reported it (rc7): its
/// session and pull request, or why it has none yet. Null fields: not reported.
/// </summary>
/// <param name="Runner">The runner the state is from; null when no runner reported lately.</param>
/// <param name="Session">agent-deck's word for the issue's session, when it has one.</param>
/// <param name="Queued">Why the runner did not start a session for it.</param>
public sealed record AgentIssueState(string? Runner, string? Session, AgentPullRequestReport? PullRequest, string? Queued, string? Note, DateTimeOffset? SeenAt);

/// <summary>An issue for an agent: on the board, open, and labelled.</summary>
/// <param name="Auto">Handed over by <see cref="GitHubAgentOptions.AutoStart"/>, not by a person's click.</param>
/// <param name="Check">
/// Not handed over: its merge is in production and the agent is asked to check it (#322). A
/// session the runner starts for it is told to check, read only, not to implement.
/// </param>
/// <param name="Analyse">
/// Not handed over either: a person asked Claude about it (v0.16.0-rc5). The runner starts a
/// session titled <see cref="AgentAnalysisAsk.Title"/> that answers and implements nothing - it
/// does not count toward the one agent per repository.
/// </param>
public sealed record AgentWorkItem(string ItemId, string Repository, int Number, string Title, string Url, string? Body, bool Auto, bool Check = false, AgentAnalysisAsk? Analyse = null);

/// <summary>An ask for Claude's analysis, as the runner gets it.</summary>
/// <param name="Title">The session's title: the issue, the word, the attempt.</param>
/// <param name="Request">What the person asked Claude to look at, when they wrote something.</param>
public sealed record AgentAnalysisAsk(Guid AttemptId, string Title, string? Request, string RequestedBy);

/// <summary>What <c>GET /api/runner/work</c> answers.</summary>
/// <param name="Reviewer">The account whose reviews the runner hands on: Hephaisto's.</param>
/// <param name="Label">The label that hands an issue over.</param>
/// <param name="Issues">Every issue an agent should work on now. The runner starts a session for each it has none for.</param>
/// <param name="Finished">
/// The issues of the board that are done (rc7): closed, or with the Status of the last column,
/// lately (<see cref="FinishedFor"/>), and no check of their deployment running. The runner
/// archives the sessions it has for them, which frees the repository for the next agent.
/// </param>
/// <param name="Investigations">
/// Incidents Hephaisto investigates on the developer machine first (v0.17.0): the runner starts a
/// read-only session titled <see cref="AgentInvestigationAsk.Title"/> for each it has none for. A
/// list of its own, not issues: a runner that does not know it leaves it, and the Job takes them.
/// </param>
/// <param name="HumanTitles">
/// Hephaisto finds sessions by their identifier (v0.17.0-rc3, <see cref="SessionTitles"/>), so the
/// runner may put a short human title after it, and rename a session still titled by the
/// identifier alone. An older Hephaisto does not send it, and the runner titles as before.
/// </param>
/// <param name="Open">Empty sessions the owner asked for (v0.17.0-rc3), in the owner's own group.</param>
/// <param name="Reviews">
/// Pull request reviews on the developer machine (#343): since #346 every model's, each in an
/// agent-deck session - Claude Code for Claude's models, Codex for OpenAI's. A review nobody took waits.
/// </param>
/// <param name="Tasks">
/// What coder Jobs did until rc25 - a code fix's plan and implementation, the weekly review's
/// batches - each in an agent-deck session (<see cref="RunnerTasks"/>). A task nobody took waits.
/// </param>
/// <param name="Reviewed">
/// The open pull requests whose newest reviewed head has every review it gets (rc26): the
/// reviewer's, and on a first round the second opinion's, or one left out. The runner hands a
/// head's reviews to the agent once, together, only when the head is here; a head whose second
/// opinion is still to come waits. An older Hephaisto sends none, and the runner hands each on.
/// </param>
public sealed record AgentWork(bool Enabled, string? Reviewer, string Label, IReadOnlyList<AgentWorkItem> Issues, string? Problem, IReadOnlyList<string>? Finished = null,
    IReadOnlyList<AgentInvestigationAsk>? Investigations = null, bool HumanTitles = false, IReadOnlyList<AgentOpenAsk>? Open = null,
    IReadOnlyList<AgentReviewAsk>? Reviews = null, IReadOnlyList<AgentTaskAsk>? Tasks = null, IReadOnlyList<AgentReviewedHead>? Reviewed = null)
{
    /// <summary>How long a done issue is named in <see cref="Finished"/>: long enough for a runner that was away.</summary>
    public static readonly TimeSpan FinishedFor = TimeSpan.FromDays(14);
}

/// <summary>A pull request's head whose reviews are all in (rc26): <see cref="AgentWork.Reviewed"/>.</summary>
/// <param name="Sha">The head the newest reviews are of.</param>
/// <param name="Final">The reviewer's rounds are used up: after the author's answer a person takes over.</param>
public sealed record AgentReviewedHead(string Repository, int Number, string Sha, bool Final);

/// <summary>Whether a runner on a developer machine is there to take an ask (v0.16.0-rc5).</summary>
public interface IRunnerPresence
{
    /// <summary>The name of a runner that reported lately, while coding agents are on; otherwise null.</summary>
    string? FreshRunner();
}

/// <summary>
/// The agents (v0.16.0): what each runner last reported, and which issues are for an agent. The
/// reports are memory - a runner reports every half minute, so a restart is blind for that long
/// and nothing more. The issues are the board's: the label is the record.
/// </summary>
public sealed class AgentBoard(
    IOptionsMonitor<GitHubOptions> github,
    PlannerService planner,
    PullRequestReviewRunner reviews,
    IClock clock,
    Deployments.DeploymentTracker? deployments = null,
    TriageRunner? triage = null,
    RunnerInvestigations? investigations = null,
    RunnerReviews? runnerReviews = null,
    RunnerTasks? tasks = null) : IRunnerPresence
{
    private readonly ConcurrentDictionary<string, AgentRunnerView> runners = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The owner's asks for an empty session, by identifier: memory, like the reports - a restart forgets an ask the runner did not take yet.</summary>
    private readonly ConcurrentDictionary<string, AgentOpenAsk> opens = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long an ask waits for a runner to take it; afterwards the page offers the button again.</summary>
    public static readonly TimeSpan OpenAskFor = TimeSpan.FromMinutes(10);

    public event Action? Changed;

    public bool Enabled => github.CurrentValue is { Enabled: true, Agents.Enabled: true };

    public IReadOnlyList<AgentRunnerView> Runners
    {
        get
        {
            var stale = github.CurrentValue.Agents.StaleAfter;
            var now = clock.UtcNow;

            return [.. runners.Values.Select(r => r with { Stale = now - r.SeenAt > stale }).OrderBy(r => r.Runner, StringComparer.OrdinalIgnoreCase)];
        }
    }

    public string? FreshRunner() => Enabled ? Runners.FirstOrDefault(r => !r.Stale)?.Runner : null;

    public void Report(AgentRunnerReport report, string login)
    {
        ArgumentNullException.ThrowIfNull(report);

        var name = string.IsNullOrWhiteSpace(report.Runner) ? login : report.Runner.Trim();
        var sessions = report.Sessions?.Take(200).ToList() ?? [];
        var owned = report.Owned?.Take(200).ToList() ?? [];
        runners[name] = new AgentRunnerView(name, login, clock.UtcNow, false, sessions, [.. (report.Problems ?? []).Take(20)], [.. (report.Queued ?? []).Take(100)], owned);

        // An ask the runner answered with a live session is done; the session is shown from now on.
        foreach (var ask in opens.Values)
        {
            if (owned.Any(o => SessionTitles.Matches(o.Title, ask.Identifier) && new OwnerSessionView(o.Title, o.Status, o.CreatedAt, o.LastActivityAt, name, o.Archived, false).Live))
            {
                opens.TryRemove(ask.Identifier, out _);
            }
        }

        // A session for an ask of Claude's: the ask is taken, and the coder Job leaves it.
        if (triage is not null)
        {
            foreach (var session in sessions)
            {
                if (AnalysisAttempt(session.Title) is { } attempt)
                {
                    triage.PickedUp(attempt, name);
                }
            }
        }

        // A session for an investigation (v0.17.0): the run is taken, and the Job leaves it.
        if (investigations is not null)
        {
            foreach (var session in sessions)
            {
                if (RunnerInvestigations.Attempt(session.Title) is { } attempt)
                {
                    investigations.PickedUp(attempt, name);
                }
            }
        }

        Changed?.Invoke();
    }

    /// <summary>The issues an agent should work on: labelled by a person, and - with auto start - Ready ones the person allowed, while there is room.</summary>
    public AgentWork Work()
    {
        var o = github.CurrentValue;
        var agents = o.Agents;

        if (!Enabled)
        {
            return new AgentWork(false, null, agents.Label, [], "coding agents are off on this install");
        }

        // Investigations do not wait for the board: an incident is not an issue. Nor do the owner's sessions.
        IReadOnlyList<AgentInvestigationAsk> investigating = investigations?.ForRunner ?? [];
        var open = OpenAsks();

        if (planner.Kept is not { Board: { } board } kept)
        {
            return new AgentWork(true, Reviewer(kept: null), agents.Label, [], "the board has not been read yet", Investigations: investigating, HumanTitles: true, Open: open,
                Reviews: runnerReviews?.ForRunner, Tasks: tasks?.ForRunner, Reviewed: ReviewedHeads());
        }

        var openItems = kept.Entries.Select(e => e.Item).Where(i => i.Open).ToList();
        // An issue whose Status reached the last column is done, label or not (rc7): no agent for it.
        var stages = o.Planner.BoardStatuses();
        var handed = openItems.Where(i => Has(i, agents.Label) && stages.Stage(i.Field(PlannerQueue.StatusField)) != BoardStage.Done).Select(i => Item(i, auto: false)).ToList();

        // An issue whose deployment Hephaisto asked the agent to check (#322) is its work for a
        // while, labelled or not, and closed by the merge or not: the runner starts a session
        // for the check where there is none. Hephaisto does not hand it over by the label.
        if (deployments is not null)
        {
            handed.AddRange(board.Items
                .Where(i => (!i.Open || !Has(i, agents.Label)) && deployments.Verifying(i))
                .Select(i => Item(i, auto: false) with { Check = true }));
        }

        // Asks for Claude's analysis (rc5): open or closed, on the board or not - asked about is enough.
        if (triage is not null)
        {
            foreach (var ask in triage.ForRunner)
            {
                var item = board.Items.FirstOrDefault(i => string.Equals(i.Repository, ask.Repository, StringComparison.OrdinalIgnoreCase) && i.Number == ask.Number);
                // The identifier, then the issue's title for a person (rc3); the runner launches it as it is.
                handed.Add(new AgentWorkItem(item?.ItemId ?? string.Empty, ask.Repository, ask.Number, item?.Title ?? ask.Reference, ask.Url, item?.Body, false,
                    Analyse: new AgentAnalysisAsk(ask.AttemptId, SessionTitles.Analysis(ask.Repository, ask.Number, ask.AttemptId, item?.Title), ask.Request, ask.RequestedBy)));
            }
        }

        if (agents.AutoStart.Enabled)
        {
            var statuses = o.Planner.BoardStatuses();
            var room = agents.AutoStart.MaxActive - handed.Count(h => h.Analyse is null);

            handed.AddRange(openItems
                .Where(i => room > 0 && !Has(i, agents.Label) && Has(i, agents.AutoStart.Label)
                    && statuses.Stage(i.Field(PlannerQueue.StatusField)) == BoardStage.Ready)
                .OrderBy(i => i.Field(PlannerQueue.PriorityField) ?? "~", StringComparer.Ordinal)
                .ThenBy(i => i.CreatedAt)
                .Take(Math.Max(0, room))
                .Select(i => Item(i, auto: true)));
        }

        // Done lately, and not on its way into production nor being checked after its rollout:
        // its sessions can go (rc7). Since rc8 also not while its merge is followed - CI, rollout,
        // the checks - so the agent that made the change keeps its session through them.
        var since = clock.UtcNow - AgentWork.FinishedFor;
        var asked = handed.Select(h => $"{h.Repository}#{h.Number}").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var finished = board.Items
            .Where(i => !i.Open
                ? (i.ClosedAt ?? i.UpdatedAt) >= since
                : stages.Stage(i.Field(PlannerQueue.StatusField)) == BoardStage.Done && (i.FieldChangedAt(PlannerQueue.StatusField) ?? i.UpdatedAt) >= since)
            .Where(i => !asked.Contains(i.Reference) && deployments?.Verifying(i) != true && deployments?.Deploying(i) != true)
            .Select(i => i.Reference)
            .ToList();

        return new AgentWork(true, Reviewer(kept), agents.Label, handed, null, finished, investigating, HumanTitles: true, Open: open, Reviews: runnerReviews?.ForRunner,
            Tasks: tasks?.ForRunner, Reviewed: ReviewedHeads());
    }

    /// <summary>
    /// The reviewer's open rows whose reviews are all in (rc26): reviewed, ready or out of rounds.
    /// A head whose second opinion is still to come is Waiting or Reviewing, and is not here.
    /// </summary>
    private IReadOnlyList<AgentReviewedHead> ReviewedHeads() =>
        ReviewedHeadsOf(reviews.Snapshot.Rows, github.CurrentValue.PullRequestReview.MaxReviewsPerPullRequest);

    internal static IReadOnlyList<AgentReviewedHead> ReviewedHeadsOf(IEnumerable<PullRequestReviewRow> rows, int maxRounds) =>
        [.. rows
            .Where(r => r is { ClosedAt: null, Last: not null, State: PullRequestReviewState.Reviewed or PullRequestReviewState.Ready or PullRequestReviewState.HandedOver })
            .Select(r => new AgentReviewedHead(r.Repository, r.Number, r.Last!.Sha, r.Rounds >= (r.Light ? 1 : maxRounds)))];

    /// <summary>
    /// The session to show for an issue or an incident (rc3): the owner's own live one, else the
    /// issue's agent's live one, else the owner's newest that is archived or stopped - on the
    /// freshest runners first. Null when there is none.
    /// </summary>
    public OwnerSessionView? SessionFor(string identifier)
    {
        var all = Runners.OrderBy(r => r.Stale).ThenByDescending(r => r.SeenAt).ToList();
        var owned = all.SelectMany(r => (r.Owned ?? []).Where(o => SessionTitles.Matches(o.Title, identifier))
                .Select(o => new OwnerSessionView(o.Title, o.Status, o.CreatedAt, o.LastActivityAt, r.Runner, o.Archived, false)))
            .ToList();
        var agent = all.SelectMany(r => r.Sessions.Where(s => SessionTitles.Matches(s.Title, identifier) && AnalysisAttempt(s.Title) is null)
                .Select(s => new OwnerSessionView(s.Title, s.Status, null, s.LastActivityAt, r.Runner, false, true)))
            .ToList();

        return owned.Where(v => v.Live).OrderByDescending(v => v.CreatedAt).FirstOrDefault()
            ?? agent.FirstOrDefault(v => v.Live)
            ?? owned.OrderByDescending(v => v.LastActivityAt ?? v.CreatedAt).FirstOrDefault();
    }

    /// <summary>An ask of the owner's the runner has not answered yet, while it is young enough to wait for.</summary>
    public AgentOpenAsk? PendingOpen(string identifier) =>
        opens.TryGetValue(identifier, out var ask) && clock.UtcNow - ask.AskedAt < OpenAskFor ? ask : null;

    /// <summary>
    /// "Open in Claude Code" (rc3): asks the runner for an empty session titled
    /// <paramref name="title"/>, unless a live one for <paramref name="identifier"/> exists - then
    /// that one is the answer, and no second is made. A stopped or archived one of the owner's is
    /// brought back by the runner rather than doubled. <paramref name="draft"/> (rc8) is typed into
    /// a new session's prompt and not sent: what the session is about.
    /// </summary>
    public (OwnerSessionOutcome Outcome, string Message) Open(string identifier, string title, string? repository, string requestedBy, string? draft = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);

        if (!Enabled)
        {
            return (OwnerSessionOutcome.Off, "coding agents are off on this install (github.agents.enabled), so no runner opens a session");
        }

        if (SessionFor(identifier) is { Live: true } live)
        {
            return (OwnerSessionOutcome.Exists, $"a session exists already: {live.Title}");
        }

        if (FreshRunner() is not { } runner)
        {
            return (OwnerSessionOutcome.NoRunner, "no runner on the developer machine reported lately, so nobody would open it");
        }

        opens[identifier] = new AgentOpenAsk(identifier, title, repository, requestedBy, clock.UtcNow, string.IsNullOrWhiteSpace(draft) ? null : draft);
        Changed?.Invoke();

        return (OwnerSessionOutcome.Asked, $"asked the runner on {runner} for an empty session titled \"{title}\"");
    }

    private IReadOnlyList<AgentOpenAsk> OpenAsks()
    {
        foreach (var old in opens.Values.Where(a => clock.UtcNow - a.AskedAt >= OpenAskFor))
        {
            opens.TryRemove(old.Identifier, out _);
        }

        return [.. opens.Values.OrderBy(a => a.AskedAt)];
    }

    /// <summary>
    /// Where an issue for an agent stands (rc7): its session on the freshest runner that reported
    /// one, else that runner's reason for not starting it, else only which runner is around.
    /// </summary>
    public AgentIssueState StateOf(string repository, int number)
    {
        var fresh = Runners.Where(r => !r.Stale).OrderByDescending(r => r.SeenAt).ToList();

        foreach (var runner in fresh)
        {
            // By the identifier (rc3): a human title may follow it, and a bare one of before rc3 still counts.
            if (runner.Sessions.FirstOrDefault(s => SessionTitles.IsIssueSession(s.Title, repository, number)) is { } session)
            {
                return new AgentIssueState(runner.Runner, session.Status, session.PullRequest, null, session.Note, runner.SeenAt);
            }
        }

        foreach (var runner in fresh)
        {
            if (runner.Queued?.FirstOrDefault(q => string.Equals(q.Repository, repository, StringComparison.OrdinalIgnoreCase) && q.Number == number) is { } queued)
            {
                return new AgentIssueState(runner.Runner, null, null, queued.Reason, null, runner.SeenAt);
            }
        }

        return new AgentIssueState(fresh.FirstOrDefault()?.Runner, null, null, null, null, fresh.FirstOrDefault()?.SeenAt);
    }

    private string? Reviewer(PlannerSnapshot? kept) =>
        reviews.Snapshot.BotLogin ?? kept?.BotLogin ?? (string.IsNullOrWhiteSpace(github.CurrentValue.BotLogin) ? null : github.CurrentValue.BotLogin.Trim());

    /// <summary>The attempt in a session title <see cref="TriageRun.AnalysisTitle"/> wrote - a human title may follow it (rc3) - or null.</summary>
    internal static Guid? AnalysisAttempt(string? title)
    {
        var parts = (title ?? string.Empty).Trim().Split(' ');

        return parts is [var issue, "analysis", var id, ..] && issue.Contains('#', StringComparison.Ordinal) && id.Length == 32 && Guid.TryParseExact(id, "N", out var attempt)
            ? attempt
            : null;
    }

    private static bool Has(BoardItem item, string label) =>
        item.Labels.Any(l => string.Equals(l.Name, label, StringComparison.OrdinalIgnoreCase));

    private static AgentWorkItem Item(BoardItem i, bool auto) => new(i.ItemId, i.Repository, i.Number, i.Title, i.Url, i.Body, auto);
}
