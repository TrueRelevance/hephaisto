using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Hephaisto.Agent.Investigations;
using Hephaisto.Agent.Llm;
using Hephaisto.Core.Abstractions;

namespace Hephaisto.Agent.Health;

public enum HealthLevel
{
    /// <summary>No thresholds, or none crossed.</summary>
    Ok = 0,
    Warning = 1,
    Critical = 2,

    /// <summary>The query did not answer a number.</summary>
    Unknown = 3,
}

/// <param name="Value">The first series' value; null when there was none or the query failed.</param>
/// <param name="Series">How many series the query answered. More than one is a query to fix: the page says so.</param>
/// <param name="Problem">Why there is no number, in grafana-mcp's or Prometheus's words.</param>
public sealed record HealthTileReading(HealthTileOptions Tile, double? Value, int Series, HealthLevel Level, string? Problem);

/// <param name="Problem">Why nothing could be asked at all: no grafana-mcp, no datasource.</param>
public sealed record HealthReading(IReadOnlyList<HealthTileReading> Tiles, DateTimeOffset ReadAt, string? Problem);

/// <summary>
/// Reads every configured tile once per <see cref="HealthOptions.CacheFor"/>, through the
/// grafana-mcp tool the investigations use. Never throws: a failed query is a tile that says why.
/// </summary>
public sealed class HealthBoard(
    IOptionsMonitor<HealthOptions> options,
    IOptionsMonitor<EnvironmentCardOptions> environment,
    IGrafanaToolProvider grafana,
    IClock clock,
    ILogger<HealthBoard> logger)
{
    public const string ToolName = "query_prometheus";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private HealthReading? _kept;

    public bool Configured => options.CurrentValue.Tiles.Count > 0;

    public string? DatasourceUid =>
        options.CurrentValue.DatasourceUid is { Length: > 0 } uid
            ? uid
            : environment.CurrentValue.DatasourceUids.TryGetValue("prometheus", out var p) && !string.IsNullOrWhiteSpace(p) ? p : null;

    public async Task<HealthReading> ReadAsync(bool refresh, CancellationToken ct)
    {
        var o = options.CurrentValue;

        if (!refresh && _kept is { } kept && clock.UtcNow - kept.ReadAt < o.CacheFor)
        {
            return kept;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            if (!refresh && _kept is { } again && clock.UtcNow - again.ReadAt < o.CacheFor)
            {
                return again;
            }

            _kept = await ReadAllAsync(o, ct).ConfigureAwait(false);
            return _kept;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<HealthReading> ReadAllAsync(HealthOptions o, CancellationToken ct)
    {
        var now = clock.UtcNow;

        if (o.Tiles.Count == 0)
        {
            return new HealthReading([], now, null);
        }

        if (DatasourceUid is not { } uid)
        {
            return Unread(o, now, "no Prometheus datasource is named: set health.datasourceUid or grafanaMcp.datasourceUids.prometheus");
        }

        var tools = await grafana.GetToolsAsync(ct).ConfigureAwait(false);

        if (tools.FirstOrDefault(t => t.Name == ToolName) is not { } query)
        {
            return Unread(o, now, tools.Count == 0
                ? "grafana-mcp is not configured or cannot be reached"
                : $"grafana-mcp does not offer {ToolName}");
        }

        // One at a time: ten instant queries take well under a second, and a burst of parallel
        // calls is how a page load becomes a load on the metrics backend.
        var readings = new List<HealthTileReading>(o.Tiles.Count);

        foreach (var tile in o.Tiles)
        {
            readings.Add(await ReadOneAsync(query, uid, tile, ct).ConfigureAwait(false));
        }

        return new HealthReading(readings, now, null);
    }

    private async Task<HealthTileReading> ReadOneAsync(AIFunction query, string uid, HealthTileOptions tile, CancellationToken ct)
    {
        try
        {
            var args = new AIFunctionArguments
            {
                ["datasourceUid"] = uid,
                ["expr"] = tile.Query,
                ["queryType"] = "instant",
                ["endTime"] = "now",
            };

            var result = await query.InvokeAsync(args, ct).ConfigureAwait(false);
            var answer = HealthAnswer.Parse(HealthAnswer.Text(result));

            return answer.Problem is { } problem
                ? new HealthTileReading(tile, null, answer.Series, HealthLevel.Unknown, problem)
                : new HealthTileReading(tile, answer.Value, answer.Series, Level(tile, answer.Value), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The health tile {Title} could not be read.", tile.Title);
            return new HealthTileReading(tile, null, 0, HealthLevel.Unknown, ex.Message);
        }
    }

    private static HealthReading Unread(HealthOptions o, DateTimeOffset now, string problem) =>
        new([.. o.Tiles.Select(t => new HealthTileReading(t, null, 0, HealthLevel.Unknown, null))], now, problem);

    /// <summary>The worst threshold the value crosses. A NaN, or no value, is unknown.</summary>
    public static HealthLevel Level(HealthTileOptions tile, double? value)
    {
        if (value is not { } v || double.IsNaN(v))
        {
            return HealthLevel.Unknown;
        }

        if ((tile.CritAbove is { } ca && v > ca) || (tile.CritBelow is { } cb && v < cb))
        {
            return HealthLevel.Critical;
        }

        if ((tile.WarnAbove is { } wa && v > wa) || (tile.WarnBelow is { } wb && v < wb))
        {
            return HealthLevel.Warning;
        }

        return HealthLevel.Ok;
    }
}

/// <summary>What <c>query_prometheus</c> answered, read without trusting its shape too far.</summary>
public sealed record HealthAnswer(double? Value, int Series, string? Problem)
{
    /// <summary>The tool's answer as text: an MCP tool answers in content blocks.</summary>
    public static string Text(object? result) => result switch
    {
        null => string.Empty,
        string s => s,
        TextContent text => text.Text,
        IEnumerable<AIContent> blocks => string.Join('\n', blocks.OfType<TextContent>().Select(b => b.Text)),
        JsonElement json => json.ValueKind == JsonValueKind.String ? json.GetString() ?? string.Empty : json.GetRawText(),
        _ => JsonSerializer.Serialize(result),
    };

    /// <summary>
    /// <c>{"data":[{"metric":{},"value":[ts,"23"]}]}</c>, as mcp-grafana 2.0.1 answers an instant
    /// query (measured against the dev stack, 2026-12-01). A CallToolResult that wraps it in
    /// <c>content</c> is unwrapped; one with <c>isError</c> is the problem; anything else is text
    /// that did not parse, and that is the problem too.
    /// </summary>
    public static HealthAnswer Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new(null, 0, "the query answered nothing");
        }

        JsonDocument doc;

        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return new(null, 0, Clip(text));
        }

        using (doc)
        {
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                var inner = string.Join('\n', content.EnumerateArray()
                    .Where(c => c.TryGetProperty("text", out _))
                    .Select(c => c.GetProperty("text").GetString()));

                return root.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True
                    ? new(null, 0, Clip(inner))
                    : Parse(inner);
            }

            var data = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var d) ? d : root;

            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("result", out var r))
            {
                data = r;
            }

            // A scalar: [ts, "value"].
            if (data.ValueKind == JsonValueKind.Array && data.GetArrayLength() == 2 && data[0].ValueKind == JsonValueKind.Number)
            {
                return Number(data[1], 1);
            }

            if (data.ValueKind != JsonValueKind.Array)
            {
                return new(null, 0, Clip(text));
            }

            var series = data.GetArrayLength();

            if (series == 0)
            {
                return new(null, 0, "the query answered no series");
            }

            var first = data[0];

            return first.ValueKind == JsonValueKind.Object && first.TryGetProperty("value", out var value)
                && value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 2
                ? Number(value[1], series)
                : new(null, series, Clip(text));
        }
    }

    private static HealthAnswer Number(JsonElement value, int series)
    {
        var raw = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();

        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? new(v, series, null)
            : new(null, series, $"the value '{Clip(raw ?? string.Empty)}' is not a number");
    }

    private static string Clip(string text) => text.Length <= 300 ? text : text[..300] + "…";
}
