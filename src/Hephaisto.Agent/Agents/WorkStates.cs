using Hephaisto.Agent.Deployments;
using Hephaisto.Agent.Planner;
using Hephaisto.Agent.Reviews;

namespace Hephaisto.Agent.Agents;

/// <summary>
/// Where a session or a pull request stands, in one word, with whose turn it is and why
/// (v0.17.0). The agents page and the today view both ask this, so a session reads the same on
/// both.
/// </summary>
/// <param name="State">One or two words: <c>running</c>, <c>waiting for you</c>, <c>in review</c>, ...</param>
/// <param name="Turn">Who acts next.</param>
/// <param name="Why">One line: the round, the reason, what it waits for.</param>
/// <param name="Done">Nothing is left to do: merged, closed, verified.</param>
public sealed record WorkState(string State, TodayTurn Turn, string? Why, bool Done = false);

/// <summary>The one place that says what a session or a pull request waits for (v0.17.0). Pure: <c>WorkStatesTests</c> holds each row.</summary>
public static class WorkStates
{
    /// <summary>A pull request, by its reviewer's row: you, Hephaisto's round n of the most, the author, or CI after the merge.</summary>
    public static WorkState OfPull(PullRequestReviewRow pull, DeploymentView? deployment, int maxRounds, IssueNotes? notes = null)
    {
        ArgumentNullException.ThrowIfNull(pull);

        var next = Math.Min(pull.Rounds + 1, maxRounds);

        return pull.State switch
        {
            PullRequestReviewState.Ready => new("ready for you", TodayTurn.You,
                $"Hephaisto's round {pull.Rounds} of {maxRounds} found nothing blocking: review and merge"),
            PullRequestReviewState.HandedOver => new("ready for you", TodayTurn.You,
                $"all {maxRounds} review rounds are used up: a person takes over"),
            PullRequestReviewState.Waiting => new("review queued", TodayTurn.Hephaisto,
                $"round {next} of {maxRounds} starts once the pull request is quiet and a slot is free"),
            PullRequestReviewState.Reviewing => new("in review", TodayTurn.Hephaisto, $"round {next} of {maxRounds} runs now"),
            PullRequestReviewState.WaitingForBase => new("waits for its base", TodayTurn.Hephaisto, pull.Note ?? "stacked on a pull request that is not approved yet"),
            PullRequestReviewState.Failed => new("review failed", TodayTurn.Hephaisto,
                $"round {next} of {maxRounds} failed{(pull.Note is { Length: > 0 } note ? $": {note}" : string.Empty)}; tried again within the hour"),
            PullRequestReviewState.Reviewed => new("author's turn", TodayTurn.Author,
                $"round {pull.Rounds} of {maxRounds} asked for changes{(pull.Last?.Verdict is { } v ? $" ({v.Replace('_', ' ')})" : string.Empty)}: the author answers, then Hephaisto reviews again"),
            PullRequestReviewState.Skipped => new("not reviewed", TodayTurn.Author, pull.Note ?? "a draft, or an author Hephaisto skips"),
            PullRequestReviewState.Merged => deployment is { } d && Deployment(d, notes) is { Done: false } on
                ? on with { Why = $"merged; {on.Why}" }
                : new("merged", TodayTurn.Nobody, deployment is { } done ? $"{done.Short} {done.State}" : null, Done: true),
            _ => new("closed", TodayTurn.Nobody, "closed without a merge", Done: true),
        };
    }

    /// <summary>
    /// An agent-deck session, by agent-deck's word, its pull request's review row and the
    /// deployment of its merge: what the agent does, or what it waits for.
    /// </summary>
    public static WorkState OfSession(AgentSessionReport session, PullRequestReviewRow? pull, DeploymentView? deployment, int maxRounds, IssueNotes? notes = null)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (AgentBoard.AnalysisAttempt(session.Title) is not null)
        {
            return session.Status is "error" or "stopped"
                ? new("stopped", TodayTurn.You, session.Note ?? $"the analysis session is {session.Status}")
                : new("analysing", TodayTurn.Claude, "Claude reads the code and writes an analysis with a plan");
        }

        if (Investigations.Jobs.RunnerInvestigations.Attempt(session.Title) is not null)
        {
            return session.Status is "error" or "stopped"
                ? new("stopped", TodayTurn.You, session.Note ?? $"the investigation session is {session.Status}; the Job takes the incident after its deadline")
                : new("investigating", TodayTurn.Claude, "Claude investigates an incident read-only, with Hephaisto's tools, the code and Grafana");
        }

        if (session.Status is "error" or "stopped")
        {
            return new("stopped", TodayTurn.You, session.Note ?? $"agent-deck says the session is {session.Status}");
        }

        if (deployment is { State: "startup check asked" or "settled check asked" } checking)
        {
            // Answered, the check is not the agent's any more (hephaisto#324): done, or the owner's.
            return Deployment(checking, notes) switch
            {
                { Done: true } done => done with { Why = $"{done.Why}; the runner archives the session" },
                { Turn: not TodayTurn.Agent } next => next,
                _ => new("checking a deployment", TodayTurn.Agent,
                    $"the {(checking.State.StartsWith("startup", StringComparison.Ordinal) ? "startup" : "settled")} check of {checking.Short}"),
            };
        }

        var prOpen = session.PullRequest is { State: "open" };

