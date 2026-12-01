using System.Globalization;
using System.Text.Json;

namespace Hephaisto.Agent.GitHub;

/// <summary>An open pull request, as the list of a repository's open pull requests answers it (v0.16.0).</summary>
/// <param name="HeadRepository"><c>owner/repo</c> the head branch lives in; another one for a fork, null when the fork is gone.</param>
public sealed record GitHubOpenPullRequest(
    int Number,
    string NodeId,
    string Title,
    string? Body,
    string Url,
    GitHubAccount Author,
    bool Draft,
    string BaseRef,
    string BaseSha,
    string HeadRef,
    string HeadSha,
    string? HeadRepository,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>One review on a pull request.</summary>
/// <param name="State"><c>APPROVED</c>, <c>CHANGES_REQUESTED</c>, <c>COMMENTED</c>, <c>DISMISSED</c> or <c>PENDING</c>.</param>
/// <param name="CommitId">The head the review was given on.</param>
public sealed record GitHubPullRequestReview(
    long Id,
    GitHubAccount Author,
    string State,
    string Body,
    string? CommitId,
    DateTimeOffset? SubmittedAt,
    string Url);

/// <summary>A comment of a new review, on a line of the new file (<c>side: RIGHT</c>).</summary>
public sealed record GitHubReviewComment(string Path, int Line, string Body);

/// <summary>What a pull request review is: GitHub's three events.</summary>
public enum GitHubReviewEvent
{
    Comment = 0,
    RequestChanges = 1,
    Approve = 2,
}

public sealed partial class GitHubClient
{
    public Task<GitHubResult<IReadOnlyList<GitHubOpenPullRequest>>> ListOpenPullRequestsAsync(string repository, CancellationToken ct) =>
        SendAsync<IReadOnlyList<GitHubOpenPullRequest>>(
            HttpMethod.Get,
            $"repos/{repository}/pulls?state=open&sort=updated&direction=desc&per_page={PageSize}",
            null,
            null,
            (json, _) => [.. json.EnumerateArray().Select(OpenPullRequest)],
            ct);

    public Task<GitHubResult<IReadOnlyList<GitHubPullRequestReview>>> ListPullRequestReviewsAsync(string repository, int number, CancellationToken ct) =>
        SendAsync<IReadOnlyList<GitHubPullRequestReview>>(
            HttpMethod.Get,
            $"repos/{repository}/pulls/{Number(number)}/reviews?per_page={PageSize}",
            null,
            null,
            (json, _) => [.. json.EnumerateArray().Select(Review)],
            ct);

    public Task<GitHubResult<GitHubPullRequestReview>> CreatePullRequestReviewAsync(
        string repository,
        int number,
        string commitId,
        GitHubReviewEvent reviewEvent,
        string body,
        IReadOnlyList<GitHubReviewComment> comments,
        CancellationToken ct) =>
        SendAsync(
            HttpMethod.Post,
            $"repos/{repository}/pulls/{Number(number)}/reviews",
            new
            {
                commit_id = commitId,
                body,
                @event = reviewEvent switch
                {
                    GitHubReviewEvent.RequestChanges => "REQUEST_CHANGES",
                    GitHubReviewEvent.Approve => "APPROVE",
                    _ => "COMMENT",
                },
                comments = comments.Select(c => new { path = c.Path, line = c.Line, side = "RIGHT", body = c.Body }).ToArray(),
            },
            null,
            (json, _) => Review(json),
            ct);

    private static GitHubOpenPullRequest OpenPullRequest(JsonElement json)
    {
        var head = json.GetProperty("head");
        var @base = json.GetProperty("base");

        return new(
            json.GetProperty("number").GetInt32(),
            Text(json, "node_id") ?? string.Empty,
            Text(json, "title") ?? string.Empty,
            Text(json, "body"),
            Text(json, "html_url") ?? string.Empty,
            AccountOrGhost(json, "user"),
            json.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True,
            Text(@base, "ref") ?? string.Empty,
            Text(@base, "sha") ?? string.Empty,
            Text(head, "ref") ?? string.Empty,
            Text(head, "sha") ?? string.Empty,
            head.TryGetProperty("repo", out var repo) && repo.ValueKind == JsonValueKind.Object ? Text(repo, "full_name") : null,
            Stamp(json, "created_at"),
            Stamp(json, "updated_at"));
    }

    private static GitHubPullRequestReview Review(JsonElement json) => new(
        json.GetProperty("id").GetInt64(),
        AccountOrGhost(json, "user"),
        Text(json, "state") ?? string.Empty,
        Text(json, "body") ?? string.Empty,
        Text(json, "commit_id"),
        Text(json, "submitted_at") is { } at && DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null,
        Text(json, "html_url") ?? string.Empty);

    private static DateTimeOffset Stamp(JsonElement json, string name) =>
        Text(json, name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : DateTimeOffset.MinValue;
}
