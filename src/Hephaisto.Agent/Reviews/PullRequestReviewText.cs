using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Hephaisto.Agent.CodeFix.Contract;
using Hephaisto.Agent.GitHub;
using Hephaisto.Agent.WorkItems;

namespace Hephaisto.Agent.Reviews;

/// <summary>A review of Hephaisto's, as its marker states it.</summary>
/// <param name="Round">1 for the first review of the pull request.</param>
/// <param name="Diff">The hash of the pull request's own change that was reviewed (<see cref="PullRequestReviewText.DiffHash"/>); null on a review from before v0.16.0-rc2.</param>
/// <param name="Model">The model that wrote it (#343); null on a review from before, which was Claude's.</param>
/// <param name="Second">A second opinion beside the reviewer's (#343): posted, read, compared - and never the review that counts.</param>
public sealed record PostedReview(long Id, string Sha, string Verdict, int Round, string Summary, DateTimeOffset? At, string Url, string? Diff = null, string? Model = null, bool Second = false);

/// <summary>Who wrote a review (#343), as its text and its second marker say.</summary>
/// <param name="Model">The model id; empty for the coder's own.</param>
/// <param name="InsteadOf">Why the chosen model did not review and Claude did, when it did not.</param>
public sealed record ReviewAuthor(string Model, string Name, bool OnRunner, bool Second = false, string? InsteadOf = null)
{
    public string MarkerModel => string.IsNullOrWhiteSpace(Model) ? "claude" : Model;
}

/// <summary>
/// What a review says on GitHub, and how one of Hephaisto's is known again (v0.16.0). Pure: the
/// tests are tables.
/// </summary>
/// <remarks>
/// <para>
/// <b>The marker is the record.</b> Nothing about a pull request's reviews is stored by
/// Hephaisto: each review it posts ends in <c>&lt;!-- hephaisto:pr-review sha=… verdict=… round=… --&gt;</c>,
/// and a review is Hephaisto's when the agent's account wrote it AND it carries one. A restart
/// reads the reviews again and knows which head was reviewed.
/// </para>
/// <para>
/// <b>A model's text is neutralised before GitHub sees it</b> (<see cref="IssueComments.NeutraliseBlock"/>):
/// no marker of its own, no mention that notifies somebody, no reference that links an issue.
/// Code spans stay as written.
/// </para>
/// </remarks>
public static partial class PullRequestReviewText
{
    public const string MarkerPrefix = "<!-- hephaisto:pr-review";

    /// <summary>
    /// Who wrote it (#343): a marker of its own before the review's, so that a runner or a
    /// Hephaisto that predates it still reads the review's marker as it always did.
    /// </summary>
    public static string AuthorMarker(ReviewAuthor by) =>
        $"<!-- hephaisto:pr-review-by model={by.MarkerModel} second={(by.Second ? "true" : "false")} -->";

    public const int MaxSummary = 6000;

    public const int MaxComment = 2000;

    public static string Marker(string sha, string verdict, int round, string? diff = null) =>
        diff is { Length: > 0 }
            ? $"{MarkerPrefix} sha={sha} verdict={verdict} round={round} diff={diff} -->"
            : $"{MarkerPrefix} sha={sha} verdict={verdict} round={round} -->";

