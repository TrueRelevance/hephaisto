using Hephaisto.Agent.Planner;

namespace Hephaisto.Agent.Deployments;

/// <summary>How far a step of <see cref="DeploymentTimeline"/> is.</summary>
public enum TimelineStepKind
{
    /// <summary>It happened, at <see cref="TimelineStep.At"/>.</summary>
    Done,

    /// <summary>The next check, at its due time.</summary>
    Due,

    /// <summary>The next check, past its due time and not asked.</summary>
    Overdue,

    /// <summary>Comes after something that has not happened yet: no time.</summary>
    Waiting,

    /// <summary>It went wrong: CI failed, the rollout was given up.</summary>
    Failed,
}

/// <summary>One step of a deployment's timeline: <c>CI 13:43</c>, <c>startup check answered 14:04 "works"</c>, <c>settled check due 14:35</c>.</summary>
/// <param name="Words">The step: <c>CI</c>, <c>promoted</c>, <c>rolled out</c>, <c>startup check asked</c>, ...</param>
/// <param name="At">When it happened, or when it is due; null for a step that waits for another.</param>
/// <param name="Result">A check's answer (<c>works</c>), or what waits for what.</param>
public sealed record TimelineStep(string Words, DateTimeOffset? At, TimelineStepKind Kind, string? Result = null, string? Url = null);

/// <summary>The check that comes next (rc9).</summary>
/// <param name="Check"><c>startup</c> or <c>settled</c>.</param>
/// <param name="DueAt">The rollout plus the check's wait.</param>
/// <param name="Overdue">Past due by more than the grace and not asked.</param>
public sealed record NextCheck(string Check, DateTimeOffset DueAt, bool Overdue)
{
    /// <summary>Whole minutes until it is due, rounded up; 0 when it is due now or past.</summary>
    public int MinutesLeft(DateTimeOffset now) => DueAt <= now ? 0 : (int)Math.Ceiling((DueAt - now).TotalMinutes);

    /// <summary><c>in 11 min</c>, <c>now</c>, or <c>overdue 7 min</c>.</summary>
    public string In(DateTimeOffset now) =>
        Overdue ? $"overdue {(int)Math.Floor((now - DueAt).TotalMinutes)} min"
        : MinutesLeft(now) is var left and > 0 ? $"in {left} min"
        : "now";
}

/// <summary>
/// A followed commit from CI to its settled check (v0.16.0-rc9): what happened when, and when
/// the next check comes. Pure: the planner's card, the issue's detail, the pull-requests page
/// and get_planner_issue all show this one.
/// </summary>
public sealed partial record DeploymentTimeline(IReadOnlyList<TimelineStep> Steps, NextCheck? Next)
{
    public static DeploymentTimeline Of(DeploymentView d, IssueNotes? notes, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(d);

        List<TimelineStep> steps = [];

        if (d.Steps.FirstOrDefault(s => s.Stage == "build") is { } build)
        {
            steps.Add(new("CI", build.At, TimelineStepKind.Done, null, build.Url));
        }

        if (d.Steps.LastOrDefault(s => s.Stage == "failed") is { } failed && d.State == "failed")
        {
            steps.Add(new("CI failed", failed.At, TimelineStepKind.Failed, Explain(failed.Detail) ?? failed.Detail, failed.Url));
            return new(steps, null);
        }

        if (d.Steps.FirstOrDefault(s => s.Stage == "promoted") is { } promoted)
        {
            steps.Add(new("promoted", promoted.At, TimelineStepKind.Done, null, promoted.Url));
        }

        if (d.RolledOutAt is { } rolledOut)
        {
            steps.Add(new("rolled out", rolledOut, TimelineStepKind.Done, d.Pods));
        }
        else if (d.State == "given up")
        {
            steps.Add(new("given up", d.Steps.LastOrDefault()?.At, TimelineStepKind.Failed, d.Problem));
            return new(steps, null);
        }
        else
        {
            steps.Add(new(d.Pods is null ? "rollout" : "rolling out", null, TimelineStepKind.Waiting, d.Pods));
        }

        if (d.Checks is not { } checks)
        {
            return new(steps, null);
        }

        NextCheck? next = null;

        foreach (var (check, after, asked, answer) in new[]
        {
            ("startup", checks.StartupAfter, d.StartupAskedAt, notes?.Startup),
            ("settled", checks.SettleFor, d.SettledAskedAt, notes?.Settled),
        })
        {
            if (asked is { } askedAt)
            {
                steps.Add(new($"{check} check asked", askedAt, TimelineStepKind.Done));

                if (answer is { } said && said.At >= askedAt)
                {
                    steps.Add(new($"{check} check answered", said.At, TimelineStepKind.Done, said.Result, said.Url));
                }

                continue;
            }

            if (d.RolledOutAt is not { } rolled)
            {
                steps.Add(new($"{check} check", null, TimelineStepKind.Waiting, $"{Minutes(after)} after the rollout"));
                continue;
            }

            var due = rolled + after;

            // The settled check is asked only after the startup one: both may be due at once.
            if (next is null)
            {
                next = new NextCheck(check, due, now - due > checks.Grace);
                steps.Add(new($"{check} check due", due, next.Overdue ? TimelineStepKind.Overdue : TimelineStepKind.Due));
            }
            else
            {
                steps.Add(new($"{check} check due", due, now - due > checks.Grace ? TimelineStepKind.Overdue : TimelineStepKind.Waiting));
            }
        }

        return new(steps, d.State is "done" or "given up" or "failed" ? null : next);
    }

    /// <summary>
    /// A failed CI step in the owner's words, when its text shows why: a restore that found no
    /// Cait of the version the service asks for says <c>Cait 53.14.0 not published at build time</c>
    /// - the service's pull request was merged before Cait's release finished. Null otherwise.
    /// </summary>
    public static string? Explain(string? step)
    {
        if (string.IsNullOrWhiteSpace(step))
        {
            return null;
        }

        var missing = step.Contains("NU1101", StringComparison.OrdinalIgnoreCase) || step.Contains("NU1102", StringComparison.OrdinalIgnoreCase)
            || step.Contains("unable to find package", StringComparison.OrdinalIgnoreCase) || step.Contains("not found", StringComparison.OrdinalIgnoreCase);

        return missing && CaitVersion().Match(step) is { Success: true } m
            ? $"Cait {m.Groups[1].Value} not published at build time"
            : null;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\bCait\b\D{0,40}?(\d+\.\d+\.\d+(?:-[0-9A-Za-z.]+)?)")]
    private static partial System.Text.RegularExpressions.Regex CaitVersion();

    /// <summary><c>5 min</c>, <c>45 min</c>, <c>2 h</c>.</summary>
    public static string Minutes(TimeSpan span) =>
        span.TotalMinutes >= 120 && span.TotalMinutes % 60 == 0 ? $"{(int)span.TotalHours} h" : $"{(int)Math.Round(span.TotalMinutes)} min";
}
