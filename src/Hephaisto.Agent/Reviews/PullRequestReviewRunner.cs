using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Hephaisto.Agent.CodeFix;
using Hephaisto.Agent.CodeFix.Contract;
using Hephaisto.Agent.GitHub;
using Hephaisto.Core.Abstractions;

namespace Hephaisto.Agent.Reviews;

/// <summary>Where one open pull request stands with its reviewer.</summary>
public enum PullRequestReviewState
{
    /// <summary>Its head has no review of Hephaisto's yet; a Job starts when a slot is free.</summary>
    Waiting = 0,

    /// <summary>A Job is reviewing its head now.</summary>
    Reviewing = 1,

    /// <summary>Its head has a review of Hephaisto's. The author answers it on GitHub.</summary>
    Reviewed = 2,

    /// <summary>It had <see cref="GitHubPullRequestReviewOptions.MaxReviewsPerPullRequest"/> reviews: a person takes over.</summary>
    HandedOver = 3,

    /// <summary>A draft, or an author the install skips.</summary>
    Skipped = 4,

    /// <summary>The newest Job for its head failed. Asked again after <see cref="PullRequestReviewRunner.RetryFailedAfter"/>.</summary>
    Failed = 5,

    /// <summary>Its head has a review of Hephaisto's that found nothing blocking: a person's to review and merge.</summary>
    Ready = 6,

    /// <summary>Merged within <see cref="PullRequestReviewRunner.ShowClosedFor"/>.</summary>
    Merged = 7,

    /// <summary>Closed without a merge within <see cref="PullRequestReviewRunner.ShowClosedFor"/>.</summary>
    Closed = 8,
}

/// <summary>The page's sections, in the order they are shown: what is a person's first, what is done last.</summary>
public enum PullRequestReviewGroup
{
    ReadyForYou = 0,
    InReview = 1,
    AuthorsTurn = 2,
    Skipped = 3,
    Done = 4,
}

/// <param name="Rounds">Hephaisto's reviews of it so far.</param>
/// <param name="Last">The newest of them, when there is one.</param>
/// <param name="Note">Why it is skipped, or why the last Job failed.</param>
/// <param name="ClosedAt">When it was merged or closed; null while it is open.</param>
public sealed record PullRequestReviewRow(
    string Repository,
    int Number,
    string Title,
    string Url,
    string Author,
    bool Draft,
    string HeadSha,
    DateTimeOffset UpdatedAt,
    PullRequestReviewState State,
    int Rounds,
    PostedReview? Last,
    string? Note,
    DateTimeOffset? ClosedAt = null)
{
    public string Reference => $"{Repository}#{Number}";

    public PullRequestReviewGroup Group => State switch
    {
        PullRequestReviewState.Ready or PullRequestReviewState.HandedOver => PullRequestReviewGroup.ReadyForYou,
        PullRequestReviewState.Waiting or PullRequestReviewState.Reviewing or PullRequestReviewState.Failed => PullRequestReviewGroup.InReview,
        PullRequestReviewState.Reviewed => PullRequestReviewGroup.AuthorsTurn,
        PullRequestReviewState.Skipped => PullRequestReviewGroup.Skipped,
        _ => PullRequestReviewGroup.Done,
    };
}

/// <summary>What the console and the API show: the open pull requests of every listed repository, as last read.</summary>
/// <param name="Problems">A repository that could not be listed, in GitHub's words.</param>
public sealed record PullRequestReviewSnapshot(bool Enabled, DateTimeOffset? ReadAt, IReadOnlyList<PullRequestReviewRow> Rows, IReadOnlyList<string> Problems, string? BotLogin)
{
    public static readonly PullRequestReviewSnapshot Off = new(false, null, [], [], null);
}

/// <summary>One Job reviewing one head.</summary>
internal sealed record ReviewJob(string Repository, int Number, string HeadSha, int Round, bool OwnPullRequest, Guid AttemptId, string JobName, DateTimeOffset StartedAt, string? Diff = null);

