using Hephaisto.Agent.Web;

namespace Hephaisto.Agent.Reviews;

/// <summary><c>/api/reviews</c> (v0.16.0): the open pull requests and where each stands with its reviewer.</summary>
public static class PullRequestReviewEndpoints
{
    public static IEndpointRouteBuilder MapPullRequestReviewEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet("/api/reviews", (PullRequestReviewRunner runner) => TypedResults.Ok(runner.Snapshot))
            .WithName("ReadPullRequestReviews");

        // "Look now": lists the open pull requests and starts what is due, instead of waiting for
        // the interval. It decides nothing a pass would not; an approver's, as every click that
        // can start a Job.
        app.MapPost("/api/reviews/pass", async (PullRequestReviewRunner runner, CancellationToken ct) =>
            {
                if (!runner.Enabled)
                {
                    return Results.Conflict(new { message = "pull request reviews are off on this install" });
                }

                await runner.PassAsync(ct, listNow: true).ConfigureAwait(false);
                return Results.Ok(runner.Snapshot);
            })
            .WithName("RunPullRequestReviewPass")
            .RequireAuthorization(AuthenticationExtensions.ApprovePolicy);

        // Who reviews (#343): the reviewer's model and a second opinion's, from the next head on.
        app.MapGet("/api/reviews/reviewer", (PullRequestReviewRunner runner, Microsoft.Extensions.Options.IOptionsMonitor<GitHub.GitHubOptions> github) =>
                TypedResults.Ok(new
                {
                    model = runner.Reviewer.Model,
                    secondModel = runner.Reviewer.SecondModel,
                    changedBy = runner.Reviewer.ChangedBy,
                    changedAt = runner.Reviewer.ChangedAt,
                    offered = github.CurrentValue.PullRequestReview.OfferedModels().Select(m => new { id = m.Id, label = m.Name, onRunner = m.OnRunner }),
                }))
            .WithName("ReadPullRequestReviewer");

        app.MapPut("/api/reviews/reviewer", async (ReviewerRequest body, HttpContext http, PullRequestReviewRunner runner, CancellationToken ct) =>
            {
                var actor = http.User.Identity?.Name is { Length: > 0 } name ? name : "an approver";
                var (changed, message) = await runner.SetReviewerAsync(body.Model, body.SecondModel, actor, ct).ConfigureAwait(false);

                return changed ? Results.Ok(new { message }) : Results.ValidationProblem(new Dictionary<string, string[]> { ["model"] = [message] });
            })
            .WithName("SetPullRequestReviewer")
            .RequireAuthorization(AuthenticationExtensions.ApprovePolicy);

        return app;
    }

    /// <param name="Model">null or empty: the coder's own model.</param>
    /// <param name="SecondModel">null or empty: no second opinion.</param>
    public sealed record ReviewerRequest(string? Model, string? SecondModel);
}
