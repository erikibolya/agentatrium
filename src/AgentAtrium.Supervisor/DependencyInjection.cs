using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AgentAtrium.Supervisor;

public static class DependencyInjection
{
    /// <summary>
    /// Registers the supervisor loop, lease recovery, its options, the in-memory state and the
    /// background worker. The work source is the real <see cref="QueueWorkSource"/> over the durable
    /// PostgreSQL queue; a test or a host-only setup may replace it with
    /// <see cref="EmptyWorkSource"/> by registering <see cref="IWorkSource"/> before this method
    /// (the registration uses <c>TryAdd</c>).
    /// </summary>
    public static IServiceCollection AddAtriumSupervisor(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<SupervisorOptions>()
            .Bind(configuration.GetSection(SupervisorOptions.SectionName))
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.WorkerId),
                "Supervisor:WorkerId must not be empty.")
            .Validate(
                options => options.PollIntervalSeconds > 0,
                "Supervisor:PollIntervalSeconds must be positive.")
            .Validate(
                options => options.RecoveryIntervalSeconds > 0,
                "Supervisor:RecoveryIntervalSeconds must be positive.")
            .Validate(
                options => options.LeaseSeconds > 0,
                "Supervisor:LeaseSeconds must be positive.")
            .Validate(
                options => options.SupervisorLeaseSeconds > 0,
                "Supervisor:SupervisorLeaseSeconds must be positive.")
            .Validate(
                options => options.SupervisorLeaseRenewSeconds > 0
                    && options.SupervisorLeaseRenewSeconds < options.SupervisorLeaseSeconds,
                "Supervisor:SupervisorLeaseRenewSeconds must be positive and shorter than Supervisor:SupervisorLeaseSeconds.")
            .Validate(
                options => options.RunTimeoutSeconds > 0,
                "Supervisor:RunTimeoutSeconds must be positive.")
            .Validate(
                options => options.VerifyTimeoutSeconds > 0,
                "Supervisor:VerifyTimeoutSeconds must be positive.")
            .Validate(
                options => options.IntegrationAttempts >= 0,
                "Supervisor:IntegrationAttempts must not be negative.")
            .Validate(
                options => options.AutoRepairSameFailureLimit >= 0,
                "Supervisor:AutoRepairSameFailureLimit must not be negative.")
            .Validate(
                options => options.AutoRepairMaxAttempts >= 0,
                "Supervisor:AutoRepairMaxAttempts must not be negative.")
            .Validate(
                options => options.MaxLoopHours > 0,
                "Supervisor:MaxLoopHours must be positive.")
            .Validate(
                options => options.RetryBackoffSeconds >= 0,
                "Supervisor:RetryBackoffSeconds must not be negative.")
            .Validate(
                options => options.MaxConsecutiveFailures > 0,
                "Supervisor:MaxConsecutiveFailures must be positive.")
            .Validate(
                options => options.ReviewTimeoutSeconds > 0,
                "Supervisor:ReviewTimeoutSeconds must be positive.")
            .Validate(
                options => options.OpenCodeCommandTimeoutSeconds > 0,
                "Supervisor:OpenCodeCommandTimeoutSeconds must be positive.")
            .Validate(
                options => options.MaxInfrastructureFailures > 0,
                "Supervisor:MaxInfrastructureFailures must be positive.")
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.ReviewerRoleName),
                "Supervisor:ReviewerRoleName must not be empty.")
            // Supervisor:AutoCompleteReview is a legacy emergency boolean with no invalid value.
            // The M3 default is false: a successful run stays in Review for the reviewer and the
            // human decision. Set it to true only for an explicitly gated auto-complete test.
            .ValidateOnStart();

        services.AddOptions<AutonomyOptions>()
            .Bind(configuration.GetSection(AutonomyOptions.SectionName))
            .Validate(
                options => options.TickSeconds > 0,
                "Autonomy:TickSeconds must be positive.")
            .Validate(
                options => options.MissedGraceMinutes >= 0,
                "Autonomy:MissedGraceMinutes must not be negative.")
            .Validate(
                options => options.DefaultDurationMinutes is >= 1 and <= 480,
                "Autonomy:DefaultDurationMinutes must be between 1 and 480.")
            .Validate(
                options => options.DefaultBudgetCapUsd >= 0m,
                "Autonomy:DefaultBudgetCapUsd must not be negative.")
            .Validate(
                options => options.DefaultMaxProposals is >= 0 and <= 10,
                "Autonomy:DefaultMaxProposals must be between 0 and 10.")
            .ValidateOnStart();

        services.AddOptions<MaintenanceOptions>()
            .Bind(configuration.GetSection(MaintenanceOptions.SectionName))
            .Validate(
                options => options.DrainTimeoutSeconds > 0,
                "Maintenance:DrainTimeoutSeconds must be positive.")
            .Validate(
                options => options.MaxDrainTimeoutSeconds >= options.DrainTimeoutSeconds,
                "Maintenance:MaxDrainTimeoutSeconds must be at least DrainTimeoutSeconds.")
            .Validate(
                options => options.PollMilliseconds > 0,
                "Maintenance:PollMilliseconds must be positive.")
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<AgentAtrium.Core.Localization.ILanguageSettingSource>(
            AgentAtrium.Core.Localization.EnglishLanguageSettingSource.Instance);
        services.TryAddSingleton<IReviewEvidenceStore, NullReviewEvidenceStore>();
        services.TryAddSingleton<IWorkerPathMapper, WorkerPathMapper>();
        services.TryAddSingleton<IWorkSource, QueueWorkSource>();
        services.AddSingleton<SupervisorState>();
        services.AddSingleton<SupervisorSignal>();
        services.AddSingleton<SupervisorEvents>();
        services.AddSingleton<SupervisorRunCoordinator>();
        // The durable singleton lease is the cross-process scheduling authority. Register the
        // authority before the checkout gate is first resolved; the gate factory in infrastructure
        // reads this service, so a passive instance cannot merge or sync.
        services.AddSingleton<SupervisorLeaseService>();
        services.TryAddSingleton<IWorktreeMutationAuthority>(
            provider => provider.GetRequiredService<SupervisorLeaseService>());
        services.AddHostedService(provider => provider.GetRequiredService<SupervisorLeaseService>());
        // The roster is the logical pool, but the worker cluster's effective session capacity is
        // the physical upper bound. Both are re-read on every refill so a hire or an operator
        // override applies without a restart.
        services.AddSingleton<ISupervisorCapacity, HardwareAwareSupervisorCapacity>();
        services.AddSingleton<SupervisorRecovery>();
        services.AddSingleton<AttemptBudgetWatchdog>();
        services.AddSingleton<AgentStateReconciler>();
        services.AddSingleton<SupervisorKeepAlive>();
        services.AddSingleton<BudgetReservationStore>();
        services.AddSingleton<SupervisorLoop>();
        services.AddSingleton<AutonomySessionRunner>();
        services.TryAddSingleton<IDesignRunService, DesignRunService>();
        services.TryAddSingleton<IDesignHandoffService, DesignHandoffService>();
        services.TryAddSingleton<IDesignBranchCleanupService, DesignBranchCleanupService>();
        services.AddHostedService<DesignBranchCleanupWorker>();
        services.TryAddSingleton<MaintenanceDrainStore>();
        services.AddSingleton<AtriumInstance>();
        services.AddSingleton<MaintenanceGate>();
        services.AddSingleton<MaintenanceCoordinator>();
        services.AddHostedService<MaintenanceStartupService>();
        services.AddHostedService<AutonomySessionWorker>();

        // The executor borrows every dependency per call and keeps no state between runs. The loop
        // is a singleton, so it holds the one instance it was given; both types remain stateless
        // and safe to reuse across claims. The interface registrations are the test seams, and are
        // TryAdd so a test can replace them without building the full executor.
        services.AddTransient<RunExecutor>();
        services.TryAddTransient<IRunExecutor>(provider => provider.GetRequiredService<RunExecutor>());
        services.AddTransient<RunLifecycle>();
        services.TryAddTransient<IRunLifecycle>(provider => provider.GetRequiredService<RunLifecycle>());
        services.AddTransient<ReviewGate>();
        services.AddTransient<ReviewPolicyGate>();
        services.AddTransient<TaskSupersessionReconciler>();
        services.TryAddTransient<ITaskSupersessionReconciler>(
            provider => provider.GetRequiredService<TaskSupersessionReconciler>());
        services.AddTransient<ReviewDecisionCoordinator>();
        services.TryAddTransient<IReviewDecisionCoordinator>(
            provider => provider.GetRequiredService<ReviewDecisionCoordinator>());

        // The loop resolves the policy decorator; tests can still resolve the raw ReviewGate.
        services.TryAddTransient<IReviewGate>(provider => provider.GetRequiredService<ReviewPolicyGate>());

        // Register the concrete worker once so tests can resolve it; the hosted-service
        // registration points at the same instance.
        services.AddSingleton<SupervisorWorker>();
        services.AddHostedService(provider => provider.GetRequiredService<SupervisorWorker>());

        // Lease recovery and the attempt-budget watchdog run on their own hosted timer, not on the
        // worker's sequential pass. Registered after the worker so the host stops the timer first,
        // before the worker clears the in-memory state.
        services.AddSingleton<SupervisorRecoveryTimer>();
        services.AddHostedService(provider => provider.GetRequiredService<SupervisorRecoveryTimer>());

        return services;
    }
}
