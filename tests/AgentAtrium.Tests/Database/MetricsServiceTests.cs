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
        Assert.Contains("CompletedAt minus CreatedAt", string.Join(" ", dashboard.Notes));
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
        Assert.Equal(70d / 1440d * 100d, programmer.UtilizationPercent!.Value, 3);
        Assert.Equal(2.25m, programmer.Cost);

        var designer = Assert.Single(dashboard.Roles, role => role.RoleName == "Designer");
        Assert.Equal(1, designer.QueueDepth);
        Assert.Equal(1, designer.Runs);
        Assert.Equal(TimeSpan.FromMinutes(60), designer.AverageQueueWait);
        Assert.Equal(10d / 1440d * 100d, designer.UtilizationPercent!.Value, 3);

        Assert.Single(dashboard.QueueDepthTrend);
        Assert.Equal(2, dashboard.QueueDepthTrend[0].Value);
        Assert.Contains(dashboard.CompletedTrend, point => point.Value == 2);
        Assert.Contains(dashboard.CostTrend, point => point.Value == 2.5d);
    }

    [Fact]
    public async Task GetAsync_RequiresSustainedEvidenceBeforeRecommendingAHire()
    {
        var (project, _) = await SeedMetricsAsync(
            new MetricsSettings
            {
                MinCompletedTasks = 2,
                LookbackDays = 7,
                SustainedWindowDays = 1,
                UtilizationThresholdPercent = 100,
                QueueWaitThresholdMinutes = 20,
                ExtraAgents = 1
            });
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
        Assert.True(programmer.ExtraCostPerPeriod > 0m);
        Assert.True(programmer.BreakEvenExtraTasksPerPeriod > 0);
        Assert.Equal("Medium", programmer.Confidence);

        var designer = Assert.Single(dashboard.Hiring, hire => hire.RoleName == "Designer");
        Assert.Equal(HiringOutcome.NotEnoughData, designer.Outcome);
        Assert.Equal("Not enough data", designer.Headline);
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

        var saved = await store.SaveAsync(new MetricsSettingsUpdate
        {
            MinCompletedTasks = 12,
            LookbackDays = 14,
            SustainedWindowDays = 5,
            UtilizationThresholdPercent = 90,
            QueueWaitThresholdMinutes = 30,
            ExtraAgents = 2
        });

        Assert.True(saved.Succeeded);
        Assert.Equal(12, saved.Settings!.MinCompletedTasks);
        Assert.Equal(2, saved.Settings.ExtraAgents);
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
