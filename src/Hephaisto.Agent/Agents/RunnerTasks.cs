using System.Collections.Concurrent;
using System.Text.Json;
using Hephaisto.Core.Abstractions;

namespace Hephaisto.Agent.Agents;

/// <summary>What a runner task does (rc25): the work an in-cluster coder Job did before.</summary>
public static class RunnerTaskKinds
{
    /// <summary>A code fix's plan: a read-only session in a clone of the repository.</summary>
    public const string Plan = "plan";

    /// <summary>An approved plan, carried out: the session pushes the assigned branch and opens the pull request.</summary>
    public const string Implement = "implement";

    /// <summary>A batch of the weekly issue review (#312): read-only, one verdict per issue.</summary>
    public const string WeeklyReview = "weekly-review";

    public static bool Known(string kind) => kind is Plan or Implement or WeeklyReview;
}

/// <summary>A task session's title: the kind's word, what it is about, the attempt. Never <c>owner/repo#n</c> first, so no rule for an issue's session finds it.</summary>
public static class RunnerTaskTitles
{
    public static string Title(string kind, string about, Guid attemptId) =>
        $"{(kind == RunnerTaskKinds.WeeklyReview ? "weekly review" : kind)} {about.Trim()} {attemptId:N}";

    /// <summary>The attempt a task session's title ends with, or null for any other title.</summary>
    public static Guid? Attempt(string title) =>
        title.Trim() is { Length: > 33 } t && (t.StartsWith("plan ", StringComparison.Ordinal) || t.StartsWith("implement ", StringComparison.Ordinal) || t.StartsWith("weekly review ", StringComparison.Ordinal))
            && t[^33] == ' ' && Guid.TryParseExact(t[^32..], "N", out var id)
            ? id
            : null;
}

/// <summary>
/// A task for the developer machine, as the runner gets it in <c>GET /api/runner/work</c> (rc25).
/// <see cref="Request"/> is the contract request a coder Job was handed; the runner gives it to an
/// agent-deck session, and answers with the contract result the Job printed.
/// </summary>
/// <param name="Title">The session's title: the kind, what it is about, and the attempt.</param>
/// <param name="Repository"><c>owner/repo</c> the session works in, or null for one across repositories.</param>
/// <param name="Model">The model the session is started with; empty: Claude's default on that machine.</param>
/// <param name="AnswerBy">Null until a runner took it; then until when it has to answer.</param>
public sealed record AgentTaskAsk(
    Guid AttemptId,
    string Kind,
    string Title,
    string? Repository,
    string Model,
    DateTimeOffset AskedAt,
    DateTimeOffset? PickedUpAt,
    string? Runner,
    DateTimeOffset? AnswerBy,
    JsonElement Request);

/// <summary>What the runner answers for a task (<c>POST /api/runner/tasks/{attempt}</c>): the contract result, or why there is none.</summary>
/// <param name="PrBody">An implementation's pull request description, as the runner read it back from GitHub.</param>
public sealed record RunnerTaskAnswer(Guid AttemptId, string? Runner, JsonElement? Result, string? Error, string? PrBody = null);

public enum RunnerTaskState
{
    /// <summary>No runner took it yet. It waits: there is no fallback.</summary>
    Waiting = 0,
    Taken = 1,
    Answered = 2,

    /// <summary>The runner said it could not do it, or its session did not answer in time.</summary>
    Failed = 3,

    /// <summary>This process does not know it: it was never opened here, or Hephaisto restarted.</summary>
    Missing = 4,
}

/// <param name="Result">The contract result's JSON, once answered.</param>
public sealed record RunnerTaskObservation(RunnerTaskState State, string? Result, string? Error, string? Runner, string? PrBody = null);

public enum RunnerTaskOutcome
{
    Taken = 0,

    /// <summary>No task with that attempt waits: it ended, or Hephaisto restarted.</summary>
    NotWaiting = 1,
    Invalid = 2,
}

/// <summary>
/// The tasks with the runner (rc25), as far as this process knows: a code fix's plan or
/// implementation and the weekly review's batches, which ran as coder Jobs before. Whoever opened
/// one follows it with <see cref="Observe"/> and closes it.
/// </summary>
/// <remarks>
/// <para>
/// <b>A task waits for a runner.</b> There is nowhere else for it to go; it is shown waiting until a
/// runner takes it. Once taken, its session has the deadline it was opened with.
/// </para>
/// <para>
/// <b>In memory</b>, as <see cref="Reviews.RunnerReviews"/> is: a restart forgets them, the runner's
/// answer is refused (404), and whoever opened one sees it <see cref="RunnerTaskState.Missing"/>.
/// </para>
/// </remarks>
public sealed class RunnerTasks(IClock clock)
{
    private sealed class Entry(AgentTaskAsk ask, TimeSpan deadline)
    {
        public AgentTaskAsk Ask { get; set; } = ask;

        public TimeSpan Deadline { get; } = deadline;

        public string? Result { get; set; }

        public string? Error { get; set; }

        public string? PrBody { get; set; }
    }

    private readonly ConcurrentDictionary<Guid, Entry> entries = new();
    private readonly Lock gate = new();

    /// <summary>The largest result taken: a coder Job's result block had the same cap.</summary>
    public const int MaxResultBytes = 512 * 1024;

    /// <summary>Raised when a task is opened, taken or answered: the pages that show them redraw.</summary>
    public event Action? Changed;

