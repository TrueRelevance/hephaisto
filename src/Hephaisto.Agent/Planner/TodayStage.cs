using Hephaisto.Agent.Agents;
using Hephaisto.Agent.Deployments;
using Hephaisto.Agent.Reviews;
using Hephaisto.Core.Planning;

namespace Hephaisto.Agent.Planner;

/// <summary>
/// The one stage an issue of the day is at, for the person who reads the today view (v0.16.0-rc8).
/// The order is the view's: what needs the person first, then what agents do, then what nobody
/// does yet.
/// </summary>
public enum TodayStage
{
    /// <summary>A pull request is the person's to review, or the agent's session waits for them.</summary>
    NeedsReview = 0,

    /// <summary>A check after the rollout found something, or the CI failed: the finding is the person's.</summary>
    CheckFailed = 1,

    /// <summary>Claude's implementation plan is posted and nothing was done since.</summary>
    PlanToReview = 2,

    /// <summary>Merged and verified (or nothing to follow): the person closes it.</summary>
    CanBeDone = 3,

    /// <summary>Claude analyses it now, on the developer machine or in a Job.</summary>
    Analysing = 4,

    /// <summary>With an agent: its session works, or waits in the queue, or answers review remarks.</summary>
    AgentImplementing = 5,

    /// <summary>A pull request is with Hephaisto's reviewer.</summary>
    InHephaistoReview = 6,

    /// <summary>Merged: CI, rollout, and the agent's checks after it.</summary>
    Deploying = 7,

    /// <summary>Nobody works on it.</summary>
    Open = 8,
}

/// <summary>What the comments of an issue say that the board does not (rc8): read once per change of the issue.</summary>
/// <param name="AnalysisAt">When the newest analysis of Claude's was posted by the agent's account.</param>
/// <param name="AnalysisHasPlan">That analysis carries an implementation plan (not a limited one's "None").</param>
/// <param name="Check">The newest check after a rollout, its first line: <c>Settled check: looks wrong</c>.</param>
/// <param name="Startup">The newest startup check's answer (rc9).</param>
/// <param name="Settled">The newest settled check's answer (rc9).</param>
public sealed record IssueNotes(DateTimeOffset? AnalysisAt, bool AnalysisHasPlan, string? Check, DateTimeOffset? CheckAt, string? CheckUrl,
    CheckNote? Startup = null, CheckNote? Settled = null)
{
    public static readonly IssueNotes None = new(null, false, null, null, null);
}

/// <summary>One check's answer on the issue (rc9): <c>works</c>, <c>looks wrong</c>, <c>too early</c>, ... and when.</summary>
/// <param name="Result">The first line after <c>Startup check:</c> or <c>Settled check:</c>, at most 80 characters.</param>
public sealed record CheckNote(string Result, DateTimeOffset At, string? Url);

/// <summary>Everything Hephaisto knows about one issue of the day, gathered for <see cref="TodayStages.Of"/>.</summary>
/// <param name="Agent">The runner's word on its agent; null when it is not with one.</param>
/// <param name="Triage">Claude's analysis of it in this process, the newest.</param>
/// <param name="Notes">What its comments say; null while they were not read yet.</param>
/// <param name="Pulls">Hephaisto's reviewer's rows of the pull requests the board links to it.</param>
/// <param name="Deployment">The newest commit of its merged pull request that is followed.</param>
/// <param name="DeploymentsOn">Merges of its repository are followed into production: the install follows merges, and followed one of this repository lately.</param>
/// <param name="VerifyLabel">The label an issue carries until its settled check found that it works.</param>
public sealed record TodayFacts(
    BoardItem Item,
    AgentIssueState? Agent,
    TriageRun? Triage,
    IssueNotes? Notes,
    IReadOnlyList<PullRequestReviewRow> Pulls,
    DeploymentView? Deployment,
    bool DeploymentsOn,
    string? VerifyLabel,
    DateTimeOffset Now);

