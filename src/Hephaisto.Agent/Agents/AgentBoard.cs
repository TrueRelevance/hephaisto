using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Hephaisto.Agent.GitHub;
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
public sealed record AgentRunnerReport(string Runner, IReadOnlyList<AgentSessionReport> Sessions, IReadOnlyList<string>? Problems);

/// <summary>A runner as last heard from.</summary>
public sealed record AgentRunnerView(string Runner, string Login, DateTimeOffset SeenAt, bool Stale, IReadOnlyList<AgentSessionReport> Sessions, IReadOnlyList<string> Problems);

/// <summary>An issue for an agent: on the board, open, and labelled.</summary>
/// <param name="Auto">Handed over by <see cref="GitHubAgentOptions.AutoStart"/>, not by a person's click.</param>
/// <param name="Check">
/// Not handed over: its merge is in production and the agent is asked to check it (#322). A
/// session the runner starts for it is told to check, read only, not to implement.
/// </param>
public sealed record AgentWorkItem(string ItemId, string Repository, int Number, string Title, string Url, string? Body, bool Auto, bool Check = false);

/// <summary>What <c>GET /api/runner/work</c> answers.</summary>
/// <param name="Reviewer">The account whose reviews the runner hands on: Hephaisto's.</param>
/// <param name="Label">The label that hands an issue over.</param>
/// <param name="Issues">Every issue an agent should work on now. The runner starts a session for each it has none for.</param>
public sealed record AgentWork(bool Enabled, string? Reviewer, string Label, IReadOnlyList<AgentWorkItem> Issues, string? Problem);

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
    Deployments.DeploymentTracker? deployments = null)
{
    private readonly ConcurrentDictionary<string, AgentRunnerView> runners = new(StringComparer.OrdinalIgnoreCase);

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

    public void Report(AgentRunnerReport report, string login)
    {
        ArgumentNullException.ThrowIfNull(report);

        var name = string.IsNullOrWhiteSpace(report.Runner) ? login : report.Runner.Trim();
        var sessions = report.Sessions?.Take(200).ToList() ?? [];
        runners[name] = new AgentRunnerView(name, login, clock.UtcNow, false, sessions, [.. (report.Problems ?? []).Take(20)]);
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

        if (planner.Kept is not { Board: { } board } kept)
        {
            return new AgentWork(true, Reviewer(kept: null), agents.Label, [], "the board has not been read yet");
        }

        var open = kept.Entries.Select(e => e.Item).Where(i => i.Open).ToList();
        var handed = open.Where(i => Has(i, agents.Label)).Select(i => Item(i, auto: false)).ToList();

        // An issue whose deployment Hephaisto asked the agent to check (#322) is its work for a
        // while, labelled or not, and closed by the merge or not: the runner starts a session
        // for the check where there is none. Hephaisto does not hand it over by the label.
        if (deployments is not null)
        {
            handed.AddRange(board.Items
                .Where(i => (!i.Open || !Has(i, agents.Label)) && deployments.Verifying(i.Reference))
                .Select(i => Item(i, auto: false) with { Check = true }));
        }

        if (agents.AutoStart.Enabled)
        {
            var statuses = o.Planner.BoardStatuses();
            var room = agents.AutoStart.MaxActive - handed.Count;

            handed.AddRange(open
                .Where(i => room > 0 && !Has(i, agents.Label) && Has(i, agents.AutoStart.Label)
                    && statuses.Stage(i.Field(PlannerQueue.StatusField)) == BoardStage.Ready)
                .OrderBy(i => i.Field(PlannerQueue.PriorityField) ?? "~", StringComparer.Ordinal)
                .ThenBy(i => i.CreatedAt)
                .Take(Math.Max(0, room))
                .Select(i => Item(i, auto: true)));
        }

        return new AgentWork(true, Reviewer(kept), agents.Label, handed, null);
    }

    private string? Reviewer(PlannerSnapshot? kept) =>
        reviews.Snapshot.BotLogin ?? kept?.BotLogin ?? (string.IsNullOrWhiteSpace(github.CurrentValue.BotLogin) ? null : github.CurrentValue.BotLogin.Trim());

    private static bool Has(BoardItem item, string label) =>
        item.Labels.Any(l => string.Equals(l.Name, label, StringComparison.OrdinalIgnoreCase));

    private static AgentWorkItem Item(BoardItem i, bool auto) => new(i.ItemId, i.Repository, i.Number, i.Title, i.Url, i.Body, auto);
}
