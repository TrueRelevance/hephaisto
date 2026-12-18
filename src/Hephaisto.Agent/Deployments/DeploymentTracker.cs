using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Hephaisto.Agent.Components;
using Hephaisto.Agent.GitHub;
using Hephaisto.Agent.Health;
using Hephaisto.Agent.Investigations;
using Hephaisto.Agent.Llm;
using Hephaisto.Agent.Planner;
using Hephaisto.Core.Abstractions;
using Hephaisto.Core.Planning;

namespace Hephaisto.Agent.Deployments;

/// <summary>What a CI says about a commit (#322): <c>POST /webhooks/deployments</c>.</summary>
/// <param name="Stage"><c>build</c> (started), <c>failed</c> or <c>promoted</c> (the image is in the deploy repository).</param>
/// <param name="Url">The CI run, for a person to follow.</param>
/// <param name="Step">Where a failed run failed.</param>
/// <param name="DeployCommit">The deploy repository's commit of a promote.</param>
public sealed record DeploymentEvent(string? Repository, string? Sha, string? Stage, string? Url, DateTimeOffset? At, string? Step = null, string? DeployCommit = null);

/// <summary>One stage of a commit, as the CI said it, or as Hephaisto saw it.</summary>
public sealed record DeploymentStep(string Stage, DateTimeOffset At, string? Url, string? Detail);

/// <summary>Where a commit stands, for the console.</summary>
/// <param name="State">
/// <c>building</c>, <c>failed</c>, <c>promoted</c>, <c>rolling out</c>, <c>rolled out</c>,
/// <c>startup check asked</c>, <c>settled check asked</c>, <c>done</c> or <c>given up</c>.
/// </param>
/// <param name="Issues">The board issues its merged pull request is for: <c>owner/repo#n</c>.</param>
/// <param name="Pods">The rollout as last read: pods on the commit, of all pods of the image.</param>
/// <param name="Checks">When the checks come after the rollout (rc9); null when none will be asked: checks off, or no issue to ask them for.</param>
public sealed record DeploymentView(
    string Repository,
    string Sha,
    string State,
    IReadOnlyList<DeploymentStep> Steps,
    IReadOnlyList<BoardPullRequest> PullRequests,
    IReadOnlyList<string> Issues,
    string? Pods,
    DateTimeOffset? RolledOutAt,
    DateTimeOffset? StartupAskedAt,
    DateTimeOffset? SettledAskedAt,
    string? Problem,
    DeploymentChecks? Checks = null)
{
    public string Short => Sha[..Math.Min(7, Sha.Length)];

    /// <summary>When the startup check is asked: the rollout plus <see cref="DeploymentChecks.StartupAfter"/>.</summary>
    public DateTimeOffset? StartupDueAt => RolledOutAt is { } at && Checks is { } c ? at + c.StartupAfter : null;

    /// <summary>When the settled check is asked: the rollout plus the service's settle time.</summary>
    public DateTimeOffset? SettledDueAt => RolledOutAt is { } at && Checks is { } c ? at + c.SettleFor : null;
}

/// <summary>The waits of a commit's checks (rc9), from <see cref="GitHubDeploymentOptions"/>.</summary>
/// <param name="StartupAfter">The startup check is asked this long after the rollout.</param>
/// <param name="SettleFor">The settled check is asked this long after the rollout: the service's own settle time, or the default.</param>
/// <param name="Grace">A check this long past its time and not asked is overdue: the tracker asks on its next pass, not on the second.</param>
public sealed record DeploymentChecks(TimeSpan StartupAfter, TimeSpan SettleFor, TimeSpan Grace);

