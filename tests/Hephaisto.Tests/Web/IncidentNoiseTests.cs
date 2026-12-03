using Hephaisto.Agent.Web;

namespace Hephaisto.Tests.Web;

/// <summary>"Close as noise" and "false positive" (v0.17.0-rc3): fixed words in the close reason and the alert's note.</summary>
public class IncidentNoiseTests
{
    [Fact]
    public void The_reason_starts_with_the_verdict()
    {
        IncidentNoise.Reason(NoiseVerdict.Noise, null).Should().Be("noise");
        IncidentNoise.Reason(NoiseVerdict.FalsePositive, "  the probe was down  ").Should().Be("false positive: the probe was down");
    }

    [Fact]
    public void The_note_entry_says_how_many_and_why()
    {
        IncidentNoise.NoteEntry(NoiseVerdict.Noise, 1, null).Should().Be("Closed an open incident of this alert as noise: real, and needing nobody.");
        IncidentNoise.NoteEntry(NoiseVerdict.FalsePositive, 12, "threshold too low").Should()
            .Be("Closed 12 open incidents of this alert as a false positive: the alert fired for something that was not so. threshold too low");
        IncidentNoise.NoteEntry(NoiseVerdict.Noise, 2, new string('x', 10_000)).Length.Should().Be(Hephaisto.Core.Domain.AlertNote.MaxEntryLength);
    }

    [Fact]
    public void The_last_signal_filter_is_a_window()
    {
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        IncidentNoise.SignalWindow("24h", now).Should().Be(((DateTimeOffset?)now.AddDays(-1), (DateTimeOffset?)null));
        IncidentNoise.SignalWindow("quiet", now).Should().Be(((DateTimeOffset?)null, (DateTimeOffset?)now.AddDays(-1)));
        IncidentNoise.SignalWindow("quiet7d", now).Should().Be(((DateTimeOffset?)null, (DateTimeOffset?)now.AddDays(-7)));
        IncidentNoise.SignalWindow("bogus", now).Should().Be(((DateTimeOffset?)null, (DateTimeOffset?)null));
        IncidentNoise.SignalChoices.Select(c => c.Value).Should().OnlyHaveUniqueItems();
    }
}
