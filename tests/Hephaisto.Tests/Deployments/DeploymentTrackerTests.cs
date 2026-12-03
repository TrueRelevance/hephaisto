using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Hephaisto.Agent.Agents;
using Hephaisto.Agent.CodeFix;
using Hephaisto.Agent.Deployments;
using Hephaisto.Agent.GitHub;
using Hephaisto.Agent.Health;
using Hephaisto.Agent.Investigations;
using Hephaisto.Agent.Planner;
using Hephaisto.Agent.Reviews;
using Hephaisto.Core.Planning;
using Hephaisto.Tests.Eval;
using Hephaisto.Tests.Investigations;
using Hephaisto.Tests.Planner;
using Hephaisto.Tests.TestData;

namespace Hephaisto.Tests.Deployments;

/// <summary>
/// Following a merge into production (#322): the CI's stages, the merged pull request and its
/// issue, the rollout from the metrics, and the two checks the coding agent is asked for.
/// </summary>
public class DeploymentTrackerTests
{
    private const string Sha = "f32dc1d9406a55ce2ec65a34cf55d6ab140d70c0";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void A_ci_event_is_refused_while_it_is_off_and_when_it_is_not_one()
    {
        var (tracker, _, options, _, _) = Parts();
        options.Deployments.Enabled = false;

        tracker.Receive(Event("build")).Should().Be("following deployments is off on this install");

        options.Deployments.Enabled = true;
        tracker.Receive(Event("build") with { Repository = "acme" }).Should().Be("repository must be owner/repo");
        tracker.Receive(Event("build") with { Sha = "main" }).Should().Be("sha must be 7 to 64 hex digits");
        tracker.Receive(Event("deployed")).Should().Be("stage must be build, failed or promoted");
        tracker.Recent.Should().BeEmpty();

        tracker.Receive(Event("build")).Should().BeNull();
        tracker.Recent.Should().ContainSingle().Which.Should().Match<DeploymentView>(v => v.Repository == "acme/api" && v.State == "building" && v.Short == "f32dc1d");
    }

