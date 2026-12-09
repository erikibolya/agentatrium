using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Metrics;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class MetricsServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task GetAsync_CountsThroughputAndDurationsFromPersistedRows()
    {
        var (project, _) = await SeedMetricsAsync();
        var service = CreateService();

        var dashboard = await service.GetAsync(new MetricsQuery(
            project.Id,
            Preset: MetricsPeriodPreset.Today,
            TimeZoneId: "UTC"));

        Assert.NotNull(dashboard);
        Assert.Equal(6, dashboard.Summary.Created);
        Assert.Equal(2, dashboard.Summary.Completed);
        Assert.Equal(1, dashboard.Summary.Blocked);
        Assert.Equal(1, dashboard.Summary.Cancelled);
        Assert.Equal(1, dashboard.Summary.ReviewerApproved);
        Assert.Equal(5, dashboard.Summary.Runs);
        Assert.Equal(2.50m, dashboard.Summary.TotalCost);
        Assert.Equal(1.25m, dashboard.Summary.CostPerCompletedTask);
        Assert.Equal(33.3333d, dashboard.Summary.CompletionRatePercent!.Value, 3);
        Assert.Equal(50d, dashboard.Summary.FinishedSuccessRatePercent!.Value, 3);
        Assert.Equal(TimeSpan.FromHours(1), dashboard.Summary.AverageTaskDuration);
        Assert.Equal(TimeSpan.FromHours(1), dashboard.Summary.MedianTaskDuration);
        Assert.Equal(TimeSpan.FromMinutes(30), dashboard.Summary.AverageAgentWorkDuration);
        Assert.Equal(TimeSpan.FromMinutes(23), dashboard.Summary.AverageQueueWait);
        Assert.Equal(TimeSpan.FromMinutes(60), dashboard.Summary.MaxQueueWait);
        Assert.Equal(TimeSpan.FromMinutes(16), dashboard.Summary.AverageRunDuration);
        Assert.Equal(50d, dashboard.Summary.ReviewRejectionRatePercent);
        Assert.Equal(20d, dashboard.Summary.RetryRatePercent);
        Assert.Contains("CompletedAt minus CreatedAt", string.Join(" ", dashboard.Notes));
    }

    [Fact]
    public async Task GetAsync_WithRoleFilter_ScopesBlockedAndCancelledCountsToThatRole()
    {
        var (project, seed) = await SeedMetricsAsync();
        var service = CreateService();

        // The seed has a Programmer task that transitioned to Blocked and a Designer task that
        // transitioned to Cancelled on the same day. A role filter must not show the other role's
        // failure.
        var programmer = await service.GetAsync(new MetricsQuery(
            project.Id,
            RoleId: seed.Programmer.Id,
            Preset: MetricsPeriodPreset.Today,
            TimeZoneId: "UTC"));
        var designer = await service.GetAsync(new MetricsQuery(
            project.Id,
            RoleId: seed.Designer.Id,
            Preset: MetricsPeriodPreset.Today,
            TimeZoneId: "UTC"));

        Assert.NotNull(programmer);
        Assert.Equal(4, programmer.Summary.Created);
        Assert.Equal(2, programmer.Summary.Completed);
        Assert.Equal(1, programmer.Summary.Blocked);
        Assert.Equal(0, programmer.Summary.Cancelled);
        Assert.Equal(seed.Programmer.Id, Assert.Single(programmer.Roles).RoleId);
        Assert.Equal(seed.Programmer.Id, Assert.Single(programmer.Hiring).RoleId);

        Assert.NotNull(designer);
        Assert.Equal(2, designer.Summary.Created);
        Assert.Equal(0, designer.Summary.Completed);
        Assert.Equal(0, designer.Summary.Blocked);
        Assert.Equal(1, designer.Summary.Cancelled);
        Assert.Equal(seed.Designer.Id, Assert.Single(designer.Roles).RoleId);
        Assert.Equal(seed.Designer.Id, Assert.Single(designer.Hiring).RoleId);
    }

    [Fact]
    public async Task GetAsync_CountsBlockedAndCancelledOnlyInsideTheSelectedRange()
    {
        var (project, seed) = await SeedMetricsAsync();
        var blockedEarlier = new TaskItem
        {
            ProjectId = project.Id,
            RoleId = seed.Programmer.Id,
            Title = "blocked-earlier",
            Description = "test",
            AcceptanceCriteria = "test",
            Status = WorkItemStatus.Blocked,
            CreatedAt = Now.AddDays(-3).AddHours(-2),
            AvailableAt = Now.AddDays(-3).AddHours(-2),
            Attempts = 1,
            AgentAttempts = 1,
            MaxAttempts = 3
        };
        var cancelledEarlier = new TaskItem
        {
            ProjectId = project.Id,
            RoleId = seed.Designer.Id,
            Title = "cancelled-earlier",
            Description = "test",
            AcceptanceCriteria = "test",
            Status = WorkItemStatus.Cancelled,
            CreatedAt = Now.AddDays(-3).AddHours(-2),
            AvailableAt = Now.AddDays(-3).AddHours(-2),
            Attempts = 1,
            AgentAttempts = 1,
            MaxAttempts = 3
        };

        await using (var db = Database.CreateDbContext())
        {
            var programmerAgent = await db.Agents.SingleAsync(agent => agent.ProjectId == project.Id && agent.RoleId == seed.Programmer.Id);
            var designerAgent = await db.Agents.SingleAsync(agent => agent.ProjectId == project.Id && agent.RoleId == seed.Designer.Id);
            var blockedRun = new Run
            {
                TaskId = blockedEarlier.Id,
                AgentInstanceId = programmerAgent.Id,
                Status = RunStatus.Failed,
                Attempt = 1,
                StartedAt = Now.AddDays(-3).AddHours(-2),
                EndedAt = Now.AddDays(-3).AddHours(-1).AddMinutes(-50),
                CostUsd = 0.10m,
                FailureReason = "VerifyFailed"
            };
            var cancelledRun = new Run
            {
                TaskId = cancelledEarlier.Id,
                AgentInstanceId = designerAgent.Id,
                Status = RunStatus.Cancelled,
                Attempt = 1,
                StartedAt = Now.AddDays(-3).AddHours(-2),
                EndedAt = Now.AddDays(-3).AddHours(-1).AddMinutes(-50),
                CostUsd = 0.10m
            };

            db.AddRange(blockedEarlier, cancelledEarlier, blockedRun, cancelledRun);
            await db.SaveChangesAsync();

            db.RunEvents.AddRange(
                NewEvent(blockedRun, blockedEarlier, "Running", "Blocked", "MaxAttempts", Now.AddDays(-3).AddHours(-1).AddMinutes(-50)),
                NewEvent(cancelledRun, cancelledEarlier, "Ready", "Cancelled", null, Now.AddDays(-3).AddHours(-1).AddMinutes(-45)));
            await db.SaveChangesAsync();
        }

        var service = CreateService();
        var today = await service.GetAsync(new MetricsQuery(
            project.Id,
            Preset: MetricsPeriodPreset.Today,
            TimeZoneId: "UTC"));
        var earlier = await service.GetAsync(new MetricsQuery(
            project.Id,
            Preset: MetricsPeriodPreset.Custom,
            CustomFrom: new DateOnly(2026, 12, 3),
            CustomTo: new DateOnly(2026, 12, 3),
            TimeZoneId: "UTC"));

        Assert.NotNull(today);
        Assert.Equal(1, today.Summary.Blocked);
        Assert.Equal(1, today.Summary.Cancelled);

        Assert.NotNull(earlier);
        Assert.Equal(1, earlier.Summary.Blocked);
        Assert.Equal(1, earlier.Summary.Cancelled);
        Assert.Equal(0, earlier.Summary.Completed);
        Assert.Equal(2, earlier.Summary.Created);
    }

    [Fact]
    public async Task GetAsync_ResolvesTodayWeekMonthAndCustomInTheUsersTimeZone()
    {
        var (project, _) = await SeedMetricsAsync();
        var service = CreateService();

        var today = await service.GetAsync(new MetricsQuery(project.Id, Preset: MetricsPeriodPreset.Today, TimeZoneId: "UTC"));
        var week = await service.GetAsync(new MetricsQuery(project.Id, Preset: MetricsPeriodPreset.ThisWeek, TimeZoneId: "UTC"));
        var month = await service.GetAsync(new MetricsQuery(project.Id, Preset: MetricsPeriodPreset.ThisMonth, TimeZoneId: "UTC"));
        var custom = await service.GetAsync(new MetricsQuery(
            project.Id,
            Preset: MetricsPeriodPreset.Custom,
            CustomFrom: new DateOnly(2026, 12, 5),
            CustomTo: new DateOnly(2026, 12, 5),
            TimeZoneId: "UTC"));

        Assert.Equal(2, today!.Summary.Completed);
        Assert.Equal(3, week!.Summary.Completed);
        Assert.Equal(3, month!.Summary.Completed);
        Assert.Equal(1, custom!.Summary.Completed);
        Assert.Equal(0, custom.Summary.Created);
        Assert.Equal(new DateOnly(2026, 12, 5), custom.Range.LocalStartDate);
        Assert.Equal(new DateOnly(2026, 12, 6), custom.Range.LocalEndDate);
    }

    [Fact]
    public async Task GetAsync_SeparatesAgentWorkFromQueueWaitAndReportsRoleUtilization()
    {
        var (project, _) = await SeedMetricsAsync();
        var dashboard = await CreateService().GetAsync(new MetricsQuery(
            project.Id,
            Preset: MetricsPeriodPreset.Today,
            TimeZoneId: "UTC"));

        Assert.NotNull(dashboard);
        var programmer = Assert.Single(dashboard.Roles, role => role.RoleName == "Programmer");
        Assert.Equal(1, programmer.AgentCount);
        Assert.Equal(1, programmer.QueueDepth);
        Assert.Equal(2, programmer.Completed);
        Assert.Equal(4, programmer.Runs);
        Assert.Equal(TimeSpan.FromMinutes(70), programmer.BusyTime);
        Assert.Equal(TimeSpan.FromMinutes(13.75), programmer.AverageQueueWait);
        Assert.Equal(TimeSpan.FromMinutes(30), programmer.MaxQueueWait);
        // Today is measured only through "now" (12:00), so the capacity denominator is 12 h,
        // not the full future day. The runs are sequential, so no wait was capacity-caused.
        Assert.Equal(70d / 720d * 100d, programmer.UtilizationPercent!.Value, 3);
        Assert.Equal(TimeSpan.Zero, programmer.AverageCapacityWait);
        Assert.Equal(0, programmer.CapacityWaitCount);
        Assert.Equal(2.25m, programmer.Cost);

        var designer = Assert.Single(dashboard.Roles, role => role.RoleName == "Designer");
        Assert.Equal(1, designer.QueueDepth);
        Assert.Equal(1, designer.Runs);
        Assert.Equal(TimeSpan.FromMinutes(60), designer.AverageQueueWait);
        Assert.Equal(10d / 720d * 100d, designer.UtilizationPercent!.Value, 3);
        // The designer has runs but no completed task, so cost per completion is undefined.
        Assert.Null(designer.CostPerCompletedTask);

        Assert.Single(dashboard.QueueDepthTrend);
        Assert.Equal(2, dashboard.QueueDepthTrend[0].Value);
        Assert.Contains(dashboard.CompletedTrend, point => point.Value == 2);
        Assert.Contains(dashboard.CostTrend, point => point.Value == 2.5d);
    }

    [Fact]
    public async Task GetAsync_QueueWaitTrendUsesGapsForBucketsWithoutRuns()
    {
        var (project, _) = await SeedMetricsAsync();
        var month = await CreateService().GetAsync(new MetricsQuery(
            project.Id,
            Preset: MetricsPeriodPreset.ThisMonth,
            TimeZoneId: "UTC"));

        Assert.NotNull(month);
        // Runs started on 05 and 06 December only. The earlier buckets have no run start, so the
        // average wait is undefined and must be a gap rather than a plotted zero.
        Assert.Equal(6, month.QueueWaitTrend.Count);
        var gap = Assert.Single(month.QueueWaitTrend, point => point.Label == "03 Dec");
        Assert.False(gap.HasValue);
        Assert.Equal("No runs started", gap.Display);
        Assert.Contains(month.QueueWaitTrend, point => point.Label == "05 Dec" && point.HasValue);
        Assert.Contains(month.QueueWaitTrend, point => point.Label == "06 Dec" && point.HasValue);
        // Completed counts are genuinely zero in an empty bucket, so they stay real zero points.
        Assert.All(month.CompletedTrend, point => Assert.True(point.HasValue));
    }

    [Fact]
    public async Task GetAsync_WithSustainedCapacityWait_RecommendsAHireWithBenefitAndBreakEven()
    {
        var project = await SeedOverloadedProgrammerAsync();

        var dashboard = await CreateService().GetAsync(new MetricsQuery(
            project.Id,
            Preset: MetricsPeriodPreset.Today,
            TimeZoneId: "UTC"));

        Assert.NotNull(dashboard);
        var programmer = Assert.Single(dashboard.Hiring, hire => hire.RoleName == "Programmer");
        Assert.Equal(HiringOutcome.Hire, programmer.Outcome);
        Assert.True(programmer.CanHire);
        Assert.Contains("Hire 1 more Programmer", programmer.Headline);
        Assert.True(programmer.ProjectedThroughputPerPeriod > programmer.CurrentThroughputPerPeriod);
        Assert.True(programmer.ExtraVariableCostPerPeriod > 0m);
        Assert.Equal(10m, programmer.ExtraFixedCostPerPeriod);
        Assert.True(programmer.ExtraCostPerPeriod > 0m);
        Assert.True(programmer.BreakEvenConfigured);
        Assert.NotNull(programmer.BreakEvenExtraTasksPerPeriod);
        Assert.True(programmer.BreakEvenReached);
        Assert.Contains("covered by the projected gain", programmer.BreakEvenLabel);
        Assert.Equal("Medium", programmer.Confidence);

        var role = Assert.Single(dashboard.Roles, row => row.RoleName == "Programmer");
        Assert.Equal(TimeSpan.FromMinutes(40), role.AverageCapacityWait);
        Assert.Equal(2, role.CapacityWaitCount);
        Assert.Equal(TimeSpan.FromMinutes(70), role.AverageQueueWait);
        Assert.True(role.UtilizationPercent < 100);
    }

    [Fact]
    public async Task GetAsync_WithDefaultSevenDaySustainedWindow_RecommendsAHireFromPersistedEvidence()
    {
        var project = await SeedSustainedWeekOverloadAsync();

        var dashboard = await CreateService().GetAsync(new MetricsQuery(
            project.Id,
            Preset: MetricsPeriodPreset.ThisMonth,
            TimeZoneId: "UTC"));

        Assert.NotNull(dashboard);
        var programmer = Assert.Single(dashboard.Hiring, hire => hire.RoleName == "Programmer");
        // Seven distinct overloaded days against the default seven-day sustained window, using
        // only persisted tasks, runs and agent rows — not a one-day shortcut.
        Assert.Equal(HiringOutcome.Hire, programmer.Outcome);
        Assert.Equal(7, programmer.OverloadedDays);
        Assert.Equal(7, programmer.SustainedWindowDays);
        Assert.Contains("Hire 1 more Programmer", programmer.Headline);
        Assert.True(programmer.CanHire);
        Assert.True(programmer.ProjectedThroughputPerPeriod > programmer.CurrentThroughputPerPeriod);
        Assert.True(programmer.ExtraVariableCostPerPeriod > 0m);
        Assert.Equal(10m, programmer.ExtraFixedCostPerPeriod);
        Assert.True(programmer.BreakEvenConfigured);
        Assert.True(programmer.BreakEvenReached);
        Assert.Equal("Medium", programmer.Confidence);
        Assert.Null(dashboard.EmptyReason);
    }

    [Fact]
    public async Task GetAsync_WithOnlyRetryBackoffWait_SaysNoHireNeeded()
    {
        var project = await SeedOverloadedProgrammerAsync(sequential: true);

        var dashboard = await CreateService().GetAsync(new MetricsQuery(
            project.Id,
            Preset: MetricsPeriodPreset.Today,
            TimeZoneId: "UTC"));

        Assert.NotNull(dashboard);
        var programmer = Assert.Single(dashboard.Hiring, hire => hire.RoleName == "Programmer");
        // The tasks waited a long time between attempts, but the single agent was never busy
        // when they wanted to start. That is not capacity evidence.
        Assert.Equal(HiringOutcome.NoHire, programmer.Outcome);
        Assert.Equal("No hire needed", programmer.Headline);
        Assert.Contains("average capacity wait is 0 min", programmer.Explanation);
        Assert.Contains("Retry backoff is excluded", programmer.Explanation);

        var role = Assert.Single(dashboard.Roles, row => row.RoleName == "Programmer");
        Assert.True(role.AverageQueueWait >= TimeSpan.FromMinutes(20));
        Assert.Equal(TimeSpan.Zero, role.AverageCapacityWait);
        Assert.Equal(0, role.CapacityWaitCount);
    }

    [Fact]
    public async Task GetAsync_OpenRunIsCountedToNowNotToTheFutureEndOfThePreset()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = $"metrics-open-run-{suffix}",
            RepoPath = "/tmp/agentatrium-metrics",
            DefaultBranch = "dev",
            BudgetUsd = 25m,
            CreatedAt = Now.AddDays(-30)
        };
        var role = new Role
        {
            Name = "Programmer",
            AgentName = $"programmer-{suffix}",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Milo",
            Initials = "MI",
            Color = "#a3e635",
            DeskIndex = 0
        };
        var task = NewTask("open-run", role, WorkItemStatus.Running, Now.AddHours(-2));
        task.Project = project;
        var openRun = new Run
        {
            Task = task,
            Agent = agent,
            Status = RunStatus.Running,
            Attempt = 1,
            StartedAt = Now.AddHours(-1),
            EndedAt = null,
            CostUsd = 0.25m
        };

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, role, agent, task, openRun);
            await db.SaveChangesAsync();
        }

        var dashboard = await CreateService().GetAsync(new MetricsQuery(
            project.Id,
            Preset: MetricsPeriodPreset.Today,
            TimeZoneId: "UTC"));

        Assert.NotNull(dashboard);
        var row = Assert.Single(dashboard.Roles, roleRow => roleRow.RoleName == "Programmer");

        // Today's range ends at midnight, but the run has only been open for one hour. Counting
        // it to the future end would show 12 busy hours and understate idle capacity.
        Assert.Equal(TimeSpan.FromHours(1), row.BusyTime);
        Assert.Equal(TimeSpan.FromHours(11), row.IdleTime);
        Assert.Equal(1d / 12d * 100d, row.UtilizationPercent!.Value, 3);
    }

    [Fact]
    public async Task GetAsync_DoesNotPlotQueueDepthForBucketsThatHaveNotStarted()
    {
        var (project, _) = await SeedMetricsAsync();
        var service = CreateService();

        var month = await service.GetAsync(new MetricsQuery(
            project.Id,
            Preset: MetricsPeriodPreset.ThisMonth,
            TimeZoneId: "UTC"));
        var future = await service.GetAsync(new MetricsQuery(
            project.Id,
            Preset: MetricsPeriodPreset.Custom,
            CustomFrom: new DateOnly(2026, 12, 10),
            CustomTo: new DateOnly(2026, 12, 12),
            TimeZoneId: "UTC"));

        Assert.NotNull(month);
        // 1–6 December have started; 7–31 December have not and must not repeat today's queue.
        Assert.Equal(6, month.QueueDepthTrend.Count);
        Assert.Equal("06 Dec", month.QueueDepthTrend[^1].Label);
        Assert.DoesNotContain(month.QueueDepthTrend, point => point.Label == "07 Dec");

        Assert.NotNull(future);
        Assert.Empty(future.QueueDepthTrend);
        Assert.Empty(future.CompletedTrend);
        Assert.Empty(future.CostTrend);
    }

    [Fact]
    public async Task GetAsync_WithEnoughSampleButNoOverload_SaysNoHireNeeded()
    {
        var (project, _) = await SeedMetricsAsync(
            new MetricsSettings
            {
                MinCompletedTasks = 1,
                LookbackDays = 7,
                SustainedWindowDays = 7,
                UtilizationThresholdPercent = 100,
                QueueWaitThresholdMinutes = 120,
                ExtraAgents = 1
            });

        var dashboard = await CreateService().GetAsync(new MetricsQuery(
            project.Id,
            Preset: MetricsPeriodPreset.Today,
            TimeZoneId: "UTC"));

        var programmer = Assert.Single(dashboard!.Hiring, hire => hire.RoleName == "Programmer");
        Assert.Equal(HiringOutcome.NoHire, programmer.Outcome);
        Assert.Equal("No hire needed", programmer.Headline);
        Assert.Contains("Capacity is sufficient", programmer.Explanation);
    }

    [Fact]
    public async Task GetAsync_ForAnEmptyProject_ReturnsAnHonestEmptyDashboard()
    {
        var project = TestData.NewProject($"metrics-empty-{Guid.NewGuid():N}");
        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(project);
            await db.SaveChangesAsync();
        }

        var dashboard = await CreateService().GetAsync(new MetricsQuery(project.Id, TimeZoneId: "UTC"));

        Assert.NotNull(dashboard);
        Assert.False(dashboard.HasActivity);
        Assert.Equal(0, dashboard.Summary.Created);
        Assert.Equal(0, dashboard.Summary.Completed);
        Assert.Null(dashboard.Summary.AverageTaskDuration);
        Assert.Null(dashboard.Summary.AverageQueueWait);
        Assert.Contains("No work has been recorded", dashboard.EmptyReason);
        Assert.Empty(dashboard.Roles);
        Assert.Empty(dashboard.Hiring);
    }

    [Fact]
    public async Task GetAsync_ActiveTemporaryBoostDoesNotChangeThePermanentCapacityOrCostBaseline()
    {
        var (project, seed) = await SeedMetricsAsync();
        var service = CreateService();
        var query = new MetricsQuery(project.Id, Preset: MetricsPeriodPreset.Today, TimeZoneId: "UTC");

        var before = await service.GetAsync(query);
        Assert.NotNull(before);
        var beforeRole = Assert.Single(before.Roles, role => role.RoleId == seed.Programmer.Id);
        var beforeHire = Assert.Single(before.Hiring, hire => hire.RoleId == seed.Programmer.Id);

        // A running boost is real capacity for the queue, but it is not a hire. The metrics
        // capacity denominator and the hiring projection's fixed cost baseline must stay put.
        await using (var db = Database.CreateDbContext())
        {
            var boost = new TemporaryBoost
            {
                ProjectId = project.Id,
                Mode = TemporaryBoostMode.Duration,
                Status = TemporaryBoostStatus.Active,
                RequestedAgents = 3,
                GrantedAgents = 3,
                Roles = [new TemporaryBoostRoleAllocation(seed.Programmer.Id, seed.Programmer.Name, 3)],
                ExpiresAt = Now.AddMinutes(30),
                CreatedAt = Now,
                StatusChangedAt = Now
            };
            db.TemporaryBoosts.Add(boost);

            for (var index = 0; index < 3; index++)
            {
                db.Agents.Add(new AgentInstance
                {
                    ProjectId = project.Id,
                    RoleId = seed.Programmer.Id,
                    DisplayName = $"Externist {index + 2}",
                    Initials = $"EX{index + 2}",
                    Color = "#fbbf24",
                    Avatar = AgentAvatars.Default.Id,
                    DeskIndex = 10 + index,
                    State = AgentState.Idle,
                    StateChangedAt = Now,
                    TemporaryBoostId = boost.Id,
                    TemporaryUntil = Now.AddMinutes(30)
                });
            }

            await db.SaveChangesAsync();
        }

        var after = await service.GetAsync(query);
        Assert.NotNull(after);
        var afterRole = Assert.Single(after.Roles, role => role.RoleId == seed.Programmer.Id);
        var afterHire = Assert.Single(after.Hiring, hire => hire.RoleId == seed.Programmer.Id);

        // Per-role capacity, utilization and the hiring projection count the permanent roster only.
        Assert.Equal(beforeRole.AgentCount, afterRole.AgentCount);
        Assert.Equal(beforeRole.UtilizationPercent, afterRole.UtilizationPercent);
        Assert.Equal(beforeHire.AgentCount, afterHire.AgentCount);
        Assert.Equal(beforeHire.Outcome, afterHire.Outcome);
        Assert.Equal(beforeHire.ExtraAgents, afterHire.ExtraAgents);
        Assert.Equal(beforeHire.ExtraFixedCostPerPeriod, afterHire.ExtraFixedCostPerPeriod);
        Assert.Equal(beforeHire.ExtraCostPerPeriod, afterHire.ExtraCostPerPeriod);
        Assert.Equal(beforeHire.ProjectedPeriodCost, afterHire.ProjectedPeriodCost);
        Assert.Equal(1, afterRole.AgentCount);
    }

    [Fact]
    public async Task SettingsStore_DefaultsAndPersistsValidatedThresholds()
    {
        var store = new MetricsSettingsStore(Database.CreateFactory(), new FixedTimeProvider(Now));

        var defaults = await store.GetAsync();
        Assert.Equal(8, defaults.MinCompletedTasks);
        Assert.Equal(28, defaults.LookbackDays);
        Assert.Equal(7, defaults.SustainedWindowDays);
        Assert.Equal(85, defaults.UtilizationThresholdPercent);
        Assert.Equal(20, defaults.QueueWaitThresholdMinutes);
        Assert.Equal(1, defaults.ExtraAgents);
        Assert.Equal(0m, defaults.AgentCostPerPeriodUsd);
        Assert.Equal(0m, defaults.ValuePerCompletedTaskUsd);

        var saved = await store.SaveAsync(new MetricsSettingsUpdate
        {
            MinCompletedTasks = 12,
            LookbackDays = 14,
            SustainedWindowDays = 5,
            UtilizationThresholdPercent = 90,
            QueueWaitThresholdMinutes = 30,
            ExtraAgents = 2,
            AgentCostPerPeriodUsd = 12.5m,
            ValuePerCompletedTaskUsd = 4.75m
        });

        Assert.True(saved.Succeeded);
        Assert.Equal(12, saved.Settings!.MinCompletedTasks);
        Assert.Equal(2, saved.Settings.ExtraAgents);
        Assert.Equal(12.5m, saved.Settings.AgentCostPerPeriodUsd);
        Assert.Equal(4.75m, saved.Settings.ValuePerCompletedTaskUsd);
        Assert.Equal(MetricsSettingsActors.Human, saved.Settings.UpdatedBy);

        var invalid = await store.SaveAsync(new MetricsSettingsUpdate
        {
            MinCompletedTasks = 0,
            LookbackDays = 14,
            SustainedWindowDays = 5,
            UtilizationThresholdPercent = 90,
            QueueWaitThresholdMinutes = 30,
            ExtraAgents = 2
        });

        Assert.False(invalid.Succeeded);
        Assert.Contains("minimum completed sample", invalid.Error);
        Assert.Equal(12, (await store.GetAsync()).MinCompletedTasks);
    }

    private MetricsService CreateService() =>
        new(
            Database.CreateFactory(),
            new MetricsSettingsStore(Database.CreateFactory(), new FixedTimeProvider(Now)),
            new FixedTimeProvider(Now));

    private async Task<(Project Project, MetricsSeed Seed)> SeedMetricsAsync(MetricsSettings? settings = null)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = $"metrics-{suffix}",
            RepoPath = "/tmp/agentatrium-metrics",
            DefaultBranch = "dev",
            BudgetUsd = 25m,
            CreatedAt = Now.AddDays(-30)
        };
        var programmer = new Role
        {
            Name = "Programmer",
            AgentName = "programmer",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        var designer = new Role
        {
            Name = "Designer",
            AgentName = "designer",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        var programmerAgent = new AgentInstance
        {
            Project = project,
            Role = programmer,
            DisplayName = "Milo",
            Initials = "MI",
            Color = "#a3e635",
            DeskIndex = 0
        };
        var designerAgent = new AgentInstance
        {
            Project = project,
            Role = designer,
            DisplayName = "Dara",
            Initials = "DA",
            Color = "#f472b6",
            DeskIndex = 1
        };

        var completedToday1 = NewTask("t1", programmer, WorkItemStatus.Done, Now.AddHours(-2), completedAt: Now.AddHours(-1));
        var completedToday2 = NewTask("t2", programmer, WorkItemStatus.Done, Now.AddHours(-3), completedAt: Now.AddHours(-2));
        var blocked = NewTask("t3", programmer, WorkItemStatus.Blocked, Now.AddHours(-1));
        var cancelled = NewTask("t4", designer, WorkItemStatus.Cancelled, Now.AddHours(-4));
        var queuedDesigner = NewTask("t5", designer, WorkItemStatus.Ready, Now.AddHours(-5));
        var completedYesterday = NewTask("t6", programmer, WorkItemStatus.Done, Now.AddDays(-2), completedAt: Now.AddDays(-1));
        var queuedProgrammer = NewTask("t7", programmer, WorkItemStatus.Ready, Now.AddMinutes(-30));

        foreach (var task in new[]
                 {
                     completedToday1, completedToday2, blocked, cancelled, queuedDesigner, completedYesterday, queuedProgrammer
                 })
        {
            task.Project = project;
        }

        var run1 = NewRun(completedToday1, programmerAgent, Now.AddHours(-1).AddMinutes(-50), Now.AddHours(-1).AddMinutes(-40), 0.5m, attempt: 1);
        var run2 = NewRun(completedToday1, programmerAgent, Now.AddHours(-1).AddMinutes(-35), Now.AddHours(-1).AddMinutes(-5), 0.5m, attempt: 2);
        var run3 = NewRun(completedToday2, programmerAgent, Now.AddHours(-2).AddMinutes(-30), Now.AddHours(-2).AddMinutes(-10), 1.0m);
        var run4 = NewRun(blocked, programmerAgent, Now.AddMinutes(-50), Now.AddMinutes(-40), 0.25m, RunStatus.Failed);
        var run5 = NewRun(cancelled, designerAgent, Now.AddHours(-3), Now.AddHours(-2).AddMinutes(-50), 0.25m, RunStatus.Cancelled);
        var run6 = NewRun(completedYesterday, programmerAgent, Now.AddDays(-1).AddHours(-1), Now.AddDays(-1), 0.25m);

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, programmer, designer, programmerAgent, designerAgent);
            db.AddRange(completedToday1, completedToday2, blocked, cancelled, queuedDesigner, completedYesterday, queuedProgrammer);
            db.AddRange(run1, run2, run3, run4, run5, run6);

            if (settings is not null)
            {
                db.MetricsSettings.Add(settings);
            }

            await db.SaveChangesAsync();

            db.RunEvents.AddRange(
                NewEvent(run4, blocked, "Running", "Blocked", "MaxAttempts", Now.AddMinutes(-30)),
                NewEvent(run5, cancelled, "Ready", "Cancelled", null, Now.AddHours(-2)));
            db.Approvals.AddRange(
                NewReview(run1, completedToday1, ReviewVerdict.Approve, Now.AddMinutes(-30)),
                NewReview(run3, completedToday2, ReviewVerdict.Reject, Now.AddMinutes(-20)));

            await db.SaveChangesAsync();
        }

        return (project, new MetricsSeed(programmer, designer));
    }

    /// <summary>
    /// One Programmer agent and three completed tasks. In the overlapping variant the runs overlap
    /// so the role is fully occupied while later runs wait; in the sequential variant the same
    /// waits are only retry/creation gaps with a free agent.
    /// </summary>
    private async Task<Project> SeedOverloadedProgrammerAsync(bool sequential = false)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = $"metrics-overload-{suffix}",
            RepoPath = "/tmp/agentatrium-metrics",
            DefaultBranch = "dev",
            BudgetUsd = 200m,
            CreatedAt = Now.AddDays(-30)
        };
        var role = new Role
        {
            Name = "Programmer",
            AgentName = $"programmer-{suffix}",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Milo",
            Initials = "MI",
            Color = "#a3e635",
            DeskIndex = 0
        };

        var t1 = NewTask("overload-1", role, WorkItemStatus.Done, Now.AddHours(-4), Now.AddHours(-1));
        // Sequential: each task becomes eligible only after the previous run has released the
        // agent, so the wait is a scheduling/backoff gap, never a saturated role.
        var t2 = NewTask(
            "overload-2",
            role,
            WorkItemStatus.Done,
            sequential ? Now.AddHours(-2.5) : Now.AddHours(-3.5),
            Now.AddMinutes(-30));
        var t3 = NewTask(
            "overload-3",
            role,
            WorkItemStatus.Done,
            sequential ? Now.AddHours(-1.5) : Now.AddHours(-2.5),
            Now);
        var queued = NewTask("overload-4", role, WorkItemStatus.Ready, Now.AddMinutes(-30));
        foreach (var task in new[] { t1, t2, t3, queued })
        {
            task.Project = project;
        }

        var run1 = NewRun(t1, agent, Now.AddHours(-3), sequential ? Now.AddHours(-2.5) : Now.AddHours(-1), 1m);
        var run2 = NewRun(t2, agent, sequential ? Now.AddHours(-2) : Now.AddHours(-2), sequential ? Now.AddHours(-1.5) : Now.AddMinutes(-30), 1m);
        var run3 = NewRun(t3, agent, sequential ? Now.AddHours(-1) : Now.AddMinutes(-90), sequential ? Now.AddMinutes(-30) : Now, 1m);

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, role, agent);
            db.AddRange(t1, t2, t3, queued);
            db.AddRange(run1, run2, run3);
            db.MetricsSettings.Add(new MetricsSettings
            {
                MinCompletedTasks = 2,
                LookbackDays = 7,
                SustainedWindowDays = 1,
                UtilizationThresholdPercent = 100,
                QueueWaitThresholdMinutes = 20,
                ExtraAgents = 1,
                AgentCostPerPeriodUsd = 10m,
                ValuePerCompletedTaskUsd = 100m
            });
            await db.SaveChangesAsync();
        }

        return project;
    }

    /// <summary>
    /// One Programmer agent with two overlapping runs on each of the last seven full days. The
    /// second run on each day waits one hour while the only agent is busy, so every day is
    /// overloaded on capacity wait without relying on a one-day sustained window. The persisted
    /// settings keep the default seven-day sustained window and eight-completed-task sample.
    /// </summary>
    private async Task<Project> SeedSustainedWeekOverloadAsync()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = $"metrics-sustained-{suffix}",
            RepoPath = "/tmp/agentatrium-metrics",
            DefaultBranch = "dev",
            BudgetUsd = 200m,
            CreatedAt = Now.AddDays(-30)
        };
        var role = new Role
        {
            Name = "Programmer",
            AgentName = $"programmer-{suffix}",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Milo",
            Initials = "MI",
            Color = "#a3e635",
            DeskIndex = 0
        };

        var tasks = new List<TaskItem>();
        var runs = new List<Run>();

        for (var offset = 7; offset >= 1; offset--)
        {
            var day = Now.AddDays(-offset);
            var dayStart = new DateTimeOffset(day.Year, day.Month, day.Day, 0, 0, 0, TimeSpan.Zero);
            var first = NewTask(
                $"sustained-{offset}-a",
                role,
                WorkItemStatus.Done,
                dayStart.AddHours(7),
                dayStart.AddHours(10));
            var second = NewTask(
                $"sustained-{offset}-b",
                role,
                WorkItemStatus.Done,
                dayStart.AddHours(7),
                dayStart.AddHours(11));
            first.Project = project;
            second.Project = project;
            tasks.Add(first);
            tasks.Add(second);

            runs.Add(NewRun(first, agent, dayStart.AddHours(8), dayStart.AddHours(10), 0.5m));
            runs.Add(NewRun(second, agent, dayStart.AddHours(9), dayStart.AddHours(11), 0.5m));
        }

        // A real backlog keeps observed demand above the current capacity, so the projection has
        // an actual throughput benefit instead of a zero-gain hire prompt.
        var queued1 = NewTask("sustained-queued-1", role, WorkItemStatus.Ready, Now.AddHours(-2));
        var queued2 = NewTask("sustained-queued-2", role, WorkItemStatus.Ready, Now.AddHours(-1));
        queued1.Project = project;
        queued2.Project = project;
        tasks.Add(queued1);
        tasks.Add(queued2);

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, role, agent);
            db.AddRange(tasks);
            db.AddRange(runs);
            db.MetricsSettings.Add(new MetricsSettings
            {
                MinCompletedTasks = 8,
                LookbackDays = 28,
                SustainedWindowDays = 7,
                UtilizationThresholdPercent = 85,
                QueueWaitThresholdMinutes = 20,
                ExtraAgents = 1,
                AgentCostPerPeriodUsd = 10m,
                ValuePerCompletedTaskUsd = 100m
            });
            await db.SaveChangesAsync();
        }

        return project;
    }

    private static TaskItem NewTask(
        string title,
        Role role,
        WorkItemStatus status,
        DateTimeOffset createdAt,
        DateTimeOffset? completedAt = null) =>
        new()
        {
            Role = role,
            Title = title,
            Description = "test",
            AcceptanceCriteria = "test",
            Status = status,
            CreatedAt = createdAt,
            AvailableAt = createdAt,
            CompletedAt = completedAt,
            Attempts = status == WorkItemStatus.Ready ? 0 : 1,
            AgentAttempts = status == WorkItemStatus.Ready ? 0 : 1,
            MaxAttempts = 3
        };

    private static Run NewRun(
        TaskItem task,
        AgentInstance agent,
        DateTimeOffset startedAt,
        DateTimeOffset endedAt,
        decimal cost,
        RunStatus status = RunStatus.Succeeded,
        int attempt = 1) =>
        new()
        {
            Task = task,
            Agent = agent,
            Status = status,
            Attempt = attempt,
            StartedAt = startedAt,
            EndedAt = endedAt,
            CostUsd = cost,
            FailureReason = status == RunStatus.Failed ? "VerifyFailed" : null
        };

    private static RunEvent NewEvent(
        Run run,
        TaskItem task,
        string from,
        string to,
        string? stopReason,
        DateTimeOffset createdAt) =>
        new()
        {
            Run = run,
            Type = "task.transitioned",
            PayloadJson = JsonSerializer.Serialize(
                new { taskId = task.Id, from, to, stopReason, actor = "supervisor" },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            CreatedAt = createdAt
        };

    private static Approval NewReview(
        Run run,
        TaskItem task,
        ReviewVerdict verdict,
        DateTimeOffset createdAt) =>
        new()
        {
            Run = run,
            Kind = ReviewSchema.ReviewKind,
            Status = ApprovalStatus.Pending,
            CreatedAt = createdAt,
            PayloadJson = JsonSerializer.Serialize(
                new
                {
                    schema = ReviewSchema.Version,
                    taskId = task.Id,
                    runId = run.Id,
                    attempt = 1,
                    verdict = verdict.ToString().ToLowerInvariant(),
                    summary = "review summary",
                    findings = Array.Empty<object>(),
                    feedback = string.Empty
                },
                new JsonSerializerOptions(JsonSerializerDefaults.Web))
        };

    private sealed record MetricsSeed(Role Programmer, Role Designer);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
