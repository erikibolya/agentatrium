using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The moved worker management and hiring mechanism controls on Administration / Atrium settings.
/// The page is the home for instance-wide controls: worker cards load and save through the real
/// rendered controls, and the hiring thresholds persist through the real form.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class AdminSettingsPageTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task AdminSettings_RendersMovedWorkersAndHiringControls_AndSavesBoth()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        var factory = Database.CreateFactory();
        var identity = new FixedBuildIdentity("abc1234");
        var registry = new WorkerRegistryService(factory, clock, buildIdentity: identity);
        var existing = await registry.CreateAsync("erik-pc");
        Assert.True(existing.Succeeded);

        await using var provider = CreateProvider(factory, clock, registry, isAdmin: true);
        await using var renderer = new ComponentTestRenderer(provider);
        var page = await renderer.RenderAsync<AdminSettings>(ParameterView.Empty);

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"admin-settings-page\"", html);
        Assert.Contains("Atrium settings", html);
        Assert.Contains("data-testid=\"admin-workers-section\"", html);
        Assert.Contains("data-testid=\"workers-panel\"", html);
        Assert.Contains("Worker registry", html);
        Assert.Contains("data-testid=\"worker-card\"", html);
        Assert.Contains("erik-pc", html);
        Assert.Contains("data-testid=\"admin-hiring-section\"", html);
        Assert.Contains("Hiring mechanism", html);
        Assert.Contains("data-testid=\"settings-metrics-form\"", html);
        Assert.Contains("data-testid=\"settings-metrics-save\"", html);
        Assert.Contains("data-testid=\"admin-users-link\"", html);
        Assert.Contains("href=\"/admin/users\"", html);
        Assert.NotNull(page.Component.WorkersPanel);

        // The moved worker capacity control saves through the rendered form and the persisted
        // value is rendered back on the page.
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "worker-capacity-override",
            "onchange",
            new ChangeEventArgs { Value = "2" }));
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "worker-capacity-form",
            "onsubmit",
            EventArgs.Empty));
        await page.Component.RefreshUiAsync();

        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.Workers.AsNoTracking().SingleAsync(row => row.Id == existing.Worker!.Id);
            Assert.Equal(2, stored.SessionCapacityOverride);
        }

        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("effective 2", html);
        Assert.Contains("override 2", html);

        // Creating another worker through the real form persists it and shows its one-time token.
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "worker-new-name",
            "onchange",
            new ChangeEventArgs { Value = "colleague-pc" }));
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "worker-create-form",
            "onsubmit",
            EventArgs.Empty));
        await page.Component.RefreshUiAsync();

        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("colleague-pc", html);
        Assert.Contains("data-testid=\"worker-token\"", html);
        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(2, await db.Workers.CountAsync());
        }

        // The hiring mechanism form saves the thresholds and renders the persisted values.
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            page.Component.MetricsDraft.MinCompletedTasks = 3;
            page.Component.MetricsDraft.LookbackDays = 10;
            page.Component.MetricsDraft.SustainedWindowDays = 2;
            page.Component.MetricsDraft.UtilizationThresholdPercent = 88;
            page.Component.MetricsDraft.QueueWaitThresholdMinutes = 12;
            page.Component.MetricsDraft.ExtraAgents = 2;
            page.Component.MetricsDraft.AgentCostPerPeriodUsd = 9.5m;
            page.Component.MetricsDraft.ValuePerCompletedTaskUsd = 3.25m;
        });
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "settings-metrics-form",
            "onsubmit",
            EventArgs.Empty));
        await page.Component.RefreshUiAsync();

        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"settings-metrics-message\"", html);
        Assert.Contains("Hiring thresholds saved.", html);
        Assert.Contains("value=\"3\"", html);
        Assert.Contains("value=\"88\"", html);

        await using (var db = Database.CreateDbContext())
        {
            var metrics = await db.MetricsSettings.AsNoTracking().SingleAsync();
            Assert.Equal(3, metrics.MinCompletedTasks);
            Assert.Equal(10, metrics.LookbackDays);
            Assert.Equal(2, metrics.SustainedWindowDays);
            Assert.Equal(88, metrics.UtilizationThresholdPercent);
            Assert.Equal(12, metrics.QueueWaitThresholdMinutes);
            Assert.Equal(2, metrics.ExtraAgents);
            Assert.Equal(9.5m, metrics.AgentCostPerPeriodUsd);
            Assert.Equal(3.25m, metrics.ValuePerCompletedTaskUsd);
        }
    }

    [Fact]
    public async Task AdminSettings_AsNonAdmin_RendersForbiddenStateWithoutInstanceData()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var created = await registry.CreateAsync("secret-worker");
        Assert.True(created.Succeeded);

        await using var provider = CreateProvider(factory, clock, registry, isAdmin: false);
        await using var renderer = new ComponentTestRenderer(provider);
        var page = await renderer.RenderAsync<AdminSettings>(ParameterView.Empty);

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"admin-settings-forbidden\"", html);
        Assert.DoesNotContain("data-testid=\"workers-panel\"", html);
        Assert.DoesNotContain("data-testid=\"settings-metrics-form\"", html);
        Assert.DoesNotContain("secret-worker", html);
        Assert.DoesNotContain("Hiring mechanism", html);
    }

    private static ServiceProvider CreateProvider(
        IDbContextFactory<AtriumDbContext> factory,
        TimeProvider clock,
        WorkerRegistryService registry,
        bool isAdmin)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(factory);
        services.AddSingleton(clock);
        services.AddSingleton(registry);
        services.AddSingleton(new MetricsSettingsStore(factory, clock));
        services.AddSingleton<IMetricsService>(provider =>
            new MetricsService(
                factory,
                provider.GetRequiredService<MetricsSettingsStore>(),
                provider.GetRequiredService<TimeProvider>(),
                new FixedAccess(isAdmin)));
        services.AddSingleton<IProjectAccess>(new FixedAccess(isAdmin));
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        services.AddSingleton<IJSRuntime>(new FakeJSRuntime());
        return services.BuildServiceProvider();
    }

    private sealed class FixedAccess(bool isAdmin) : IProjectAccess
    {
        public Task<ProjectAccessDecision> CheckAsync(
            Guid projectId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.Denied(ProjectAccessError.Forbidden, projectId));

        public Task<ProjectAccessDecision> CheckRunAsync(
            Guid runId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.Denied(ProjectAccessError.ProjectNotFound, Guid.Empty));

        public Task<ProjectAccessDecision> CheckAutonomySessionAsync(
            Guid sessionId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.Denied(ProjectAccessError.ProjectNotFound, Guid.Empty));

        public Task<bool> IsAdminAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(isAdmin);

        public Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(null);

        public Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<Guid>?>(new HashSet<Guid>());
    }
}
