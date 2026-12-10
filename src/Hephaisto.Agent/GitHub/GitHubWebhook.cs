using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using Hephaisto.Core.Telemetry;
using Microsoft.Extensions.Options;

namespace Hephaisto.Agent.GitHub;

/// <summary>
/// GitHub's webhook (#250): <c>POST /github/webhook</c> on its own port. A delivery whose
/// signature matches the secret wakes the readers its event concerns; nothing else happens. The
/// payload is not read beyond its signature - which reader wakes is decided by the event's name
/// alone - so a delivery can make Hephaisto look at GitHub sooner, and can tell it nothing.
/// </summary>
public sealed class GitHubWebhookHandler
{
    private const int KeptDeliveries = 4096;

    private readonly IOptionsMonitor<GitHubOptions> options;
    private readonly GitHubWakeups wakeups;
    private readonly ILogger<GitHubWebhookHandler> logger;
    private readonly Counter<long> deliveries;
    private readonly Lock gate = new();
    private readonly HashSet<string> seen = new(StringComparer.Ordinal);
    private readonly Queue<string> order = new();

    public GitHubWebhookHandler(IOptionsMonitor<GitHubOptions> options, GitHubWakeups wakeups, IMeterFactory meters, ILogger<GitHubWebhookHandler> logger)
    {
        this.options = options;
        this.wakeups = wakeups;
        this.logger = logger;
        deliveries = meters.Create(HephaistoTelemetry.MeterName).CreateCounter<long>(HephaistoTelemetry.Metrics.GitHubWebhookDeliveries);
    }

    /// <summary>
    /// Which readers an event concerns. An event not listed wakes nothing: it is accepted, so
    /// GitHub does not mark the hook failing, and counted as <c>ignored</c>.
    /// </summary>
    public static IReadOnlyList<GitHubReader> Readers(string? @event) => @event switch
    {
        // An issue's title, state, labels, assignees; a comment moves its update time, which is
        // what the board's comment cache follows. A comment on a pull request is an issue comment too.
        "issues" => [GitHubReader.Board, GitHubReader.Issues],
        "issue_comment" => [GitHubReader.Board, GitHubReader.PullRequests],
        "sub_issues" => [GitHubReader.Board],
        "projects_v2_item" or "projects_v2" => [GitHubReader.Board],

        // A pull request's head, state and reviews; the board shows the pull requests of its issues.
        "pull_request" or "pull_request_review" or "pull_request_review_comment" or "pull_request_review_thread"
            => [GitHubReader.PullRequests, GitHubReader.Board],

        // CI and the rollout of what was merged. Not check_run: one per job, and check_suite says the same once.
        "push" or "workflow_run" or "check_suite" or "status" or "deployment" or "deployment_status"
            => [GitHubReader.Deployments, GitHubReader.PullRequests],

        _ => [],
    };

    /// <summary>The event label of the metric: a closed set.</summary>
    internal static string EventLabel(string? @event) =>
        @event is "ping" || Readers(@event).Count > 0 ? @event! : "other";

