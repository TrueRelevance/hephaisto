using System.Collections.Concurrent;
using System.Text.Json;
using Hephaisto.Agent.CodeFix;
using Hephaisto.Agent.CodeFix.Contract;
using Hephaisto.Agent.GitHub;
using Hephaisto.Agent.Web;
using Hephaisto.Core;
using Hephaisto.Core.Abstractions;
using Microsoft.Extensions.Options;

namespace Hephaisto.Agent.Planner;

public enum TriageState
{
    Running = 0,

    /// <summary>Claude answered, and what it answered is on the issue.</summary>
    Done = 1,

    Failed = 2,
}

/// <summary>
/// One time somebody asked Claude about an issue, as far as this process knows. The runner on the
/// developer machine answers it (v0.16.0-rc5; rc25: nothing else does), through <see cref="TriageRunner.AnswerAsync"/>.
/// </summary>
/// <param name="Request">What the person asked Claude to look at, from the box beside the button.</param>
/// <param name="Runner">The runner that started a session for it, once one did.</param>
/// <param name="PickedUpAt">When a runner reported that session first.</param>
public sealed record TriageRun(
    string Repository,
    int Number,
    string Url,
    Guid AttemptId,
    string RequestedBy,
    DateTimeOffset StartedAt,
    TriageState State,
    string? Message,
    DateTimeOffset? EndedAt,
    string? Request = null,
    string? Runner = null,
    DateTimeOffset? PickedUpAt = null)
{
    public string Reference => $"{Repository}#{Number}";

    /// <summary>The title of the runner's session for it: the issue, the word, and the attempt - one session per ask.</summary>
    public string SessionTitle => AnalysisTitle(Repository, Number, AttemptId);

    public static string AnalysisTitle(string repository, int number, Guid attemptId) => $"{repository}#{number} analysis {attemptId:N}";
}

/// <summary>What a runner's session answered for an ask (<c>POST /api/runner/analysis</c>).</summary>
/// <param name="Analysis">Markdown, a model's text: posted through the same neutralisers as a Job's.</param>
/// <param name="Labels">Names among the repository's labels; Hephaisto puts on only those it has.</param>
/// <param name="Plan">The implementation plan, markdown (rc6): what a coding agent starts from. "None needed" for a question.</param>
public sealed record RunnerAnalysis(
    Guid AttemptId,
    string? Summary,
    string? Analysis,
    IReadOnlyList<string>? Labels,
    IReadOnlyList<string>? Steps,
    IReadOnlyList<string>? Questions,
    string? Runner,
    string? Plan = null);

public enum TriageAnswerOutcome
{
    Posted = 0,

    /// <summary>No ask with that attempt waits for a runner: it ended, or this process restarted.</summary>
    NotWaiting = 1,
    Invalid = 2,
    Refused = 3,
}

public enum TriageStartOutcome
{
    Started = 0,
    Off = 1,
    Forbidden = 2,
    NotFound = 3,

    /// <summary>Claude is already at this issue.</summary>
    Busy = 4,
    Refused = 5,
}

public sealed record TriageStart(TriageStartOutcome Outcome, string Message, TriageRun? Run);

