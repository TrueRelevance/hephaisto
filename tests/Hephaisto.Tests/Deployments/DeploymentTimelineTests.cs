using Hephaisto.Agent.Deployments;
using Hephaisto.Agent.Mcp;
using Hephaisto.Agent.Planner;
using Hephaisto.Core.Planning;
using Hephaisto.Tests.TestData;

namespace Hephaisto.Tests.Deployments;

/// <summary>
/// A deployment's timeline and the check that comes next (v0.16.0-rc9): the owner should see
/// when the next check is due, not only that one comes.
/// </summary>
public sealed class DeploymentTimelineTests
{
    private static readonly DateTimeOffset Now = Given.Now;

    // CI 13:43 -> promoted 13:44 -> rolled out 13:50; the startup check after 5 min, the settled one after 45 (CaitCsvExporter).
    private static readonly DateTimeOffset Ci = Now.AddMinutes(-60);
    private static readonly DateTimeOffset Promoted = Now.AddMinutes(-59);
    private static readonly DateTimeOffset RolledOut = Now.AddMinutes(-53);

    private static readonly DeploymentChecks Checks = new(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(45), TimeSpan.FromMinutes(2));

    private static DeploymentView View(string state, DateTimeOffset? rolledOut = null, DateTimeOffset? startup = null, DateTimeOffset? settled = null,
        DeploymentChecks? checks = null, string? pods = null) =>
        new("acme/csv-exporter", "abc1234def", state,
            [new DeploymentStep("build", Ci, "https://ci/run/1", null), new DeploymentStep("promoted", Promoted, "https://ci/run/1", "deploy commit b89d945")],
            [new BoardPullRequest("acme/csv-exporter", 70, "https://github.com/acme/csv-exporter/pull/70", BoardPullState.Merged, Ci)], ["acme/csv-exporter#7"],
            pods, rolledOut, startup, settled, null, checks ?? Checks);

    private static IssueNotes Notes(CheckNote? startup = null, CheckNote? settled = null) =>
        IssueNotes.None with { Startup = startup, Settled = settled };

    private static string Line(DeploymentTimeline t) =>
        string.Join(" -> ", t.Steps.Select(s => $"{s.Words}{(s.At is { } at ? $" {(at - Now).TotalMinutes:+0;-0;0}" : null)} {s.Kind.ToString().ToLowerInvariant()}{(s.Result is null ? null : $" \"{s.Result}\"")}"));

    [Fact]
    public void Rolled_out_and_not_asked_yet_the_startup_check_is_due_five_minutes_after_the_rollout()
    {
        var view = View("rolled out", rolledOut: Now.AddMinutes(-2));
        var t = DeploymentTimeline.Of(view, null, Now);

        Line(t).Should().Be("CI -60 done -> promoted -59 done -> rolled out -2 done -> startup check due +3 due -> settled check due +43 waiting");
        t.Next.Should().Be(new NextCheck("startup", Now.AddMinutes(3), Overdue: false));
        t.Next!.MinutesLeft(Now).Should().Be(3);
        t.Next.In(Now).Should().Be("in 3 min");
        t.Next.In(Now.AddMinutes(2).AddSeconds(30)).Should().Be("in 1 min", "rounded up: never 'in 0 min' before it is due");
    }

    [Fact]
    public void A_check_past_its_due_time_and_not_asked_is_overdue_after_the_grace_of_one_pass()
    {
        var view = View("rolled out", rolledOut: RolledOut);

        DeploymentTimeline.Of(view, null, RolledOut.AddMinutes(6)).Next!.Overdue.Should().BeFalse("a minute late is the tracker's next pass, not overdue");
        DeploymentTimeline.Of(view, null, RolledOut.AddMinutes(6)).Next!.In(RolledOut.AddMinutes(6)).Should().Be("now");

        var t = DeploymentTimeline.Of(view, null, Now);

        t.Next.Should().Be(new NextCheck("startup", RolledOut.AddMinutes(5), Overdue: true));
        t.Next!.In(Now).Should().Be("overdue 48 min");
        t.Steps.Select(s => s.Kind).Should().EndWith([TimelineStepKind.Overdue, TimelineStepKind.Overdue], "the settled check's time passed too, and it waits for the startup one");
    }

