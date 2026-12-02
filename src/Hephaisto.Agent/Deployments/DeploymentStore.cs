using System.Collections.Concurrent;
using System.Text.Json;
using Hephaisto.Agent.Persistence;
using Hephaisto.Core.Planning;
using Microsoft.EntityFrameworkCore;

namespace Hephaisto.Agent.Deployments;

/// <summary>
/// A followed commit as it is kept (v0.16.0-rc9): everything the tracker needs to go on after a
/// restart - its stage, its times, which checks were asked, and the issues it is for by reference.
/// </summary>
public sealed record FollowedState(
    string Repository,
    string Sha,
    DateTimeOffset FirstAt,
    IReadOnlyList<DeploymentStep> Steps,
    IReadOnlyList<string> Pending,
    IReadOnlyList<BoardPullRequest> PullRequests,
    IReadOnlyList<string> Issues,
    int Resolves,
    string? Pods,
    DateTimeOffset? RolledOutAt,
    DateTimeOffset? StartupAskedAt,
    DateTimeOffset? SettledAskedAt,
    DateTimeOffset? FinishedAt,
    string? Problem)
{
    public string Key => $"{Repository}@{Sha}";

    /// <summary>How it is written: the row's jsonb, and the in-memory store's copy, so the tests read what Postgres would.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string Write() => JsonSerializer.Serialize(this, Json);

    public static FollowedState? Read(string json) => JsonSerializer.Deserialize<FollowedState>(json, Json);
}

/// <summary>Where the tracker keeps the commits it follows. Behind an interface so a restart is tested without a database.</summary>
public interface IDeploymentStore
{
    /// <summary>The commits still followed or finished since <paramref name="since"/>; older finished ones are deleted.</summary>
    Task<IReadOnlyList<FollowedState>> LoadAsync(DateTimeOffset since, CancellationToken ct);

    /// <summary>Writes each commit's state, replacing the one kept.</summary>
    Task SaveAsync(IReadOnlyCollection<FollowedState> states, DateTimeOffset now, CancellationToken ct);

    /// <summary>Forgets commits that are no longer followed: <c>owner/repo@sha</c>.</summary>
    Task DeleteAsync(IReadOnlyCollection<string> keys, CancellationToken ct);
}

/// <summary>The commits in Postgres: one row each, its state as jsonb.</summary>
public sealed class EfDeploymentStore(IServiceScopeFactory scopes) : IDeploymentStore
{
    public async Task<IReadOnlyList<FollowedState>> LoadAsync(DateTimeOffset since, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HephaistoDbContext>();

        await db.FollowedDeployments.Where(r => r.FinishedAt != null && r.FinishedAt < since).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        var rows = await db.FollowedDeployments.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);

        return [.. rows.Select(r => FollowedState.Read(r.State)).OfType<FollowedState>()];
    }

    public async Task SaveAsync(IReadOnlyCollection<FollowedState> states, DateTimeOffset now, CancellationToken ct)
    {
        if (states.Count == 0)
        {
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HephaistoDbContext>();
        var keys = states.Select(s => s.Key).ToList();
        var kept = await db.FollowedDeployments.Where(r => keys.Contains(r.Key)).ToDictionaryAsync(r => r.Key, ct).ConfigureAwait(false);

        foreach (var s in states)
        {
            if (!kept.TryGetValue(s.Key, out var row))
            {
                row = new FollowedDeploymentRow { Key = s.Key, Repository = s.Repository, Sha = s.Sha, FirstAt = s.FirstAt };
                db.FollowedDeployments.Add(row);
            }

            row.FinishedAt = s.FinishedAt;
            row.UpdatedAt = now;
            row.State = s.Write();
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        if (keys.Count == 0)
        {
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HephaistoDbContext>();
        var list = keys.ToList();

        await db.FollowedDeployments.Where(r => list.Contains(r.Key)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>The commits in memory: the tests' store, and a restart's stand-in where both trackers share one.</summary>
public sealed class InMemoryDeploymentStore : IDeploymentStore
{
    private readonly ConcurrentDictionary<string, string> rows = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<FollowedState> Rows => [.. rows.Values.Select(FollowedState.Read).OfType<FollowedState>()];

    public Task<IReadOnlyList<FollowedState>> LoadAsync(DateTimeOffset since, CancellationToken ct)
    {
        foreach (var (key, json) in rows)
        {
            if (FollowedState.Read(json) is { FinishedAt: { } done } && done < since)
            {
                rows.TryRemove(key, out _);
            }
        }

        return Task.FromResult<IReadOnlyList<FollowedState>>([.. Rows]);
    }

    public Task SaveAsync(IReadOnlyCollection<FollowedState> states, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var s in states)
        {
            rows[s.Key] = s.Write();
        }

        return Task.CompletedTask;
    }

    public Task DeleteAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        foreach (var key in keys)
        {
            rows.TryRemove(key, out _);
        }

        return Task.CompletedTask;
    }
}
