using System.Text.RegularExpressions;

namespace Hephaisto.Agent.GitHub;

/// <summary>
/// Coding agents on a developer machine (v0.16.0): a small runner there - <c>runner/</c> in this
/// repository - asks Hephaisto which issues an agent should work on, starts an agent-deck session
/// for each, reports the sessions back, and hands each agent the reviews of its pull request.
/// Hephaisto starts nothing itself: the runner pulls, from the outside in, so nothing on the
/// machine is reachable from the cluster.
/// </summary>
/// <remarks>
/// An issue is for an agent when its <see cref="Label"/> is on it: the planner's "hand to an
/// agent" puts it there (and the Status to In progress), and taking it off stops new hand-offs.
/// With <see cref="AutoStart"/>, a Ready issue that carries <see cref="AutoStartOptions.Label"/> is
/// handed over unasked, while fewer than <see cref="AutoStartOptions.MaxActive"/> agents work.
/// </remarks>
public sealed partial class GitHubAgentOptions
{
    public bool Enabled { get; set; }

    /// <summary>
    /// GitHub logins a runner may act as. A runner proves who it is with a GitHub token of its own,
    /// which Hephaisto checks against GitHub (<c>GET /user</c>) and never keeps.
    /// </summary>
    public List<string> Logins { get; set; } = [];

    /// <summary>The label that hands an issue to an agent.</summary>
    public string Label { get; set; } = "agent";

    /// <summary>A runner not heard from for this long is shown as gone.</summary>
    public TimeSpan StaleAfter { get; set; } = TimeSpan.FromMinutes(3);

    public AutoStartOptions AutoStart { get; set; } = new();

    public sealed class AutoStartOptions
    {
        public bool Enabled { get; set; }

        /// <summary>The label a person puts on a Ready issue to say an agent may take it unasked.</summary>
        public string Label { get; set; } = "agent-ready";

        /// <summary>At most this many agents at once; a Ready issue waits for a free one.</summary>
        public int MaxActive { get; set; } = 2;
    }

    public IReadOnlyList<string> Problems()
    {
        if (!Enabled)
        {
            return [];
        }

        var problems = new List<string>();

        if (Logins.Count == 0)
        {
            problems.Add("GitHub:Agents:Enabled needs at least one entry in GitHub:Agents:Logins: the GitHub accounts a runner may act as.");
        }

        foreach (var login in Logins.Where(l => !LoginRegex().IsMatch(l)))
        {
            problems.Add($"GitHub:Agents:Logins entry '{login}' is not a GitHub login.");
        }

        if (string.IsNullOrWhiteSpace(Label))
        {
            problems.Add("GitHub:Agents:Label must name a label.");
        }

        if (AutoStart.Enabled && (string.IsNullOrWhiteSpace(AutoStart.Label) || string.Equals(AutoStart.Label, Label, StringComparison.OrdinalIgnoreCase)))
        {
            problems.Add("GitHub:Agents:AutoStart:Label must name a label of its own, not GitHub:Agents:Label.");
        }

        if (AutoStart.MaxActive is < 1 or > 20)
        {
            problems.Add("GitHub:Agents:AutoStart:MaxActive must be between 1 and 20.");
        }

        return problems;
    }

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})$")]
    private static partial Regex LoginRegex();
}
