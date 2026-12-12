using System.Text.Json;
using Hephaisto.Agent.Agents;
using Hephaisto.Agent.CodeFix;
using Hephaisto.Core.Abstractions;
using Hephaisto.Core.CodeFix;

namespace Hephaisto.IntegrationTests;

/// <summary>
/// The developer machine, for the code-fix stage (rc25: runner tasks, coder Jobs before): it records
/// every task the coordinator opens and every one it closes, and answers the open ones when a test
/// says what the session wrote. Until then a task waits, as one no runner took yet does.
/// </summary>
internal sealed class RunnerStandIn
{
    private readonly object gate = new();
    private readonly HashSet<(Guid, string)> open = [];
    private readonly HashSet<AgentTaskAsk> seen = new(ReferenceEqualityComparer.Instance);

    public RunnerStandIn()
    {
        Tasks = new RunnerTasks(new Epoch());
        Tasks.Changed += Track;
    }

    public RunnerTasks Tasks { get; }

    /// <summary>Every task opened: its attempt, phase and the request it carried.</summary>
    public List<(Guid AttemptId, CodeFixPhase Phase, string Json)> Launched { get; } = [];

    /// <summary>Every task closed, by <see cref="CodeFixCoordinator.TaskName"/>: collected or cancelled.</summary>
    public List<string> Closed { get; } = [];

    public static string Name(Guid attemptId, CodeFixPhase phase) => CodeFixCoordinator.TaskName(phase, attemptId);

    /// <summary>A session on the machine takes every open task and answers it with <paramref name="resultJson"/>.</summary>
    public void Answer(string resultJson, string? prBody = null)
    {
        using var result = JsonDocument.Parse(resultJson);

        foreach (var ask in Tasks.All)
        {
            if (Tasks.Observe(ask.AttemptId).State is not (RunnerTaskState.Waiting or RunnerTaskState.Taken))
            {
                continue;
            }

            if (ask.PickedUpAt is null)
            {
                Tasks.Take(ask.AttemptId, "macstudio");
            }

            Tasks.Answer(new RunnerTaskAnswer(ask.AttemptId, "macstudio", result.RootElement.Clone(), null, prBody));
        }
    }

    private void Track()
    {
        lock (gate)
        {
            var now = Tasks.All.Select(a => (a.AttemptId, a.Kind)).ToHashSet();

            // Every ask opened, by its instance: a relaunch opens the same attempt anew.
            foreach (var ask in Tasks.All.Where(a => a.PickedUpAt is null && seen.Add(a)))
            {
                Launched.Add((ask.AttemptId, ask.Kind == RunnerTaskKinds.Plan ? CodeFixPhase.Plan : CodeFixPhase.Implement, ask.Request.GetRawText()));
            }

            foreach (var (attemptId, kind) in open.Where(o => !now.Contains(o)))
            {
                Closed.Add(Name(attemptId, kind == RunnerTaskKinds.Plan ? CodeFixPhase.Plan : CodeFixPhase.Implement));
            }

            open.Clear();
            open.UnionWith(now);
        }
    }

    private sealed class Epoch : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }
}
