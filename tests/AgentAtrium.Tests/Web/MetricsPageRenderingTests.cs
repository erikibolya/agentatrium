using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Metrics;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

public sealed class MetricsPageRenderingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid ProjectId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid ProgrammerId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid DesignerId = Guid.Parse("33333333-3333-4333-8333-333333333333");

    [Fact]
    public async Task MetricsPage_RendersTheRangeCardsRoleTableChartsAndNavigation()
    {
        var service = new StubMetricsService(Dashboard());
        var html = WebUtility.HtmlDecode(await RenderAsync(service));

        Assert.Contains("data-testid=\"nav-metrics\" aria-current=\"page\"", html);
        Assert.Contains("data-testid=\"metrics-range\"", html);
        Assert.Contains("2026-12-01 00:00 – 2026-12-02 00:00 (UTC)", html);
        Assert.Contains("data-testid=\"metrics-preset\"", html);
        Assert.Contains("data-testid=\"metrics-project\"", html);
        Assert.Contains("data-testid=\"metrics-role\"", html);
        Assert.Contains("data-testid=\"metrics-custom-from\"", html);
        Assert.Contains("data-testid=\"metrics-apply\"", html);

        Assert.Contains("data-testid=\"stat-created-value\"", html);
        Assert.Contains(">4<", html);
        Assert.Contains("data-testid=\"stat-completed-value\"", html);
        Assert.Contains("data-testid=\"stat-blocked-value\"", html);
        Assert.Contains("data-testid=\"stat-finished-rate-value\"", html);
        Assert.Contains("Finished success", html);
        Assert.Contains("data-testid=\"stat-avg-task-value\"", html);
        Assert.Contains("data-testid=\"stat-queue-wait-value\"", html);
        Assert.Contains("data-testid=\"stat-rejection-value\"", html);
        Assert.Contains("Review rejection", html);
        Assert.Contains("data-testid=\"stat-retry-value\"", html);
        Assert.Contains("Retry rate", html);
        Assert.Contains(">25%<", html);
        Assert.Contains("data-testid=\"stat-cost-value\"", html);
        Assert.Contains("$6.50", html);
        Assert.Contains("$2.17", html);

        Assert.Contains("data-testid=\"metrics-role-table\"", html);
        Assert.Contains("data-testid=\"metrics-role-row\"", html);
        Assert.Contains("data-role=\"Programmer\"", html);
        Assert.Contains("data-testid=\"metrics-utilization\"", html);
        Assert.Contains("16.7%", html);
        Assert.Contains("At capacity", html);
        Assert.Contains("At-capacity wait", html);
        Assert.Contains("data-testid=\"metrics-capacity-wait\"", html);
        Assert.Contains("12 m 00 s", html);
        Assert.Contains("Cost / done", html);
        Assert.Contains(">Idle<", html);

        foreach (var chart in new[] { "chart-completed", "chart-queue-depth", "chart-queue-wait", "chart-cost", "chart-utilization" })
        {
            Assert.Contains($"data-testid=\"{chart}\"", html);
            Assert.Contains("role=\"img\"", html);
            Assert.Contains("<table class=\"sr-only\">", html);
        }

        Assert.Contains("data-testid=\"chart-completed-bar-0\"", html);
        Assert.Contains("data-testid=\"chart-cost-point-0\"", html);
        Assert.Contains("aria-label=\"Queue depth over time chart", html);

        // A normal User gets no direct link into the admin-only Atrium settings page; the
        // top-right account menu is the only entry to administration.
        Assert.DoesNotContain("data-testid=\"metrics-hiring-thresholds-link\"", html);
        Assert.DoesNotContain("data-testid=\"metrics-edit-thresholds-link\"", html);
        Assert.DoesNotContain("href=\"/admin/settings", html);
    }

    [Fact]
    public async Task MetricsPage_AdminSeesHiringThresholdLinks_UserDoesNot()
    {
        var userHtml = WebUtility.HtmlDecode(await RenderAsync(new StubMetricsService(Dashboard())));
        Assert.DoesNotContain("data-testid=\"metrics-hiring-thresholds-link\"", userHtml);
        Assert.DoesNotContain("data-testid=\"metrics-edit-thresholds-link\"", userHtml);

        var adminHtml = WebUtility.HtmlDecode(await RenderAsync(new StubMetricsService(Dashboard()), isAdmin: true));
        Assert.Contains("data-testid=\"metrics-hiring-thresholds-link\"", adminHtml);
        Assert.Contains("data-testid=\"metrics-edit-thresholds-link\"", adminHtml);
        Assert.Contains("href=\"/admin/settings#metrics-thresholds\"", adminHtml);
    }

    [Fact]
    public async Task MetricsPage_QueueWaitGap_IsADrawnGapNotAZero()
    {
        var dashboard = Dashboard() with
        {
            QueueWaitTrend =
            [
                new MetricChartPoint("01 Dec", 15, "15 m 00 s"),
                new MetricChartPoint("02 Dec", 0, "No runs started", HasValue: false),
                new MetricChartPoint("03 Dec", 20, "20 m 00 s")
            ]
        };

        var html = WebUtility.HtmlDecode(await RenderAsync(new StubMetricsService(dashboard)));

        // The observed buckets keep their points and the line; the empty bucket is a gap with an
        // explicit label, never a zero point at the baseline.
        Assert.Contains("data-testid=\"chart-queue-wait-point-0\"", html);
        Assert.DoesNotContain("data-testid=\"chart-queue-wait-point-1\"", html);
        Assert.Contains("data-testid=\"chart-queue-wait-point-2\"", html);
        Assert.Contains("No runs started", html);
        Assert.DoesNotContain("data-testid=\"chart-queue-wait-zero\"", html);
    }

    [Fact]
    public async Task MetricsPage_ReadFailure_SaysTheLastSuccessfulReadIsShown()
    {
        var service = new FailingAfterFirstMetricsService(Dashboard());
        var (renderer, rendered) = await RenderForInteractionAsync(service);

        var first = WebUtility.HtmlDecode(renderer.GetHtml(rendered.ComponentId));
        Assert.Contains("data-testid=\"metrics-role-table\"", first);
        Assert.DoesNotContain("last successful read", first);

        // A later read fails; the component keeps the last good dashboard, so the message must say
        // that instead of claiming no numbers are shown.
        await renderer.DispatchEventAsync(
            rendered.ComponentId,
            "data-testid",
            "metrics-preset",
            "onchange",
            new ChangeEventArgs { Value = "ThisMonth" });

        var afterFailure = WebUtility.HtmlDecode(renderer.GetHtml(rendered.ComponentId));
        Assert.Contains("data-testid=\"metrics-error\"", afterFailure);
        Assert.Contains("last successful read is still shown", afterFailure);
        Assert.Contains("data-testid=\"metrics-role-table\"", afterFailure);
    }

    [Fact]
    public async Task MetricsPage_RendersHireAndNoHireCardsWithTheRightLinks()
    {
        var html = WebUtility.HtmlDecode(await RenderAsync(new StubMetricsService(Dashboard())));

        Assert.Equal(3, Count(html, "data-testid=\"hiring-card\""));
        Assert.Contains("data-outcome=\"Hire\"", html);
        Assert.Contains("data-outcome=\"NoHire\"", html);
        Assert.Contains("data-outcome=\"NotEnoughData\"", html);
        Assert.Contains("Hire recommended", html);
        Assert.Contains("No hire needed", html);
        Assert.Contains("Not enough data", html);
        Assert.Contains("Hire 1 more Programmer agent(s)", html);
        Assert.Contains("data-testid=\"hiring-throughput\"", html);
        Assert.Contains("data-testid=\"hiring-drain\"", html);
        Assert.Contains("data-testid=\"hiring-cost\"", html);
        Assert.Contains("data-testid=\"hiring-breakeven\"", html);
        Assert.Contains("Assumptions and limitations", html);
        Assert.Contains("linear capacity scaling", html);

        Assert.Equal(1, Count(html, "data-testid=\"hiring-link\""));
        Assert.Contains($"/settings/{ProjectId}?hireRole={ProgrammerId}", html);
        Assert.Contains("data-testid=\"hiring-no-action\"", html);
        Assert.Contains("does not prompt hiring without sustained overload", html);
    }

    [Fact]
    public async Task MetricsPage_EmptyProject_ShowsTheHonestEmptyStateAndZeroCards()
    {
        var dashboard = Dashboard() with
        {
            Summary = new MetricStatSummary(0, 0, 0, 0, 0, 0, 0m, null, null, null, null, null, null, null, null, null, null),
            Roles = [],
            Hiring = [],
            CompletedTrend = [],
            QueueDepthTrend = [],
            QueueWaitTrend = [],
            CostTrend = [],
            UtilizationByRole = [],
            EmptyReason = "No work has been recorded for this project yet."
        };

        var html = WebUtility.HtmlDecode(await RenderAsync(new StubMetricsService(dashboard)));

        Assert.Contains("data-testid=\"metrics-empty\"", html);
        Assert.Contains("No work has been recorded for this project yet.", html);
        Assert.Contains("data-testid=\"metrics-roles-empty\"", html);
        Assert.Contains("data-testid=\"hiring-empty\"", html);
        Assert.Contains("data-testid=\"chart-completed-empty\"", html);
        Assert.Contains("data-testid=\"stat-created-value\"", html);
        Assert.Contains(">0<", html);
    }

    [Fact]
    public async Task MetricsPage_ChangingThePresetAndProject_ReReadsWithTheSelectedFilters()
    {
        var service = new StubMetricsService(Dashboard());
        var (renderer, rendered) = await RenderForInteractionAsync(service);

        await renderer.DispatchEventAsync(
            rendered.ComponentId,
            "data-testid",
            "metrics-preset",
            "onchange",
            new ChangeEventArgs { Value = "ThisMonth" });

        Assert.Equal(MetricsPeriodPreset.ThisMonth, service.Queries[^1].Preset);

        await renderer.DispatchEventAsync(
            rendered.ComponentId,
            "data-testid",
            "metrics-project",
            "onchange",
            new ChangeEventArgs { Value = ProjectId.ToString() });

        Assert.Equal(ProjectId, service.Queries[^1].ProjectId);
        Assert.Equal(MetricsPeriodPreset.ThisMonth, service.Queries[^1].Preset);
    }

    [Fact]
    public async Task MetricsPage_ChoosingARole_RescopesTheFailureCardsToThatRole()
    {
        var allRoles = Dashboard() with
        {
            Summary = Dashboard().Summary with { Blocked = 2, Cancelled = 3 }
        };
        var programmerOnly = Dashboard() with
        {
            Summary = Dashboard().Summary with { Created = 2, Completed = 2, Blocked = 1, Cancelled = 0 },
            Roles = [Assert.Single(Dashboard().Roles, role => role.RoleId == ProgrammerId)],
            Hiring = [Assert.Single(Dashboard().Hiring, hire => hire.RoleId == ProgrammerId)]
        };
        var service = new RoleAwareMetricsService(allRoles, programmerOnly, ProgrammerId);
        var (renderer, rendered) = await RenderForInteractionAsync(service);

        var before = WebUtility.HtmlDecode(renderer.GetHtml(rendered.ComponentId));
        Assert.Equal("3", StatValue(before, "cancelled"));
        Assert.Equal("2", StatValue(before, "blocked"));

        await renderer.DispatchEventAsync(
            rendered.ComponentId,
            "data-testid",
            "metrics-role",
            "onchange",
            new ChangeEventArgs { Value = ProgrammerId.ToString() });

        Assert.Equal(ProgrammerId, service.Queries[^1].RoleId);

        // The Programmer selection must not inherit the other role's cancelled task or its extra
        // blocked task: the cards render the role-scoped summary the service returned.
        var after = WebUtility.HtmlDecode(renderer.GetHtml(rendered.ComponentId));
        Assert.Equal("0", StatValue(after, "cancelled"));
        Assert.Equal("1", StatValue(after, "blocked"));
        Assert.Equal("2", StatValue(after, "completed"));
        Assert.DoesNotContain("data-role=\"Designer\"", after);
    }

    [Fact]
    public async Task MetricsPage_CustomRangeApply_SendsBothDates()
    {
        var service = new StubMetricsService(Dashboard());
        var (renderer, rendered) = await RenderForInteractionAsync(service);

        await renderer.DispatchEventAsync(
            rendered.ComponentId,
            "data-testid",
            "metrics-preset",
            "onchange",
            new ChangeEventArgs { Value = "Custom" });
        await renderer.DispatchEventAsync(
            rendered.ComponentId,
            "data-testid",
            "metrics-custom-from",
            "onchange",
            new ChangeEventArgs { Value = "2026-11-01" });
        await renderer.DispatchEventAsync(
            rendered.ComponentId,
            "data-testid",
            "metrics-custom-to",
            "onchange",
            new ChangeEventArgs { Value = "2026-11-07" });
        await renderer.DispatchEventAsync(
            rendered.ComponentId,
            "data-testid",
            "metrics-filter-form",
            "onsubmit",
            EventArgs.Empty);

        var query = service.Queries[^1];
        Assert.Equal(new DateOnly(2026, 11, 1), query.CustomFrom);
        Assert.Equal(new DateOnly(2026, 11, 7), query.CustomTo);
    }

    private static MetricsDashboard Dashboard()
    {
        var range = MetricsPeriodResolver.Resolve(
            MetricsPeriodPreset.Custom,
            "UTC",
            Now,
            new DateOnly(2026, 12, 1),
            new DateOnly(2026, 12, 1));

        var hire = HiringRecommendationCalculator.Evaluate(
            new RoleHiringEvidence(
                ProgrammerId,
                "Programmer",
                1,
                30,
                45,
                20,
                96,
                TimeSpan.FromMinutes(55),
                TimeSpan.FromMinutes(120),
                9,
                28,
                1.25m,
                37.5m,
                TimeSpan.FromDays(28),
                TimeSpan.FromDays(1),
                8m,
                100m,
                10m,
                TimeSpan.FromMinutes(55),
                6),
            HiringThresholds.Default with { AgentCostPerPeriodUsd = 10m, ValuePerCompletedTaskUsd = 5m });
        var noHire = HiringRecommendationCalculator.Evaluate(
            new RoleHiringEvidence(
                DesignerId,
                "Designer",
                2,
                40,
                50,
                2,
                42,
                TimeSpan.FromMinutes(4),
                TimeSpan.FromMinutes(9),
                1,
                28,
                0.5m,
                20m,
                TimeSpan.FromDays(28),
                TimeSpan.FromDays(1),
                2m,
                100m,
                10m),
            HiringThresholds.Default);
        var notEnough = HiringRecommendationCalculator.Evaluate(
            RoleHiringEvidenceFor("Reviewer", Guid.Parse("44444444-4444-4444-8444-444444444444")),
            HiringThresholds.Default);

        var summary = new MetricStatSummary(
            Created: 4,
            Completed: 3,
            Blocked: 1,
            Cancelled: 0,
            ReviewerApproved: 2,
            Runs: 5,
            TotalCost: 6.5m,
            CostPerCompletedTask: 2.166m,
            CompletionRatePercent: 75,
            FinishedSuccessRatePercent: 75,
            AverageTaskDuration: TimeSpan.FromHours(2),
            MedianTaskDuration: TimeSpan.FromHours(1.5),
            AverageAgentWorkDuration: TimeSpan.FromMinutes(40),
            AverageQueueWait: TimeSpan.FromMinutes(15),
            MaxQueueWait: TimeSpan.FromMinutes(40),
            AverageRunDuration: TimeSpan.FromMinutes(25),
            ReviewRejectionRatePercent: 20,
            RetryRatePercent: 25);

        var role = new MetricRoleRow(
            ProgrammerId,
            "Programmer",
            1,
            2,
            1,
            TimeSpan.FromMinutes(15),
            TimeSpan.FromMinutes(40),
            TimeSpan.FromHours(2),
            TimeSpan.FromHours(10),
            16.7,
            3,
            5,
            6.5m,
            2.166m,
            TimeSpan.FromMinutes(25),
            TimeSpan.FromMinutes(12));

        return new MetricsDashboard(
            ProjectId,
            "Atrium",
            "UTC",
            range,
            new MetricsFilterOptions(
                [new MetricsProjectOption(ProjectId, "Atrium")],
                [new MetricsRoleOption(ProgrammerId, "Programmer"), new MetricsRoleOption(DesignerId, "Designer")]),
            new MetricsQuery(ProjectId, Preset: MetricsPeriodPreset.Custom, CustomFrom: new DateOnly(2026, 12, 1), CustomTo: new DateOnly(2026, 12, 1), TimeZoneId: "UTC"),
            summary,
            [role],
            [
                new MetricChartPoint("01 Dec", 2, "2"),
                new MetricChartPoint("02 Dec", 1, "1")
            ],
            [
                new MetricChartPoint("01 Dec", 4, "4"),
                new MetricChartPoint("02 Dec", 2, "2")
            ],
            [
                new MetricChartPoint("01 Dec", 15, "15 m 00 s"),
                new MetricChartPoint("02 Dec", 20, "20 m 00 s")
            ],
            [
                new MetricChartPoint("01 Dec", 3.25, "$3.25"),
                new MetricChartPoint("02 Dec", 3.25, "$3.25")
            ],
            [new MetricChartPoint("Programmer", 16.7, "16.7%")],
            [hire, noHire, notEnough],
            HiringThresholds.Default,
            null,
            ["Task duration is CompletedAt minus CreatedAt.", "Utilization clips run time to the selected range."])
        {
            BucketLabel = "day"
        };
    }

    private static RoleHiringEvidence RoleHiringEvidenceFor(string role, Guid roleId) =>
        new(
            roleId,
            role,
            1,
            2,
            2,
            0,
            10,
            TimeSpan.FromMinutes(2),
            TimeSpan.FromMinutes(4),
            0,
            28,
            0.5m,
            1m,
            TimeSpan.FromDays(28),
            TimeSpan.FromDays(1),
            0.5m,
            100m,
            10m);

    private static int Count(string html, string value) => html.Split(value, StringSplitOptions.None).Length - 1;

    private static string StatValue(string html, string key)
    {
        var marker = $"data-testid=\"stat-{key}-value\"";
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"stat-{key}-value was not rendered");
        var open = html.IndexOf('>', start);
        var close = html.IndexOf('<', open);
        return html[(open + 1)..close].Trim();
    }

    private static async Task<string> RenderAsync(IMetricsService service, bool isAdmin = false)
    {
        await using var provider = BuildServices(service, isAdmin);
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<MetricsPage>(ParameterView.Empty);
            return output.ToHtmlString();
        });
    }

    private static async Task<(ComponentTestRenderer Renderer, RenderedComponent<MetricsPage> Rendered)> RenderForInteractionAsync(IMetricsService service)
    {
        var renderer = new ComponentTestRenderer(BuildServices(service));
        var rendered = await renderer.RenderAsync<MetricsPage>(ParameterView.Empty);
        return (renderer, rendered);
    }

    private static ServiceProvider BuildServices(IMetricsService metrics, bool isAdmin = false)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(metrics);
        services.AddSingleton<IProjectAccess>(new FixedAccess(isAdmin));
        services.AddSingleton<IJSRuntime>(new FixedTimeZoneJs());
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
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

    private sealed class FixedTimeZoneJs : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args)
        {
            if (identifier == "atriumTimeZone" && typeof(TValue) == typeof(string))
            {
                return ValueTask.FromResult((TValue)(object)"UTC");
            }

            return ValueTask.FromResult(default(TValue)!);
        }
    }

    private sealed class FailingAfterFirstMetricsService(MetricsDashboard dashboard) : IMetricsService
    {
        private int _reads;

        public Task<MetricsDashboard?> GetAsync(MetricsQuery query, CancellationToken cancellationToken = default)
        {
            _reads++;
            return _reads == 1
                ? Task.FromResult<MetricsDashboard?>(dashboard)
                : Task.FromException<MetricsDashboard?>(new InvalidOperationException("database unavailable"));
        }

        public Task<MetricsSettings> GetSettingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(MetricsSettings.Defaults());

        public Task<MetricsSettingsResult> SaveSettingsAsync(
            MetricsSettingsUpdate update,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new MetricsSettingsResult(MetricsSettings.Defaults(), null));
    }

    private sealed class RoleAwareMetricsService(
        MetricsDashboard allRoles,
        MetricsDashboard roleScoped,
        Guid scopedRoleId) : IMetricsService
    {
        public List<MetricsQuery> Queries { get; } = [];

        public Task<MetricsDashboard?> GetAsync(MetricsQuery query, CancellationToken cancellationToken = default)
        {
            Queries.Add(query);
            return Task.FromResult<MetricsDashboard?>(
                query.RoleId == scopedRoleId ? roleScoped : allRoles);
        }

        public Task<MetricsSettings> GetSettingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(MetricsSettings.Defaults());

        public Task<MetricsSettingsResult> SaveSettingsAsync(
            MetricsSettingsUpdate update,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new MetricsSettingsResult(MetricsSettings.Defaults(), null));
    }

    private sealed class StubMetricsService(MetricsDashboard dashboard) : IMetricsService
    {
        public List<MetricsQuery> Queries { get; } = [];

        public Task<MetricsDashboard?> GetAsync(MetricsQuery query, CancellationToken cancellationToken = default)
        {
            Queries.Add(query);
            return Task.FromResult<MetricsDashboard?>(dashboard);
        }

        public Task<MetricsSettings> GetSettingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(MetricsSettings.Defaults());

        public Task<MetricsSettingsResult> SaveSettingsAsync(
            MetricsSettingsUpdate update,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new MetricsSettingsResult(MetricsSettings.Defaults(), null));
    }
}
