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
    /// <c>owner/repo</c>, each reviewed, or <c>owner/*</c> for every repository of the owner that
    /// is not archived. Its own list, not the issues' authorization list: a repository can be
    /// reviewed without its issues being taken. An <c>owner/repo</c> beside its <c>owner/*</c>
    /// is covered by it and not listed twice.
    /// </summary>
    public List<string> Repositories { get; set; } = [];

    /// <summary>
    /// How often the open pull requests are listed. One request per repository - or one GraphQL
    /// search per hundred for an <c>owner/*</c> - plus one per pull request whose head is new.
    /// </summary>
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

    /// <summary>
    /// A pull request nothing happened on for this long is skipped, and costs no read of its
    /// reviews, until it moves again. With <c>owner/*</c> the old open pull requests of every
    /// repository come along; this keeps them from all being reviewed at once. Zero: off.
    /// </summary>
    public TimeSpan QuietFor { get; set; } = TimeSpan.Zero;

    /// <summary>Draft pull requests are work in progress; reviewed only when this is set.</summary>
    public bool IncludeDrafts { get; set; }

    /// <summary>Logins whose pull requests are not reviewed, e.g. <c>renovate[bot]</c>.</summary>
    public List<string> SkipAuthors { get; set; } = [];

    /// <summary>
    /// <c>owner/repo</c> entries an <c>owner/*</c> leaves out: their pull requests are neither
    /// listed nor reviewed, e.g. a repository whose pull requests are people's work only.
    /// </summary>
    public List<string> SkipRepositories { get; set; } = [];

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

        foreach (var repository in Repositories.Where(r => !RepositoryName().IsMatch(r) && WholeOwner(r) is null))
        {
            problems.Add($"GitHub:PullRequestReview:Repositories entry '{repository}' is not owner/repo or owner/*.");
        }

        foreach (var repository in SkipRepositories.Where(r => !RepositoryName().IsMatch(r)))
        {
            problems.Add($"GitHub:PullRequestReview:SkipRepositories entry '{repository}' is not owner/repo.");
        }

        if (QuietFor < TimeSpan.Zero)
        {
            problems.Add("GitHub:PullRequestReview:QuietFor must be 0 (off) or more.");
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

    /// <summary>The owner of an <c>owner/*</c> entry; null for anything else.</summary>
    public static string? WholeOwner(string entry) =>
        OwnerWildcard().Match(entry) is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>The owners whose every repository is reviewed.</summary>
    public IReadOnlyList<string> WholeOwners() =>
        [.. Repositories.Select(WholeOwner).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Whether <paramref name="repository"/> is in <see cref="SkipRepositories"/>.</summary>
    public bool Skips(string repository) =>
        SkipRepositories.Contains(repository, StringComparer.OrdinalIgnoreCase);

    /// <summary>The <c>owner/repo</c> entries an <c>owner/*</c> does not cover, less the skipped ones.</summary>
    public IReadOnlyList<string> SingleRepositories()
    {
        var owners = WholeOwners();

        return [.. Repositories
            .Where(r => WholeOwner(r) is null && !owners.Contains(r.Split('/')[0], StringComparer.OrdinalIgnoreCase) && !Skips(r))
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9-]*/(?!\.\.?$)[A-Za-z0-9._-]+$")]
    private static partial Regex RepositoryName();

    [GeneratedRegex(@"^([A-Za-z0-9][A-Za-z0-9-]*)/\*$")]
    private static partial Regex OwnerWildcard();
}
