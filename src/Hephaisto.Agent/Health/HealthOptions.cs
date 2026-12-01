namespace Hephaisto.Agent.Health;

/// <summary>
/// The health page (v0.16.0): a handful of headline numbers, each one PromQL instant query, read
/// through grafana-mcp's <c>query_prometheus</c> - the same door the model uses - and a link to
/// the dashboard that explains it.
/// </summary>
/// <remarks>
/// The page is a summary, not a second Grafana. A number that needs a chart to be understood is
/// a link to Grafana; a number that is not already a metric is not on this page.
/// </remarks>
public sealed class HealthOptions
{
    public const string SectionName = "Health";

    /// <summary>The numbers, in the order they are shown. Empty: the page says how to add one.</summary>
    public List<HealthTileOptions> Tiles { get; set; } = [];

    /// <summary>
    /// The datasource the queries run against, by uid. Empty: the investigation's
    /// <c>Investigation:Environment:DatasourceUids:prometheus</c>, which every install that reads
    /// metrics already names.
    /// </summary>
    public string? DatasourceUid { get; set; }

    /// <summary>How long one read of all tiles is shown before the next page load asks again.</summary>
    public TimeSpan CacheFor { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>One problem per sentence, or none. A tile without a title or a query cannot be drawn.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();

        for (var i = 0; i < Tiles.Count; i++)
        {
            var t = Tiles[i];

            if (string.IsNullOrWhiteSpace(t.Title))
            {
                problems.Add($"Health:Tiles:{i} has no Title.");
            }

            if (string.IsNullOrWhiteSpace(t.Query))
            {
                problems.Add($"Health:Tiles:{i} ({t.Title}) has no Query.");
            }

            if (t.Link is { Length: > 0 } link && !(Uri.TryCreate(link, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)))
            {
                problems.Add($"Health:Tiles:{i} ({t.Title}) has a Link that is not an absolute http(s) address.");
            }
        }

        return problems;
    }
}

/// <summary>One headline number.</summary>
public sealed class HealthTileOptions
{
    public string Title { get; set; } = string.Empty;

    /// <summary>A PromQL expression answering ONE series. With several, the first is shown and the page says how many there were.</summary>
    public string Query { get; set; } = string.Empty;

    /// <summary>Written after the number: <c>%</c>, <c>/h</c>, <c>s</c>. Empty for a count.</summary>
    public string? Unit { get; set; }

    public int Decimals { get; set; }

    /// <summary>A heading the tile is grouped under, e.g. <c>pipeline</c> or <c>delivery</c>.</summary>
    public string? Group { get; set; }

    /// <summary>Where the number is explained: a Grafana dashboard, the Sales Dashboard.</summary>
    public string? Link { get; set; }

    /// <summary>What the number means, in one sentence. Shown as the tile's title attribute.</summary>
    public string? Description { get; set; }

    public double? WarnAbove { get; set; }

    public double? CritAbove { get; set; }

    public double? WarnBelow { get; set; }

    public double? CritBelow { get; set; }
}
