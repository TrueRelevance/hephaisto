using Hephaisto.Agent.Agents;
using Hephaisto.Agent.Deployments;
using Hephaisto.Agent.Planner;
using Hephaisto.Agent.Reviews;
using Hephaisto.Core.Planning;

namespace Hephaisto.Tests.Planner;

/// <summary>The issue page's timeline (v0.17.0-rc3): every fact the console holds, oldest first, whose turn it was.</summary>
public class IssueTimelineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_timeline_is_what_happened_in_order()
    {
        var item = new BoardItem("PVTI_58", "I_58", "acme/api", 58, "OOM in scratch rebuild", "https://github.com/acme/api/issues/58", "Bug", "flo", true,
            T0, T0.AddHours(5), null, null, 0, 0, new Dictionary<string, string>(),
            [new BoardLabel("agent", T0.AddHours(1)), new BoardLabel("bug", T0)], [],
            [new BoardPullRequest("acme/api", 60, "https://github.com/acme/api/pull/60", BoardPullState.Merged, T0.AddHours(3))]);
        var review = new PullRequestReviewRow("acme/api", 60, "fix the OOM", "https://github.com/acme/api/pull/60", "agent", false, "abc1234", T0.AddHours(3),
            PullRequestReviewState.Ready, 2, new PostedReview(1, "abc1234", "approve", 2, "fine", T0.AddHours(2.5), "https://github.com/acme/api/pull/60#r1"), null);
        var deployment = new DeploymentView("acme/api", "abc1234def", "rolled out",
            [new DeploymentStep("building", T0.AddHours(3.1), null, null), new DeploymentStep("rolled out", T0.AddHours(3.5), null, "2/2 pods")],
            [], ["acme/api#58"], "2/2", T0.AddHours(3.5), null, null, null);
        var session = new OwnerSessionView("acme/api#58 OOM in scratch rebuild", "idle", T0.AddHours(4), null, "studio", false, false);

        var events = IssueTimeline.Of(new IssueTimelineInputs(item, "agent", null, null, [review], [deployment], session));

        events.Select(e => e.What).Should().Equal(
            "opened by flo",
            "handed to a coding agent",
            "Hephaisto's review of acme/api#60, round 2: approve",
            "pull request acme/api#60 merged",
            "acme/api@abc1234: building",
            "acme/api@abc1234: rolled out (2/2 pods)",
            "your Claude Code session \"acme/api#58 OOM in scratch rebuild\" created");
        events.Should().BeInAscendingOrder(e => e.At);
        events[0].Who.Should().Be(TodayTurn.Author);
        events[2].Who.Should().Be(TodayTurn.Hephaisto);
        events[2].Url.Should().Be("https://github.com/acme/api/pull/60#r1");
    }

    [Fact]
    public void An_issue_off_the_board_has_what_the_rest_knows()
    {
        IssueTimeline.Of(new IssueTimelineInputs(null, "agent", null, null, [], [], null)).Should().BeEmpty();

        var agent = new OwnerSessionView("acme/api#9", "running", null, T0, "studio", false, true);
        IssueTimeline.Of(new IssueTimelineInputs(null, "agent", null, null, [], [], agent)).Should().BeEmpty("an agent's session without a creation time is no event");
    }

    [Fact]
    public void The_issue_page_is_an_address_of_its_own()
    {
        PlannerService.IssueHref("TrueRelevance/CaitCsvExporter", 58).Should().Be("issue/TrueRelevance/CaitCsvExporter/58");
        PlannerService.IssueHref("acme/api#431").Should().Be("issue/acme/api/431");
        PlannerService.IssueHref("not a reference").Should().BeNull();
    }
}
