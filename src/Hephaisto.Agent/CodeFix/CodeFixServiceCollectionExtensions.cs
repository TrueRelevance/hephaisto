using Microsoft.Extensions.DependencyInjection.Extensions;
using Hephaisto.Agent.Options;
using Hephaisto.Core.CodeFix;
using Hephaisto.Core.Policy;

namespace Hephaisto.Agent.CodeFix;

public static class CodeFixServiceCollectionExtensions
{
    /// <summary>
    /// The code-fix stage. Registered unconditionally - evaluation must run even when the mode is Off,
    /// because "would have started" is the evidence an operator turns the mode on from - but every
    /// default is inert. Since rc25 the plan and the implementation are runner tasks on the
    /// developer machine (<see cref="Agents.RunnerTasks"/>), not coder Jobs.
    /// </summary>
    public static IServiceCollection AddHephaistoCodeFix(this IServiceCollection services, IConfiguration configuration)
    {
        var policy = configuration.GetSection(PolicyOptions.SectionName).Get<PolicyOptions>() ?? new PolicyOptions();
        var auth = configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();
        var kubernetesEnabled = !string.Equals(configuration["Kubernetes:Enabled"], "false", StringComparison.OrdinalIgnoreCase);

        services.AddOptions<CodeFixOptions>()
            .Bind(configuration.GetSection(CodeFixOptions.SectionName))
            .Validate(
                o => ModeOf(o) != CodeFixMode.Pr || auth.IsConfigured || o.AllowUnauthenticatedApproval,
                "CodeFix:Mode=Pr needs Auth:Enabled with an Authority: approving a repository write needs an "
                    + "authenticated human, not an attributed string. (CodeFix:AllowUnauthenticatedApproval exists for "
                    + "throwaway e2e clusters only.)")
            .Validate(
                o => o.Repositories.TrueForAll(r => !string.IsNullOrWhiteSpace(r.Workload) && Uri.TryCreate(r.Url, UriKind.Absolute, out _)),
                "every CodeFix:Repositories entry needs a Workload and an absolute Url.")
            .Validate(
                o => o.PlanDeadline > TimeSpan.FromMinutes(4) && o.ImplementDeadline > TimeSpan.FromMinutes(4),
                "CodeFix deadlines must exceed four minutes.")
            .ValidateOnStart();

        services.TryAddSingleton<CodeFixMetrics>();
        services.TryAddSingleton<CodeFixStateMachine>();
        services.TryAddSingleton<CodeFixRequestBuilder>();
        services.TryAddSingleton<ICodeFixSwitch, CodeFixSwitch>();

        if (kubernetesEnabled)
        {
            services.TryAddSingleton<IWorkloadImageReader, KubernetesWorkloadImageReader>();
        }
        else
        {
            services.TryAddSingleton<IWorkloadImageReader, NullWorkloadImageReader>();
        }

        services.AddScoped<CodeFixNotifier>();
        services.AddScoped<CodeFixCoordinator>();
        services.AddScoped<CodeFixQueries>();
        services.AddHostedService<CodeFixJobWatcher>();

        return services;
    }

    private static CodeFixMode ModeOf(CodeFixOptions o) =>
        CodeFixModeResolver.Parse("env", o.Mode).Ceiling ?? CodeFixMode.Off;
}
