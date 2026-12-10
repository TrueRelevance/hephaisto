namespace Hephaisto.Agent.GitHub;

/// <summary>
/// GitHub's webhook (#250): a delivery tells the readers that poll GitHub to look now, so the
/// console follows GitHub within seconds instead of within a poll interval. It carries no state
/// of its own - the payload names what moved, and the reader then asks GitHub as it always does -
/// and the polls stay, as the fallback for a delivery that never comes.
/// </summary>
/// <remarks>
/// It answers on <see cref="Port"/> and only there, and nothing else answers on that port, so a
/// public route to the port reaches the one route and no more: the console, the API and the
/// other webhooks stay behind whatever guards them.
/// </remarks>
public sealed class GitHubWebhookOptions
{
    /// <summary>The route GitHub posts to. Fixed: an ingress names it, and it names nothing else.</summary>
    public const string Route = "/github/webhook";

    /// <summary>The shortest secret accepted. GitHub signs with any length; a guessable one is no signature.</summary>
    public const int MinimumSecretLength = 20;

    public bool Enabled { get; set; }

    /// <summary>The port the route answers on, and the only route that port answers.</summary>
    public int Port { get; set; } = 8086;

    /// <summary>
    /// The webhook's secret, from the environment variable <c>GitHub__Webhook__Secret</c>, which the
    /// chart fills from the Secret <c>secrets.githubWebhook</c> names. Every delivery is checked
    /// against it (<c>X-Hub-Signature-256</c>); one that does not match is refused.
    /// </summary>
    public string Secret { get; set; } = string.Empty;

    /// <summary>
    /// The least time between two reads a delivery starts, per reader. A burst of deliveries - a
    /// push, its checks, a review and its comments - is one read, made once the burst is this old.
    /// The planner's board is many paged GraphQL calls, so this is also what bounds their cost.
    /// </summary>
    public TimeSpan MinGap { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The largest body read. GitHub caps payloads at 25 MB; the deliveries woken on are far smaller.</summary>
    public int MaxBodyBytes { get; set; } = 5 * 1024 * 1024;

    public IReadOnlyList<string> Problems(int mainPort = 8080)
    {
        if (!Enabled)
        {
            return [];
        }

        var problems = new List<string>();

        if (string.IsNullOrWhiteSpace(Secret) || Secret.Trim().Length < MinimumSecretLength)
        {
            problems.Add(
                $"GitHub:Webhook:Enabled needs GitHub:Webhook:Secret of at least {MinimumSecretLength} characters, from the Secret "
                + "secrets.githubWebhook names (key GITHUB_WEBHOOK_SECRET): without it nothing a delivery says can be believed.");
        }

        if (Port is <= 0 or > 65535 || Port == mainPort)
        {
            problems.Add($"GitHub:Webhook:Port {Port} is refused: the webhook needs a port of its own, not the console's.");
        }

        if (MinGap < TimeSpan.Zero)
        {
            problems.Add("GitHub:Webhook:MinGap must not be negative.");
        }

        if (MaxBodyBytes <= 0)
        {
            problems.Add("GitHub:Webhook:MaxBodyBytes must be positive.");
        }

        return problems;
    }
}
