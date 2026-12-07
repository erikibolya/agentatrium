using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure;
using AgentAtrium.Infrastructure.Autonomy;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Git;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgentAtrium.Tests;

public sealed class DependencyInjectionTests
{
    [Fact]
    public void AddAtriumInfrastructure_RegistersProjectLoopStore()
    {
        using var provider = BuildProvider();
        var store = provider.GetService<ProjectLoopStore>();

        Assert.NotNull(store);
        Assert.Same(store, provider.GetService<ProjectLoopStore>());
    }

    [Fact]
    public void AddAtriumInfrastructure_RegistersWorktreeService()
    {
        using var provider = BuildProvider();
        var service = provider.GetService<IWorktreeService>();

        Assert.IsType<GitWorktreeService>(service);
        Assert.Same(service, provider.GetService<IWorktreeService>());
    }

    [Fact]
    public void AddAtriumInfrastructure_RegistersTheAutonomyReportWindowSweep()
    {
        using var provider = BuildProvider();
        var hosted = provider.GetServices<IHostedService>();

        Assert.Contains(hosted, service => service is AutonomyReportWindowService);
    }

    private static ServiceProvider BuildProvider()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Atrium"] = "Host=localhost;Database=test;Username=test;Password=test"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAtriumInfrastructure(configuration);

        return services.BuildServiceProvider();
    }

    [Fact]
    public void AddAtriumInfrastructure_RegistersTheRunEventSink()
    {
        using var provider = BuildProvider();
        var sink = provider.GetService<IRunEventSink>();

        Assert.IsType<AgentAtrium.Infrastructure.Data.RunEventStore>(sink);
        Assert.Same(sink, provider.GetService<IRunEventSink>());
    }

    [Fact]
    public void AddAtriumInfrastructure_RegistersTheTaskQueue()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Atrium"] = "Host=localhost;Database=test;Username=test;Password=test"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAtriumInfrastructure(configuration);

        using var provider = services.BuildServiceProvider();
        var queue = provider.GetService<ITaskQueue>();

        Assert.NotNull(queue);
        Assert.Same(queue, provider.GetService<ITaskQueue>());
    }
}
