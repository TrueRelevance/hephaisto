namespace Hephaisto.Agent.Persistence;

/// <summary>
/// One commit the deployment tracker follows (v0.16.0-rc9): a row, so that a restart - the
/// rollout of Hephaisto itself - resumes the checks it was waiting for instead of forgetting them.
/// </summary>
/// <remarks>
/// The state is one jsonb document (<see cref="Deployments.FollowedState"/>): only the tracker
/// reads it, and only whole. The columns beside it are for the load and the prune.
/// </remarks>
public sealed class FollowedDeploymentRow
{
    /// <summary><c>owner/repo@sha</c>.</summary>
    public string Key { get; set; } = string.Empty;

    public string Repository { get; set; } = string.Empty;

    public string Sha { get; set; } = string.Empty;

    public DateTimeOffset FirstAt { get; set; }

    /// <summary>Null while it is followed; a finished commit stays on the page a week, then its row goes.</summary>
    public DateTimeOffset? FinishedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public string State { get; set; } = "{}";
}