    /// <summary>The tasks a runner should start a session for: not taken yet, oldest first.</summary>
    public IReadOnlyList<AgentTaskAsk> ForRunner =>
        [.. entries.Values.Where(e => e.Ask.PickedUpAt is null && e.Result is null && e.Error is null).Select(e => e.Ask).OrderBy(a => a.AskedAt)];

    /// <summary>Every task this process knows, for the pages: waiting, taken and ended alike.</summary>
    public IReadOnlyList<AgentTaskAsk> All => [.. entries.Values.Select(e => e.Ask).OrderBy(a => a.AskedAt)];

    /// <summary>Opens a task; its session has <paramref name="deadline"/> from the moment a runner takes it.</summary>
    public AgentTaskAsk Open(Guid attemptId, string kind, string title, string? repository, string? model, object request, TimeSpan deadline)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(request);

        if (!RunnerTaskKinds.Known(kind))
        {
            throw new ArgumentException($"'{kind}' is no runner task", nameof(kind));
        }

        var json = request is JsonElement element
            ? element
            : JsonSerializer.SerializeToElement(request, request.GetType(), CodeFix.Contract.CodeFixContract.Json);
        var ask = new AgentTaskAsk(attemptId, kind, title, repository, model?.Trim() ?? string.Empty, clock.UtcNow, null, null, null, json);

        entries[attemptId] = new Entry(ask, deadline);
        Changed?.Invoke();
        return ask;
    }

    /// <summary>Forgets a task. A session that answers later is refused.</summary>
    public void Close(Guid attemptId)
    {
        if (entries.TryRemove(attemptId, out _))
        {
            Changed?.Invoke();
        }
    }

    /// <summary>A runner starts the task's session: from now on it has the task's deadline. Taken once.</summary>
    public (RunnerTaskOutcome Outcome, string Message) Take(Guid attemptId, string runner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runner);

        lock (gate)
        {
            if (!entries.TryGetValue(attemptId, out var e) || e.Result is not null || e.Error is not null)
            {
                return (RunnerTaskOutcome.NotWaiting, "no task with that attempt waits for a runner: it ended, or Hephaisto restarted");
            }

            if (e.Ask.PickedUpAt is not null)
            {
                return (RunnerTaskOutcome.NotWaiting, $"{e.Ask.Runner} took this task already");
            }

            var now = clock.UtcNow;
            e.Ask = e.Ask with { PickedUpAt = now, Runner = runner.Trim(), AnswerBy = now + e.Deadline };
        }

        Changed?.Invoke();
        return (RunnerTaskOutcome.Taken, $"yours until {entries[attemptId].Ask.AnswerBy:HH:mm} UTC");
    }

    public (RunnerTaskOutcome Outcome, string Message) Answer(RunnerTaskAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(answer);

        lock (gate)
        {
            if (!entries.TryGetValue(answer.AttemptId, out var e) || e.Ask.PickedUpAt is null || e.Result is not null || e.Error is not null)
            {
                return (RunnerTaskOutcome.NotWaiting, "no task with that attempt waits for an answer: it was not taken, ended, or Hephaisto restarted");
            }

            if (answer.Result is { } result)
            {
                if (result.ValueKind != JsonValueKind.Object)
                {
                    return (RunnerTaskOutcome.Invalid, "result is the contract result, a JSON object");
                }

                var raw = result.GetRawText();

                if (System.Text.Encoding.UTF8.GetByteCount(raw) > MaxResultBytes)
                {
                    return (RunnerTaskOutcome.Invalid, $"result is at most {MaxResultBytes} bytes");
                }

                e.Result = raw;
                e.PrBody = answer.PrBody is { Length: > 0 } body ? Cap(body, CodeFix.CodeFixResultParser.MaxPrBodyChars) : null;
            }
            else
            {
                e.Error = string.IsNullOrWhiteSpace(answer.Error) ? "the runner answered neither a result nor why it has none" : Cap(answer.Error.Trim(), 500);
            }

            if (!string.IsNullOrWhiteSpace(answer.Runner))
            {
                e.Ask = e.Ask with { Runner = Cap(answer.Runner.Trim(), 64) };
            }
        }

        Changed?.Invoke();
        return (RunnerTaskOutcome.Taken, answer.Result is null ? "taken; the task ends as failed" : "taken");
    }

    /// <summary>Where a task stands. A taken task past its deadline reads as failed.</summary>
    public RunnerTaskObservation Observe(Guid attemptId)
    {
        if (!entries.TryGetValue(attemptId, out var e))
        {
            return new(RunnerTaskState.Missing, null, "Hephaisto does not know this task: it restarted while the developer machine had it", null);
        }

        var ask = e.Ask;

        if (e.Result is { } result)
        {
            return new(RunnerTaskState.Answered, result, null, ask.Runner, e.PrBody);
        }

        if (e.Error is { } error)
        {
            return new(RunnerTaskState.Failed, null, error, ask.Runner);
        }

        if (ask.PickedUpAt is null)
        {
            return new(RunnerTaskState.Waiting, null, null, null);
        }

        return clock.UtcNow > ask.AnswerBy
            ? new(RunnerTaskState.Failed, null, $"the session on {ask.Runner} did not answer within {e.Deadline.TotalMinutes:0} minutes", ask.Runner)
            : new(RunnerTaskState.Taken, null, null, ask.Runner);
    }

    /// <summary>The task's ask as it stands, or null.</summary>
    public AgentTaskAsk? Find(Guid attemptId) => entries.TryGetValue(attemptId, out var e) ? e.Ask : null;

    private static string Cap(string text, int max) => text.Length <= max ? text : text[..max];
}
