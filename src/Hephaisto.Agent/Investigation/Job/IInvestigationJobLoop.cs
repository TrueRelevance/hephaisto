using Microsoft.Extensions.AI;
using Hephaisto.Core.Domain;
using Hephaisto.Core.Investigations;

namespace Hephaisto.Agent.Investigations.Jobs;

/// <summary>Whether one investigation's model loop goes to the developer machine, and why.</summary>
public sealed record JobLoopDecision(ExecutorChoice Choice, string Explanation)
{
    public bool UseJob => Choice == ExecutorChoice.Job;

    /// <summary>The runner on the developer machine that reported lately; null while none did.</summary>
    public string? Runner { get; init; }

    public static JobLoopDecision InProcess(string why) => new(ExecutorChoice.InProcessByMode, why);
}

/// <summary>What the investigation hands the developer machine's model loop: exactly what its own loop would use.</summary>
public sealed record JobLoopContext
{
    public required Incident Incident { get; init; }

    public required Guid InvestigationId { get; init; }

    /// <summary>The prompt <see cref="PromptComposer"/> composed - the one source of the investigation prompt.</summary>
    public required string SystemPrompt { get; init; }

    public required string OpeningMessage { get; init; }

    /// <summary>Already wrapped by <see cref="Llm.SafeToolDecorator"/>, bound to <see cref="Recorder"/>.</summary>
    public required IReadOnlyList<AIFunction> Tools { get; init; }

    public required InvestigationRecorder Recorder { get; init; }

    public required InvestigationRunner.ConclusionHolder Conclusion { get; init; }

    /// <summary>
    /// What conclude grounded and propose_plan proposed. Null for a loop that does not plan, whose
    /// run is settled by conclude alone.
    /// </summary>
    public InvestigationRunner.JobPlanning? Planning { get; init; }

    /// <summary>What <see cref="IInvestigationJobLoop.DecideAsync"/> said.</summary>
    public JobLoopDecision? Decision { get; init; }
}

/// <summary>How the developer machine's model loop ended.</summary>
public sealed record JobLoopOutcome
{
    /// <summary>How the loop ended.</summary>
    public TerminationReason Termination { get; init; } = TerminationReason.Faulted;

    /// <summary>The model the session reported, when it reported one.</summary>
    public string? ModelId { get; init; }

    /// <summary>Model turns the session reported, for <see cref="Investigation.StepsUsed"/>.</summary>
    public int Turns { get; init; }

    public string? Error { get; init; }

    /// <summary>
    /// The conclude call's code references the runner confirmed in its checkout, keyed by the index
    /// of the finding in that call. Empty without source access.
    /// </summary>
    public IReadOnlyList<CodeFix.Contract.InvestigateCodeRef> CodeRefs { get; init; } = [];

    /// <summary>The repository the investigator read, when it read one.</summary>
    public string? Repository { get; init; }

    /// <summary>The commit it read.</summary>
    public string? AnalysedRef { get; init; }

    /// <summary>Who ran the loop, as <see cref="Investigation.Executor"/> records it.</summary>
    public string Executor { get; init; } = InvestigationExecutors.Runner;
}

/// <summary>
/// The investigation's model loop, run somewhere other than this process (v0.12.0 F5): since
/// rc25, a session on the developer machine.
/// </summary>
/// <remarks>
/// <para>
/// <b>Only the model loop.</b> The runner still builds the tools, records every step, grounds the
/// conclusion and plans; an implementation only decides whether it takes a run and drives the
/// remote model against the tools it is handed. That is what keeps grounding honest: every
/// citation is still checked against bytes Hephaisto's own tools returned.
/// </para>
/// <para>
/// Optional on <see cref="InvestigationRunner"/>. The eval harness and every test that builds a
/// runner by hand pass none, and get exactly the v0.11 loop.
/// </para>
/// </remarks>
public interface IInvestigationJobLoop
{
    /// <summary>Whether this investigation goes to the developer machine. Waits for a place there; never throws.</summary>
    Task<JobLoopDecision> DecideAsync(Incident incident, CancellationToken ct);

    /// <summary>
    /// The budget the session's tool calls are held to, derived from the in-process one. Its wall
    /// clock is the pick-up window and the session's deadline; its tool calls may be more, because a
    /// model on a subscription is not the one the in-process defaults were sized for.
    /// </summary>
    Llm.InvestigationBudgetOptions BudgetFor(Llm.InvestigationBudgetOptions inProcess, JobLoopDecision? decision = null);

    /// <summary>Runs the model loop on the developer machine. A session that did not answer is an outcome with an error, not a throw.</summary>
    Task<JobLoopOutcome> RunAsync(JobLoopContext context, CancellationToken ct);
}
