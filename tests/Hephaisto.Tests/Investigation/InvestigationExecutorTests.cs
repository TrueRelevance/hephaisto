using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Hephaisto.Agent.Investigations.Jobs;
using Hephaisto.Core.Domain;
using Hephaisto.Core.Investigations;
using Hephaisto.Core.Safety;

namespace Hephaisto.Tests.Investigations;

/// <summary>
/// The executor precedence table (v0.12.0 F5). Silence is in-process, the most restrictive arm
/// wins, not enabled is in-process whatever the arms say, and the stop and the latch beat every arm.
/// </summary>
public sealed class InvestigationExecutorTests
{
    private const string Stop = "configmap:killSwitch";
    private const string Latch = "db:agent_mode";

    private static ModeResolution Agent(params ModeArm[] arms) => ModeResolver.Resolve(arms);

    private static ModeResolution Observe => Agent(ModeArm.Declaring("env", AgentMode.Observe));

    private static InvestigationExecutorResolution Resolve(
        ModeResolution agent, bool enabled, params InvestigationExecutorArm[] arms) =>
        InvestigationExecutorResolver.Resolve(arms, enabled, agent, Stop, Latch);

    private static InvestigationExecutorArm P(string name, string? raw) => InvestigationExecutorResolver.Parse(name, raw);

    [Fact]
    public void The_order_is_load_bearing()
    {
        ((int)InvestigationExecutor.InProcess).Should().BeLessThan((int)InvestigationExecutor.Job,
            "the resolver takes the minimum, so in-process must be the smaller");
    }

    [Fact]
    public void Silence_is_in_process()
    {
        var r = Resolve(Observe, enabled: true, P("env", null), P("cm", " "));

        r.Effective.Should().Be(InvestigationExecutor.InProcess);
        r.DecidedBy.Should().Be("default");
    }

    [Fact]
    public void Both_arms_saying_job_is_job()
    {
        Resolve(Observe, enabled: true, P("env", "job"), P("cm", "Job")).Effective.Should().Be(InvestigationExecutor.Job);
    }

    [Fact]
    public void One_silent_arm_leaves_the_other_to_decide()
    {
        Resolve(Observe, enabled: true, P("env", "job"), P("cm", null)).Effective.Should().Be(InvestigationExecutor.Job);
    }

    [Fact]
    public void The_most_restrictive_arm_wins()
    {
        var r = Resolve(Observe, enabled: true, P("env", "job"), P("cm", "inprocess"));

        r.Effective.Should().Be(InvestigationExecutor.InProcess);
        r.DecidedBy.Should().Be("cm");
    }

    [Theory]
    [InlineData("1")]
    [InlineData("jobs")]
    [InlineData("always")]
    public void A_malformed_arm_reads_as_in_process(string raw)
    {
        var r = Resolve(Observe, enabled: true, P("env", "job"), P("cm", raw));

        r.Effective.Should().Be(InvestigationExecutor.InProcess);
        r.Arms[1].Status.Should().Be(ModeArmStatus.Malformed);
    }

    [Fact]
    public void An_unreadable_arm_reads_as_in_process()
    {
        Resolve(Observe, enabled: true, P("env", "job"), InvestigationExecutorResolver.Unreadable("cm", "io"))
            .Effective.Should().Be(InvestigationExecutor.InProcess);
    }

    [Fact]
    public void Not_enabled_is_in_process_whatever_the_arms_say()
    {
        // A ConfigMap edited to job on an install without the investigator's port, policy and
        // credentials would only launch Jobs that cannot reach anything.
        var r = Resolve(Observe, enabled: false, P("env", "job"), P("cm", "job"));

        r.Effective.Should().Be(InvestigationExecutor.InProcess);
        r.Declared.Should().Be(InvestigationExecutor.Job);
        r.Explain().Should().Contain("investigation.job.enabled is false");
    }

