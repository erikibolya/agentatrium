using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class AutonomySchemaTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task MigrateAsync_OnAFreshDatabase_AppliesAutonomyWithoutPendingMigrations()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();

            Assert.Empty(await db.Database.GetPendingMigrationsAsync());

            var migrations = db.Database.GetMigrations().ToList();
            Assert.Contains(
                migrations,
                migration => migration.EndsWith("_AddAutonomyDomain", StringComparison.Ordinal));
            Assert.Contains(
                migrations,
                migration => migration.EndsWith("_AddAutonomyReportPayload", StringComparison.Ordinal));
            Assert.Contains(
                migrations,
                migration => migration.EndsWith("_Initial", StringComparison.Ordinal));
            Assert.Contains(
                migrations,
                migration => migration.EndsWith("_AddTaskDependenciesAndWorkScope", StringComparison.Ordinal));
            Assert.Contains(
                migrations,
                migration => migration.EndsWith("_AddProjectArchivedAt", StringComparison.Ordinal));

            // The autonomy migration appends after the prior migrations instead of editing them.
            Assert.True(
                migrations.FindIndex(m => m.EndsWith("_AddAutonomyDomain", StringComparison.Ordinal))
                > migrations.FindIndex(m => m.EndsWith("_AddProjectArchivedAt", StringComparison.Ordinal)));
            Assert.True(
                migrations.FindIndex(m => m.EndsWith("_AddAutonomyReportPayload", StringComparison.Ordinal))
                > migrations.FindIndex(m => m.EndsWith("_AddAutonomyDomain", StringComparison.Ordinal)));
        }

        foreach (var table in new[]
                 {
                     "AutonomySchedules",
                     "AutonomySessions",
                     "AutonomyProposals",
                     "AutonomyReports",
                     "AutonomyDecisions"
                 })
        {
            Assert.True(
                await SchemaCatalog.TableExistsAsync(temp.ConnectionString, table),
                $"{table} was not created.");
        }

        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "TaskItems", "AutonomySessionId"));
        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "TaskItems", "AutonomyProposalId"));
        Assert.True(
            await SchemaCatalog.ColumnIsNullableAsync(temp.ConnectionString, "TaskItems", "AutonomySessionId"));
        Assert.True(
            await SchemaCatalog.ColumnIsNullableAsync(temp.ConnectionString, "TaskItems", "AutonomyProposalId"));
        Assert.Equal(
            "uuid",
            await SchemaCatalog.ColumnDataTypeAsync(temp.ConnectionString, "TaskItems", "AutonomySessionId"));
        Assert.Equal(
            "uuid",
            await SchemaCatalog.ColumnDataTypeAsync(temp.ConnectionString, "TaskItems", "AutonomyProposalId"));

        foreach (var column in new[] { "DurationMinutes", "MaxProposals", "BudgetCapUsd" })
        {
            Assert.True(
                await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "AutonomySchedules", column),
                $"AutonomySchedules.{column} was not created.");
        }

        foreach (var column in new[] { "StopReason", "EndsAt", "MaxProposals", "BudgetCapUsd" })
        {
            Assert.True(
                await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "AutonomySessions", column),
                $"AutonomySessions.{column} was not created.");
        }

        Assert.True(
            await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "AutonomyProposals", "Ordinal"));
    }

    [Fact]
    public async Task ReportPayloadColumns_AndTheVersionIndex_ArePresent()
    {
        foreach (var column in new[]
                 {
                     "SchemaVersion",
                     "Version",
                     "ContentHash",
                     "Trigger",
                     "WindowStart",
                     "WindowEnd",
                     "GeneratedAt",
                     "PayloadJson"
                 })
        {
            Assert.True(
                await SchemaCatalog.ColumnExistsAsync(Fixture.ConnectionString, "AutonomyReports", column),
                $"AutonomyReports.{column} was not created.");
        }

        Assert.Equal(
            "jsonb",
            await SchemaCatalog.ColumnDataTypeAsync(Fixture.ConnectionString, "AutonomyReports", "PayloadJson"));
        Assert.Equal(
            "integer",
            await SchemaCatalog.ColumnDataTypeAsync(Fixture.ConnectionString, "AutonomyReports", "Version"));
        Assert.True(
            await SchemaCatalog.ColumnIsNullableAsync(Fixture.ConnectionString, "AutonomyReports", "WindowStart"));
        Assert.True(
            await SchemaCatalog.ColumnIsNullableAsync(Fixture.ConnectionString, "AutonomyReports", "WindowEnd"));

        var indexes = await SchemaCatalog.IndexesAsync(Fixture.ConnectionString, "AutonomyReports");
        Assert.Contains("ux_autonomy_reports_session_version", indexes.Keys);
        Assert.Contains("UNIQUE", indexes["ux_autonomy_reports_session_version"], StringComparison.Ordinal);
        Assert.Contains("IX_AutonomyReports_SessionId_CreatedAt", indexes.Keys);
    }

    [Fact]
    public async Task ReportPayloadMigration_RenumbersOldReportsBeforeCreatingTheVersionIndex()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();
            var previous = db.Database.GetMigrations()
                .Single(migration => migration.EndsWith("_AddAutonomyDomain", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(previous);
        }

        var project = TestData.NewProject($"autonomy-report-migration-{Guid.NewGuid():N}");
        var session = NewSession(
            project,
            schedule: null,
            $"manual:{Guid.NewGuid():N}",
            new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero));
        var createdAt = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var reportIds = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };

        await using (var db = temp.CreateDbContext())
        {
            // The database is deliberately stopped at the pre-payload migration, so the current
            // model cannot insert these rows: it would write the runner's later columns. Seed the
            // project and session with the columns that exist at this migration.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "Projects" ("Id", "Name", "RepoPath", "DefaultBranch", "BudgetUsd", "CreatedAt")
                VALUES ({project.Id}, {project.Name}, {project.RepoPath}, {project.DefaultBranch}, {project.BudgetUsd}, {project.CreatedAt});

                INSERT INTO "AutonomySessions" ("Id", "ProjectId", "OccurrenceKey", "ScheduledFor", "Status", "Objective", "CreatedAt")
                VALUES ({session.Id}, {project.Id}, {session.OccurrenceKey}, {session.ScheduledFor}, {session.Status.ToString()}, {session.Objective}, {session.CreatedAt});
                """);

            // The pre-payload AutonomyReports schema had no version column. Insert three rows for
            // one session through the old shape, then let the migration assign their versions.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "AutonomyReports" ("Id", "SessionId", "Kind", "Title", "Body", "CreatedAt")
                VALUES
                    ({reportIds[0]}, {session.Id}, {AutonomyReportKind.Outcome.ToString()}, {"old report 1"}, {"body"}, {createdAt}),
                    ({reportIds[1]}, {session.Id}, {AutonomyReportKind.Outcome.ToString()}, {"old report 2"}, {"body"}, {createdAt.AddMinutes(1)}),
                    ({reportIds[2]}, {session.Id}, {AutonomyReportKind.Outcome.ToString()}, {"old report 3"}, {"body"}, {createdAt.AddMinutes(2)});
                """);
        }

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();
        }

        await using var verify = temp.CreateDbContext();
        var versions = await verify.AutonomyReports.AsNoTracking()
            .Where(report => report.SessionId == session.Id)
            .OrderBy(report => report.CreatedAt)
            .Select(report => report.Version)
            .ToArrayAsync();

        Assert.Equal([1, 2, 3], versions);
    }

    [Fact]
    public async Task ReportVersionIndex_RejectsADuplicateVersionForTheSession()
    {
        var project = TestData.NewProject($"autonomy-report-{Guid.NewGuid():N}");
        var session = NewSession(
            project,
            schedule: null,
            $"manual:{Guid.NewGuid():N}",
            DateTimeOffset.UtcNow);

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, session);
            db.Add(NewReport(session, version: 1));
            await db.SaveChangesAsync();
        }

        await using (var db = Database.CreateDbContext())
        {
            db.Add(NewReportById(session.Id, version: 1));

            var violation = await AssertUniqueViolationAsync(() => db.SaveChangesAsync());
            Assert.Equal("ux_autonomy_reports_session_version", violation.ConstraintName);
        }

        await using (var db = Database.CreateDbContext())
        {
            db.Add(NewReportById(session.Id, version: 2));
            await db.SaveChangesAsync();
        }

        await using var verify = Database.CreateDbContext();
        Assert.Equal(2, await verify.AutonomyReports.CountAsync());
    }

    [Fact]
    public async Task MigratedSchema_HasTheOccurrenceAndProposalUniqueIndexes()
    {
        var sessions = await SchemaCatalog.IndexesAsync(Fixture.ConnectionString, "AutonomySessions");
        Assert.Contains("ux_autonomy_sessions_schedule_occurrence", sessions.Keys);
        Assert.Contains("UNIQUE", sessions["ux_autonomy_sessions_schedule_occurrence"], StringComparison.Ordinal);
        Assert.Contains("ix_autonomy_sessions_project_status_scheduled", sessions.Keys);

        var proposals = await SchemaCatalog.IndexesAsync(Fixture.ConnectionString, "AutonomyProposals");
        Assert.Contains("ux_autonomy_proposals_session_ordinal", proposals.Keys);
        Assert.Contains(
            "UNIQUE",
            proposals["ux_autonomy_proposals_session_ordinal"],
            StringComparison.Ordinal);

        var decisions = await SchemaCatalog.IndexesAsync(Fixture.ConnectionString, "AutonomyDecisions");
        Assert.Contains("ux_autonomy_decisions_proposal", decisions.Keys);
        Assert.Contains(
            "\"ProposalId\" IS NOT NULL",
            decisions["ux_autonomy_decisions_proposal"],
            StringComparison.Ordinal);

        var tasks = await SchemaCatalog.IndexesAsync(Fixture.ConnectionString, "TaskItems");
        Assert.Contains("IX_TaskItems_AutonomySessionId", tasks.Keys);
        Assert.Contains("IX_TaskItems_AutonomyProposalId", tasks.Keys);
    }

    [Fact]
    public async Task OccurrenceIndex_RejectsASecondSessionForTheSameScheduleOccurrence()
    {
        var project = TestData.NewProject($"autonomy-occurrence-{Guid.NewGuid():N}");
        var schedule = NewSchedule(project);
        var start = new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);
        var key = AutonomyScheduleCalculator.OccurrenceKey(schedule.Id, start);

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, schedule);
            db.Add(NewSession(project, schedule, key, start));
            await db.SaveChangesAsync();
        }

        await using (var db = Database.CreateDbContext())
        {
            db.Add(NewSessionById(project.Id, schedule.Id, key, start));

            var violation = await AssertUniqueViolationAsync(() => db.SaveChangesAsync());
            Assert.Equal("ux_autonomy_sessions_schedule_occurrence", violation.ConstraintName);
        }

        // The same key on a different schedule is a different occurrence and is allowed.
        var otherSchedule = NewScheduleForProject(project.Id, "other schedule");
        await using (var db = Database.CreateDbContext())
        {
            db.Add(otherSchedule);
            db.Add(NewSessionById(project.Id, otherSchedule.Id, key, start));
            await db.SaveChangesAsync();
        }

        await using var verify = Database.CreateDbContext();
        Assert.Equal(2, await verify.AutonomySessions.CountAsync());
    }

    [Fact]
    public async Task ProposalIndex_RejectsASecondProposalAtTheSameOrdinalAndAllowsTheNextOrdinal()
    {
        var project = TestData.NewProject($"autonomy-proposal-{Guid.NewGuid():N}");
        var session = NewSession(
            project,
            schedule: null,
            $"manual:{Guid.NewGuid():N}",
            DateTimeOffset.UtcNow);

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, session);
            db.Add(NewProposal(session, "first proposal", ordinal: 1));
            await db.SaveChangesAsync();
        }

        await using (var db = Database.CreateDbContext())
        {
            db.Add(NewProposalById(session.Id, "duplicate proposal", ordinal: 1));

            var violation = await AssertUniqueViolationAsync(() => db.SaveChangesAsync());
            Assert.Equal("ux_autonomy_proposals_session_ordinal", violation.ConstraintName);
        }

        // A session may submit up to MaxProposals, each with its own unique ordinal.
        await using (var db = Database.CreateDbContext())
        {
            db.Add(NewProposalById(session.Id, "second proposal", ordinal: 2));
            await db.SaveChangesAsync();
        }

        var otherSession = NewSessionById(
            project.Id,
            scheduleId: null,
            $"manual:{Guid.NewGuid():N}",
            DateTimeOffset.UtcNow);

        await using (var db = Database.CreateDbContext())
        {
            db.Add(otherSession);
            db.Add(NewProposalById(otherSession.Id, "another session's proposal", ordinal: 1));
            await db.SaveChangesAsync();
        }

        await using var verify = Database.CreateDbContext();
        Assert.Equal(3, await verify.AutonomyProposals.CountAsync());
    }

    [Fact]
    public async Task ScheduleAndSession_PersistTheRunnerLimitsAndTypedStop()
    {
        var project = TestData.NewProject($"autonomy-limits-{Guid.NewGuid():N}");
        var schedule = NewSchedule(project);
        schedule.DurationMinutes = 90;
        schedule.MaxProposals = 4;
        schedule.BudgetCapUsd = 12.5m;

        var session = NewSession(
            project,
            schedule,
            AutonomyScheduleCalculator.OccurrenceKey(
                schedule.Id,
                new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero)),
            new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero));
        session.Status = AutonomySessionStatus.Failed;
        session.StopReason = AutonomyStopReason.BudgetExhausted;
        session.EndsAt = session.ScheduledFor.AddMinutes(90);
        session.MaxProposals = 4;
        session.BudgetCapUsd = 12.5m;
        session.Error = "budget spent";

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, schedule, session);
            await db.SaveChangesAsync();
        }

        await using var verify = Database.CreateDbContext();
        var savedSchedule = await verify.AutonomySchedules.AsNoTracking().SingleAsync();
        var savedSession = await verify.AutonomySessions.AsNoTracking().SingleAsync();

        Assert.Equal(90, savedSchedule.DurationMinutes);
        Assert.Equal(4, savedSchedule.MaxProposals);
        Assert.Equal(12.5m, savedSchedule.BudgetCapUsd);
        Assert.Equal(AutonomyStopReason.BudgetExhausted, savedSession.StopReason);
        Assert.Equal(session.EndsAt, savedSession.EndsAt);
        Assert.Equal(4, savedSession.MaxProposals);
        Assert.Equal(12.5m, savedSession.BudgetCapUsd);
    }

    [Fact]
    public async Task DecisionIndex_RejectsASecondDecisionForTheSameProposal()
    {
        var project = TestData.NewProject($"autonomy-decision-{Guid.NewGuid():N}");
        var session = NewSession(
            project,
            schedule: null,
            $"manual:{Guid.NewGuid():N}",
            DateTimeOffset.UtcNow);
        var proposal = NewProposal(session, "decided proposal");

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, session);
            db.Add(proposal);
            db.Add(NewDecision(session, proposal, AutonomyDecisionKind.Approve));
            await db.SaveChangesAsync();
        }

        await using (var db = Database.CreateDbContext())
        {
            db.Add(NewDecisionById(session.Id, proposal.Id, AutonomyDecisionKind.Reject));

            var violation = await AssertUniqueViolationAsync(() => db.SaveChangesAsync());
            Assert.Equal("ux_autonomy_decisions_proposal", violation.ConstraintName);
        }
    }

    [Fact]
    public async Task Schedule_PersistsTheDisabledFlagExactly()
    {
        var project = TestData.NewProject($"autonomy-disabled-{Guid.NewGuid():N}");
        var disabled = NewSchedule(project, name: "disabled schedule");
        disabled.Enabled = false;
        var enabled = NewSchedule(project, name: "enabled schedule");

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, disabled, enabled);
            await db.SaveChangesAsync();
        }

        await using var verify = Database.CreateDbContext();
        var savedDisabled = await verify.AutonomySchedules
            .AsNoTracking()
            .SingleAsync(schedule => schedule.Id == disabled.Id);
        var savedEnabled = await verify.AutonomySchedules
            .AsNoTracking()
            .SingleAsync(schedule => schedule.Id == enabled.Id);

        Assert.False(savedDisabled.Enabled);
        Assert.True(savedEnabled.Enabled);
    }

    [Fact]
    public async Task ScheduleNames_AreUniquePerProject()
    {
        var project = TestData.NewProject($"autonomy-name-{Guid.NewGuid():N}");
        var first = NewSchedule(project, name: "nightly review");

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, first);
            await db.SaveChangesAsync();
        }

        await using (var db = Database.CreateDbContext())
        {
            db.Add(NewScheduleForProject(project.Id, "nightly review"));

            var violation = await AssertUniqueViolationAsync(() => db.SaveChangesAsync());
            Assert.Equal("IX_AutonomySchedules_ProjectId_Name", violation.ConstraintName);
        }

        // The same operator-facing name in another project is a different schedule.
        var otherProject = TestData.NewProject($"autonomy-name-other-{Guid.NewGuid():N}");
        await using (var db = Database.CreateDbContext())
        {
            db.Add(otherProject);
            db.Add(NewScheduleForProject(otherProject.Id, "nightly review"));
            await db.SaveChangesAsync();
        }

        await using var verify = Database.CreateDbContext();
        Assert.Equal(
            2,
            await verify.AutonomySchedules.CountAsync(schedule => schedule.Name == "nightly review"));
    }

    [Fact]
    public async Task TaskItems_StoreTheAutonomyLinksAndTheSessionWorkScope()
    {
        var project = TestData.NewProject($"autonomy-task-{Guid.NewGuid():N}");
        var schedule = NewSchedule(project);
        var start = new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);
        var session = NewSession(
            project,
            schedule,
            AutonomyScheduleCalculator.OccurrenceKey(schedule.Id, start),
            start);
        var proposal = NewProposal(session, "task proposal");
        var task = TestData.NewTask(project, "autonomy task");
        task.AutonomySession = session;
        task.AutonomyProposal = proposal;
        task.WorkScope = AutonomyWorkScope.ForSession(session.Id);

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, schedule, session, proposal, task);
            await db.SaveChangesAsync();
        }

        await using var verify = Database.CreateDbContext();
        var saved = await verify.TaskItems.AsNoTracking().SingleAsync(item => item.Id == task.Id);

        Assert.Equal(session.Id, saved.AutonomySessionId);
        Assert.Equal(proposal.Id, saved.AutonomyProposalId);
        Assert.Equal(AutonomyWorkScope.ForSession(session.Id), saved.WorkScope);
        Assert.True(AutonomyWorkScope.TryParse(saved.WorkScope, out var sessionId));
        Assert.Equal(session.Id, sessionId);
    }

    [Fact]
    public async Task DeletingASession_ClearsTheTaskLinksWithoutDeletingTheTask()
    {
        var project = TestData.NewProject($"autonomy-null-{Guid.NewGuid():N}");
        var session = NewSession(
            project,
            schedule: null,
            $"manual:{Guid.NewGuid():N}",
            DateTimeOffset.UtcNow);
        var proposal = NewProposal(session, "proposal");
        var task = TestData.NewTask(project, "linked task");
        task.AutonomySession = session;
        task.AutonomyProposal = proposal;

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, session, proposal, task);
            await db.SaveChangesAsync();
        }

        await using (var db = Database.CreateDbContext())
        {
            var savedSession = await db.AutonomySessions.SingleAsync(item => item.Id == session.Id);
            db.AutonomySessions.Remove(savedSession);
            await db.SaveChangesAsync();
        }

        await using var verify = Database.CreateDbContext();
        var savedTask = await verify.TaskItems.AsNoTracking().SingleAsync(item => item.Id == task.Id);
        Assert.Null(savedTask.AutonomySessionId);
        Assert.Null(savedTask.AutonomyProposalId);
    }

    [Fact]
    public async Task DownMigration_RemovesOnlyTheAutonomyDelta()
    {
        await using var temp = await TemporaryDatabase.CreateAsync(Fixture.ConnectionString);

        await using (var db = temp.CreateDbContext())
        {
            await db.Database.MigrateAsync();
            var previous = db.Database.GetMigrations()
                .Single(migration => migration.EndsWith("_AddProjectArchivedAt", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(previous);
        }

        foreach (var table in new[]
                 {
                     "AutonomySchedules",
                     "AutonomySessions",
                     "AutonomyProposals",
                     "AutonomyReports",
                     "AutonomyDecisions"
                 })
        {
            Assert.False(await SchemaCatalog.TableExistsAsync(temp.ConnectionString, table));
        }

        Assert.False(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "TaskItems", "AutonomySessionId"));
        Assert.False(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "TaskItems", "AutonomyProposalId"));
        Assert.True(await SchemaCatalog.TableExistsAsync(temp.ConnectionString, "TaskItems"));
        Assert.True(await SchemaCatalog.ColumnExistsAsync(temp.ConnectionString, "Projects", "ArchivedAt"));
    }

    private static AutonomyReport NewReport(AutonomySession session, int version) => new()
    {
        Session = session,
        Kind = AutonomyReportKind.Outcome,
        Title = $"Autonomy report v{version}",
        Body = "report",
        SchemaVersion = "autonomy-report/v1",
        Version = version,
        ContentHash = new string('a', 64),
        Trigger = "window_end",
        GeneratedAt = DateTimeOffset.UtcNow,
        PayloadJson = "{}"
    };

    private static AutonomyReport NewReportById(Guid sessionId, int version) => new()
    {
        SessionId = sessionId,
        Kind = AutonomyReportKind.Outcome,
        Title = $"Autonomy report v{version}",
        Body = "report",
        SchemaVersion = "autonomy-report/v1",
        Version = version,
        ContentHash = new string('a', 64),
        Trigger = "window_end",
        GeneratedAt = DateTimeOffset.UtcNow,
        PayloadJson = "{}"
    };

    private static AutonomySchedule NewSchedule(Project project, string? name = null)
    {
        var start = new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);
        return new AutonomySchedule
        {
            Project = project,
            Name = name ?? $"schedule-{Guid.NewGuid():N}",
            Objective = "test",
            Recurrence = AutonomyRecurrence.Daily,
            TimeZoneId = "UTC",
            StartAt = start
        };
    }

    private static AutonomySchedule NewScheduleForProject(Guid projectId, string name) =>
        new()
        {
            ProjectId = projectId,
            Name = name,
            Objective = "test",
            Recurrence = AutonomyRecurrence.Daily,
            TimeZoneId = "UTC",
            StartAt = new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero)
        };

    private static AutonomySession NewSession(
        Project project,
        AutonomySchedule? schedule,
        string occurrenceKey,
        DateTimeOffset scheduledFor) => new()
    {
        Project = project,
        Schedule = schedule,
        OccurrenceKey = occurrenceKey,
        ScheduledFor = scheduledFor,
        Objective = "test"
    };

    private static AutonomySession NewSessionById(
        Guid projectId,
        Guid? scheduleId,
        string occurrenceKey,
        DateTimeOffset scheduledFor) => new()
    {
        ProjectId = projectId,
        ScheduleId = scheduleId,
        OccurrenceKey = occurrenceKey,
        ScheduledFor = scheduledFor,
        Objective = "test"
    };

    private static AutonomyProposal NewProposal(
        AutonomySession session,
        string title,
        int ordinal = 1) => new()
    {
        Session = session,
        Ordinal = ordinal,
        Title = title,
        Summary = "summary",
        Rationale = "rationale"
    };

    private static AutonomyProposal NewProposalById(
        Guid sessionId,
        string title,
        int ordinal = 1) => new()
    {
        SessionId = sessionId,
        Ordinal = ordinal,
        Title = title,
        Summary = "summary",
        Rationale = "rationale"
    };

    private static AutonomyDecision NewDecision(
        AutonomySession session,
        AutonomyProposal proposal,
        AutonomyDecisionKind kind) => new()
    {
        Session = session,
        Proposal = proposal,
        Kind = kind,
        Actor = "human"
    };

    private static AutonomyDecision NewDecisionById(
        Guid sessionId,
        Guid proposalId,
        AutonomyDecisionKind kind) => new()
    {
        SessionId = sessionId,
        ProposalId = proposalId,
        Kind = kind,
        Actor = "human"
    };

    private static async Task<PostgresException> AssertUniqueViolationAsync(Func<Task> action)
    {
        var exception = await Assert.ThrowsAsync<DbUpdateException>(action);
        var postgres = Assert.IsType<PostgresException>(exception.InnerException);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, postgres.SqlState);
        return postgres;
    }
}
