using Microsoft.JSInterop;

namespace Hephaisto.Agent.Components;

/// <summary>
/// The time zone of the person looking at the console, for the times of comments and activity
/// (v0.16.0-rc8). One per circuit: the browser says its zone once, on the first render of a
/// component that asks; until then, and when it cannot say, it is <see cref="Fallback"/>.
/// </summary>
public sealed class ViewerZone
{
    /// <summary>The team's zone: what a time reads in before the browser said its own.</summary>
    public const string FallbackName = "Europe/Berlin";

    private bool asked;

    public static TimeZoneInfo Fallback { get; } = Find(FallbackName) ?? TimeZoneInfo.Utc;

    public TimeZoneInfo Zone { get; private set; } = Fallback;

    /// <summary>The browser said a zone other than <see cref="Fallback"/>: every time on the page reads anew.</summary>
    public event Action? Changed;

    /// <summary>Asks the browser once. True when the zone changed, so the caller renders again.</summary>
    public async Task<bool> ReadAsync(IJSRuntime js)
    {
        ArgumentNullException.ThrowIfNull(js);

        if (asked)
        {
            return false;
        }

        asked = true;

        try
        {
            var name = await js.InvokeAsync<string?>("hephaisto.timeZone");

            if (Find(name) is { } zone && zone.Id != Zone.Id)
            {
                Zone = zone;
                Changed?.Invoke();
                return true;
            }
        }
        catch (JSException)
        {
            // A browser without Intl: the fallback stays.
        }
        catch (InvalidOperationException)
        {
            // Prerendering: there is no browser yet. Asked again on the interactive render.
            asked = false;
        }

        return false;
    }

    internal static TimeZoneInfo? Find(string? name)
    {
        try
        {
            return string.IsNullOrWhiteSpace(name) ? null : TimeZoneInfo.FindSystemTimeZoneById(name.Trim());
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    }
}
