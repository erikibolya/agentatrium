using AgentAtrium.Infrastructure;
using AgentAtrium.Supervisor;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

public sealed class SupervisorDependencyInjectionTests
{
    [Fact]
    public void AddAtriumSupervisor_RegistersOptionsLoopWorkerAndTheEmptyWorkSource()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Atrium"] = "Host=localhost;Database=test;Username=test;Password=test",
                ["Supervisor:WorkerId"] = "test-worker"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAtriumInfrastructure(configuration);
        services.AddAtriumSupervisor(configuration);
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<SupervisorOptions>>().Value;
        Assert.Equal("test-worker", options.WorkerId);
        Assert.Equal(2, options.PollIntervalSeconds);
        Assert.Equal(300, options.LeaseSeconds);
        Assert.Equal(1800, options.RunTimeoutSeconds);
        Assert.Equal(900, options.VerifyTimeoutSeconds);
        Assert.Equal(8, options.MaxLoopHours);
        Assert.Equal(30, options.RetryBackoffSeconds);
        Assert.Equal(3, options.MaxConsecutiveFailures);
        Assert.True(options.RequireNonEmptyDiff);

        Assert.Same(TimeProvider.System, provider.GetRequiredService<TimeProvider>());
        Assert.IsType<EmptyWorkSource>(provider.GetRequiredService<IWorkSource>());
        Assert.NotNull(provider.GetRequiredService<SupervisorLoop>());

        var state = provider.GetRequiredService<SupervisorState>();
        Assert.Same(state, provider.GetRequiredService<SupervisorState>());

        var worker = provider.GetRequiredService<SupervisorWorker>();
        Assert.Contains(provider.GetServices<IHostedService>(), service => ReferenceEquals(service, worker));
    }
}
