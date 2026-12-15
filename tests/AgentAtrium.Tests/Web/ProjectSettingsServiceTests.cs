using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Project and agent configuration against PostgreSQL. The settings page is rendered and its real
/// save methods are invoked; the assertions read the persisted rows, not the component state.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class ProjectSettingsServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task GetAsync_ReturnsTheProjectRolesAndAgents()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        var view = await service.GetAsync(seed.Graph.Project.Id);

        Assert.NotNull(view);
        Assert.Equal(seed.Graph.Project.Id, view!.ProjectId);
        Assert.Equal(seed.Graph.Project.Name, view.Name);
        Assert.Equal(ReviewMode.Human, view.ReviewMode);
        Assert.Equal("Reviewer", view.ReviewerRoleName);
        Assert.Single(view.Agents);
        Assert.Equal("Test Agent", view.Agents[0].DisplayName);
        Assert.Contains(view.Roles, role => role.Name == "Reviewer");
    }

    [Fact]
    public async Task UpdateProjectAsync_PersistsEveryEditableField()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        var result = await service.UpdateProjectAsync(
            seed.Graph.Project.Id,
            new ProjectSettingsUpdate
            {
                Name = "Renamed project",
                RepoPath = "/tmp/renamed",
                DefaultBranch = "dev",
                SetupCommand = "npm ci",
                VerifyCommand = "dotnet test",
                WorktreeRoot = "/tmp/worktrees",
                BudgetUsd = 42.50m,
                DailyBudgetUsd = 7.25m,
                ReviewMode = ReviewMode.Autonomous,
                ReviewerRoleName = "Reviewer"
            });

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("Renamed project", result.Settings!.Name);

        await using var db = Database.CreateDbContext();
        var project = await db.Projects.AsNoTracking().SingleAsync(row => row.Id == seed.Graph.Project.Id);
        Assert.Equal("Renamed project", project.Name);
        Assert.Equal("/tmp/renamed", project.RepoPath);
        Assert.Equal("dev", project.DefaultBranch);
        Assert.Equal("npm ci", project.SetupCommand);
        Assert.Equal("dotnet test", project.VerifyCommand);
        Assert.Equal("/tmp/worktrees", project.WorktreeRoot);
        Assert.Equal(42.50m, project.BudgetUsd);
        Assert.Equal(7.25m, project.DailyBudgetUsd);
        Assert.Equal(ReviewMode.Autonomous, project.ReviewMode);
    }

    [Fact]
    public async Task AddUpdateAndRemoveAgent_PersistsTheProjectRosterAndModelOverride()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        var added = await service.AddAgentAsync(
            seed.Graph.Project.Id,
            new AgentSettingsInput
            {
                RoleId = seed.Graph.Role.Id,
                DisplayName = "Nova",
                Initials = "no",
                Color = "#a78bfa",
                DeskIndex = 1,
                Model = "deepseek/deepseek-flash"
            });

        Assert.True(added.Succeeded, added.Error);
        Assert.Equal(2, added.Settings!.Agents.Count);
        var nova = Assert.Single(added.Settings.Agents, agent => agent.DisplayName == "Nova");
        Assert.Equal("NO", nova.Initials);
        Assert.Equal("deepseek/deepseek-flash", nova.Model);
        Assert.Equal("deepseek/deepseek-flash", nova.EffectiveModel);

        var updated = await service.UpdateAgentAsync(
            seed.Graph.Project.Id,
            nova.Id,
            new AgentSettingsInput
            {
                RoleId = seed.Reviewer.Id,
                DisplayName = "Nova Review",
                Initials = "NR",
                Color = "#fbbf24",
                DeskIndex = 2,
                Model = null
            });

        Assert.True(updated.Succeeded, updated.Error);
        var renamed = Assert.Single(updated.Settings!.Agents, agent => agent.Id == nova.Id);
        Assert.Equal("Nova Review", renamed.DisplayName);
        Assert.Equal("Reviewer", renamed.RoleName);
        Assert.Null(renamed.Model);
        Assert.Equal(renamed.EffectiveModel, updated.Settings.Roles.Single(role => role.Id == seed.Reviewer.Id).Model);

        var removed = await service.RemoveAgentAsync(seed.Graph.Project.Id, nova.Id);
        Assert.True(removed.Succeeded, removed.Error);
        Assert.Single(removed.Settings!.Agents);
    }

    [Fact]
    public async Task HireAgent_PersistsLookModelAndNextDeskAndRaisesTheRoleCapacity()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        var hired = await service.HireAgentAsync(
            seed.Graph.Project.Id,
            new HireAgentInput
            {
                RoleId = seed.Graph.Role.Id,
                DisplayName = "Nova Reed",
                Avatar = "tide",
                Model = "deepseek/deepseek-flash"
            });

        Assert.True(hired.Succeeded, hired.Error);
        Assert.Equal(2, hired.Settings!.Agents.Count);
        var nova = Assert.Single(hired.Settings.Agents, agent => agent.DisplayName == "Nova Reed");
        Assert.Equal("NR", nova.Initials);
        Assert.Equal(1, nova.DeskIndex);
        Assert.Equal("tide", nova.Avatar);
        Assert.Equal("#67e8f9", nova.Color);
        Assert.Equal("deepseek/deepseek-flash", nova.Model);
        Assert.Equal(
            2,
            hired.Settings.Roles.Single(role => role.Id == seed.Graph.Role.Id).AgentsInProject);

        await using (var db = Database.CreateDbContext())
        {
            var persisted = await db.Agents.AsNoTracking().SingleAsync(agent => agent.Id == nova.Id);
            Assert.Equal("Nova Reed", persisted.DisplayName);
            Assert.Equal(1, persisted.DeskIndex);
            Assert.Equal("tide", persisted.Avatar);
            Assert.Equal(AgentState.Idle, persisted.State);
        }

        var duplicate = await service.HireAgentAsync(
            seed.Graph.Project.Id,
            new HireAgentInput
            {
                RoleId = seed.Graph.Role.Id,
                DisplayName = "nova reed",
                Avatar = "ember"
            });

        Assert.False(duplicate.Succeeded);
        Assert.Contains("already has an agent named", duplicate.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HireAgent_ParksStaleTemporaryExternalistsOffLowDesksAndKeepsThePersistedDeskUnique()
    {
        var seed = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        var expiredBoost = new TemporaryBoost
        {
            ProjectId = seed.Graph.Project.Id,
            Mode = TemporaryBoostMode.Duration,
            Status = TemporaryBoostStatus.Expired,
            RequestedAgents = 1,
            GrantedAgents = 1,
            CreatedAt = now.AddHours(-2),
            ExpiresAt = now.AddMinutes(-90),
            CompletedAt = now.AddMinutes(-90),
            StatusChangedAt = now.AddMinutes(-90)
        };
        var stoppedBoost = new TemporaryBoost
        {
            ProjectId = seed.Graph.Project.Id,
            Mode = TemporaryBoostMode.Duration,
            Status = TemporaryBoostStatus.Stopped,
            RequestedAgents = 1,
            GrantedAgents = 1,
            CreatedAt = now.AddHours(-1),
            ExpiresAt = now.AddMinutes(-30),
            StoppedAt = now.AddMinutes(-20),
            StatusChangedAt = now.AddMinutes(-20)
        };

        Guid expiredAgentId;
        Guid stoppedAgentId;
        await using (var db = Database.CreateDbContext())
        {
            db.TemporaryBoosts.AddRange(expiredBoost, stoppedBoost);
            var expiredAgent = new AgentInstance
            {
                ProjectId = seed.Graph.Project.Id,
                RoleId = seed.Graph.Role.Id,
                DisplayName = "Externist 2",
                Initials = "EX2",
                Color = "#fbbf24",
                Avatar = AgentAvatars.Default.Id,
                DeskIndex = 1,
                State = AgentState.Idle,
                TemporaryUntil = now.AddMinutes(-90),
                TemporaryBoostId = expiredBoost.Id
            };
            var stoppedAgent = new AgentInstance
            {
                ProjectId = seed.Graph.Project.Id,
                RoleId = seed.Graph.Role.Id,
                DisplayName = "Externist 3",
                Initials = "EX3",
                Color = "#fbbf24",
                Avatar = AgentAvatars.Default.Id,
                DeskIndex = 2,
                State = AgentState.Idle,
                TemporaryUntil = now.AddMinutes(-20),
                TemporaryBoostId = stoppedBoost.Id
            };
            db.Agents.AddRange(expiredAgent, stoppedAgent);
            await db.SaveChangesAsync();
            expiredAgentId = expiredAgent.Id;
            stoppedAgentId = stoppedAgent.Id;
        }

        var service = CreateService(now: now);
        var before = await service.GetAsync(seed.Graph.Project.Id);
        Assert.NotNull(before);
        var permanent = Assert.Single(before!.Agents);
        Assert.Equal(0, permanent.DeskIndex);
        Assert.Empty(before.TemporaryAgents!);

        var hired = await service.HireAgentAsync(
            seed.Graph.Project.Id,
            new HireAgentInput
            {
                RoleId = seed.Graph.Role.Id,
                DisplayName = "Nova Reed",
                Avatar = "tide"
            });

        Assert.True(hired.Succeeded, hired.Error);
        var nova = Assert.Single(hired.Settings!.Agents, agent => agent.DisplayName == "Nova Reed");
        Assert.Equal(1, nova.DeskIndex);
        Assert.Equal(
            2,
            hired.Settings.Roles.Single(role => role.Id == seed.Graph.Role.Id).AgentsInProject);

        await using (var db = Database.CreateDbContext())
        {
            var rows = await db.Agents.AsNoTracking()
                .Where(agent => agent.ProjectId == seed.Graph.Project.Id)
                .ToListAsync();
            Assert.Equal(4, rows.Count);
            Assert.Equal(4, rows.Select(agent => agent.DeskIndex).Distinct().Count());

            var persisted = Assert.Single(rows, agent => agent.DisplayName == "Nova Reed");
            Assert.Equal(1, persisted.DeskIndex);
            Assert.Null(persisted.TemporaryBoostId);
            Assert.Null(persisted.TemporaryUntil);

            var expired = Assert.Single(rows, agent => agent.Id == expiredAgentId);
            var stopped = Assert.Single(rows, agent => agent.Id == stoppedAgentId);
            Assert.True(expired.DeskIndex >= 100_000);
            Assert.True(stopped.DeskIndex >= 100_000);
            Assert.NotEqual(expired.DeskIndex, stopped.DeskIndex);
        }
    }

    [Fact]
    public async Task HiringASecondSameRoleAgent_RaisesTheLiveCapacityAndClaimsTwoTasksWithDistinctAgents()
    {
        var seed = await SeedAsync();
        var service = CreateService();
        var capacity = new RosterSupervisorCapacity(Database.CreateFactory());

        Assert.Equal(1, await capacity.GetCapacityAsync());

        var hired = await service.HireAgentAsync(
            seed.Graph.Project.Id,
            new HireAgentInput
            {
                RoleId = seed.Graph.Role.Id,
                DisplayName = "Second " + seed.Graph.Role.Name,
                Avatar = "ember"
            });
        Assert.True(hired.Succeeded, hired.Error);

        // The same provider instance is the live supervisor: the persisted hire raises the pool
        // on the next read, with no restart and no global concurrency row or appsettings value.
        Assert.Equal(2, await capacity.GetCapacityAsync());

        await using (var db = Database.CreateDbContext())
        {
            var now = DateTimeOffset.UtcNow;
            db.TaskItems.Add(new TaskItem
            {
                ProjectId = seed.Graph.Project.Id,
                RoleId = seed.Graph.Role.Id,
                Title = $"second-{Guid.NewGuid():N}",
                Description = "hire capacity test",
                AcceptanceCriteria = "hire capacity test",
                Status = WorkItemStatus.Ready,
                Priority = 3,
                CreatedAt = now.AddMinutes(-1),
                AvailableAt = now.AddMinutes(-1)
            });
            await db.SaveChangesAsync();
        }

        var queue = new DapperTaskQueue(Database.CreateFactory());
        var first = Assert.IsType<TaskClaim>(
            await queue.TryClaimAsync(seed.Graph.Project.Id, "worker-a", TimeSpan.FromMinutes(10)));
        var secondClaim = Assert.IsType<TaskClaim>(
            await queue.TryClaimAsync(seed.Graph.Project.Id, "worker-b", TimeSpan.FromMinutes(10)));

        Assert.NotEqual(first.TaskId, secondClaim.TaskId);
        Assert.NotEqual(first.ClaimedAgentId, secondClaim.ClaimedAgentId);
        Assert.Null(await queue.TryClaimAsync(
            seed.Graph.Project.Id,
            "worker-c",
            TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public async Task Validation_RejectsDuplicateDeskInvalidModelAndAnUnknownReviewerRole()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        var duplicate = await service.AddAgentAsync(
            seed.Graph.Project.Id,
            new AgentSettingsInput
            {
                RoleId = seed.Graph.Role.Id,
                DisplayName = "Duplicate",
                Initials = "DU",
                Color = "#ffffff",
                DeskIndex = 0
            });
        Assert.False(duplicate.Succeeded);
        Assert.Contains("already occupied", duplicate.Error, StringComparison.OrdinalIgnoreCase);

        var invalidModel = await service.AddAgentAsync(
            seed.Graph.Project.Id,
            new AgentSettingsInput
            {
                RoleId = seed.Graph.Role.Id,
                DisplayName = "Bad Model",
                Initials = "BM",
                Color = "#ffffff",
                DeskIndex = 1,
                Model = "not-a-model"
            });
        Assert.False(invalidModel.Succeeded);
        Assert.Contains("model", invalidModel.Error, StringComparison.OrdinalIgnoreCase);

        var update = await service.UpdateProjectAsync(
            seed.Graph.Project.Id,
            new ProjectSettingsUpdate
            {
                Name = seed.Graph.Project.Name,
                RepoPath = seed.Graph.Project.RepoPath,
                DefaultBranch = seed.Graph.Project.DefaultBranch,
                BudgetUsd = 10m,
                ReviewerRoleName = "Does-not-exist"
            });
        Assert.False(update.Succeeded);
        Assert.Contains("does not exist", update.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UpdateRoleAsync_ChangesTheFallbackModelAndValidatesThePermissionsJson()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        var updated = await service.UpdateRoleAsync(
            seed.Graph.Project.Id,
            seed.Graph.Role.Id,
            new RoleSettingsInput
            {
                AgentName = "build",
                Model = "openai/gpt-5.4-mini",
                SystemPrompt = "Build the task.",
                PermissionsJson = """{"edit":"allow","shell":"ask"}"""
            });

        Assert.True(updated.Succeeded, updated.Error);
        var agent = Assert.Single(updated.Settings!.Agents);
        Assert.Equal("openai/gpt-5.4-mini", agent.EffectiveModel);

        var invalid = await service.UpdateRoleAsync(
            seed.Graph.Project.Id,
            seed.Graph.Role.Id,
            new RoleSettingsInput
            {
                AgentName = "build",
                Model = "openai/gpt-5.4-mini",
                SystemPrompt = "Build the task.",
                PermissionsJson = "not-json"
            });
        Assert.False(invalid.Succeeded);
        Assert.Contains("JSON", invalid.Error);
    }

    [Fact]
    public async Task CreateRoleAsync_ValidatesTheNameAndModelAndPersistsTheConfirmedFields()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        var duplicate = await service.CreateRoleAsync(
            seed.Graph.Project.Id,
            new RoleSettingsInput
            {
                Name = "reviewer",
                AgentName = "reviewer-two",
                SystemPrompt = "Read only.",
                PermissionsJson = """{"edit":"deny"}"""
            });
        Assert.False(duplicate.Succeeded);
        Assert.Contains("already exists", duplicate.Error, StringComparison.OrdinalIgnoreCase);

        var longName = await service.CreateRoleAsync(
            seed.Graph.Project.Id,
            new RoleSettingsInput
            {
                Name = new string('n', 121),
                AgentName = "too-long",
                SystemPrompt = "Read only.",
                PermissionsJson = """{"edit":"deny"}"""
            });
        Assert.False(longName.Succeeded);
        Assert.Contains("120", longName.Error);

        var badModel = await service.CreateRoleAsync(
            seed.Graph.Project.Id,
            new RoleSettingsInput
            {
                Name = "Release manager",
                AgentName = "release-manager",
                Model = "not-a-model-ref",
                SystemPrompt = "Read only.",
                PermissionsJson = """{"edit":"deny"}"""
            });
        Assert.False(badModel.Succeeded);

        var created = await service.CreateRoleAsync(
            seed.Graph.Project.Id,
            new RoleSettingsInput
            {
                Name = " Release manager ",
                AgentName = "release-manager",
                Model = "fake/fake-model",
                SystemPrompt = "Own release readiness.",
                PermissionsJson = """{"edit":"deny","shell":"ask"}"""
            });
        Assert.True(created.Succeeded, created.Error);
        Assert.Contains(created.Settings!.Roles, role => role.Name == "Release manager");

        // A failed create wrote nothing; the one success wrote exactly one trimmed row.
        await using var db = Database.CreateDbContext();
        var rows = await db.Roles.AsNoTracking()
            .Where(role => role.Name.ToLower() == "release manager" || role.Name == new string('n', 121))
            .ToListAsync();
        var row = Assert.Single(rows);
        Assert.Equal("Release manager", row.Name);
        Assert.Equal("release-manager", row.AgentName);
        Assert.Equal("fake/fake-model", row.Model);
        Assert.Equal("Own release readiness.", row.SystemPrompt);
        using var permissions = System.Text.Json.JsonDocument.Parse(row.PermissionsJson);
        Assert.Equal("deny", permissions.RootElement.GetProperty("edit").GetString());
        Assert.Equal("ask", permissions.RootElement.GetProperty("shell").GetString());
    }

    [Fact]
    public async Task RemoveAgentAsync_RefusesAnAgentWithRunHistory()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(new Run
            {
                TaskId = seed.Graph.Task.Id,
                AgentInstanceId = seed.Graph.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                EndedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            });
            await db.SaveChangesAsync();
        }

        var result = await service.RemoveAgentAsync(seed.Graph.Project.Id, seed.Graph.Agent.Id);

        Assert.False(result.Succeeded);
        Assert.Contains("run history", result.Error, StringComparison.OrdinalIgnoreCase);

        await using var verify = Database.CreateDbContext();
        Assert.True(await verify.Agents.AnyAsync(row => row.Id == seed.Graph.Agent.Id));
    }

    [Fact]
    public async Task ProjectSettings_ReportsASlowHeartbeatWorkerAsOnline()
    {
        var seed = await SeedAsync();
        var registry = new WorkerRegistryService(Database.CreateFactory(), TimeProvider.System);
        var created = await registry.CreateAsync("slow-pc");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [], HeartbeatSeconds: 300)));

        // 200 seconds would be past the old fixed 180-second window.
        await using (var db = Database.CreateDbContext())
        {
            var worker = await db.Workers.SingleAsync(row => row.Id == created.Worker!.Id);
            worker.LastSeenAt = DateTimeOffset.UtcNow.AddSeconds(-200);
            await db.SaveChangesAsync();
        }

        var settings = await CreateService().GetAsync(seed.Graph.Project.Id);

        Assert.NotNull(settings);
        Assert.Contains(
            settings!.Workers!,
            worker => worker.Id == created.Worker!.Id && worker.Online);
    }

    [Fact]
    public async Task WorkerAssignments_PersistOnTheProjectAndAgent()
    {
        var seed = await SeedAsync();
        var registry = new WorkerRegistryService(Database.CreateFactory(), TimeProvider.System);
        var created = await registry.CreateAsync("erik-pc");
        Assert.True(created.Succeeded);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [])));
        var service = CreateService();

        var project = await service.UpdateProjectAsync(
            seed.Graph.Project.Id,
            new ProjectSettingsUpdate
            {
                Name = seed.Graph.Project.Name,
                RepoPath = seed.Graph.Project.RepoPath,
                DefaultBranch = seed.Graph.Project.DefaultBranch,
                BudgetUsd = 25m,
                ReviewerRoleName = "Reviewer",
                DefaultWorkerId = created.Worker!.Id
            });
        Assert.True(project.Succeeded, project.Error);
        Assert.Equal(created.Worker.Id, project.Settings!.DefaultWorkerId);
        Assert.Contains(project.Settings.Workers!, worker => worker.Id == created.Worker.Id && worker.Online);

        var agent = await service.UpdateAgentAsync(
            seed.Graph.Project.Id,
            seed.Graph.Agent.Id,
            new AgentSettingsInput
            {
                RoleId = seed.Graph.Role.Id,
                DisplayName = seed.Graph.Agent.DisplayName,
                Initials = seed.Graph.Agent.Initials,
                Color = seed.Graph.Agent.Color,
                DeskIndex = seed.Graph.Agent.DeskIndex,
                WorkerId = created.Worker.Id
            });
        Assert.True(agent.Succeeded, agent.Error);
        var assigned = Assert.Single(agent.Settings!.Agents);
        Assert.Equal(created.Worker.Id, assigned.WorkerId);
        Assert.Equal("erik-pc", assigned.WorkerName);
    }

    [Fact]
    public async Task UpdateScheduleAsync_PersistsMultipleWindowsAndComputesNextBoundaries()
    {
        var seed = await SeedAsync();
        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var service = CreateService(now: now);

        var result = await service.UpdateScheduleAsync(
            seed.Graph.Project.Id,
            new SupervisorScheduleInput
            {
                Enabled = true,
                TimeZoneId = "UTC",
                FinishInProgress = true,
                Windows =
                [
                    new SupervisorScheduleWindowInput
                    {
                        Tuesday = true,
                        Start = "10:00",
                        End = "12:00"
                    },
                    new SupervisorScheduleWindowInput
                    {
                        Tuesday = true,
                        Start = "13:00",
                        End = "16:00"
                    }
                ]
            });

        Assert.True(result.Succeeded, result.Error);
        var schedule = result.Settings!.SupervisorSchedule!;
        Assert.True(schedule.HasRow);
        Assert.True(schedule.Enabled);
        Assert.Equal("UTC", schedule.TimeZoneId);
        Assert.Equal(2, schedule.Windows.Count);
        Assert.Equal(now.AddMinutes(30), schedule.NextStartAt);
        Assert.Equal(now.AddHours(2).AddMinutes(30), schedule.NextStopAt);
        Assert.Equal(SupervisorScheduleActors.Human, schedule.UpdatedBy);

        await using var db = Database.CreateDbContext();
        var row = await db.ProjectSupervisorSchedules.AsNoTracking()
            .SingleAsync(candidate => candidate.ProjectId == seed.Graph.Project.Id);
        Assert.Equal(2, row.Windows.Count);
        Assert.Equal(SupervisorWeekday.Tuesday, row.Windows[0].Days);
        Assert.True(row.FinishInProgress);
    }

    [Fact]
    public async Task UpdateScheduleAsync_Twice_KeepsOneProjectRowAndUpdatesIt()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        var first = await service.UpdateScheduleAsync(
            seed.Graph.Project.Id,
            new SupervisorScheduleInput
            {
                Enabled = true,
                TimeZoneId = "UTC",
                Windows = [EnabledTuesdayWindow()]
            });
        Assert.True(first.Succeeded, first.Error);

        var second = await service.UpdateScheduleAsync(
            seed.Graph.Project.Id,
            new SupervisorScheduleInput
            {
                Enabled = true,
                TimeZoneId = "Europe/Prague",
                Windows =
                [
                    new SupervisorScheduleWindowInput
                    {
                        Monday = true,
                        Wednesday = true,
                        Start = "06:00",
                        End = "10:00"
                    }
                ]
            });
        Assert.True(second.Succeeded, second.Error);

        await using var db = Database.CreateDbContext();
        var rows = await db.ProjectSupervisorSchedules.AsNoTracking()
            .Where(row => row.ProjectId == seed.Graph.Project.Id)
            .ToListAsync();
        var row = Assert.Single(rows);
        Assert.Equal("Europe/Prague", row.TimeZoneId);
        Assert.Single(row.Windows);
        Assert.Equal("06:00", row.Windows[0].Start);
    }

    [Fact]
    public async Task UpdateScheduleAsync_RejectsHardStopInvalidShapesAndAnUnknownTimeZone()
    {
        var seed = await SeedAsync();
        var service = CreateService();

        var hardStop = await service.UpdateScheduleAsync(
            seed.Graph.Project.Id,
            new SupervisorScheduleInput
            {
                Enabled = true,
                TimeZoneId = "UTC",
                FinishInProgress = false,
                Windows = [EnabledTuesdayWindow()]
            });
        Assert.False(hardStop.Succeeded);
        Assert.Contains("hard stop", hardStop.Error, StringComparison.OrdinalIgnoreCase);

        var empty = await service.UpdateScheduleAsync(
            seed.Graph.Project.Id,
            new SupervisorScheduleInput
            {
                Enabled = true,
                TimeZoneId = "UTC",
                Windows = []
            });
        Assert.False(empty.Succeeded);
        Assert.Contains("at least one window", empty.Error, StringComparison.OrdinalIgnoreCase);

        var overnight = await service.UpdateScheduleAsync(
            seed.Graph.Project.Id,
            new SupervisorScheduleInput
            {
                Enabled = true,
                TimeZoneId = "UTC",
                Windows =
                [
                    new SupervisorScheduleWindowInput
                    {
                        Monday = true,
                        Start = "22:00",
                        End = "06:00"
                    }
                ]
            });
        Assert.False(overnight.Succeeded);
        Assert.Contains("overnight", overnight.Error, StringComparison.OrdinalIgnoreCase);

        var zone = await service.UpdateScheduleAsync(
            seed.Graph.Project.Id,
            new SupervisorScheduleInput
            {
                Enabled = true,
                TimeZoneId = "Not/AZone",
                Windows = [EnabledTuesdayWindow()]
            });
        Assert.False(zone.Succeeded);
        Assert.Contains("time zone", zone.Error, StringComparison.OrdinalIgnoreCase);

        await using var db = Database.CreateDbContext();
        Assert.False(await db.ProjectSupervisorSchedules.AnyAsync());
    }

    [Fact]
    public async Task UpdateScheduleAsync_KeepsProjectsIsolatedAndRefusesANonManager()
    {
        var first = await SeedAsync();
        var second = await SeedAsync(name: "Second project");
        var service = CreateService();

        var saved = await service.UpdateScheduleAsync(
            first.Graph.Project.Id,
            new SupervisorScheduleInput
            {
                Enabled = true,
                TimeZoneId = "UTC",
                Windows = [EnabledTuesdayWindow()]
            });
        Assert.True(saved.Succeeded, saved.Error);

        await using (var db = Database.CreateDbContext())
        {
            Assert.True(await db.ProjectSupervisorSchedules.AnyAsync(row => row.ProjectId == first.Graph.Project.Id));
            Assert.False(await db.ProjectSupervisorSchedules.AnyAsync(row => row.ProjectId == second.Graph.Project.Id));
        }

        var deniedService = CreateService(new DeniedAccess());
        var denied = await deniedService.UpdateScheduleAsync(
            second.Graph.Project.Id,
            new SupervisorScheduleInput
            {
                Enabled = true,
                TimeZoneId = "UTC",
                Windows = [EnabledTuesdayWindow()]
            });

        Assert.False(denied.Succeeded);
        Assert.Contains("administrator", denied.Error, StringComparison.OrdinalIgnoreCase);
        await using var verify = Database.CreateDbContext();
        Assert.False(await verify.ProjectSupervisorSchedules.AnyAsync(row => row.ProjectId == second.Graph.Project.Id));
    }

    [Fact]
    public async Task GetAsync_ShowsTheManualOverrideAndSchedulePause()
    {
        var seed = await SeedAsync();
        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var factory = Database.CreateFactory();
        await using (var db = Database.CreateDbContext())
        {
            db.ProjectSupervisorSchedules.Add(new ProjectSupervisorSchedule
            {
                ProjectId = seed.Graph.Project.Id,
                Enabled = true,
                TimeZoneId = "UTC",
                Windows = [EnabledTuesdayWindow().ToWindow()],
                FinishInProgress = true,
                ManualOverrideUntil = now.AddMinutes(30),
                CreatedAt = now.AddDays(-1),
                UpdatedAt = now.AddDays(-1),
                UpdatedBy = SupervisorScheduleActors.Human
            });
            db.ProjectLoops.Add(new ProjectLoop
            {
                ProjectId = seed.Graph.Project.Id,
                Status = LoopStatus.Paused,
                StopReason = LoopStopReason.PausedBySchedule,
                UpdatedAt = now,
                UpdatedBy = ProjectLoopActors.Scheduler
            });
            await db.SaveChangesAsync();
        }

        var settings = await CreateService(now: now).GetAsync(seed.Graph.Project.Id);

        Assert.NotNull(settings);
        var schedule = settings!.SupervisorSchedule!;
        Assert.True(schedule.ManualOverrideActive);
        Assert.Equal(now.AddMinutes(30), schedule.ManualOverrideUntil);
        Assert.True(schedule.PausedBySchedule);
        Assert.Equal(now.AddHours(2).AddMinutes(30), schedule.NextStopAt);
    }

    private static SupervisorScheduleWindowInput EnabledTuesdayWindow() => new()
    {
        Tuesday = true,
        Start = "10:00",
        End = "12:00"
    };

    private sealed class DeniedAccess : IProjectAccess
    {
        public Task<ProjectAccessDecision> CheckAsync(
            Guid projectId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.Denied(ProjectAccessError.NotMember, projectId));

        public Task<ProjectAccessDecision> CheckRunAsync(
            Guid runId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.Denied(ProjectAccessError.NotMember, Guid.Empty));

        public Task<ProjectAccessDecision> CheckAutonomySessionAsync(
            Guid sessionId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.Denied(ProjectAccessError.NotMember, Guid.Empty));

        public Task<bool> IsAdminAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(null);

        public Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<Guid>?>(new HashSet<Guid>());
    }

    [Fact]
    public async Task SettingsPage_RendersThePersistedProjectAndSavesThroughTheRealFormMethod()
    {
        var seed = await SeedAsync();

        await using var provider = CreateSettingsPageProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["ProjectId"] = seed.Graph.Project.Id
        });
        var component = await renderer.RenderAsync<ProjectSettings>(parameters);
        var html = renderer.GetHtml(component.ComponentId);

        Assert.Contains("Project settings", html);
        Assert.Contains("data-testid=\"settings-project-name\"", html);
        Assert.Contains(seed.Graph.Project.Name, html);
        Assert.Contains("data-testid=\"settings-review-mode\"", html);
        Assert.Contains("data-testid=\"settings-agent\"", html);
        Assert.Contains("Test Agent", html);
        Assert.Contains("Role library", html);
        Assert.Contains("data-testid=\"settings-knowledge-link\"", html);
        Assert.Contains($"/knowledge/{seed.Graph.Project.Id}", html);
        // The global hiring mechanism moved to Administration / Atrium settings.
        Assert.DoesNotContain("data-testid=\"settings-metrics-save\"", html);
        Assert.DoesNotContain("Evidence thresholds", html);
        Assert.Contains("data-testid=\"settings-working-hours\"", html);
        Assert.Contains("data-testid=\"settings-schedule-enabled\"", html);
        Assert.Contains("data-testid=\"settings-schedule-timezone\"", html);
        Assert.Contains("data-testid=\"settings-schedule-finish-in-progress\"", html);
        Assert.Contains("data-testid=\"settings-schedule-next\"", html);
        Assert.Contains("data-testid=\"settings-schedule-save\"", html);

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            component.Component.ProjectDraft.Name = "UI-renamed project";
            component.Component.ProjectDraft.ReviewMode = ReviewMode.Autonomous;
            await component.Component.SaveProjectAsync();
            component.Component.SupervisorScheduleDraft.Enabled = true;
            component.Component.SupervisorScheduleDraft.TimeZoneId = "UTC";
            component.Component.SupervisorScheduleDraft.Windows.Add(new SupervisorScheduleWindowInput
            {
                Tuesday = true,
                Start = "10:00",
                End = "12:00"
            });
            await component.Component.SaveScheduleAsync();
            await component.Component.RefreshUiAsync();
        });

        await using var db = Database.CreateDbContext();
        var project = await db.Projects.AsNoTracking().SingleAsync(row => row.Id == seed.Graph.Project.Id);
        Assert.Equal("UI-renamed project", project.Name);
        Assert.Equal(ReviewMode.Autonomous, project.ReviewMode);

        var schedule = await db.ProjectSupervisorSchedules.AsNoTracking()
            .SingleAsync(row => row.ProjectId == seed.Graph.Project.Id);
        Assert.True(schedule.Enabled);
        Assert.Equal("UTC", schedule.TimeZoneId);
        Assert.Single(schedule.Windows);
        Assert.Equal(SupervisorWeekday.Tuesday, schedule.Windows[0].Days);
        Assert.Equal("10:00", schedule.Windows[0].Start);
        Assert.Equal("12:00", schedule.Windows[0].End);

        var rendered = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-testid=\"settings-schedule-window\"", rendered);
        Assert.Contains("data-testid=\"settings-schedule-next\"", rendered);
        Assert.Contains("Next start", rendered);
    }

    [Fact]
    public async Task SettingsPage_WithHireRole_PreselectsTheRoleOnTheAddAgentForm()
    {
        var seed = await SeedAsync();
        var factory = Database.CreateFactory();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton(new SupervisorSignal(TimeProvider.System));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton<IOptions<SupervisorOptions>>(Options.Create(new SupervisorOptions
        {
            ReviewerRoleName = "Reviewer"
        }));
        services.AddSingleton<ProjectSettingsService>();
        services.AddSingleton(new MetricsSettingsStore(factory, TimeProvider.System));
        services.AddSingleton<AgentAtrium.Web.Services.IMetricsService>(provider =>
            new MetricsService(
                factory,
                provider.GetRequiredService<MetricsSettingsStore>(),
                TimeProvider.System));
        services.AddSingleton<AgentAtrium.Web.Services.IProjectDirectory>(new EmptyProjectDirectory());
        services.AddSingleton<AgentAtrium.Web.Services.IProjectLifecycleService>(new UnavailableLifecycleService());
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new FakeJSRuntime());
        services.AddSingleton<NavigationManager>(new StubNavigationManager());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await renderer.RenderAsync<ProjectSettings>(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.Project.Id,
                ["HireRole"] = seed.Graph.Role.Id
            }));

        Assert.Equal(seed.Graph.Role.Id, component.Component.NewAgentDraft.RoleId);
        var html = WebUtility.HtmlDecode(renderer.GetHtml(component.ComponentId));
        Assert.Contains(seed.Graph.Role.Name, html);
        // The hire link opens the add-agent form instead of only preselecting the role.
        Assert.Contains("data-testid=\"settings-add-agent-panel\" open", html);
    }

    [Fact]
    public async Task SettingsPage_RendersCzechChromeAndKeepsTheTestIds()
    {
        var seed = await SeedAsync();
        await SeedRoleLibraryAsync();
        await using var provider = CreateSettingsPageProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["ProjectId"] = seed.Graph.Project.Id
        });

        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        var previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
        string html;
        try
        {
            var czech = System.Globalization.CultureInfo.GetCultureInfo("cs");
            System.Globalization.CultureInfo.CurrentCulture = czech;
            System.Globalization.CultureInfo.CurrentUICulture = czech;

            var component = await renderer.RenderAsync<ProjectSettings>(parameters);
            html = renderer.GetHtml(component.ComponentId);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previousCulture;
            System.Globalization.CultureInfo.CurrentUICulture = previousUiCulture;
        }

        // The page copy is Czech; the automation hooks keep their English data-testid names.
        Assert.Contains("Nastavení projektu", html);
        Assert.Contains("Uložit projekt", html);
        Assert.Contains("Knihovna rolí", html);
        Assert.Contains("data-testid=\"project-settings-page\"", html);
        Assert.Contains("data-testid=\"settings-project-name\"", html);
        Assert.Contains("data-testid=\"settings-save-project\"", html);
        Assert.Contains("data-testid=\"settings-agent\"", html);
        Assert.DoesNotContain("Project settings", html);
        Assert.DoesNotContain("Save project", html);

        // The role library cards use the same Czech display helper as the reviewer picker, so the
        // persisted English identifiers never leak into the Czech page text.
        Assert.Contains("data-testid=\"settings-role\"", html);
        Assert.Contains(">Designér<", html);
        Assert.Contains(">Programátor<", html);
        Assert.Contains(">Recenzent<", html);
        Assert.Contains(">Orchestrátor<", html);
        Assert.DoesNotContain(">Designer<", html);
        Assert.DoesNotContain(">Programmer<", html);
        Assert.DoesNotContain(">Reviewer<", html);
        Assert.DoesNotContain(">Orchestrator<", html);
    }

    [Fact]
    public async Task SettingsPage_CzechCulture_RendersTheLifecycleLoadFailureInCzech()
    {
        var seed = await SeedAsync();
        await using var provider = CreateSettingsPageProvider(new ThrowingArchivedDirectory());
        await using var renderer = new ComponentTestRenderer(provider);
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["ProjectId"] = seed.Graph.Project.Id
        });

        string html;
        using (new CultureScope("cs"))
        {
            var component = await renderer.RenderAsync<ProjectSettings>(parameters);
            await renderer.Dispatcher.InvokeAsync(component.Component.OpenDeleteAsync);
            await renderer.Dispatcher.InvokeAsync(component.Component.RefreshUiAsync);
            html = renderer.GetHtml(component.ComponentId);
        }

        // The lifecycle load failure renders the catalog sentence under the English test id.
        Assert.Contains("data-testid=\"settings-error\"", html);
        Assert.Contains("Možnosti životního cyklu projektu se nepodařilo načíst z databáze.", html);
        Assert.DoesNotContain("The project lifecycle options could not be read from the database.", html);
    }

    [Fact]
    public async Task UpdateProjectAsync_WithSharedAndTeamReviewerRoles_PersistsTheSharedReviewer()
    {
        var seed = await SeedAsync();
        var roles = await SeedTeamRolesAsync(seed.Graph.Project.Id);
        var service = CreateService();

        var result = await service.UpdateProjectAsync(
            seed.Graph.Project.Id,
            new ProjectSettingsUpdate
            {
                Name = seed.Graph.Project.Name,
                RepoPath = seed.Graph.Project.RepoPath,
                DefaultBranch = "dev",
                BudgetUsd = 25m,
                DailyBudgetUsd = null,
                ReviewMode = ReviewMode.Human,
                ReviewerRoleName = "Reviewer"
            });

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("Reviewer", result.Settings!.ReviewerRoleName);

        await using var db = Database.CreateDbContext();
        var project = await db.Projects.AsNoTracking().SingleAsync(row => row.Id == seed.Graph.Project.Id);
        Assert.Equal("Reviewer", project.ReviewerRoleName);

        // The shared Reviewer won; neither the project's own team Reviewer nor the foreign team
        // Reviewer was borrowed.
        var shared = await db.Roles.AsNoTracking().SingleAsync(row => row.Id == seed.Reviewer.Id);
        Assert.Null(shared.TeamId);
        Assert.Equal("reviewer", shared.AgentName);
        var ownTeam = await db.Roles.AsNoTracking().SingleAsync(row => row.Id == roles.OwnReviewerRoleId);
        Assert.Equal(roles.OwnTeamId, ownTeam.TeamId);
        var foreign = await db.Roles.AsNoTracking().SingleAsync(row => row.Id == roles.ForeignReviewerRoleId);
        Assert.Equal(roles.ForeignTeamId, foreign.TeamId);
    }

    [Fact]
    public async Task GetAsync_ListsSharedAndOwnTeamRoles_ButNoForeignTeamRole()
    {
        var seed = await SeedAsync();
        var roles = await SeedTeamRolesAsync(seed.Graph.Project.Id);

        var view = await CreateService().GetAsync(seed.Graph.Project.Id);

        Assert.NotNull(view);
        var roleIds = view!.Roles.Select(role => role.Id).ToHashSet();
        Assert.Contains(seed.Reviewer.Id, roleIds);
        Assert.Contains(seed.Graph.Role.Id, roleIds);
        Assert.Contains(roles.OwnReviewerRoleId, roleIds);
        Assert.Contains(roles.CopywriterRoleId, roleIds);
        Assert.DoesNotContain(roles.ForeignReviewerRoleId, roleIds);
        Assert.DoesNotContain(roles.ForeignProgrammerRoleId, roleIds);
        Assert.DoesNotContain(roles.ForeignDesignerRoleId, roleIds);

        Assert.Null(view.Roles.Single(role => role.Id == seed.Reviewer.Id).TeamId);
        Assert.Equal(roles.OwnTeamId, view.Roles.Single(role => role.Id == roles.OwnReviewerRoleId).TeamId);
    }

    [Fact]
    public async Task SettingsPage_OffersOwnTeamRolesOnly_AndDefaultsTheNewAgentRoleToShared()
    {
        var seed = await SeedAsync();
        var roles = await SeedTeamRolesAsync(seed.Graph.Project.Id);
        await using var provider = CreateSettingsPageProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await renderer.RenderAsync<ProjectSettings>(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.Project.Id
            }));

        // The add-agent default is a shared role, never a team role of this or another project.
        var defaultRoleId = component.Component.NewAgentDraft.RoleId;
        Assert.NotEqual(Guid.Empty, defaultRoleId);
        Assert.NotEqual(roles.OwnReviewerRoleId, defaultRoleId);
        Assert.NotEqual(roles.ForeignReviewerRoleId, defaultRoleId);
        await using (var db = Database.CreateDbContext())
        {
            var defaultRole = await db.Roles.AsNoTracking().SingleAsync(role => role.Id == defaultRoleId);
            Assert.Null(defaultRole.TeamId);
        }

        var html = renderer.GetHtml(component.ComponentId);

        // The agent role pickers offer the own team role and never a foreign team role.
        Assert.Contains($"value=\"{roles.CopywriterRoleId}\"", html);
        Assert.DoesNotContain(roles.ForeignReviewerRoleId.ToString(), html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(roles.ForeignProgrammerRoleId.ToString(), html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(roles.ForeignDesignerRoleId.ToString(), html, StringComparison.OrdinalIgnoreCase);

        // The reviewer picker is shared-only: one Reviewer option, no team-scoped role.
        var reviewerSelect = SliceBetween(html, "data-testid=\"settings-reviewer-role\"", "</select>");
        Assert.Equal(1, CountOccurrences(reviewerSelect, "<option value=\"Reviewer\""));
        Assert.Contains($">{UiText.Roles.Display("Reviewer")}<", reviewerSelect);
        Assert.DoesNotContain("Copywriter", reviewerSelect);
        Assert.DoesNotContain("foreign", reviewerSelect, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AddUpdateAgentAndSaveRole_CannotUseAnotherProjectsTeamRole()
    {
        var seed = await SeedAsync();
        var roles = await SeedTeamRolesAsync(seed.Graph.Project.Id);
        var service = CreateService();

        var added = await service.AddAgentAsync(
            seed.Graph.Project.Id,
            new AgentSettingsInput
            {
                RoleId = roles.ForeignProgrammerRoleId,
                DisplayName = "Stolen Programmer",
                Initials = "SP",
                Color = "#94a3b8",
                DeskIndex = 5,
                Avatar = AgentAvatars.Default.Id
            });
        Assert.False(added.Succeeded);
        Assert.Equal(UiText.Messages.ChooseExistingRole, added.Error);

        var updated = await service.UpdateAgentAsync(
            seed.Graph.Project.Id,
            seed.Graph.Agent.Id,
            new AgentSettingsInput
            {
                RoleId = roles.ForeignReviewerRoleId,
                DisplayName = seed.Graph.Agent.DisplayName,
                Initials = seed.Graph.Agent.Initials,
                Color = seed.Graph.Agent.Color,
                DeskIndex = seed.Graph.Agent.DeskIndex,
                Avatar = AgentAvatars.Default.Id
            });
        Assert.False(updated.Succeeded);
        Assert.Equal(UiText.Messages.ChooseExistingRole, updated.Error);

        var saved = await service.UpdateRoleAsync(
            seed.Graph.Project.Id,
            roles.ForeignReviewerRoleId,
            new RoleSettingsInput
            {
                AgentName = "hijacked-reviewer",
                SystemPrompt = "Hijacked.",
                PermissionsJson = "{}"
            });
        Assert.False(saved.Succeeded);
        Assert.Equal(UiText.Messages.RoleGoneGeneric, saved.Error);

        // The hire flow is a settings write path too, so it refuses the same foreign role id.
        var hired = await service.HireAgentAsync(
            seed.Graph.Project.Id,
            new HireAgentInput
            {
                RoleId = roles.ForeignProgrammerRoleId,
                DisplayName = "Stolen Hire",
                Avatar = AgentAvatars.Default.Id
            });
        Assert.False(hired.Succeeded);
        Assert.Equal(UiText.Messages.ChooseExistingRole, hired.Error);

        await using var db = Database.CreateDbContext();
        Assert.False(await db.Agents.AnyAsync(agent => agent.DisplayName == "Stolen Programmer"));
        Assert.False(await db.Agents.AnyAsync(agent => agent.DisplayName == "Stolen Hire"));
        var agent = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == seed.Graph.Agent.Id);
        Assert.Equal(seed.Graph.Role.Id, agent.RoleId);
        var foreign = await db.Roles.AsNoTracking().SingleAsync(row => row.Id == roles.ForeignReviewerRoleId);
        Assert.Equal("foreign-reviewer", foreign.AgentName);
        Assert.Equal(roles.ForeignTeamId, foreign.TeamId);
    }

    [Fact]
    public async Task SettingsPage_AsANonManager_RendersTheForbiddenStateWithoutWorkingHours()
    {
        var seed = await SeedAsync();
        await using var provider = CreateSettingsPageProvider(access: new DeniedAccess());
        await using var renderer = new ComponentTestRenderer(provider);

        var component = await renderer.RenderAsync<ProjectSettings>(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.Project.Id
            }));

        var html = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-testid=\"settings-forbidden\"", html);
        Assert.DoesNotContain("data-testid=\"settings-working-hours\"", html);
    }

    [Fact]
    public async Task SettingsPage_ShowsTheManualOverrideAndSchedulePause()
    {
        var seed = await SeedAsync();
        var until = DateTimeOffset.UtcNow.AddMinutes(30);
        await using (var db = Database.CreateDbContext())
        {
            db.ProjectSupervisorSchedules.Add(new ProjectSupervisorSchedule
            {
                ProjectId = seed.Graph.Project.Id,
                Enabled = true,
                TimeZoneId = "UTC",
                Windows = [EnabledTuesdayWindow().ToWindow()],
                FinishInProgress = true,
                ManualOverrideUntil = until,
                CreatedAt = until.AddDays(-1),
                UpdatedAt = until.AddDays(-1),
                UpdatedBy = SupervisorScheduleActors.Human
            });
            db.ProjectLoops.Add(new ProjectLoop
            {
                ProjectId = seed.Graph.Project.Id,
                Status = LoopStatus.Paused,
                StopReason = LoopStopReason.PausedBySchedule,
                UpdatedAt = until,
                UpdatedBy = ProjectLoopActors.Scheduler
            });
            await db.SaveChangesAsync();
        }

        await using var provider = CreateSettingsPageProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await renderer.RenderAsync<ProjectSettings>(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                ["ProjectId"] = seed.Graph.Project.Id
            }));

        var html = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-testid=\"settings-schedule-override\"", html);
        Assert.Contains("Manual override until", html);
        Assert.Contains("data-testid=\"settings-schedule-paused\"", html);
        Assert.Contains("paused outside working hours", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UpdateProjectAsync_PersistsPublishPolicyAndValidatesBounds()
    {
        var seed = await SeedAsync();
        var service = CreateService();
        var projectId = seed.Graph.Project.Id;

        var saved = await service.UpdateProjectAsync(
            projectId,
            new ProjectSettingsUpdate
            {
                Name = seed.Graph.Project.Name,
                RepoPath = seed.Graph.Project.RepoPath,
                DefaultBranch = seed.Graph.Project.DefaultBranch,
                ReviewerRoleName = "Reviewer",
                PublishPolicy = PublishPolicy.Rapid,
                PublishBatchMinCommits = 3,
                PublishBatchMaxAgeMinutes = 90
            });

        Assert.True(saved.Succeeded, saved.Error);
        Assert.Equal(PublishPolicy.Rapid, saved.Settings!.PublishPolicy);
        Assert.Equal(3, saved.Settings.PublishBatchMinCommits);
        Assert.Equal(90, saved.Settings.PublishBatchMaxAgeMinutes);

        await using (var db = Database.CreateDbContext())
        {
            var persisted = await db.Projects.AsNoTracking().SingleAsync(row => row.Id == projectId);
            Assert.Equal(PublishPolicy.Rapid, persisted.PublishPolicy);
            Assert.Equal(3, persisted.PublishBatchMinCommits);
            Assert.Equal(90, persisted.PublishBatchMaxAgeMinutes);
        }

        var invalidMin = await service.UpdateProjectAsync(
            projectId,
            new ProjectSettingsUpdate
            {
                Name = seed.Graph.Project.Name,
                RepoPath = seed.Graph.Project.RepoPath,
                DefaultBranch = seed.Graph.Project.DefaultBranch,
                ReviewerRoleName = "Reviewer",
                PublishPolicy = PublishPolicy.Rapid,
                PublishBatchMinCommits = 0,
                PublishBatchMaxAgeMinutes = 90
            });
        Assert.False(invalidMin.Succeeded);
        Assert.Equal("publish_min_commits_invalid", invalidMin.Code);
        Assert.Contains("between 1 and 100", invalidMin.Error);

        var invalidAge = await service.UpdateProjectAsync(
            projectId,
            new ProjectSettingsUpdate
            {
                Name = seed.Graph.Project.Name,
                RepoPath = seed.Graph.Project.RepoPath,
                DefaultBranch = seed.Graph.Project.DefaultBranch,
                ReviewerRoleName = "Reviewer",
                PublishPolicy = PublishPolicy.Rapid,
                PublishBatchMinCommits = 3,
                PublishBatchMaxAgeMinutes = 1441
            });
        Assert.False(invalidAge.Succeeded);
        Assert.Equal("publish_max_age_invalid", invalidAge.Code);

        var invalidPolicy = await service.UpdateProjectAsync(
            projectId,
            new ProjectSettingsUpdate
            {
                Name = seed.Graph.Project.Name,
                RepoPath = seed.Graph.Project.RepoPath,
                DefaultBranch = seed.Graph.Project.DefaultBranch,
                ReviewerRoleName = "Reviewer",
                PublishPolicy = (PublishPolicy)99,
                PublishBatchMinCommits = 3,
                PublishBatchMaxAgeMinutes = 90
            });
        Assert.False(invalidPolicy.Succeeded);
        Assert.Equal("publish_policy_invalid", invalidPolicy.Code);

        await using (var db = Database.CreateDbContext())
        {
            var persisted = await db.Projects.AsNoTracking().SingleAsync(row => row.Id == projectId);
            Assert.Equal(PublishPolicy.Rapid, persisted.PublishPolicy);
            Assert.Equal(3, persisted.PublishBatchMinCommits);
            Assert.Equal(90, persisted.PublishBatchMaxAgeMinutes);
        }
    }

    [Fact]
    public async Task SettingsPage_RendersBatchStatus_PersistsPolicy_AndPublishNowUpdatesDurableState()
    {
        var seed = await SeedAsync();
        var now = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
        var oldest = now.AddMinutes(-4);
        var worker = new WorkerNode
        {
            Name = "settings-publish-worker",
            TokenHash = WorkerTokens.Hash(Guid.NewGuid().ToString("N")),
            LastSeenAt = now
        };
        await using (var db = Database.CreateDbContext())
        {
            db.Workers.Add(worker);
            var project = await db.Projects.SingleAsync(row => row.Id == seed.Graph.Project.Id);
            project.DefaultWorkerId = worker.Id;
            project.PublishPolicy = PublishPolicy.Rapid;
            project.PublishBatchMinCommits = 5;
            project.PublishBatchMaxAgeMinutes = 60;
            db.ProjectSyncStates.Add(new ProjectSyncStateRecord
            {
                ProjectId = project.Id,
                WorkerId = worker.Id,
                State = ProjectSyncState.Batching,
                Message = "Rapid batch is waiting.",
                OccurredAt = now,
                PublishPolicy = PublishPolicy.Rapid,
                PendingCommitCount = 3,
                OldestPendingCommitAt = oldest,
                WaitingReason = "Rapid batch is waiting: 3/5 unpublished commit(s).",
                NextTriggerAt = oldest.AddMinutes(60),
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        var before = new ProjectCheckoutStatus(
            ProjectCheckoutState.Ready,
            "dev",
            "dev",
            "1111111111111111111111111111111111111111",
            "refs/remotes/origin/dev",
            "2222222222222222222222222222222222222222",
            1,
            0,
            null,
            oldest);
        var checkout = new SettingsFakeCheckout(before);
        checkout.Results.Enqueue(SettingsResult(ProjectSyncOutcome.UpToDate, before));
        checkout.Results.Enqueue(SettingsResult(
            ProjectSyncOutcome.AutoSyncBranchReplaced,
            before,
            created: ["chore/auto-sync-settings"],
            active: ["chore/auto-sync-settings"]));
        var forge = new SettingsFakeForge();
        forge.PublishResults.Enqueue(new WorkerAutoSyncPublishResult(
            "chore/auto-sync-settings",
            "https://example.test/pr/88",
            88,
            CreatedPullRequest: true,
            Pushed: true));
        var factory = Database.CreateFactory();
        var syncService = new ProjectSyncService(
            factory,
            checkout,
            forge,
            new ProjectSyncStateStore(),
            new ManualTimeProvider(now),
            Options.Create(new ProjectSyncOptions { Enabled = true }),
            NullLogger<ProjectSyncService>.Instance);

        await using var provider = CreateSettingsPageProvider(sync: syncService);
        await using var renderer = new ComponentTestRenderer(provider);
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["ProjectId"] = seed.Graph.Project.Id
        });
        var component = await renderer.RenderAsync<ProjectSettings>(parameters);
        var html = renderer.GetHtml(component.ComponentId);

        Assert.Contains("data-testid=\"settings-publish-policy\"", html);
        Assert.Contains("data-testid=\"settings-publish-min-commits\"", html);
        Assert.Contains("data-testid=\"settings-publish-max-age\"", html);
        Assert.Contains("data-testid=\"settings-publish-batch\"", html);
        Assert.Contains("data-publish-policy=\"Rapid\"", html);
        Assert.Contains("data-pending=\"3\"", html);
        Assert.Contains("data-sync-state=\"Batching\"", html);
        Assert.Contains("Rapid batch is waiting: 3/5 unpublished commit(s).", html);
        Assert.Contains("data-testid=\"settings-publish-now\"", WebUtility.HtmlDecode(html));
        Assert.Contains("Publish now", WebUtility.HtmlDecode(html));

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            component.Component.ProjectDraft.PublishPolicy = PublishPolicy.Rapid;
            component.Component.ProjectDraft.PublishBatchMinCommits = 4;
            component.Component.ProjectDraft.PublishBatchMaxAgeMinutes = 45;
            await component.Component.SaveProjectAsync();
            await component.Component.PublishNowAsync();
            await component.Component.RefreshUiAsync();
        });

        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.AsNoTracking()
                .SingleAsync(row => row.Id == seed.Graph.Project.Id);
            Assert.Equal(PublishPolicy.Rapid, project.PublishPolicy);
            Assert.Equal(4, project.PublishBatchMinCommits);
            Assert.Equal(45, project.PublishBatchMaxAgeMinutes);

            var row = await db.ProjectSyncStates.AsNoTracking()
                .SingleAsync(state => state.ProjectId == project.Id);
            Assert.Equal(ProjectSyncState.Published, row.State);
            Assert.Equal(PublishBatchTrigger.Manual, row.LastTrigger);
            Assert.NotNull(row.ManualPublishCompletedAt);
            Assert.Equal("https://example.test/pr/88", row.PullRequestUrl);
        }

        Assert.Equal(1, forge.PublishCalls);
        var rendered = WebUtility.HtmlDecode(renderer.GetHtml(component.ComponentId));
        Assert.Contains("data-testid=\"settings-publish-state\"", rendered);
        Assert.Contains("data-sync-state=\"Published\"", rendered);
        Assert.Contains("https://example.test/pr/88", rendered);
    }

    private ServiceProvider CreateSettingsPageProvider(
        IProjectDirectory? directory = null,
        IProjectAccess? access = null,
        ProjectSyncService? sync = null)
    {
        var factory = Database.CreateFactory();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton(new SupervisorSignal(TimeProvider.System));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton<IOptions<SupervisorOptions>>(Options.Create(new SupervisorOptions
        {
            ReviewerRoleName = "Reviewer"
        }));
        if (access is not null)
        {
            services.AddSingleton(access);
        }

        if (sync is not null)
        {
            services.AddSingleton(sync);
        }

        services.AddSingleton<ProjectSettingsService>();
        services.AddSingleton(new MetricsSettingsStore(factory, TimeProvider.System));
        services.AddSingleton<AgentAtrium.Web.Services.IMetricsService>(provider =>
            new MetricsService(
                factory,
                provider.GetRequiredService<MetricsSettingsStore>(),
                TimeProvider.System));
        services.AddSingleton(ProjectLifecycleTestSupport.CreateService(factory, TimeProvider.System));
        services.AddSingleton<AgentAtrium.Web.Services.IProjectDirectory>(directory ?? new EmptyProjectDirectory());
        services.AddSingleton<AgentAtrium.Web.Services.IProjectLifecycleService>(new UnavailableLifecycleService());
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new FakeJSRuntime());
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        return services.BuildServiceProvider();
    }

    private ProjectSettingsService CreateService(
        IProjectAccess? access = null,
        DateTimeOffset? now = null)
    {
        var factory = Database.CreateFactory();
        var provider = now is { } fixedNow
            ? new ManualTimeProvider(fixedNow)
            : TimeProvider.System;
        return new(
            factory,
            new SupervisorSignal(provider),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            Options.Create(new SupervisorOptions { ReviewerRoleName = "Reviewer" }),
            provider,
            access,
            new SupervisorScheduleStore(factory, provider));
    }

    private async Task<SettingsSeed> SeedAsync(string? name = null)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        var reviewer = await db.Roles.SingleOrDefaultAsync(role => role.Name == "Reviewer");
        if (reviewer is null)
        {
            reviewer = new Role
            {
                Name = "Reviewer",
                AgentName = "reviewer",
                Model = "fake/fake-model",
                SystemPrompt = "Review read only.",
                PermissionsJson = """{"edit":"deny","shell":"deny"}"""
            };
            db.Roles.Add(reviewer);
        }
        var project = await db.Projects.SingleAsync(row => row.Id == graph.Project.Id);
        if (name is not null)
        {
            project.Name = name;
        }

        project.ReviewerRoleName = "Reviewer";
        graph.Role.Model = "fake/role-model";
        await db.SaveChangesAsync();
        return new SettingsSeed(graph, reviewer);
    }

    private sealed record SettingsSeed(TaskGraph Graph, Role Reviewer);

    private static ProjectSyncResult SettingsResult(
        ProjectSyncOutcome outcome,
        ProjectCheckoutStatus checkout,
        IReadOnlyList<string>? created = null,
        IReadOnlyList<string>? active = null) =>
        new(
            outcome,
            ProjectSyncBlocker.None,
            null,
            checkout,
            checkout,
            [],
            created ?? [],
            [],
            [],
            [],
            active ?? []);

    private sealed class SettingsFakeCheckout(ProjectCheckoutStatus inspect) : IProjectCheckoutSyncService
    {
        public Queue<ProjectSyncResult> Results { get; } = new();

        public Task<ProjectCheckoutStatus> InspectAsync(
            Project project,
            Guid? workerId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(inspect);

        public Task<ProjectSyncResult> SynchronizeAsync(
            Project project,
            bool replaceStaleAutoSyncBranches,
            Guid? workerId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Results.Dequeue());
    }

    private sealed class SettingsFakeForge : IAutoSyncForge
    {
        public Queue<WorkerAutoSyncPublishResult> PublishResults { get; } = new();
        public int PublishCalls { get; private set; }

        public Task<WorkerAutoSyncPublishResult> PublishAsync(
            Guid workerId,
            WorkerAutoSyncPublishRequest request,
            CancellationToken cancellationToken = default)
        {
            PublishCalls++;
            return Task.FromResult(PublishResults.Dequeue());
        }

        public Task<WorkerAutoSyncSupersedeResult> SupersedeAsync(
            Guid workerId,
            WorkerAutoSyncSupersedeRequest request,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Supersede was not expected in this test.");
    }

    /// <summary>
    /// Adds a default team with a Reviewer and a Copywriter role to the seeded project, and a
    /// second project whose team owns Reviewer, Programmer and Designer roles. Role names may
    /// repeat across the shared and the team scopes; only the scope separates them.
    /// </summary>
    private async Task<TeamRoleSeed> SeedTeamRolesAsync(Guid projectId)
    {
        await using var db = Database.CreateDbContext();
        var project = await db.Projects.SingleAsync(row => row.Id == projectId);
        var now = DateTimeOffset.UtcNow;

        var ownTeam = new Team
        {
            Project = project,
            Name = Team.DefaultName,
            Slug = Team.DefaultSlug,
            Color = Team.DefaultColor,
            IsDefault = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        var ownReviewer = TeamRole(ownTeam, "Reviewer", "team-reviewer", "An own team Reviewer role.");
        var copywriter = TeamRole(ownTeam, "Copywriter", "copywriter", "An own team Copywriter role.");

        var foreignProject = new Project
        {
            Name = $"foreign-project-{Guid.NewGuid():N}",
            RepoPath = "/tmp/foreign-project",
            DefaultBranch = "dev",
            CreatedAt = now
        };
        var foreignTeam = new Team
        {
            Project = foreignProject,
            Name = "Delivery",
            Slug = "delivery",
            Color = "#f472b6",
            IsDefault = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        var foreignReviewer = TeamRole(foreignTeam, "Reviewer", "foreign-reviewer", "A foreign Reviewer role.");
        var foreignProgrammer = TeamRole(foreignTeam, "Programmer", "foreign-programmer", "A foreign Programmer role.");
        var foreignDesigner = TeamRole(foreignTeam, "Designer", "foreign-designer", "A foreign Designer role.");

        db.Teams.Add(ownTeam);
        db.Projects.Add(foreignProject);
        db.Teams.Add(foreignTeam);
        db.Roles.AddRange(ownReviewer, copywriter, foreignReviewer, foreignProgrammer, foreignDesigner);
        await db.SaveChangesAsync();

        return new TeamRoleSeed(
            ownTeam.Id,
            ownReviewer.Id,
            copywriter.Id,
            foreignProject.Id,
            foreignTeam.Id,
            foreignReviewer.Id,
            foreignProgrammer.Id,
            foreignDesigner.Id);

        static Role TeamRole(Team team, string name, string agentName, string prompt) => new()
        {
            Name = name,
            AgentName = agentName,
            SystemPrompt = prompt,
            PermissionsJson = "{}",
            Team = team
        };
    }

    private sealed record TeamRoleSeed(
        Guid OwnTeamId,
        Guid OwnReviewerRoleId,
        Guid CopywriterRoleId,
        Guid ForeignProjectId,
        Guid ForeignTeamId,
        Guid ForeignReviewerRoleId,
        Guid ForeignProgrammerRoleId,
        Guid ForeignDesignerRoleId);

    private static string SliceBetween(string html, string startMarker, string endMarker)
    {
        var start = html.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"The marker '{startMarker}' was not rendered.");
        var end = html.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"The marker '{endMarker}' was not rendered after '{startMarker}'.");
        return html[start..end];
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    /// <summary>Adds the seeded role library names the production seed installs on first start.</summary>
    private async Task SeedRoleLibraryAsync()
    {
        await using var db = Database.CreateDbContext();
        var existing = await db.Roles.Select(role => role.Name).ToListAsync();
        foreach (var name in new[] { "Orchestrator", "Designer", "Programmer" })
        {
            if (existing.Contains(name, StringComparer.Ordinal))
            {
                continue;
            }

            db.Roles.Add(new Role
            {
                Name = name,
                AgentName = name.ToLowerInvariant(),
                SystemPrompt = $"{name} test role.",
                PermissionsJson = "{}"
            });
        }

        await db.SaveChangesAsync();
    }

    /// <summary>Active projects load; the archived half of the lifecycle options fails.</summary>
    private sealed class ThrowingArchivedDirectory : IProjectDirectory
    {
        public Task<IReadOnlyList<ProjectOption>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProjectOption>>(
            [
                new ProjectOption(Guid.NewGuid(), "Alpha", "D:/repos/Alpha", "dev", "D:/worktrees")
            ]);

        public Task<IReadOnlyList<ProjectOption>> ListArchivedAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<IReadOnlyList<ProjectOption>>(
                new InvalidOperationException("archived projects are unavailable"));
    }

    /// <summary>Applies one UI culture for the duration of the call and restores the previous one.</summary>
    private sealed class CultureScope : IDisposable
    {
        private readonly System.Globalization.CultureInfo _previousCulture;
        private readonly System.Globalization.CultureInfo _previousUiCulture;

        public CultureScope(string culture)
        {
            var resolved = System.Globalization.CultureInfo.GetCultureInfo(culture);
            _previousCulture = System.Globalization.CultureInfo.CurrentCulture;
            _previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
            System.Globalization.CultureInfo.CurrentCulture = resolved;
            System.Globalization.CultureInfo.CurrentUICulture = resolved;
        }

        public void Dispose()
        {
            System.Globalization.CultureInfo.CurrentCulture = _previousCulture;
            System.Globalization.CultureInfo.CurrentUICulture = _previousUiCulture;
        }
    }
}
