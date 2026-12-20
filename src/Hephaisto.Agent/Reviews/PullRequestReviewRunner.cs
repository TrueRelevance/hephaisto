using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Hephaisto.Agent.CodeFix;
using Hephaisto.Agent.CodeFix.Contract;
using Hephaisto.Agent.GitHub;
using Hephaisto.Core.Abstractions;
using Hephaisto.Core.Planning;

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

    /// <summary>
    /// Stacked on another open pull request - its base branch is that one's head - which is not
    /// approved on its current head yet: not reviewed until it is, or until it is merged (rc26).
    /// </summary>
    WaitingForBase = 9,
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
/// <param name="Second">The newest second opinion (#343), beside <paramref name="Last"/>.</param>
/// <param name="Labels">Its labels on GitHub as the pass read them, before the pass's own writes (rc27).</param>
/// <param name="Light">Every file it changes is on its repository's list for a light review (#362): one advisory round.</param>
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
    DateTimeOffset? ClosedAt = null,
    PostedReview? Second = null,
    IReadOnlyList<BoardLabel>? Labels = null,
    bool Light = false)
{
    public string Reference => $"{Repository}#{Number}";

    public PullRequestReviewGroup Group => State switch
    {
        PullRequestReviewState.Ready or PullRequestReviewState.HandedOver => PullRequestReviewGroup.ReadyForYou,
        PullRequestReviewState.Waiting or PullRequestReviewState.Reviewing or PullRequestReviewState.Failed or PullRequestReviewState.WaitingForBase => PullRequestReviewGroup.InReview,
        PullRequestReviewState.Reviewed => PullRequestReviewGroup.AuthorsTurn,
        PullRequestReviewState.Skipped => PullRequestReviewGroup.Skipped,
        _ => PullRequestReviewGroup.Done,
    };
}

/// <summary>What the console and the API show: the open pull requests of every listed repository, as last read.</summary>
/// <param name="Problems">A repository that could not be listed, in GitHub's words.</param>
/// <param name="Queue">The developer machine's line of reviews as the pass left it (rc23).</param>
public sealed record PullRequestReviewSnapshot(bool Enabled, DateTimeOffset? ReadAt, IReadOnlyList<PullRequestReviewRow> Rows, IReadOnlyList<string> Problems, string? BotLogin,
    ReviewQueue? Queue = null)
{
    public static readonly PullRequestReviewSnapshot Off = new(false, null, [], [], null);
}

/// <summary>One review waiting for a place on the developer machine (rc23).</summary>
/// <param name="Reference">The pull request, <c>owner/repo#12</c>.</param>
/// <param name="Second">A second opinion, not the reviewer's review.</param>
/// <param name="First">A pull request's first review: it goes before everything else.</param>
public sealed record ReviewInLine(string Reference, bool Second, DateTimeOffset Since, bool First);

/// <summary>
/// The developer machine's line of reviews (rc23), so a person can tell how long they wait: its
/// places, the reviews running there, those waiting in the order the places go to them, and how
/// long a review took lately.
/// </summary>
/// <param name="Typical">The median time of the last reviews finished on the developer machine; null before the first.</param>
public sealed record ReviewQueue(int Places, int Running, IReadOnlyList<ReviewInLine> Waiting, TimeSpan? Typical)
{
    public static readonly ReviewQueue Empty = new(0, 0, [], null);

    /// <summary>The place in line, from 1, of a pull request's review or second opinion; null when it does not wait.</summary>
    public int? Position(string reference, bool second)
    {
        for (var i = 0; i < Waiting.Count; i++)
        {
            if (Waiting[i].Second == second && string.Equals(Waiting[i].Reference, reference, StringComparison.OrdinalIgnoreCase))
            {
                return i + 1;
            }
        }

        return null;
    }

    /// <summary>
    /// About how long until the review at <paramref name="position"/> starts: one typical review
    /// for every full set of places ahead of it, the running ones included. Null without a typical time.
    /// </summary>
    public TimeSpan? StartsIn(int position) =>
        Typical is { } t && Places > 0 ? t * Math.Floor((Running + position - 1) / (double)Places) : null;

    /// <summary>About how long until every waiting review has finished.</summary>
    public TimeSpan? ClearsIn => Waiting.Count == 0 ? TimeSpan.Zero
        : Typical is { } t && Places > 0 ? t * Math.Ceiling((Running + Waiting.Count) / (double)Places) : null;
}

/// <summary>One review of one head, on the developer machine (#343; rc25: nowhere else).</summary>
internal sealed record ReviewJob(string Repository, int Number, string HeadSha, int Round, bool OwnPullRequest, Guid AttemptId, DateTimeOffset StartedAt, string? Diff = null)
{
    public ReviewAuthor By { get; init; } = new(string.Empty, ReviewerModels.CoderDefault.Name, true);

    public bool Second => By.Second;

    /// <summary>What the runner is handed.</summary>
    public PullRequestReviewRequest? Request { get; init; }

    /// <summary>A light review (#362): posted as a comment, the pull request's one round.</summary>
    public bool Light { get; init; }
}

/// <summary>What this process last read of a pull request's reviews.</summary>
/// <param name="Head">The head with nothing left to do; anything else is read again.</param>
/// <param name="Light">Its change, as last read, gets a light review (#362).</param>
internal sealed record KnownReviews(string? Head, int Rounds, PostedReview? Last, PostedReview? Second, bool Light = false)
{
    public static readonly KnownReviews None = new(null, 0, null, null);
}

