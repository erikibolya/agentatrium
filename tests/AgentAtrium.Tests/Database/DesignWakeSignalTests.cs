using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// The design brief approval is the moment a Draft design task becomes claimable. It must wake the
/// supervisor immediately instead of leaving the task Ready until an unrelated in-flight pipeline
/// finishes, and it must notify the live board.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class DesignWakeSignalTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task ApproveBrief_MakesTheDesignTaskReadyAndSignalsTheSupervisor()
    {
        var project = TestData.NewProject($"design-wake-{Guid.NewGuid():N}");
        var role = new Role
        {
            Name = "Designer",
            AgentName = "nova",
            SystemPrompt = "design",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            ProjectId = project.Id,
            RoleId = role.Id,
            DisplayName = "Nova",
            Initials = "NV",
            Color = "#c084fc",
            DeskIndex = 0
        };

        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(project);
            db.Roles.Add(role);
            db.Agents.Add(agent);
            await db.SaveChangesAsync();
        }

        var signal = new SupervisorSignal(TimeProvider.System);
        var events = new SupervisorEvents(NullLogger<SupervisorEvents>.Instance);
        var changed = 0;
        events.Changed += () => Interlocked.Increment(ref changed);

        var designs = new DesignService(
            Database.CreateFactory(),
            TimeProvider.System,
            signal: signal,
            supervisorEvents: events);

        var created = await designs.CreateAsync(project.Id, new DesignCreateInput
        {
            Title = "Compact board study",
            Brief = "A denser board built from the real components.",
            AcceptanceCriteria = "Three variants are rendered for a human decision."
        });
        Assert.True(created.Succeeded, created.Message);

        // Consume the creation signal so the assertion below belongs to the approval alone.
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(1)));
        changed = 0;

        var approved = await designs.ApproveBriefAsync(project.Id, created.Study!.Id);
        Assert.True(approved.Succeeded, approved.Message);
        Assert.Equal(DesignStudyStatus.BriefApproved, approved.Study!.Status);

        Assert.True(
            await signal.WaitAsync(TimeSpan.FromSeconds(1)),
            "Approving the brief must wake the supervisor.");
        Assert.True(Volatile.Read(ref changed) > 0, "Approving the brief must notify board subscribers.");

        await using var verify = Database.CreateDbContext();
        var task = await verify.TaskItems
            .AsNoTracking()
            .SingleAsync(row => row.Id == created.Study.TaskId);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.True(
            task.AvailableAt <= DateTimeOffset.UtcNow.AddSeconds(5),
            "The approval must leave the design task due, not held behind a backoff.");
    }
}
