using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Hephaisto.Agent.GitHub;
using Hephaisto.Agent.Investigations.Jobs;
using Hephaisto.Agent.Planner;
using Hephaisto.Agent.Reviews;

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

        // A pull request review on the developer machine (#343): the runner takes it before it
        // starts its session (#346) - once, so two runners never review the same head - and answers it. The
        // reviewer posts the answer; a review not taken or not answered in time is asked again (rc25: no Job).
        runner.MapPost("/reviews/{attemptId:guid}/start", (Guid attemptId, HttpContext http, RunnerReviews reviews, IOptionsMonitor<GitHubOptions> github) =>
            {
                var (outcome, message) = reviews.Take(attemptId, RunnerName(http), github.CurrentValue.PullRequestReview.RunnerDeadline);

                return outcome == RunnerReviewOutcome.Taken ? Results.Ok(new { message }) : Results.NotFound(new { message });
            })
            .WithName("StartRunnerReview");

        runner.MapPost("/review", (RunnerReviewAnswer answer, RunnerReviews reviews) =>
            {
                if (answer is null || answer.AttemptId == Guid.Empty)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["attemptId"] = ["attemptId is required."] });
                }

                var (outcome, message) = reviews.Answer(answer);

                return outcome switch
                {
                    RunnerReviewOutcome.Taken => Results.Ok(new { message }),
                    RunnerReviewOutcome.NotWaiting => Results.NotFound(new { message }),
                    _ => Results.ValidationProblem(new Dictionary<string, string[]> { ["answer"] = [message] }),
                };
            })
            .WithName("ReceiveRunnerReview");

        // What coder Jobs did until rc25 - a code fix's plan and implementation, the weekly review's
        // batches: the runner takes a task before it starts its session, once, and answers it with
        // the contract result. 404 for a task that does not wait: it ended, or Hephaisto restarted.
        runner.MapPost("/tasks/{attemptId:guid}/start", (Guid attemptId, HttpContext http, RunnerTasks tasks) =>
            {
                var (outcome, message) = tasks.Take(attemptId, RunnerName(http));

                return outcome == RunnerTaskOutcome.Taken
                    ? Results.Ok(new { message, answerBy = tasks.Find(attemptId)?.AnswerBy })
                    : Results.NotFound(new { message });
            })
            .WithName("StartRunnerTask");

        // Asked by the runner right before it pushes an implementation: a task Hephaisto closed
        // while its session ran (the issue was taken back, the kill switch, a restart) is 404, and
        // nothing is pushed. A coder Job was deleted instead; a session runs on.
        runner.MapGet("/tasks/{attemptId:guid}", (Guid attemptId, RunnerTasks tasks) =>
                tasks.Observe(attemptId).State == RunnerTaskState.Taken
                    ? Results.Ok(new { state = "taken" })
                    : Results.NotFound(new { message = "no task with that attempt is open: it was closed, or Hephaisto restarted" }))
            .WithName("ReadRunnerTask");

        runner.MapPost("/tasks/{attemptId:guid}", (Guid attemptId, RunnerTaskAnswer answer, RunnerTasks tasks) =>
            {
                if (answer is null || answer.AttemptId != attemptId)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["attemptId"] = ["attemptId is the task's, as in the path."] });
                }

                var (outcome, message) = tasks.Answer(answer);

                return outcome switch
                {
                    RunnerTaskOutcome.Taken => Results.Ok(new { message }),
                    RunnerTaskOutcome.NotWaiting => Results.NotFound(new { message }),
                    _ => Results.ValidationProblem(new Dictionary<string, string[]> { ["answer"] = [message] }),
                };
            })
            .WithName("ReceiveRunnerTask");

        return runner;
    }

    /// <summary>The runner's own name when it sent one (<c>?runner=</c>), else the login it authenticated with.</summary>
    private static string RunnerName(HttpContext http) =>
        http.Request.Query["runner"].ToString() is { Length: > 0 and <= 64 } name && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_')
            ? name
            : (string)http.Items[LoginItem]!;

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
