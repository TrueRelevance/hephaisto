using System.Text.RegularExpressions;

namespace Hephaisto.Agent.GitHub;

/// <summary>
/// Pull request reviews (v0.16.0): every open pull request of <see cref="Repositories"/> is
/// reviewed by Claude in a read-only coder Job, independently of whoever wrote it, and the answer
/// is posted as ONE GitHub review from the agent's account. A new head is reviewed again, up to
/// <see cref="MaxReviewsPerPullRequest"/> times; after that a person takes over.
/// </summary>
public sealed partial class GitHubPullRequestReviewOptions
{
    public bool Enabled { get; set; }

    /// <summary>
    /// <c>owner/repo</c>, each reviewed. Its own list, not the issues' authorization list: a
    /// repository can be reviewed without its issues being taken.
    /// </summary>
    public List<string> Repositories { get; set; } = [];

    /// <summary>How often the open pull requests are listed. One request per repository, plus one per pull request whose head is new.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMinutes(2);

    public decimal MaxCostUsd { get; set; } = 3m;

    public int MaxTurns { get; set; } = 60;

    public TimeSpan Deadline { get; set; } = TimeSpan.FromMinutes(20);

    public int MaxConcurrentJobs { get; set; } = 2;

    /// <summary>
    /// Reviews of one pull request at most, one per head. The reply loop between an author and
    /// the reviewer ends here: the last review says a person takes over.
    /// </summary>
    public int MaxReviewsPerPullRequest { get; set; } = 5;

    /// <summary>
    /// How long a pull request has to be quiet - no push, no comment, no reply - before its head
    /// is reviewed. An author answering a review pushes, merges its base and replies in a burst;
    /// one round reviews the whole burst instead of each step of it.
    /// </summary>
    public TimeSpan SettleFor { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The label Hephaisto keeps on a pull request that is a person's to review now: its newest
    /// review is on the current head and found nothing blocking, or the reviewer's rounds are used
    /// up. Taken off again when a new head arrives. Filter on it on GitHub
    /// (<c>is:open label:ready-for-review</c>) or in gh-dash. Empty: no label is set.
    /// </summary>
    public string ReadyLabel { get; set; } = "ready-for-review";

    /// <summary>Draft pull requests are work in progress; reviewed only when this is set.</summary>
    public bool IncludeDrafts { get; set; }

    /// <summary>Logins whose pull requests are not reviewed, e.g. <c>renovate[bot]</c>.</summary>
    public List<string> SkipAuthors { get; set; } = [];

    /// <summary>
    /// Whether a verdict of approve is posted as an approval. Off: it is posted as a comment, so
    /// the agent's account never counts toward a branch protection's required approvals.
    /// </summary>
    public bool Approve { get; set; }

    /// <summary>Where a repository is cloned from: <c>&lt;CloneBaseUrl&gt;/&lt;owner&gt;/&lt;repo&gt;</c>. GitHub Enterprise Server's host, or a stand-in.</summary>
    public string CloneBaseUrl { get; set; } = "https://github.com";

    public IReadOnlyList<string> Problems()
    {
        if (!Enabled)
        {
            return [];
        }

        var problems = new List<string>();

        if (Repositories.Count == 0)
        {
            problems.Add("GitHub:PullRequestReview:Enabled needs at least one entry in GitHub:PullRequestReview:Repositories (owner/repo).");
        }

        foreach (var repository in Repositories.Where(r => !RepositoryName().IsMatch(r)))
        {
            problems.Add($"GitHub:PullRequestReview:Repositories entry '{repository}' is not owner/repo.");
        }

        if (!Uri.TryCreate(CloneBaseUrl, UriKind.Absolute, out var clone) || clone.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(clone.UserInfo))
        {
            problems.Add($"GitHub:PullRequestReview:CloneBaseUrl '{CloneBaseUrl}' is not an absolute http(s) URL without a credential.");
        }

        if (PollInterval < TimeSpan.FromSeconds(30))
        {
            problems.Add("GitHub:PullRequestReview:PollInterval must be at least 30 seconds.");
        }

        if (MaxCostUsd <= 0)
        {
            problems.Add("GitHub:PullRequestReview:MaxCostUsd must be more than 0.");
        }

        if (MaxTurns is < 1 or > 500)
        {
            problems.Add("GitHub:PullRequestReview:MaxTurns must be between 1 and 500.");
        }

        if (Deadline < TimeSpan.FromMinutes(2) || Deadline > TimeSpan.FromHours(2))
        {
            problems.Add("GitHub:PullRequestReview:Deadline must be between 2 minutes and 2 hours.");
        }

        if (MaxConcurrentJobs is < 1 or > 10)
        {
            problems.Add("GitHub:PullRequestReview:MaxConcurrentJobs must be between 1 and 10.");
        }

        if (SettleFor < TimeSpan.Zero || SettleFor > TimeSpan.FromHours(2))
        {
            problems.Add("GitHub:PullRequestReview:SettleFor must be between 0 and 2 hours.");
        }

        if (MaxReviewsPerPullRequest is < 1 or > 20)
        {
            problems.Add("GitHub:PullRequestReview:MaxReviewsPerPullRequest must be between 1 and 20.");
        }

        return problems;
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9-]*/(?!\.\.?$)[A-Za-z0-9._-]+$")]
    private static partial Regex RepositoryName();
}
