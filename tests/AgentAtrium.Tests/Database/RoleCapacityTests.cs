using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// The queue derives concurrency from the persisted roster: N agents of a role permit N claimed
/// tasks, each agent holds at most one claim, and an idle agent is preferred over a busy one.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class RoleCapacityTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private ITaskQueue Queue => new DapperTaskQueue(Database.CreateFactory());

    [Fact]
    public async Task TwoDesigners_AllowTwoDesignerTasks_AndTheThirdWaits()
    {
        var seed = await SeedAsync(("Designer", agents: 2), ("Programmer", agents: 1));
        var designerRole = seed.Roles["Designer"];
        var tasks = await AddTasksAsync(seed.Project.Id, designerRole.Id, "designer", count: 3);

        var first = await Queue.TryClaimAsync(seed.Project.Id, "worker-a", TimeSpan.FromMinutes(10));
        var second = await Queue.TryClaimAsync(seed.Project.Id, "worker-b", TimeSpan.FromMinutes(10));
        var third = await Queue.TryClaimAsync(seed.Project.Id, "worker-c", TimeSpan.FromMinutes(10));

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(third);
        Assert.Equal(2, new[] { first.ClaimedAgentId, second.ClaimedAgentId }.Distinct().Count());
        Assert.Contains(first.TaskId, tasks.Select(task => task.Id));
        Assert.Contains(second.TaskId, tasks.Select(task => task.Id));
    }

    [Fact]
    public async Task ThreeProgrammers_AllowThreeProgrammerTasks()
    {
        var seed = await SeedAsync(("Programmer", agents: 3));
        var role = seed.Roles["Programmer"];
        await AddTasksAsync(seed.Project.Id, role.Id, "programmer", count: 3);

        var claims = new List<TaskClaim>();
        for (var index = 0; index < 3; index++)
        {
            var claim = await Queue.TryClaimAsync(seed.Project.Id, $"worker-{index}", TimeSpan.FromMinutes(10));
            Assert.NotNull(claim);
            claims.Add(claim);
        }

        Assert.Equal(3, claims.Select(claim => claim.TaskId).Distinct().Count());
        Assert.Equal(3, claims.Select(claim => claim.ClaimedAgentId).Distinct().Count());
        Assert.Null(await Queue.TryClaimAsync(seed.Project.Id, "worker-4", TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public async Task SingleAgentRole_SerialisesEveryTask()
    {
        var seed = await SeedAsync(("QA", agents: 1));
        var role = seed.Roles["QA"];
        var tasks = await AddTasksAsync(seed.Project.Id, role.Id, "qa", count: 2);

        var first = Assert.IsType<TaskClaim>(
            await Queue.TryClaimAsync(seed.Project.Id, "worker-a", TimeSpan.FromMinutes(10)));
        Assert.Null(await Queue.TryClaimAsync(seed.Project.Id, "worker-b", TimeSpan.FromMinutes(10)));

        // The agent is released only after the first task leaves Running.
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == first.TaskId);
            task.Status = WorkItemStatus.Done;
            task.ClaimedAgentId = null;
            task.LeaseOwner = null;
            task.LeaseUntil = null;
            await db.SaveChangesAsync();
        }

        var second = await Queue.TryClaimAsync(seed.Project.Id, "worker-b", TimeSpan.FromMinutes(10));
        Assert.NotNull(second);
        Assert.NotEqual(first.TaskId, second.TaskId);
        Assert.Contains(second.TaskId, tasks.Select(task => task.Id));
    }

    [Fact]
    public async Task BusyAgent_IsNotReusedWhileAnIdleSameRoleAgentExists()
    {
        var seed = await SeedAsync(("Designer", agents: 2));
        var role = seed.Roles["Designer"];
        await AddTasksAsync(seed.Project.Id, role.Id, "designer", count: 2);

        var agents = seed.Agents["Designer"];
        var first = Assert.IsType<TaskClaim>(
            await Queue.TryClaimAsync(seed.Project.Id, "worker-a", TimeSpan.FromMinutes(10)));
        Assert.Equal(agents.OrderBy(agent => agent.DeskIndex).First().Id, first.ClaimedAgentId);

        var second = Assert.IsType<TaskClaim>(
            await Queue.TryClaimAsync(seed.Project.Id, "worker-b", TimeSpan.FromMinutes(10)));

        Assert.NotEqual(first.ClaimedAgentId, second.ClaimedAgentId);
        Assert.Equal(agents.OrderBy(agent => agent.DeskIndex).Last().Id, second.ClaimedAgentId);

        // Every eligible agent is busy now, so the next task waits instead of reusing one.
        Assert.Null(await Queue.TryClaimAsync(seed.Project.Id, "worker-c", TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public async Task ReadyWorkForARoleWithNoAgent_IsNotClaimableAndNamesTheMissingRole()
    {
        var seed = await SeedAsync(("Designer", agents: 0), ("Programmer", agents: 1));
        var designerRole = seed.Roles["Designer"];
        await AddTasksAsync(seed.Project.Id, designerRole.Id, "designer", count: 2);

        Assert.Null(await Queue.TryClaimAsync(seed.Project.Id, "worker-a", TimeSpan.FromMinutes(10)));

        // The queue must not report work that can never start as claimable, but it must still
        // explain why: the Ready rows wait for an agent of the missing role.
        Assert.Equal(0, await Queue.CountReadyAsync(seed.Project.Id));
        Assert.Null(await Queue.GetNextReadyAtAsync(seed.Project.Id));

        var unstaffed = await Queue.GetUnstaffedReadyAsync(seed.Project.Id);
        Assert.NotNull(unstaffed);
        Assert.Equal(designerRole.Name, unstaffed.Role);
        Assert.Equal(2, unstaffed.ReadyCount);
    }

    [Fact]
    public async Task UnstaffedReady_IsNullWhenEveryReadyRoleHasAnAgent()
    {
        var seed = await SeedAsync(("Designer", agents: 1));
        var role = seed.Roles["Designer"];
        await AddTasksAsync(seed.Project.Id, role.Id, "designer", count: 1);

        Assert.Null(await Queue.GetUnstaffedReadyAsync(seed.Project.Id));
        Assert.Equal(1, await Queue.CountReadyAsync(seed.Project.Id));
    }

    private async Task<SeedResult> SeedAsync(params (string Role, int agents)[] roles)
    {
        await using var db = Database.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = $"capacity-{suffix}",
            RepoPath = "/tmp/agentatrium-tests",
            DefaultBranch = "dev"
        };
        db.Projects.Add(project);

        var roleMap = new Dictionary<string, Role>();
        var agentMap = new Dictionary<string, List<AgentInstance>>();
        var desk = 0;

        foreach (var (roleName, agentCount) in roles)
        {
            var role = new Role
            {
                Name = $"{roleName}-{suffix}",
                AgentName = roleName.ToLowerInvariant(),
                SystemPrompt = "test",
                PermissionsJson = "{}"
            };
            db.Roles.Add(role);
            roleMap[roleName] = role;

            var agents = new List<AgentInstance>();
            for (var index = 0; index < agentCount; index++)
            {
                var agent = new AgentInstance
                {
                    Project = project,
                    Role = role,
                    DisplayName = $"{roleName} {index}",
                    Initials = $"{roleName[0]}{index}",
                    Color = "#ffffff",
                    DeskIndex = desk++
                };
                db.Agents.Add(agent);
                agents.Add(agent);
            }

            agentMap[roleName] = agents;
        }

        await db.SaveChangesAsync();
        return new SeedResult(project, roleMap, agentMap);
    }

    private async Task<IReadOnlyList<TaskItem>> AddTasksAsync(
        Guid projectId,
        Guid roleId,
        string prefix,
        int count)
    {
        await using var db = Database.CreateDbContext();
        var now = DateTimeOffset.UtcNow;
        var tasks = new List<TaskItem>();

        for (var index = 0; index < count; index++)
        {
            var task = new TaskItem
            {
                ProjectId = projectId,
                RoleId = roleId,
                Title = $"{prefix}-{index}",
                Description = "capacity test",
                AcceptanceCriteria = "capacity test",
                Status = WorkItemStatus.Ready,
                Priority = 3,
                CreatedAt = now.AddMinutes(-10).AddSeconds(index),
                AvailableAt = now.AddMinutes(-5)
            };
            tasks.Add(task);
        }

        db.TaskItems.AddRange(tasks);
        await db.SaveChangesAsync();
        return tasks;
    }

    private sealed record SeedResult(
        Project Project,
        IReadOnlyDictionary<string, Role> Roles,
        IReadOnlyDictionary<string, List<AgentInstance>> Agents);
}