/// <summary>What the card shows: the stage, its words, one link, and since when.</summary>
/// <param name="Words">The stage in a few words, for the person.</param>
/// <param name="Detail">What it waits for or what was found, one line.</param>
/// <param name="Turn">Who acts next (v0.17.0); the stage's own when null.</param>
/// <param name="State">The state in one word or two (v0.17.0): <c>ready for review</c>, <c>rolling out</c>; the stage's own when null.</param>
public sealed record TodayCard(TodayStage Stage, string Words, string? Detail, string? Link, string? LinkText, DateTimeOffset? Since,
    TodayTurn? Turn = null, string? State = null)
{
    /// <summary>Who acts next: the owner, an agent, Claude, Hephaisto's reviewer, CI, the author, or nobody yet.</summary>
    public TodayTurn Up => Turn ?? Stage switch
    {
        <= TodayStage.CanBeDone => TodayTurn.You,
        TodayStage.Analysing => TodayTurn.Claude,
        TodayStage.AgentImplementing => TodayTurn.Agent,
        TodayStage.InHephaistoReview => TodayTurn.Hephaisto,
        TodayStage.Deploying => TodayTurn.CI,
        _ => TodayTurn.Nobody,
    };

    /// <summary>The one word the today view shows for the row (v0.17.0).</summary>
    public string Word => State ?? Stage switch
    {
        TodayStage.NeedsReview => "ready for review",
        TodayStage.CheckFailed => "check failed",
        TodayStage.PlanToReview => "plan ready",
        TodayStage.CanBeDone => "ready to close",
        TodayStage.Analysing => "analysing",
        TodayStage.AgentImplementing => "implementing",
        TodayStage.InHephaistoReview => "in review",
        TodayStage.Deploying => "deploying",
        _ => "not started",
    };

    /// <summary>Which part of the view: <c>you</c>, <c>agents</c> or <c>open</c>.</summary>
    public string Group => Stage switch
    {
        <= TodayStage.CanBeDone => "you",
        <= TodayStage.Deploying => "agents",
        _ => "open",
    };
}

/// <summary>The one function that says where an issue of the day stands (rc8). Pure: tests hold each stage.</summary>
public static class TodayStages
{
    /// <summary>A merge with no deployment event for this long is not followed: nothing comes.</summary>
    public static readonly TimeSpan MergedUnfollowedAfter = TimeSpan.FromHours(1);

    /// <summary>The stage's name on the page and in tests: <c>needs-review</c>, <c>plan-to-review</c>, ...</summary>
    public static string Slug(TodayStage stage) => stage switch
    {
        TodayStage.NeedsReview => "needs-review",
        TodayStage.CheckFailed => "check-failed",
        TodayStage.PlanToReview => "plan-to-review",
        TodayStage.CanBeDone => "can-be-done",
        TodayStage.Analysing => "analysing",
        TodayStage.AgentImplementing => "agent-implementing",
        TodayStage.InHephaistoReview => "in-hephaisto-review",
        TodayStage.Deploying => "deploying",
        _ => "open",
    };

