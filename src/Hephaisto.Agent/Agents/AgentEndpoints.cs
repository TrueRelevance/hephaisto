using System.Text.Json.Nodes;
using Hephaisto.Agent.Investigations.Jobs;
using Hephaisto.Agent.Planner;

namespace Hephaisto.Agent.Agents;

/// <param name="ItemId">The board item the runner started a session for.</param>
public sealed record RunnerStarted(string ItemId);

/// <summary>
/// The runner's door (<c>/api/runner</c>, v0.16.0) and the console's read of the agents
/// (<c>/api/agents</c>). The runner's routes are outside the console's sign-in: a runner proves
/// who it is with a GitHub token (<see cref="RunnerIdentity"/>), checked on every request.
/// </summary>
public static class AgentEndpoints
{
    public const string LoginItem = "hephaisto.runner.login";

    /// <summary>Routes under <c>/api/runner</c>; the caller makes the group anonymous and adds <see cref="RequireRunner"/>.</summary>
    public static RouteGroupBuilder MapRunnerEndpoints(this RouteGroupBuilder runner)
    {
        ArgumentNullException.ThrowIfNull(runner);

        runner.MapGet("/work", (AgentBoard agents) => TypedResults.Ok(agents.Work())).WithName("ReadRunnerWork");

        runner.MapPost("/report", (AgentRunnerReport report, HttpContext http, AgentBoard agents) =>
            {
                agents.Report(report, (string)http.Items[LoginItem]!);
                return TypedResults.NoContent();
            })
            .WithName("ReceiveRunnerReport");

        // A session the runner started for an issue the board handed over unasked (auto start):
        // the label and In progress go on it now, so a person sees it is taken. A person's click
        // already did both; repeating it changes nothing.
        runner.MapPost("/started", async (RunnerStarted started, HttpContext http, PlannerService planner, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(started.ItemId))
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["itemId"] = ["itemId is required."] });
                }

                var login = (string)http.Items[LoginItem]!;
                var result = await planner.SetAgentAsync(started.ItemId.Trim(), true, $"agent runner ({login})", ct).ConfigureAwait(false);

                return result.Outcome == PlannerActionOutcome.Done
                    ? Results.Ok(new { message = result.Message })
                    : Results.Conflict(new { message = result.Message });
            })
            .WithName("ReceiveRunnerStarted");

        // What a session the runner started for an ask of Claude's answered (rc5): Hephaisto posts
        // it on the issue as the analysis, from its own account - the session never writes there.
        runner.MapPost("/analysis", async (RunnerAnalysis answer, HttpContext http, TriageRunner triage, CancellationToken ct) =>
            {
                if (answer is null || answer.AttemptId == Guid.Empty)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["attemptId"] = ["attemptId is required."] });
                }

                var (outcome, message) = await triage.AnswerAsync(answer, (string)http.Items[LoginItem]!, ct).ConfigureAwait(false);

                return outcome switch
                {
                    TriageAnswerOutcome.Posted => Results.Ok(new { message }),
                    TriageAnswerOutcome.NotWaiting => Results.NotFound(new { message }),
                    TriageAnswerOutcome.Invalid => Results.ValidationProblem(new Dictionary<string, string[]> { ["answer"] = [message] }),
                    _ => Results.Conflict(new { message }),
                };
            })
            .WithName("ReceiveRunnerAnalysis");

        // An investigation on the developer machine (v0.17.0). The session reads its brief - the
        // prompt a Job would get and the run's read-only tools - calls those tools through the
        // runner, each call a recorded step, and the runner hands its answer on. 404 for an attempt
        // that does not wait for a runner: it ended, went to the Job, or Hephaisto restarted.
        runner.MapGet("/investigations/{attemptId:guid}", (Guid attemptId, RunnerInvestigations investigations) =>
                investigations.Brief(attemptId) is { } brief ? Results.Ok(brief) : Results.NotFound(new { message = "no investigation with that attempt waits for a runner" }))
            .WithName("ReadRunnerInvestigation");

        runner.MapPost("/investigations/{attemptId:guid}/call", async (Guid attemptId, JsonObject call, HttpContext http, RunnerInvestigations investigations, CancellationToken ct) =>
            {
                var result = await investigations.CallAsync(attemptId, (string)http.Items[LoginItem]!, call, ct).ConfigureAwait(false);

                return result is null ? Results.NotFound(new { message = "no investigation with that attempt waits for a runner" }) : Results.Ok(result);
            })
            .WithName("CallRunnerInvestigationTool");

        runner.MapPost("/investigation", async (RunnerInvestigationAnswer answer, RunnerInvestigations investigations, CancellationToken ct) =>
            {
                if (answer is null || answer.AttemptId == Guid.Empty)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["attemptId"] = ["attemptId is required."] });
                }

                var (outcome, message) = await investigations.AnswerAsync(answer, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);

                return outcome switch
                {
                    RunnerInvestigationOutcome.Applied => Results.Ok(new { message }),
                    RunnerInvestigationOutcome.NotWaiting => Results.NotFound(new { message }),
                    _ => Results.ValidationProblem(new Dictionary<string, string[]> { ["answer"] = [message] }),
                };
            })
            .WithName("ReceiveRunnerInvestigation");

        return runner;
    }

    public static IEndpointRouteBuilder MapAgentEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet("/api/agents", (AgentBoard agents) => TypedResults.Ok(new { enabled = agents.Enabled, runners = agents.Runners, work = agents.Work() }))
            .WithName("ReadAgents");

        return app;
    }

    /// <summary>404 while agents are off (the door does not exist), 401 without an allowed runner's token.</summary>
    public static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> RequireRunner() =>
        async (context, next) =>
        {
            var http = context.HttpContext;
            var services = http.RequestServices;

            if (!services.GetRequiredService<AgentBoard>().Enabled)
            {
                return Results.NotFound();
            }

            var login = await services.GetRequiredService<RunnerIdentity>()
                .LoginAsync(http.Request.Headers.Authorization.ToString(), http.RequestAborted).ConfigureAwait(false);

            if (login is null)
            {
                http.Response.Headers.WWWAuthenticate = "Bearer";
                return Results.Unauthorized();
            }

            http.Items[LoginItem] = login;
            return await next(context).ConfigureAwait(false);
        };
}
