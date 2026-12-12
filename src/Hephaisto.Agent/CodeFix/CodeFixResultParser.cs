using System.Text;
using System.Text.Json;
using Hephaisto.Agent.CodeFix.Contract;

namespace Hephaisto.Agent.CodeFix;

/// <summary>What came out of a runner task's answer.</summary>
public sealed record CodeFixParse<T>(T? Result, string? Json, string? Violation)
    where T : class
{
    public bool Ok => Result is not null;

    public static CodeFixParse<T> Violated(string why) => new(null, null, why);
}

/// <summary>
/// Reads the contract result a runner's session answered (rc25). Pure: a string in, a verdict out.
/// </summary>
/// <remarks>
/// The session read text a stranger wrote - an issue, production's evidence - so its answer is
/// believed only as far as the contract goes: unknown members are refused, sizes are capped, and
/// the attempt id and phase must be the ones the task was opened for.
/// </remarks>
public static class CodeFixResultParser
{
    public const int MaxPayloadBytes = 512 * 1024;

    /// <summary>A plan's result, as a runner's session answered it (rc25; a coder Job printed it framed in its log before).</summary>
    public static CodeFixParse<CodeFixPlanResult> ParsePlan(string? json, Guid attemptId) =>
        Parse<CodeFixPlanResult>(json, attemptId, "plan", r => (r.AttemptId, r.Phase));

    public static CodeFixParse<CodeFixImplementResult> ParseImplement(string? json, Guid attemptId) =>
        Parse<CodeFixImplementResult>(json, attemptId, "implement", r => (r.AttemptId, r.Phase));

    /// <summary>A weekly review batch's answer (#312), under the same rules.</summary>
    public static CodeFixParse<ReviewResult> ParseReview(string? json, Guid attemptId) =>
        Parse<ReviewResult>(json, attemptId, "review", r => (r.AttemptId, r.Phase));

    private static CodeFixParse<T> Parse<T>(string? payload, Guid attemptId, string phase, Func<T, (Guid, string)> identity)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(payload))
            return CodeFixParse<T>.Violated("the answer carries no result");

        if (Encoding.UTF8.GetByteCount(payload) > MaxPayloadBytes)
            return CodeFixParse<T>.Violated($"the result is larger than {MaxPayloadBytes} bytes");

        T? result;

        try
        {
            result = JsonSerializer.Deserialize<T>(payload, CodeFixContract.Json);
        }
        catch (JsonException ex)
        {
            return CodeFixParse<T>.Violated($"the result does not match the v{CodeFixContract.Version} contract: {ex.Message}");
        }

        if (result is null)
            return CodeFixParse<T>.Violated("the result is null");

        var (id, reportedPhase) = identity(result);

        if (id != attemptId)
            return CodeFixParse<T>.Violated($"the result names attempt {id}, not {attemptId}");

        if (!string.Equals(reportedPhase, phase, StringComparison.Ordinal))
            return CodeFixParse<T>.Violated($"the result is for phase '{reportedPhase}', not '{phase}'");

        return new CodeFixParse<T>(result, payload, null);
    }

    /// <summary>GitHub's own limit for a pull request's description. What is stored is never longer.</summary>
    public const int MaxPrBodyChars = 65_536;

    /// <summary>Plan outcomes the contract allows.</summary>
    public static readonly IReadOnlySet<string> PlanOutcomes =
        new HashSet<string>(StringComparer.Ordinal) { "planned", "not_a_code_problem", "insufficient_context", "failed" };

    public static readonly IReadOnlySet<string> ImplementOutcomes = new HashSet<string>(StringComparer.Ordinal)
    {
        "pr_opened", "already_exists", "no_changes", "build_failed", "tests_failed", "policy_diff", "failed",
    };

    /// <summary>
    /// The checks Hephaisto makes itself before believing a PR exists. The runner is trusted to
    /// report, not to decide: a PR on another repository, from another branch, or on a red build is
    /// refused however confidently it is described.
    /// </summary>
    public static string? CheckImplementPostConditions(
        CodeFixImplementResult result,
        string assignedBranch,
        string repositoryUrl,
        IReadOnlyCollection<string> allowedHosts,
        bool requireGreenBuild,
        bool requireTests = true)
    {
        if (!ImplementOutcomes.Contains(result.Outcome))
            return $"unknown outcome '{result.Outcome}'";

        if (result.Outcome is not ("pr_opened" or "already_exists"))
            return null;

        if (!string.Equals(result.Branch, assignedBranch, StringComparison.Ordinal))
            return $"the PR is from '{result.Branch}', not the assigned branch '{assignedBranch}'";

        if (!Uri.TryCreate(result.PrUrl, UriKind.Absolute, out var pr))
            return "the PR URL is not an absolute URL";

        if (!allowedHosts.Contains(pr.Host, StringComparer.OrdinalIgnoreCase))
            return $"the PR is on host '{pr.Host}', which is not allowed";

        if (RepositoryPath(repositoryUrl) is not { } repo
            || !pr.AbsolutePath.StartsWith(repo + "/pull/", StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(repositoryUrl, UriKind.Absolute, out var repoUri)
            || !string.Equals(repoUri.Host, pr.Host, StringComparison.OrdinalIgnoreCase))
        {
            return $"the PR '{result.PrUrl}' is not on the mapped repository '{repositoryUrl}'";
        }

        // Tests are required only when the approved plan claimed a test-level verification. Most
        // service repositories have no test project at all; the runner then reports
        // tests_passed=false because nothing ran, and demanding it would refuse every PR from
        // them. Those PRs carry a literal "Verification weak" heading instead - the honest place
        // for that fact - and the build is still required either way.
        if (requireGreenBuild && result.Outcome == "pr_opened" && !result.BuildPassed)
            return "a PR was opened on a build that was not green";

        if (requireGreenBuild && requireTests && result.Outcome == "pr_opened" && !result.TestsPassed)
            return "a PR was opened on a test run that was not green, for a plan that promised tests";

        return null;
    }

    /// <summary><c>/owner/repo</c> of a repository URL, without <c>.git</c>.</summary>
    public static string? RepositoryPath(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;

        var path = uri.AbsolutePath.TrimEnd('/');

        return path.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? path[..^4] : path;
    }
}