/// <summary>
/// The pull request reviewer (v0.16.0): every open pull request of the listed repositories gets
/// one review per head from a read-only coder Job, posted on GitHub from the agent's account,
/// until <see cref="GitHubPullRequestReviewOptions.MaxReviewsPerPullRequest"/> - then a person
/// takes over.
/// </summary>
/// <remarks>
/// <para>
/// <b>Level-triggered, as the issue poller is.</b> A pass states what should be true - every open
/// pull request's head has a review of Hephaisto's, or a reason not to - and makes it so. Nothing
/// of a pull request is stored: the reviews on GitHub carry a marker (<see cref="PullRequestReviewText"/>),
/// and the running Jobs are in memory. A restart forgets a running Job, which ends by its
/// deadline; the next pass sees the head without a review and starts another.
/// </para>
/// <para>
/// <b>This class and nothing else posts a review</b> - a test holds it. A review is the one
/// thing on GitHub Hephaisto writes by itself, unasked: it is a comment, it changes no code and
/// no state, and its verdict is advice unless the install lets it approve.
/// </para>
/// </remarks>
public sealed class PullRequestReviewRunner(
    IServiceScopeFactory scopes,
    IOptionsMonitor<GitHubOptions> github,
    IOptionsMonitor<CodeFixOptions> codeFix,
    ICodeFixJobLauncher launcher,
    IClock clock,
    ILogger<PullRequestReviewRunner> logger) : BackgroundService
{
    /// <summary>Beyond the Job's deadline, before a Job that never ended is given up on.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(3);

    /// <summary>How long a merged or closed pull request stays on the page, in its last section.</summary>
    public static readonly TimeSpan ShowClosedFor = TimeSpan.FromDays(7);

    /// <summary>A head whose Job failed is not asked about again sooner. A failure that repeats on every pass is a bill.</summary>
    public static readonly TimeSpan RetryFailedAfter = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, ReviewJob> running = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>key -> (head, when, why) of the newest failed Job.</summary>
    private readonly ConcurrentDictionary<string, (string Head, DateTimeOffset At, string Why)> failed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>key -> the head whose review this process saw, so an unchanged head costs no read of its reviews.</summary>
    private readonly ConcurrentDictionary<string, (string Head, int Rounds, PostedReview? Last)> seen = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// key -> the head a person asked about, until its Job starts: <c>Again</c> reviews it even when
    /// it has its review (#341); otherwise only its settle wait is skipped (#342).
    /// </summary>
    private readonly ConcurrentDictionary<string, (string Head, bool Again)> asked = new(StringComparer.OrdinalIgnoreCase);

    private readonly SemaphoreSlim gate = new(1, 1);
    private string? botLogin;

    public PullRequestReviewSnapshot Snapshot { get; private set; } = PullRequestReviewSnapshot.Off;

    /// <summary>A pass changed what the page shows.</summary>
    public event Action? Changed;

    public bool Enabled => github.CurrentValue is { Enabled: true, PullRequestReview.Enabled: true };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A first pass soon after startup, then on the interval: Changed of the options is read each time.
        var delay = TimeSpan.FromSeconds(20);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (Enabled)
            {
                try
                {
                    await PassAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The next pass is the retry.
                    logger.LogWarning(ex, "A pull request review pass failed.");
                }
            }

            // Jobs are followed every 15 seconds while there are any; the list is read on the interval.
            delay = running.IsEmpty ? github.CurrentValue.PullRequestReview.PollInterval : TimeSpan.FromSeconds(15);
        }
    }

    private DateTimeOffset lastList = DateTimeOffset.MinValue;

    /// <summary>
    /// Reviews the pull request's current head again, as its next round (#341): after the prompt
    /// or the team's rules changed, a head that has its review is otherwise never looked at again.
    /// An approver's click, as "look now" is; the head counts as unreviewed until its Job starts.
    /// </summary>
    public Task<(bool Started, string Message)> ReviewAgainAsync(string repository, int number, string actor, CancellationToken ct) =>
        AskAsync(repository, number, actor, again: true, ct);

    /// <summary>
    /// Reviews a waiting pull request's head now, without the settle wait (#342): the author is
    /// done and a person wants the review before <see cref="GitHubPullRequestReviewOptions.SettleFor"/>
    /// has passed. Nothing else is skipped - a head or a change that has its review is not reviewed
    /// twice, and the rounds and the Job slots still count. An approver's click, as "review again" is.
    /// </summary>
    public Task<(bool Started, string Message)> ReviewNowAsync(string repository, int number, string actor, CancellationToken ct) =>
        AskAsync(repository, number, actor, again: false, ct);

    private async Task<(bool Started, string Message)> AskAsync(string repository, int number, string actor, bool again, CancellationToken ct)
    {
        var key = Key(repository, number);

        if (!Enabled)
        {
            return (false, "pull request reviews are off on this install");
        }

        if (Snapshot.Rows.FirstOrDefault(r => string.Equals(Key(r.Repository, r.Number), key, StringComparison.OrdinalIgnoreCase)) is not { ClosedAt: null } row)
        {
            return (false, $"{repository}#{number} is not among the open pull requests");
        }

        if (running.ContainsKey(key))
        {
            return (false, "a review of it is running already");
        }

        if (row.Rounds >= github.CurrentValue.PullRequestReview.MaxReviewsPerPullRequest)
        {
            return (false, $"its {row.Rounds} rounds are used up: a person takes over");
        }

        if (!again && row.State != PullRequestReviewState.Waiting)
        {
            return (false, "it is not waiting for a review");
        }

        asked[key] = (row.HeadSha, again);

        if (again)
        {
            seen.TryRemove(key, out _);
            failed.TryRemove(key, out _);
        }

        logger.LogInformation("{Actor} asked for {PullRequest} to be reviewed {How} at {Head}.",
            actor, row.Reference, again ? "again" : "now", row.HeadSha[..Math.Min(12, row.HeadSha.Length)]);

        await PassAsync(ct, listNow: true).ConfigureAwait(false);

        if (running.ContainsKey(key))
        {
            return (true, $"reviewing {(again ? "again" : "now")}, round {row.Rounds + 1}");
        }

        // The page's rounds can be a pass old; the pass just read them from GitHub.
        var read = Snapshot.Rows.FirstOrDefault(r => string.Equals(Key(r.Repository, r.Number), key, StringComparison.OrdinalIgnoreCase));

        if (read is { } spent && spent.Rounds >= github.CurrentValue.PullRequestReview.MaxReviewsPerPullRequest)
        {
            asked.TryRemove(key, out _);
            return (false, $"its {spent.Rounds} rounds are used up: a person takes over");
        }

        return (false, $"not started yet{(read?.Note is { } note ? $": {note}" : string.Empty)}");
    }

    /// <summary>One look: follow the running Jobs, and - on the interval - list the open pull requests and start what is due.</summary>
    public async Task PassAsync(CancellationToken ct, bool listNow = false)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            await using var scope = scopes.CreateAsyncScope();

            if (scope.ServiceProvider.GetService<IGitHubClient>() is not { } client)
            {
                return;
            }

            await FollowAsync(client, ct).ConfigureAwait(false);

            var o = github.CurrentValue.PullRequestReview;

            if (listNow || clock.UtcNow - lastList >= o.PollInterval - TimeSpan.FromSeconds(1))
            {
                lastList = clock.UtcNow;
                await ListAndStartAsync(client, o, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<string?> BotLoginAsync(IGitHubClient client, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(github.CurrentValue.BotLogin))
        {
            return github.CurrentValue.BotLogin.Trim();
        }

        if (botLogin is not null)
        {
            return botLogin;
        }

        var me = await client.GetAuthenticatedUserAsync(ct).ConfigureAwait(false);
        botLogin = me.Ok ? me.Value!.Login : null;
        return botLogin;
    }

    private async Task ListAndStartAsync(IGitHubClient client, GitHubPullRequestReviewOptions o, CancellationToken ct)
    {
        if (await BotLoginAsync(client, ct).ConfigureAwait(false) is not { } bot)
        {
            Snapshot = Snapshot with { Enabled = true, Problems = ["the agent's GitHub account could not be read, so its reviews cannot be told from anybody else's"] };
            Changed?.Invoke();
            return;
        }

        var rows = new List<PullRequestReviewRow>();
        var problems = new List<string>();
        var now = clock.UtcNow;
        var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task TakeOpenAsync(string repository, GitHubOpenPullRequest pr)
        {
            var key = Key(repository, pr.Number);
            open.Add(key);

            // A quiet pull request leaves its labels as they are: one that waits for a person
            // keeps its ready label while it waits.
            if (Quiet(pr, o, now) is { } quiet && !running.ContainsKey(key) && !asked.ContainsKey(key))
            {
                var known = seen.TryGetValue(key, out var k) ? k : default;
                rows.Add(new PullRequestReviewRow(repository, pr.Number, pr.Title, pr.Url, pr.Author.Login, pr.Draft, pr.HeadSha, pr.UpdatedAt,
                    PullRequestReviewState.Skipped, known.Rounds, known.Last, quiet));
                return;
            }

            var row = await DecideAsync(client, repository, pr, bot, o, now, ct).ConfigureAwait(false);
            rows.Add(await KeepReadyLabelAsync(client, pr, row, o, ct).ConfigureAwait(false));
        }

        void TakeFinished(string repository, GitHubOpenPullRequest pr)
        {
            if (pr.ClosedAt is not { } at || now - at > ShowClosedFor)
            {
                return;
            }

            var known = seen.TryGetValue(Key(repository, pr.Number), out var k) ? k : default;
            rows.Add(new PullRequestReviewRow(
                repository, pr.Number, pr.Title, pr.Url, pr.Author.Login, pr.Draft, pr.HeadSha, pr.UpdatedAt,
                pr.MergedAt is null ? PullRequestReviewState.Closed : PullRequestReviewState.Merged,
                known.Rounds, known.Last, null, pr.ClosedAt));
        }

        // A failed read is not every pull request closing: the rows it had stay as they were, and
        // so does what this process knows of them.
        void KeepAsWas(Func<string, bool> covers)
        {
            foreach (var row in Snapshot.Rows.Where(r => covers(r.Repository)))
            {
                rows.Add(row);

                if (row.ClosedAt is null)
                {
                    open.Add(Key(row.Repository, row.Number));
                }
            }
        }

        // owner/*: one search for what is open and one for what finished, whatever the number of
        // repositories - a list per repository would be a request per repository on every pass.
        foreach (var owner in o.WholeOwners())
        {
            bool Owned(string repository) => repository.StartsWith(owner + "/", StringComparison.OrdinalIgnoreCase) && !o.Skips(repository);

            var found = await client.SearchOpenPullRequestsAsync(owner, ct).ConfigureAwait(false);

            if (!found.Ok)
            {
                problems.Add($"{owner}/*: {found.Describe()}");
                KeepAsWas(Owned);
                continue;
            }

            foreach (var f in found.Value!.Where(f => Owned(f.Repository)))
            {
                await TakeOpenAsync(f.Repository, f.PullRequest).ConfigureAwait(false);
            }

            var finished = await client.SearchFinishedPullRequestsAsync(owner, now - ShowClosedFor, ct).ConfigureAwait(false);

            if (finished.Ok)
            {
                foreach (var f in finished.Value!.Where(f => Owned(f.Repository)))
                {
                    TakeFinished(f.Repository, f.PullRequest);
                }
            }
        }

        foreach (var repository in o.SingleRepositories())
        {
            var list = await client.ListOpenPullRequestsAsync(repository, ct).ConfigureAwait(false);

            if (!list.Ok)
            {
                problems.Add($"{repository}: {list.Describe()}");
                KeepAsWas(r => string.Equals(r, repository, StringComparison.OrdinalIgnoreCase));
                continue;
            }

            foreach (var pr in list.Value!)
            {
                await TakeOpenAsync(repository, pr).ConfigureAwait(false);
            }

            // What is done, for the page's last section: no review is read for it, and a failed
            // read leaves the section short rather than the page.
            var closed = await client.ListFinishedPullRequestsAsync(repository, ct).ConfigureAwait(false);

            if (closed.Ok)
            {
                foreach (var pr in closed.Value!)
                {
                    TakeFinished(repository, pr);
                }
            }
        }

        // What closed is forgotten: its next life is a new pull request.
        foreach (var key in seen.Keys.Where(k => !open.Contains(k)).ToList())
        {
            seen.TryRemove(key, out _);
            failed.TryRemove(key, out _);
        }

        foreach (var key in asked.Keys.Where(k => !open.Contains(k)).ToList())
        {
            asked.TryRemove(key, out _);
        }

        Snapshot = new PullRequestReviewSnapshot(true, now, [.. rows.OrderBy(r => r.Group).ThenByDescending(r => r.ClosedAt ?? r.UpdatedAt)], problems, bot);
        Changed?.Invoke();
    }

    /// <summary>
    /// A reviewed head whose verdict was approve is <see cref="PullRequestReviewState.Ready"/>, and
    /// the ready label is on exactly the pull requests that are a person's now - ready, or out of
    /// rounds. Written only when it differs from what GitHub listed; a refused write is a note.
    /// </summary>
    private async Task<PullRequestReviewRow> KeepReadyLabelAsync(
        IGitHubClient client, GitHubOpenPullRequest pr, PullRequestReviewRow row, GitHubPullRequestReviewOptions o, CancellationToken ct)
    {
        if (row.State == PullRequestReviewState.Reviewed && row.Last is { Verdict: "approve" })
        {
            row = row with { State = PullRequestReviewState.Ready };
        }

        if (string.IsNullOrWhiteSpace(o.ReadyLabel))
        {
            return row;
        }

        var label = o.ReadyLabel.Trim();
        var wanted = row.State is PullRequestReviewState.Ready or PullRequestReviewState.HandedOver;
        var has = (pr.Labels ?? []).Contains(label, StringComparer.OrdinalIgnoreCase);

        if (wanted == has)
        {
            return row;
        }

        var written = wanted
            ? await client.AddLabelAsync(row.Repository, row.Number, label, ct).ConfigureAwait(false)
            : await client.RemoveLabelAsync(row.Repository, row.Number, label, ct).ConfigureAwait(false);

        if (written.Ok || (!wanted && written.Outcome == GitHubOutcome.NotFound))
        {
            logger.LogInformation("{Change} {Label} on {PullRequest}.", wanted ? "Put" : "Took", label, row.Reference);
            return row;
        }

        return row with { Note = $"the label {label} could not be {(wanted ? "put on" : "taken off")}: {written.Describe()}" };
    }

    /// <summary>Why a pull request is left alone for being quiet, or null when it is not.</summary>
    internal static string? Quiet(GitHubOpenPullRequest pr, GitHubPullRequestReviewOptions o, DateTimeOffset now) =>
        o.QuietFor > TimeSpan.Zero && now - pr.UpdatedAt >= o.QuietFor
            ? $"quiet since {pr.UpdatedAt:yyyy-MM-dd}: reviewed once something happens on it"
            : null;

    private async Task<PullRequestReviewRow> DecideAsync(
        IGitHubClient client, string repository, GitHubOpenPullRequest pr, string bot, GitHubPullRequestReviewOptions o, DateTimeOffset now, CancellationToken ct)
    {
        var key = Key(repository, pr.Number);
        PullRequestReviewRow Row(PullRequestReviewState state, int rounds, PostedReview? last, string? note) =>
            new(repository, pr.Number, pr.Title, pr.Url, pr.Author.Login, pr.Draft, pr.HeadSha, pr.UpdatedAt, state, rounds, last, note);

        var known = seen.TryGetValue(key, out var s) ? s : default;

        if (pr.Draft && !o.IncludeDrafts)
        {
            return Row(PullRequestReviewState.Skipped, known.Rounds, known.Last, "a draft: reviewed once it is ready");
        }

        if (o.SkipAuthors.Contains(pr.Author.Login, StringComparer.OrdinalIgnoreCase))
        {
            return Row(PullRequestReviewState.Skipped, known.Rounds, known.Last, $"opened by {pr.Author.Login}, whom this install does not review");
        }

        if (running.TryGetValue(key, out var job))
        {
            return Row(PullRequestReviewState.Reviewing, job.Round - 1, known.Last, $"since {job.StartedAt:HH:mm} UTC, Job {job.JobName}");
        }

        // An unchanged head that was seen reviewed costs no read of its reviews.
        if (known.Head != pr.HeadSha)
        {
            // Bigger rounds, not more of them: a head is reviewed once the pull request has been
            // quiet for SettleFor, so an author's burst of pushes, merges and replies is one round.
            // A person who asked about this head skips the wait; only "again" also skips the
            // checks for a review it has.
            var ask = asked.TryGetValue(key, out var a) && a.Head == pr.HeadSha ? a : default;
            var again = ask.Again;

            if (ask.Head is null && now - pr.UpdatedAt < o.SettleFor)
            {
                return Row(PullRequestReviewState.Waiting, known.Rounds, known.Last,
                    $"settling: reviewed once nothing has happened on it for {o.SettleFor.TotalMinutes:0} minutes");
            }

            var reviews = await client.ListPullRequestReviewsAsync(repository, pr.Number, ct).ConfigureAwait(false);

            if (!reviews.Ok)
            {
                return Row(PullRequestReviewState.Waiting, known.Rounds, known.Last, $"its reviews could not be read: {reviews.Describe()}");
            }

            var ours = PullRequestReviewText.Ours(reviews.Value!, bot);
            var last = ours.Count > 0 ? ours[^1] : null;
            var reviewed = !again && ours.Any(r => r.Sha == pr.HeadSha);
            known = (reviewed || ours.Count >= o.MaxReviewsPerPullRequest ? pr.HeadSha : string.Empty, ours.Count, last);
            seen[key] = known;

            if (reviewed || ours.Count >= o.MaxReviewsPerPullRequest)
            {
                // What was asked is done or cannot be: the page was a pass old.
                asked.TryRemove(key, out _);
            }

            if (!reviewed && ours.Count < o.MaxReviewsPerPullRequest)
            {
                // The head moved, but did the change? A merge of the base into a stacked pull
                // request brings the base's commits and leaves the pull request's own diff as it
                // was: that is no new round.
                var files = await client.ListPullRequestFilesAsync(repository, pr.Number, ct).ConfigureAwait(false);
                var diff = files.Ok ? PullRequestReviewText.DiffHash(files.Value!) : null;

                if (!again && diff is not null && last?.Diff == diff)
                {
                    asked.TryRemove(key, out _);
                    seen[key] = (pr.HeadSha, ours.Count, last);
                    return Row(PullRequestReviewState.Reviewed, ours.Count, last,
                        $"the head moved to {pr.HeadSha[..7]} but the change is the one reviewed at {last.Sha[..7]} (its base was merged in): no new round");
                }

                return await StartOrWaitAsync(repository, pr, bot, ours, o, now, ct, diff).ConfigureAwait(false) switch
                {
                    { } note when note.StartsWith("started", StringComparison.Ordinal) => Row(PullRequestReviewState.Reviewing, ours.Count, last, note),
                    { } note when failed.TryGetValue(key, out var f) && f.Head == pr.HeadSha => Row(PullRequestReviewState.Failed, ours.Count, last, f.Why),
                    var note => Row(PullRequestReviewState.Waiting, ours.Count, last, note),
                };
            }
        }

        return known.Last is { } l && l.Sha == pr.HeadSha
            ? Row(PullRequestReviewState.Reviewed, known.Rounds, l, null)
            : Row(PullRequestReviewState.HandedOver, known.Rounds, known.Last, $"{known.Rounds} reviews: a person takes over");
    }

    /// <summary>Starts a Job for the head, or says why not. A note that starts with "started" is a Job.</summary>
    private async Task<string?> StartOrWaitAsync(
        string repository, GitHubOpenPullRequest pr, string bot, IReadOnlyList<PostedReview> ours, GitHubPullRequestReviewOptions o, DateTimeOffset now, CancellationToken ct, string? diff = null)
    {
        var key = Key(repository, pr.Number);

        if (failed.TryGetValue(key, out var f) && f.Head == pr.HeadSha && now - f.At < RetryFailedAfter)
        {
            return $"failed at {f.At:HH:mm} UTC, asked again after {f.At + RetryFailedAfter:HH:mm}: {f.Why}";
        }

        if (running.Count >= o.MaxConcurrentJobs)
        {
            return $"waiting for a Job slot ({o.MaxConcurrentJobs} at a time)";
        }

        var c = codeFix.CurrentValue;

        if (!launcher.IsAvailable || string.IsNullOrWhiteSpace(c.Image) || string.IsNullOrWhiteSpace(c.ContextRepositoryUrl))
        {
            return "a review runs as a coder Job, and this install has no coder image or no dev-context to give it";
        }

        if (pr.BaseSha.Length < 40 || pr.HeadSha.Length < 40)
        {
            return "GitHub named no head or base commit";
        }

        var attemptId = Guid.CreateVersion7();
        var round = ours.Count + 1;
        var request = Request(attemptId, repository, pr, ours, o, c);
        var json = JsonSerializer.Serialize(request, CodeFixContract.Json);
        var reference = $"{repository}#{pr.Number}";

        try
        {
            var jobName = await launcher.LaunchAsync(
                PullRequestReviewJobSpec.Job(attemptId, reference, o, c),
                job => PullRequestReviewJobSpec.RequestConfigMap(attemptId, c, json, job),
                ct).ConfigureAwait(false);

            asked.TryRemove(key, out _);
            running[key] = new ReviewJob(repository, pr.Number, pr.HeadSha, round, string.Equals(pr.Author.Login, bot, StringComparison.OrdinalIgnoreCase), attemptId, jobName, now, diff);
            failed.TryRemove(key, out _);
            logger.LogInformation("Claude is reviewing {PullRequest} at {Head}, round {Round}, in Job {Job}.", reference, pr.HeadSha[..12], round, jobName);

            return $"started Job {jobName}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The review Job for {PullRequest} could not be started.", reference);
            failed[key] = (pr.HeadSha, now, $"the Job could not be started: {ex.Message}");
            return failed[key].Why;
        }
    }

    private async Task FollowAsync(IGitHubClient client, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var deadline = github.CurrentValue.PullRequestReview.Deadline + Grace;
        var any = false;

        foreach (var (key, job) in running.ToArray())
        {
            try
            {
                var observed = await launcher.ObserveAsync(job.JobName, ct).ConfigureAwait(false);

                if (observed.Phase is CodeFixJobPhase.Pending or CodeFixJobPhase.Running)
                {
                    if (now - job.StartedAt > deadline)
                    {
                        await EndAsync(key, job, "the Job did not end within its deadline", ct).ConfigureAwait(false);
                        any = true;
                    }

                    continue;
                }

                var log = observed.Phase == CodeFixJobPhase.Missing ? null : await launcher.ReadResultLogAsync(job.JobName, ct).ConfigureAwait(false);
                var parsed = CodeFixResultParser.ParsePullRequestReview(log, job.AttemptId);

                if (parsed.Result is not { } result)
                {
                    await EndAsync(key, job, observed.Phase == CodeFixJobPhase.Missing ? "the Job is gone and left no answer" : $"the Job's answer could not be read: {parsed.Violation}", ct).ConfigureAwait(false);
                }
                else if (result.Outcome != "reviewed")
                {
                    await EndAsync(key, job, $"Claude did not finish ({result.Outcome}){(result.Error is { } e ? $": {e}" : string.Empty)}", ct).ConfigureAwait(false);
                }
                else
                {
                    var posted = await PostAsync(client, job, result, ct).ConfigureAwait(false);
                    await EndAsync(key, job, posted, ct).ConfigureAwait(false);
                }

                any = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Following the review Job {Job} failed.", job.JobName);
            }
        }

        if (any)
        {
            // The page shows the review at once, not after the next list.
            lastList = DateTimeOffset.MinValue;
        }
    }

    /// <summary>Posts the review; null when it was posted, else why not. A refused comment line is retried once with every comment in the text.</summary>
    private async Task<string?> PostAsync(IGitHubClient client, ReviewJob job, PullRequestReviewResult result, CancellationToken ct)
    {
        var o = github.CurrentValue.PullRequestReview;
        var reviewEvent = PullRequestReviewText.Event(result.Verdict, o.Approve, job.OwnPullRequest);
        var comments = result.Comments.Select(PullRequestReviewText.Comment).ToList();
        var body = PullRequestReviewText.Body(result, job.HeadSha, job.Round, o.MaxReviewsPerPullRequest, diff: job.Diff);

        var first = await client.CreatePullRequestReviewAsync(job.Repository, job.Number, job.HeadSha, reviewEvent, body, comments, ct).ConfigureAwait(false);

        if (first.Ok)
        {
            Remember(job, first.Value!, result);
            return null;
        }

        if (first.Outcome == GitHubOutcome.Rejected && comments.Count > 0)
        {
            // 422: GitHub took a line for one outside the diff after all. The review is not lost:
            // its comments go into the text.
            logger.LogWarning("GitHub refused the review of {Repository}#{Number} with its comments ({Detail}); posting them in the text.", job.Repository, job.Number, first.Describe());
            var all = PullRequestReviewText.Body(result, job.HeadSha, job.Round, o.MaxReviewsPerPullRequest, result.Comments, job.Diff);
            var second = await client.CreatePullRequestReviewAsync(job.Repository, job.Number, job.HeadSha, reviewEvent, all, [], ct).ConfigureAwait(false);

            if (second.Ok)
            {
                Remember(job, second.Value!, result);
                return null;
            }

            return $"GitHub refused the review: {second.Describe()}";
        }

        return $"GitHub refused the review: {first.Describe()}";
    }

    private void Remember(ReviewJob job, GitHubPullRequestReview posted, PullRequestReviewResult result)
    {
        var last = new PostedReview(posted.Id, job.HeadSha, result.Verdict ?? "comment", job.Round, result.Summary, posted.SubmittedAt ?? clock.UtcNow, posted.Url, job.Diff);
        seen[Key(job.Repository, job.Number)] = (job.HeadSha, job.Round, last);
        logger.LogInformation(
            "Reviewed {Repository}#{Number} at {Head}: {Verdict}, {Comments} comments, ${Cost} ({Billing}).",
            job.Repository, job.Number, job.HeadSha[..12], result.Verdict, result.Comments.Count, result.CostUsd, result.Billing);
    }

    private async Task EndAsync(string key, ReviewJob job, string? failure, CancellationToken ct)
    {
        if (!running.TryRemove(new KeyValuePair<string, ReviewJob>(key, job)))
        {
            return;
        }

        if (failure is not null)
        {
            failed[key] = (job.HeadSha, clock.UtcNow, failure);
            logger.LogWarning("The review of {Repository}#{Number} at {Head} failed: {Why}", job.Repository, job.Number, job.HeadSha[..12], failure);
        }

        try
        {
            await launcher.DeleteAsync(job.JobName, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The Job's TTL collects it.
            logger.LogDebug(ex, "The review Job {Job} could not be deleted.", job.JobName);
        }
    }

    internal static PullRequestReviewRequest Request(
        Guid attemptId, string repository, GitHubOpenPullRequest pr, IReadOnlyList<PostedReview> ours, GitHubPullRequestReviewOptions o, CodeFixOptions c) => new()
    {
        AttemptId = attemptId,
        Budget = new InvestigateBudget(o.MaxCostUsd, (int)o.Deadline.TotalSeconds, o.MaxTurns),
        Context = new CodeFixContextRef(c.ContextRepositoryUrl, string.IsNullOrWhiteSpace(c.ContextRepositoryRef) ? "main" : c.ContextRepositoryRef),
        Repository = new PullRequestReviewRepository(repository, $"{o.CloneBaseUrl.TrimEnd('/')}/{repository}", pr.BaseRef),
        PullRequest = new PullRequestReviewSubject(
            pr.Number,
            Cap(pr.Url, 512),
            Cap(string.IsNullOrWhiteSpace(pr.Title) ? "(no title)" : pr.Title, 512),
            Cap(string.IsNullOrWhiteSpace(pr.Author.Login) ? "ghost" : pr.Author.Login, 100),
            pr.Body is null ? null : Cap(pr.Body, 20_000),
            Cap(pr.BaseRef, 255),
            pr.BaseSha,
            Cap(string.IsNullOrWhiteSpace(pr.HeadRef) ? "head" : pr.HeadRef, 255),
            pr.HeadSha,
            pr.Draft),
        PreviousReviews = [.. ours.TakeLast(5).Select(r => new PullRequestReviewPrevious(r.Sha, r.Verdict, Cap(r.Summary, 4000), []))],
    };

    private static string Cap(string text, int max) =>
        text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];

    private static string Key(string repository, int number) => $"{repository.Trim()}#{number}";
}