    [Fact]
    public async Task A_merge_is_followed_to_its_issue_through_the_rollout_and_both_checks_and_the_closed_issue_stays_the_agents_work()
    {
        var (tracker, github, options, clock, planner) = Parts(pods: (3, 3));
        options.Deployments.Services.Add(new GitHubDeploymentServiceOptions { Repository = "acme/api", SettleFor = TimeSpan.FromMinutes(45), Checks = ["the upload ran"] });
        await planner.ReadAsync(false, Ct);
        github.CommitPulls.Add(Pull(433, "Closes #431"));
        github.Calls.Clear();

        tracker.Receive(Event("build"));
        tracker.Receive(Event("promoted") with { DeployCommit = "b89d945" });
        await tracker.TickAsync(Ct);

        var view = tracker.ForIssue("acme/api#431").Should().ContainSingle().Subject;
        view.State.Should().Be("rolled out");
        view.Pods.Should().Be("3 of 3");
        view.StartupDueAt.Should().Be(view.RolledOutAt + TimeSpan.FromMinutes(5));
        view.SettledDueAt.Should().Be(view.RolledOutAt + TimeSpan.FromMinutes(45), "the service's own settle time, not the default 20 minutes");
        DeploymentTimeline.Of(view, null, clock.UtcNow).Next.Should().Be(new NextCheck("startup", view.StartupDueAt!.Value, Overdue: false));
        view.PullRequests.Should().ContainSingle().Which.Number.Should().Be(433);
        github.Calls.Should().StartWith($"commit pulls acme/api@{Sha}");
        ActivityLines(github).Should().Contain(l => l.Contains("CI builds f32dc1d", StringComparison.Ordinal))
            .And.Contain(l => l.Contains("CI promoted f32dc1d, deploy commit b89d945", StringComparison.Ordinal))
            .And.Contain(l => l.Contains("rolled out: every pod of the image runs f32dc1d (3)", StringComparison.Ordinal));
        AgentMessages(github).Should().BeEmpty("the startup check waits for the first minutes of logs");

        clock.UtcNow += TimeSpan.FromMinutes(5);
        await tracker.TickAsync(Ct);

        var startup = AgentMessages(github).Should().ContainSingle().Subject;
        startup.Should().StartWith("<!-- hephaisto:agent-message from=Hephaisto deployments relayed=false -->\nStartup check of the deployment of acme/api@f32dc1d");
        startup.Should().Contain("`tr-svc-api`").And.Contain("Never kubectl").And.Contain("- the upload ran").And.NotContain("--remove-label");
        github.Calls.Should().Contain("label acme/api#431 not verified").And.NotContain("label acme/api#431 agent", "a check is the agent's work without handing the issue over");
        tracker.ForIssue("acme/api#431").Single().State.Should().Be("startup check asked");
        tracker.Verifying(planner.BoardItem("PVTI_431")! with { Labels = [new BoardLabel("not verified", clock.UtcNow)] }).Should().BeTrue();

        clock.UtcNow += TimeSpan.FromMinutes(20);
        await tracker.TickAsync(Ct);
        AgentMessages(github).Should().ContainSingle("this service settles for 45 minutes, not the default 20");

        clock.UtcNow += TimeSpan.FromMinutes(20);
        await tracker.TickAsync(Ct);

        var settled = AgentMessages(github).Should().HaveCount(2).And.Subject.Last();
        settled.Should().Contain("Settled check of the deployment").And.Contain("--remove-label \"not verified\"");
        ActivityLines(github).Should().Contain(l => l.Contains("startup check asked", StringComparison.Ordinal))
            .And.Contain(l => l.Contains("settled check asked", StringComparison.Ordinal));
        tracker.ForIssue("acme/api#431").Single().State.Should().Be("settled check asked");

        // Without the agent label, and after the merge closed the issue: still the agent's work, so the runner can start a session for the check.
        // The issue carries the label the startup check put on, until the settled check says works.
        github.Shape = b => b with { Items = [.. b.Items.Select(i => i.Number == 431 ? i with { Labels = [.. i.Labels, new BoardLabel("not verified", clock.UtcNow)] } : i)] };
        await planner.ReadAsync(false, Ct);
        var board = new AgentBoard(new PlannerServiceTests.StaticOptions<GitHubOptions>(options), planner, Reviews(options), clock, tracker);
        board.Work().Issues.Should().ContainSingle(i => i.Number == 431 && i.Check);
        await planner.CloseAsync("PVTI_431", notPlanned: false, "flo", Ct);
        board.Work().Issues.Should().ContainSingle(i => i.Number == 431);

        clock.UtcNow += DeploymentTracker.VerifyingFor;
        board.Work().Issues.Should().BeEmpty();

        github.Calls.Clear();
        await tracker.TickAsync(Ct);
        github.Calls.Should().BeEmpty("a finished commit is not looked at again");
    }

