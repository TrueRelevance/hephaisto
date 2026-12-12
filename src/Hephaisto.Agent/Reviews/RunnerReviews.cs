using System.Collections.Concurrent;
using Hephaisto.Agent.CodeFix.Contract;
using Hephaisto.Core.Abstractions;

namespace Hephaisto.Agent.Reviews;

/// <summary>
/// A pull request review for the developer machine (#343), as the runner gets it in
/// <c>GET /api/runner/work</c>: every model reviews there (#346), in an agent-deck session - Claude
/// Code for Claude's models, the Codex CLI signed in on that machine for OpenAI's. <see cref="Request"/> is what a review Job is handed - the runner renders the
/// same prompt from it.
/// </summary>
/// <param name="Model">The model id the session is started with; empty: Claude's default on that machine.</param>
/// <param name="Effort">The session's reasoning effort.</param>
/// <param name="Second">A second opinion beside the reviewer's, not the review that counts.</param>
/// <param name="AnswerBy">Until when a runner may take it, or - once taken - answer it.</param>
public sealed record AgentReviewAsk(
    Guid AttemptId,
    string Repository,
    int Number,
    string Url,
    string Model,
    string ModelLabel,
    string Effort,
    bool Second,
    int Round,
    DateTimeOffset AskedAt,
    DateTimeOffset AnswerBy,
    DateTimeOffset? PickedUpAt,
    string? Runner,
    PullRequestReviewRequest Request);

/// <summary>
/// What the runner answers for a review (<c>POST /api/runner/review</c>): what a review Job's
/// result carries, with the comments already held to lines of the diff.
/// </summary>
/// <param name="Outcome"><c>reviewed</c>, or <c>failed</c> with <see cref="Error"/>.</param>
/// <param name="Tokens">What Codex reported it used; a subscription has no price per review.</param>
public sealed record RunnerReviewAnswer(
    Guid AttemptId,
    string? Runner,
    string Outcome,
    string? Verdict,
    string? Summary,
    IReadOnlyList<PullRequestReviewComment>? Comments,
    string? Model = null,
    long? Tokens = null,
    int? Turns = null,
    string? Error = null);

public enum RunnerReviewOutcome
{
    Taken = 0,

    /// <summary>No review with that attempt waits for a runner: it ended, or Hephaisto restarted.</summary>
    NotWaiting = 1,
    Invalid = 2,
}

/// <summary>
/// The reviews with the runner (#343), as far as this process knows. The pull request reviewer
/// opens one, the runner takes it and answers it, and the reviewer - following its reviews every
/// 15 seconds - posts the answer (rc25: there is no Job to give it to).
/// </summary>
/// <remarks>
/// In memory, as <see cref="Investigations.Jobs.RunnerInvestigations"/> is: a restart forgets
/// them, the runner's answer is refused (404), and the next pass finds the head without its
/// review and asks again.
/// </remarks>
public sealed class RunnerReviews(IClock clock)
{
    private sealed class Entry(AgentReviewAsk ask)
    {
        public AgentReviewAsk Ask { get; set; } = ask;

        public RunnerReviewAnswer? Answer { get; set; }
    }

    private readonly ConcurrentDictionary<Guid, Entry> entries = new();
    private readonly Lock gate = new();

    public const int MaxSummary = 20_000;
    public const int MaxComments = 30;

    /// <summary>The reviews a runner should do: not answered yet, oldest first.</summary>
    public IReadOnlyList<AgentReviewAsk> ForRunner =>
        [.. entries.Values.Where(e => e.Answer is null).Select(e => e.Ask).OrderBy(a => a.AskedAt)];

    /// <summary>Raised when a review is opened for the runner; the tests' developer machine answers on it.</summary>
    public event Action<AgentReviewAsk>? Opened;

    public void Open(AgentReviewAsk ask)
    {
        ArgumentNullException.ThrowIfNull(ask);
        entries[ask.AttemptId] = new Entry(ask);
        Opened?.Invoke(ask);
    }

    public void Close(Guid attemptId) => entries.TryRemove(attemptId, out _);

    /// <summary>The review as it stands: the ask - taken or not - and the answer, once there is one.</summary>
    public (AgentReviewAsk Ask, RunnerReviewAnswer? Answer)? Find(Guid attemptId) =>
        entries.TryGetValue(attemptId, out var e) ? (e.Ask, e.Answer) : null;

    /// <summary>A runner starts the review: it has <paramref name="deadline"/> from now. Taken once - a second runner is refused.</summary>
    public (RunnerReviewOutcome Outcome, string Message) Take(Guid attemptId, string runner, TimeSpan deadline)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(attemptId, out var e) || e.Answer is not null || clock.UtcNow > e.Ask.AnswerBy)
            {
                return (RunnerReviewOutcome.NotWaiting, "no review with that attempt waits for a runner: it ended, went to a Job, or Hephaisto restarted");
            }

            if (e.Ask.PickedUpAt is not null)
            {
                return (RunnerReviewOutcome.NotWaiting, $"{e.Ask.Runner} took this review already");
            }

            var now = clock.UtcNow;
            e.Ask = e.Ask with { PickedUpAt = now, Runner = runner, AnswerBy = now + deadline };
            return (RunnerReviewOutcome.Taken, $"yours until {e.Ask.AnswerBy:HH:mm} UTC");
        }
    }

    public (RunnerReviewOutcome Outcome, string Message) Answer(RunnerReviewAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(answer);

        lock (gate)
        {
            if (!entries.TryGetValue(answer.AttemptId, out var e) || e.Answer is not null || e.Ask.PickedUpAt is null)
            {
                return (RunnerReviewOutcome.NotWaiting, "no review with that attempt waits for an answer: it was not taken, ended, went to a Job, or Hephaisto restarted");
            }

            if (Problem(answer) is { } problem)
            {
                return (RunnerReviewOutcome.Invalid, problem);
            }

            e.Answer = answer;
            return (RunnerReviewOutcome.Taken, answer.Outcome == "reviewed" ? "taken; Hephaisto posts it" : "taken; the review goes elsewhere");
        }
    }

    /// <summary>Why an answer cannot be posted, or null.</summary>
    internal static string? Problem(RunnerReviewAnswer a)
    {
        if (a.Outcome == "failed")
        {
            return null;
        }

        if (a.Outcome != "reviewed")
        {
            return "outcome is reviewed or failed";
        }

        if (a.Verdict is not ("approve" or "comment" or "request_changes"))
        {
            return "verdict is approve, comment or request_changes";
        }

        if (string.IsNullOrWhiteSpace(a.Summary) || a.Summary.Length > MaxSummary)
        {
            return $"summary is between 1 and {MaxSummary} characters";
        }

        var comments = a.Comments ?? [];

        if (comments.Count > MaxComments)
        {
            return $"at most {MaxComments} comments; the rest belong in the summary";
        }

        return comments.Any(c => string.IsNullOrWhiteSpace(c.Path) || c.Path.Length > 500 || c.Line < 1 || string.IsNullOrWhiteSpace(c.Body) || c.Body.Length > 4000)
            ? "every comment has a path, a line from 1 and a body"
            : null;
    }
}
