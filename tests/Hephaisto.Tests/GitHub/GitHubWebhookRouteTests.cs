using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Hephaisto.Agent.GitHub;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hephaisto.Tests.GitHub;

/// <summary>
/// GitHub's webhook as GitHub reaches it (#250): real Kestrel on two ports, the port guard and the
/// route. What only a running pipeline shows - that the route is nowhere but its port and its port
/// has nothing else, that only a signed delivery wakes a reader, and that a redelivery wakes nothing.
/// </summary>
public sealed class GitHubWebhookRouteTests : IAsyncLifetime
{
    private const string Secret = "a-webhook-secret-a-webhook-secret-01";

    private WebApplication? app;
    private HttpClient? http;
    private int hookPort;
    private int consolePort;

    private GitHubWakeups Wakeups => app!.Services.GetRequiredService<GitHubWakeups>();

    public async ValueTask InitializeAsync()
    {
        hookPort = FreePort();
        consolePort = FreePort();

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{hookPort}", $"http://127.0.0.1:{consolePort}");

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GitHub:Enabled"] = "true",
            ["GitHub:Webhook:Enabled"] = "true",
            ["GitHub:Webhook:Port"] = hookPort.ToString(CultureInfo.InvariantCulture),
            ["GitHub:Webhook:Secret"] = Secret,
            ["GitHub:Webhook:MaxBodyBytes"] = "1024",
        });

        builder.Services.AddMetrics();
        builder.Services.AddOptions<GitHubOptions>().Bind(builder.Configuration.GetSection(GitHubOptions.SectionName));
        builder.Services.AddSingleton<GitHubWakeups>();
        builder.Services.AddSingleton<GitHubWebhookHandler>();

        app = builder.Build();
        app.UseGitHubWebhookPort();
        app.MapGet("/api/incidents", () => Results.Ok("the console"));
        app.MapPost("/webhooks/alertmanager", () => Results.Ok("alertmanager"));
        app.MapGitHubWebhook();

        await app.StartAsync();
        http = new HttpClient();
    }

    public async ValueTask DisposeAsync()
    {
        http?.Dispose();

        if (app is not null)
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_signed_delivery_wakes_the_readers_of_its_event_and_no_other()
    {
        var response = await Deliver("issues", """{"action":"edited"}""");

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        Wakeups.IsDue(GitHubReader.Board).Should().BeTrue();
        Wakeups.IsDue(GitHubReader.Issues).Should().BeTrue();
        Wakeups.IsDue(GitHubReader.PullRequests).Should().BeFalse();
        Wakeups.IsDue(GitHubReader.Deployments).Should().BeFalse();
    }

    [Fact]
    public async Task A_missing_or_wrong_signature_is_refused_and_wakes_nothing()
    {
        var missing = await Deliver("pull_request", "{}", signature: null);
        var wrong = await Deliver("pull_request", "{}", signature: Sign("{}", "another-secret-another-secret-0000"));
        var garbage = await Deliver("pull_request", "{}", signature: "sha256=not-hex");
        var sha1 = await Deliver("pull_request", "{}", signature: "sha1=" + Convert.ToHexStringLower(HMACSHA1.HashData(Encoding.UTF8.GetBytes(Secret), "{}"u8.ToArray())));

        foreach (var response in new[] { missing, wrong, garbage, sha1 })
        {
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        Wakeups.IsDue(GitHubReader.PullRequests).Should().BeFalse();
        Wakeups.IsDue(GitHubReader.Board).Should().BeFalse();
    }

    [Fact]
    public async Task A_body_changed_after_signing_is_refused()
    {
        var response = await Deliver("push", """{"ref":"refs/heads/main!"}""", signature: Sign("""{"ref":"refs/heads/main"}""", Secret));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        Wakeups.IsDue(GitHubReader.Deployments).Should().BeFalse();
    }

    [Fact]
    public async Task A_redelivery_wakes_nothing_a_second_time()
    {
        var delivery = Guid.NewGuid().ToString();

        (await Deliver("workflow_run", "{}", delivery: delivery)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        Wakeups.IsDue(GitHubReader.Deployments).Should().BeTrue();

        // The reader read; the same delivery again asks for nothing more.
        await Wakeups.DelayAsync(GitHubReader.Deployments, TimeSpan.Zero, TestContext.Current.CancellationToken);
        (await Deliver("workflow_run", "{}", delivery: delivery)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        Wakeups.IsDue(GitHubReader.Deployments).Should().BeFalse();
    }

    [Fact]
    public async Task A_ping_is_answered_and_an_event_it_does_not_wake_on_is_accepted()
    {
        var ping = await Deliver("ping", """{"zen":"Keep it logically awesome."}""");
        ping.StatusCode.Should().Be(HttpStatusCode.OK);

        var star = await Deliver("star", "{}");
        star.StatusCode.Should().Be(HttpStatusCode.Accepted, "GitHub would otherwise mark the hook as failing");

        foreach (var reader in Enum.GetValues<GitHubReader>())
        {
            Wakeups.IsDue(reader).Should().BeFalse();
        }
    }

    [Fact]
    public async Task A_body_over_the_limit_is_refused_before_its_signature_is_checked()
    {
        var big = "{\"x\":\"" + new string('a', 2048) + "\"}";

        (await Deliver("issues", big)).StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        Wakeups.IsDue(GitHubReader.Board).Should().BeFalse();
    }

    [Fact]
    public async Task The_route_answers_on_its_port_only_and_its_port_answers_nothing_else()
    {
        // The route on the console's port: not there.
        (await Deliver("issues", "{}", port: consolePort)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // The console and the other webhook on the webhook's port: not there.
        var ct = TestContext.Current.CancellationToken;
        (await http!.GetAsync(Url(hookPort, "/api/incidents"), ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await http.PostAsync(Url(hookPort, "/webhooks/alertmanager"), new StringContent("{}"), ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await http.GetAsync(Url(hookPort, GitHubWebhookOptions.Route), ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // And both still answer where they belong.
        (await http.GetAsync(Url(consolePort, "/api/incidents"), ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Deliver("issues", "{}")).StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Theory]
    [InlineData("issues", new[] { GitHubReader.Board, GitHubReader.Issues })]
    [InlineData("issue_comment", new[] { GitHubReader.Board, GitHubReader.PullRequests })]
    [InlineData("projects_v2_item", new[] { GitHubReader.Board })]
    [InlineData("pull_request_review", new[] { GitHubReader.PullRequests, GitHubReader.Board })]
    [InlineData("workflow_run", new[] { GitHubReader.Deployments, GitHubReader.PullRequests })]
    [InlineData("check_run", new GitHubReader[0])]
    [InlineData(null, new GitHubReader[0])]
    public void Each_event_wakes_the_readers_it_concerns(string? @event, GitHubReader[] readers) =>
        GitHubWebhookHandler.Readers(@event).Should().BeEquivalentTo(readers);

    private async Task<HttpResponseMessage> Deliver(string @event, string body, string? signature = "", string? delivery = null, int? port = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Url(port ?? hookPort, GitHubWebhookOptions.Route))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

        request.Headers.Add("X-GitHub-Event", @event);
        request.Headers.Add("X-GitHub-Delivery", delivery ?? Guid.NewGuid().ToString());

        if (signature is not null)
        {
            request.Headers.Add("X-Hub-Signature-256", signature.Length == 0 ? Sign(body, Secret) : signature);
        }

        return await http!.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static string Sign(string body, string secret) =>
        "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));

    private static Uri Url(int port, string path) => new($"http://127.0.0.1:{port}{path}");

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