    [Fact]
    public async Task A_merge_is_on_its_way_into_production_until_the_settled_check_took_the_label_off_and_meanwhile_is_no_decision_nor_finished_work()
    {
        var (tracker, github, options, clock, planner) = Parts(pods: (1, 3));
        options.Agents.Enabled = true;
        await planner.ReadAsync(false, Ct);
        github.CommitPulls.Add(Pull(433, "Part of acme/api#431"));
        BoardItem Issue() => planner.BoardItem("PVTI_431")!;

        tracker.Receive(Event("build"));
        await tracker.TickAsync(Ct);
        tracker.Deploying(Issue()).Should().BeTrue("CI builds it: the merge is the deployment's");

        // While it is followed the merge is no "merged, still open" decision, and closing does not archive the agent's session.
        var board = new AgentBoard(new PlannerServiceTests.StaticOptions<GitHubOptions>(options), planner, Reviews(options), clock, tracker);
        var rules = new PlannerRules([], TimeSpan.FromDays(5), Deploying: tracker.Deploying);
        PlannerQueue.Build(planner.Kept!.Board!, rules, clock.UtcNow).Single(e => e.Item.Number == 431).Reason.Should().NotBe(PlannerReason.MergedStillOpen);
        PlannerQueue.Build(planner.Kept!.Board!, rules with { Deploying = null }, clock.UtcNow).Single(e => e.Item.Number == 431).Reason.Should().Be(PlannerReason.MergedStillOpen);
        await planner.CloseAsync("PVTI_431", notPlanned: false, "flo", Ct);
        board.Work().Finished.Should().NotContain("acme/api#431", "its merge is still followed: the agent keeps its session");

        // Settled check asked; the label it takes off when the change works is what ends it.
        var item = Issue() with { Labels = [new BoardLabel("not verified", clock.UtcNow)] };
        tracker.AllFollowed().Single().StartupAskedAt = clock.UtcNow;
        tracker.AllFollowed().Single().SettledAskedAt = clock.UtcNow;
        tracker.AllFollowed().Single().FinishedAt = clock.UtcNow;
        tracker.Deploying(item).Should().BeTrue("the settled check has not said works");
        tracker.Deploying(item with { Labels = [] }).Should().BeFalse("the settled check took the label off");

        // The same ends the check as the agent's work: a closed issue whose settled check passed is done, and its session can go (hephaisto#324).
        tracker.Verifying(item).Should().BeTrue("the settled check has not said works");
        tracker.Verifying(item with { Labels = [] }).Should().BeFalse("the settled check took the label off");
    }

    [Fact]
    public async Task A_repository_whose_image_runs_nowhere_is_not_followed_and_a_build_said_again_is_nothing_new()
    {
        var (tracker, github, _, _, planner) = Parts(image: 0);
        await planner.ReadAsync(false, Ct);
        github.CommitPulls.Add(Pull(433, "Part of acme/api#431"));

        // A build said three times, as dev-context's CI did on 2026-12-02: one step.
        tracker.Receive(Event("build")).Should().BeNull();
        tracker.Receive(Event("build")).Should().BeNull();
        tracker.Receive(Event("build")).Should().BeNull();
        tracker.Recent.Should().ContainSingle().Which.Steps.Should().ContainSingle();

        // Its image runs nowhere: no deployed service, no longer followed, and its next events are taken quietly.
        await tracker.TickAsync(Ct);
        tracker.Recent.Should().BeEmpty();
        tracker.Receive(Event("promoted")).Should().BeNull("the CI is not refused");
        tracker.Recent.Should().BeEmpty();
        ActivityLines(github).Should().BeEmpty("nothing is written on an issue for it");
    }