        if (prOpen && pull is { } p)
        {
            switch (p.State)
            {
                case PullRequestReviewState.Ready or PullRequestReviewState.HandedOver:
                    return new("waiting for your review", TodayTurn.You, OfPull(p, null, maxRounds).Why);
                case PullRequestReviewState.Waiting or PullRequestReviewState.Reviewing or PullRequestReviewState.Failed or PullRequestReviewState.WaitingForBase:
                    return new("waiting for Hephaisto's review", TodayTurn.Hephaisto, OfPull(p, null, maxRounds).Why);
                case PullRequestReviewState.Reviewed:
                    return session.Status == "running"
                        ? new("answering review", TodayTurn.Agent, $"round {p.Rounds} of {maxRounds}: the agent works on the remarks")
                        : new("review to answer", TodayTurn.Agent, $"round {p.Rounds} of {maxRounds}: the runner hands the remarks on");
            }
        }

        if (session.PullRequest is { State: "merged" or "closed" } finished)
        {
            if (deployment is { } d && Deployment(d, notes) is { Done: false } on)
            {
                return on with { Why = $"#{finished.Number} merged; {on.Why}" };
            }

            return new("done", TodayTurn.Nobody, $"#{finished.Number} {finished.State}", Done: true);
        }

        return session.Status switch
        {
            "running" => new("running", TodayTurn.Agent, session.Note ?? (prOpen ? $"works on #{session.PullRequest!.Number}" : "implements the issue")),
            "waiting" or "idle" => new("waiting for you", TodayTurn.You, session.Note ?? "its turn ended without a pull request: it may ask something"),
            _ => new(session.Status, TodayTurn.Agent, session.Note),
        };
    }

    /// <summary>
    /// A followed commit: CI's turn until the rollout, then the agent's checks, then done. With
    /// <paramref name="notes"/> - its issue's comments - a check the agent answered is over: the
    /// settled one that says works is done, one that found something the owner's (hephaisto#324:
    /// "settled check, agent" stayed after the answer).
    /// </summary>
    public static WorkState Deployment(DeploymentView d, IssueNotes? notes = null)
    {
        ArgumentNullException.ThrowIfNull(d);

        // The newest answered check decides (hephaisto#353): a startup check that was "too early to
        // tell" is over once the settled check said works.
        foreach (var (check, asked, answer) in new[] { ("settled", d.SettledAskedAt, notes?.Settled), ("startup", d.StartupAskedAt, notes?.Startup) })
        {
            if (asked is { } at && answer is { } said && said.At >= at)
            {
                if (!Works(said.Result))
                {
                    return new("check found something", TodayTurn.You, $"the {check} check of {d.Short}: {said.Result}");
                }

                break;
            }
        }

        if (d.State == "settled check asked" && d.SettledAskedAt is { } settledAt && notes?.Settled is { } settled && settled.At >= settledAt)
        {
            return new("deployed", TodayTurn.Nobody, $"{d.Short} runs; the settled check said works", Done: true);
        }

        if (d.State == "startup check asked" && d.StartupAskedAt is { } startupAt && notes?.Startup is { } startup && startup.At >= startupAt)
        {
            return new("startup check passed", TodayTurn.Hephaisto, $"{d.Short}: the startup check said works; Hephaisto asks the settled check when it is due");
        }

        return d.State switch
        {
            "building" => new("building", TodayTurn.CI, $"CI builds {d.Short}"),
            "failed" => new("CI failed", TodayTurn.You, d.Problem ?? $"the CI run of {d.Short} failed"),
            "promoted" => new("promoted", TodayTurn.CI, $"{d.Short} waits for the rollout"),
            "rolling out" => new("rolling out", TodayTurn.CI, $"{d.Short}: {d.Pods ?? "pods"} on it"),
            "rolled out" => new("rolled out", TodayTurn.Hephaisto, $"{d.Short} runs; Hephaisto asks the startup check when it is due"),
            "startup check asked" => new("startup check", TodayTurn.Agent, $"the agent checks {d.Short} after its start"),
            "settled check asked" => new("settled check", TodayTurn.Agent, $"the agent checks {d.Short} settled"),
            "given up" => new("not followed", TodayTurn.You, d.Problem ?? $"{d.Short} was not seen in production"),
            "done" => new("deployed", TodayTurn.Nobody, $"{d.Short} runs everywhere", Done: true),
            _ => new(d.State, TodayTurn.CI, d.Short),
        };
    }

    private static bool Works(string result) => result.StartsWith("works", StringComparison.OrdinalIgnoreCase);

    /// <summary>The notes of a commit's issue, when it is for one: the answers to its checks are there.</summary>
    public static IssueNotes? NotesOf(DeploymentView d, Func<string, IssueNotes?>? notes) =>
        notes is not null && d.Issues.Count == 1 ? notes(d.Issues[0]) : null;

    /// <summary>The word for who acts next, as the pages show it.</summary>
    public static string Word(TodayTurn turn) => turn switch
    {
        TodayTurn.You => "you",
        TodayTurn.Agent => "agent",
        TodayTurn.Claude => "Claude",
        TodayTurn.Hephaisto => "Hephaisto",
        TodayTurn.CI => "CI",
        TodayTurn.Author => "author",
        _ => "nobody",
    };

    /// <summary>The glyph beside the word: never colour alone.</summary>
    public static string Glyph(TodayTurn turn) => turn switch
    {
        TodayTurn.You => "!",
        TodayTurn.Agent => ">",
        TodayTurn.Claude => "?",
        TodayTurn.Hephaisto => "~",
        TodayTurn.CI => "=",
        TodayTurn.Author => "<",
        _ => "-",
    };

    /// <summary>The CSS class of a turn: <c>turn-you</c>, ...</summary>
    public static string Css(TodayTurn turn) => "turn-" + turn.ToString().ToLowerInvariant();
}
