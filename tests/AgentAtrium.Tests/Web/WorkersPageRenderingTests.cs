using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary/>
[Collection(DatabaseCollection.Name)]
public sealed class WorkersPageRenderingTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task Page_RendersRegisteredWorkersAndCreatesAndRevokesAWorker()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var existing = await registry.CreateAsync("erik-pc");
        Assert.True(existing.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            existing.Token,
            new WorkerHeartbeatRequest(
                "ERIK-PC",
                "Windows 11",
                "0.1.0",
                [new WorkerRepositoryInfo("AgentAtrium", "AgentAtrium", @"D:\dev\AgentAtrium")])));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(registry);
        services.AddSingleton<Microsoft.AspNetCore.Components.NavigationManager>(new StubNavigationManager());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await renderer.RenderAsync<Workers>(ParameterView.Empty);
        var html = renderer.GetHtml(component.ComponentId);

        Assert.Contains("Worker registry", html);
        Assert.Contains("data-testid=\"worker-card\"", html);
        Assert.Contains("erik-pc", html);
        Assert.Contains("Online", html);
        Assert.Contains("AgentAtrium", html);

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            component.Component.NewWorkerName = "colleague-pc";
            await component.Component.CreateAsync();
            await component.Component.SetParametersAsync(ParameterView.Empty);
        });
        var afterCreate = renderer.GetHtml(component.ComponentId);
        Assert.Contains("colleague-pc", afterCreate);
        Assert.Contains("data-testid=\"worker-token\"", afterCreate);
        Assert.Contains("Token shown once", afterCreate);

        await using var db = Database.CreateDbContext();
        Assert.Equal(2, await db.Workers.CountAsync());

        var colleague = await db.Workers.AsNoTracking().SingleAsync(row => row.Name == "colleague-pc");
        await renderer.Dispatcher.InvokeAsync(() => component.Component.RevokeAsync(colleague.Id));
        await using var verify = Database.CreateDbContext();
        Assert.NotNull((await verify.Workers.AsNoTracking().SingleAsync(row => row.Id == colleague.Id)).RevokedAt);
    }
}
