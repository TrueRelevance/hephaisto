using AwesomeAssertions;
using Hephaisto.Agent.Reviews;

namespace Hephaisto.Tests.Reviews;

public sealed class ReviewStatusTests
{
    [Theory]
    [InlineData(ReviewStep.Settling, false, "review: settling")]
    [InlineData(ReviewStep.Queued, false, "review: queued")]
    [InlineData(ReviewStep.Reviewing, true, "2nd opinion: reviewing")]
    [InlineData(ReviewStep.ChangesRequested, false, "review: changes requested")]
    [InlineData(ReviewStep.LeftOut, true, "2nd opinion: left out")]
    [InlineData(ReviewStep.RoundsUsedUp, false, "review: rounds used up")]
    [InlineData(ReviewStep.WaitsForBase, false, "review: waits for base")]
    [InlineData(ReviewStep.None, false, null)]
    public void Each_step_is_one_label_of_its_group(ReviewStep step, bool second, string? label)
    {
        ReviewStatuses.Label(step, second).Should().Be(label);

        if (label is not null)
        {
            ReviewStatuses.OfGroup(label, second).Should().BeTrue();
            ReviewStatuses.OfGroup(label, !second).Should().BeFalse("the groups never share a label");
        }
    }

    [Theory]
    [InlineData(ReviewStep.Queued, "pending")]
    [InlineData(ReviewStep.WaitsForBase, "pending")]
    [InlineData(ReviewStep.Reviewing, "pending")]
    [InlineData(ReviewStep.Approved, "success")]
    [InlineData(ReviewStep.LeftOut, "success")]
    [InlineData(ReviewStep.ChangesRequested, "failure")]
    [InlineData(ReviewStep.RoundsUsedUp, "error")]
    [InlineData(ReviewStep.None, null)]
    public void Each_step_has_a_commit_state(ReviewStep step, string? state) =>
        ReviewStatuses.CommitState(step).Should().Be(state);

    [Fact]
    public void A_queued_review_says_its_place_and_about_when_it_starts()
    {
        var line = new ReviewQueue(2, 2, [new ReviewInLine("acme/api#1", false, DateTimeOffset.UnixEpoch, true), new ReviewInLine("acme/api#2", true, DateTimeOffset.UnixEpoch, false)],
            TimeSpan.FromMinutes(4.5));

        ReviewStatuses.Queued(line, "acme/api#2", second: true).Should().Be("queued: 2nd in line, starts in about 5 min");
        ReviewStatuses.Queued(line with { Running = 0 }, "acme/api#1", second: false).Should().Be("queued: 1st in line, starts at the next free place");
        ReviewStatuses.Queued(line, "acme/api#9", second: false).Should().Be("queued for the developer machine");
    }

    [Theory]
    [InlineData("approve", "approve")]
    [InlineData("comment", "request_changes")]
    [InlineData("request_changes", "request_changes")]
    [InlineData(null, "request_changes")]
    public void There_are_two_verdicts(string? verdict, string expected) =>
        ReviewVerdicts.Of(verdict).Should().Be(expected);
}
