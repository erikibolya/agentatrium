using AgentAtrium.Core.Domain;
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
using System.Globalization;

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
        var identity = new FixedBuildIdentity("abc1234");
        var registry = new WorkerRegistryService(factory, clock, buildIdentity: identity);
        var existing = await registry.CreateAsync("erik-pc");
        Assert.True(existing.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            existing.Token,
            new WorkerHeartbeatRequest(
                "ERIK-PC",
                "Windows 11",
                "0.1.0",
                [new WorkerRepositoryInfo("AgentAtrium", "AgentAtrium", @"D:\dev\AgentAtrium")],
                Hardware: new WorkerHardwareProfile(
                    LogicalCores: 16,
                    PhysicalCores: 8,
                    TotalRamBytes: 32L * 1024 * 1024 * 1024,
                    AvailableRamBytes: 32L * 1024 * 1024 * 1024,
                    GpuName: null,
                    GpuVramBytes: null,
                    OperatingSystem: "Windows 11",
                    Architecture: "X64",
                    CapturedAt: clock.GetUtcNow()),
                BuildCommit: "abc1234",
                Capabilities: [WorkerCapabilities.Worker, WorkerCapabilities.WorkerUpdate])));

        await using (var seedDb = Database.CreateDbContext())
        {
            seedDb.Projects.Add(new Project
            {
                Name = "AgentAtrium",
                RepoPath = @"D:\dev\AgentAtrium",
                DefaultBranch = "dev",
                DefaultWorkerId = existing.Worker!.Id
            });
            await seedDb.SaveChangesAsync();
        }

        var audits = new PlatformMaintenanceAuditStore(factory);
        var commands = new WorkerCommandService(factory, clock, audits);
        var updates = new WorkerUpdateService(factory, commands, clock, identity);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(registry);
        services.AddSingleton(commands);
        services.AddSingleton(updates);
        services.AddSingleton<IPlatformBuildIdentity>(identity);
        services.AddSingleton<Microsoft.AspNetCore.Components.NavigationManager>(new StubNavigationManager());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await renderer.RenderAsync<Workers>(ParameterView.Empty);
        var html = renderer.GetHtml(component.ComponentId);

        Assert.Contains("Worker registry", html);
        Assert.Contains("data-testid=\"worker-card\"", html);
        Assert.Contains("erik-pc", html);
        Assert.Contains("Online", html);
        Assert.Contains("data-health=\"Online\"", html);
        Assert.Contains("data-build-commit=\"abc1234\"", html);
        Assert.Contains("data-expected-build-commit=\"abc1234\"", html);
        Assert.Contains("data-build-state=\"Current\"", html);
        Assert.Contains("data-stale-worker=\"false\"", html);
        Assert.Contains("Build current", html);
        Assert.Contains("build abc1234", html);
        Assert.Contains("data-testid=\"worker-update\"", html);
        Assert.Contains("data-testid=\"worker-health-badge\"", html);
        Assert.Contains("AgentAtrium", html);
        Assert.Contains("data-testid=\"worker-hardware\"", html);
        Assert.Contains("8 physical", html);
        Assert.Contains("data-testid=\"worker-capacity\"", html);
        Assert.Contains("recommended 12", html);
        Assert.Contains("effective 12", html);

        // The operator can lower the cap from the page; the rendered value must follow the
        // persisted effective capacity, not just the button handler.
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            component.Component.SetCapacityDraft(existing.Worker!.Id, "2");
            await component.Component.SaveCapacityOverrideAsync(existing.Worker.Id);
            await component.Component.SetParametersAsync(ParameterView.Empty);
        });
        var afterOverride = renderer.GetHtml(component.ComponentId);
        Assert.Contains("effective 2", afterOverride);
        Assert.Contains("override 2", afterOverride);

        // The platform queues the update from the page; the worker itself restarts and reports the
        // new commit on the next heartbeat.
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await component.Component.RequestUpdateAsync(existing.Worker.Id);
            await component.Component.SetParametersAsync(ParameterView.Empty);
        });
        var afterUpdate = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-testid=\"workers-message\"", afterUpdate);
        Assert.Contains("Update queued", afterUpdate);
        await using (var commandDb = Database.CreateDbContext())
        {
            var command = await commandDb.WorkerCommands.AsNoTracking()
                .SingleAsync(row => row.Kind == WorkerCommandKinds.WorkerUpdate);
            Assert.Equal(WorkerCommandStatus.Pending, command.Status);
        }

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

    [Fact]
    public async Task Page_RendersTheTypedStaleWorkerStateWhenTheBuildCommitDiffers()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(
            factory,
            clock,
            buildIdentity: new FixedBuildIdentity("new1234"));
        var created = await registry.CreateAsync("drifted-pc");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest("DRIFTED-PC", "Windows 11", "0.1.0", [], BuildCommit: "old9999")));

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

        Assert.Contains("data-build-state=\"Stale\"", html);
        Assert.Contains("data-stale-worker=\"true\"", html);
        Assert.Contains("data-expected-build-commit=\"new1234\"", html);
        Assert.Contains("Stale build", html);
        Assert.Contains("build old9999", html);
    }

    [Fact]
    public async Task Page_RendersAStaleWorkerWithTheAmberBadgeAndHeartbeatAge()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var created = await registry.CreateAsync("stale-pc");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(
                "STALE-PC",
                "Windows 11",
                "0.1.0",
                [],
                BuildCommit: "abc1234",
                HeartbeatSeconds: 30)));

        // 100 s is inside the 180 s online window but past the 90 s warning window.
        clock.UtcNow = clock.UtcNow.AddSeconds(100);

        var html = await RenderWorkersAsync(factory, registry, clock);

        Assert.Contains("data-health=\"Stale\"", html);
        Assert.Contains("data-stale=\"true\"", html);
        Assert.Contains("Stale · online", html);
        Assert.Contains("border-amber-300/30", html);
        Assert.Contains("data-heartbeat-age=\"100\"", html);
    }

    [Fact]
    public async Task Page_RendersCzechHealthAndHeartbeatAgeFromTheCatalog()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var created = await registry.CreateAsync("stale-pc");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(
                "STALE-PC",
                "Windows 11",
                "0.1.0",
                [],
                BuildCommit: "abc1234",
                HeartbeatSeconds: 30)));

        clock.UtcNow = clock.UtcNow.AddSeconds(100);

        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("cs");
        try
        {
            var html = await RenderWorkersAsync(factory, registry, clock);

            Assert.Contains("Zpožděný · online", html);
            Assert.Contains("před 2 min", html);
            Assert.DoesNotContain("Stale · online", html);
            Assert.DoesNotContain("1m ago", html);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public async Task Page_RendersAnOfflineWorkerWithTheRedBadge()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var created = await registry.CreateAsync("offline-pc");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest(
                "OFFLINE-PC",
                "Windows 11",
                "0.1.0",
                [],
                BuildCommit: "abc1234",
                HeartbeatSeconds: 30)));

        // Past the 180 s online window: the worker is offline, not merely stale.
        clock.UtcNow = clock.UtcNow.AddSeconds(200);

        var html = await RenderWorkersAsync(factory, registry, clock);

        Assert.Contains("data-health=\"Offline\"", html);
        Assert.Contains("data-stale=\"false\"", html);
        Assert.Contains(">Offline<", html);
        Assert.Contains("border-red-300/25", html);
        Assert.Contains("data-heartbeat-age=\"200\"", html);
    }

    private static async Task<string> RenderWorkersAsync(
        IDbContextFactory<AtriumDbContext> factory,
        WorkerRegistryService registry,
        TimeProvider clock)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(factory);
        services.AddSingleton(clock);
        services.AddSingleton(registry);
        services.AddSingleton<Microsoft.AspNetCore.Components.NavigationManager>(new StubNavigationManager());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await renderer.RenderAsync<Workers>(ParameterView.Empty);
        return renderer.GetHtml(component.ComponentId);
    }

    [Fact]
    public async Task Page_ShowsTheEnforcedDefaultForAWorkerWithoutAHardwareProfile()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var created = await registry.CreateAsync("unprobed-pc");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest("UNPROBED-PC", "Windows 11", "0.1.0", [])));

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

        Assert.Contains("unprobed-pc", html);
        Assert.Contains("no hardware profile yet", html);
        // The card must show the same conservative cap the queue and the pool use.
        Assert.Contains("effective " + WorkerHardwareCapacity.DefaultWithoutProfile, html);
        Assert.Contains(
            $"max=\"{WorkerHardwareCapacity.DefaultWithoutProfile}\"",
            html);
    }
}
