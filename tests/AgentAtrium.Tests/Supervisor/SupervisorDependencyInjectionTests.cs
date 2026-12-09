using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Infrastructure.OpenCode;
using AgentAtrium.Infrastructure.Processes;
using AgentAtrium.Supervisor;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

public sealed class SupervisorDependencyInjectionTests
{
    private const string ConnectionString =
        "Host=localhost;Database=test;Username=test;Password=test";

    [Fact]
    public void AddAtriumSupervisor_RegistersOptionsLoopWorkerQueueSourceAndPipelineSeams()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Supervisor:WorkerId"] = "test-worker"
        });

        using var provider = BuildProvider(configuration);

        Assert.Same(TimeProvider.System, provider.GetRequiredService<TimeProvider>());
        Assert.IsType<QueueWorkSource>(provider.GetRequiredService<IWorkSource>());
        var queue = provider.GetRequiredService<ITaskQueue>();
        Assert.IsType<DapperTaskQueue>(queue);
        Assert.Same(queue, provider.GetRequiredService<ITaskQueue>());
        Assert.NotNull(provider.GetRequiredService<SupervisorLoop>());
        Assert.NotNull(provider.GetRequiredService<RunExecutor>());
        Assert.IsType<RunExecutor>(provider.GetRequiredService<IRunExecutor>());
        Assert.NotSame(provider.GetRequiredService<RunExecutor>(), provider.GetRequiredService<RunExecutor>());

        Assert.NotNull(provider.GetRequiredService<RunLifecycle>());
        Assert.IsType<RunLifecycle>(provider.GetRequiredService<IRunLifecycle>());
        Assert.NotSame(provider.GetRequiredService<RunLifecycle>(), provider.GetRequiredService<RunLifecycle>());

        Assert.NotNull(provider.GetRequiredService<ReviewGate>());
        Assert.IsType<ReviewPolicyGate>(provider.GetRequiredService<IReviewGate>());
        Assert.NotSame(provider.GetRequiredService<ReviewGate>(), provider.GetRequiredService<ReviewGate>());

        var state = provider.GetRequiredService<SupervisorState>();
        Assert.Same(state, provider.GetRequiredService<SupervisorState>());

        var signal = provider.GetRequiredService<SupervisorSignal>();
        Assert.Same(signal, provider.GetRequiredService<SupervisorSignal>());

        var events = provider.GetRequiredService<SupervisorEvents>();
        Assert.Same(events, provider.GetRequiredService<SupervisorEvents>());

        var coordinator = provider.GetRequiredService<SupervisorRunCoordinator>();
        Assert.Same(coordinator, provider.GetRequiredService<SupervisorRunCoordinator>());
        Assert.Same(coordinator, provider.GetRequiredService<SupervisorLoop>().Coordinator);

        var capacity = provider.GetRequiredService<ISupervisorCapacity>();
        Assert.IsType<HardwareAwareSupervisorCapacity>(capacity);
        Assert.Same(capacity, provider.GetRequiredService<ISupervisorCapacity>());

        var recovery = provider.GetRequiredService<SupervisorRecovery>();
        Assert.Same(recovery, provider.GetRequiredService<SupervisorRecovery>());

        var worker = provider.GetRequiredService<SupervisorWorker>();
        Assert.Contains(provider.GetServices<IHostedService>(), service => ReferenceEquals(service, worker));

        // Recovery and the attempt-budget sweep run on their own hosted timer, so a long pool pass
        // cannot delay them. There is exactly one periodic owner.
        var recoveryTimer = provider.GetRequiredService<SupervisorRecoveryTimer>();
        Assert.Same(recoveryTimer, provider.GetRequiredService<SupervisorRecoveryTimer>());
        Assert.Single(
            provider.GetServices<IHostedService>(),
            service => ReferenceEquals(service, recoveryTimer));
        Assert.Single(
            provider.GetServices<IHostedService>(),
            service => ReferenceEquals(service, worker));

        var autonomy = provider.GetRequiredService<AutonomySessionRunner>();
        Assert.Same(autonomy, provider.GetRequiredService<AutonomySessionRunner>());
        Assert.Contains(
            provider.GetServices<IHostedService>(),
            service => service is AutonomySessionWorker);
        Assert.Equal(30, provider.GetRequiredService<IOptions<AutonomyOptions>>().Value.TickSeconds);

        var maintenanceGate = provider.GetRequiredService<MaintenanceGate>();
        Assert.Same(maintenanceGate, provider.GetRequiredService<MaintenanceGate>());
        Assert.NotNull(provider.GetRequiredService<MaintenanceCoordinator>());
        Assert.NotNull(provider.GetRequiredService<AtriumInstance>());

        // The durable lease is a singleton hosted service and the checkout-mutation authority.
        // The worker and recovery timer receive the same instance through DI.
        var lease = provider.GetRequiredService<SupervisorLeaseService>();
        Assert.Same(lease, provider.GetRequiredService<SupervisorLeaseService>());
        Assert.Contains(provider.GetServices<IHostedService>(), service => ReferenceEquals(service, lease));
        Assert.Same(lease, provider.GetRequiredService<IWorktreeMutationAuthority>());
        var checkoutGate = provider.GetRequiredService<ProjectCheckoutMutationGate>();
        Assert.False(checkoutGate.CanMutate);
        Assert.Contains(
            provider.GetServices<IHostedService>(),
            service => service is MaintenanceStartupService);
    }

    [Fact]
    public void AddAtriumSupervisor_WithPreRegisteredSeams_KeepsTheTestOverrides()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Supervisor:WorkerId"] = "test-worker"
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IWorkSource, EmptyWorkSource>();
        services.AddTransient<IRunExecutor, RecordingRunExecutor>();
        services.AddAtriumInfrastructure(configuration);
        services.AddAtriumSupervisor(configuration);

        using var provider = services.BuildServiceProvider();

        Assert.IsType<EmptyWorkSource>(provider.GetRequiredService<IWorkSource>());
        Assert.IsType<RecordingRunExecutor>(provider.GetRequiredService<IRunExecutor>());
    }

    [Fact]
    public void AddAtriumSupervisor_BindsEveryOptionFromConfiguration()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Supervisor:WorkerId"] = "worker-42",
            ["Supervisor:PollIntervalSeconds"] = "7",
            ["Supervisor:RecoveryIntervalSeconds"] = "9",
            ["Supervisor:LeaseSeconds"] = "11",
            ["Supervisor:SupervisorLeaseSeconds"] = "101",
            ["Supervisor:SupervisorLeaseRenewSeconds"] = "19",
            ["Supervisor:RunTimeoutSeconds"] = "13",
            ["Supervisor:VerifyTimeoutSeconds"] = "17",
            ["Supervisor:MaxLoopHours"] = "19",
            ["Supervisor:RetryBackoffSeconds"] = "23",
            ["Supervisor:MaxConsecutiveFailures"] = "29",
            ["Supervisor:RequireNonEmptyDiff"] = "false",
            ["Supervisor:AutoCompleteReview"] = "false",
            ["Supervisor:ReviewTimeoutSeconds"] = "31",
            ["Supervisor:OpenCodeCommandTimeoutSeconds"] = "37",
            ["Supervisor:MaxInfrastructureFailures"] = "41",
            ["Supervisor:ReviewerRoleName"] = "Gate Reviewer",
            ["Supervisor:AutoRepairSameFailureLimit"] = "43",
            ["Supervisor:AutoRepairMaxAttempts"] = "47"
        });

        using var provider = BuildProvider(configuration);
        var options = provider.GetRequiredService<IOptions<SupervisorOptions>>().Value;

        Assert.Equal("worker-42", options.WorkerId);
        Assert.Equal(7, options.PollIntervalSeconds);
        Assert.Equal(9, options.RecoveryIntervalSeconds);
        Assert.Equal(11, options.LeaseSeconds);
        Assert.Equal(101, options.SupervisorLeaseSeconds);
        Assert.Equal(19, options.SupervisorLeaseRenewSeconds);
        Assert.Equal(13, options.RunTimeoutSeconds);
        Assert.Equal(17, options.VerifyTimeoutSeconds);
        Assert.Equal(19, options.MaxLoopHours);
        Assert.Equal(23, options.RetryBackoffSeconds);
        Assert.Equal(29, options.MaxConsecutiveFailures);
        Assert.False(options.RequireNonEmptyDiff);
        Assert.False(options.AutoCompleteReview);
        Assert.Equal(31, options.ReviewTimeoutSeconds);
        Assert.Equal(37, options.OpenCodeCommandTimeoutSeconds);
        Assert.Equal(41, options.MaxInfrastructureFailures);
        Assert.Equal("Gate Reviewer", options.ReviewerRoleName);
        Assert.Equal(43, options.AutoRepairSameFailureLimit);
        Assert.Equal(47, options.AutoRepairMaxAttempts);
    }

    [Fact]
    public void AddAtriumSupervisor_WithoutConfiguration_UsesTheDocumentedDefaults()
    {
        using var provider = BuildProvider(BuildConfiguration(new Dictionary<string, string?>()));

        var options = provider.GetRequiredService<IOptions<SupervisorOptions>>().Value;

        Assert.False(string.IsNullOrWhiteSpace(options.WorkerId));
        Assert.Equal(2, options.PollIntervalSeconds);
        Assert.Equal(60, options.RecoveryIntervalSeconds);
        Assert.Equal(300, options.LeaseSeconds);
        Assert.Equal(120, options.SupervisorLeaseSeconds);
        Assert.Equal(20, options.SupervisorLeaseRenewSeconds);
        Assert.Equal(1800, options.RunTimeoutSeconds);
        Assert.Equal(900, options.VerifyTimeoutSeconds);
        Assert.Equal(8, options.MaxLoopHours);
        Assert.Equal(30, options.RetryBackoffSeconds);
        Assert.Equal(3, options.MaxConsecutiveFailures);
        Assert.True(options.RequireNonEmptyDiff);
        Assert.False(options.AutoCompleteReview);
        Assert.Equal(900, options.ReviewTimeoutSeconds);
        Assert.Equal(600, options.OpenCodeCommandTimeoutSeconds);
        Assert.Equal(5, options.MaxInfrastructureFailures);
        Assert.Equal("Reviewer", options.ReviewerRoleName);
        Assert.Equal(2, options.AutoRepairSameFailureLimit);
        Assert.Equal(8, options.AutoRepairMaxAttempts);
    }

    [Theory]
    [InlineData("Supervisor:WorkerId", "")]
    [InlineData("Supervisor:WorkerId", "   ")]
    [InlineData("Supervisor:PollIntervalSeconds", "0")]
    [InlineData("Supervisor:PollIntervalSeconds", "-1")]
    [InlineData("Supervisor:RecoveryIntervalSeconds", "0")]
    [InlineData("Supervisor:RecoveryIntervalSeconds", "-1")]
    [InlineData("Supervisor:LeaseSeconds", "0")]
    [InlineData("Supervisor:SupervisorLeaseSeconds", "0")]
    [InlineData("Supervisor:SupervisorLeaseSeconds", "-1")]
    [InlineData("Supervisor:SupervisorLeaseRenewSeconds", "0")]
    [InlineData("Supervisor:SupervisorLeaseRenewSeconds", "120")]
    [InlineData("Supervisor:SupervisorLeaseRenewSeconds", "121")]
    [InlineData("Supervisor:RunTimeoutSeconds", "-5")]
    [InlineData("Supervisor:VerifyTimeoutSeconds", "0")]
    [InlineData("Supervisor:MaxLoopHours", "0")]
    [InlineData("Supervisor:RetryBackoffSeconds", "-1")]
    [InlineData("Supervisor:MaxConsecutiveFailures", "0")]
    [InlineData("Supervisor:ReviewTimeoutSeconds", "0")]
    [InlineData("Supervisor:OpenCodeCommandTimeoutSeconds", "0")]
    [InlineData("Supervisor:OpenCodeCommandTimeoutSeconds", "-1")]
    [InlineData("Supervisor:MaxInfrastructureFailures", "0")]
    [InlineData("Supervisor:ReviewerRoleName", "")]
    [InlineData("Supervisor:ReviewerRoleName", "   ")]
    [InlineData("Supervisor:AutoRepairSameFailureLimit", "-1")]
    [InlineData("Supervisor:AutoRepairMaxAttempts", "-1")]
    public void AddAtriumSupervisor_RejectsInvalidOptions(string key, string value)
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?> { [key] = value });
        using var provider = BuildProvider(configuration);

        var exception = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<SupervisorOptions>>().Value);

        Assert.Contains(key, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddAtriumSupervisor_HostStartValidatesOptions()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Atrium"] = ConnectionString,
            ["Supervisor:PollIntervalSeconds"] = "0"
        });
        builder.Services.AddDbContextFactory<AtriumDbContext>(options =>
            options.UseNpgsql(ConnectionString));
        builder.Services.AddSingleton<ProjectLoopStore>();
        // The validation failure must happen before any queue or run call; these registrations
        // only let DI construct the real work source, executor and lifecycle.
        builder.Services.AddSingleton<ITaskQueue>(provider => new DapperTaskQueue(
            provider.GetRequiredService<IDbContextFactory<AtriumDbContext>>()));
        builder.Services.AddSingleton<IWorktreeService, GitWorktreeService>();
        builder.Services.AddSingleton<ICommandRunner, ProcessCommandRunner>();
        builder.Services.AddSingleton<IRunEventSink>(provider => new RunEventStore(
            provider.GetRequiredService<IDbContextFactory<AtriumDbContext>>(),
            TimeProvider.System));
        builder.Services.AddSingleton<IOpenCodeRunApi>(_ => new OpenCodeRunApi(
            new HttpClient(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OpenCodeRunApi>.Instance));
        builder.Services.AddAtriumSupervisor(builder.Configuration);

        using var host = builder.Build();

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(
            () => host.StartAsync());

        Assert.Contains("PollIntervalSeconds", exception.Message, StringComparison.Ordinal);
        Assert.False(host.Services.GetRequiredService<SupervisorState>().Snapshot().IsAlive);
    }

    private static IConfiguration BuildConfiguration(Dictionary<string, string?> overrides)
    {
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Atrium"] = ConnectionString
        };

        foreach (var (key, value) in overrides)
        {
            values[key] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static ServiceProvider BuildProvider(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAtriumInfrastructure(configuration);
        services.AddAtriumSupervisor(configuration);
        return services.BuildServiceProvider();
    }
}
