using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Hephaisto.Core.Abstractions;

namespace Hephaisto.Agent.Investigations.Jobs;

/// <summary>An investigation as the runner gets it in <c>GET /api/runner/work</c> (v0.17.0).</summary>
/// <param name="Title">The session's title: <c>&lt;namespace&gt;/&lt;workload&gt; investigation &lt;attempt, 32 hex&gt;</c>.</param>
/// <param name="Repository">
/// <c>owner/repo</c> of the workload's code when <c>codeFix.repositories</c> maps it: the session
/// starts in that checkout. Null: in the workspace root the runner knows.
/// </param>
public sealed record AgentInvestigationAsk(
    Guid AttemptId,
    string Title,
    Guid IncidentId,
    string Incident,
    string Kind,
    string Severity,
    string Namespace,
    string Workload,
    string? Cluster,
    string? Repository,
    DateTimeOffset AskedAt,
    DateTimeOffset? PickedUpAt);

/// <summary>A tool of the investigation, as the session reads it in the brief.</summary>
public sealed record RunnerInvestigationTool(string Name, string Description, JsonElement InputSchema);

/// <summary>What <c>GET /api/runner/investigations/{attempt}</c> answers: everything a Job's request carries but the token.</summary>
public sealed record RunnerInvestigationBrief(
    Guid AttemptId,
    string Title,
    Guid IncidentId,
    string SystemPrompt,
    string OpeningMessage,
    IReadOnlyList<RunnerInvestigationTool> Tools,
    DateTimeOffset AnswerBy,
    JsonElement? ConcludeSchema,
    JsonElement? PlanSchema);

/// <summary>
/// What a runner's session answered (<c>POST /api/runner/investigation</c>): the arguments of the
/// two calls a Job makes at its end. Applied through the same <c>conclude</c> and
/// <c>propose_plan</c> tools, so grounding is the Job's.
/// </summary>
/// <param name="Conclude">
/// <c>conclude</c>'s arguments: <c>findings</c> (each citing <c>step_id</c>s of the tools it called
/// through the runner, and verbatim excerpts), <c>summary</c>, <c>confidence</c>, optional
/// <c>code_refs</c>.
/// </param>
/// <param name="Plan">
/// <c>propose_plan</c>'s arguments, optional. An action's <c>evidence_finding_ids</c> name findings
/// by their index in <c>conclude.findings</c> ("0", "1"): the session cannot know the ids grounding
/// gives them.
/// </param>
/// <param name="Model">The model the session ran, when it says.</param>
/// <param name="Repository">The repository the session read, for the code references.</param>
/// <param name="Ref">The commit it read.</param>
public sealed record RunnerInvestigationAnswer(
    Guid AttemptId,
    JsonElement? Conclude,
    JsonElement? Plan,
    string? Runner,
    string? Model = null,
    string? Repository = null,
    string? Ref = null,
    int? Turns = null);

public enum RunnerInvestigationOutcome
{
    Applied = 0,

    /// <summary>No run with that attempt waits for a runner: it ended, went to the Job, or Hephaisto restarted.</summary>
    NotWaiting = 1,
    Invalid = 2,
}

/// <summary>One investigation with the runner, while its run waits for it.</summary>
public sealed class RunnerInvestigationRun
{
    public required AgentInvestigationAsk Ask { get; init; }

    public required string SystemPrompt { get; init; }

    public required string OpeningMessage { get; init; }

    /// <summary>The run's tools by name - the same wrapped objects a Job's endpoint serves - without <c>conclude</c> and <c>propose_plan</c>.</summary>
    public required IReadOnlyDictionary<string, AIFunction> Tools { get; init; }

    /// <summary><c>conclude</c>'s and <c>propose_plan</c>'s input schemas: the shape of the answer's two parts.</summary>
    public JsonElement? ConcludeSchema { get; init; }

    public JsonElement? PlanSchema { get; init; }

    /// <summary>How long a session has for its answer once it took the run.</summary>
    public TimeSpan Deadline { get; init; }

    /// <summary>Until when the session may answer: the pick-up window, or once taken the deadline.</summary>
    public DateTimeOffset AnswerBy { get; set; }

    public string? Runner { get; set; }

    public DateTimeOffset? PickedUpAt { get; set; }

    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    internal void CountCall() => Interlocked.Increment(ref _calls);

