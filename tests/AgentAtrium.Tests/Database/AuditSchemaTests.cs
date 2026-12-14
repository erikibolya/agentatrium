using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// A8 schema/model: the AddProjectAudits tables, unique audit/task links, project/task cascades,
/// the finding-to-task SetNull link and the new TaskKind string value.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class AuditSchemaTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public void AUD08_ModelHasTheAuditTablesIndexesAndCascadeRules()
    {
        using var db = Database.CreateDbContext();
        var model = db.Model;

        var audit = model.FindEntityType(typeof(ProjectAudit));
        Assert.NotNull(audit);
        Assert.Equal("ProjectAudits", audit!.GetTableName());

        var auditTaskIndex = Assert.Single(
            audit.GetIndexes(),
            index => index.Properties.Count == 1 && index.Properties[0].Name == nameof(ProjectAudit.AuditTaskId));
        Assert.True(auditTaskIndex.IsUnique);
        Assert.Equal("ux_project_audits_audit_task", auditTaskIndex.GetDatabaseName());

        var finding = model.FindEntityType(typeof(AuditFinding));
        Assert.NotNull(finding);
        Assert.Equal("AuditFindings", finding!.GetTableName());

        var remediationIndex = Assert.Single(
            finding.GetIndexes(),
            index => index.Properties.Count == 1 && index.Properties[0].Name == nameof(AuditFinding.RemediationTaskId));
        Assert.True(remediationIndex.IsUnique);

        var remediationForeignKey = Assert.Single(
            finding.GetForeignKeys(),
            key => key.Properties.Count == 1 && key.Properties[0].Name == nameof(AuditFinding.RemediationTaskId));
        Assert.Equal(DeleteBehavior.SetNull, remediationForeignKey.DeleteBehavior);

        var projectForeignKey = Assert.Single(
            audit.GetForeignKeys(),
            key => key.Properties.Count == 1 && key.Properties[0].Name == nameof(ProjectAudit.ProjectId));
        Assert.Equal(DeleteBehavior.Cascade, projectForeignKey.DeleteBehavior);

        var auditTaskForeignKey = Assert.Single(
            audit.GetForeignKeys(),
            key => key.Properties.Count == 1 && key.Properties[0].Name == nameof(ProjectAudit.AuditTaskId));
        Assert.Equal(DeleteBehavior.Cascade, auditTaskForeignKey.DeleteBehavior);

        var kind = model.FindEntityType(typeof(TaskItem))!
            .FindProperty(nameof(TaskItem.Kind))!;
        Assert.Equal(typeof(TaskKind), kind.ClrType);
        Assert.Equal(typeof(string), kind.GetProviderClrType());
    }

    [Fact]
    public async Task AUD08_AuditRowsRoundTripWithTheStringKindAndReportStatus()
    {
        await using var db = Database.CreateDbContext();
        var now = DateTimeOffset.UtcNow;
        var project = new Project
        {
            Name = "schema-audit",
            RepoPath = "/work/schema",
            CreatedAt = now
        };
        var role = new Role
        {
            Name = "Orchestrator",
            AgentName = "plan",
            Model = "fake/fake",
            SystemPrompt = "plan",
            PermissionsJson = "{}"
        };
        db.Roles.Add(role);
        db.Agents.Add(new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Orchestrator",
            Initials = "OR",
            Color = "#ffffff",
            DeskIndex = 0
        });
        var task = new TaskItem
        {
            Project = project,
            Role = role,
            Kind = TaskKind.Audit,
            Title = "Audit: All — schema",
            Description = "audit",
            AcceptanceCriteria = AuditTaskContract.AcceptanceCriteria,
            Status = WorkItemStatus.Ready,
            CreatedAt = now,
            AvailableAt = now
        };
        db.TaskItems.Add(task);
        var audit = new ProjectAudit
        {
            Project = project,
            AuditTask = task,
            Title = task.Title,
            Scope = AuditScope.All,
            Mode = AuditMode.ReportOnly,
            Status = ProjectAuditStatus.ReportReady,
            AutoThreshold = AuditSeverity.Medium,
            AutoMaxTasks = 8,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.ProjectAudits.Add(audit);
        await db.SaveChangesAsync();

        await using var read = Database.CreateDbContext();
        var storedTask = await read.TaskItems.AsNoTracking().SingleAsync(row => row.Id == task.Id);
        Assert.Equal(TaskKind.Audit, storedTask.Kind);
        var storedAudit = await read.ProjectAudits.AsNoTracking().SingleAsync(row => row.Id == audit.Id);
        Assert.Equal(ProjectAuditStatus.ReportReady, storedAudit.Status);
        Assert.Equal(AuditScope.All, storedAudit.Scope);
        Assert.Equal(AuditSeverity.Medium, storedAudit.AutoThreshold);
        Assert.Equal(task.Id, storedAudit.AuditTaskId);

        Assert.Contains(
            read.Database.GetMigrations(),
            migration => migration.EndsWith("_AddProjectAudits", StringComparison.Ordinal));
    }
}
