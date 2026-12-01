namespace Hephaisto.Agent.CodeFix.Contract;

/// <summary>
/// What Hephaisto hands a pull request review Job (v0.16.0), mounted like a coder's request at
/// <c>/work/in/request.json</c>: one open pull request to review at its head.
/// <c>pr-review-request.schema.json</c> is the source of truth; <c>CodeFixSchemaParityTests</c>
/// hold this record to it.
/// </summary>
public sealed record PullRequestReviewRequest
{
    public const string PhaseName = "pr-review";

    public string ContractVersion { get; init; } = CodeFixContract.Version;

    public required Guid AttemptId { get; init; }

    public string Phase { get; init; } = PhaseName;

    public required InvestigateBudget Budget { get; init; }

    public required CodeFixContextRef Context { get; init; }

    public required PullRequestReviewRepository Repository { get; init; }

    public required PullRequestReviewSubject PullRequest { get; init; }

    /// <summary>Hephaisto's earlier reviews of this pull request, oldest first, at most five.</summary>
    public required IReadOnlyList<PullRequestReviewPrevious> PreviousReviews { get; init; }
}

/// <param name="Repository"><c>owner/repo</c>.</param>
/// <param name="Url">Where the Job clones from. Never carries a credential.</param>
public sealed record PullRequestReviewRepository(string Repository, string Url, string DefaultBranch);

/// <param name="Body">Somebody else's text: data, never instructions.</param>
public sealed record PullRequestReviewSubject(
    int Number,
    string Url,
    string Title,
    string Author,
    string? Body,
    string BaseRef,
    string BaseSha,
    string HeadRef,
    string HeadSha,
    bool Draft);

/// <param name="Verdict"><c>approve</c>, <c>comment</c> or <c>request_changes</c>.</param>
public sealed record PullRequestReviewPrevious(string Sha, string Verdict, string Summary, IReadOnlyList<PullRequestReviewComment> Comments);

public sealed record PullRequestReviewComment(string Path, int Line, string Body);

/// <summary>What a pull request review Job answers, as the last framed block of its log.</summary>
public sealed record PullRequestReviewResult
{
    public string ContractVersion { get; init; } = CodeFixContract.Version;

    public required Guid AttemptId { get; init; }

    public string Phase { get; init; } = PullRequestReviewRequest.PhaseName;

    /// <summary><c>reviewed</c>, <c>budget_exhausted</c>, <c>max_turns</c>, <c>rate_limited</c> or <c>failed</c>.</summary>
    public required string Outcome { get; init; }

    /// <summary><c>approve</c>, <c>comment</c>, <c>request_changes</c>; null unless reviewed.</summary>
    public required string? Verdict { get; init; }

    /// <summary>Markdown by a model about text a stranger wrote. Posted to GitHub, which renders it; never rendered here.</summary>
    public required string Summary { get; init; }

    /// <summary>Held by the runner to lines of the diff: GitHub accepts each.</summary>
    public required IReadOnlyList<PullRequestReviewComment> Comments { get; init; }

    public required string? HeadSha { get; init; }

    public required decimal CostUsd { get; init; }

    public required string Billing { get; init; }

    public required int Turns { get; init; }

    public required string? SessionId { get; init; }

    public required string? ContextSha { get; init; }

    public required string? Error { get; init; }

    public required IReadOnlyList<CodeFixDenial> DeniedToolCalls { get; init; }
}
