using System.Text;

namespace Hephaisto.Agent.GitHub;

/// <summary>
/// Following a merge into production (#322, v0.16.0-rc4): the CI tells Hephaisto what it did -
/// <c>POST /webhooks/deployments</c> on the webhook port, <c>build</c>, <c>failed</c> or
/// <c>promoted</c> for a commit - and Hephaisto finds the merged pull request and its issue on the
/// board, writes each stage on the issue's activity comment, watches the rollout in the metrics
/// (every running container of the image on the commit), and then has the coding agent on the
/// developer machine verify the new version in two read-only checks: a startup check right after
/// the rollout, and a settled check after the service's settle time.
/// </summary>
public sealed class GitHubDeploymentOptions
{
    public bool Enabled { get; set; }

    /// <summary>
    /// The image name the commit runs as, without registry and tag: <c>{repo}</c> is the
    /// repository's name in lower case (TrueRelevance/CaitCsvExporter runs as
    /// <c>…/caitcsvexporter:&lt;sha&gt;</c>, the CI's tag is the commit).
    /// </summary>
    public string Image { get; set; } = "{repo}";

    /// <summary>
    /// The uid of the service's Grafana dashboard, the checks' source of what to look at:
    /// <c>{service}</c> is the repository's name without a leading <c>Cait</c>, in kebab case
    /// (CaitCsvExporter: <c>tr-svc-csv-exporter</c>). A service whose dashboard is named
    /// otherwise sets its own in <see cref="Services"/>.
    /// </summary>
    public string Dashboard { get; set; } = "tr-svc-{service}";

    /// <summary>The Prometheus datasource the rollout is read from; empty: the environment card's <c>prometheus</c>.</summary>
    public string? DatasourceUid { get; set; }

    /// <summary>How often a commit that is not rolled out yet is looked at.</summary>
    public TimeSpan CheckEvery { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// A commit the CI said it was building and then said nothing more about is looked for in the
    /// metrics after this long anyway: a lost <c>promoted</c> does not leave it unfollowed.
    /// </summary>
    public TimeSpan PromotedWithin { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Time after the rollout before the startup check: the first minutes of logs, and the first unit of work.</summary>
    public TimeSpan StartupAfter { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Time after the rollout before the settled check, for a service <see cref="Services"/> does
    /// not name: minutes suit a request service; an exporter sets a full upload cycle of its own.
    /// </summary>
    public TimeSpan SettleFor { get; set; } = TimeSpan.FromMinutes(20);

    /// <summary>A commit that is not rolled out this long after its first event is given up on, and the issue says so.</summary>
    public TimeSpan GiveUpAfter { get; set; } = TimeSpan.FromHours(6);

    /// <summary>
    /// Have the coding agent (<see cref="GitHubAgentOptions"/>) verify the new version after the
    /// rollout: a message for the agent on the issue per check, which the runner hands to the
    /// issue's session or starts one with. Off: Hephaisto only follows and records.
    /// </summary>
    public bool Verify { get; set; } = true;

    /// <summary>
    /// The label a rolled-out issue carries until its settled check found that it works: the
    /// agent takes it off then. Empty: no label.
    /// </summary>
    public string VerifyLabel { get; set; } = "not verified";

    /// <summary>What differs per service: its dashboard, its settle time, checks of its own.</summary>
    public List<GitHubDeploymentServiceOptions> Services { get; set; } = [];

    /// <summary>The entry of <paramref name="repository"/>, or null.</summary>
    public GitHubDeploymentServiceOptions? ServiceOf(string repository) =>
        Services.FirstOrDefault(s => string.Equals(s.Repository?.Trim(), repository, StringComparison.OrdinalIgnoreCase));

    /// <summary>The dashboard uid of <paramref name="repository"/>'s service.</summary>
    public string DashboardOf(string repository) =>
        ServiceOf(repository)?.Dashboard is { Length: > 0 } own
            ? own.Trim()
            : (string.IsNullOrWhiteSpace(Dashboard) ? "tr-svc-{service}" : Dashboard.Trim()).Replace("{service}", ServiceSlug(repository), StringComparison.Ordinal);

    /// <summary>The settled check's wait for <paramref name="repository"/>.</summary>
    public TimeSpan SettleForOf(string repository) => ServiceOf(repository)?.SettleFor ?? SettleFor;

    /// <summary>CaitCsvExporter: <c>csv-exporter</c>. The repository's name without a leading <c>Cait</c>, in kebab case.</summary>
    public static string ServiceSlug(string repository)
    {
        var name = repository[(repository.IndexOf('/', StringComparison.Ordinal) + 1)..];

        if (name.Length > 4 && name.StartsWith("Cait", StringComparison.Ordinal) && char.IsUpper(name[4]))
        {
            name = name[4..];
        }

        var slug = new StringBuilder();

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];

            if (char.IsUpper(c) && i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]) && char.IsUpper(name[i - 1]))))
            {
                slug.Append('-');
            }

            slug.Append(c is '_' or '.' ? '-' : char.ToLowerInvariant(c));
        }

        return slug.ToString();
    }
}

/// <summary>One service's own settings for following its deployments (#322).</summary>
public sealed class GitHubDeploymentServiceOptions
{
    /// <summary><c>owner/repo</c> of the service.</summary>
    public string? Repository { get; set; }

    /// <summary>Its Grafana dashboard's uid; empty: <see cref="GitHubDeploymentOptions.Dashboard"/>.</summary>
    public string? Dashboard { get; set; }

    /// <summary>Its settled check's wait; empty: <see cref="GitHubDeploymentOptions.SettleFor"/>. CaitCsvExporter's prex upload: 45 minutes.</summary>
    public TimeSpan? SettleFor { get; set; }

    /// <summary>What else its checks look at, in the owner's words: handed to the agent as they are.</summary>
    public List<string> Checks { get; set; } = [];
}
