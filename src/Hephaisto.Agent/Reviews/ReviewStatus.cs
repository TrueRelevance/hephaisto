namespace Hephaisto.Agent.Reviews;

/// <summary>
/// Where one of a pull request's two reviews stands on its current head (rc23): the reviewer's,
/// or the second opinion's. The owner, 2026-12-11: "as a user I want to see when a PR is ready
/// for review, or what state it currently is".
/// </summary>
public enum ReviewStep
{
    /// <summary>Nothing to show: not reviewed by this install (a draft, a skipped author), or no second model is set.</summary>
    None = 0,

    /// <summary>Reviewed once nothing has happened on the pull request for a while.</summary>
    Settling,

    /// <summary>Waits for a place on the developer machine.</summary>
    Queued,

    /// <summary>The review runs.</summary>
    Reviewing,

    /// <summary>Nothing blocking.</summary>
    Approved,

    /// <summary>Changes requested.</summary>
    ChangesRequested,

    /// <summary>The reviewer's rounds are used up: a person takes over.</summary>
    RoundsUsedUp,

    /// <summary>The reviewer's review failed; it is tried again later.</summary>
    Failed,

    /// <summary>The second opinion could not be had for this head and is left out: it holds nothing up.</summary>
    LeftOut,

    /// <summary>Stacked on another pull request that is not approved yet: reviewed once it is, or merged (rc26).</summary>
    WaitsForBase,
}

/// <summary>Both reviews of a head, each with a line for a person (a commit status's description).</summary>
public sealed record ReviewStatus(string Head, ReviewStep Reviewer, string ReviewerText, ReviewStep Second, string SecondText)
{
    public static ReviewStatus None(string head) => new(head, ReviewStep.None, string.Empty, ReviewStep.None, string.Empty);
}

/// <summary>
/// The labels and commit statuses a <see cref="ReviewStatus"/> is shown as on GitHub (rc23). One
/// label of each group at a time, <c>review: …</c> and <c>2nd opinion: …</c>; one commit status of
/// each context on the head. Pure: <c>ReviewStatusTests</c>.
/// </summary>
public static class ReviewStatuses
{
    public const string ReviewerPrefix = "review: ";

    public const string SecondPrefix = "2nd opinion: ";

    public const string ReviewerContext = "Hephaisto review";

    public const string SecondContext = "Hephaisto second opinion";

    /// <summary>The label of a step, or null for <see cref="ReviewStep.None"/>.</summary>
    public static string? Label(ReviewStep step, bool second)
    {
        var word = step switch
        {
            ReviewStep.Settling => "settling",
            ReviewStep.Queued => "queued",
            ReviewStep.Reviewing => "reviewing",
            ReviewStep.Approved => "approved",
            ReviewStep.ChangesRequested => "changes requested",
            ReviewStep.RoundsUsedUp => "rounds used up",
            ReviewStep.Failed => "failed",
            ReviewStep.LeftOut => "left out",
            ReviewStep.WaitsForBase => "waits for base",
            _ => null,
        };

        return word is null ? null : (second ? SecondPrefix : ReviewerPrefix) + word;
    }

    /// <summary>Whether a label is one of this group's: every other one of the group is taken off when one is put on.</summary>
    public static bool OfGroup(string label, bool second) =>
        label.StartsWith(second ? SecondPrefix : ReviewerPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The commit status's state: pending while it runs or waits, success, failure (changes) or error (a person takes over, or it failed).</summary>
    public static string? CommitState(ReviewStep step) => step switch
    {
        ReviewStep.Settling or ReviewStep.Queued or ReviewStep.Reviewing or ReviewStep.WaitsForBase => "pending",
        ReviewStep.Approved or ReviewStep.LeftOut => "success",
        ReviewStep.ChangesRequested => "failure",
        ReviewStep.RoundsUsedUp or ReviewStep.Failed => "error",
        _ => null,
    };

    /// <summary>A verdict as the step it is: approve, anything else asks for changes (rc24).</summary>
    public static ReviewStep OfVerdict(string? verdict) =>
        ReviewVerdicts.Of(verdict) == ReviewVerdicts.Approve ? ReviewStep.Approved : ReviewStep.ChangesRequested;

    /// <summary>The line for a queued review: its place in line and about when it starts, as far as known.</summary>
    public static string Queued(ReviewQueue? line, string reference, bool second)
    {
        if (line?.Position(reference, second) is not { } at)
        {
            return "queued for the developer machine";
        }

        var place = $"queued: {Ordinal(at)} in line";

        return line.StartsIn(at) switch
        {
            { } wait when wait == TimeSpan.Zero => place + ", starts at the next free place",
            { } wait => $"{place}, starts in about {Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes))} min",
            _ => place,
        };
    }

    public static string Ordinal(int n) => (n % 100) switch
    {
        11 or 12 or 13 => $"{n}th",
        _ => (n % 10) switch { 1 => $"{n}st", 2 => $"{n}nd", 3 => $"{n}rd", _ => $"{n}th" },
    };
}

/// <summary>
/// The two verdicts (rc24): <c>request_changes</c> when a review has a blocking finding, <c>approve</c>
/// when it has none - non-blocking remarks may stand beside an approval (rc26). The runner holds the
/// verdict to the findings: an approval that names a blocking one asks for changes. <c>comment</c> was
/// a third, which carried real bugs as often as nits; one still arriving (an older prompt, a review
/// posted before) counts as <c>request_changes</c>. Until rc26 every finding was fixed before a merge,
/// and on planning#235 (2026-12-14) the later rounds were edge cases no stored data produces, repeats
/// and reversals of earlier findings.
/// </summary>
public static class ReviewVerdicts
{
    public const string Approve = "approve";

    public const string RequestChanges = "request_changes";

    /// <summary>A verdict as one of the two; anything but approve asks for changes.</summary>
    public static string Of(string? verdict) => verdict == Approve ? Approve : RequestChanges;
}