    public async Task<IResult> HandleAsync(HttpContext http, CancellationToken ct)
    {
        var o = options.CurrentValue.Webhook;
        var @event = http.Request.Headers["X-GitHub-Event"].ToString();
        var label = EventLabel(@event);

        if (http.Request.ContentLength > o.MaxBodyBytes)
        {
            Count(label, "too_large");
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var body = await ReadAsync(http.Request.Body, o.MaxBodyBytes, ct).ConfigureAwait(false);

        if (body is null)
        {
            Count(label, "too_large");
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        if (!Signed(body, http.Request.Headers["X-Hub-Signature-256"].ToString(), o.Secret))
        {
            // Debug, not a warning: the route is public, and a stranger's requests must not fill the log.
            Count(label, "bad_signature");
            logger.LogDebug("A GitHub webhook delivery with a missing or wrong signature was refused.");
            return Results.Unauthorized();
        }

        if (@event == "ping")
        {
            Count(label, "ignored");
            logger.LogInformation("GitHub pinged the webhook (delivery {Delivery}).", http.Request.Headers["X-GitHub-Delivery"].ToString());
            return Results.Ok("pong");
        }

        // A delivery GitHub redelivers, or one replayed: the read it asked for is done or due.
        if (!FirstTime(http.Request.Headers["X-GitHub-Delivery"].ToString()))
        {
            Count(label, "duplicate");
            return Results.Accepted();
        }

        var readers = Readers(@event);

        foreach (var reader in readers)
        {
            wakeups.Wake(reader);
        }

        Count(label, readers.Count > 0 ? "woke" : "ignored");
        logger.LogDebug("GitHub {Event} woke {Readers}.", label, readers.Count > 0 ? string.Join(", ", readers) : "nothing");
        return Results.Accepted();
    }

    /// <summary>Whether <paramref name="header"/> is <c>sha256=</c> and the hex HMAC-SHA256 of the body under <paramref name="secret"/>.</summary>
    public static bool Signed(byte[] body, string? header, string secret)
    {
        const string Prefix = "sha256=";

        if (string.IsNullOrWhiteSpace(secret) || header is null || !header.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        byte[] presented;

        try
        {
            presented = Convert.FromHexString(header.AsSpan(Prefix.Length));
        }
        catch (FormatException)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret.Trim()), body);
        return presented.Length == expected.Length && CryptographicOperations.FixedTimeEquals(presented, expected);
    }

    private bool FirstTime(string delivery)
    {
        if (string.IsNullOrEmpty(delivery))
        {
            return true;
        }

        lock (gate)
        {
            if (!seen.Add(delivery))
            {
                return false;
            }

            order.Enqueue(delivery);

            if (order.Count > KeptDeliveries)
            {
                seen.Remove(order.Dequeue());
            }

            return true;
        }
    }

    private static async Task<byte[]?> ReadAsync(Stream body, int max, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;

        while ((read = await body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > max)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private void Count(string @event, string outcome) =>
        deliveries.Add(1, new KeyValuePair<string, object?>("event", @event), new KeyValuePair<string, object?>("outcome", outcome));
}

public static class GitHubWebhookExtensions
{
    /// <summary>
    /// On the webhook's port, answer the one route and nothing else; the route answers on no other
    /// port. Before anything else in the pipeline, so nothing can be reached around it.
    /// </summary>
    public static WebApplication UseGitHubWebhookPort(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var github = app.Services.GetRequiredService<IOptions<GitHubOptions>>().Value;

        if (!github.Enabled || !github.Webhook.Enabled)
        {
            return app;
        }

        var port = github.Webhook.Port;

        app.Use(async (context, next) =>
        {
            var onPort = context.Connection.LocalPort == port;
            var toRoute = context.Request.Path.Equals(GitHubWebhookOptions.Route, StringComparison.Ordinal);

            if (onPort != toRoute || (onPort && !HttpMethods.IsPost(context.Request.Method)))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await next(context).ConfigureAwait(false);
        });

        return app;
    }

    /// <summary>The route, outside sign-in - GitHub cannot sign in; its signature is the credential. Only when enabled.</summary>
    public static IEndpointRouteBuilder MapGitHubWebhook(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var github = app.ServiceProvider.GetRequiredService<IOptions<GitHubOptions>>().Value;

        if (!github.Enabled || !github.Webhook.Enabled)
        {
            return app;
        }

        app.MapPost(GitHubWebhookOptions.Route, (HttpContext http, GitHubWebhookHandler handler, CancellationToken ct) => handler.HandleAsync(http, ct))
            .WithName("GitHubWebhook")
            .AllowAnonymous()
            .DisableAntiforgery();

        app.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(GitHubWebhookExtensions)).LogInformation(
            "GitHub's webhook is on: {Route} on port {Port}; a delivery makes the readers look no sooner than {MinGap} after their last read.",
            GitHubWebhookOptions.Route,
            github.Webhook.Port,
            github.Webhook.MinGap);

        return app;
    }
}
