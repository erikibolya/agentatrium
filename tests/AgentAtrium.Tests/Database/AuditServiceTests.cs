using AgentAtrium.Core.Audit;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Audit;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// A5: start creates the audit task/report with the Orchestrator contract, typed errors when the
/// project cannot run an audit, and project isolation for every read/write surface.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class AuditServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task AUD05_StartCreatesTheAuditTaskAndQueuedReportAndSignalsTheSupervisor()
    {
        var project = await SeedProjectAsync(withOrchestrator: true, withProgrammer: true);
        var signal = new SupervisorSignal(TimeProvider.System);
        var service = NewService(signal);

        var result = await service.StartAsync(
            project.Id,
            new AuditStartInput(
                AuditScope.Docs,
                AuditMode.AutoCreate,
                AuditSeverity.Critical,
                99,
                2.50m,
                "authentication and the deploy gate"));

        Assert.True(result.Succeeded, result.Error);
        Assert.NotNull(result.AuditId);
        Assert.True(
            await signal.WaitAsync(TimeSpan.FromSeconds(2)),
            "Starting an audit creates a Ready task and must wake the supervisor.");

        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Kind == TaskKind.Audit);
        Assert.Equal(project.OrchestratorRoleId, task.RoleId);
        Assert.Equal(WorkItemStatus.Ready, task.Status);
        Assert.Equal(1, task.Priority);
        Assert.Equal(2.50m, task.BudgetUsd);
        Assert.StartsWith("Audit: Docs", task.Title, StringComparison.Ordinal);
        Assert.Contains("Read-only project audit", task.Description, StringComparison.Ordinal);
        Assert.Contains("authentication and the deploy gate", task.Description, StringComparison.Ordinal);
        Assert.Equal(AuditTaskContract.AcceptanceCriteria, task.AcceptanceCriteria);

        var audit = await db.ProjectAudits.AsNoTracking().SingleAsync();
        Assert.Equal(result.AuditId, audit.Id);
        Assert.Equal(task.Id, audit.AuditTaskId);
        Assert.Equal(project.Id, audit.ProjectId);
        Assert.Equal(AuditScope.Docs, audit.Scope);
        Assert.Equal(AuditMode.AutoCreate, audit.Mode);
        Assert.Equal(ProjectAuditStatus.Queued, audit.Status);
        Assert.Equal(AuditSeverity.Critical, audit.AutoThreshold);
        Assert.Equal(20, audit.AutoMaxTasks);
        Assert.Equal("authentication and the deploy gate", audit.FocusNote);
        Assert.Equal("system", audit.CreatedBy);

        var listed = await service.ListAsync(project.Id);
        var summary = Assert.Single(listed);
        Assert.Equal(audit.Id, summary.Id);
        Assert.Equal(ProjectAuditStatus.Queued, summary.Status);
        Assert.Equal(AuditScope.Docs, summary.Scope);

        var report = await service.GetAsync(project.Id, audit.Id);
        Assert.NotNull(report);
        Assert.Equal(WorkItemStatus.Ready, report!.AuditTaskStatus);
    }

    [Fact]
    public async Task AUD05_StartIsRefusedWithoutAnOrchestratorOrForAnArchivedProject()
    {
        var noOrchestrator = await SeedProjectAsync(withOrchestrator: false, withProgrammer: true);
        var archived = await SeedProjectAsync(withOrchestrator: true, withProgrammer: true, archived: true);
        var service = NewService();

        var missing = await service.StartAsync(noOrchestrator.Id, AuditStartInput.Default);
        Assert.False(missing.Succeeded);
        Assert.Equal("orchestrator_missing", missing.ErrorCode);

        var closed = await service.StartAsync(archived.Id, AuditStartInput.Default);
        Assert.False(closed.Succeeded);
        Assert.Equal("archived", closed.ErrorCode);

        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.TaskItems.CountAsync(row => row.Kind == TaskKind.Audit));
        Assert.Equal(0, await db.ProjectAudits.CountAsync());
    }

    [Fact]
    public async Task AUD05_FocusSecretIsRefusedBeforeAnyRowIsCreated()
    {
        var project = await SeedProjectAsync(withOrchestrator: true, withProgrammer: true);
        var service = NewService();

        var result = await service.StartAsync(
            project.Id,
            AuditStartInput.Default with { FocusNote = "check password: hunter2secret" });

        Assert.False(result.Succeeded);
        Assert.Equal("secret_detected", result.ErrorCode);
        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.ProjectAudits.CountAsync());
        Assert.Equal(0, await db.TaskItems.CountAsync(row => row.Kind == TaskKind.Audit));
    }

    [Fact]
    public async Task AUD05_ProjectIsolationHidesForeignAuditsFromEveryReadAndWrite()
    {
        var first = await SeedProjectAsync(withOrchestrator: true, withProgrammer: true);
        var second = await SeedProjectAsync(withOrchestrator: true, withProgrammer: true);
        var service = NewService();

        var created = await service.StartAsync(first.Id, AuditStartInput.Default);
        Assert.True(created.Succeeded, created.Error);
        var auditId = created.AuditId!.Value;

        Assert.Empty(await service.ListAsync(second.Id));
        Assert.Null(await service.GetAsync(second.Id, auditId));
        Assert.Null(await service.GetAsync(first.Id, Guid.NewGuid()));
        Assert.Equal(first.Id, await service.FindProjectAsync(auditId));

        await using var db = Database.CreateDbContext();
        var report = await db.ProjectAudits.SingleAsync(row => row.Id == auditId);
        report.FindingCount = 1;
        db.AuditFindings.Add(new AuditFinding
        {
            ProjectId = first.Id,
            ProjectAuditId = auditId,
            Severity = AuditSeverity.High,
            Area = "auth",
            Title = "Sensitive finding",
            Evidence = "src/Auth.cs:1",
            Impact = "x",
            SuggestedFix = "y",
            TestGap = "z",
            SuggestedRole = "Programmer",
            Priority = 1,
            Status = AuditFindingStatus.Open,
            ReportOrder = 0
        });
        await db.SaveChangesAsync();
        var findingId = await db.AuditFindings
            .AsNoTracking()
            .Where(row => row.ProjectAuditId == auditId)
            .Select(row => row.Id)
            .SingleAsync();

        var foreignCreate = await service.CreateTasksAsync(second.Id, auditId, [findingId]);
        Assert.True(foreignCreate.NotFound);
        var foreignDismiss = await service.DismissAsync(second.Id, auditId, [findingId], "no");
        Assert.True(foreignDismiss.NotFound);
        Assert.Null(await service.GetAsync(second.Id, auditId));
    }

    private AuditService NewService(SupervisorSignal? signal = null) =>
        new(
            Database.CreateFactory(),
            new AuditRemediationService(
                Database.CreateFactory(),
                TimeProvider.System,
                events: null,
                logger: NullLogger<AuditRemediationService>.Instance),
            TimeProvider.System,
            access: null,
            signal: signal,
            events: new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));

    private async Task<SeededProject> SeedProjectAsync(
        bool withOrchestrator,
        bool withProgrammer,
        bool archived = false)
    {
        await using var db = Database.CreateDbContext();
        var now = DateTimeOffset.UtcNow;
        var project = new Project
        {
            Name = "audit-service-" + Guid.NewGuid().ToString("N"),
            RepoPath = "/work/audit-" + Guid.NewGuid().ToString("N"),
            DefaultBranch = "dev",
            CreatedAt = now,
            ArchivedAt = archived ? now : null
        };
        db.Projects.Add(project);

        var orchestratorRole = await db.Roles.SingleOrDefaultAsync(row => row.Name == "Orchestrator");
        if (orchestratorRole is null)
        {
            orchestratorRole = new Role
            {
                Name = "Orchestrator",
                AgentName = "plan",
                Model = "fake/fake",
                SystemPrompt = "plan",
                PermissionsJson = "{}"
            };
            db.Roles.Add(orchestratorRole);
        }

        Guid orchestratorRoleId = orchestratorRole.Id;
        if (withOrchestrator)
        {
            db.Agents.Add(new AgentInstance
            {
                Project = project,
                Role = orchestratorRole,
                DisplayName = "Orchestrator",
                Initials = "OR",
                Color = "#ffffff",
                DeskIndex = 0
            });
        }

        var programmerRole = await db.Roles.SingleOrDefaultAsync(row => row.Name == "Programmer");
        if (programmerRole is null)
        {
            programmerRole = new Role
            {
                Name = "Programmer",
                AgentName = "build",
                Model = "fake/fake",
                SystemPrompt = "build",
                PermissionsJson = "{}"
            };
            db.Roles.Add(programmerRole);
        }

        if (withProgrammer)
        {
            db.Agents.Add(new AgentInstance
            {
                Project = project,
                Role = programmerRole,
                DisplayName = "Programmer",
                Initials = "PR",
                Color = "#ffffff",
                DeskIndex = 1
            });
        }

        await db.SaveChangesAsync();
        return new SeededProject(project.Id, orchestratorRoleId);
    }

    private sealed record SeededProject(Guid Id, Guid OrchestratorRoleId);
}
