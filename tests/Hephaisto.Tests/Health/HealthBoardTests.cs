using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Hephaisto.Agent.Health;
using Hephaisto.Agent.Investigations;
using Hephaisto.Agent.Llm;
using Hephaisto.Tests.Investigations;

namespace Hephaisto.Tests.Health;

/// <summary>The health page's numbers: what query_prometheus answers, read into one number and a level.</summary>
public class HealthBoardTests
{
    [Fact]
    public void An_instant_vector_as_mcp_grafana_answers_it_is_its_first_value()
    {
        // Measured against mcp-grafana 2.0.1 on the dev stack, 2026-12-01.
        var a = HealthAnswer.Parse("""{"data":[{"metric":{},"value":[1796119354.051,"23"]}]}""");

        a.Value.Should().Be(23);
        a.Series.Should().Be(1);
        a.Problem.Should().BeNull();
    }

    [Fact]
    public void Several_series_are_counted_and_the_first_is_the_value()
    {
        var a = HealthAnswer.Parse("""{"data":[{"metric":{"a":"1"},"value":[1,"0.5"]},{"metric":{"a":"2"},"value":[1,"9"]}]}""");

        a.Value.Should().Be(0.5);
        a.Series.Should().Be(2);
    }

    [Fact]
    public void A_call_tool_result_is_unwrapped_and_its_error_is_the_problem()
    {
        HealthAnswer.Parse("""{"content":[{"type":"text","text":"{\"data\":[{\"metric\":{},\"value\":[1,\"7\"]}]}"}]}""").Value.Should().Be(7);

        var failed = HealthAnswer.Parse("""{"content":[{"type":"text","text":"parsing end time: syntax error"}],"isError":true}""");
        failed.Value.Should().BeNull();
        failed.Problem.Should().Contain("syntax error");
    }

    [Theory]
    [InlineData("""{"data":[]}""", "no series")]
    [InlineData("not json at all", "not json at all")]
    [InlineData("", "answered nothing")]
    [InlineData("""{"data":[{"metric":{},"value":[1,"abc"]}]}""", "not a number")]
    public void What_is_not_a_number_says_why(string text, string problem)
    {
        var a = HealthAnswer.Parse(text);

        a.Value.Should().BeNull();
        a.Problem.Should().Contain(problem);
    }

    [Fact]
    public void NaN_from_prometheus_is_a_value_and_an_unknown_level()
    {
        var a = HealthAnswer.Parse("""{"data":[{"metric":{},"value":[1,"NaN"]}]}""");

        a.Problem.Should().BeNull();
        HealthBoard.Level(new HealthTileOptions { WarnAbove = 1 }, a.Value).Should().Be(HealthLevel.Unknown);
    }

    [Theory]
    [InlineData(5, HealthLevel.Ok)]
    [InlineData(11, HealthLevel.Warning)]
    [InlineData(21, HealthLevel.Critical)]
    [InlineData(-1, HealthLevel.Critical)]
    [InlineData(0.5, HealthLevel.Warning)]
    public void The_worst_threshold_crossed_is_the_level(double value, HealthLevel level)
    {
        var tile = new HealthTileOptions { WarnAbove = 10, CritAbove = 20, WarnBelow = 1, CritBelow = 0 };

        HealthBoard.Level(tile, value).Should().Be(level);
    }

    [Fact]
    public void A_tile_without_title_query_or_with_a_bad_link_is_refused()
    {
        var o = new HealthOptions
        {
            Tiles =
            [
                new() { Title = "", Query = "up" },
                new() { Title = "x", Query = " " },
                new() { Title = "y", Query = "up", Link = "javascript:alert(1)" },
                new() { Title = "z", Query = "up", Link = "https://grafana.example.com/d/a" },
            ],
        };

        o.Problems().Should().HaveCount(3);
    }

    [Fact]
    public async Task Each_tile_asks_query_prometheus_for_an_instant_value_on_the_named_datasource()
    {
        var calls = new List<IDictionary<string, object?>>();
        var tool = AIFunctionFactory.Create(
            (string datasourceUid, string expr, string queryType, string endTime) =>
            {
                calls.Add(new Dictionary<string, object?> { ["datasourceUid"] = datasourceUid, ["expr"] = expr, ["queryType"] = queryType, ["endTime"] = endTime });
                return expr == "broken" ? """{"content":[{"type":"text","text":"bad query"}],"isError":true}""" : """{"data":[{"metric":{},"value":[1,"42"]}]}""";
            },
            HealthBoard.ToolName);

        var board = Board(new HealthOptions { Tiles = [new() { Title = "a", Query = "sum(up)", CritBelow = 50 }, new() { Title = "b", Query = "broken" }] }, [tool]);

        var reading = await board.ReadAsync(refresh: false, CancellationToken.None);

        reading.Problem.Should().BeNull();
        reading.Tiles.Select(t => (t.Value, t.Level)).Should().Equal((42d, HealthLevel.Critical), (null, HealthLevel.Unknown));
        reading.Tiles[1].Problem.Should().Contain("bad query");
        calls.Should().AllSatisfy(c =>
        {
            c["datasourceUid"].Should().Be("prom-uid");
            c["queryType"].Should().Be("instant");
            c["endTime"].Should().Be("now");
        });

        // Kept for CacheFor: the second read asks nothing.
        await board.ReadAsync(refresh: false, CancellationToken.None);
        calls.Should().HaveCount(2);
    }

    [Fact]
    public async Task Without_grafana_mcp_every_tile_is_unknown_and_the_page_says_why()
    {
        var board = Board(new HealthOptions { Tiles = [new() { Title = "a", Query = "up" }] }, []);

        var reading = await board.ReadAsync(refresh: false, CancellationToken.None);

        reading.Problem.Should().Contain("grafana-mcp");
        reading.Tiles.Should().ContainSingle().Which.Level.Should().Be(HealthLevel.Unknown);
    }

    private static HealthBoard Board(HealthOptions o, IReadOnlyList<AIFunction> tools)
    {
        var env = new EnvironmentCardOptions();
        env.DatasourceUids["prometheus"] = "prom-uid";

        return new HealthBoard(new Monitor<HealthOptions>(o), new Monitor<EnvironmentCardOptions>(env), new Tools(tools), new TestClock(), NullLogger<HealthBoard>.Instance);
    }

    private sealed class Tools(IReadOnlyList<AIFunction> tools) : IGrafanaToolProvider
    {
        public Task<IReadOnlyList<AIFunction>> GetToolsAsync(CancellationToken ct) => Task.FromResult(tools);
    }

    private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
