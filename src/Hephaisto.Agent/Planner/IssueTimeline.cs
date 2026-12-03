using System.Globalization;
using Hephaisto.Agent.Agents;
using Hephaisto.Agent.Deployments;
using Hephaisto.Agent.Reviews;
using Hephaisto.Core.Planning;

namespace Hephaisto.Agent.Planner;

/// <summary>One thing that happened to an issue, for its page's timeline.</summary>
/// <param name="Who">Whose step it was: you, Claude, the agent, Hephaisto, CI - the today view's turns.</param>
/// <param name="Url">Where it can be read, when somewhere; a link only through <c>Display.HttpUrl</c>.</param>
public sealed record IssueEvent(DateTimeOffset At, string What, TodayTurn Who, string? Url = null);

/// <summary>Everything the issue page's timeline is made of, gathered by the page.</summary>
/// <param name="Item">The board's item; null for an issue that is not on the board.</param>
/// <param name="AgentLabel">The label that hands an issue to an agent: its time is the hand-over.</param>
/// <param name="Pulls">Hephaisto's reviewer's rows of the issue's pull requests.</param>
/// <param name="Session">The issue's Claude Code session, the owner's or the agent's, when there is one.</param>
public sealed record IssueTimelineInputs(
    BoardItem? Item,
    string AgentLabel,
    IssueNotes? Notes,
    TriageRun? Triage,
    IReadOnlyList<PullRequestReviewRow> Pulls,
    IReadOnlyList<DeploymentView> Deployments,
    OwnerSessionView? Session);

/// <summary>
/// The issue page's timeline (v0.17.0-rc3): what happened when, oldest first - opened, handed to an
/// agent, Claude asked and answered, pull requests and Hephaisto's review rounds, the deployment's
/// steps and checks, closed. Every fact is one the console already holds; nothing is read for it.
/// Pure: <c>IssueTimelineTests</c>.
/// </summary>
public static class IssueTimeline
{
    public static IReadOnlyList<IssueEvent> Of(IssueTimelineInputs x)
    {
        ArgumentNullException.ThrowIfNull(x);

        var events = new List<IssueEvent>();

        if (x.Item is { } item)
        {
            events.Add(new IssueEvent(item.CreatedAt, $"opened by {item.Author}", TodayTurn.Author, item.Url));

            if (item.Labels.FirstOrDefault(l => string.Equals(l.Name, x.AgentLabel, StringComparison.OrdinalIgnoreCase)) is { AddedAt: { } handed })
            {
                events.Add(new IssueEvent(handed, "handed to a coding agent", TodayTurn.You));
            }

            foreach (var pr in item.PullRequests)
            {
                var word = pr.State switch
                {
                    BoardPullState.Merged => "merged",
                    BoardPullState.Closed => "closed without a merge",
                    _ => "opened",
                };
                events.Add(new IssueEvent(pr.At, $"pull request {pr.Reference} {word}", pr.State == BoardPullState.Open ? TodayTurn.Agent : TodayTurn.You, pr.Url));
            }

            if (!item.Open && item.ClosedAt is { } closed)
            {
                events.Add(new IssueEvent(closed, "closed", TodayTurn.You, item.Url));
            }
        }

        if (x.Triage is { } run)
        {
            events.Add(new IssueEvent(run.StartedAt, $"Claude asked for an analysis by {run.RequestedBy}{(run.OnRunner ? " (on the developer machine)" : string.Empty)}", TodayTurn.You));

            if (run.EndedAt is { } ended)
            {
                events.Add(new IssueEvent(ended, $"Claude's analysis {run.State.ToString().ToLowerInvariant()}{(run.Message is { Length: > 0 } m ? $": {m}" : string.Empty)}", TodayTurn.Claude));
            }
        }

        if (x.Notes is { AnalysisAt: { } analysed } notes && (x.Triage?.EndedAt is not { } end || Math.Abs((end - analysed).TotalMinutes) > 2))
        {
            events.Add(new IssueEvent(analysed, notes.AnalysisHasPlan ? "Claude's analysis with an implementation plan posted" : "Claude's analysis posted", TodayTurn.Claude));
        }

        foreach (var pull in x.Pulls)
        {
            if (pull.Last is { At: { } reviewed } last)
            {
                events.Add(new IssueEvent(reviewed, $"Hephaisto's review of {pull.Reference}, round {last.Round.ToString(CultureInfo.InvariantCulture)}: {last.Verdict.Replace('_', ' ')}", TodayTurn.Hephaisto, last.Url));
            }
        }

        foreach (var d in x.Deployments)
        {
            foreach (var step in d.Steps)
            {
                events.Add(new IssueEvent(step.At, $"{d.Repository}@{d.Short}: {step.Stage}{(step.Detail is { Length: > 0 } detail ? $" ({detail})" : string.Empty)}", TodayTurn.CI, step.Url));
            }
        }

        if (x.Notes?.Startup is { } startup)
        {
            events.Add(new IssueEvent(startup.At, $"startup check: {startup.Result}", TodayTurn.Agent, startup.Url));
        }

        if (x.Notes?.Settled is { } settled)
        {
            events.Add(new IssueEvent(settled.At, $"settled check: {settled.Result}", TodayTurn.Agent, settled.Url));
        }

        if (x.Session is { CreatedAt: { } opened } session)
        {
            events.Add(new IssueEvent(opened, $"{(session.Agent ? "the agent's" : "your")} Claude Code session \"{session.Title}\" created", session.Agent ? TodayTurn.Agent : TodayTurn.You));
        }

        return [.. events.OrderBy(e => e.At)];
    }
}
