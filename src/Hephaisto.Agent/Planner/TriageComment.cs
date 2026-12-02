using System.Globalization;
using System.Text;
using Hephaisto.Agent.CodeFix.Contract;
using Hephaisto.Agent.WorkItems;

namespace Hephaisto.Agent.Planner;

/// <summary>
/// How an analysis came about, beyond the model's answer (v0.16.0-rc5): what the person asked, the
/// developer machine whose session answered, or that only the limited coder Job could.
/// </summary>
/// <param name="Request">What the person asked Claude to look at, from the box beside the button.</param>
/// <param name="Runner">The runner whose session answered; null when the coder Job did.</param>
/// <param name="Limited">The coder Job answered although a runner could have: no code, no production.</param>
/// <param name="Plan">The implementation plan a runner's session wrote (rc6), markdown; a Job writes none.</param>
public sealed record TriageNote(string? Request, string? Runner, bool Limited, string? Plan = null)
{
    public static readonly TriageNote None = new(null, null, false);
}

/// <summary>
/// The comment that carries Claude's analysis of an issue (v0.15.0). Everything the model wrote
/// goes through <see cref="IssueComments"/>' neutralisers, as a plan's text does: a model wrote it
/// about text a stranger wrote, and it must not mention anybody, link anything or reference
/// another issue on the agent's account.
/// </summary>
public static class TriageComment
{
    /// <summary>The longest implementation plan the comment carries.</summary>
    public const int MaxPlan = 16_000;

    public static string Marker(Guid attemptId) => $"{PlannerService.AnalysisMarker}:{attemptId:N} -->";

    public static string Render(TriageIssue issue, TriageResult result, IReadOnlyList<string> labels, string requestedBy, TriageNote? note = null)
    {
        ArgumentNullException.ThrowIfNull(issue);
        ArgumentNullException.ThrowIfNull(result);
        note ??= TriageNote.None;

        var text = new StringBuilder();

        text.Append(Marker(result.AttemptId)).Append('\n');
        text.Append("### Claude's analysis\n\n");
        text.Append("Asked for by ").Append(IssueComments.Neutralise(requestedBy, 100).TrimEnd('.')).Append(" on Hephaisto's planner. ");
        text.Append(labels.Count > 0
            ? $"Labels put on: {string.Join(", ", labels.Select(IssueComments.Code))}."
            : "No label of the repository fitted.");
        text.Append("\n\n");

        if (!string.IsNullOrWhiteSpace(note.Request))
        {
            text.Append("**Asked.** ").Append(IssueComments.Neutralise(note.Request, 1000)).Append("\n\n");
        }

        if (note.Limited)
        {
            text.Append("*Limited analysis: no code or production access. No developer machine took the ask in time, so a Job with the shared notes only answered it.*\n\n");
        }

        text.Append("**Summary.** ").Append(IssueComments.NeutraliseBlock(result.Summary, 500)).Append("\n\n");

        if (!string.IsNullOrWhiteSpace(result.Analysis))
        {
            text.Append(IssueComments.NeutraliseBlock(result.Analysis, 8000)).Append("\n\n");
        }

        // The implementation plan (rc6): what a coding agent starts from when the issue is handed over.
        if (!string.IsNullOrWhiteSpace(note.Plan))
        {
            text.Append("#### Implementation plan\n\n").Append(IssueComments.NeutraliseBlock(note.Plan, MaxPlan)).Append("\n\n");
        }
        else if (note.Limited)
        {
            text.Append("#### Implementation plan\n\n*None: a limited analysis cannot see the code. Ask again when the developer machine is up.*\n\n");
        }

        if (result.Steps.Count > 0)
        {
            text.Append("**Next steps**\n\n");

            for (var i = 0; i < Math.Min(result.Steps.Count, 15); i++)
            {
                var number = $"{i + 1}. ";
                text.Append(number).Append(IssueComments.ItemBlock(result.Steps[i], 1000, number.Length)).Append('\n');
            }

            text.Append('\n');
        }

        if (result.Questions.Count > 0)
        {
            text.Append("**Open questions**\n\n");

            for (var i = 0; i < Math.Min(result.Questions.Count, 5); i++)
            {
                text.Append(i + 1).Append(". ").Append(IssueComments.Neutralise(result.Questions[i], 500)).Append('\n');
            }

            text.Append('\n');
        }

        text.Append("To work on it with Claude Code: `Execute github issue ")
            .Append(issue.Repository).Append('#').Append(issue.Number.ToString(CultureInfo.InvariantCulture)).Append("`\n\n");

        text.Append("<sub>");

        if (note.Runner is { } runner)
        {
            // A session on the developer machine: its cost is the subscription's, and not known here.
            text.Append("answered by a session on ").Append(IssueComments.Code(IssueComments.Neutralise(runner, 64)));
        }
        else
        {
            text.Append('$')
                .Append(result.CostUsd.ToString("0.00", CultureInfo.InvariantCulture))
                .Append(result.Billing == "subscription" ? " (notional: a subscription paid)" : result.Billing == "fake" ? " (scripted: no model ran)" : string.Empty);
        }

        text.Append(" · attempt ").Append(result.AttemptId.ToString("N")[^12..])
            .Append("</sub>\n");

        return text.ToString();
    }

    /// <summary>The comment as a person reads it: without the marker line.</summary>
    public static string WithoutMarker(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        if (!body.StartsWith(PlannerService.AnalysisMarker, StringComparison.Ordinal))
        {
            return body;
        }

        var end = body.IndexOf('\n', StringComparison.Ordinal);

        return end < 0 ? string.Empty : body[(end + 1)..].TrimStart('\n');
    }
}
