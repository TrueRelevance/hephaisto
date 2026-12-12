using Microsoft.Extensions.DependencyInjection.Extensions;
using Hephaisto.Core.Investigations;

namespace Hephaisto.Agent.Investigations.Jobs;

public static class InvestigationJobServiceCollectionExtensions
{
    /// <summary>
    /// Investigation on the developer machine. Registered unconditionally so the executor can be
    /// read and reported on every install; every default resolves to in-process.
    /// </summary>
    public static IServiceCollection AddHephaistoInvestigationJob(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<InvestigationJobOptions>()
            .Bind(configuration.GetSection(InvestigationJobOptions.SectionName))
            .Validate(
                o => InvestigationExecutorResolver.Parse("env", o.Executor).Status != Core.Safety.ModeArmStatus.Malformed,
                "Investigation:Job:Executor must be inprocess or job. A typo would silently read as inprocess, "
                    + "which at startup is worth refusing rather than discovering in production.")
            .Validate(
                o => o.MaxTurns > 0,
                "Investigation:Job:MaxTurns must be positive.")
            .Validate(
                o => o.PickUpWithin >= TimeSpan.FromSeconds(30) && o.PickUpWithin <= TimeSpan.FromHours(12),
                "Investigation:Job:PickUpWithin must be between 30 seconds and 12 hours.")
            .Validate(
                o => o.RunnerDeadline >= TimeSpan.FromMinutes(2) && o.RunnerDeadline <= TimeSpan.FromHours(4),
                "Investigation:Job:RunnerDeadline must be between 2 minutes and 4 hours.")
            .Validate(
                o => o.MaxOnRunner >= 1,
                "Investigation:Job:MaxOnRunner must be at least 1.")
            .ValidateOnStart();

        services.TryAddSingleton<IInvestigationExecutorSwitch, InvestigationExecutorSwitch>();
        services.TryAddSingleton<RunnerInvestigations>();
        services.TryAddSingleton<IInvestigationJobLoop, RunnerInvestigationLoop>();

        return services;
    }
}