    /// <summary>
    /// The pull request's own change, as one short hash: every file's name, status, former name and
    /// the lines its patch adds and removes, in name order. A head that moved because its base branch
    /// was merged in - a stacked pull request taking the fix of the one below it - has the same change
    /// and the same hash, also when the base's fix moved its hunks or changed their context lines
    /// (rc26: those are left out - Cait#415's rounds 12-14 were merges of its base). Null when the
    /// change could not be read whole (too many files) or a file has no patch.
    /// </summary>
    public static string? DiffHash(GitHub.GitHubPullRequestFiles files)
    {
        if (!files.Complete || files.Files.Count == 0 || files.Files.Any(f => f.Patch is null))
        {
            return null;
        }

        var text = string.Join('\u0001', files.Files
            .OrderBy(f => f.Filename, StringComparer.Ordinal)
            .Select(f => $"{f.Filename}\u0002{f.Status}\u0002{f.PreviousFilename}\u0002{Changed(f.Patch!)}"));

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12];
    }

    /// <summary>A patch's added and removed lines, without its hunk headers and context.</summary>
    private static string Changed(string patch) =>
        string.Join('\n', patch.Split('\n').Where(l => l.StartsWith('+') || l.StartsWith('-')));

    /// <summary>The review of Hephaisto's account that carries a marker, or null.</summary>
    public static PostedReview? Parse(GitHubPullRequestReview review, string botLogin)
    {
        if (!string.Equals(review.Author.Login, botLogin, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var m = MarkerRegex().Match(review.Body);

        if (!m.Success)
        {
            return null;
        }

        var by = AuthorRegex().Match(review.Body);
        var summary = AuthorRegex().Replace(review.Body[..m.Index], string.Empty).Trim();
        var cut = summary.IndexOf(SummaryStart, StringComparison.Ordinal);

        return new PostedReview(
            review.Id,
            m.Groups["sha"].Value,
            m.Groups["verdict"].Value,
            int.Parse(m.Groups["round"].Value, System.Globalization.CultureInfo.InvariantCulture),
            cut >= 0 ? summary[(cut + SummaryStart.Length)..].Trim() : summary,
            review.SubmittedAt,
            review.Url,
            m.Groups["diff"].Success ? m.Groups["diff"].Value : null,
            by.Success ? by.Groups["model"].Value : null,
            by.Success && by.Groups["second"].Value == "true");
    }

    /// <summary>Hephaisto's reviews of one pull request, oldest first.</summary>
    public static IReadOnlyList<PostedReview> Ours(IEnumerable<GitHubPullRequestReview> reviews, string botLogin) =>
        [.. reviews.Select(r => Parse(r, botLogin)).OfType<PostedReview>().OrderBy(r => r.Round).ThenBy(r => r.Id)];

    /// <summary>
    /// GitHub's event for a verdict. An approval only where the install allows it, and nothing but a
    /// comment on a pull request the agent's own account opened: GitHub refuses both other events there.
    /// </summary>
    public static GitHubReviewEvent Event(string? verdict, bool approveAllowed, bool ownPullRequest) =>
        ownPullRequest
            ? GitHubReviewEvent.Comment
            : verdict switch
            {
                "request_changes" => GitHubReviewEvent.RequestChanges,
                "approve" when approveAllowed => GitHubReviewEvent.Approve,
                _ => GitHubReviewEvent.Comment,
            };

    private const string SummaryStart = "<!-- summary -->";

    /// <summary>The review's text: a heading, the model's summary, what happens next, and the marker last.</summary>
    public static string Body(
        PullRequestReviewResult result, string headSha, int round, int maxRounds, IReadOnlyList<PullRequestReviewComment>? movedComments = null, string? diff = null, ReviewAuthor? by = null,
        bool light = false)
    {
        var verdict = ReviewVerdicts.Of(result.Verdict);
        var word = verdict == ReviewVerdicts.Approve ? "nothing blocking" : light ? "remarks, advisory" : "changes requested";

        var sb = new StringBuilder();
        sb.Append(by is { Second: true } ? $"**Hephaisto review, second opinion by {by.Name}** of `" : light ? "**Hephaisto light review** of `" : "**Hephaisto review** of `")
            .Append(headSha[..Math.Min(12, headSha.Length)]).Append("`, round ")
            .Append(round).Append(" of ").Append(maxRounds).Append(": ").Append(word).Append("\n\n");
        sb.Append(SummaryStart).Append('\n');
        sb.Append(IssueComments.NeutraliseBlock(result.Summary, MaxSummary)).Append("\n\n");

        if (movedComments is { Count: > 0 })
        {
            sb.Append("**On lines GitHub would not take a comment on:**\n");

            foreach (var c in movedComments)
            {
                sb.Append("- `").Append(c.Path.Replace('`', '\'')).Append(':').Append(c.Line).Append("` - ")
                    .Append(IssueComments.Neutralise(c.Body, MaxComment)).Append('\n');
            }

            sb.Append('\n');
        }

        sb.Append(light
            ? "<sub>A light review, advisory: every file this pull request changes is on this repository's list for light reviews (analyses, plans, docs), "
              + "so it gets this one round, no second opinion, and nothing in it blocks. A person takes over from here.</sub>"
            : round >= maxRounds
            ? "<sub>This was the last automatic review of this pull request: a person takes over from here.</sub>"
            : $"<sub>Reviewed by {Who(by)}, independently of the author. Fix each blocking finding or answer it here; a remark marked non-blocking is the author's choice. A new push is reviewed again.</sub>");

        if (by is not null)
        {
            sb.Append("\n\n").Append(AuthorMarker(by));
        }

        sb.Append("\n\n").Append(Marker(headSha, verdict, round, diff));

        return sb.ToString();
    }

    /// <summary>The footer's "reviewed by": the model, where it ran, and why it stands in for another.</summary>
    private static string Who(ReviewAuthor? by) => by switch
    {
        null => "Claude in a read-only Job",
        { OnRunner: true } => $"{by.Name} through {ReviewerModelOption.ToolFor(by.Model)}, in a session on the developer machine",
        { InsteadOf: { } why } => $"{by.Name} in a read-only Job, instead of {Inert(why)}",
        _ => $"{by.Name} in a read-only Job",
    };

    private static string Inert(string text) => IssueComments.Neutralise(text, 300);

    public static GitHubReviewComment Comment(PullRequestReviewComment c) =>
        new(c.Path, c.Line, IssueComments.NeutraliseBlock(c.Body, MaxComment));

    [GeneratedRegex(@"<!-- hephaisto:pr-review sha=(?<sha>[0-9a-f]{40,64}) verdict=(?<verdict>approve|comment|request_changes) round=(?<round>[0-9]{1,3})(?: diff=(?<diff>[0-9a-f]{12}))? -->")]
    private static partial Regex MarkerRegex();

    [GeneratedRegex(@"<!-- hephaisto:pr-review-by model=(?<model>[A-Za-z0-9._:-]{1,80}) second=(?<second>true|false) -->\s*")]
    private static partial Regex AuthorRegex();
}
