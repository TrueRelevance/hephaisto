using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace Hephaisto.Agent.GitHub;

/// <summary>The readers of GitHub a webhook delivery can wake (#250).</summary>
public enum GitHubReader
{
    /// <summary>The planner's board: issues, their fields, comments (by their update time) and pull requests.</summary>
    Board,

    /// <summary>The pull request reviewer's list of open pull requests.</summary>
    PullRequests,

    /// <summary>The deployments followed: CI's stages and the rollout.</summary>
    Deployments,

    /// <summary>The issues assigned to the agent's account.</summary>
    Issues,
}

/// <summary>
/// Lets a webhook delivery cut a reader's wait short (#250). A reader that waited on its interval
/// waits here instead: without a delivery the wait is the interval, as before; with one it ends,
/// but never sooner than <see cref="GitHubWebhookOptions.MinGap"/> after it began, so a burst of
/// deliveries is one read. A delivery that comes while the reader is reading is kept for its next
/// wait, never lost.
/// </summary>
public sealed class GitHubWakeups(IOptionsMonitor<GitHubOptions> options)
{
    private readonly ConcurrentDictionary<GitHubReader, TaskCompletionSource> due = new();

    /// <summary>Marks <paramref name="reader"/> as due: its current or next wait ends early.</summary>
    public void Wake(GitHubReader reader) => Signal(reader).TrySetResult();

    /// <summary>Whether a delivery is waiting for <paramref name="reader"/>.</summary>
    public bool IsDue(GitHubReader reader) => Signal(reader).Task.IsCompleted;

    /// <summary>
    /// Waits <paramref name="interval"/>, or from <see cref="GitHubWebhookOptions.MinGap"/> on until
    /// a delivery wakes <paramref name="reader"/>. True when a delivery ended it. Either way the
    /// reader is no longer due afterwards: the read that follows is the one the delivery asked for.
    /// </summary>
    public async Task<bool> DelayAsync(GitHubReader reader, TimeSpan interval, CancellationToken ct)
    {
        var gap = options.CurrentValue.Webhook.MinGap;
        var first = gap < interval ? gap : interval;

        if (first > TimeSpan.Zero)
        {
            await Task.Delay(first, ct).ConfigureAwait(false);
        }

        var signal = Signal(reader);
        var rest = interval - first;
        var woken = signal.Task.IsCompleted;

        if (!woken && rest > TimeSpan.Zero)
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var timer = Task.Delay(rest, cancel.Token);
            woken = await Task.WhenAny(signal.Task, timer).ConfigureAwait(false) == signal.Task;
            await cancel.CancelAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }

        // Consumed before the read, so a delivery from now on is for the next one.
        if (signal.Task.IsCompleted)
        {
            due.TryUpdate(reader, NewSignal(), signal);
        }

        return woken;
    }

    private TaskCompletionSource Signal(GitHubReader reader) => due.GetOrAdd(reader, _ => NewSignal());

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
