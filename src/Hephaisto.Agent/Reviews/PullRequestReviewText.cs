using System.Text;
using System.Text.RegularExpressions;
using Hephaisto.Agent.CodeFix.Contract;
using Hephaisto.Agent.GitHub;
using Hephaisto.Agent.WorkItems;

namespace Hephaisto.Agent.Reviews;

/// <summary>A review of Hephaisto's, as its marker states it.</summary>
/// <param name="Round">1 for the first review of the pull request.</param>
public sealed record PostedReview(long Id, string Sha, string Verdict, int Round, string Summary, DateTimeOffset? At, string Url);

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

    public const int MaxSummary = 6000;

    public const int MaxComment = 2000;

    public static string Marker(string sha, string verdict, int round) =>
        $"{MarkerPrefix} sha={sha} verdict={verdict} round={round} -->";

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

        var summary = review.Body[..m.Index].Trim();
        var cut = summary.IndexOf(SummaryStart, StringComparison.Ordinal);

        return new PostedReview(
            review.Id,
            m.Groups["sha"].Value,
            m.Groups["verdict"].Value,
            int.Parse(m.Groups["round"].Value, System.Globalization.CultureInfo.InvariantCulture),
            cut >= 0 ? summary[(cut + SummaryStart.Length)..].Trim() : summary,
            review.SubmittedAt,
            review.Url);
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
    public static string Body(PullRequestReviewResult result, string headSha, int round, int maxRounds, IReadOnlyList<PullRequestReviewComment>? movedComments = null)
    {
        var verdict = result.Verdict ?? "comment";
        var word = verdict switch
        {
            "request_changes" => "changes requested",
            "approve" => "nothing blocks a merge",
            _ => "remarks, none blocking",
        };

        var sb = new StringBuilder();
        sb.Append("**Hephaisto review** of `").Append(headSha[..Math.Min(12, headSha.Length)]).Append("`, round ")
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

        sb.Append(round >= maxRounds
            ? "<sub>This was the last automatic review of this pull request: a person takes over from here.</sub>"
            : "<sub>Reviewed by Claude in a read-only Job, independently of the author. Answer each comment here; a new push is reviewed again.</sub>");
        sb.Append("\n\n").Append(Marker(headSha, verdict, round));

        return sb.ToString();
    }

    public static GitHubReviewComment Comment(PullRequestReviewComment c) =>
        new(c.Path, c.Line, IssueComments.NeutraliseBlock(c.Body, MaxComment));

    [GeneratedRegex(@"<!-- hephaisto:pr-review sha=(?<sha>[0-9a-f]{40,64}) verdict=(?<verdict>approve|comment|request_changes) round=(?<round>[0-9]{1,3}) -->")]
    private static partial Regex MarkerRegex();
}