    [Fact]
    public async Task A_commit_given_up_on_before_its_image_was_known_to_run_nowhere_leaves_on_the_next_pass()
    {
        // Hephaisto's own commits before rc4: given up after six hours, then a week on the today page.
        var (tracker, _, _, clock, _) = Parts(image: 0);
        tracker.Receive(Event("build"));
        tracker.AllFollowed().Single().FinishedAt = clock.UtcNow;
        tracker.AllFollowed().Single().Problem = "not rolled out in time";
        tracker.Recent.Single().State.Should().Be("given up");

        await tracker.TickAsync(Ct);

        tracker.Recent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_dismissed_commit_is_no_longer_followed_until_its_ci_speaks_again()
    {
        var (tracker, _, _, _, _) = Parts(pods: (2, 5));
        tracker.Receive(Event("build"));
        await tracker.TickAsync(Ct);

        tracker.Dismiss("acme/api", Sha.ToUpperInvariant(), "flo").Should().BeTrue();
        tracker.Recent.Should().BeEmpty();
        tracker.Dismiss("acme/api", Sha, "flo").Should().BeFalse("it is gone already");

        await tracker.TickAsync(Ct);
        tracker.Recent.Should().BeEmpty("a pass does not bring it back");

        tracker.Receive(Event("build")).Should().BeNull();
        tracker.Recent.Should().ContainSingle("a new build of the commit is followed again");
    }

    [Fact]
    public async Task A_lost_promote_is_no_stuck_commit_and_a_rollout_that_never_comes_is_given_up_on()
    {
        var (tracker, github, options, clock, planner) = Parts(pods: (2, 5));
        await planner.ReadAsync(false, Ct);
        github.CommitPulls.Add(Pull(433, "Part of acme/api#431"));

        tracker.Receive(Event("build"));
        await tracker.TickAsync(Ct);
        tracker.Recent.Single().Pods.Should().BeNull("without a promote the metrics are not read yet");

        clock.UtcNow += options.Deployments.PromotedWithin;
        await tracker.TickAsync(Ct);
        tracker.Recent.Single().Should().Match<DeploymentView>(v => v.State == "rolling out" && v.Pods == "2 of 5");

        clock.UtcNow += options.Deployments.GiveUpAfter;
        await tracker.TickAsync(Ct);
        tracker.Recent.Single().State.Should().Be("given up");
        ActivityLines(github).Should().Contain(l => l.Contains("not rolled out 6 h after the first event (pods on f32dc1d: 2 of 5)", StringComparison.Ordinal));
        AgentMessages(github).Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_build_is_written_on_the_issue_and_ends_the_following()
    {
        var (tracker, github, _, _, planner) = Parts();
        await planner.ReadAsync(false, Ct);
        github.CommitPulls.Add(Pull(433, "Closes acme/api#431"));

        tracker.Receive(Event("build"));
        tracker.Receive(Event("failed") with { Step = "build-image <b>", Url = "https://argo.example/workflows/argo/ci-api-x" });
        await tracker.TickAsync(Ct);

        tracker.Recent.Single().State.Should().Be("failed");
        ActivityLines(github).Should().Contain(l => l.Contains("CI failed for f32dc1d, at build-image b (https://argo.example/workflows/argo/ci-api-x)", StringComparison.Ordinal));
    }

    [Fact]
    public void A_service_slug_is_the_repository_name_without_cait_in_kebab_case_and_a_service_can_name_its_own()
    {
        GitHubDeploymentOptions.ServiceSlug("TrueRelevance/CaitCsvExporter").Should().Be("csv-exporter");
        GitHubDeploymentOptions.ServiceSlug("TrueRelevance/CaitApiExport").Should().Be("api-export");
        GitHubDeploymentOptions.ServiceSlug("TrueRelevance/CaitMatchingService").Should().Be("matching-service");
        GitHubDeploymentOptions.ServiceSlug("TrueRelevance/hephaisto").Should().Be("hephaisto");
        GitHubDeploymentOptions.ServiceSlug("TrueRelevance/CaitDv360Exporter").Should().Be("dv360-exporter");
        GitHubDeploymentOptions.ServiceSlug("TrueRelevance/CaitStudioExternalAPI").Should().Be("studio-external-api");

        var d = new GitHubDeploymentOptions { Services = [new() { Repository = "TrueRelevance/CaitWebsite3", Dashboard = "tr-svc-website-3" }] };
        d.DashboardOf("TrueRelevance/CaitWebsite3").Should().Be("tr-svc-website-3");
        d.DashboardOf("TrueRelevance/CaitCsvExporter").Should().Be("tr-svc-csv-exporter");
        d.SettleForOf("TrueRelevance/CaitCsvExporter").Should().Be(d.SettleFor);
    }

    [Fact]
    public void The_rollout_counts_running_containers_of_the_image_on_the_commit() =>
        DeploymentTracker.RolloutQuery("caitcsvexporter", "f32dc1d[0-9a-f]*").Should().Be(
            "count(kube_pod_container_info{image=~\".*/caitcsvexporter:f32dc1d[0-9a-f]*\"} * on(cluster,namespace,pod,container) group_left() (kube_pod_container_status_running == 1)) or vector(0)");

    [Fact]
    public void The_rollout_waits_only_for_the_workloads_the_commit_runs_in_and_a_repository_runs_by_commit_or_not_at_all()
    {
        // 2026-12-03: CaitShopFrontend's promote sets preprod's tag, eight customer instances keep theirs: "1 of 9" for hours.
        var q = DeploymentTracker.WorkloadsQuery("caitshopfrontend", "0f1a2f6[0-9a-f]*");
        q.Should().StartWith("count(label_replace(kube_pod_container_info{image=~\".*/caitshopfrontend:.*\"}")
            .And.Contain("* on(namespace,workload) group_left() (count by (namespace,workload) (label_replace(kube_pod_container_info{image=~\".*/caitshopfrontend:0f1a2f6[0-9a-f]*\"}")
            .And.Contain("group_left(owner_name) kube_pod_owner, \"workload\", \"$1\", \"owner_name\", \"^(.+?)(-[a-z0-9]{6,10})?$\")")
            .And.EndWith(" or vector(0)");

        // Hephaisto itself runs ghcr.io/truerelevance/hephaisto:0.17.0-rc3, a release: its commits are not followed.
        DeploymentTracker.ImageQuery("hephaisto").Should().Be("count(kube_pod_container_info{image=~\".*/hephaisto:.*\", image!~\".*:v?[0-9]+[.][0-9]+[.][0-9]+.*\"}) or vector(0)");
    }

    private static DeploymentEvent Event(string stage) => new("acme/api", Sha, stage, null, null);

    private static GitHubOpenPullRequest Pull(int number, string body) => new(
        number, $"PR_{number}", "the change", body, $"https://github.com/acme/api/pull/{number}", new GitHubAccount("flo", 2), false,
        "main", "base", "feature", Sha, "acme/api", Given.Now.AddDays(-1), Given.Now, MergedAt: Given.Now.AddMinutes(-5));

    private static List<string> AgentMessages(PlannerServiceTests.FakeGitHub github) =>
        [.. github.Comments.Select(c => c.Comment.Body).Where(b => b.StartsWith(PlannerComment.AgentMessagePrefix, StringComparison.Ordinal))];

    private static List<string> ActivityLines(PlannerServiceTests.FakeGitHub github) =>
        [.. github.Comments.Select(c => c.Comment.Body).Where(b => b.StartsWith(PlannerActivity.Marker, StringComparison.Ordinal))
            .SelectMany(b => b.Split('\n'))];

    [Fact]
    public async Task A_restart_mid_deployment_takes_the_commit_back_and_still_asks_the_settled_check_at_once_when_its_time_passed_meanwhile()
    {
        var store = new InMemoryDeploymentStore();
        var (tracker, restart, github, options, clock, planner) = Restartable((3, 3), 1, store);
        options.Deployments.Services.Add(new GitHubDeploymentServiceOptions { Repository = "acme/api", SettleFor = TimeSpan.FromMinutes(45) });
        await planner.ReadAsync(false, Ct);
        github.CommitPulls.Add(Pull(433, "Part of acme/api#431"));

        await tracker.RestoreAsync(Ct);
        tracker.Receive(Event("build"));
        tracker.Receive(Event("promoted"));
        await tracker.TickAsync(Ct);
        clock.UtcNow += TimeSpan.FromMinutes(5);
        await tracker.TickAsync(Ct);

        AgentMessages(github).Should().ContainSingle("the startup check was asked before the restart");
        var before = tracker.ForIssue("acme/api#431").Single();
        store.Rows.Should().ContainSingle().Which.StartupAskedAt.Should().Be(before.StartupAskedAt);

        // The agent restarts (its own rollout) and is down past the settled check's time.
        clock.UtcNow += TimeSpan.FromMinutes(50);
        var after = restart();
        after.Recent.Should().BeEmpty();
        await after.RestoreAsync(Ct);

        var back = after.ForIssue("acme/api#431").Should().ContainSingle("its issues are kept by reference").Subject;
        back.State.Should().Be("startup check asked");
        back.RolledOutAt.Should().Be(before.RolledOutAt);
        back.StartupAskedAt.Should().Be(before.StartupAskedAt);
        DeploymentTimeline.Of(back, null, clock.UtcNow).Next.Should().Match<NextCheck>(n => n.Check == "settled" && n.Overdue);

        github.CommitPulls.Clear();
        github.Calls.Clear();
        await after.TickAsync(Ct);

        AgentMessages(github).Should().HaveCount(2, "the settled check is asked on the first pass after the restart").And.Subject.Last().Should().Contain("Settled check of the deployment");
        after.ForIssue("acme/api#431").Single().State.Should().Be("settled check asked");
        store.Rows.Single().SettledAskedAt.Should().NotBeNull();
        github.Calls.Should().NotContain(c => c.StartsWith("commit pulls", StringComparison.Ordinal), "the issue was found on the board by its kept reference");
    }

    [Fact]
    public void A_failed_restore_of_a_cait_version_not_published_yet_says_so()
    {
        DeploymentTimeline.Explain("Restore: error NU1102: Unable to find package Cait with version 53.14.0").Should().Be("Cait 53.14.0 not published at build time");
        DeploymentTimeline.Explain("workflow Failed").Should().BeNull("the CI's step names no package");
        DeploymentTimeline.Explain("tests failed: CaitTests 3 of 120").Should().BeNull();
    }

    private static (DeploymentTracker Tracker, PlannerServiceTests.FakeGitHub GitHub, GitHubOptions Options, Given.FixedClock Clock, PlannerService Planner) Parts((int On, int All)? pods = null, int image = 1)
    {
        var (tracker, _, github, options, clock, planner) = Restartable(pods, image, store: null);
        return (tracker, github, options, clock, planner);
    }

    /// <summary>A tracker, and how to start another one in its place: the same GitHub, board, clock and store - a restart.</summary>
    private static (DeploymentTracker Tracker, Func<DeploymentTracker> Restart, PlannerServiceTests.FakeGitHub GitHub, GitHubOptions Options, Given.FixedClock Clock, PlannerService Planner) Restartable(
        (int On, int All)? pods, int image, IDeploymentStore? store)
    {
        var (planner, github, clock, _, scopes, options) = PlannerServiceTests.Parts(true, [], triage: false, activity: true);
        options.Agents.Enabled = true;
        options.Agents.Logins.Add("Flou21");
        options.Deployments.Enabled = true;

        var (on, all) = pods ?? (0, 0);
        var query = AIFunctionFactory.Create(
            (string datasourceUid, string expr, string queryType, string endTime) =>
                $$"""{"data":[{"metric":{},"value":[1,"{{(!expr.Contains("status_running", StringComparison.Ordinal) ? image : expr.Contains("kube_pod_owner", StringComparison.Ordinal) ? all : expr.Contains(":f32dc1d", StringComparison.Ordinal) ? on : all)}}"]}]}""",
            HealthBoard.ToolName);
        var environment = new EnvironmentCardOptions();
        environment.DatasourceUids["prometheus"] = "mimir";

        DeploymentTracker Start() => new(
            scopes, planner, new StubGrafanaTools(query), new PlannerServiceTests.StaticOptions<GitHubOptions>(options),
            new PlannerServiceTests.StaticOptions<EnvironmentCardOptions>(environment), clock, NullLogger<DeploymentTracker>.Instance, store);

        return (Start(), Start, github, options, clock, planner);
    }

    private static PullRequestReviewRunner Reviews(GitHubOptions options) =>
        new(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), new PlannerServiceTests.StaticOptions<GitHubOptions>(options),
            new PlannerServiceTests.StaticOptions<CodeFixOptions>(new CodeFixOptions()), new RefusingCodeFixJobLauncher(), new TestClock(), NullLogger<PullRequestReviewRunner>.Instance);
}
