using Microsoft.Extensions.DependencyInjection;

using Hephaisto.Agent.Deployments;
using Hephaisto.Core.Planning;

namespace Hephaisto.IntegrationTests;

/// <summary>
/// The deployment tracker's followed commits against a real database (v0.16.0-rc9): the state
/// comes back from jsonb as it went in, a save replaces the row, and old finished ones go.
/// The restart itself is pinned in memory (DeploymentTrackerTests).
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class DeploymentStoreTests(PostgresFixture pg)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 50, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FollowedState State(string sha, DateTimeOffset? startup = null, DateTimeOffset? finished = null) =>
        new("TrueRelevance/CaitCsvExporter", sha, Now.AddMinutes(-20),
            [new DeploymentStep("build", Now.AddMinutes(-20), "https://ci/run/1", null), new DeploymentStep("promoted", Now.AddMinutes(-15), null, "deploy commit b89d945")],
            ["rolled out: every pod of the image runs 54f321f (2)"],
            [new BoardPullRequest("TrueRelevance/CaitCsvExporter", 61, "https://github.com/TrueRelevance/CaitCsvExporter/pull/61", BoardPullState.Merged, Now.AddMinutes(-21))],
            ["TrueRelevance/CaitCsvExporter#58"], 1, "2 of 2", Now, startup, null, finished, null);

    [Fact]
    public async Task A_followed_commit_comes_back_as_it_was_written_and_old_finished_ones_are_pruned()
    {
        await pg.ResetAsync();
        var store = Store();

        await store.SaveAsync([State("54f321f00"), State("aaaaaaa00", finished: Now.AddDays(-8))], Now, Ct);
        await store.SaveAsync([State("54f321f00", startup: Now.AddMinutes(5))], Now.AddMinutes(5), Ct);

        var back = await store.LoadAsync(Now.AddDays(-7), Ct);

        var kept = back.Should().ContainSingle("the one finished more than a week ago is deleted").Subject;
        kept.StartupAskedAt.Should().Be(Now.AddMinutes(5), "a save replaces the row");
        kept.Steps.Should().BeEquivalentTo(State("x").Steps);
        kept.PullRequests.Single().State.Should().Be(BoardPullState.Merged);
        kept.Issues.Should().Equal("TrueRelevance/CaitCsvExporter#58");
        kept.Pending.Should().ContainSingle();

        await store.DeleteAsync([kept.Key], Ct);
        (await store.LoadAsync(Now.AddDays(-7), Ct)).Should().BeEmpty();
    }

    private EfDeploymentStore Store()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => pg.CreateContext());

        return new EfDeploymentStore(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
    }
}
