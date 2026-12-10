using System.Diagnostics;
using Hephaisto.Agent.GitHub;
using Microsoft.Extensions.Options;

namespace Hephaisto.Tests.GitHub;

/// <summary>
/// The wait a reader of GitHub does between two reads (#250): the interval without a delivery,
/// the minimum gap with one, and a delivery during a read kept for the next wait.
/// </summary>
public sealed class GitHubWakeupsTests
{
    private static readonly TimeSpan Gap = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private static GitHubWakeups Wakeups() =>
        new(new Monitor(new GitHubOptions { Webhook = new GitHubWebhookOptions { MinGap = Gap } }));

    [Fact]
    public async Task Without_a_delivery_the_wait_is_the_interval()
    {
        var wakeups = Wakeups();
        var watch = Stopwatch.StartNew();

        var woken = await wakeups.DelayAsync(GitHubReader.Board, TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);

        woken.Should().BeFalse();
        watch.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(280));
    }

    [Fact]
    public async Task A_delivery_ends_the_wait_but_not_before_the_minimum_gap()
    {
        var wakeups = Wakeups();
        var watch = Stopwatch.StartNew();
        wakeups.Wake(GitHubReader.Board);

        var woken = await wakeups.DelayAsync(GitHubReader.Board, Interval, TestContext.Current.CancellationToken);

        woken.Should().BeTrue();
        watch.Elapsed.Should().BeGreaterThanOrEqualTo(Gap - TimeSpan.FromMilliseconds(10)).And.BeLessThan(Interval);
        wakeups.IsDue(GitHubReader.Board).Should().BeFalse("the read that follows is the one the delivery asked for");
    }

    [Fact]
    public async Task A_delivery_in_the_middle_of_a_wait_ends_it()
    {
        var wakeups = Wakeups();
        var wait = wakeups.DelayAsync(GitHubReader.PullRequests, Interval, TestContext.Current.CancellationToken);

        await Task.Delay(Gap * 2, TestContext.Current.CancellationToken);
        wait.IsCompleted.Should().BeFalse();
        wakeups.Wake(GitHubReader.PullRequests);

        (await wait.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken)).Should().BeTrue();
    }

    [Fact]
    public async Task A_delivery_wakes_only_its_reader_and_one_during_a_read_is_kept_for_the_next_wait()
    {
        var wakeups = Wakeups();

        // Delivered while the reader was reading, before it waited.
        wakeups.Wake(GitHubReader.Deployments);
        wakeups.IsDue(GitHubReader.Board).Should().BeFalse();
        wakeups.IsDue(GitHubReader.Deployments).Should().BeTrue();

        (await wakeups.DelayAsync(GitHubReader.Deployments, Interval, TestContext.Current.CancellationToken)).Should().BeTrue();

        // Consumed: the next wait is the interval again.
        var next = wakeups.DelayAsync(GitHubReader.Deployments, Interval, TestContext.Current.CancellationToken);
        await Task.Delay(Gap * 3, TestContext.Current.CancellationToken);
        next.IsCompleted.Should().BeFalse();
        wakeups.Wake(GitHubReader.Deployments);
        (await next.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken)).Should().BeTrue();
    }

    [Fact]
    public async Task A_cancelled_wait_throws_as_a_delay_does()
    {
        var wakeups = Wakeups();
        using var cts = new CancellationTokenSource(Gap * 2);

        var wait = () => wakeups.DelayAsync(GitHubReader.Issues, Interval, cts.Token);

        await wait.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void An_enabled_webhook_without_a_long_secret_or_with_the_consoles_port_is_refused()
    {
        new GitHubWebhookOptions { Enabled = true, Secret = "short" }.Problems()
            .Should().ContainSingle().Which.Should().Contain("GitHub:Webhook:Secret");
        new GitHubWebhookOptions { Enabled = true, Secret = new string('s', 32), Port = 8080 }.Problems()
            .Should().ContainSingle().Which.Should().Contain("port of its own");
        new GitHubWebhookOptions { Enabled = true, Secret = new string('s', 32) }.Problems().Should().BeEmpty();
        new GitHubWebhookOptions { Enabled = false }.Problems().Should().BeEmpty();
    }

    internal sealed class Monitor(GitHubOptions value) : IOptionsMonitor<GitHubOptions>
    {
        public GitHubOptions CurrentValue => value;

        public GitHubOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<GitHubOptions, string?> listener) => null;
    }
}
