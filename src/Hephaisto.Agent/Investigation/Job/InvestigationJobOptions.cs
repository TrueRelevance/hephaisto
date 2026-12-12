using Hephaisto.Core.Investigations;

namespace Hephaisto.Agent.Investigations.Jobs;

/// <summary>
/// Investigation on the developer machine (v0.17.0; rc25: the in-cluster Job is gone). Bound from
/// <c>Investigation:Job:*</c> - the name is kept so the chart's keys and the console's executor
/// switch read as before; <c>job</c> as the executor means the developer machine now.
/// </summary>
public sealed class InvestigationJobOptions
{
    public const string SectionName = "Investigation:Job";

    /// <summary>Whether the developer machine may investigate at all; off resolves every investigation in-process.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The environment arm, kept raw so the strict parser in
    /// <see cref="InvestigationExecutorResolver"/> sees exactly what was typed.
    /// </summary>
    public string? Executor { get; set; }

    /// <summary>The cap on the session's calls of the investigation's tools, when above the in-process one.</summary>
    public int MaxTurns { get; set; } = 60;

    /// <summary>How often a run looks for its answer, and a waiting one for a place.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>How long a run waits for a runner to start a session for it; then it escalates without a conclusion.</summary>
    public TimeSpan PickUpWithin { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How long a runner's session has for its answer once it took the run.</summary>
    public TimeSpan RunnerDeadline { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>At most this many investigations with the runner at once; one beyond it waits for a place.</summary>
    public int MaxOnRunner { get; set; } = 2;
}