/// <summary>
/// Claude's analysis of an issue (v0.15.0): a session on the developer machine per click - it has
/// the code, the memory and production's metrics and logs - and its answer handed to
/// <see cref="PlannerService.ApplyTriageAsync"/>. Since rc25 there is no coder Job to fall back
/// to: an ask no runner took within <see cref="GitHubPlannerTriageOptions.PickUpWithin"/> ends, and
/// the button asks again.
/// </summary>
/// <remarks>
/// <para>
/// <b>Nothing starts it but a person.</b> A click on the planner, or opening an issue there with
/// "ask Claude" ticked. There is no pass that looks for issues to analyse.
/// </para>
/// <para>
/// <b>The runs are kept in memory, the answers on GitHub.</b> The labels and the comment are the
/// durable part, and the planner reads the analysis back from the comment. A restart forgets a
/// run that was still going: its session's answer is refused, nothing is put on the issue, and
/// the button asks again. That is cheaper than a table for what a click repeats.
/// </para>
/// </remarks>
public sealed class TriageRunner(
    IServiceScopeFactory scopes,
    IOptionsMonitor<GitHubOptions> github,
    PlannerService planner,
    IClock clock,
    ILogger<TriageRunner> logger) : BackgroundService
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    /// <summary>How long a finished run is still shown. Its answer is on the issue for good.</summary>
    public static readonly TimeSpan ShowFor = TimeSpan.FromHours(6);

    private readonly ConcurrentDictionary<string, TriageRun> runs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The asks whose runner answer is being posted right now: no second answer takes them.</summary>
    private readonly ConcurrentDictionary<Guid, byte> answering = new();

    /// <summary>A run ended. For the page that shows it.</summary>
    public event Action<TriageRun>? Ended;

    public bool Enabled => github.CurrentValue is { Enabled: true, Planner: { Enabled: true, Triage.Enabled: true } };

    /// <summary>The newest run for an issue that this process knows of, or null.</summary>
    public TriageRun? Run(string repository, int number) =>
        runs.TryGetValue(Key(repository, number), out var run) ? run : null;

    public IReadOnlyList<TriageRun> Runs => [.. runs.Values.OrderByDescending(r => r.StartedAt)];

    /// <summary>The longest request a person may write beside the button.</summary>
    public const int MaxRequest = 2000;

    /// <summary>The asks a runner should start a session for: with the runner, still going.</summary>
    public IReadOnlyList<TriageRun> ForRunner => [.. runs.Values.Where(r => r.State == TriageState.Running).OrderBy(r => r.StartedAt)];

    /// <param name="origin">Where the ask came from when it was not the console: an agent through the MCP endpoint.</param>
    /// <param name="request">What Claude should look at, in the person's words; optional.</param>
    public async Task<TriageStart> StartAsync(string repository, int number, string actor, CancellationToken ct, AuditOrigin? origin = null, string? request = null)
    {
        var who = actor?.Trim() ?? string.Empty;
        ArgumentException.ThrowIfNullOrWhiteSpace(who);
        var asked = string.IsNullOrWhiteSpace(request) ? null : request.Trim();

        if (!Enabled)
        {
            return new(TriageStartOutcome.Off, "asking Claude is off on this install", null);
        }

        if (IncidentStateMachine.IsForbiddenGranter(who))
        {
            return new(TriageStartOutcome.Forbidden, $"'{who}' may not ask here: asking Claude is a person's click.", null);
        }

        if (asked is { Length: > MaxRequest })
        {
            return new(TriageStartOutcome.Refused, $"what Claude should look at holds at most {MaxRequest} characters", null);
        }

        if (!github.CurrentValue.Agents.Enabled)
        {
            return new(TriageStartOutcome.Off, "Claude answers on the developer machine, and coding agents are off on this install", null);
        }

        var key = Key(repository, number);

        if (runs.TryGetValue(key, out var running) && running.State == TriageState.Running)
        {
            return new(TriageStartOutcome.Busy, $"Claude is already at {running.Reference}, since {running.StartedAt:HH:mm} UTC", running);
        }

        await using var scope = scopes.CreateAsyncScope();

        if (scope.ServiceProvider.GetService<IGitHubClient>() is not { } client)
        {
            return new(TriageStartOutcome.Off, "asking Claude is off on this install", null);
        }

        var issue = await client.GetIssueAsync(repository, number, ct).ConfigureAwait(false);

        if (!issue.Ok)
        {
            return new(issue.Outcome == GitHubOutcome.NotFound ? TriageStartOutcome.NotFound : TriageStartOutcome.Refused, issue.Describe(), null);
        }

        var attempt = Guid.CreateVersion7();
        var reference = $"{repository}#{number}";
        var runner = RunnerAround();

        await planner.RecordAsync(PlannerService.AuditTriage, who, $"Claude asked to analyse {reference}, on the developer machine", repository, number, issue.Value!.Url,
            new { attempt, runner = true, request = asked?.Length ?? 0 }, ct, origin).ConfigureAwait(false);

        var queued = new TriageRun(repository, number, issue.Value!.Url, attempt, who, clock.UtcNow, TriageState.Running, null, null, Request: asked);
        runs[key] = queued;

        logger.LogInformation("Claude is asked about {Issue} on the developer machine (runner {Runner} reported lately), by {Actor}.", reference, runner ?? "none", who);

        return new(TriageStartOutcome.Started, runner is null
            ? $"Claude reads {reference} on the developer machine once a runner is there; none reported lately"
            : $"Claude is reading {reference} on the developer machine", queued);
    }

    /// <summary>
    /// A runner reported a session for an ask: from now on it has <see cref="GitHubPlannerTriageOptions.RunnerDeadline"/>
    /// to answer.
    /// </summary>
    public void PickedUp(Guid attemptId, string runner)
    {
        foreach (var (key, run) in runs.ToArray())
        {
            if (run.AttemptId == attemptId && run is { State: TriageState.Running, PickedUpAt: null })
            {
                runs.TryUpdate(key, run with { Runner = runner, PickedUpAt = clock.UtcNow }, run);
            }
        }
    }

    /// <summary>
    /// A runner's session answered an ask: its analysis goes on the issue by
    /// <see cref="PlannerService.ApplyTriageAsync"/> - the agent's account, the analysis marker.
    /// </summary>
    /// <param name="runner">The GitHub login the runner authenticated with.</param>
    public async Task<(TriageAnswerOutcome Outcome, string Message)> AnswerAsync(RunnerAnalysis answer, string runner, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(answer);

        var found = runs.FirstOrDefault(r => r.Value.AttemptId == answer.AttemptId);

        if (found.Value is not { State: TriageState.Running } run)
        {
            return (TriageAnswerOutcome.NotWaiting, "no ask with that attempt waits for a runner: it ended, or Hephaisto restarted");
        }

        if (string.IsNullOrWhiteSpace(answer.Summary) || answer.Summary.Length > 2000 || (answer.Analysis?.Length ?? 0) > 40_000 || (answer.Plan?.Length ?? 0) > 40_000)
        {
            return (TriageAnswerOutcome.Invalid, "an answer needs a summary (at most 2000 characters), and an analysis and a plan of at most 40000 each");
        }

        // One answer per ask, also when two arrive at once: the first takes it.
        if (!answering.TryAdd(run.AttemptId, 0))
        {
            return (TriageAnswerOutcome.NotWaiting, "an answer for this ask is being posted already");
        }

        try
        {
            return await PostAnswerAsync(found.Key, run, answer, runner, ct).ConfigureAwait(false);
        }
        finally
        {
            answering.TryRemove(run.AttemptId, out _);
        }
    }

    private async Task<(TriageAnswerOutcome Outcome, string Message)> PostAnswerAsync(string key, TriageRun run, RunnerAnalysis answer, string runner, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();

        if (scope.ServiceProvider.GetService<IGitHubClient>() is not { } client)
        {
            return (TriageAnswerOutcome.Refused, "GitHub is off");
        }

        var labels = await client.ListLabelsAsync(run.Repository, ct).ConfigureAwait(false);

        if (!labels.Ok)
        {
            return (TriageAnswerOutcome.Refused, $"the labels of {run.Repository} could not be read: {labels.Describe()}");
        }

        static IReadOnlyList<string> Items(IReadOnlyList<string>? items, int count) =>
            [.. (items ?? []).Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()).Take(count)];

        var result = new TriageResult
        {
            AttemptId = run.AttemptId,
            Outcome = "triaged",
            Labels = Items(answer.Labels, 10),
            Summary = answer.Summary!.Trim(),
            Analysis = answer.Analysis?.Trim() ?? string.Empty,
            Steps = Items(answer.Steps, 15),
            Questions = Items(answer.Questions, 5),
            CostUsd = 0m,
            Billing = "subscription",
            Turns = 0,
            SessionId = null,
            ContextSha = null,
            Error = null,
            DeniedToolCalls = [],
        };

        // The runner's own name (what /agents shows), else the one that took it, else the login that sent it.
        var name = !string.IsNullOrWhiteSpace(answer.Runner) ? answer.Runner.Trim() : run.Runner ?? runner;
        var issue = new TriageIssue(run.Repository, run.Number, run.Url, string.Empty, null, string.Empty, null);
        var (done, message) = await planner.ApplyTriageAsync(issue, result, labels.Value!, run.RequestedBy, ct, new TriageNote(run.Request, name, answer.Plan?.Trim())).ConfigureAwait(false);

        // The run as it is now (a pass may have marked it picked up meanwhile), with the runner that answered.
        if (runs.TryGetValue(key, out var current) && current.AttemptId == run.AttemptId && runs.TryUpdate(key, current with { Runner = name }, current))
        {
            await EndAsync(key, current with { Runner = name }, done ? TriageState.Done : TriageState.Failed, message, ct).ConfigureAwait(false);
        }

        return (done ? TriageAnswerOutcome.Posted : TriageAnswerOutcome.Refused, message);
    }

    /// <summary>One look at every run that is still going: one nobody took, or whose session is late, ends.</summary>
    public async Task PassAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;

        foreach (var (key, run) in runs.ToArray())
        {
            if (run.State != TriageState.Running)
            {
                if (run.EndedAt is { } ended && now - ended > ShowFor)
                {
                    runs.TryRemove(new KeyValuePair<string, TriageRun>(key, run));
                }

                continue;
            }

            try
            {
                await FollowRunnerAsync(key, run, now, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The next pass looks again; one ask's trouble does not stop the others.
                logger.LogWarning(ex, "Following Claude's analysis of {Issue} failed.", run.Reference);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval);

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            if (!runs.IsEmpty)
            {
                await PassAsync(stoppingToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>An ask with the runner: ended when no runner started a session for it in time, or its session took longer than its deadline.</summary>
    private async Task FollowRunnerAsync(string key, TriageRun run, DateTimeOffset now, CancellationToken ct)
    {
        var triage = github.CurrentValue.Planner.Triage;

        if (answering.ContainsKey(run.AttemptId))
        {
            return;
        }

        if (run.PickedUpAt is { } picked)
        {
            if (now - picked > triage.RunnerDeadline)
            {
                await EndAsync(key, run, TriageState.Failed,
                    $"the session on {run.Runner} did not answer within {triage.RunnerDeadline.TotalMinutes:0} minutes; look at it on /agents", ct).ConfigureAwait(false);
            }

            return;
        }

        if (now - run.StartedAt > triage.PickUpWithin)
        {
            await EndAsync(key, run, TriageState.Failed, $"no developer machine took it within {triage.PickUpWithin.TotalMinutes:0} minutes; ask again", ct).ConfigureAwait(false);
        }
    }

    /// <summary>A runner that reported lately, or null.</summary>
    private string? RunnerAround()
    {
        using var scope = scopes.CreateScope();

        return scope.ServiceProvider.GetService<Agents.IRunnerPresence>()?.FreshRunner();
    }

    private async Task EndAsync(string key, TriageRun run, TriageState state, string message, CancellationToken ct)
    {
        var ended = run with { State = state, Message = message, EndedAt = clock.UtcNow };

        if (!runs.TryUpdate(key, ended, run))
        {
            return;
        }

        if (state == TriageState.Failed)
        {
            logger.LogWarning("Claude's analysis of {Issue} failed: {Message}", run.Reference, message);
        }
        else
        {
            logger.LogInformation("Claude's analysis of {Issue} is done: {Message}", run.Reference, message);
        }

        Ended?.Invoke(ended);
    }

    private static string Cap(string text, int max) =>
        text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];

    private static string Key(string repository, int number) => $"{repository.Trim()}#{number}";
}