/// <summary>
/// Following a merge into production (#322, v0.16.0-rc4). The CI tells it what it did; it finds
/// the merged pull request and the board issue it is for, writes every stage on the issue's
/// activity comment, reads the rollout from the metrics, and once every pod runs the commit asks
/// the coding agent on the developer machine for two read-only checks of the new version: a
/// startup check after <see cref="GitHubDeploymentOptions.StartupAfter"/>, a settled check after
/// the service's settle time. The issue carries <see cref="GitHubDeploymentOptions.VerifyLabel"/>
/// until the settled check found that it works.
/// </summary>
/// <remarks>
/// <para>
/// <b>Kept in Postgres</b> (v0.16.0-rc9, <see cref="IDeploymentStore"/>). The record on GitHub is
/// the activity comment; the rows are what the tracker goes on from after a restart - its own
/// rollout forgot a settled check once. A check whose time passed meanwhile is asked on the
/// first pass.
/// </para>
/// <para>
/// <b>The request answers at once.</b> Everything that reads GitHub or the metrics happens on
/// the next tick: a CI step waits for nothing here, and a GitHub that is slow does not fail a
/// build.
/// </para>
/// <para>
/// <b>Rollout is seen, not told.</b> A promote is a commit in a deploy repository; the rollout
/// is every pod of the image (<see cref="GitHubDeploymentOptions.Image"/>) running the commit's
/// tag, in every cluster the metrics see. A lost <c>promoted</c> is no stuck commit: after
/// <see cref="GitHubDeploymentOptions.PromotedWithin"/> the metrics are read anyway.
/// </para>
/// </remarks>
public sealed partial class DeploymentTracker(
    IServiceScopeFactory scopes,
    PlannerService planner,
    IGrafanaToolProvider grafana,
    IOptionsMonitor<GitHubOptions> github,
    IOptionsMonitor<EnvironmentCardOptions> environment,
    IClock clock,
    ILogger<DeploymentTracker> logger,
    IDeploymentStore? store = null,
    GitHubWakeups? wakeups = null) : BackgroundService
{
    /// <summary>The name on the activity lines and the messages it writes.</summary>
    public const string Actor = "Hephaisto deployments";

    public const int MaxFollowed = 100;

    /// <summary>A finished commit stays on the page this long.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(7);

    /// <summary>A closed issue whose check was asked stays the agent's work this long after the last one.</summary>
    public static readonly TimeSpan VerifyingFor = TimeSpan.FromHours(24);

    private static readonly string[] Stages = ["build", "failed", "promoted"];

    private readonly ConcurrentDictionary<string, Followed> followed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a repository's image runs anywhere the metrics see, as last asked (rc8): a repository
    /// without one - dev-context, a docs repository - is no deployed service, and its CI's events
    /// are taken and not followed.
    /// </summary>
    private readonly ConcurrentDictionary<string, (bool Deployed, DateTimeOffset At)> images = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long a repository's answer to "does its image run anywhere" holds.</summary>
    public static readonly TimeSpan ImageKnownFor = TimeSpan.FromHours(1);
    private readonly SemaphoreSlim tick = new(1, 1);

    /// <summary>One write of the followed commits at a time: the tick's and a CI event's.</summary>
    private readonly SemaphoreSlim persist = new(1, 1);

    /// <summary>Each commit's state as last written, to write only what changed.</summary>
    private readonly ConcurrentDictionary<string, string> saved = new(StringComparer.OrdinalIgnoreCase);

    private volatile bool restored;

    public event Action? Changed;

    public bool Enabled => github.CurrentValue is { Enabled: true, Deployments.Enabled: true };

    /// <summary>Every commit followed, newest first.</summary>
    public IReadOnlyList<DeploymentView> Recent =>
        Overtaken([.. followed.Values.Select(f => f.View(ChecksOf(f))).OrderByDescending(v => v.Steps.Count > 0 ? v.Steps[^1].At : DateTimeOffset.MinValue)]);

    /// <summary>
    /// A commit that failed or was given up on is done once a newer commit of its repository has
    /// rolled out (hephaisto#353): that image carries its change. One overtaken by the next merge
    /// within minutes never runs in a pod of its own, so it was always given up and stayed the
    /// owner's for a week, as did a CI failure a later build had fixed.
    /// </summary>
    public static IReadOnlyList<DeploymentView> Overtaken(IReadOnlyList<DeploymentView> views)
    {
        ArgumentNullException.ThrowIfNull(views);

        static DateTimeOffset First(DeploymentView v) => v.Steps.Count > 0 ? v.Steps[0].At : DateTimeOffset.MinValue;

        return [.. views.Select(v => v.State is "failed" or "given up"
            && views.Where(n => n.RolledOutAt is not null && First(n) > First(v) && string.Equals(n.Repository, v.Repository, StringComparison.OrdinalIgnoreCase))
                .MinBy(First) is { } newer
                ? v with { State = "done", Problem = $"overtaken: {newer.Short} rolled out after it, with its change" }
                : v)];
    }

    /// <summary>The waits of <paramref name="f"/>'s checks, or null when none will be asked: the same conditions as the tick's.</summary>
    private DeploymentChecks? ChecksOf(Followed f)
    {
        var o = github.CurrentValue;
        var d = o.Deployments;

        if (!(o.Agents.Enabled && d.Verify) || !f.IssueReferences.Any())
        {
            return null;
        }

        var every = d.CheckEvery < TimeSpan.FromSeconds(15) ? TimeSpan.FromSeconds(15) : d.CheckEvery;
        return new DeploymentChecks(d.StartupAfter, d.SettleForOf(f.Repository), every + TimeSpan.FromMinutes(1));
    }

    /// <summary>The commits whose pull request is for <paramref name="reference"/>, newest first.</summary>
    public IReadOnlyList<DeploymentView> ForIssue(string reference) =>
        [.. Recent.Where(v => v.Issues.Contains(reference, StringComparer.OrdinalIgnoreCase))];

    /// <summary>
    /// A closed issue the coding agent was asked to check, within <see cref="VerifyingFor"/> of the
    /// last check, and its settled check has not passed yet: still the agent's work. Once the
    /// settled check took <see cref="GitHubDeploymentOptions.VerifyLabel"/> off, it is done, and the
    /// runner may archive the session (hephaisto#324).
    /// </summary>
    public bool Verifying(BoardItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        var unverified = Unverified(item);
        return followed.Values.Any(f => (f.SettledAskedAt ?? f.StartupAskedAt) is { } at && clock.UtcNow - at < VerifyingFor
            && (f.SettledAskedAt is null || unverified)
            && f.IssueReferences.Contains(item.Reference, StringComparer.OrdinalIgnoreCase));
    }

    private bool Unverified(BoardItem item)
    {
        var label = github.CurrentValue.Deployments.VerifyLabel?.Trim() ?? string.Empty;
        return label.Length == 0 || item.Labels.Any(l => string.Equals(l.Name, label, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The issue's merge is still on its way into production (v0.16.0-rc8): a commit of its pull
    /// request is followed and not finished (CI, promote, rollout, waiting for the checks), or its
    /// checks were asked within <see cref="VerifyingFor"/> and the settled one has not passed yet -
    /// not asked, or the issue still carries <see cref="GitHubDeploymentOptions.VerifyLabel"/>, which
    /// it takes off when the change works. Then the merge is the deployment's, not a decision,
    /// and the agent that made it keeps its session.
    /// </summary>
    public bool Deploying(BoardItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        var unverified = Unverified(item);
        var now = clock.UtcNow;

        return followed.Values.Any(f => f.IssueReferences.Contains(item.Reference, StringComparer.OrdinalIgnoreCase)
            && (f.FinishedAt is null
                || ((f.SettledAskedAt ?? f.StartupAskedAt) is { } at && now - at < VerifyingFor && (f.SettledAskedAt is null || unverified))));
    }

    /// <summary>The commits followed, for tests.</summary>
    internal IReadOnlyList<Followed> AllFollowed() => [.. followed.Values];

    /// <summary>Takes a CI event in. Reads nothing: the next tick does. Null when it was taken, else why not.</summary>
    public string? Receive(DeploymentEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);

        if (!Enabled)
        {
            return "following deployments is off on this install";
        }

        var repository = e.Repository?.Trim() ?? string.Empty;
        var sha = e.Sha?.Trim().ToLowerInvariant() ?? string.Empty;
        var stage = e.Stage?.Trim().ToLowerInvariant() ?? string.Empty;

        if (!RepositoryPattern().IsMatch(repository))
        {
            return "repository must be owner/repo";
        }

        if (!ShaPattern().IsMatch(sha))
        {
            return "sha must be 7 to 64 hex digits";
        }

        if (!Stages.Contains(stage))
        {
            return "stage must be build, failed or promoted";
        }

        var at = e.At is { } given && given <= clock.UtcNow.AddMinutes(5) ? given : clock.UtcNow;
        var url = Display.HttpUrl(e.Url);
        var detail = stage switch
        {
            "failed" => Plain(e.Step) is { } step ? $"at {step}" : null,
            "promoted" => Plain(e.DeployCommit) is { } commit ? $"deploy commit {commit}" : null,
            _ => null,
        };

        // A repository whose image runs nowhere is no deployed service: taken, not followed (rc8).
        if (images.TryGetValue(repository, out var known) && !known.Deployed && clock.UtcNow - known.At < ImageKnownFor)
        {
            logger.LogDebug("Deployment of {Repository}@{Sha}: {Stage}; not followed, its image runs nowhere.", repository, sha, stage);
            return null;
        }

        var f = followed.GetOrAdd($"{repository}@{sha}", _ => new Followed(repository, sha, clock.UtcNow));

        lock (f)
        {
            // The same build of a commit followed now, said again (a re-run CI step): nothing new.
            if (stage == "build" && f.FinishedAt is null && f.Steps.Any(s => s.Stage == "build"))
            {
                logger.LogDebug("Deployment of {Repository}@{Sha}: build again; already followed.", repository, f.Short);
                return null;
            }

            f.Steps.Add(new DeploymentStep(stage, at, url, detail));
            f.Pending.Add(Line(stage, f.Short, url, detail));

            // A new build of the same commit starts the following over: it was given up on, or failed.
            if (stage == "build" && f.FinishedAt is not null)
            {
                f.FinishedAt = null;
                f.Problem = null;
            }
        }

        Trim();
        Changed?.Invoke();
        logger.LogInformation("Deployment of {Repository}@{Sha}: {Stage}.", repository, f.Short, stage);
        _ = PersistAsync(CancellationToken.None);
        return null;
    }

    /// <summary>
    /// A person stops following a commit (owner, 2026-12-03): it leaves the today page and the
    /// issue's page, and no check is asked for it. A later CI event of the same commit follows it
    /// again. True when it was followed.
    /// </summary>
    public bool Dismiss(string repository, string sha, string actor)
    {
        var key = $"{repository.Trim()}@{sha.Trim().ToLowerInvariant()}";

        if (!followed.TryRemove(key, out var f))
        {
            return false;
        }

        logger.LogInformation("Deployment of {Repository}@{Sha}: no longer followed, dismissed by {Actor}.", f.Repository, f.Short, actor);
        Changed?.Invoke();
        _ = PersistAsync(CancellationToken.None);
        return true;
    }

    /// <summary>
    /// Takes the commits kept before a restart back (rc9): each goes on where it was - its checks
    /// asked or not, by its times - and a check whose time passed meanwhile is asked on the first
    /// pass. Once, before the first pass; the loop calls it, the tests too.
    /// </summary>
    public async Task RestoreAsync(CancellationToken ct)
    {
        if (store is null || restored)
        {
            return;
        }

        var kept = await store.LoadAsync(clock.UtcNow - KeepFor, ct).ConfigureAwait(false);

        foreach (var state in kept)
        {
            var f = Followed.From(state);

            if (followed.TryAdd(state.Key, f))
            {
                saved[state.Key] = state.Write();
            }
        }

        restored = true;

        if (kept.Count > 0)
        {
            logger.LogInformation("Took {Count} followed commits back after the restart, {Open} of them not finished.", kept.Count, kept.Count(k => k.FinishedAt is null));
            Changed?.Invoke();
        }
    }

    /// <summary>Writes the commits that changed since they were last written, and forgets the ones no longer followed.</summary>
    private async Task PersistAsync(CancellationToken ct)
    {
        if (store is null)
        {
            return;
        }

        await persist.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var changed = new List<(FollowedState State, string Json)>();

            foreach (var f in followed.Values)
            {
                var state = f.State();
                var json = state.Write();

                if (!saved.TryGetValue(state.Key, out var was) || was != json)
                {
                    changed.Add((state, json));
                }
            }

            var gone = saved.Keys.Where(k => !followed.ContainsKey(k)).ToList();

            await store.SaveAsync([.. changed.Select(c => c.State)], clock.UtcNow, ct).ConfigureAwait(false);
            await store.DeleteAsync(gone, ct).ConfigureAwait(false);

            foreach (var (state, json) in changed)
            {
                saved[state.Key] = json;
            }

            foreach (var key in gone)
            {
                saved.TryRemove(key, out _);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The followed commits could not be written; the next pass tries again. A restart meanwhile forgets what changed.");
        }
        finally
        {
            persist.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var o = github.CurrentValue.Deployments;

            try
            {
                if (Enabled && !restored)
                {
                    await RestoreAsync(stoppingToken).ConfigureAwait(false);
                }

                if (Enabled && !followed.IsEmpty)
                {
                    await TickAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "A pass over the deployments failed; the next one is the retry.");
            }

            var every = o.CheckEvery < TimeSpan.FromSeconds(15) ? TimeSpan.FromSeconds(15) : o.CheckEvery;

            // A webhook delivery (#250) - a push, a workflow run, a deployment - ends the wait early.
            if (wakeups is null)
            {
                await Task.Delay(every, stoppingToken).ConfigureAwait(false);
            }
            else
            {
                await wakeups.DelayAsync(GitHubReader.Deployments, every, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>One pass over the commits it follows. Public for the tests; the loop calls it.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        if (!await tick.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var client = scope.ServiceProvider.GetService<IGitHubClient>();
            var o = github.CurrentValue;

            // Finished ones too: a commit given up on before its repository was known to run no
            // CI image (Hephaisto's own, before rc4) otherwise stayed on the today page for a week
            // as "not followed", with nothing to do about it (owner, 2026-12-03).
            foreach (var f in followed.Values.ToList())
            {
                if (!await DeployedAsync(f.Repository, o.Deployments, ct).ConfigureAwait(false))
                {
                    followed.TryRemove($"{f.Repository}@{f.Sha}", out _);
                    logger.LogInformation("{Repository} runs no image {Image} anywhere: no deployed service, its commits are not followed.", f.Repository, ImageOf(o.Deployments, f.Repository));
                    continue;
                }

                if (f.FinishedAt is null)
                {
                    await PassAsync(f, client, o, ct).ConfigureAwait(false);
                }
            }

            Trim();
            await PersistAsync(ct).ConfigureAwait(false);
            Changed?.Invoke();
        }
        finally
        {
            tick.Release();
        }
    }

    private async Task PassAsync(Followed f, IGitHubClient? client, GitHubOptions o, CancellationToken ct)
    {
        var d = o.Deployments;
        var now = clock.UtcNow;

        // Taken back after a restart: its issues by reference, found on the board again before anything is decided on them.
        if (f.Restored is { } references)
        {
            if (planner.Kept?.Board is not { } kept)
            {
                return;
            }

            f.Issues = [.. kept.Items.Where(i => references.Contains(i.Reference, StringComparer.OrdinalIgnoreCase))];
            f.Restored = null;
        }

        if (client is not null && f.Issues.Count == 0 && f.Resolves < 10)
        {
            await ResolveAsync(f, client, ct).ConfigureAwait(false);
        }

        if (f.Last is { Stage: "failed" })
        {
            await FlushAsync(f, ct).ConfigureAwait(false);
            Finish(f, now, "the CI failed");
            return;
        }

        var promoted = f.Steps.Any(s => s.Stage == "promoted");

        if (f.RolledOutAt is null && (promoted || now - f.FirstAt >= d.PromotedWithin))
        {
            var (on, all, problem) = await RolloutAsync(f, d, ct).ConfigureAwait(false);
            f.Problem = problem;

            if (problem is null)
            {
                f.Pods = $"{on} of {all}";

                if (on > 0 && on == all)
                {
                    f.RolledOutAt = now;
                    f.Pending.Add($"rolled out: every pod of the image runs {f.Short} ({on})");
                }
            }
        }

        if (f.RolledOutAt is { } rolledOut)
        {
            // Nothing to verify for: rolled out, recorded, done. With no issue there is no comment to write either.
            if (!(o.Agents.Enabled && d.Verify) || f.Issues.Count == 0 || client is null)
            {
                await FlushAsync(f, ct).ConfigureAwait(false);
                Finish(f, now, f.Issues.Count == 0 ? f.Problem ?? "its pull request is for no issue on the board" : null);
                return;
            }

            if (f.StartupAskedAt is null && now - rolledOut >= d.StartupAfter)
            {
                await AskAsync(f, client, o, Check.Startup, ct).ConfigureAwait(false);
            }

            if (f.StartupAskedAt is not null && now - rolledOut >= d.SettleForOf(f.Repository))
            {
                await AskAsync(f, client, o, Check.Settled, ct).ConfigureAwait(false);

                if (f.SettledAskedAt is not null)
                {
                    await FlushAsync(f, ct).ConfigureAwait(false);
                    Finish(f, now, null);
                    return;
                }
            }
        }
        else if (now - f.FirstAt >= d.GiveUpAfter)
        {
            f.Pending.Add($"not rolled out {d.GiveUpAfter.TotalHours:0.#} h after the first event (pods on {f.Short}: {f.Pods ?? "never read"}): no longer followed");
            await FlushAsync(f, ct).ConfigureAwait(false);
            Finish(f, now, f.Problem ?? "not rolled out in time");
            return;
        }

        await FlushAsync(f, ct).ConfigureAwait(false);
    }

    /// <summary>The merged pull request of the commit, and the board issues that list it.</summary>
    private async Task ResolveAsync(Followed f, IGitHubClient client, CancellationToken ct)
    {
        f.Resolves++;
        var prs = await client.ListPullRequestsOfCommitAsync(f.Repository, f.Sha, ct).ConfigureAwait(false);

        if (!prs.Ok)
        {
            f.Problem = $"its pull request could not be read: {prs.Describe()}";
            return;
        }

        var merged = prs.Value!.Where(p => p.MergedAt is not null).ToList();

        if (merged.Count == 0)
        {
            f.Problem = "no merged pull request has this commit (yet)";
            return;
        }

        f.PullRequests = [.. merged.Select(p => new BoardPullRequest(f.Repository, p.Number, p.Url, BoardPullState.Merged, p.MergedAt!.Value))];

        if (planner.Kept?.Board is not { } board)
        {
            f.Problem = "the board has not been read yet";
            return;
        }

        f.Issues = [.. board.Items.Where(i => i.PullRequests.Any(p =>
                string.Equals(p.Repository, f.Repository, StringComparison.OrdinalIgnoreCase) && merged.Any(m => m.Number == p.Number))
            || merged.Any(m => PullRequestMention.Names(m.Body, i.Repository, i.Number, f.Repository)))];
        f.Problem = f.Issues.Count == 0 ? "its pull request is for no issue on the board" : null;
    }

    /// <summary>
    /// Whether the repository is a deployed service (rc8): named in <see cref="GitHubDeploymentOptions.Services"/>,
    /// or its image has a container anywhere the metrics see. Not knowing - no metrics, a failed
    /// query - is following it, as before.
    /// </summary>
    private async Task<bool> DeployedAsync(string repository, GitHubDeploymentOptions d, CancellationToken ct)
    {
        if (d.Services.Any(s => string.Equals(s.Repository?.Trim(), repository, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (images.TryGetValue(repository, out var known) && clock.UtcNow - known.At < ImageKnownFor)
        {
            return known.Deployed;
        }

        if (await QueryToolAsync(d, ct).ConfigureAwait(false) is not ({ } query, { } uid))
        {
            return true;
        }

        var any = await CountAsync(query, uid, ImageQuery(Regex.Escape(ImageOf(d, repository))), ct).ConfigureAwait(false);

        if (any.Problem is not null)
        {
            return true;
        }

        var deployed = (any.Value ?? 0) > 0;
        images[repository] = (deployed, clock.UtcNow);
        return deployed;
    }

    private async Task<(AIFunction? Query, string? Uid)> QueryToolAsync(GitHubDeploymentOptions d, CancellationToken ct)
    {
        var uid = d.DatasourceUid is { Length: > 0 } own
            ? own
            : environment.CurrentValue.DatasourceUids.TryGetValue("prometheus", out var p) && !string.IsNullOrWhiteSpace(p) ? p : null;

        if (uid is null)
        {
            return (null, null);
        }

        var tools = await grafana.GetToolsAsync(ct).ConfigureAwait(false);
        return (tools.FirstOrDefault(t => t.Name == HealthBoard.ToolName), uid);
    }

    /// <summary>
    /// Containers of the image, in any state, under any tag but a release version: whether the
    /// repository is deployed by CI's builds at all. One that runs only under version tags -
    /// Hephaisto itself, pinned to a chart release (<c>0.17.0-rc3</c>) - never runs the commit CI
    /// built, and following it waited six hours for nothing (2026-12-03). Older services still run
    /// a build's UUID tag from before the tags were commits; they count.
    /// </summary>
    internal static string ImageQuery(string image) =>
        $"count(kube_pod_container_info{{image=~\".*/{image}:.*\", image!~\".*:v?[0-9]+[.][0-9]+[.][0-9]+.*\"}}) or vector(0)";

    private async Task<(int On, int All, string? Problem)> RolloutAsync(Followed f, GitHubDeploymentOptions d, CancellationToken ct)
    {
        var uid = d.DatasourceUid is { Length: > 0 } own
            ? own
            : environment.CurrentValue.DatasourceUids.TryGetValue("prometheus", out var p) && !string.IsNullOrWhiteSpace(p) ? p : null;

        if (uid is null)
        {
            return (0, 0, "no Prometheus datasource is named: set github.deployments.datasourceUid or grafanaMcp.datasourceUids.prometheus");
        }

        var tools = await grafana.GetToolsAsync(ct).ConfigureAwait(false);

        if (tools.FirstOrDefault(t => t.Name == HealthBoard.ToolName) is not { } query)
        {
            return (0, 0, tools.Count == 0 ? "grafana-mcp is not configured or cannot be reached" : $"grafana-mcp does not offer {HealthBoard.ToolName}");
        }

        var image = Regex.Escape(ImageOf(d, f.Repository));
        var on = await CountAsync(query, uid, RolloutQuery(image, $"{f.Sha}[0-9a-f]*"), ct).ConfigureAwait(false);
        var all = await CountAsync(query, uid, WorkloadsQuery(image, $"{f.Sha}[0-9a-f]*"), ct).ConfigureAwait(false);

        return (on.Problem ?? all.Problem) is { } problem
            ? (0, 0, $"the rollout could not be read: {problem}")
            : ((int)(on.Value ?? 0), (int)(all.Value ?? 0), null);
    }

    /// <summary>
    /// Running containers of the image with a tag, in every cluster the metrics see: a pod a
    /// finished Job left behind is not running and does not count (checked against Mimir
    /// 2026-12-02, <c>docker.io/muehlhansfl/caitcsvexporter:&lt;sha&gt;</c>).
    /// </summary>
    internal static string RolloutQuery(string image, string tag) =>
        $"count(kube_pod_container_info{{image=~\".*/{image}:{tag}\"}} * on(cluster,namespace,pod,container) group_left() (kube_pod_container_status_running == 1)) or vector(0)";

    /// <summary>
    /// The workload a pod belongs to, from its owner (kube_pod_owner): a ReplicaSet
    /// <c>api-7d9f8c6b5</c> is the Deployment <c>api</c>, a Job <c>daily-29312345</c> its CronJob
    /// <c>daily</c>, a StatefulSet itself. Not from the pod's name: a long one is cut short, the
    /// hash with it (<c>...-mint-staging-687fd4qm4l6</c>).
    /// </summary>
    private const string WorkloadOfOwner = "^(.+?)(-[a-z0-9]{6,10})?$";

    /// <summary>
    /// Running containers of the image with any tag, in the workloads where the commit runs at
    /// all - by namespace and name, across clusters, so a cluster not rolled yet still counts. The
    /// workloads the promote does not touch are not waited for: a shop frontend's preprod takes
    /// every commit and the eight customer instances keep their production tag, set by hand
    /// (2026-12-03, "1 of 9" for six hours).
    /// </summary>
    internal static string WorkloadsQuery(string image, string tag)
    {
        string Running(string t) =>
            $"label_replace(kube_pod_container_info{{image=~\".*/{image}:{t}\"}} * on(cluster,namespace,pod,container) group_left() (kube_pod_container_status_running == 1) * on(cluster,namespace,pod) group_left(owner_name) kube_pod_owner, \"workload\", \"$1\", \"owner_name\", \"{WorkloadOfOwner}\")";

        return $"count({Running(".*")} * on(namespace,workload) group_left() (count by (namespace,workload) ({Running(tag)}))) or vector(0)";
    }

    private async Task<HealthAnswer> CountAsync(AIFunction query, string uid, string expr, CancellationToken ct)
    {
        try
        {
            var result = await query.InvokeAsync(new AIFunctionArguments
            {
                ["datasourceUid"] = uid,
                ["expr"] = expr,
                ["queryType"] = "instant",
                ["endTime"] = "now",
            }, ct).ConfigureAwait(false);

            return HealthAnswer.Parse(HealthAnswer.Text(result));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new HealthAnswer(null, 0, ex.Message);
        }
    }

    /// <summary>The two read-only checks after a rollout (#322).</summary>
    public enum Check
    {
        /// <summary>Right after the rollout: anything crashing or obviously wrong on startup.</summary>
        Startup = 0,

        /// <summary>After the service's settle time: everything still works, and the change does what it should.</summary>
        Settled = 1,
    }

    /// <summary>
    /// A check, as a message for the coding agent on each issue: the runner hands it to the
    /// issue's session, or starts one with it - <see cref="Verifying"/> makes the issue the
    /// agent's work without the agent label, open or closed by the merge. The startup check also puts
    /// <see cref="GitHubDeploymentOptions.VerifyLabel"/> on, which the settled check takes off
    /// when the change works.
    /// </summary>
    private async Task AskAsync(Followed f, IGitHubClient client, GitHubOptions o, Check check, CancellationToken ct)
    {
        var d = o.Deployments;
        var verifyLabel = d.VerifyLabel?.Trim() ?? string.Empty;
        var asked = 0;

        foreach (var issue in f.Issues)
        {
            var text = CheckText(f, issue, d, check);
            var posted = await client.CreateCommentAsync(issue.Repository, issue.Number, PlannerComment.AgentMessage(text, Actor, relayed: false), ct).ConfigureAwait(false);

            if (!posted.Ok)
            {
                f.Problem = $"the {Word(check)} could not be asked on {issue.Reference}: {posted.Describe()}";
                continue;
            }

            if (check == Check.Startup && verifyLabel.Length > 0)
            {
                await client.AddLabelAsync(issue.Repository, issue.Number, verifyLabel, ct).ConfigureAwait(false);
            }

            asked++;
        }

        if (asked == 0)
        {
            return;
        }

        if (check == Check.Startup)
        {
            f.StartupAskedAt = clock.UtcNow;
        }
        else
        {
            f.SettledAskedAt = clock.UtcNow;
        }

        f.Pending.Add($"{Word(check)} asked of the coding agent on the developer machine (dashboard {d.DashboardOf(f.Repository)}, metrics and logs, read only)");
    }

    private static string Word(Check check) => check == Check.Startup ? "startup check" : "settled check";

    internal static string CheckText(Followed f, BoardItem issue, GitHubDeploymentOptions d, Check check)
    {
        var prs = string.Join(", ", f.PullRequests.Select(p => p.Url));
        var dashboard = d.DashboardOf(f.Repository);
        var extra = d.ServiceOf(f.Repository)?.Checks.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => $"- {c.Trim()}").ToList() ?? [];
        var label = d.VerifyLabel?.Trim() ?? string.Empty;
        var lines = new List<string>
        {
            check == Check.Startup
                ? $"Startup check of the deployment of {f.Repository}@{f.Short} in production - the change of {prs}, for {issue.Reference}."
                : $"Settled check of the deployment of {f.Repository}@{f.Short} in production - the change of {prs}, for {issue.Reference}.",
            string.Empty,
            $"Every running container of the image is on it since {f.RolledOutAt:yyyy-MM-dd HH:mm} UTC ({f.Pods}). Services built on Cait also say so in cait_build_info{{commit}}.",
            string.Empty,
            "Read only: Grafana metrics, Loki logs and traces through the Grafana MCP tools. Never kubectl, write, restart or scale anything in production, and change no code for this.",
            $"Source of what to look at: the service's Grafana dashboard `{dashboard}` - run its panels' queries for the time before the rollout and after it (a placeholder dashboard still has the Health row) - plus its Loki logs.",
            "Read the pull request's description and the issue first: what should the change move, and what could it break?",
            string.Empty,
        };

        lines.AddRange(check == Check.Startup
            ?
            [
                "Look for anything crashing or obviously wrong on startup: restarts, CrashLoopBackOff, OOMKilled, readiness, errors and exceptions in the first minutes of logs, and whether the first unit of work was done.",
            ]
            :
            [
                "Look whether everything still works: the service's own metrics against the time before the rollout, the metrics the change should move, errors, memory and disk, alerts firing since the rollout.",
            ]);

        if (extra.Count > 0)
        {
            lines.Add("And this service's own checks:");
            lines.AddRange(extra);
        }

        lines.Add(string.Empty);
        lines.Add($"Then comment on {issue.Reference} (gh issue comment), first line `{(check == Check.Startup ? "Startup check" : "Settled check")}: works`, `: looks wrong` or `: too early to tell`, then the queries and the numbers.");
        lines.Add("When it looks wrong, file a bug for it on the board - Hephaisto's create_planner_issue, or the backlog script - naming the pull request; when production is hurt now, say so in the comment's first line.");

        if (check == Check.Settled && label.Length > 0)
        {
            lines.Add($"When the settled check says works, take the label off: gh issue edit {issue.Number} --repo {issue.Repository} --remove-label \"{label}\". Otherwise leave it on: the issue is not verified.");
        }

        return string.Join('\n', lines);
    }

    private async Task FlushAsync(Followed f, CancellationToken ct)
    {
        if (f.Pending.Count == 0 || f.Issues.Count == 0)
        {
            return;
        }

        var lines = f.Pending.ToList();
        f.Pending.Clear();

        foreach (var issue in f.Issues)
        {
            foreach (var line in lines)
            {
                await planner.NoteAsync(issue.Repository, issue.Number, Actor, line, ct).ConfigureAwait(false);
            }
        }
    }

    private void Finish(Followed f, DateTimeOffset now, string? problem)
    {
        f.FinishedAt = now;
        f.Problem = problem ?? f.Problem;
    }

    private void Trim()
    {
        var now = clock.UtcNow;

        foreach (var (key, f) in followed)
        {
            if (f.FinishedAt is { } done && now - done > KeepFor)
            {
                followed.TryRemove(key, out _);
            }
        }

        foreach (var (key, _) in followed.OrderByDescending(kv => kv.Value.FirstAt).Skip(MaxFollowed).ToList())
        {
            followed.TryRemove(key, out _);
        }
    }

    internal static string ImageOf(GitHubDeploymentOptions d, string repository)
    {
        var name = repository[(repository.IndexOf('/', StringComparison.Ordinal) + 1)..].ToLowerInvariant();
        return (string.IsNullOrWhiteSpace(d.Image) ? "{repo}" : d.Image.Trim()).Replace("{repo}", name, StringComparison.Ordinal);
    }

    private static string Line(string stage, string sha, string? url, string? detail)
    {
        var what = stage switch
        {
            "build" => $"CI builds {sha}",
            "failed" => $"CI failed for {sha}",
            _ => $"CI promoted {sha}",
        };

        return (detail is null ? what : $"{what}, {detail}") + (url is null ? string.Empty : $" ({url})");
    }

    /// <summary>A short word from the CI, one line, no markup: it goes on an issue.</summary>
    private static string? Plain(string? text)
    {
        var kept = new string([.. (text ?? string.Empty).Trim().Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or '/' or ':')]);
        return kept.Length == 0 ? null : kept[..Math.Min(kept.Length, 100)];
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex RepositoryPattern();

    [GeneratedRegex(@"^[0-9a-f]{7,64}$")]
    private static partial Regex ShaPattern();

    /// <summary>One commit followed. Changed only by the tick and <see cref="Receive"/>.</summary>
    internal sealed class Followed(string repository, string sha, DateTimeOffset firstAt)
    {
        public string Repository { get; } = repository;

        public string Sha { get; } = sha;

        public string Short => Sha[..Math.Min(7, Sha.Length)];

        public DateTimeOffset FirstAt { get; } = firstAt;

        public List<DeploymentStep> Steps { get; } = [];

        /// <summary>Lines for the issues' activity comments, written once the issues are known.</summary>
        public List<string> Pending { get; } = [];

        public IReadOnlyList<BoardPullRequest> PullRequests { get; set; } = [];

        public IReadOnlyList<BoardItem> Issues { get; set; } = [];

        public int Resolves { get; set; }

        public string? Pods { get; set; }

        public DateTimeOffset? RolledOutAt { get; set; }

        public DateTimeOffset? StartupAskedAt { get; set; }

        public DateTimeOffset? SettledAskedAt { get; set; }

        public DateTimeOffset? FinishedAt { get; set; }

        public string? Problem { get; set; }

        public DeploymentStep? Last => Steps.Count == 0 ? null : Steps[^1];

        /// <summary>Its issues as kept before a restart, until the first pass finds them on the board again.</summary>
        public IReadOnlyList<string>? Restored { get; set; }

        /// <summary>Its issues, <c>owner/repo#n</c>: the board's, or the kept ones meanwhile.</summary>
        public IEnumerable<string> IssueReferences => Restored ?? Issues.Select(i => i.Reference);

        public FollowedState State()
        {
            lock (this)
            {
                return new FollowedState(Repository, Sha, FirstAt, [.. Steps], [.. Pending], PullRequests, [.. IssueReferences], Resolves, Pods,
                    RolledOutAt, StartupAskedAt, SettledAskedAt, FinishedAt, Problem);
            }
        }

        public static Followed From(FollowedState s)
        {
            var f = new Followed(s.Repository, s.Sha, s.FirstAt)
            {
                PullRequests = s.PullRequests,
                Restored = s.Issues.Count == 0 ? null : s.Issues,
                Resolves = s.Resolves,
                Pods = s.Pods,
                RolledOutAt = s.RolledOutAt,
                StartupAskedAt = s.StartupAskedAt,
                SettledAskedAt = s.SettledAskedAt,
                FinishedAt = s.FinishedAt,
                Problem = s.Problem,
            };

            f.Steps.AddRange(s.Steps);
            f.Pending.AddRange(s.Pending);
            return f;
        }

        public DeploymentView View(DeploymentChecks? checks = null)
        {
            lock (this)
            {
                var state = FinishedAt is not null && Problem is not null && RolledOutAt is null ? (Last?.Stage == "failed" ? "failed" : "given up")
                    : SettledAskedAt is not null ? "settled check asked"
                    : StartupAskedAt is not null ? "startup check asked"
                    : FinishedAt is not null ? "done"
                    : RolledOutAt is not null ? "rolled out"
                    : Pods is not null ? "rolling out"
                    : Last?.Stage switch { "failed" => "failed", "promoted" => "promoted", _ => "building" };

                return new DeploymentView(Repository, Sha, state, [.. Steps], PullRequests, [.. IssueReferences], Pods, RolledOutAt, StartupAskedAt, SettledAskedAt, Problem, checks);
            }
        }
    }
}

/// <summary><c>POST /webhooks/deployments</c> (#322): a CI says what it did with a commit.</summary>
public static class DeploymentEndpoints
{
    /// <summary>On the webhook group: its port, its token, outside the console's sign-in.</summary>
    public static IEndpointRouteBuilder MapDeploymentEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapPost("/webhooks/deployments", (DeploymentEvent e, DeploymentTracker tracker) =>
            {
                if (!tracker.Enabled)
                {
                    return Results.NotFound(new { message = "following deployments is off on this install" });
                }

                return tracker.Receive(e) is { } refused
                    ? Results.BadRequest(new { message = refused })
                    : Results.Accepted(value: new { message = "taken" });
            })
            .WithName("DeploymentWebhook");

        return app;
    }
}
