using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>The board's new-task panel writes a Ready task that the supervisor can claim.</summary>
[Collection(DatabaseCollection.Name)]
public sealed class TaskServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task CreateAsync_PersistsAReadyTaskWithTheChosenRoleAndPriority()
    {
        await Database.SeedAsync();
        Guid projectId;
        Guid programmerRoleId;

        await using (var db = Database.CreateDbContext())
        {
            projectId = await db.Projects.Select(project => project.Id).SingleAsync();
            programmerRoleId = await db.Roles
                .Where(role => role.Name == "Programmer")
                .Select(role => role.Id)
                .SingleAsync();
        }

        var service = new TaskService(Database.CreateFactory(), TimeProvider.System);
        var form = await service.GetFormAsync(projectId);
        Assert.Contains(form.Roles, role => role.RoleId == programmerRoleId && role.AgentName == "Milo");

        var result = await service.CreateAsync(projectId, new TaskCreateInput
        {
            Title = "Add a verified health endpoint",
            Description = "Expose /healthz and return 200.",
            AcceptanceCriteria = "The endpoint returns 200 and the verify command passes.",
            RoleId = programmerRoleId,
            Priority = 2,
            MaxAttempts = 4,
            BudgetUsd = 2.50m
        });

        Assert.True(result.Succeeded, result.Error);
        Assert.NotNull(result.TaskId);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == result.TaskId);
        Assert.Equal(projectId, task.ProjectId);
        Assert.Equal(programmerRoleId, task.RoleId);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(2, task.Priority);
        Assert.Equal(0, task.Attempts);
        Assert.Equal(4, task.MaxAttempts);
        Assert.Equal(2.50m, task.BudgetUsd);
        Assert.NotEqual(default, task.AvailableAt);
        Assert.Equal("Add a verified health endpoint", task.Title);
    }

    [Fact]
    public async Task CreateAsync_RecordsTheAuthenticatedCreatorAndTheProject()
    {
        await Database.SeedAsync();
        Guid projectId;
        Guid programmerRoleId;
        Guid accountId;

        await using (var db = Database.CreateDbContext())
        {
            projectId = await db.Projects.Select(project => project.Id).SingleAsync();
            programmerRoleId = await db.Roles
                .Where(role => role.Name == "Programmer")
                .Select(role => role.Id)
                .SingleAsync();

            var account = new Account
            {
                DisplayName = "Member",
                Email = "member@example.test",
                NormalizedEmail = "member@example.test",
                PasswordHash = "not-used-by-this-test",
                SecurityStamp = Guid.NewGuid().ToString("N")
            };
            db.Accounts.Add(account);
            db.ProjectMemberships.Add(new ProjectMembership
            {
                ProjectId = projectId,
                Account = account,
                CanReview = false
            });
            await db.SaveChangesAsync();
            accountId = account.Id;
        }

        var access = new ProjectAccessService(
            Database.CreateFactory(),
            new FixedCurrentAccount(accountId));
        var service = new TaskService(Database.CreateFactory(), TimeProvider.System, access);
        var result = await service.CreateAsync(projectId, new TaskCreateInput
        {
            Title = "Member task",
            Description = "Submitted by a project member.",
            AcceptanceCriteria = "The row records the creator and project.",
            RoleId = programmerRoleId,
            Priority = 2,
            BudgetUsd = 4m
        });

        Assert.True(result.Succeeded, result.Error);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == result.TaskId);
        Assert.Equal(projectId, task.ProjectId);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(accountId, task.CreatedByAccountId);
        Assert.Equal(accountId, task.OwnerAccountId);
    }

    private sealed class FixedCurrentAccount(Guid accountId) : ICurrentAccount
    {
        public Task<CurrentAccountIdentity?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CurrentAccountIdentity?>(
                new CurrentAccountIdentity(accountId, IsMachine: false));
    }

    [Fact]
    public async Task CreateAsync_RejectsANegativeTaskBudget()
    {
        await Database.SeedAsync();
        Guid projectId;
        Guid programmerRoleId;

        await using (var db = Database.CreateDbContext())
        {
            projectId = await db.Projects.Select(project => project.Id).SingleAsync();
            programmerRoleId = await db.Roles
                .Where(role => role.Name == "Programmer")
                .Select(role => role.Id)
                .SingleAsync();
        }

        var service = new TaskService(Database.CreateFactory(), TimeProvider.System);
        var result = await service.CreateAsync(projectId, new TaskCreateInput
        {
            Title = "Negative budget",
            Description = "x",
            AcceptanceCriteria = "x",
            RoleId = programmerRoleId,
            BudgetUsd = -0.01m
        });

        Assert.False(result.Succeeded);
        Assert.Contains("zero or greater", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Null(result.TaskId);

        await using var verify = Database.CreateDbContext();
        Assert.False(await verify.TaskItems.AnyAsync(task => task.Title == "Negative budget"));
    }

    [Fact]
    public async Task CreateAsync_RejectsBlankFieldsAndARoleWithoutAnAgent()
    {
        await Database.SeedAsync();
        Guid projectId;
        Guid orphanRoleId;

        await using (var db = Database.CreateDbContext())
        {
            projectId = await db.Projects.Select(project => project.Id).SingleAsync();
            var role = new Role
            {
                Name = $"orphan-{Guid.NewGuid():N}",
                AgentName = "orphan",
                SystemPrompt = "test",
                PermissionsJson = "{}"
            };
            db.Roles.Add(role);
            await db.SaveChangesAsync();
            orphanRoleId = role.Id;
        }

        var service = new TaskService(Database.CreateFactory(), TimeProvider.System);
        var blank = await service.CreateAsync(projectId, new TaskCreateInput
        {
            Title = " ",
            Description = "x",
            AcceptanceCriteria = "x",
            RoleId = orphanRoleId
        });
        Assert.False(blank.Succeeded);

        var orphan = await service.CreateAsync(projectId, new TaskCreateInput
        {
            Title = "No agent",
            Description = "x",
            AcceptanceCriteria = "x",
            RoleId = orphanRoleId
        });
        Assert.False(orphan.Succeeded);
        Assert.Contains("no agent", orphan.Error, StringComparison.OrdinalIgnoreCase);

        await using var verify = Database.CreateDbContext();
        Assert.False(await verify.TaskItems.AnyAsync(task => task.Title == "No agent"));
    }

    [Fact]
    public async Task UpdatePriorityAsync_PersistsTheNewPriorityForAnActiveTask()
    {
        await Database.SeedAsync();
        var (projectId, taskId) = await AddTaskAsync(WorkItemStatus.Ready, priority: 3);

        var service = new TaskService(Database.CreateFactory(), TimeProvider.System);
        var result = await service.UpdatePriorityAsync(projectId, taskId, 1);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(1, result.CurrentPriority);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == taskId);
        Assert.Equal(1, task.Priority);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
    }

    [Fact]
    public async Task UpdatePriorityAsync_AcceptsEveryActiveStatus()
    {
        await Database.SeedAsync();

        foreach (var status in new[]
                 {
                     WorkItemStatus.Backlog,
                     WorkItemStatus.Ready,
                     WorkItemStatus.Running,
                     WorkItemStatus.Review,
                     WorkItemStatus.Blocked
                 })
        {
            var (projectId, taskId) = await AddTaskAsync(status, priority: 4);
            var service = new TaskService(Database.CreateFactory(), TimeProvider.System);

            var result = await service.UpdatePriorityAsync(projectId, taskId, 2);

            Assert.True(result.Succeeded, $"{status}: {result.Error}");
            await using var verify = Database.CreateDbContext();
            Assert.Equal(2, (await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == taskId)).Priority);
        }
    }

    [Fact]
    public async Task UpdatePriorityAsync_RejectsPriorityOutsideOneToFive()
    {
        await Database.SeedAsync();
        var (projectId, taskId) = await AddTaskAsync(WorkItemStatus.Ready, priority: 2);
        var service = new TaskService(Database.CreateFactory(), TimeProvider.System);

        foreach (var invalid in new[] { 0, 6, -1, 99 })
        {
            var result = await service.UpdatePriorityAsync(projectId, taskId, invalid);

            Assert.Equal(TaskPriorityOutcome.Invalid, result.Outcome);
            Assert.Contains("between 1", result.Error);
        }

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == taskId);
        Assert.Equal(2, task.Priority);
    }

    [Fact]
    public async Task UpdatePriorityAsync_RejectsAnUnknownTaskOrOneFromAnotherProject()
    {
        await Database.SeedAsync();
        Guid seededProjectId;
        Guid otherProjectId;
        Guid otherTaskId;

        await using (var db = Database.CreateDbContext())
        {
            seededProjectId = await db.Projects.Select(project => project.Id).SingleAsync();
            var otherProject = new Project
            {
                Name = $"other-{Guid.NewGuid():N}",
                RepoPath = "/tmp/other"
            };
            db.Projects.Add(otherProject);
            var otherTask = new TaskItem
            {
                ProjectId = otherProject.Id,
                Title = "Another project's task",
                Description = "desc",
                AcceptanceCriteria = "done",
                Status = WorkItemStatus.Ready,
                Priority = 3,
                MaxAttempts = 3
            };
            db.TaskItems.Add(otherTask);
            await db.SaveChangesAsync();
            otherProjectId = otherProject.Id;
            otherTaskId = otherTask.Id;
        }

        var service = new TaskService(Database.CreateFactory(), TimeProvider.System);

        var unknown = await service.UpdatePriorityAsync(seededProjectId, Guid.NewGuid(), 1);
        Assert.Equal(TaskPriorityOutcome.NotFound, unknown.Outcome);
        Assert.Null(unknown.CurrentPriority);

        // The task exists, but the caller's project does not own it.
        var crossProject = await service.UpdatePriorityAsync(seededProjectId, otherTaskId, 1);
        Assert.Equal(TaskPriorityOutcome.NotFound, crossProject.Outcome);

        await using var verify = Database.CreateDbContext();
        var stillOther = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == otherTaskId);
        Assert.Equal(otherProjectId, stillOther.ProjectId);
        Assert.Equal(3, stillOther.Priority);
    }

    [Theory]
    [InlineData(WorkItemStatus.Done)]
    [InlineData(WorkItemStatus.Cancelled)]
    public async Task UpdatePriorityAsync_RejectsATerminalTask(WorkItemStatus status)
    {
        await Database.SeedAsync();
        var (projectId, taskId) = await AddTaskAsync(status, priority: 2);
        var service = new TaskService(Database.CreateFactory(), TimeProvider.System);

        var result = await service.UpdatePriorityAsync(projectId, taskId, 5);

        Assert.Equal(TaskPriorityOutcome.Terminal, result.Outcome);
        Assert.Equal(2, result.CurrentPriority);
        Assert.Contains("cannot be reprioritised", result.Error);

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == taskId);
        Assert.Equal(2, task.Priority);
        Assert.Equal(status, task.Status);
    }

    private async Task<(Guid ProjectId, Guid TaskId)> AddTaskAsync(WorkItemStatus status, int priority)
    {
        await using var db = Database.CreateDbContext();
        var projectId = await db.Projects.Select(project => project.Id).SingleAsync();
        var task = new TaskItem
        {
            ProjectId = projectId,
            Title = $"Priority task {status} {Guid.NewGuid():N}",
            Description = "A task for the priority edit tests.",
            AcceptanceCriteria = "The persisted priority changes.",
            Status = status,
            Priority = priority,
            MaxAttempts = 3
        };
        db.TaskItems.Add(task);
        await db.SaveChangesAsync();
        return (projectId, task.Id);
    }
}
