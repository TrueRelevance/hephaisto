using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Hephaisto.Agent.Planner;

namespace Hephaisto.Agent.Agents;

/// <summary>
/// How an agent-deck session is titled and found (v0.17.0-rc3). A title is an IDENTIFIER - what
/// Hephaisto and the runner find a session by - then a space and a few words of the issue's or the
/// incident's title, for the person reading agent-deck's list:
/// <c>TrueRelevance/CaitCsvExporter#58 OOM in scratch rebuild</c>. A session is matched by its
/// identifier followed by the end or a space, never by its whole title: a session titled before
/// rc3 (the identifier alone) is still found, and an issue renamed since keeps its session.
/// The runner's <c>shortTitle</c> and <c>sessionKey</c> (runner/hephaisto-runner.ts) are the same
/// rules; <c>SessionTitlesTests</c> and the runner's test hold the same table.
/// </summary>
public static partial class SessionTitles
{
    /// <summary>At most this many characters of the human title.</summary>
    public const int MaxShort = 40;

    /// <summary>At most this many words of the human title.</summary>
    public const int MaxWords = 6;

    /// <summary>The first words of a title that fit: letters, digits and a little punctuation, nothing that needs quoting but an apostrophe.</summary>
    public static string Short(string? title)
    {
        var cleaned = Spaces().Replace(NotKept().Replace((title ?? string.Empty).Normalize(NormalizationForm.FormC), " "), " ").Trim();
        var output = string.Empty;

        foreach (var word in cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(MaxWords))
        {
            var next = output.Length == 0 ? word : $"{output} {word}";

            if (next.Length > MaxShort)
            {
                if (output.Length == 0)
                {
                    output = word[..MaxShort];
                }

                break;
            }

            output = next;
        }

        return Trailing().Replace(Leading().Replace(output, string.Empty), string.Empty);
    }

    /// <summary>The identifier, a space and the short title - or the identifier alone when nothing of the title is readable.</summary>
    public static string With(string identifier, string? title) =>
        Short(title) is { Length: > 0 } words ? $"{identifier} {words}" : identifier;

    /// <summary>An issue's identifier: <c>owner/repo#n</c>.</summary>
    public static string IssueIdentifier(string repository, int number) => $"{repository}#{number.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The title of an issue's session: the agent's, or the owner's own.</summary>
    public static string Issue(string repository, int number, string? title) => With(IssueIdentifier(repository, number), title);

    /// <summary>The title of an analysis session: <c>owner/repo#n analysis &lt;attempt&gt;</c> and the issue's title.</summary>
    public static string Analysis(string repository, int number, Guid attemptId, string? title) =>
        With(TriageRun.AnalysisTitle(repository, number, attemptId), title);

    /// <summary>An incident's identifier: <c>incident</c> and the first eight hex digits of its id.</summary>
    public static string IncidentIdentifier(Guid incidentId) => $"incident {incidentId.ToString("N", CultureInfo.InvariantCulture)[..8]}";

    /// <summary>The title of the owner's session for an incident: <c>incident &lt;id8&gt;</c> and its alert or title.</summary>
    public static string Incident(Guid incidentId, string? title) => With(IncidentIdentifier(incidentId), title);

    /// <summary>
    /// What the owner's new session for an issue has typed in its prompt, not sent (rc8): the issue
    /// and its link, so the person only writes what they want.
    /// </summary>
    public static string IssueDraft(string repository, int number) =>
        $"{IssueIdentifier(repository, number)} (https://github.com/{repository}/issues/{number.ToString(CultureInfo.InvariantCulture)}): ";

    /// <summary>What the owner's new session for an incident has typed in its prompt, not sent (rc8): the incident's whole id.</summary>
    public static string IncidentDraft(Guid incidentId) => $"Hephaisto incident {incidentId.ToString("D", CultureInfo.InvariantCulture)}: ";

    /// <summary>Whether a session's title is the identifier's: the identifier, then the end or a space. Case is ignored.</summary>
    public static bool Matches(string? title, string identifier)
    {
        var t = (title ?? string.Empty).Trim();

        return t.Length >= identifier.Length
            && t.StartsWith(identifier, StringComparison.OrdinalIgnoreCase)
            && (t.Length == identifier.Length || t[identifier.Length] == ' ');
    }

    /// <summary>Whether a session is the issue's own - an agent's or the owner's - and not an analysis of it.</summary>
    public static bool IsIssueSession(string? title, string repository, int number) =>
        Matches(title, IssueIdentifier(repository, number)) && AgentBoard.AnalysisAttempt(title) is null;

    /// <summary><c>owner/repo#n</c> exactly - a reference, not a title - as its parts, or null.</summary>
    public static (string Repository, int Number)? ParseIssue(string? reference)
    {
        var m = IssueReference().Match((reference ?? string.Empty).Trim());

        return m.Success && int.TryParse(m.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0
            ? (m.Groups[1].Value, n)
            : null;
    }

    [GeneratedRegex(@"^([A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9._-]+)#([0-9]{1,9})$")]
    private static partial Regex IssueReference();

    [GeneratedRegex(@"[^\p{L}\p{N} \-_.,:()/+&'#]")]
    private static partial Regex NotKept();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^[\s\-_.,:)/+&'#]+")]
    private static partial Regex Leading();

    [GeneratedRegex(@"[\s\-_.,:(/+&'#]+$")]
    private static partial Regex Trailing();
}