/// <summary>
/// The pull request reviewer (v0.16.0): every open pull request of the listed repositories gets
/// one review per head from a read-only session on the developer machine (#343), posted on GitHub from the agent's account,
/// until <see cref="GitHubPullRequestReviewOptions.MaxReviewsPerPullRequest"/> - then a person
/// takes over.
/// </summary>
/// <remarks>
/// <para>
/// <b>Level-triggered, as the issue poller is.</b> A pass states what should be true - every open
/// pull request's head has a review of Hephaisto's, or a reason not to - and makes it so. Nothing
/// of a pull request is stored: the reviews on GitHub carry a marker (<see cref="PullRequestReviewText"/>),
/// and the running reviews are in memory. A restart forgets a running review, whose answer is
/// then refused; the next pass sees the head without a review and starts another.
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
    IClock clock,
    ILogger<PullRequestReviewRunner> logger,
    IReviewerSettings? settings = null,
    RunnerReviews? onRunner = null,
    GitHubWakeups? wakeups = null) : BackgroundService
{
    /// <summary>Beyond a session's deadline, before a review that never ended is given up on.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(3);

    /// <summary>How long a merged or closed pull request stays on the page, in its last section.</summary>
    public static readonly TimeSpan ShowClosedFor = TimeSpan.FromDays(7);

    /// <summary>A head whose Job failed is not asked about again sooner. A failure that repeats on every pass is a bill.</summary>
    public static readonly TimeSpan RetryFailedAfter = TimeSpan.FromHours(1);

    /// <summary>slot -> its review: the pull request's key, and its key and <see cref="SecondSlot"/> for a second opinion.</summary>
    private readonly ConcurrentDictionary<string, ReviewJob> running = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>slot -> (head, when, why) of the newest failed review.</summary>
    private readonly ConcurrentDictionary<string, (string Head, DateTimeOffset At, string Why)> failed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>key -> the head whose review this process saw, so an unchanged head costs no read of its reviews.</summary>
    private readonly ConcurrentDictionary<string, KnownReviews> seen = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A second opinion's slot is the pull request's key and this.</summary>
    internal const string SecondSlot = " second";

    /// <summary>Who reviews, as read at the start of the pass.</summary>
    private ReviewerChoice choice = ReviewerChoice.Default;

    /// <summary>
    /// key -> the head a person asked about, until its Job starts: <c>Again</c> reviews it even when
    /// it has its review (#341); otherwise only its settle wait is skipped (#342).
    /// </summary>
    private readonly ConcurrentDictionary<string, (string Head, bool Again)> asked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The reviews - reviewer's or second opinion, by slot - that found the developer machine full or
    /// were held back, this pass and the one before, with since when they wait. A freed place goes to
    /// the one that waited longest, except that a pull request's first review goes before everything
    /// else (CaitSegmentManager#113, rc20). Before rc21 every reviewer's review went first, and with
    /// an agent pushing to ten pull requests one was always waiting: no second opinion started for
    /// half a day (planning#235, 2026-12-11). Read and written only in a pass, under <see cref="gate"/>.
    /// </summary>
    private Dictionary<string, Waiting> waiting = new(StringComparer.OrdinalIgnoreCase);

    private Dictionary<string, Waiting> waitingBefore = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// When Hephaisto last wrote to a pull request - a label, a review, a review request (rc23) - and
    /// the newest updatedAt that was somebody else's. A write of its own bumps updatedAt like a
    /// person's comment does; counted as activity it restarted SettleFor (rc22's label flapping).
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> ownWriteAt = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, DateTimeOffset> activityAt = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How close to a write of its own an updatedAt counts as that write.</summary>
    internal static readonly TimeSpan OwnWriteSlack = TimeSpan.FromSeconds(15);

    /// <summary>Reviews not posted because their head was outdated when they ended (rc24), since the start.</summary>
    private long outdated;

    internal long Outdated => Interlocked.Read(ref outdated);

    /// <summary>Why GitHub refused commit statuses to this token, once: none is tried again until a restart.</summary>
    private string? statusesRefused;

    /// <summary>The status last shown on GitHub per pull request (rc23): written again only when it changes.</summary>
    private readonly ConcurrentDictionary<string, ReviewStatus> shown = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long the last reviews on the developer machine took, from the ask to the posted review (rc23).</summary>
    private readonly ConcurrentQueue<TimeSpan> took = new();

    private const int TookKept = 20;

    /// <summary>
    /// A second opinion whose own pull request's review runs (rc23): it is not asked for while that
    /// runs, so it is in neither line - kept here so it keeps its place when it is asked again.
    /// </summary>
    private readonly ConcurrentDictionary<string, Waiting> held = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A review waiting for the developer machine: since when, and whether it is a pull request's first review.</summary>
    private sealed record Waiting(DateTimeOffset Since, bool First)
    {
        /// <summary>This one takes a freed place before <paramref name="other"/>.</summary>
        public bool Before(Waiting other) => First != other.First ? First : Since < other.Since;
    }

    private readonly SemaphoreSlim gate = new(1, 1);
    private string? botLogin;

    public PullRequestReviewSnapshot Snapshot { get; private set; } = PullRequestReviewSnapshot.Off;

    /// <summary>A pass changed what the page shows.</summary>
    public event Action? Changed;

    public bool Enabled => github.CurrentValue is { Enabled: true, PullRequestReview.Enabled: true };

    /// <summary>Who reviews now (#343): the reviewer's model and a second opinion's.</summary>
    public ReviewerChoice Reviewer => settings?.Current ?? ReviewerChoice.Default;

    /// <summary>
    /// Changes who reviews (#343), from the next head on: a head that has its review is not
    /// reviewed again because of it - <see cref="ReviewAgainAsync"/> is for that. An approver's.
    /// </summary>
    public async Task<(bool Changed, string Message)> SetReviewerAsync(string? model, string? secondModel, string actor, CancellationToken ct)
    {
        model = ReviewerModels.Normalise(model);
        secondModel = ReviewerModels.Normalise(secondModel);
        var o = github.CurrentValue.PullRequestReview;

        if (settings is null)
        {
            return (false, "this install keeps no reviewer setting");
        }

        if (ReviewerModels.Problem(model, secondModel, o) is { } problem)
        {
            return (false, problem);
        }

        var set = await settings.SetAsync(model, secondModel, actor, ct).ConfigureAwait(false);
        choice = set;
        var second = set.SecondModel is null ? "no second opinion" : $"a second opinion by {ReviewerModels.Resolve(set.SecondModel, o).Name}";
        logger.LogInformation("{Actor} set the pull request reviewer to {Model}, with {Second}.", actor, ReviewerModels.Resolve(set.Model, o).Name, second);
        Changed?.Invoke();

        return (true, $"from the next head on: {ReviewerModels.Resolve(set.Model, o).Name}, {second}");
    }

    private bool Busy(string key) => running.ContainsKey(key) || running.ContainsKey(key + SecondSlot);

    /// <summary>
    /// Whether a round gets a second opinion: the first round of a pull request only, when a second
    /// model is set. On planning#235's ten pull requests (2026-12-14) the second opinion found a few
    /// of the best defects on its first pass and then, on every later head, new small things - and
    /// each of them a new head, so both reviewers ran again. Never for a light review (#362).
    /// </summary>
    private bool SecondWanted(int round, bool light) => choice.SecondModel is not null && round <= 1 && !light;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A first pass soon after startup, then on the interval: Changed of the options is read each time.
        var delay = TimeSpan.FromSeconds(20);

        while (!stoppingToken.IsCancellationRequested)
        {
            // A webhook delivery (#250) ends the wait early, and the pass then lists the pull requests at once.
            bool woken;

            try
            {
                if (wakeups is null)
                {
                    await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
                    woken = false;
                }
                else
                {
                    woken = await wakeups.DelayAsync(GitHubReader.PullRequests, delay, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (Enabled)
            {
                try
                {
                    await PassAsync(stoppingToken, listNow: woken).ConfigureAwait(false);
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

        if (Busy(key))
        {
            return (false, "a review of it is running already");
        }

        if (row.Rounds >= github.CurrentValue.PullRequestReview.MaxRounds(row.Light))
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
            failed.TryRemove(key + SecondSlot, out _);
        }

        logger.LogInformation("{Actor} asked for {PullRequest} to be reviewed {How} at {Head}.",
            actor, row.Reference, again ? "again" : "now", row.HeadSha[..Math.Min(12, row.HeadSha.Length)]);

        await PassAsync(ct, listNow: true).ConfigureAwait(false);

        if (Busy(key))
        {
            return (true, $"reviewing {(again ? "again" : "now")}, round {row.Rounds + 1}");
        }

        // The page's rounds can be a pass old; the pass just read them from GitHub.
        var read = Snapshot.Rows.FirstOrDefault(r => string.Equals(Key(r.Repository, r.Number), key, StringComparison.OrdinalIgnoreCase));

        if (read is { } spent && spent.Rounds >= github.CurrentValue.PullRequestReview.MaxRounds(spent.Light))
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

        if (settings is not null)
        {
            choice = await settings.ReadAsync(ct).ConfigureAwait(false);
        }

        var rows = new List<PullRequestReviewRow>();
        var problems = new List<string>();
        var now = clock.UtcNow;
        var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var decided = new List<(GitHubOpenPullRequest Pr, PullRequestReviewRow Row)>();

        // repository#head branch -> its open pull request: a pull request whose base branch is one of
        // them is stacked on it (rc26). Filled from a list before any of the list is decided.
        var heads = new Dictionary<string, GitHubOpenPullRequest>(StringComparer.OrdinalIgnoreCase);

        void KnowHeads(string repository, GitHubOpenPullRequest pr)
        {
            if (pr.HeadRepository is null || string.Equals(pr.HeadRepository, repository, StringComparison.OrdinalIgnoreCase))
            {
                heads.TryAdd($"{repository}#{pr.HeadRef}", pr);
            }
        }

        // What waited last pass still holds younger reviews back until it started: the pass can
        // reach a younger review before the one that waited longer.
        waitingBefore = waiting;
        waiting = new Dictionary<string, Waiting>(StringComparer.OrdinalIgnoreCase);

        async Task TakeOpenAsync(string repository, GitHubOpenPullRequest pr)
        {
            var key = Key(repository, pr.Number);
            open.Add(key);

            // A quiet pull request leaves its labels as they are: one that waits for a person
            // keeps its ready label while it waits.
            if (Quiet(pr, o, now) is { } quiet && !Busy(key) && !asked.ContainsKey(key))
            {
                var known = seen.TryGetValue(key, out var k) ? k : KnownReviews.None;
                rows.Add(new PullRequestReviewRow(repository, pr.Number, pr.Title, pr.Url, pr.Author.Login, pr.Draft, pr.HeadSha, pr.UpdatedAt,
                    PullRequestReviewState.Skipped, known.Rounds, known.Last, quiet, Second: known.Second, Labels: pr.LabelsWithColors));
                return;
            }

            var stackedOn = heads.GetValueOrDefault($"{repository}#{pr.BaseRef}") is { } b && b.Number != pr.Number ? b : null;
            var row = await DecideAsync(client, repository, pr, stackedOn, bot, o, now, ct).ConfigureAwait(false);
            row = await KeepReadyLabelAsync(client, pr, row, o, ct).ConfigureAwait(false) with { Labels = pr.LabelsWithColors };
            rows.Add(row);
            decided.Add((pr, row));
        }

        void TakeFinished(string repository, GitHubOpenPullRequest pr)
        {
            if (pr.ClosedAt is not { } at || now - at > ShowClosedFor)
            {
                return;
            }

            var known = seen.TryGetValue(Key(repository, pr.Number), out var k) ? k : KnownReviews.None;
            rows.Add(new PullRequestReviewRow(
                repository, pr.Number, pr.Title, pr.Url, pr.Author.Login, pr.Draft, pr.HeadSha, pr.UpdatedAt,
                pr.MergedAt is null ? PullRequestReviewState.Closed : PullRequestReviewState.Merged,
                known.Rounds, known.Last, null, pr.ClosedAt, known.Second, pr.LabelsWithColors));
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
                KnowHeads(f.Repository, f.PullRequest);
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
                KnowHeads(repository, pr);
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

        // Where both reviews stand, on GitHub (rc23): after the pass, so the place in line is this pass's.
        var line = Queue(o);

        if (o.StatusLabels || o.CommitStatuses)
        {
            foreach (var (pr, row) in decided)
            {
                await KeepStatusAsync(client, pr, row, line, o, ct).ConfigureAwait(false);
            }
        }

        // What closed is forgotten: its next life is a new pull request.
        foreach (var key in seen.Keys.Where(k => !open.Contains(k)).ToList())
        {
            seen.TryRemove(key, out _);
            failed.TryRemove(key, out _);
            failed.TryRemove(key + SecondSlot, out _);
            ownWriteAt.TryRemove(key, out _);
            activityAt.TryRemove(key, out _);
            shown.TryRemove(key, out _);
            held.TryRemove(key + SecondSlot, out _);
        }

        foreach (var key in asked.Keys.Where(k => !open.Contains(k)).ToList())
        {
            asked.TryRemove(key, out _);
        }

        Snapshot = new PullRequestReviewSnapshot(true, now, [.. rows.OrderBy(r => r.Group).ThenByDescending(r => r.ClosedAt ?? r.UpdatedAt)], problems, bot, line);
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
        // A second opinion on the same head that asks for changes keeps it with the author.
        if (row.State == PullRequestReviewState.Reviewed && row.Last is { Verdict: "approve" } last
            && !(row.Second is { } second && second.Sha == last.Sha && ReviewVerdicts.Of(second.Verdict) != ReviewVerdicts.Approve))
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

        Wrote(row.Reference);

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
        IGitHubClient client, string repository, GitHubOpenPullRequest pr, GitHubOpenPullRequest? stackedOn, string bot, GitHubPullRequestReviewOptions o, DateTimeOffset now,
        CancellationToken ct)
    {
        var key = Key(repository, pr.Number);
        var known = seen.TryGetValue(key, out var s) ? s : KnownReviews.None;
        PullRequestReviewRow Row(PullRequestReviewState state, string? note) =>
            new(repository, pr.Number, pr.Title, pr.Url, pr.Author.Login, pr.Draft, pr.HeadSha, pr.UpdatedAt, state, known.Rounds, known.Last, note, Second: known.Second, Light: known.Light);

        if (pr.Draft && !o.IncludeDrafts)
        {
            return Row(PullRequestReviewState.Skipped, "a draft: reviewed once it is ready");
        }

        if (o.SkipAuthors.Contains(pr.Author.Login, StringComparer.OrdinalIgnoreCase))
        {
            return Row(PullRequestReviewState.Skipped, $"opened by {pr.Author.Login}, whom this install does not review");
        }

        if (RunningOf(key).FirstOrDefault() is { } job)
        {
            if ((waiting.GetValueOrDefault(key + SecondSlot) ?? waitingBefore.GetValueOrDefault(key + SecondSlot)) is { } wait)
            {
                held[key + SecondSlot] = wait;
            }

            return Row(PullRequestReviewState.Reviewing, RunningNote(key)) with { Rounds = job.Round - 1 };
        }

        // A stacked pull request waits for the one below it (rc26): every fix there was merged up
        // into it and started a round of its own (planning#235: Cait#415's rounds 12-14 were such
        // merges). It is reviewed once the base's newest review approves the base's current head,
        // or the base is merged - then it is no longer an open pull request's head.
        if (stackedOn is not null && !ApprovedAtHead(Key(repository, stackedOn.Number), stackedOn.HeadSha))
        {
            return Row(PullRequestReviewState.WaitingForBase,
                $"stacked on #{stackedOn.Number} ({stackedOn.HeadRef}): reviewed once #{stackedOn.Number}'s newest review approves its head, or it is merged");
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

            if (ask.Head is null && now - ActivityAt(key, pr) < o.SettleFor)
            {
                return Row(PullRequestReviewState.Waiting, $"settling: reviewed once nothing has happened on it for {o.SettleFor.TotalMinutes:0} minutes");
            }

            var reviews = await client.ListPullRequestReviewsAsync(repository, pr.Number, ct).ConfigureAwait(false);

            if (!reviews.Ok)
            {
                return Row(PullRequestReviewState.Waiting, $"its reviews could not be read: {reviews.Describe()}");
            }

            var ours = PullRequestReviewText.Ours(reviews.Value!, bot);
            var rounds = Rounds(ours);
            var atHead = again ? [] : ours.Where(r => r.Sha == pr.HeadSha).ToList();
            var reviewed = atHead.Any(r => !r.Second);
            var round = reviewed ? atHead.First(r => !r.Second).Round : rounds + 1;

            // A light review (#362): in a repository with light paths, a change whose every file is on
            // them gets one round, no second opinion, and a comment for a verdict. Its files are read
            // for that, whatever else happens to the head; one that cannot be read waits.
            GitHubResult<GitHubPullRequestFiles>? listed = null;
            var light = false;

            if (o.LightPaths(repository) is { Count: > 0 } paths)
            {
                var read = await client.ListPullRequestFilesAsync(repository, pr.Number, ct).ConfigureAwait(false);

                if (!read.Ok)
                {
                    return Row(PullRequestReviewState.Waiting, $"its changed files could not be read: {read.Describe()}");
                }

                listed = read;
                light = GitHubPullRequestReviewOptions.AllLight(read.Value!, paths);
            }

            // A second opinion (#343) is asked for a pull request's first round only - or later for
            // the same head, in the same round - and never holds the pull request up: one that
            // cannot be had is left out for that head.
            var secondDone = !SecondWanted(round, light) || atHead.Any(r => r.Second)
                || (failed.TryGetValue(key + SecondSlot, out var sf) && sf.Head == pr.HeadSha);
            var spent = !reviewed && rounds >= o.MaxRounds(light);
            var settled = (reviewed && secondDone) || spent;
            known = new KnownReviews(settled ? pr.HeadSha : string.Empty, rounds, ours.LastOrDefault(r => !r.Second), ours.LastOrDefault(r => r.Second), light);
            seen[key] = known;

            if (settled)
            {
                // What was asked is done or cannot be: the page was a pass old.
                asked.TryRemove(key, out _);
            }
            else
            {
                string? diff = null;

                if (!reviewed)
                {
                    // The head moved, but did the change? A merge of the base into a stacked pull
                    // request brings the base's commits and leaves the pull request's own diff as it
                    // was: that is no new round.
                    var files = listed ?? await client.ListPullRequestFilesAsync(repository, pr.Number, ct).ConfigureAwait(false);
                    diff = files.Ok ? PullRequestReviewText.DiffHash(files.Value!) : null;

                    if (!again && diff is not null && known.Last is { } last && last.Diff == diff)
                    {
                        asked.TryRemove(key, out _);
                        seen[key] = known = known with { Head = pr.HeadSha };
                        return Row(PullRequestReviewState.Reviewed,
                            $"the head moved to {pr.HeadSha[..7]} but the change is the one reviewed at {last.Sha[..7]} (its base was merged in): no new round");
                    }
                }

                var note = reviewed ? null : await StartOrWaitAsync(client, repository, pr, bot, ours, o, now, round, second: false, diff, light, ct).ConfigureAwait(false);

                if (!reviewed && running.TryGetValue(key, out var started) && started.HeadSha == pr.HeadSha && started.Round == round)
                {
                    await RequestOwnReviewAsync(client, repository, pr, bot, o, ct).ConfigureAwait(false);
                }

                if (!secondDone)
                {
                    var secondNote = await StartOrWaitAsync(client, repository, pr, bot, ours, o, now, round, second: true, diff, light, ct).ConfigureAwait(false);
                    note ??= secondNote;
                }

                if (RunningOf(key).Any())
                {
                    return Row(PullRequestReviewState.Reviewing, RunningNote(key));
                }

                if (reviewed)
                {
                    // Its second opinion waits for a place: still in Hephaisto's review, not the
                    // author's or the person's. Ready here put the ready label on, the label bumped
                    // the pull request's updatedAt, the next pass found it settling and took the label
                    // off again - and the second opinion got one pass in every SettleFor to start
                    // (planning#235, 2026-12-11: Cait#412, CaitApiExport#50 and #51 flapped every
                    // 5.5 minutes for an hour). A second opinion that cannot be had at all is in
                    // failed, so secondDone, and does not come here.
                    return Row(PullRequestReviewState.Waiting, note);
                }

                return failed.TryGetValue(key, out var f) && f.Head == pr.HeadSha
                    ? Row(PullRequestReviewState.Failed, f.Why)
                    : Row(PullRequestReviewState.Waiting, note);
            }
        }

        // A light review is advice (#362): whatever it found, the pull request is a person's after it.
        return known.Last is { } l && l.Sha == pr.HeadSha
            ? known.Light && ReviewVerdicts.Of(l.Verdict) != ReviewVerdicts.Approve
                ? Row(PullRequestReviewState.HandedOver, "a light review, advisory: a person takes over")
                : Row(PullRequestReviewState.Reviewed, null)
            : Row(PullRequestReviewState.HandedOver, known.Light ? "its light review is done: a person takes over" : $"{known.Rounds} reviews: a person takes over");
    }

    /// <summary>
    /// The agent's account as a pending reviewer of a round that started: the pull request shows who
    /// is reviewing it, and the request is answered by the review that is posted. Best effort - a
    /// refused request costs the round nothing.
    /// </summary>
    private async Task RequestOwnReviewAsync(IGitHubClient client, string repository, GitHubOpenPullRequest pr, string bot, GitHubPullRequestReviewOptions o, CancellationToken ct)
    {
        if (!o.RequestReview || string.Equals(pr.Author.Login, bot, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Wrote(Key(repository, pr.Number));
        var requested = await client.RequestReviewersAsync(repository, pr.Number, [bot], ct).ConfigureAwait(false);

        if (!requested.Ok)
        {
            logger.LogWarning("Could not request {Bot} as a reviewer of {Repository}#{Number}: {Detail}", bot, repository, pr.Number, requested.Describe());
        }
    }

    /// <summary>
    /// Whether the pull request's newest review - as this process last read it - approves its head,
    /// with no second opinion on the same head asking for changes: what makes it ready.
    /// </summary>
    private bool ApprovedAtHead(string key, string head) =>
        seen.TryGetValue(key, out var k) && k.Last is { Verdict: ReviewVerdicts.Approve } last && last.Sha == head
        && !(k.Second is { } second && second.Sha == head && ReviewVerdicts.Of(second.Verdict) != ReviewVerdicts.Approve);

    /// <summary>The rounds a pull request had: a second opinion shares its round with the reviewer's.</summary>
    internal static int Rounds(IReadOnlyList<PostedReview> ours) => ours.Count == 0 ? 0 : ours.Max(r => r.Round);

    private IEnumerable<ReviewJob> RunningOf(string key) =>
        new[] { key, key + SecondSlot }.Select(slot => running.TryGetValue(slot, out var j) ? j : null).OfType<ReviewJob>();

    private string RunningNote(string key) => string.Join("; ", RunningOf(key).Select(j =>
        $"{j.By.Name}{(j.Second ? " (second opinion)" : null)} since {j.StartedAt:HH:mm} UTC, " +
        $"on {onRunner?.Find(j.AttemptId)?.Ask.Runner ?? "the developer machine, not taken yet"}"));

    /// <summary>
    /// Starts the review of one slot - the reviewer's, or the second opinion's - or says why not.
    /// Every model reviews on the developer machine (#346). With no runner there, the review waits
    /// for one (rc25: there is no Job to give it to).
    /// </summary>
    private async Task<string?> StartOrWaitAsync(
        IGitHubClient client, string repository, GitHubOpenPullRequest pr, string bot, IReadOnlyList<PostedReview> ours, GitHubPullRequestReviewOptions o, DateTimeOffset now,
        int round, bool second, string? diff, bool light, CancellationToken ct)
    {
        var key = Key(repository, pr.Number);
        var slot = second ? key + SecondSlot : key;

        if (failed.TryGetValue(slot, out var f) && f.Head == pr.HeadSha && (second || now - f.At < RetryFailedAfter))
        {
            return second ? $"no second opinion on this head: {f.Why}" : $"failed at {f.At:HH:mm} UTC, asked again after {f.At + RetryFailedAfter:HH:mm}: {f.Why}";
        }

        if (pr.BaseSha.Length < 40 || pr.HeadSha.Length < 40)
        {
            return "GitHub named no head or base commit";
        }

        var model = ReviewerModels.Resolve(second ? choice.SecondModel : choice.Model, o);
        var attemptId = Guid.CreateVersion7();
        // The reviewer checks every earlier finding, the first round's second opinion's too (rc26):
        // the author was handed both, and the second opinion does not review again.
        var mineBefore = second ? ours.Where(r => r.Second).ToList() : [.. ours];
        var job = new ReviewJob(repository, pr.Number, pr.HeadSha, round, string.Equals(pr.Author.Login, bot, StringComparison.OrdinalIgnoreCase), attemptId, now, diff)
        {
            By = new ReviewAuthor(model.Id, model.Name, OnRunner: true, second),
            Light = light,
        };

        // Read only for a review that starts: its earlier findings and the author's replies to them (rc24).
        async Task<ReviewJob> Ready(ReviewJob j)
        {
            GitHubResult<IReadOnlyList<GitHubPullRequestReviewComment>>? threads = mineBefore.Count == 0 ? null : await client.ListPullRequestReviewCommentsAsync(repository, pr.Number, ct).ConfigureAwait(false);
            return j with { Request = Request(attemptId, repository, pr, mineBefore, o, codeFix.CurrentValue, threads is { Ok: true, Value: { } read } ? read : null) };
        }

        var mine = waiting.GetValueOrDefault(slot) ?? waitingBefore.GetValueOrDefault(slot) ?? held.GetValueOrDefault(slot) ?? new Waiting(now, First: !second && round == 1);
        mine = mine with { First = !second && round == 1 };

        if (onRunner is null || RunnerAround() is not { } runner)
        {
            waiting[slot] = mine;
            return "waiting for the developer machine: no runner reported lately";
        }

        var free = o.MaxConcurrentJobs - running.Count;

        if (free <= 0)
        {
            waiting[slot] = mine;
            return $"waiting for the developer machine ({o.MaxConcurrentJobs} reviews at a time)";
        }

        // The reviews that waited longer take the free places first; this one starts only if a
        // place is left after them.
        if (Ahead(slot, mine) is { Count: > 0 } ahead && ahead.Count >= free)
        {
            waiting[slot] = mine;
            var first = waiting.GetValueOrDefault(ahead[0]) ?? waitingBefore.GetValueOrDefault(ahead[0]);
            return $"waiting: {Describe(ahead[0])} {(first is { First: true } && !mine.First ? "is a first review" : "waited longer")} and goes first on the developer machine";
        }

        waiting.Remove(slot);
        held.TryRemove(slot, out _);

        job = await Ready(job).ConfigureAwait(false);
        onRunner.Open(new AgentReviewAsk(attemptId, repository, pr.Number, pr.Url, model.Id, model.Name, o.RunnerReasoningEffort, second, round,
            now, now + o.RunnerPickUpWithin, null, null, job.Request!));
        Started(slot, job);
        logger.LogInformation("{Model} is to review {Repository}#{Number} at {Head}, round {Round}{Second}, on the developer machine ({Runner} reported lately).",
            model.Name, repository, pr.Number, pr.HeadSha[..12], round, second ? " (second opinion)" : string.Empty, runner);

        return $"started on the developer machine: {model.Name}";
    }

    /// <summary>The other reviews that wait for the developer machine, have not started and go before <paramref name="mine"/>, first in line first.</summary>
    private List<string> Ahead(string slot, Waiting mine) =>
        [.. waiting.Concat(waitingBefore)
            .Where(w => !string.Equals(w.Key, slot, StringComparison.OrdinalIgnoreCase) && !running.ContainsKey(w.Key) && w.Value.Before(mine))
            .DistinctBy(w => w.Key, StringComparer.OrdinalIgnoreCase)
            .OrderBy(w => w.Value.First ? 0 : 1).ThenBy(w => w.Value.Since)
            .Select(w => w.Key)];

    /// <summary>Remembers a write of Hephaisto's own to a pull request, so the updatedAt it causes is not taken for activity.</summary>
    private void Wrote(string key) => ownWriteAt[key] = clock.UtcNow;

    /// <summary>
    /// When somebody other than Hephaisto last did something on the pull request: its updatedAt,
    /// unless that is a write of Hephaisto's own (within <see cref="OwnWriteSlack"/>), then the
    /// last updatedAt that was not. Unknown after a restart: long ago.
    /// </summary>
    internal DateTimeOffset ActivityAt(string key, GitHubOpenPullRequest pr)
    {
        if (ownWriteAt.TryGetValue(key, out var own) && pr.UpdatedAt >= own - OwnWriteSlack && pr.UpdatedAt <= own + OwnWriteSlack)
        {
            return activityAt.TryGetValue(key, out var before) ? before : DateTimeOffset.MinValue;
        }

        activityAt[key] = pr.UpdatedAt;
        return pr.UpdatedAt;
    }

    /// <summary>Where both reviews of the pull request's head stand, from what this process knows of it.</summary>
    private ReviewStatus StatusOf(GitHubOpenPullRequest pr, PullRequestReviewRow row, ReviewQueue line, GitHubPullRequestReviewOptions o)
    {
        var key = Key(row.Repository, row.Number);
        var head = pr.HeadSha;

        if (row.State is PullRequestReviewState.Skipped or PullRequestReviewState.Closed or PullRequestReviewState.Merged)
        {
            return ReviewStatus.None(head);
        }

        var known = seen.TryGetValue(key, out var k) ? k : KnownReviews.None;
        var reviewerName = ReviewerModels.Resolve(choice.Model, o).Name;
        var settling = row.State == PullRequestReviewState.Waiting && row.Note?.StartsWith("settling", StringComparison.Ordinal) == true;
        var light = running.TryGetValue(key, out var lj) && lj.HeadSha == head ? lj.Light : known.Light;
        var max = o.MaxRounds(light);
        var kind = light ? " (light review)" : null;

        (ReviewStep, string) Reviewer()
        {
            if (row.State == PullRequestReviewState.WaitingForBase)
            {
                return (ReviewStep.WaitsForBase, row.Note ?? "waits for the pull request it is stacked on");
            }

            if (running.TryGetValue(key, out var j) && j.HeadSha == head)
            {
                return (ReviewStep.Reviewing, $"{j.By.Name} reviews it, round {j.Round} of {max}{kind}");
            }

            if (known.Last is { } last && last.Sha == head)
            {
                var step = ReviewStatuses.OfVerdict(last.Verdict);

                // A light review's findings are advice (#362): the pull request is a person's now.
                if (light && step == ReviewStep.ChangesRequested)
                {
                    return (ReviewStep.RoundsUsedUp, "light review, advisory: remarks for a person, who takes over");
                }

                return (step, $"{(step switch { ReviewStep.Approved => "approved: nothing blocking", ReviewStep.ChangesRequested => "changes requested", _ => "remarks, none blocking" })}, round {last.Round} of {max}{kind}");
            }

            if (failed.TryGetValue(key, out var f) && f.Head == head)
            {
                return (ReviewStep.Failed, $"failed, tried again later: {f.Why}");
            }

            if (row.State == PullRequestReviewState.HandedOver)
            {
                return (ReviewStep.RoundsUsedUp, $"{row.Rounds} rounds used up: a person takes over");
            }

            return settling
                ? (ReviewStep.Settling, $"settling: reviewed once nothing has happened on it for {o.SettleFor.TotalMinutes:0} min")
                : (ReviewStep.Queued, $"{reviewerName}: {ReviewStatuses.Queued(line, row.Reference, second: false)}");
        }

        var (reviewer, reviewerText) = Reviewer();
        var round = running.TryGetValue(key, out var r) && r.HeadSha == head ? r.Round
            : known.Last is { } at && at.Sha == head ? at.Round
            : known.Rounds + 1;

        // No second model, a round after the first, the reviewer's rounds used up, or the review waits for its base: no second opinion now.
        if (!SecondWanted(round, light) || reviewer is ReviewStep.RoundsUsedUp or ReviewStep.WaitsForBase)
        {
            return new ReviewStatus(head, reviewer, reviewerText, ReviewStep.None, string.Empty);
        }

        var secondName = ReviewerModels.Resolve(choice.SecondModel, o).Name;
        (ReviewStep, string) Second()
        {
            if (running.TryGetValue(key + SecondSlot, out var j) && j.HeadSha == head)
            {
                return (ReviewStep.Reviewing, $"{j.By.Name} reviews it, round {j.Round}");
            }

            if (known.Second is { } second && second.Sha == head)
            {
                var step = ReviewStatuses.OfVerdict(second.Verdict);
                return (step, $"{secondName}: {(step switch { ReviewStep.Approved => "approved: nothing blocking", ReviewStep.ChangesRequested => "changes requested", _ => "remarks, none blocking" })}");
            }

            if (failed.TryGetValue(key + SecondSlot, out var f) && f.Head == head)
            {
                return (ReviewStep.LeftOut, $"left out on this head: {f.Why}");
            }

            return reviewer switch
            {
                ReviewStep.Settling => (ReviewStep.Settling, $"settling: reviewed once nothing has happened on it for {o.SettleFor.TotalMinutes:0} min"),
                // Not asked for while the head's review runs: its place in line comes after.
                ReviewStep.Reviewing => (ReviewStep.Queued, $"{secondName}: queued, after the review of this head"),
                _ => (ReviewStep.Queued, $"{secondName}: {ReviewStatuses.Queued(line, row.Reference, second: true)}"),
            };
        }

        var (secondStep, secondText) = Second();
        return new ReviewStatus(head, reviewer, reviewerText, secondStep, secondText);
    }

    /// <summary>
    /// Shows where both reviews stand on GitHub (rc23): one label of each group, and a commit status
    /// of each context on the head - written only when it changed since the last pass. Best effort:
    /// a refused write is logged and tried again next pass.
    /// </summary>
    private async Task KeepStatusAsync(IGitHubClient client, GitHubOpenPullRequest pr, PullRequestReviewRow row, ReviewQueue line, GitHubPullRequestReviewOptions o, CancellationToken ct)
    {
        var key = Key(row.Repository, row.Number);
        var status = StatusOf(pr, row, line, o);
        var before = shown.TryGetValue(key, out var b) ? b : null;
        var ok = true;

        if (o.StatusLabels)
        {
            var labels = pr.Labels ?? [];

            foreach (var (step, second) in new[] { (status.Reviewer, false), (status.Second, true) })
            {
                var wanted = ReviewStatuses.Label(step, second);
                var was = before is null ? null : ReviewStatuses.Label(second ? before.Second : before.Reviewer, second);

                // What GitHub lists can be a pass old: what this process wrote last is trusted over it.
                var on = before is not null
                    ? (was is null ? [] : new[] { was })
                    : labels.Where(l => ReviewStatuses.OfGroup(l, second)).ToArray();

                if (wanted is not null && !on.Contains(wanted, StringComparer.OrdinalIgnoreCase))
                {
                    Wrote(key);
                    var put = await client.AddLabelAsync(row.Repository, row.Number, wanted, ct).ConfigureAwait(false);
                    ok &= put.Ok;

                    if (!put.Ok)
                    {
                        logger.LogWarning("The label {Label} could not be put on {PullRequest}: {Why}", wanted, row.Reference, put.Describe());
                    }
                }

                foreach (var stale in on.Where(l => !string.Equals(l, wanted, StringComparison.OrdinalIgnoreCase)))
                {
                    Wrote(key);
                    var taken = await client.RemoveLabelAsync(row.Repository, row.Number, stale, ct).ConfigureAwait(false);
                    ok &= taken.Ok || taken.Outcome == GitHubOutcome.NotFound;
                }
            }
        }

        if (o.CommitStatuses && statusesRefused is null)
        {
            var target = string.IsNullOrWhiteSpace(codeFix.CurrentValue.ConsoleBaseUrl) ? null : codeFix.CurrentValue.ConsoleBaseUrl.TrimEnd('/') + "/agents";

            foreach (var (step, text, beforeStep, beforeText, context) in new[]
            {
                (status.Reviewer, status.ReviewerText, before?.Reviewer, before?.ReviewerText, ReviewStatuses.ReviewerContext),
                (status.Second, status.SecondText, before?.Second, before?.SecondText, ReviewStatuses.SecondContext),
            })
            {
                if (ReviewStatuses.CommitState(step) is not { } state
                    || (before?.Head == status.Head && beforeStep == step && beforeText == text))
                {
                    continue;
                }

                var set = await client.SetCommitStatusAsync(row.Repository, status.Head, state, text, context, target, ct).ConfigureAwait(false);
                ok &= set.Ok;

                if (set.Outcome is GitHubOutcome.Unauthorized or GitHubOutcome.NotFound)
                {
                    statusesRefused = set.Describe();
                    logger.LogWarning("GitHub refused a commit status on {PullRequest} ({Why}): the token lacks commit statuses; none is set until a restart.", row.Reference, statusesRefused);
                    break;
                }

                if (!set.Ok)
                {
                    logger.LogWarning("The commit status {Context} could not be set on {PullRequest}: {Why}", context, row.Reference, set.Describe());
                }
            }
        }

        if (ok)
        {
            shown[key] = status;
        }
    }

    /// <summary>The line as this pass left it: what waits and has not started, first in line first.</summary>
    private ReviewQueue Queue(GitHubPullRequestReviewOptions o)
    {
        var line = waiting
            .Where(w => !running.ContainsKey(w.Key))
            .OrderBy(w => w.Value.First ? 0 : 1).ThenBy(w => w.Value.Since)
            .Select(w => w.Key.EndsWith(SecondSlot, StringComparison.Ordinal)
                ? new ReviewInLine(w.Key[..^SecondSlot.Length], true, w.Value.Since, w.Value.First)
                : new ReviewInLine(w.Key, false, w.Value.Since, w.Value.First))
            .ToList();
        var times = took.ToArray().Order().ToArray();
        TimeSpan? typical = times.Length == 0 ? null : times[times.Length / 2];

        return new ReviewQueue(o.MaxConcurrentJobs, running.Count, line, typical);
    }

    /// <summary>A slot for a person: "the review of owner/repo#12" or "the second opinion on owner/repo#12".</summary>
    private static string Describe(string slot) =>
        slot.EndsWith(SecondSlot, StringComparison.Ordinal) ? $"the second opinion on {slot[..^SecondSlot.Length]}" : $"the review of {slot}";

    private void Started(string slot, ReviewJob job)
    {
        asked.TryRemove(Key(job.Repository, job.Number), out _);
        running[slot] = job;
        failed.TryRemove(slot, out _);
    }

    /// <summary>A runner that reported lately, while coding agents are on; otherwise null.</summary>
    private string? RunnerAround()
    {
        using var scope = scopes.CreateScope();
        return scope.ServiceProvider.GetService<Agents.IRunnerPresence>()?.FreshRunner();
    }

    private async Task FollowAsync(IGitHubClient client, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var o = github.CurrentValue.PullRequestReview;
        var any = false;

        foreach (var (slot, job) in running.ToArray())
        {
            try
            {
                any |= await FollowRunnerAsync(client, slot, job, o, now, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Following the review of {Repository}#{Number} on the developer machine failed.", job.Repository, job.Number);
            }
        }

        if (any)
        {
            // The page shows the review at once, not after the next list.
            lastList = DateTimeOffset.MinValue;
        }
    }

    /// <summary>
    /// A review with the runner: posted once it answers. One nobody took within
    /// <see cref="GitHubPullRequestReviewOptions.RunnerPickUpWithin"/> is asked again by the next
    /// pass, as a new attempt; one that failed there or was not answered in time fails for its
    /// head, and is asked again after <see cref="RetryFailedAfter"/>.
    /// </summary>
    private async Task<bool> FollowRunnerAsync(IGitHubClient client, string slot, ReviewJob job, GitHubPullRequestReviewOptions o, DateTimeOffset now, CancellationToken ct)
    {
        var state = onRunner?.Find(job.AttemptId);

        if (state is { Answer: { Outcome: "reviewed" } answer })
        {
            var posted = await PostAsync(client, job, ResultOf(job, answer), ct).ConfigureAwait(false);
            await EndAsync(slot, job, posted, ct).ConfigureAwait(false);
            return true;
        }

        // Nobody took it in time: the ask is renewed by the next pass, which still finds the head unreviewed.
        if (state is { Ask.PickedUpAt: null, Answer: null } && now - job.StartedAt > o.RunnerPickUpWithin)
        {
            await EndAsync(slot, job, null, ct).ConfigureAwait(false);
            return true;
        }

        var why = state switch
        {
            null => "the review was lost on the way",
            { Answer: { } refused } => $"it failed on {state.Value.Ask.Runner ?? "the developer machine"}: {Cap(refused.Error ?? "no reason given", 300)}",
            { Ask.PickedUpAt: { } at } when now - at > o.RunnerDeadline + Grace => $"{state.Value.Ask.Runner} did not answer within {o.RunnerDeadline.TotalMinutes:0} minutes",
            _ => null,
        };

        if (why is null)
        {
            return false;
        }

        await EndAsync(slot, job, $"{job.By.Name}: {why}", ct).ConfigureAwait(false);
        return true;
    }

    private static PullRequestReviewResult ResultOf(ReviewJob job, RunnerReviewAnswer a) => new()
    {
        AttemptId = job.AttemptId,
        Outcome = "reviewed",
        Verdict = a.Verdict,
        Summary = a.Summary ?? string.Empty,
        Comments = a.Comments ?? [],
        HeadSha = job.HeadSha,
        CostUsd = 0m,
        Billing = "subscription",
        Turns = a.Turns ?? 0,
        SessionId = null,
        ContextSha = null,
        Error = null,
        DeniedToolCalls = [],
    };

    /// <summary>Posts the review; null when it was posted, else why not. A refused comment line is retried once with every comment in the text.</summary>
    private async Task<string?> PostAsync(IGitHubClient client, ReviewJob job, PullRequestReviewResult result, CancellationToken ct)
    {
        var o = github.CurrentValue.PullRequestReview;

        // Two verdicts (rc24): a "comment" of an older prompt asks for changes. An approval may carry
        // non-blocking remarks (rc26); the runner made one that names a blocking finding ask for changes.
        result = result with { Verdict = ReviewVerdicts.Of(result.Verdict) };

        // A review of a head that is no longer the pull request's (rc24): the author pushed while it
        // ran. It is not posted and costs no round - 20 of 150 reviews on 2026-12-11 were such - and
        // the new head gets its own. A head GitHub cannot say is taken as current.
        var head = await client.GetPullRequestHeadAsync(job.Repository, job.Number, ct).ConfigureAwait(false);

        if (head is { Ok: true, Value: { Length: >= 40 } now } && !string.Equals(now, job.HeadSha, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogInformation(
                "Not posted: the review of {Repository}#{Number} by {Model}{Second} is of {Head}, and the pull request moved on to {Now} while it ran; the new head is reviewed instead.",
                job.Repository, job.Number, job.By.Name, job.Second ? " (second opinion)" : string.Empty, job.HeadSha[..12], now[..12]);
            Interlocked.Increment(ref outdated);
            return null;
        }

        // A second opinion is advice beside the review that counts, and a light review (#362) advice
        // altogether: a comment, whatever its verdict.
        var reviewEvent = job.Second || job.Light ? GitHubReviewEvent.Comment : PullRequestReviewText.Event(result.Verdict, o.Approve, job.OwnPullRequest);
        var comments = result.Comments.Select(PullRequestReviewText.Comment).ToList();
        var body = PullRequestReviewText.Body(result, job.HeadSha, job.Round, o.MaxRounds(job.Light), diff: job.Diff, by: job.By, light: job.Light);

        Wrote(Key(job.Repository, job.Number));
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
            var all = PullRequestReviewText.Body(result, job.HeadSha, job.Round, o.MaxRounds(job.Light), result.Comments, job.Diff, job.By, job.Light);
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
        var key = Key(job.Repository, job.Number);

        took.Enqueue(clock.UtcNow - job.StartedAt);

        while (took.Count > TookKept && took.TryDequeue(out _))
        {
        }

        var review = new PostedReview(posted.Id, job.HeadSha, result.Verdict ?? "comment", job.Round, result.Summary, posted.SubmittedAt ?? clock.UtcNow, posted.Url, job.Diff,
            job.By.MarkerModel, job.Second);
        var known = seen.TryGetValue(key, out var k) ? k : KnownReviews.None;

        // The head is done once its second opinion is running or not wanted; one still to start
        // keeps it open, and the next pass reads it again.
        var settled = !SecondWanted(job.Round, job.Light) || running.ContainsKey(key + SecondSlot);
        seen[key] = job.Second
            ? known with { Second = review }
            : known with { Head = settled ? job.HeadSha : string.Empty, Rounds = Math.Max(known.Rounds, job.Round), Last = review, Light = job.Light };

        logger.LogInformation(
            "Reviewed {Repository}#{Number} at {Head} by {Model}{Second}: {Verdict}, {Comments} comments, ${Cost} ({Billing}).",
            job.Repository, job.Number, job.HeadSha[..12], job.By.Name, job.Second ? " (second opinion)" : string.Empty, result.Verdict, result.Comments.Count, result.CostUsd, result.Billing);
    }

    private Task EndAsync(string slot, ReviewJob job, string? failure, CancellationToken ct)
    {
        if (!running.TryRemove(new KeyValuePair<string, ReviewJob>(slot, job)))
        {
            return Task.CompletedTask;
        }

        if (failure is not null)
        {
            failed[slot] = (job.HeadSha, clock.UtcNow, failure);
            logger.LogWarning("The review of {Repository}#{Number} at {Head} by {Model} failed: {Why}", job.Repository, job.Number, job.HeadSha[..12], job.By.Name, failure);
        }

        onRunner?.Close(job.AttemptId);
        return Task.CompletedTask;
    }

    internal static PullRequestReviewRequest Request(
        Guid attemptId, string repository, GitHubOpenPullRequest pr, IReadOnlyList<PostedReview> ours, GitHubPullRequestReviewOptions o, CodeFixOptions c,
        IReadOnlyList<GitHubPullRequestReviewComment>? threads = null) => new()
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
        PreviousReviews = [.. ours.TakeLast(5).Select(r => new PullRequestReviewPrevious(r.Sha, ReviewVerdicts.Of(r.Verdict),
            Cap(r.Second ? $"(The second opinion{(r.Model is { } m ? $", {m}" : null)}.) {r.Summary}" : r.Summary, 4000), Findings(r, threads)))],
    };

    /// <summary>The longest reply kept, and how much of a finding's 2000 characters it keeps for its replies.</summary>
    private const int ReplyMax = 600;

    private const int FindingMax = 900;

    /// <summary>
    /// A review's findings on lines (rc24), each with the replies on its thread: the author answers a
    /// finding there - fixed, or why not - and the next review has to judge that answer, never
    /// repeat the finding unchanged. The replies ride in the finding's text (a marked tail), so the
    /// contract does not change.
    /// </summary>
    internal static IReadOnlyList<PullRequestReviewComment> Findings(PostedReview review, IReadOnlyList<GitHubPullRequestReviewComment>? threads)
    {
        if (threads is null)
        {
            return [];
        }

        return [.. threads
            .Where(t => t.ReviewId == review.Id && t.InReplyTo is null && t.Line is >= 1 && !string.IsNullOrWhiteSpace(t.Path) && !string.IsNullOrWhiteSpace(t.Body))
            .OrderBy(t => t.Id)
            .Take(30)
            .Select(t =>
            {
                var replies = threads.Where(r => r.InReplyTo == t.Id).OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).ToList();
                var body = replies.Count == 0 ? Cap(t.Body.Trim(), 2000) : Cap(t.Body.Trim(), FindingMax);

                if (replies.Count > 0)
                {
                    var tail = " | Replies on its thread: " + string.Join(" | ", replies.Select(r => $"@{r.Author.Login}: {Cap(r.Body.Trim(), ReplyMax)}"));
                    body = Cap(body + tail, 2000);
                }

                return new PullRequestReviewComment(Cap(t.Path, 500), t.Line!.Value, body);
            })];
    }

    private static string Cap(string text, int max) =>
        text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];

    private static string Key(string repository, int number) => $"{repository.Trim()}#{number}";
}
