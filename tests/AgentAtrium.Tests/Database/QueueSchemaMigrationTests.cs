using System.Text;
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollectionD.Name)]
public sealed class QueueSchemaMigrationTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly (string Table, string Column)[] AddedColumns =
    [
        ("TaskItems", "LeaseOwner"),
        ("TaskItems", "LeaseUntil"),
        ("TaskItems", "AvailableAt"),
        ("TaskItems", "StopReason"),
        ("TaskItems", "StopDetail"),
        ("Runs", "Attempt"),
        ("Runs", "WorktreePath"),
        ("Runs", "BranchName"),
        ("Runs", "CommitSha"),
        ("Runs", "PromptText"),
        ("Runs", "UsageJson"),
        ("Runs", "DiffStat"),
        ("Runs", "VerifyCommand"),
        ("Runs", "VerifyExitCode"),
        ("Runs", "VerifyStdout"),
        ("Runs", "VerifyStderr"),
        ("Runs", "VerifyDurationMs"),
        ("Runs", "FailureReason"),
        ("Runs", "Feedback"),
        ("Projects", "WorktreeRoot"),
        ("Projects", "DailyBudgetUsd"),
        ("TaskItems", "DependsOnTaskIds"),
        ("TaskItems", "WorkScope"),
        ("Projects", "ArchivedAt")
    ];

    [Fact]
    public async Task MigrateAsync_OnAnEmptyDatabase_AppliesAllMigrationsWithoutPending()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();

            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            var applied = await db.Database.GetAppliedMigrationsAsync();
            Assert.Contains(applied, migration => migration.EndsWith("_Initial", StringComparison.Ordinal));
            Assert.Contains(applied, migration => migration.EndsWith("_M2QueueAndRuns", StringComparison.Ordinal));
            Assert.Contains(
                applied,
                migration => migration.EndsWith("_AddTaskDependenciesAndWorkScope", StringComparison.Ordinal));
        }

        Assert.True(await SchemaCatalog.TableExistsAsync(temp.ConnectionString, "ProjectLoops"));
        Assert.True(
            await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "TaskItems", "DependsOnTaskIds"));
        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "TaskItems", "WorkScope"));
        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "TaskItems", "AgentAttempts"));
        Assert.True(
            await SchemaCatalog.ColumnExistsAsync(
                temp.ConnectionString,
                "TaskItems",
                "InfrastructureAttempts"));
        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "Projects", "ArchivedAt"));

        var projectIndexes = await SchemaCatalog.IndexesAsync(temp.ConnectionString, "Projects");
        Assert.Contains("ix_projects_archived_at", projectIndexes.Keys);
        Assert.Contains("IS NULL", projectIndexes["ix_projects_archived_at"], StringComparison.Ordinal);

        Assert.True(await SchemaCatalog.TableExistsAsync(temp.ConnectionString, "BudgetReservations"));
        var reservationIndexes = await SchemaCatalog.IndexesAsync(
            temp.ConnectionString,
            "BudgetReservations");
        Assert.Contains("ux_budget_reservations_task_attempt", reservationIndexes.Keys);
        Assert.Contains("ix_budget_reservations_project_started", reservationIndexes.Keys);
        Assert.Contains(
            "UNIQUE",
            reservationIndexes["ux_budget_reservations_task_attempt"],
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MigratedColumns_KeepTheirDatabaseDefaults()
    {
        Assert.Contains(
            "now()",
            await SchemaCatalog.ColumnDefaultAsync(Fixture.ConnectionString, "TaskItems", "AvailableAt"));
        Assert.Equal(
            "1",
            await SchemaCatalog.ColumnDefaultAsync(Fixture.ConnectionString, "Runs", "Attempt"));
        Assert.Contains(
            "[]",
            await SchemaCatalog.ColumnDefaultAsync(
                Fixture.ConnectionString,
                "TaskItems",
                "DependsOnTaskIds"));
        Assert.Equal(
            "0",
            await SchemaCatalog.ColumnDefaultAsync(
                Fixture.ConnectionString,
                "TaskItems",
                "AgentAttempts"));
        Assert.Equal(
            "0",
            await SchemaCatalog.ColumnDefaultAsync(
                Fixture.ConnectionString,
                "TaskItems",
                "InfrastructureAttempts"));
    }

    [Fact]
    public async Task ReviewCostMigration_BackfillsDistinctReviewerSessionCostsFromApprovalPayloads()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        await using (var db = temp.CreateDbContext())
        {
            var previous = db.Database.GetMigrations()
                .Single(migration => migration.EndsWith("_AddWorkerCommandExpiry", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(previous);
        }

        var projectId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var runId = Guid.NewGuid();

        await SeedReviewCostHistoryAsync(
            temp.ConnectionString,
            projectId,
            roleId,
            agentId,
            taskId,
            runId,
            [
                ("ses_review_a", 0.01m),
                ("ses_review_b", 0.02m),
                // A repeated payload for the same session must be counted once, not twice.
                ("ses_review_a", 0.01m)
            ]);

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        }

        await using var verify = temp.CreateDbContext();
        var run = await verify.Runs.AsNoTracking().SingleAsync(row => row.Id == runId);
        Assert.Equal(0.03m, run.ReviewCostUsd);

        var ledger = await verify.RunReviewCosts.AsNoTracking()
            .Where(row => row.RunId == runId)
            .OrderBy(row => row.SessionId)
            .ToListAsync();
        Assert.Equal(2, ledger.Count);
        Assert.Equal(new[] { "ses_review_a", "ses_review_b" }, ledger.Select(row => row.SessionId));
        Assert.Equal(0.03m, ledger.Sum(row => row.CostUsd));
    }

    [Fact]
    public async Task Migration_BackfillsEmptyDependenciesAndNullWorkScopeOnExistingTasks()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        var projectId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var runId = Guid.NewGuid();

        await using (var db = temp.CreateDbContext())
        {
            await MigrateToInitialAsync(db);
        }

        await SeedInitialSchemaTaskAsync(
            temp.ConnectionString,
            projectId,
            roleId,
            agentId,
            taskId,
            [(runId, "Succeeded", DateTimeOffset.UtcNow.AddHours(-2))]);

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        }

        await using var verify = temp.CreateDbContext();
        var task = await verify.TaskItems.SingleAsync(item => item.Id == taskId);
        Assert.Equal(WorkItemStatus.Running, task.Status);
        Assert.Empty(task.DependsOnTaskIds);
        Assert.Null(task.WorkScope);

        Assert.Equal(
            "jsonb",
            await SchemaCatalog.ColumnDataTypeAsync(
                temp.ConnectionString,
                "TaskItems",
                "DependsOnTaskIds"));
        Assert.False(
            await SchemaCatalog.ColumnIsNullableAsync(
                temp.ConnectionString,
                "TaskItems",
                "DependsOnTaskIds"));
        Assert.Equal(
            "character varying",
            await SchemaCatalog.ColumnDataTypeAsync(temp.ConnectionString, "TaskItems", "WorkScope"));
        Assert.True(
            await SchemaCatalog.ColumnIsNullableAsync(
                temp.ConnectionString,
                "TaskItems",
                "WorkScope"));
    }

    [Fact]
    public async Task Migration_FromTheM2Schema_BackfillsReviewDefaultsOnExistingProjects()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);
        var projectId = Guid.NewGuid();

        await using (var db = temp.CreateDbContext())
        {
            var m2 = db.Database.GetMigrations()
                .Single(migration => migration.EndsWith("_M2QueueAndRuns", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(m2);

            await using var connection = new NpgsqlConnection(temp.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO "Projects" ("Id", "Name", "RepoPath", "DefaultBranch", "BudgetUsd", "CreatedAt")
                VALUES (@id, @name, @repo, @branch, 25, now())
                """,
                connection);
            command.Parameters.AddWithValue("id", projectId);
            command.Parameters.AddWithValue("name", "pre-settings-project");
            command.Parameters.AddWithValue("repo", "/tmp/pre-settings");
            command.Parameters.AddWithValue("branch", "dev");
            await command.ExecuteNonQueryAsync();
        }

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();
        }

        await using var verify = temp.CreateDbContext();
        var project = await verify.Projects.AsNoTracking().SingleAsync(row => row.Id == projectId);
        Assert.Equal(ReviewMode.Human, project.ReviewMode);
        Assert.Equal("Reviewer", project.ReviewerRoleName);
    }

    [Fact]
    public async Task Migration_OnTheInitialSchemaWithRows_PreservesDataAndBackfillsOneLoopPerProject()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        var projectIds = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var roleId = Guid.NewGuid();
        var agentIds = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var taskIds = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var runIds = new[] { Guid.NewGuid(), Guid.NewGuid() };

        await using (var db = temp.CreateDbContext())
        {
            var initial = db.Database.GetMigrations()
                .Single(migration => migration.EndsWith("_Initial", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(initial);

            await using var connection = new NpgsqlConnection(temp.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(InitialSchemaSeedSql, connection);
            command.Parameters.AddWithValue("p1", projectIds[0]);
            command.Parameters.AddWithValue("p2", projectIds[1]);
            command.Parameters.AddWithValue("role", roleId);
            command.Parameters.AddWithValue("a1", agentIds[0]);
            command.Parameters.AddWithValue("a2", agentIds[1]);
            command.Parameters.AddWithValue("t1", taskIds[0]);
            command.Parameters.AddWithValue("t2", taskIds[1]);
            command.Parameters.AddWithValue("r1", runIds[0]);
            command.Parameters.AddWithValue("r2", runIds[1]);
            await command.ExecuteNonQueryAsync();
        }

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();
        }

        await using var verify = temp.CreateDbContext();

        var loops = await verify.ProjectLoops.ToListAsync();
        Assert.Equal(projectIds.Length, loops.Count);
        Assert.Equal(
            projectIds.OrderBy(id => id),
            loops.Select(loop => loop.ProjectId).OrderBy(id => id));
        Assert.All(loops, loop =>
        {
            Assert.Equal(LoopStatus.Stopped, loop.Status);
            Assert.Null(loop.StopReason);
            Assert.Null(loop.StopDetail);
            Assert.Null(loop.StartedAt);
            Assert.Null(loop.DeadlineAt);
            Assert.Null(loop.LastHeartbeatAt);
            Assert.Equal(ProjectLoopActors.Migration, loop.UpdatedBy);
            Assert.True(loop.UpdatedAt > DateTimeOffset.UtcNow.AddMinutes(-5));
        });

        var projects = await verify.Projects.ToListAsync();
        Assert.Equal(projectIds.Length, projects.Count);
        Assert.All(projects, project =>
        {
            Assert.Null(project.WorktreeRoot);
            Assert.Null(project.DailyBudgetUsd);
            Assert.Null(project.ArchivedAt);
        });

        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "Projects", "ArchivedAt"));
        Assert.Equal(25m, projects.Single(project => project.Id == projectIds[0]).BudgetUsd);
        Assert.Equal(10m, projects.Single(project => project.Id == projectIds[1]).BudgetUsd);

        var tasks = await verify.TaskItems.ToListAsync();
        Assert.Equal(taskIds.Length, tasks.Count);

        var firstTask = tasks.Single(task => task.Id == taskIds[0]);
        Assert.Equal(WorkItemStatus.Running, firstTask.Status);
        Assert.Equal(1, firstTask.Attempts);
        Assert.True(firstTask.AvailableAt > DateTimeOffset.UtcNow.AddMinutes(-5));
        Assert.Null(firstTask.LeaseOwner);
        Assert.Null(firstTask.LeaseUntil);
        Assert.Null(firstTask.StopReason);
        Assert.Null(firstTask.StopDetail);

        var secondTask = tasks.Single(task => task.Id == taskIds[1]);
        Assert.Equal(WorkItemStatus.Done, secondTask.Status);
        Assert.Equal(2, secondTask.Attempts);
        Assert.True(secondTask.AvailableAt > DateTimeOffset.UtcNow.AddMinutes(-5));

        var runs = await verify.Runs.ToListAsync();
        Assert.Equal(runIds.Length, runs.Count);
        Assert.All(runs, run => Assert.Equal(1, run.Attempt));

        var firstRun = runs.Single(run => run.Id == runIds[0]);
        Assert.Equal(RunStatus.Running, firstRun.Status);
        Assert.Equal("ses_old_one", firstRun.OpenCodeSessionId);
        Assert.Equal(0.25m, firstRun.CostUsd);
        Assert.Equal(1200, firstRun.Tokens);
        Assert.Equal("old run one", firstRun.Summary);
        Assert.Null(firstRun.WorktreePath);
        Assert.Null(firstRun.BranchName);
        Assert.Null(firstRun.CommitSha);
        Assert.Null(firstRun.PromptText);
        Assert.Null(firstRun.UsageJson);
        Assert.Null(firstRun.DiffStat);
        Assert.Null(firstRun.VerifyCommand);
        Assert.Null(firstRun.VerifyExitCode);
        Assert.Null(firstRun.VerifyStdout);
        Assert.Null(firstRun.VerifyStderr);
        Assert.Null(firstRun.VerifyDurationMs);
        Assert.Null(firstRun.FailureReason);
        Assert.Null(firstRun.Feedback);

        var secondRun = runs.Single(run => run.Id == runIds[1]);
        Assert.Equal(RunStatus.Succeeded, secondRun.Status);
        Assert.Equal("old run two", secondRun.Summary);
        Assert.NotNull(secondRun.EndedAt);
    }

    [Fact]
    public async Task Migration_RenumbersAttemptsWhenATaskAlreadyHasMultipleRuns()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        var projectId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var olderRunId = Guid.NewGuid();
        var newerRunId = Guid.NewGuid();
        var startedAt = DateTimeOffset.UtcNow.AddHours(-2);

        await using (var db = temp.CreateDbContext())
        {
            await MigrateToInitialAsync(db);
        }

        await SeedInitialSchemaTaskAsync(
            temp.ConnectionString,
            projectId,
            roleId,
            agentId,
            taskId,
            [
                (olderRunId, "Succeeded", startedAt),
                (newerRunId, "Succeeded", startedAt.AddMinutes(5))
            ]);

        Assert.Equal(1, await ReadTaskAttemptsAsync(temp.ConnectionString, taskId));

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();
        }

        await using var verify = temp.CreateDbContext();
        var runs = await verify.Runs.OrderBy(run => run.StartedAt).ToListAsync();

        Assert.Equal(new[] { olderRunId, newerRunId }, runs.Select(run => run.Id));
        Assert.Equal(new[] { 1, 2 }, runs.Select(run => run.Attempt));

        // TaskItems.Attempts must be lifted to the highest run attempt, so Attempts + 1 is 3
        // and cannot collide with the unique (TaskId, Attempt) index.
        var task = await verify.TaskItems.SingleAsync(item => item.Id == taskId);
        Assert.Equal(2, task.Attempts);

        var indexes = await SchemaCatalog.IndexesAsync(temp.ConnectionString, "Runs");
        Assert.Contains("ux_runs_task_attempt", indexes.Keys);
    }

    [Fact]
    public async Task Migration_ClosesOlderActiveRunsBeforeCreatingTheUniqueIndex()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        var projectId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var olderRunId = Guid.NewGuid();
        var newerRunId = Guid.NewGuid();
        var startedAt = DateTimeOffset.UtcNow.AddHours(-2);

        await using (var db = temp.CreateDbContext())
        {
            await MigrateToInitialAsync(db);
        }

        await SeedInitialSchemaTaskAsync(
            temp.ConnectionString,
            projectId,
            roleId,
            agentId,
            taskId,
            [
                (olderRunId, "Running", startedAt),
                (newerRunId, "WaitingForApproval", startedAt.AddMinutes(5))
            ]);

        var olderApprovalId = Guid.NewGuid();
        var activeApprovalId = Guid.NewGuid();
        var runEventId = Guid.NewGuid();

        await using (var connection = new NpgsqlConnection(temp.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO "Approvals" ("Id", "RunId", "Kind", "PayloadJson", "Status", "CreatedAt", "DecidedAt")
                VALUES (@olderApprovalId, @olderRunId, 'permission', '{"command":"dotnet test"}', 'Pending', now(), NULL),
                       (@activeApprovalId, @newerRunId, 'permission', '{"command":"dotnet test"}', 'Pending', now(), NULL);

                INSERT INTO "RunEvents" ("Id", "RunId", "Type", "PayloadJson", "CreatedAt")
                VALUES (@runEventId, @olderRunId, 'tool.read', '{"path":"README.md"}', now());
                """,
                connection);
            command.Parameters.AddWithValue("olderApprovalId", olderApprovalId);
            command.Parameters.AddWithValue("activeApprovalId", activeApprovalId);
            command.Parameters.AddWithValue("olderRunId", olderRunId);
            command.Parameters.AddWithValue("newerRunId", newerRunId);
            command.Parameters.AddWithValue("runEventId", runEventId);
            await command.ExecuteNonQueryAsync();
        }

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();
        }

        await using var verify = temp.CreateDbContext();
        var runs = await verify.Runs.OrderBy(run => run.StartedAt).ToListAsync();

        // Both runs survive; the migration closes the older one instead of deleting it.
        Assert.Equal(2, runs.Count);
        Assert.Equal(new[] { 1, 2 }, runs.Select(run => run.Attempt));

        var older = runs[0];
        Assert.Equal(RunStatus.Failed, older.Status);
        Assert.NotNull(older.EndedAt);
        Assert.Equal("SupersededByMigration", older.FailureReason);
        Assert.Contains("old run 0", older.Summary);
        Assert.Contains("Superseded by the M2 migration", older.Summary);

        var newer = runs[1];
        Assert.Equal(RunStatus.WaitingForApproval, newer.Status);
        Assert.Null(newer.EndedAt);
        Assert.Null(newer.FailureReason);
        Assert.Equal("old run 1", newer.Summary);

        Assert.Equal(2, (await verify.TaskItems.SingleAsync(item => item.Id == taskId)).Attempts);

        // Pending approvals on superseded runs are expired; the surviving run keeps its approval.
        var supersededApproval = await verify.Approvals.SingleAsync(approval => approval.Id == olderApprovalId);
        Assert.Equal(ApprovalStatus.Expired, supersededApproval.Status);
        Assert.NotNull(supersededApproval.DecidedAt);

        var activeApproval = await verify.Approvals.SingleAsync(approval => approval.Id == activeApprovalId);
        Assert.Equal(ApprovalStatus.Pending, activeApproval.Status);
        Assert.Null(activeApproval.DecidedAt);

        // The event log of the superseded run is preserved untouched.
        var runEvent = await verify.RunEvents.SingleAsync(item => item.Id == runEventId);
        Assert.Equal(olderRunId, runEvent.RunId);
        Assert.Equal("tool.read", runEvent.Type);
        using var payload = JsonDocument.Parse(runEvent.PayloadJson);
        Assert.Equal("README.md", payload.RootElement.GetProperty("path").GetString());

        var indexes = await SchemaCatalog.IndexesAsync(temp.ConnectionString, "Runs");
        Assert.Contains("ux_runs_active_task", indexes.Keys);
    }

    [Fact]
    public async Task Migration_UsesIdAsTheTieBreakerWhenActiveRunsStartAtTheSameTime()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        var projectId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var olderRunId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var newerRunId = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var startedAt = DateTimeOffset.UtcNow.AddHours(-2);

        await using (var db = temp.CreateDbContext())
        {
            await MigrateToInitialAsync(db);
        }

        await SeedInitialSchemaTaskAsync(
            temp.ConnectionString,
            projectId,
            roleId,
            agentId,
            taskId,
            [
                (olderRunId, "Running", startedAt),
                (newerRunId, "WaitingForApproval", startedAt)
            ]);

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();
        }

        await using var verify = temp.CreateDbContext();
        var runs = await verify.Runs.ToListAsync();

        Assert.Equal(2, runs.Count);
        var superseded = runs.Single(run => run.Id == olderRunId);
        var active = runs.Single(run => run.Id == newerRunId);
        Assert.Equal(RunStatus.Failed, superseded.Status);
        Assert.Equal("SupersededByMigration", superseded.FailureReason);
        Assert.Equal(RunStatus.WaitingForApproval, active.Status);
        Assert.Null(active.FailureReason);
        Assert.Equal(new[] { 1, 2 }, runs.OrderBy(run => run.Attempt).Select(run => run.Attempt));
    }

    [Fact]
    public async Task Migration_OnTheRealDemoSeed_PreservesRowsAndCreatesOneLoopPerProject()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        int projectCount;
        int taskCount;
        int runCount;

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();
            await AtriumSeeder.SeedAsync(db);

            projectCount = await db.Projects.CountAsync();
            taskCount = await db.TaskItems.CountAsync();
            runCount = await db.Runs.CountAsync();
            Assert.True(projectCount > 0);
            Assert.True(runCount > 0);

            // Turn the current database into an existing installation: apply Down to the Initial
            // schema, keeping the seeded rows, then let the test apply M2 again.
            var initial = db.Database.GetMigrations()
                .Single(migration => migration.EndsWith("_Initial", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(initial);
        }

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        }

        await using var verify = temp.CreateDbContext();

        Assert.Equal(projectCount, await verify.Projects.CountAsync());
        Assert.Equal(taskCount, await verify.TaskItems.CountAsync());
        Assert.Equal(runCount, await verify.Runs.CountAsync());

        var loops = await verify.ProjectLoops.ToListAsync();
        Assert.Equal(projectCount, loops.Count);
        Assert.Equal(
            (await verify.Projects.Select(project => project.Id).ToListAsync()).OrderBy(id => id),
            loops.Select(loop => loop.ProjectId).OrderBy(id => id));
        Assert.All(loops, loop =>
        {
            Assert.Equal(LoopStatus.Stopped, loop.Status);
            Assert.Equal(ProjectLoopActors.Migration, loop.UpdatedBy);
        });

        Assert.All(
            await verify.TaskItems.ToListAsync(),
            task => Assert.True(task.AvailableAt > DateTimeOffset.UtcNow.AddMinutes(-5)));
        Assert.All(
            await verify.Runs.ToListAsync(),
            run => Assert.Equal(1, run.Attempt));
    }

    [Fact]
    public async Task DownMigration_RemovesTheAddedTableColumnsAndIndexes()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();
            db.Projects.Add(TestData.NewProject("down-probe"));
            await db.SaveChangesAsync();

            var initial = db.Database.GetMigrations()
                .Single(migration => migration.EndsWith("_Initial", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(initial);
        }

        var connectionString = temp.ConnectionString;

        Assert.False(await SchemaCatalog.TableExistsAsync(connectionString, "ProjectLoops"));

        foreach (var (table, column) in AddedColumns)
        {
            Assert.False(
                await SchemaCatalog.ColumnExistsAsync(connectionString, table, column),
                $"{table}.{column} still exists after Down.");
        }

        var taskIndexes = await SchemaCatalog.IndexesAsync(connectionString, "TaskItems");
        Assert.DoesNotContain("ix_tasks_claim", taskIndexes.Keys);
        Assert.DoesNotContain("ix_tasks_lease", taskIndexes.Keys);

        var projectIndexes = await SchemaCatalog.IndexesAsync(connectionString, "Projects");
        Assert.DoesNotContain("ix_projects_archived_at", projectIndexes.Keys);

        var runIndexes = await SchemaCatalog.IndexesAsync(connectionString, "Runs");
        Assert.DoesNotContain("ux_runs_active_task", runIndexes.Keys);
        Assert.DoesNotContain("ux_runs_task_attempt", runIndexes.Keys);
        Assert.DoesNotContain("ix_runs_active", runIndexes.Keys);

        // Down must remove only the M2 delta: the Initial schema and its rows stay.
        Assert.True(await SchemaCatalog.TableExistsAsync(connectionString, "Projects"));
        Assert.True(await SchemaCatalog.ColumnExistsAsync(connectionString, "Projects", "BudgetUsd"));
        Assert.Equal(1, await SchemaCatalog.CountAsync(connectionString, "\"Projects\""));
    }

    private static async Task MigrateToInitialAsync(AtriumDbContext db)
    {
        var initial = db.Database.GetMigrations()
            .Single(migration => migration.EndsWith("_Initial", StringComparison.Ordinal));
        await db.GetService<IMigrator>().MigrateAsync(initial);
    }

    /// <summary>
    /// Seeds the schema just before the review-cost migration with one project, task, succeeded
    /// run and review approvals whose payloads carry the historical reviewer cost evidence.
    /// </summary>
    private static async Task SeedReviewCostHistoryAsync(
        string connectionString,
        Guid projectId,
        Guid roleId,
        Guid agentId,
        Guid taskId,
        Guid runId,
        IReadOnlyList<(string SessionId, decimal CostUsd)> reviews)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand { Connection = connection };

        var sql = new StringBuilder(
            """
            INSERT INTO "Projects" ("Id", "Name", "RepoPath", "DefaultBranch", "BudgetUsd", "CreatedAt")
            VALUES (@projectId, @projectName, '/tmp/migration', 'dev', 25.00, now());

            INSERT INTO "Roles" ("Id", "Name", "AgentName", "Model", "SystemPrompt", "PermissionsJson")
            VALUES (@roleId, @roleName, 'migration-role', NULL, 'test', '{}');

            INSERT INTO "Agents" ("Id", "ProjectId", "RoleId", "DisplayName", "Initials", "Color", "DeskIndex", "State", "CurrentTask", "StateChangedAt", "CostToday")
            VALUES (@agentId, @projectId, @roleId, 'Migration Agent', 'MA', '#111111', 0, 'Idle', NULL, NULL, 0);

            INSERT INTO "TaskItems" ("Id", "ProjectId", "RoleId", "Title", "Description", "AcceptanceCriteria", "Status", "Priority", "Attempts", "MaxAttempts", "CreatedAt", "StartedAt", "CompletedAt")
            VALUES (@taskId, @projectId, @roleId, 'Migration review task', 'old', 'old', 'Review', 2, 1, 3, now() - interval '1 hour', now() - interval '50 minutes', NULL);

            INSERT INTO "Runs" ("Id", "TaskId", "AgentInstanceId", "OpenCodeSessionId", "Status", "StartedAt", "EndedAt", "CostUsd", "Tokens", "Summary")
            VALUES (@runId, @taskId, @agentId, 'ses_old_builder', 'Succeeded', now() - interval '40 minutes', now() - interval '30 minutes', 0.10, 100, 'old run');
            """);
        sql.AppendLine();

        command.Parameters.AddWithValue("projectId", projectId);
        command.Parameters.AddWithValue("projectName", $"migration-project-{projectId:N}");
        command.Parameters.AddWithValue("roleId", roleId);
        command.Parameters.AddWithValue("roleName", $"migration-role-{roleId:N}");
        command.Parameters.AddWithValue("agentId", agentId);
        command.Parameters.AddWithValue("taskId", taskId);
        command.Parameters.AddWithValue("runId", runId);

        for (var index = 0; index < reviews.Count; index++)
        {
            var payload = JsonSerializer.Serialize(new
            {
                schema = "review/v1",
                reviewer = new { sessionId = reviews[index].SessionId },
                costUsd = reviews[index].CostUsd,
                tokens = 10
            });

            sql.AppendLine(
                $"""
                INSERT INTO "Approvals" ("Id", "RunId", "Kind", "PayloadJson", "Status", "CreatedAt", "DecidedAt")
                VALUES (@approvalId{index}, @runId, 'review', @payload{index}::jsonb, 'Approved', now() - interval '{reviews.Count - index} minutes', now() - interval '{reviews.Count - index} minutes');
                """);

            command.Parameters.AddWithValue($"approvalId{index}", Guid.NewGuid());
            command.Parameters.AddWithValue($"payload{index}", payload);
        }

        command.CommandText = sql.ToString();
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> ReadTaskAttemptsAsync(string connectionString, Guid taskId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """SELECT "Attempts" FROM "TaskItems" WHERE "Id" = @taskId""",
            connection);
        command.Parameters.AddWithValue("taskId", taskId);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>
    /// Inserts one project, role, agent instance, task and its runs using only the columns the
    /// Initial migration created. The current EF model cannot insert these rows because it
    /// already knows the M2 columns.
    /// </summary>
    private static async Task SeedInitialSchemaTaskAsync(
        string connectionString,
        Guid projectId,
        Guid roleId,
        Guid agentId,
        Guid taskId,
        IReadOnlyList<(Guid Id, string Status, DateTimeOffset StartedAt)> runs)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand { Connection = connection };

        var sql = new StringBuilder(
            """
            INSERT INTO "Projects" ("Id", "Name", "RepoPath", "DefaultBranch", "BudgetUsd", "CreatedAt")
            VALUES (@projectId, @projectName, '/tmp/migration', 'dev', 25.00, now());

            INSERT INTO "Roles" ("Id", "Name", "AgentName", "Model", "SystemPrompt", "PermissionsJson")
            VALUES (@roleId, @roleName, 'migration-role', NULL, 'test', '{}');

            INSERT INTO "Agents" ("Id", "ProjectId", "RoleId", "DisplayName", "Initials", "Color", "DeskIndex", "State", "CurrentTask", "StateChangedAt", "CostToday")
            VALUES (@agentId, @projectId, @roleId, 'Migration Agent', 'MA', '#111111', 0, 'Idle', NULL, NULL, 0);

            INSERT INTO "TaskItems" ("Id", "ProjectId", "RoleId", "Title", "Description", "AcceptanceCriteria", "Status", "Priority", "Attempts", "MaxAttempts", "CreatedAt", "StartedAt", "CompletedAt")
            VALUES (@taskId, @projectId, @roleId, 'Migration task', 'old', 'old', 'Running', 2, 1, 3, now() - interval '1 hour', now() - interval '50 minutes', NULL);
            """);
        sql.AppendLine();

        command.Parameters.AddWithValue("projectId", projectId);
        command.Parameters.AddWithValue("projectName", $"migration-project-{projectId:N}");
        command.Parameters.AddWithValue("roleId", roleId);
        command.Parameters.AddWithValue("roleName", $"migration-role-{roleId:N}");
        command.Parameters.AddWithValue("agentId", agentId);
        command.Parameters.AddWithValue("taskId", taskId);

        for (var index = 0; index < runs.Count; index++)
        {
            sql.AppendLine(
                $"""
                INSERT INTO "Runs" ("Id", "TaskId", "AgentInstanceId", "OpenCodeSessionId", "Status", "StartedAt", "EndedAt", "CostUsd", "Tokens", "Summary")
                VALUES (@runId{index}, @taskId, @agentId, @session{index}, @runStatus{index}, @runStarted{index}, NULL, 0.10, 100, @runSummary{index});
                """);

            command.Parameters.AddWithValue($"runId{index}", runs[index].Id);
            command.Parameters.AddWithValue($"session{index}", $"ses_old_{index}");
            command.Parameters.AddWithValue($"runStatus{index}", runs[index].Status);
            command.Parameters.AddWithValue($"runStarted{index}", runs[index].StartedAt);
            command.Parameters.AddWithValue($"runSummary{index}", $"old run {index}");
        }

        command.CommandText = sql.ToString();
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// The Initial migration's tables and required columns exactly. The current EF model cannot
    /// insert these rows because it already knows the M2 columns, so this test seeds the old
    /// shape with raw SQL, the way an existing installation has it.
    /// </summary>
    private const string InitialSchemaSeedSql = """
        INSERT INTO "Projects" ("Id", "Name", "RepoPath", "DefaultBranch", "BudgetUsd", "CreatedAt")
        VALUES (@p1, 'migration-project-one', '/tmp/migration', 'dev', 25.00, now()),
               (@p2, 'migration-project-two', '/tmp/migration', 'dev', 10.00, now());

        INSERT INTO "Roles" ("Id", "Name", "AgentName", "Model", "SystemPrompt", "PermissionsJson")
        VALUES (@role, 'MigrationRole', 'migration-role', NULL, 'test', '{}');

        INSERT INTO "Agents" ("Id", "ProjectId", "RoleId", "DisplayName", "Initials", "Color", "DeskIndex", "State", "CurrentTask", "StateChangedAt", "CostToday")
        VALUES (@a1, @p1, @role, 'Migration One', 'M1', '#111111', 0, 'Idle', NULL, NULL, 0),
               (@a2, @p2, @role, 'Migration Two', 'M2', '#222222', 0, 'Idle', NULL, NULL, 0);

        INSERT INTO "TaskItems" ("Id", "ProjectId", "RoleId", "Title", "Description", "AcceptanceCriteria", "Status", "Priority", "Attempts", "MaxAttempts", "CreatedAt", "StartedAt", "CompletedAt")
        VALUES (@t1, @p1, @role, 'Old task one', 'old', 'old', 'Running', 2, 1, 3, now() - interval '1 hour', now() - interval '50 minutes', NULL),
               (@t2, @p2, @role, 'Old task two', 'old', 'old', 'Done', 3, 2, 5, now() - interval '2 hours', now() - interval '100 minutes', now() - interval '90 minutes');

        INSERT INTO "Runs" ("Id", "TaskId", "AgentInstanceId", "OpenCodeSessionId", "Status", "StartedAt", "EndedAt", "CostUsd", "Tokens", "Summary")
        VALUES (@r1, @t1, @a1, 'ses_old_one', 'Running', now() - interval '10 minutes', NULL, 0.25, 1200, 'old run one'),
               (@r2, @t2, @a2, 'ses_old_two', 'Succeeded', now() - interval '2 hours', now() - interval '90 minutes', 0.50, 2400, 'old run two');
        """;
}
