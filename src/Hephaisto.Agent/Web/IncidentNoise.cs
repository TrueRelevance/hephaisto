using System.Globalization;

namespace Hephaisto.Agent.Web;

/// <summary>Why incidents are closed from the incidents page's noise buttons (v0.17.0-rc3).</summary>
public enum NoiseVerdict
{
    /// <summary>The alert fired for something real that needs nobody: expected, known, harmless.</summary>
    Noise,

    /// <summary>The alert fired for something that is not so: the rule is wrong.</summary>
    FalsePositive,
}

/// <summary>One alert's open incidents, as the incidents page groups them (v0.17.0-rc3).</summary>
/// <param name="AlertName">Null: incidents no alert opened (a watch, a probe).</param>
public sealed record IncidentAlertGroup(string? AlertName, int Count, DateTimeOffset LastSignalAt, DateTimeOffset FirstOpenedAt, int Escalated);

/// <summary>
/// The words of "close as noise" and "false positive" (v0.17.0-rc3). Both are a close - the
/// close every incident already has, with its audit entry - whose reason starts with one fixed
/// word, so a count of either is one query over the audit trail; and, when the incidents had an
/// alert, one entry in that alert's note, which every later investigation of the alert reads.
/// No new state: a closed incident is closed. Pure: <c>IncidentNoiseTests</c>.
/// </summary>
public static class IncidentNoise
{
    public static string Word(NoiseVerdict verdict) => verdict == NoiseVerdict.FalsePositive ? "false positive" : "noise";

    /// <summary>The close reason: the word, then what the person added.</summary>
    public static string Reason(NoiseVerdict verdict, string? text) =>
        string.IsNullOrWhiteSpace(text) ? Word(verdict) : $"{Word(verdict)}: {text.Trim()}";

    /// <summary>The alert note's entry for <paramref name="count"/> incidents closed so.</summary>
    public static string NoteEntry(NoiseVerdict verdict, int count, string? text)
    {
        var what = count == 1 ? "an open incident" : $"{count.ToString(CultureInfo.InvariantCulture)} open incidents";
        var why = verdict == NoiseVerdict.FalsePositive
            ? "as a false positive: the alert fired for something that was not so"
            : "as noise: real, and needing nobody";
        var entry = $"Closed {what} of this alert {why}." + (string.IsNullOrWhiteSpace(text) ? string.Empty : $" {text.Trim()}");

        return entry.Length <= Core.Domain.AlertNote.MaxEntryLength ? entry : entry[..Core.Domain.AlertNote.MaxEntryLength];
    }

    /// <summary>The incidents page's last-signal filter, <c>?signal=</c>, as times: (after, before).</summary>
    public static (DateTimeOffset? After, DateTimeOffset? Before) SignalWindow(string? signal, DateTimeOffset now) => (signal ?? string.Empty).ToLowerInvariant() switch
    {
        "1h" => (now.AddHours(-1), null),
        "24h" => (now.AddDays(-1), null),
        "7d" => (now.AddDays(-7), null),
        "quiet" => (null, now.AddDays(-1)),
        "quiet7d" => (null, now.AddDays(-7)),
        _ => (null, null),
    };

    /// <summary>The choices of the last-signal filter, with their words.</summary>
    public static readonly (string Value, string Word)[] SignalChoices =
    [
        ("", "any time"),
        ("1h", "within the hour"),
        ("24h", "within a day"),
        ("7d", "within a week"),
        ("quiet", "quiet for a day or more"),
        ("quiet7d", "quiet for a week or more"),
    ];
}
