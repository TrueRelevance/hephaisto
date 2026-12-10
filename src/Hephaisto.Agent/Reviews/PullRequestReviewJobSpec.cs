using k8s.Models;
using Hephaisto.Agent.CodeFix;
using Hephaisto.Agent.GitHub;

namespace Hephaisto.Agent.Reviews;

/// <summary>
/// The pull request review Job (v0.16.0): the coder's hardened pod, told to review one pull
/// request at its head. <c>prepare</c> holds <c>GITHUB_TOKEN</c> and clones dev-context and the
/// repository, fully - the <c>coder</c> container holds the model's credential and nothing else,
/// so every blob it reads must already be there.
/// </summary>
public static class PullRequestReviewJobSpec
{
    public const string ReviewLabel = "hephaisto.dev/pr-review";

    /// <summary>The pull request, <c>owner/repo#n</c>. An annotation: a label value cannot hold a slash or a hash.</summary>
    public const string PullRequestAnnotation = "hephaisto.dev/pull-request";

    /// <summary>A full clone of a service repository, its diff and the checkout.</summary>
    public const string WorkspaceSize = "4Gi";

    public static readonly IReadOnlyList<string> PrepareSecretKeys = ["GITHUB_TOKEN"];

    /// <summary><c>prreview-&lt;id12&gt;</c>.</summary>
    public static string JobName(Guid attemptId) => $"prreview-{CodeFixJobSpec.Id12(attemptId)}";

    public static string ConfigMapName(Guid attemptId) => JobName(attemptId) + "-req";

    public static V1Job Job(Guid attemptId, string pullRequest, GitHubPullRequestReviewOptions review, CodeFixOptions o, string? model = null)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(o);

        var env = new List<V1EnvVar>
        {
            new() { Name = "CODEFIX_REQUEST", Value = "/work/in/request.json" },
            new() { Name = "CODEFIX_SDK", Value = string.IsNullOrWhiteSpace(o.Sdk) ? "real" : o.Sdk },
        };

        env.AddRange(CodeFixJobSpec.ProxyEnv(o.EgressProxyUrl, noProxy: []));

        var job = CodeFixJobSpec.Hardened(
            new CodeFixJobSpec.JobShape(
                JobName(attemptId),
                ConfigMapName(attemptId),
                Labels(attemptId),
                env,
                [
                    new CodeFixJobSpec.ContainerShape(CodeFixJobSpec.PrepareContainerName, "prepare", PrepareSecretKeys, []),
                    new CodeFixJobSpec.ContainerShape(
                        CodeFixJobSpec.ContainerName, "coder", CodeFixJobSpec.CoderKeysFor(o.Sdk), CodeFixJobSpec.CoderEnv(string.IsNullOrWhiteSpace(model) ? o.Model : model)),
                ],
                review.Deadline,
                WorkspaceSize,
                NugetCacheClaim: null),
            o);

        job.Metadata.Annotations ??= new Dictionary<string, string>();
        job.Metadata.Annotations[PullRequestAnnotation] = pullRequest;

        return job;
    }

    public static V1ConfigMap RequestConfigMap(Guid attemptId, CodeFixOptions o, string requestJson, V1Job owner) =>
        CodeFixJobSpec.RequestConfigMap(ConfigMapName(attemptId), Labels(attemptId), o.Namespace, requestJson, owner);

    public static Dictionary<string, string> Labels(Guid attemptId) => new()
    {
        ["app.kubernetes.io/name"] = CodeFixJobSpec.AppLabel,
        ["app.kubernetes.io/managed-by"] = "hephaisto",
        [CodeFixJobSpec.AttemptLabel] = attemptId.ToString(),
        [ReviewLabel] = attemptId.ToString(),
        [CodeFixJobSpec.PhaseLabel] = "pr-review",
    };
}