    public static TodayCard Of(TodayFacts f)
    {
        ArgumentNullException.ThrowIfNull(f);

        var item = f.Item;
        var open = item.PullRequests.Where(p => p.State == BoardPullState.Open).ToList();
        var merged = item.PullRequests.Where(p => p.State == BoardPullState.Merged).OrderByDescending(p => p.At).FirstOrDefault();
        var unverified = !string.IsNullOrWhiteSpace(f.VerifyLabel)
            && item.Labels.Any(l => string.Equals(l.Name, f.VerifyLabel.Trim(), StringComparison.OrdinalIgnoreCase));

        // 1. After a merge: the deployment, and the checks of it.
        if (f.Deployment is { } d && open.Count == 0)
        {
            var asked = d.SettledAskedAt ?? d.StartupAskedAt;

            if (d.State is "failed" or "given up")
            {
                return new(TodayStage.CheckFailed, d.State == "failed" ? "CI failed" : "deployment not followed to the end",
                    d.Problem ?? (d.Steps.LastOrDefault()?.Detail is { } step ? Deployments.DeploymentTimeline.Explain(step) ?? step : null), d.Steps.LastOrDefault()?.Url, $"commit {d.Short}", d.Steps.LastOrDefault()?.At,
                    State: d.State == "failed" ? "CI failed" : "not followed");
            }

            if (f.Notes is { Check: { } check, CheckAt: { } checkAt } && asked is { } at && checkAt >= at && !check.Contains(": works", StringComparison.OrdinalIgnoreCase)
                && !check.Contains("too early", StringComparison.OrdinalIgnoreCase))
            {
                return new(TodayStage.CheckFailed, "a check found something", check, f.Notes.CheckUrl, "the check", checkAt, State: "check failed");
            }

            var settledWorks = f.Notes is { Check: { } said, CheckAt: { } saidAt } && d.SettledAskedAt is { } settledAt && saidAt >= settledAt
                && said.StartsWith("Settled check: works", StringComparison.OrdinalIgnoreCase);

            if (d.SettledAskedAt is { } settled && (settledWorks || (!string.IsNullOrWhiteSpace(f.VerifyLabel) && !unverified)))
            {
                return new(TodayStage.CanBeDone, "verified in production", $"the settled check of {d.Short} passed", f.Notes?.CheckUrl, f.Notes?.CheckUrl is null ? null : "the check", f.Notes?.CheckAt ?? settled, State: "verified");
            }

            if (d.State == "done")
            {
                return new(TodayStage.CanBeDone, "rolled out", $"{d.Short} runs everywhere; no check was asked", null, null, d.RolledOutAt, State: "deployed");
            }

            var startupWorks = f.Notes is { Check: { } first, CheckAt: { } firstAt } && d.StartupAskedAt is { } startupAt && firstAt >= startupAt
                && first.StartsWith("Startup check: works", StringComparison.OrdinalIgnoreCase);

            var (words, since) = d.State switch
            {
                "building" => ("CI builds it", d.Steps.FirstOrDefault()?.At),
                "promoted" => ("promoted, waiting for the rollout", d.Steps.LastOrDefault()?.At),
                "rolling out" => ($"rolling out ({d.Pods})", d.Steps.LastOrDefault()?.At),
                "rolled out" => ("rolled out; the startup check comes", d.RolledOutAt),
                "startup check asked" when startupWorks => ("startup check passed; the settled check comes", f.Notes!.CheckAt),
                "startup check asked" => ("the agent checks the startup", d.StartupAskedAt),
                "settled check asked" => ("the agent checks it settled", d.SettledAskedAt),
                _ => (d.State, d.Steps.LastOrDefault()?.At),
            };

            var (state, turn) = d.State switch
            {
                "building" => ("building", TodayTurn.CI),
                "promoted" => ("promoted", TodayTurn.CI),
                "rolling out" => ("rolling out", TodayTurn.CI),
                "rolled out" => ("rolled out", TodayTurn.Hephaisto),
                "startup check asked" when startupWorks => ("settling", TodayTurn.Hephaisto),
                "startup check asked" => ("startup check", TodayTurn.Agent),
                "settled check asked" => ("settled check", TodayTurn.Agent),
                _ => ("deploying", TodayTurn.CI),
            };

            return new(TodayStage.Deploying, words, $"commit {d.Short}", d.Steps.LastOrDefault()?.Url, "CI", since, turn, state);
        }

        // 2. Open pull requests: the reviewer's, the author's turn, or the person's to review. An
        //    issue with several pull requests is the person's only once every one of them is
        //    ready (planning#235: four approved and six still in review rounds showed it under
        //    "needs you" while the agent was still answering remarks).
        if (open.Count > 0)
        {
            var rows = open.Select(p => f.Pulls.FirstOrDefault(r => string.Equals(r.Reference, p.Reference, StringComparison.OrdinalIgnoreCase))).ToList();
            var readyCount = rows.Count(r => r?.Group == PullRequestReviewGroup.ReadyForYou);
            var ofAll = open.Count > 1 ? $"; {readyCount} of {open.Count} pull requests ready" : string.Empty;

            if (rows.FirstOrDefault(r => r?.Group == PullRequestReviewGroup.InReview) is { } reviewing)
            {
                return new(TodayStage.InHephaistoReview, reviewing.State switch
                {
                    PullRequestReviewState.Reviewing => "Hephaisto reviews it",
                    PullRequestReviewState.Failed => "Hephaisto's review failed; it tries again",
                    PullRequestReviewState.WaitingForBase => "waits for the pull request it is stacked on",
                    _ => "waiting for Hephaisto's review",
                }, $"round {reviewing.Rounds + 1}{ofAll}", reviewing.Url, $"#{reviewing.Number}", reviewing.UpdatedAt);
            }

            // Findings wait for the author: the agent's when it has the issue, else the author's.
            // Neither is the person's review yet, so neither is under "needs you".
            if (rows.FirstOrDefault(r => r?.Group == PullRequestReviewGroup.AuthorsTurn) is { } remarks)
            {
                return f.Agent is not null
                    ? new(TodayStage.AgentImplementing, "the agent fixes review findings", $"round {remarks.Rounds} of #{remarks.Number}{ofAll}", remarks.Url, $"#{remarks.Number}", remarks.Last?.At, State: "answering review")
                    : new(TodayStage.AgentImplementing, "review findings wait for the author", $"round {remarks.Rounds} of #{remarks.Number}{ofAll}", remarks.Url, $"#{remarks.Number}", remarks.Last?.At, TodayTurn.Author, "author's turn");
            }

            if (rows.FirstOrDefault(r => r?.Group == PullRequestReviewGroup.ReadyForYou) is { } ready)
            {
                return new(TodayStage.NeedsReview, "needs your review",
                    open.Count > 1 ? $"all {open.Count} pull requests passed Hephaisto's review"
                        : ready.State == PullRequestReviewState.HandedOver ? $"Hephaisto's {ready.Rounds} review rounds are used up" : "Hephaisto's review found nothing blocking",
                    ready.Url, $"#{ready.Number}", ready.Last?.At ?? ready.UpdatedAt, State: "ready for review");
            }

            // Not followed by the reviewer (a draft, a skipped author, an unlisted repository): the person's.
            var first = open[0];
            return new(TodayStage.NeedsReview, "a pull request is open", rows[0]?.Note ?? "Hephaisto does not review it", first.Url, $"#{first.Number}", first.At, State: "pull request open");
        }

        // 3. Merged, and nothing follows it: done as far as anybody can tell.
        if (merged is not null && (!f.DeploymentsOn || f.Now - merged.At > MergedUnfollowedAfter))
        {
            return new(TodayStage.CanBeDone, "merged", f.DeploymentsOn ? "no deployment of it was followed" : null, merged.Url, $"#{merged.Number}", merged.At, State: "merged");
        }

        if (merged is not null)
        {
            return new(TodayStage.Deploying, "merged; waiting for CI", null, merged.Url, $"#{merged.Number}", merged.At, State: "merged");
        }

        // 4. With an agent: its session, or why it has none.
        if (f.Agent is { } agent)
        {
            return agent switch
            {
                { Session: "waiting" or "idle" } => new(TodayStage.NeedsReview, "the agent waits for you",
                    "its turn ended without a pull request: it may ask something", null, null, agent.SeenAt, State: "waiting for you"),
                { Session: "error" or "stopped" } => new(TodayStage.NeedsReview, $"the agent's session {agent.Session}",
                    agent.Note ?? "it stopped without a pull request", null, null, agent.SeenAt, State: "agent stopped"),
                { Session: { } session } => new(TodayStage.AgentImplementing, $"the agent implements it ({session})", agent.Note, null, null, agent.SeenAt),
                { Queued: { } reason } => new(TodayStage.AgentImplementing, "queued for an agent", reason, null, null, agent.SeenAt, State: "queued"),
                { Runner: { } runner } => new(TodayStage.AgentImplementing, "handed to an agent", $"the runner on {runner} starts it on its next pass", null, null, agent.SeenAt, State: "handed over"),
                _ => new(TodayStage.AgentImplementing, "handed to an agent", "no runner reported lately, so nothing starts it", null, null, null, TodayTurn.You, "no runner"),
            };
        }

        // 5. Claude at it.
        if (f.Triage is { State: TriageState.Running } run)
        {
            return new(TodayStage.Analysing, "Claude analyses it",
                run.Runner is { } on ? $"in a session on {on}" : "waiting for the developer machine",
                null, null, run.StartedAt);
        }

        // 6. A plan is posted, and nothing happened since.
        if (f.Notes is { AnalysisHasPlan: true, AnalysisAt: { } planned } && item.PullRequests.Count == 0
            && (item.FieldChangedAt(PlannerQueue.StatusField) is not { } moved || moved <= planned))
        {
            return new(TodayStage.PlanToReview, "Claude's plan to review", "hand it to an agent, with what to change, or ask again", null, null, planned);
        }

        return new(TodayStage.Open, "open", "nobody works on it", null, null, null);
    }

