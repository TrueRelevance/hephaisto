using System.Globalization;
using System.Text.Json;
using Hephaisto.Core.Planning;

namespace Hephaisto.Agent.GitHub;

/// <summary>An open pull request, as the list of a repository's open pull requests answers it (v0.16.0).</summary>
/// <param name="HeadRepository"><c>owner/repo</c> the head branch lives in; another one for a fork, null when the fork is gone.</param>
/// <param name="LabelColors">The colour of each of <paramref name="Labels"/> that GitHub gave one for: name to six hex digits.</param>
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
    DateTimeOffset UpdatedAt,
    IReadOnlyList<string>? Labels = null,
    DateTimeOffset? ClosedAt = null,
    DateTimeOffset? MergedAt = null,
    IReadOnlyDictionary<string, string>? LabelColors = null)
{
    /// <summary>Its labels as GitHub listed them, each with its colour where GitHub gave one.</summary>
    public IReadOnlyList<BoardLabel> LabelsWithColors =>
        [.. (Labels ?? []).Select(l => new BoardLabel(l, null, LabelColors?.GetValueOrDefault(l)))];
}

/// <summary>An open or finished pull request found by a search over an owner's repositories (v0.16.0-rc4), with the repository it is in.</summary>
public sealed record GitHubFoundPullRequest(string Repository, GitHubOpenPullRequest PullRequest);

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

/// <summary>
/// A review comment as GitHub lists it (rc24): a finding of a review (<paramref name="ReviewId"/>,
/// no <paramref name="InReplyTo"/>), or a reply on its thread.
/// </summary>
public sealed record GitHubPullRequestReviewComment(long Id, long? ReviewId, long? InReplyTo, GitHubAccount Author, string Path, int? Line, string Body, DateTimeOffset CreatedAt);

/// <summary>A comment of a new review, on a line of the new file (<c>side: RIGHT</c>).</summary>
public sealed record GitHubReviewComment(string Path, int Line, string Body);

/// <summary>One file of a pull request's change. <see cref="Patch"/> is null for a binary file or one too large to diff.</summary>
public sealed record GitHubPullRequestFile(string Filename, string Status, string? PreviousFilename, string? Patch);

