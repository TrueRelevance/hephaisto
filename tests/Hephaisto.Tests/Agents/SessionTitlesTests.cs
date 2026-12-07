using Hephaisto.Agent.Agents;
using Hephaisto.Agent.Planner;

namespace Hephaisto.Tests.Agents;

/// <summary>
/// Session titles (v0.17.0-rc3): the identifier, then a few words for a person, and a session found
/// by its identifier alone. The table is the runner's (runner/test/runner.test.ts, SHORT): both
/// sides must title alike, or one would not find the other's sessions.
/// </summary>
public class SessionTitlesTests
{
    [Theory]
    [InlineData("OOM in scratch rebuild", "OOM in scratch rebuild")]
    [InlineData("[Bug] CSV exporter: OOM in the scratch rebuild of the 12 segments", "Bug CSV exporter: OOM in the")]
    [InlineData("Ein sehr langer Titel mit Umlauten äöü und \"Zitaten\"", "Ein sehr langer Titel mit Umlauten")]
    [InlineData("Supercalifragilisticexpialidocious-and-even-longer-word-here ok", "Supercalifragilisticexpialidocious-and-e")]
    [InlineData("don't page for #187 - it's noise", "don't page for #187 - it's")]
    [InlineData("Tabs\tand\nnew lines", "Tabs and new lines")]
    [InlineData("  ---  ", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void A_short_title_is_the_first_words_that_fit_as_the_runner_cuts_them(string? title, string expected)
    {
        SessionTitles.Short(title).Should().Be(expected);
        SessionTitles.Short(title).Length.Should().BeLessThanOrEqualTo(SessionTitles.MaxShort);
    }

    [Fact]
    public void A_title_is_the_identifier_and_a_few_words()
    {
        SessionTitles.Issue("TrueRelevance/CaitCsvExporter", 58, "OOM in scratch rebuild").Should().Be("TrueRelevance/CaitCsvExporter#58 OOM in scratch rebuild");
        SessionTitles.Issue("acme/api", 3, "!!").Should().Be("acme/api#3", "nothing readable: the identifier alone");
        var incident = Guid.Parse("0d4c2a91-7f3e-4b1a-9c2d-5e6f7a8b9c0d");
        SessionTitles.Incident(incident, "KubePodCrashLooping: api").Should().Be("incident 0d4c2a91 KubePodCrashLooping: api");
        var attempt = Guid.Parse("11111111-2222-3333-4444-555555555555");
        SessionTitles.Analysis("acme/api", 431, attempt, "Why the lag").Should().Be("acme/api#431 analysis 11111111222233334444555555555555 Why the lag");
    }

    [Theory]
    [InlineData("acme/api#58", "acme/api#58", true)]
    [InlineData("acme/api#58 OOM in scratch rebuild", "acme/api#58", true)]
    [InlineData("ACME/api#58 renamed since", "acme/api#58", true)]
    [InlineData("acme/api#581", "acme/api#58", false)]
    [InlineData("acme/api#58-x", "acme/api#58", false)]
    [InlineData("acme/api-two#58", "acme/api#58", false)]
    [InlineData("incident 0d4c2a91 KubePodCrashLooping", "incident 0d4c2a91", true)]
    [InlineData("incident 0d4c2a9", "incident 0d4c2a91", false)]
    [InlineData(null, "acme/api#58", false)]
    public void A_session_is_matched_by_its_identifier_then_the_end_or_a_space(string? title, string identifier, bool matches) =>
        SessionTitles.Matches(title, identifier).Should().Be(matches);

    [Fact]
    public void An_analysis_is_not_the_issues_own_session()
    {
        var attempt = Guid.CreateVersion7();
        SessionTitles.IsIssueSession("acme/api#58 fix it", "acme/api", 58).Should().BeTrue();
        SessionTitles.IsIssueSession(TriageRun.AnalysisTitle("acme/api", 58, attempt), "acme/api", 58).Should().BeFalse();
        SessionTitles.IsIssueSession(SessionTitles.Analysis("acme/api", 58, attempt, "fix it"), "acme/api", 58).Should().BeFalse();
    }

    [Theory]
    [InlineData("acme/api#58", "acme/api", 58)]
    [InlineData(" TrueRelevance/Cait.Core#7 ", "TrueRelevance/Cait.Core", 7)]
    [InlineData("acme/api#0", null, 0)]
    [InlineData("acme/api#58 title", null, 0)]
    [InlineData("api#58", null, 0)]
    [InlineData("../x#1", null, 0)]
    [InlineData(null, null, 0)]
    public void An_issue_reference_parses_only_when_it_is_one(string? reference, string? repository, int number)
    {
        var parsed = SessionTitles.ParseIssue(reference);
        if (repository is null)
        {
            parsed.Should().BeNull();
        }
        else
        {
            parsed.Should().Be((repository, number));
        }
    }

    [Fact]
    public void A_new_owner_session_has_the_issue_or_the_whole_incident_id_typed_in()
    {
        SessionTitles.IssueDraft("TrueRelevance/planning", 204)
            .Should().Be("TrueRelevance/planning#204 (https://github.com/TrueRelevance/planning/issues/204): ");
        SessionTitles.IncidentDraft(Guid.Parse("01a23cd0-c0a7-7e54-b4da-8e88ed4fb614"))
            .Should().Be("Hephaisto incident 01a23cd0-c0a7-7e54-b4da-8e88ed4fb614: ");
    }
}
