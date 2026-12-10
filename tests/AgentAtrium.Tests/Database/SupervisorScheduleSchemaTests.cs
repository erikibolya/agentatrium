using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// The working-hours table, its jsonb payload and the project fence. The fresh-database test also
/// proves the migration chain has no pending model changes.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class SupervisorScheduleSchemaTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task FreshDatabase_AppliesTheScheduleMigrationWithoutPendingChanges()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.Contains(
                db.Database.GetMigrations(),
                migration => migration.EndsWith("_AddProjectSupervisorSchedule", StringComparison.Ordinal));
        }

        Assert.True(await SchemaCatalog.TableExistsAsync(temp.ConnectionString, "ProjectSupervisorSchedules"));
        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "ProjectSupervisorSchedules", "WindowsJson"));
        Assert.Equal(
            "jsonb",
            await SchemaCatalog.ColumnDataTypeAsync(temp.ConnectionString, "ProjectSupervisorSchedules", "WindowsJson"));
        Assert.Equal(
            "'[]'::jsonb",
            await SchemaCatalog.ColumnDefaultAsync(temp.ConnectionString, "ProjectSupervisorSchedules", "WindowsJson"));
        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "ProjectSupervisorSchedules", "ManualOverrideUntil"));
        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "ProjectSupervisorSchedules", "FinishInProgress"));
        Assert.True(await SchemaCatalog.ForeignKeyExistsAsync(
            temp.ConnectionString,
            "ProjectSupervisorSchedules",
            "Projects"));

        var indexes = await SchemaCatalog.IndexesAsync(temp.ConnectionString, "ProjectSupervisorSchedules");
        Assert.Contains(
            indexes,
            index => index.Key == "ux_project_supervisor_schedules_project" &&
                     index.Value.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ScheduleRow_IsOnePerProjectAndCascadesWithTheProject()
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        db.ProjectSupervisorSchedules.Add(new ProjectSupervisorSchedule
        {
            ProjectId = graph.Project.Id,
            Enabled = true,
            TimeZoneId = "Europe/Prague",
            Windows =
            [
                new SupervisorWorkingWindow(SupervisorWeekday.Weekdays, "06:00", "10:00"),
                new SupervisorWorkingWindow(SupervisorWeekday.Weekdays, "13:00", "16:00")
            ],
            FinishInProgress = true,
            CreatedAt = now,
            UpdatedAt = now,
            UpdatedBy = SupervisorScheduleActors.Human
        });
        await db.SaveChangesAsync();

        await using (var verify = Database.CreateDbContext())
        {
            var row = await verify.ProjectSupervisorSchedules.AsNoTracking()
                .SingleAsync(schedule => schedule.ProjectId == graph.Project.Id);
            Assert.Equal(2, row.Windows.Count);
            Assert.Equal(SupervisorWeekday.Weekdays, row.Windows[0].Days);
            Assert.True(row.FinishInProgress);
        }

        await using (var duplicate = Database.CreateDbContext())
        {
            duplicate.ProjectSupervisorSchedules.Add(new ProjectSupervisorSchedule
            {
                ProjectId = graph.Project.Id,
                CreatedAt = now,
                UpdatedAt = now,
                UpdatedBy = SupervisorScheduleActors.Human
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => duplicate.SaveChangesAsync());
        }

        await using (var delete = Database.CreateDbContext())
        {
            var project = await delete.Projects.SingleAsync(row => row.Id == graph.Project.Id);
            delete.Projects.Remove(project);
            await delete.SaveChangesAsync();
        }

        await using var after = Database.CreateDbContext();
        Assert.False(await after.ProjectSupervisorSchedules.AnyAsync(
            schedule => schedule.ProjectId == graph.Project.Id));
    }
}