/// <param name="Complete">False when the pull request changes more files than were read.</param>
public sealed record GitHubPullRequestFiles(IReadOnlyList<GitHubPullRequestFile> Files, bool Complete);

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

    public Task<GitHubResult<IReadOnlyList<GitHubOpenPullRequest>>> ListFinishedPullRequestsAsync(string repository, CancellationToken ct) =>
        SendAsync<IReadOnlyList<GitHubOpenPullRequest>>(
            HttpMethod.Get,
            $"repos/{repository}/pulls?state=closed&sort=updated&direction=desc&per_page=30",
            null,
            null,
            (json, _) => [.. json.EnumerateArray().Select(OpenPullRequest)],
            ct);

    public Task<GitHubResult<IReadOnlyList<GitHubOpenPullRequest>>> ListPullRequestsOfCommitAsync(string repository, string sha, CancellationToken ct) =>
        SendAsync<IReadOnlyList<GitHubOpenPullRequest>>(
            HttpMethod.Get,
            $"repos/{repository}/commits/{Uri.EscapeDataString(sha)}/pulls?per_page=10",
            null,
            null,
            (json, _) => [.. json.EnumerateArray().Select(OpenPullRequest)],
            ct);

    /// <summary>Ten pages of a hundred: GitHub's search answers a thousand results at most.</summary>
    public const int MaxSearchPages = 10;

    private const string PullRequestSearchQuery = """
        query($q: String!, $after: String) {
          search(query: $q, type: ISSUE, first: 100, after: $after) {
            pageInfo { hasNextPage endCursor }
            nodes {
              ... on PullRequest {
                number id title body url isDraft createdAt updatedAt closedAt mergedAt
                author { __typename login ... on User { databaseId } ... on Bot { databaseId } }
                repository { nameWithOwner }
                baseRefName baseRefOid headRefName headRefOid
                headRepository { nameWithOwner }
                labels(first: 20) { nodes { name color } }
              }
            }
          }
        }
        """;

    public Task<GitHubResult<IReadOnlyList<GitHubFoundPullRequest>>> SearchOpenPullRequestsAsync(string owner, CancellationToken ct) =>
        SearchPullRequestsAsync($"org:{owner} is:pr is:open archived:false sort:updated-desc", MaxSearchPages, ct);

    public Task<GitHubResult<IReadOnlyList<GitHubFoundPullRequest>>> SearchFinishedPullRequestsAsync(string owner, DateTimeOffset since, CancellationToken ct) =>
        SearchPullRequestsAsync(
            $"org:{owner} is:pr is:closed archived:false closed:>={since.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} sort:updated-desc", 1, ct);

    /// <summary>
    /// One GraphQL search per page of a hundred - a point of the GraphQL budget each - where the
    /// REST list costs a request per repository. GraphQL answers what a list of a repository's
    /// pull requests does: the head and base commits included, so nothing is read again.
    /// </summary>
    private async Task<GitHubResult<IReadOnlyList<GitHubFoundPullRequest>>> SearchPullRequestsAsync(string q, int maxPages, CancellationToken ct)
    {
        var found = new List<GitHubFoundPullRequest>();
        string? after = null;

        for (var page = 0; page < maxPages; page++)
        {
            var answer = await GraphQlAsync(PullRequestSearchQuery, new { q, after }, SearchPage, strict: false, ct).ConfigureAwait(false);

            if (!answer.Ok)
            {
                return new(answer.Outcome, null, answer.Detail, RetryAt: answer.RetryAt);
            }

            found.AddRange(answer.Value!.Found);

            if (answer.Value.Next is null)
            {
                break;
            }

            after = answer.Value.Next;
        }

        return new(GitHubOutcome.Ok, found);
    }

    private sealed record SearchAnswer(IReadOnlyList<GitHubFoundPullRequest> Found, string? Next);

    private static SearchAnswer? SearchPage(JsonElement data)
    {
        if (!data.TryGetProperty("search", out var search) || search.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var found = new List<GitHubFoundPullRequest>();

        if (search.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
        {
            // An issue in the answer is an empty object: the fragment asks for pull requests only.
            foreach (var node in nodes.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.Object && n.TryGetProperty("number", out _)))
            {
                var repository = node.TryGetProperty("repository", out var repo) && repo.ValueKind == JsonValueKind.Object ? Text(repo, "nameWithOwner") : null;

                if (repository is not null)
                {
                    found.Add(new GitHubFoundPullRequest(repository, FoundPullRequest(node)));
                }
            }
        }

        var next = search.TryGetProperty("pageInfo", out var info) && info.ValueKind == JsonValueKind.Object
            && info.TryGetProperty("hasNextPage", out var more) && more.ValueKind == JsonValueKind.True
                ? Text(info, "endCursor")
                : null;

        return new SearchAnswer(found, next);
    }

    private static GitHubOpenPullRequest FoundPullRequest(JsonElement json)
    {
        // GraphQL names an app by its slug; REST, and so SkipAuthors and every login Hephaisto
        // compares, by "slug[bot]".
        var author = json.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object
            ? new GitHubAccount(
                Text(a, "login") is { } login && Text(a, "__typename") == "Bot" ? $"{login}[bot]" : Text(a, "login") ?? "ghost",
                a.TryGetProperty("databaseId", out var id) && id.ValueKind == JsonValueKind.Number ? id.GetInt64() : 0)
            : new GitHubAccount("ghost", 0);

        return new(
            json.GetProperty("number").GetInt32(),
            Text(json, "id") ?? string.Empty,
            Text(json, "title") ?? string.Empty,
            Text(json, "body") is { Length: > 0 } body ? body : null,
            Text(json, "url") ?? string.Empty,
            author,
            json.TryGetProperty("isDraft", out var draft) && draft.ValueKind == JsonValueKind.True,
            Text(json, "baseRefName") ?? string.Empty,
            Text(json, "baseRefOid") ?? string.Empty,
            Text(json, "headRefName") ?? string.Empty,
            Text(json, "headRefOid") ?? string.Empty,
            json.TryGetProperty("headRepository", out var head) && head.ValueKind == JsonValueKind.Object ? Text(head, "nameWithOwner") : null,
            Stamp(json, "createdAt"),
            Stamp(json, "updatedAt"),
            json.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Object
                && labels.TryGetProperty("nodes", out var names) && names.ValueKind == JsonValueKind.Array
                ? [.. names.EnumerateArray().Select(l => Text(l, "name")).OfType<string>()]
                : [],
            Text(json, "closedAt") is { } closed && DateTimeOffset.TryParse(closed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var c) ? c : null,
            Text(json, "mergedAt") is { } merged && DateTimeOffset.TryParse(merged, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var m) ? m : null,
            json.TryGetProperty("labels", out var colored) && colored.ValueKind == JsonValueKind.Object
                && colored.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array
                ? LabelColorsOf(nodes)
                : null);
    }

    public Task<GitHubResult<IReadOnlyList<GitHubPullRequestReview>>> ListPullRequestReviewsAsync(string repository, int number, CancellationToken ct) =>
        SendAsync<IReadOnlyList<GitHubPullRequestReview>>(
            HttpMethod.Get,
            $"repos/{repository}/pulls/{Number(number)}/reviews?per_page={PageSize}",
            null,
            null,
            (json, _) => [.. json.EnumerateArray().Select(Review)],
            ct);

    /// <summary>Three pages, newest first: the last five reviews' findings and their replies fit in them.</summary>
    public const int MaxReviewCommentPages = 3;

    public async Task<GitHubResult<IReadOnlyList<GitHubPullRequestReviewComment>>> ListPullRequestReviewCommentsAsync(string repository, int number, CancellationToken ct)
    {
        var all = new List<GitHubPullRequestReviewComment>();

        for (var page = 1; page <= MaxReviewCommentPages; page++)
        {
            var one = await SendAsync<IReadOnlyList<GitHubPullRequestReviewComment>>(
                HttpMethod.Get,
                $"repos/{repository}/pulls/{Number(number)}/comments?sort=created&direction=desc&per_page={PageSize}&page={page}",
                null,
                null,
                (json, _) => [.. json.EnumerateArray().Select(ReviewComment)],
                ct).ConfigureAwait(false);

            if (!one.Ok)
            {
                return page == 1 ? one : new(GitHubOutcome.Ok, all, null);
            }

            all.AddRange(one.Value!);

            if (one.Value!.Count < PageSize)
            {
                break;
            }
        }

        return new(GitHubOutcome.Ok, all, null);
    }

    public Task<GitHubResult<string>> GetPullRequestHeadAsync(string repository, int number, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, $"repos/{repository}/pulls/{Number(number)}", null, null, (json, _) => Text(json.GetProperty("head"), "sha") ?? string.Empty, ct);

    /// <summary>Three pages: a pull request with more than 300 files is not one whose diff is compared.</summary>
    public const int MaxPullRequestFilePages = 3;

    public async Task<GitHubResult<GitHubPullRequestFiles>> ListPullRequestFilesAsync(string repository, int number, CancellationToken ct)
    {
        var files = new List<GitHubPullRequestFile>();

        for (var page = 1; page <= MaxPullRequestFilePages; page++)
        {
            var read = await SendAsync<IReadOnlyList<GitHubPullRequestFile>>(
                HttpMethod.Get,
                $"repos/{repository}/pulls/{Number(number)}/files?per_page={PageSize}&page={page}",
                null,
                null,
                (json, _) => [.. json.EnumerateArray().Select(f => new GitHubPullRequestFile(
                    Text(f, "filename") ?? string.Empty,
                    Text(f, "status") ?? string.Empty,
                    Text(f, "previous_filename"),
                    Text(f, "patch")))],
                ct).ConfigureAwait(false);

            if (!read.Ok)
            {
                return new GitHubResult<GitHubPullRequestFiles>(read.Outcome, null, read.Detail, RetryAt: read.RetryAt);
            }

            files.AddRange(read.Value!);

            if (read.Value!.Count < PageSize)
            {
                return new GitHubResult<GitHubPullRequestFiles>(GitHubOutcome.Ok, new GitHubPullRequestFiles(files, Complete: true));
            }
        }

        return new GitHubResult<GitHubPullRequestFiles>(GitHubOutcome.Ok, new GitHubPullRequestFiles(files, Complete: false));
    }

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

    public Task<GitHubResult<bool>> SetCommitStatusAsync(string repository, string sha, string state, string description, string context, string? targetUrl, CancellationToken ct) =>
        SendAsync(
            HttpMethod.Post,
            $"repos/{repository}/statuses/{Uri.EscapeDataString(sha)}",
            new
            {
                state,
                description = description.Length > 140 ? description[..139] + "…" : description,
                context,
                target_url = targetUrl,
            },
            null,
            (_, _) => true,
            ct);

    public Task<GitHubResult<bool>> RequestReviewersAsync(string repository, int number, IReadOnlyList<string> reviewers, CancellationToken ct) =>
        SendAsync(
            HttpMethod.Post,
            $"repos/{repository}/pulls/{Number(number)}/requested_reviewers",
            new { reviewers = reviewers.ToArray() },
            null,
            (_, _) => true,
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
            Stamp(json, "updated_at"),
            json.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array
                ? [.. labels.EnumerateArray().Select(l => Text(l, "name")).OfType<string>()]
                : [],
            Text(json, "closed_at") is { } closed && DateTimeOffset.TryParse(closed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var c) ? c : null,
            Text(json, "merged_at") is { } merged && DateTimeOffset.TryParse(merged, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var m) ? m : null,
            json.TryGetProperty("labels", out var colored) && colored.ValueKind == JsonValueKind.Array ? LabelColorsOf(colored) : null);
    }

    /// <summary>Name to colour of the labels GitHub listed with one; REST and GraphQL name both <c>name</c> and <c>color</c>.</summary>
    private static Dictionary<string, string> LabelColorsOf(JsonElement labels)
    {
        var colors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var l in labels.EnumerateArray().Where(l => l.ValueKind == JsonValueKind.Object))
        {
            if (Text(l, "name") is { } name && Text(l, "color") is { Length: > 0 } color)
            {
                colors[name] = color;
            }
        }

        return colors;
    }

    private static GitHubPullRequestReviewComment ReviewComment(JsonElement json) => new(
        json.GetProperty("id").GetInt64(),
        json.TryGetProperty("pull_request_review_id", out var review) && review.ValueKind == JsonValueKind.Number ? review.GetInt64() : null,
        json.TryGetProperty("in_reply_to_id", out var reply) && reply.ValueKind == JsonValueKind.Number ? reply.GetInt64() : null,
        AccountOrGhost(json, "user"),
        Text(json, "path") ?? string.Empty,
        json.TryGetProperty("line", out var line) && line.ValueKind == JsonValueKind.Number ? line.GetInt32()
            : json.TryGetProperty("original_line", out var was) && was.ValueKind == JsonValueKind.Number ? was.GetInt32() : null,
        Text(json, "body") ?? string.Empty,
        Stamp(json, "created_at"));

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