    /// <summary>The notes in an issue's comments: Claude's newest analysis (agent's account and marker only), and the newest check after a rollout.</summary>
    public static IssueNotes Read(IReadOnlyList<GitHub.GitHubComment> comments, string? bot)
    {
        ArgumentNullException.ThrowIfNull(comments);

        var analysis = bot is null
            ? null
            : comments
                .Where(c => c.Body.StartsWith(PlannerService.AnalysisMarker, StringComparison.Ordinal) && string.Equals(c.Author.Login, bot, StringComparison.OrdinalIgnoreCase))
                .MaxBy(c => c.CreatedAt);

        var check = comments
            .Where(c => IsCheck(FirstLine(c.Body)))
            .MaxBy(c => c.CreatedAt);

        var hasPlan = analysis is not null
            && analysis.Body.Contains("#### Implementation plan", StringComparison.Ordinal)
            && !analysis.Body.Contains("*None: a limited analysis", StringComparison.Ordinal);

        var first = check is null ? null : FirstLine(check.Body);

        return new IssueNotes(analysis?.CreatedAt, hasPlan, first?[..Math.Min(first.Length, 200)], check?.CreatedAt, check?.Url,
            Answer(comments, "Startup check:"), Answer(comments, "Settled check:"));
    }

    /// <summary>The newest answer of one check, its result after the prefix.</summary>
    private static CheckNote? Answer(IReadOnlyList<GitHub.GitHubComment> comments, string prefix)
    {
        var newest = comments
            .Where(c => FirstLine(c.Body).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .MaxBy(c => c.CreatedAt);

        if (newest is null)
        {
            return null;
        }

        var result = FirstLine(newest.Body)[prefix.Length..].Trim().Trim('*', '`', ' ');
        return new CheckNote(result.Length > 80 ? result[..80] : result, newest.CreatedAt, newest.Url);
    }

    /// <summary>
    /// A comment's first line, without the bold or code marks a check may put around it, and after
    /// the planner's marker line (hephaisto#334): an answer written with the console's button is a
    /// person's comment, posted with the marker first. Hephaisto's own asks start "Startup check of"
    /// after theirs, without the colon, so they are never taken for an answer.
    /// </summary>
    private static string FirstLine(string body)
    {
        var rest = body.TrimStart();

        while (rest.StartsWith("<!--", StringComparison.Ordinal) && rest.IndexOf("-->", StringComparison.Ordinal) is var end and >= 0)
        {
            rest = rest[(end + 3)..].TrimStart();
        }

        return rest.Split('\n', 2)[0].Trim().Trim('*', '`', ' ');
    }

    private static bool IsCheck(string line) =>
        line.StartsWith("Startup check:", StringComparison.OrdinalIgnoreCase) || line.StartsWith("Settled check:", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The check of <paramref name="d"/> a person can accept (hephaisto#334): the newest one asked
    /// whose answer came after the ask and was not "works" - "too early to tell" or "looks wrong".
    /// Null when there is none, or when the commit is for more or fewer than one issue.
    /// </summary>
    public static string? CheckToAccept(Deployments.DeploymentView? d, IssueNotes? notes)
    {
        if (d is null || d.Issues.Count != 1 || notes is null)
        {
            return null;
        }

        foreach (var (check, asked, answer) in new[] { ("settled", d.SettledAskedAt, notes.Settled), ("startup", d.StartupAskedAt, notes.Startup) })
        {
            if (asked is { } at && answer is { } said && said.At >= at)
            {
                return said.Result.StartsWith("works", StringComparison.OrdinalIgnoreCase) ? null : check;
            }

            if (asked is not null)
            {
                return null; // asked and not answered yet: the agent's turn, not the owner's
            }
        }

        return null;
    }

    /// <summary>The comment the accept button writes: the answer's first line, then whose word it is.</summary>
    public static string AcceptedCheck(string check, Deployments.DeploymentView d, string? said) =>
        $"{(check == "startup" ? "Startup" : "Settled")} check: works\n\n"
        + $"Accepted in Hephaisto's planner for {d.Repository}@{d.Short}"
        + (d.PullRequests.Count > 0 ? $" ({string.Join(", ", d.PullRequests.Select(p => p.Reference))})" : string.Empty)
        + (string.IsNullOrWhiteSpace(said) ? "." : $", after the check said \"{said.Trim()}\".")
        + " A person decided this, not a check: the change is taken as working.";
}