    [Fact]
    public void The_startup_check_answered_shows_its_result_and_the_settled_check_is_next_at_the_services_settle_time()
    {
        var asked = RolledOut.AddMinutes(5);
        var view = View("startup check asked", rolledOut: RolledOut, startup: asked);
        var at = RolledOut.AddMinutes(34);
        var t = DeploymentTimeline.Of(view, Notes(startup: new CheckNote("works", asked.AddMinutes(9), "https://github.com/x#c1")), at);

        Line(t).Should().Be("CI -60 done -> promoted -59 done -> rolled out -53 done -> startup check asked -48 done -> startup check answered -39 done \"works\" -> settled check due -8 due");
        t.Next.Should().Be(new NextCheck("settled", RolledOut.AddMinutes(45), Overdue: false));
        t.Next!.In(at).Should().Be("in 11 min");
        DeploymentTimeline.Of(view, null, Now).Next!.Overdue.Should().BeTrue("8 minutes past due and not asked");
        t.Steps[4].Url.Should().Be("https://github.com/x#c1");
    }

    [Fact]
    public void An_answer_older_than_the_ask_is_of_an_earlier_commit_and_not_shown()
    {
        var asked = RolledOut.AddMinutes(5);
        var view = View("startup check asked", rolledOut: RolledOut, startup: asked);

        DeploymentTimeline.Of(view, Notes(startup: new CheckNote("works", asked.AddMinutes(-90), null)), asked.AddMinutes(1))
            .Steps.Should().NotContain(s => s.Words == "startup check answered");
    }

    [Fact]
    public void Both_checks_asked_and_answered_nothing_is_next()
    {
        var view = View("settled check asked", rolledOut: RolledOut, startup: RolledOut.AddMinutes(5), settled: RolledOut.AddMinutes(45));
        var t = DeploymentTimeline.Of(view, Notes(new CheckNote("works", RolledOut.AddMinutes(9), null), new CheckNote("works", RolledOut.AddMinutes(50), null)), Now);

        t.Next.Should().BeNull();
        t.Steps.Select(s => s.Words).Should().EndWith(["startup check asked", "startup check answered", "settled check asked", "settled check answered"]);
    }

    [Fact]
    public void Before_the_rollout_the_checks_wait_for_it_and_without_checks_none_is_shown()
    {
        var t = DeploymentTimeline.Of(View("rolling out", pods: "1 of 3"), null, Now);

        Line(t).Should().Be("CI -60 done -> promoted -59 done -> rolling out waiting \"1 of 3\" -> startup check waiting \"5 min after the rollout\" -> settled check waiting \"45 min after the rollout\"");
        t.Next.Should().BeNull("its time is not known before the rollout");

        var off = DeploymentTimeline.Of(View("done", rolledOut: RolledOut) with { Checks = null }, null, Now);
        off.Steps.Select(s => s.Words).Should().Equal("CI", "promoted", "rolled out");
        off.Next.Should().BeNull();
    }

    [Fact]
    public void A_failed_ci_or_a_given_up_rollout_ends_the_timeline()
    {
        var failed = View("failed") with { Steps = [new DeploymentStep("build", Ci, null, null), new DeploymentStep("failed", Promoted, "https://ci/run/1", "tests")] };

        Line(DeploymentTimeline.Of(failed, null, Now)).Should().Be("CI -60 done -> CI failed -59 failed \"tests\"");
        DeploymentTimeline.Of(View("given up"), null, Now).Steps[^1].Kind.Should().Be(TimelineStepKind.Failed);
    }

    [Fact]
    public void Get_planner_issue_names_the_next_check_with_its_due_time()
    {
        var view = View("rolled out", rolledOut: Now.AddMinutes(-2));
        var t = DeploymentTimeline.Of(view, null, Now);

        var next = McpPlanner.NextCheck(t.Next!, Now);
        next.Check.Should().Be("startup");
        next.DueAt.Should().Be(Now.AddMinutes(3));
        next.InMinutes.Should().Be(3);
        next.Overdue.Should().BeFalse();

        var deployment = McpPlanner.Deployment(view, t);
        deployment.Commit.Should().Be("acme/csv-exporter@abc1234");
        deployment.Timeline.Select(s => s.Kind).Should().Equal("done", "done", "done", "due", "waiting");
    }
}
