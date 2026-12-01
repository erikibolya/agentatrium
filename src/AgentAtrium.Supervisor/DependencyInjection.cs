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
                options => options.RunTimeoutSeconds > 0,
                "Supervisor:RunTimeoutSeconds must be positive.")
            .Validate(
                options => options.VerifyTimeoutSeconds > 0,
                "Supervisor:VerifyTimeoutSeconds must be positive.")
            .Validate(
                options => options.MaxLoopHours > 0,
                "Supervisor:MaxLoopHours must be positive.")
            .Validate(
                options => options.RetryBackoffSeconds >= 0,
                "Supervisor:RetryBackoffSeconds must not be negative.")
            .Validate(
                options => options.MaxConsecutiveFailures > 0,
                "Supervisor:MaxConsecutiveFailures must be positive.")
            // Supervisor:AutoCompleteReview is a boolean with no invalid value; the binder
            // supplies the documented default (true) when the key is absent. M3 flips it or
            // replaces it with the reviewer gate.
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IWorkSource, QueueWorkSource>();
        services.AddSingleton<SupervisorState>();
        services.AddSingleton<SupervisorSignal>();
        services.AddSingleton<SupervisorEvents>();
        services.AddSingleton<SupervisorRecovery>();
        services.AddSingleton<SupervisorLoop>();

        // The executor borrows every dependency per call and keeps no state between runs. The loop
        // is a singleton, so it holds the one instance it was given; both types remain stateless
        // and safe to reuse across claims. The interface registrations are the test seams, and are
        // TryAdd so a test can replace them without building the full executor.
        services.AddTransient<RunExecutor>();
        services.TryAddTransient<IRunExecutor>(provider => provider.GetRequiredService<RunExecutor>());
        services.AddTransient<RunLifecycle>();
        services.TryAddTransient<IRunLifecycle>(provider => provider.GetRequiredService<RunLifecycle>());

        // Register the concrete worker once so tests can resolve it; the hosted-service
        // registration points at the same instance.
        services.AddSingleton<SupervisorWorker>();
        services.AddHostedService(provider => provider.GetRequiredService<SupervisorWorker>());

        return services;
    }
}
