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

        return app;
    }
}