    [Fact]
    public void The_emergency_stop_forces_in_process_although_the_agent_axis_says_observe()
    {
        var agent = Agent(ModeArm.Declaring("env", AgentMode.Auto), ModeResolver.ParseEmergencyStop(Stop, "yes"));

        var r = Resolve(agent, enabled: true, P("env", "job"));

        r.Effective.Should().Be(InvestigationExecutor.InProcess);
        r.EmergencyStop.Should().BeTrue();
        r.DecidedBy.Should().Be(Stop);
    }

    [Fact]
    public void The_runaway_latch_forces_in_process()
    {
        var agent = Agent(ModeArm.Declaring("env", AgentMode.Auto), ModeArm.Declaring(Latch, AgentMode.Observe, "runaway latch"));

        var r = Resolve(agent, enabled: true, P("env", "job"));

        r.Effective.Should().Be(InvestigationExecutor.InProcess);
        r.RunawayLatched.Should().BeTrue();
    }

    [Fact]
    public void A_disengaged_stop_does_not_constrain()
    {
        var agent = Agent(ModeArm.Declaring("env", AgentMode.Auto), ModeResolver.ParseEmergencyStop(Stop, "false"));

        Resolve(agent, enabled: true, P("env", "job")).Effective.Should().Be(InvestigationExecutor.Job);
    }

    // ---- startup validation ---------------------------------------------------------------

    private static InvestigationJobOptions Bind(params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHephaistoInvestigationJob(configuration);

        return services.BuildServiceProvider().GetRequiredService<IOptions<InvestigationJobOptions>>().Value;
    }

    [Fact]
    public void Defaults_are_inert()
    {
        var o = Bind();

        o.Enabled.Should().BeFalse();
        o.Executor.Should().BeNull();
    }

    [Fact]
    public void The_developer_machines_windows_are_bounded()
    {
        var o = Bind();

        o.PickUpWithin.Should().Be(TimeSpan.FromHours(1));
        o.RunnerDeadline.Should().Be(TimeSpan.FromMinutes(30));
        o.MaxOnRunner.Should().Be(2);

        ((Action)(() => Bind(("Investigation:Job:PickUpWithin", "00:00:10")))).Should().Throw<OptionsValidationException>().WithMessage("*PickUpWithin*");
        ((Action)(() => Bind(("Investigation:Job:PickUpWithin", "13:00:00")))).Should().Throw<OptionsValidationException>().WithMessage("*PickUpWithin*");
        ((Action)(() => Bind(("Investigation:Job:RunnerDeadline", "05:00:00")))).Should().Throw<OptionsValidationException>().WithMessage("*RunnerDeadline*");
        ((Action)(() => Bind(("Investigation:Job:MaxOnRunner", "0")))).Should().Throw<OptionsValidationException>().WithMessage("*MaxOnRunner*");
    }

    [Fact]
    public void The_loop_is_the_developer_machines()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Hephaisto.Core.Abstractions.IClock>(new TestClock());
        services.AddSingleton<Hephaisto.Agent.Safety.IKillSwitch>(new Hephaisto.Tests.Pipeline.KillSwitchStub(AgentMode.Observe));
        services.AddSingleton<Hephaisto.Agent.CodeFix.IWorkloadImageReader, Hephaisto.Agent.CodeFix.NullWorkloadImageReader>();
        services.AddSingleton<Hephaisto.Agent.Pipeline.InvestigationTracker>();
        services.AddHephaistoInvestigationJob(new ConfigurationBuilder().Build());

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IInvestigationJobLoop>().Should().BeOfType<RunnerInvestigationLoop>();
        provider.GetRequiredService<RunnerInvestigations>().Should().BeSameAs(provider.GetRequiredService<RunnerInvestigations>());
    }

    [Fact]
    public void A_typo_in_the_env_arm_refuses_to_start()
    {
        var act = () => Bind(("Investigation:Job:Executor", "jobs"));

        act.Should().Throw<OptionsValidationException>().WithMessage("*inprocess or job*");
    }

    [Fact]
    public void A_complete_configuration_starts()
    {
        var o = Bind(("Investigation:Job:Enabled", "true"), ("Investigation:Job:Executor", "job"));

        o.Enabled.Should().BeTrue();
    }
}
