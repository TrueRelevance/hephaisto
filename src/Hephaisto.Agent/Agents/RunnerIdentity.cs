using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Hephaisto.Agent.GitHub;
using Hephaisto.Core.Abstractions;

namespace Hephaisto.Agent.Agents;

/// <summary>
/// Who a runner is (v0.16.0): the GitHub account its bearer token belongs to, asked of GitHub
/// (<c>GET /user</c>), and accepted only when that login is in <see cref="GitHubAgentOptions.Logins"/>.
/// </summary>
/// <remarks>
/// <para>
/// A runner lives on a developer machine and already holds that developer's GitHub token for its
/// <c>gh</c> calls, so it needs no credential made for Hephaisto - and Hephaisto needs no Secret
/// for it. The token is never kept: only its SHA-256 and the login it answered, for
/// <see cref="CacheFor"/>, so a runner's pass is not a request to GitHub each time.
/// </para>
/// <para>
/// A refusal is cached too, for a shorter time: a wrong token must not turn every request into a
/// request to GitHub.
/// </para>
/// </remarks>
public sealed class RunnerIdentity(
    IHttpClientFactory http,
    IOptionsMonitor<GitHubOptions> github,
    IClock clock,
    ILogger<RunnerIdentity> logger)
{
    public const string HttpClientName = "runner-identity";

    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan RefusalCacheFor = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, (string? Login, DateTimeOffset Until)> cache = new(StringComparer.Ordinal);

    /// <summary>The allowed login the token belongs to, or null.</summary>
    public async Task<string?> LoginAsync(string? authorization, CancellationToken ct)
    {
        const string scheme = "Bearer ";

        if (authorization is null || !authorization.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = authorization[scheme.Length..].Trim();

        if (token.Length < 20)
        {
            return null;
        }

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        var now = clock.UtcNow;

        if (!cache.TryGetValue(key, out var known) || known.Until <= now)
        {
            var login = await AskGitHubAsync(token, ct).ConfigureAwait(false);
            known = (login, now + (login is null ? RefusalCacheFor : CacheFor));
            cache[key] = known;

            // A cache keyed by what anybody sends is bounded, or it is a way to fill memory.
            if (cache.Count > 1000)
            {
                foreach (var stale in cache.Where(p => p.Value.Until <= now).Select(p => p.Key).ToList())
                {
                    cache.TryRemove(stale, out _);
                }
            }
        }

        return known.Login is { } l && github.CurrentValue.Agents.Logins.Contains(l, StringComparer.OrdinalIgnoreCase) ? l : null;
    }

    private async Task<string?> AskGitHubAsync(string token, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(github.CurrentValue.ApiBase(), "user"));
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.UserAgent.ParseAdd("hephaisto");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await http.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogInformation("A runner's token was refused by GitHub: HTTP {Status}.", (int)response.StatusCode);
                return null;
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return doc.RootElement.TryGetProperty("login", out var login) ? login.GetString() : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "A runner's token could not be checked with GitHub.");
            return null;
        }
    }
}