    /// <summary>The answer, once the runner posted one; the run applies it and says how it went.</summary>
    internal TaskCompletionSource<(RunnerInvestigationAnswer Answer, TaskCompletionSource<string> Applied)> Answer { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
/// The investigations with the runner on the developer machine (v0.17.0), as far as this process
/// knows: handed out in <see cref="ForRunner"/>, taken by a reported session, called into by its
/// tool calls, and answered.
/// </summary>
/// <remarks>
/// <para>
/// <b>In memory, on purpose</b>. A run holds its
/// worker slot while it waits, exactly as it waits for a Job; an agent restart forgets it, the
/// session's answer is refused (404), and <c>StrandedIncidentRequeue</c> re-runs the incident.
/// </para>
/// <para>
/// <b>The session gets the run's read-only tools and nothing else</b>, through the runner's door
/// (a GitHub token of an allowed login), for one attempt until it answered or was given up. Every
/// call is a recorded step, as on the investigator port; <c>conclude</c> and <c>propose_plan</c>
/// are not served here - the answer file is the end.
/// </para>
/// </remarks>
public sealed class RunnerInvestigations(IClock clock)
{
    private readonly ConcurrentDictionary<Guid, RunnerInvestigationRun> runs = new();

    /// <summary>The longest answer taken, in bytes of JSON.</summary>
    public const int MaxAnswerBytes = 256 * 1024;

    /// <summary>Tools a session may not call through the runner: the end of a run is its answer.</summary>
    internal static readonly HashSet<string> Withheld = new(StringComparer.Ordinal) { "conclude", InvestigationRunner.ProposePlanToolName };

    /// <summary>The runs with the runner, oldest first. The runner starts a session for each it has none for.</summary>
    public IReadOnlyList<AgentInvestigationAsk> ForRunner =>
        [.. runs.Values.Where(r => !r.Answer.Task.IsCompleted)
            .Select(r => r.Ask with { PickedUpAt = r.PickedUpAt })
            .OrderBy(r => r.AskedAt)];

    public int Count => runs.Count;

    public RunnerInvestigationRun? Find(Guid attemptId) => runs.TryGetValue(attemptId, out var run) ? run : null;

    public void Open(RunnerInvestigationRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        runs[run.Ask.AttemptId] = run;
    }

    public void Close(Guid attemptId)
    {
        runs.TryRemove(attemptId, out _);
    }

    /// <summary>A runner reported a session for the run, or the session called a tool: it is taken.</summary>
    public void PickedUp(Guid attemptId, string runner)
    {
        if (runs.TryGetValue(attemptId, out var run) && run.PickedUpAt is null)
        {
            run.Runner = runner;
            run.PickedUpAt = clock.UtcNow;
        }
    }

    /// <summary>
    /// The brief a session reads first, or null when the run does not wait for a runner. Reading it
    /// does not take the run: a launch that fails after it must not hold the incident for the whole
    /// deadline. The session's report, or its first tool call, takes it.
    /// </summary>
    public RunnerInvestigationBrief? Brief(Guid attemptId)
    {
        if (Find(attemptId) is not { } run || run.Answer.Task.IsCompleted)
        {
            return null;
        }

        return new RunnerInvestigationBrief(
            run.Ask.AttemptId,
            run.Ask.Title,
            run.Ask.IncidentId,
            run.SystemPrompt,
            run.OpeningMessage,
            [.. run.Tools.Values.Select(t => new RunnerInvestigationTool(t.Name, t.Description, t.JsonSchema))],
            (run.PickedUpAt ?? clock.UtcNow) + run.Deadline,
            run.ConcludeSchema,
            run.PlanSchema);
    }

    /// <summary>
    /// One of the run's tools, called for the session: recorded as a step like a Job's call on the
    /// investigator port, and answered with the same text. Null when the run does not wait.
    /// </summary>
    public async Task<JsonObject?> CallAsync(Guid attemptId, string runner, JsonObject? parameters, CancellationToken ct)
    {
        if (Find(attemptId) is not { } run || run.Answer.Task.IsCompleted)
        {
            return null;
        }

        PickedUp(attemptId, runner);

        var name = parameters?["name"]?.GetValue<string>() ?? string.Empty;

        if (Withheld.Contains(name))
        {
            return ToolResult(
                $"REFUSED: {name} is not called here. Write your answer to the file the prompt names; the runner hands it to Hephaisto.", isError: true);
        }

        if (run.Tools.ContainsKey(name))
        {
            run.CountCall();
        }

        return await CallToolAsync(run.Tools, name, parameters, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A session's answer: checked for its shape here, applied by the run that waits for it. Waits
    /// up to <paramref name="wait"/> for the run to say what grounding kept.
    /// </summary>
    public async Task<(RunnerInvestigationOutcome Outcome, string Message)> AnswerAsync(RunnerInvestigationAnswer answer, TimeSpan wait, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(answer);

        if (Find(answer.AttemptId) is not { } run || run.Answer.Task.IsCompleted)
        {
            return (RunnerInvestigationOutcome.NotWaiting, "no investigation with that attempt waits for a runner: it ended, went to the Job, or Hephaisto restarted");
        }

        if (Problem(answer) is { } problem)
        {
            return (RunnerInvestigationOutcome.Invalid, problem);
        }

        var applied = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        if (!run.Answer.TrySetResult((answer, applied)))
        {
            return (RunnerInvestigationOutcome.NotWaiting, "this investigation took an answer already, or went to the Job a moment ago");
        }

        try
        {
            var said = await applied.Task.WaitAsync(wait, ct).ConfigureAwait(false);
            return (RunnerInvestigationOutcome.Applied, said);
        }
        catch (TimeoutException)
        {
            return (RunnerInvestigationOutcome.Applied, "taken; the investigation applies it");
        }
    }

    /// <summary>Why an answer cannot be applied, or null. Its findings are judged by grounding, not here.</summary>
    internal static string? Problem(RunnerInvestigationAnswer answer)
    {
        if (answer.Conclude is not { ValueKind: JsonValueKind.Object } conclude)
        {
            return "an answer needs conclude: an object with findings and a summary";
        }

        if (!conclude.TryGetProperty("findings", out var findings) || findings.ValueKind != JsonValueKind.Array)
        {
            return "conclude needs findings, a list (empty when nothing could be established)";
        }

        if (!conclude.TryGetProperty("summary", out var summary) || summary.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(summary.GetString()))
        {
            return "conclude needs a summary";
        }

        if (answer.Plan is { } plan && plan.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined))
        {
            return "plan, when given, is an object";
        }

        var size = conclude.GetRawText().Length + (answer.Plan?.GetRawText().Length ?? 0);

        return size > MaxAnswerBytes ? $"an answer holds at most {MaxAnswerBytes} bytes" : null;
    }

    /// <summary>The session title of a run: the workload, the word, the attempt - one session per run.</summary>
    public static string SessionTitle(string @namespace, string workload, Guid attemptId) =>
        $"{Safe(@namespace)}/{Safe(workload)} investigation {attemptId:N}";

    /// <summary>The attempt in a session title <see cref="SessionTitle"/> wrote, or null.</summary>
    public static Guid? Attempt(string? title)
    {
        var parts = (title ?? string.Empty).Trim().Split(' ');

        return parts is [_, "investigation", var id] && id.Length == 32 && Guid.TryParseExact(id, "N", out var attempt) ? attempt : null;
    }

    private static string Safe(string part)
    {
        var kept = new string([.. (part ?? string.Empty).Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_')]);

        return kept.Length == 0 ? "-" : kept;
    }

    internal static async Task<JsonObject> CallToolAsync(
        IReadOnlyDictionary<string, AIFunction> tools, string name, JsonObject? parameters, CancellationToken ct)
    {
        if (!tools.TryGetValue(name, out var tool))
            return ToolResult($"REFUSED: there is no tool '{name}' in this investigation.", isError: true);

        try
        {
            var result = await tool.InvokeAsync(Arguments(parameters?["arguments"] as JsonObject), ct).ConfigureAwait(false);

            return ToolResult(result switch
            {
                null => "(no result)",
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } e => e.GetString() ?? string.Empty,
                _ => JsonSerializer.Serialize(result),
            }, isError: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // SafeToolDecorator turns a failing tool into text itself; this is only a binding failure
            // (a missing required argument, say), which the model can correct from the message.
            return ToolResult($"ERROR: {name} could not be called: {ex.Message}", isError: true);
        }
    }

    /// <summary>
    /// Arguments as the in-process loop hands them over, with one improvement: a string is a
    /// <see cref="string"/>, not a <see cref="JsonElement"/>, so <see cref="Llm.SafeToolDecorator"/>'s
    /// range and time-bound refusals read it. Everything else stays a <see cref="JsonElement"/>, which
    /// every binder here accepts.
    /// </summary>
    internal static AIFunctionArguments Arguments(JsonObject? arguments)
    {
        var bound = new AIFunctionArguments();

        if (arguments is null)
            return bound;

        foreach (var (key, value) in arguments)
        {
            bound[key] = value switch
            {
                null => null,
                JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
                _ => JsonSerializer.SerializeToElement(value),
            };
        }

        return bound;
    }

    internal static JsonObject ToolResult(string text, bool isError) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = isError,
    };
}
