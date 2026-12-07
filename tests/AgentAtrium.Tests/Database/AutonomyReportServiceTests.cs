using AgentAtrium.Core.Autonomy;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Autonomy;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// Exercises the durable autonomy report against real PostgreSQL rows and a real evidence folder.
/// The assertions compare the API-facing payload with the rows that produced it, so a report can
/// never pass by describing data the session did not persist.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class AutonomyReportServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SeededSession_ProducesTheExactSchemaAndPersistsIt()
    {
        using var temp = new TemporaryReportRoot();
        var (store, service) = CreateReportServices(temp, Now);
        var scenario = await AutonomyReportScenarioFactory.SeedAsync(
            Database,
            Now,
            store,
            includeEvidence: true,
            worktreePath: temp.Worktree);

        var result = await service.GetAsync(scenario.Session.Id);

        Assert.True(result.Succeeded, result.Message);
        var view = result.Report!;
        Assert.Equal(1, view.Version);
        Assert.Equal("window_end", view.Trigger);
        Assert.Equal(64, view.ContentHash.Length);

        var report = view.Report;
        Assert.Equal("autonomy-report/v1", report.Schema);
        Assert.Equal(scenario.Session.Id, report.SessionId);
        Assert.Equal(ToIso(scenario.Session.StartedAt!.Value), report.Window.Start);
        Assert.Equal(ToIso(Now), report.Window.End);
        Assert.Equal("daily", report.Schedule.Recurrence);
        Assert.Equal("daily", report.Schedule.Cadence);
        Assert.Equal("Europe/Prague", report.Schedule.TimeZone);
        Assert.Equal(scenario.Schedule.Id.ToString("D"), report.Schedule.ScheduleId);
        Assert.Equal(scenario.Session.OccurrenceKey, report.Schedule.OccurrenceKey);
        Assert.Equal(1, report.ProposalCount);
        Assert.Equal(Now, report.GeneratedAt);

        var completed = Assert.Single(report.CompletedTasks);
        Assert.Equal(scenario.CompletedTask.Id.ToString("D"), completed.TaskId);
        Assert.Equal(scenario.CompletedRun.Id.ToString("D"), completed.RunId);
        Assert.Equal(AutonomyReportScenarioFactory.CompletedTitle, completed.Title);
        Assert.Equal("done", completed.Status);
        Assert.Equal(AutonomyReportScenarioFactory.CompletedBranch, completed.Branch);
        Assert.Equal(AutonomyReportScenarioFactory.CompletedCommit, completed.Commit);
        Assert.Equal(AutonomyReportScenarioFactory.VerifyCommand, completed.VerifyCommand);
        Assert.Equal("0", completed.VerifyExitCode);
        Assert.Equal("1500", completed.VerifyDurationMs);
        Assert.Equal("approve", completed.Review.Verdict);
        Assert.Equal("The parser matches the ledger.", completed.Review.Summary);
        var completedFinding = Assert.Single(completed.Review.Findings);
        Assert.Equal("src/Invoice.cs", completedFinding.File);
        Assert.Equal("42", completedFinding.Line);
        Assert.Equal("nit", completedFinding.Severity);
        Assert.Equal("Use the shared money formatter.", completedFinding.Message);

        var blocked = Assert.Single(report.BlockedTasks);
        Assert.Equal(scenario.BlockedTask.Id.ToString("D"), blocked.TaskId);
        Assert.Equal("blocked", blocked.Status);
        Assert.Equal("maxattempts", blocked.StopReason);
        Assert.Equal("reject", blocked.Review.Verdict);
        Assert.Equal("blocker", Assert.Single(blocked.Review.Findings).Severity);

        Assert.Equal(AutonomyReportSchema.RiskHigh, report.Risk);
        Assert.Equal(AutonomyReportSchema.DecisionReject, report.RecommendedDecision);
        Assert.Equal(AutonomyReportSchema.EvidencePresent, report.Evidence.Status);
        var evidence = Assert.Single(report.Evidence.Manifest);
        Assert.Equal(scenario.CompletedRun.Id.ToString("D"), evidence.RunId);
        Assert.Equal(AutonomyReportScenarioFactory.StoredScreenshotFile, evidence.File);
        Assert.Equal(AutonomyReportScenarioFactory.ScreenshotTitle, evidence.Title);
        Assert.Equal(AutonomyReportScenarioFactory.ScreenshotCaption, evidence.Caption);
        Assert.EndsWith(AutonomyReportScenarioFactory.StoredScreenshotFile, evidence.Path, StringComparison.Ordinal);
        Assert.Equal([evidence.Path], report.Evidence.ScreenshotPaths);

        Assert.Equal(2, report.Tests.Count);
        var passed = Assert.Single(report.Tests, test => test.Status == "passed");
        Assert.Equal("0", passed.ExitCode);
        Assert.Equal("1500", passed.DurationMs);
        var failed = Assert.Single(report.Tests, test => test.Status == "failed");
        Assert.Equal("1", failed.ExitCode);
        Assert.Equal("2400", failed.DurationMs);

        await using var db = Database.CreateDbContext();
        var row = await db.AutonomyReports.AsNoTracking().SingleAsync();
        Assert.Equal(AutonomyReportSchema.Version, row.SchemaVersion);
        Assert.Equal(1, row.Version);
        Assert.Equal(view.ContentHash, row.ContentHash);
        Assert.Equal("window_end", row.Trigger);
        Assert.Equal(Now, row.GeneratedAt);
        Assert.Equal(Now, row.CreatedAt);
        Assert.Equal(AutonomyReportKind.Outcome, row.Kind);
        Assert.Contains("Autonomy report v1", row.Title, StringComparison.Ordinal);
        Assert.Contains("1 completed", row.Body, StringComparison.Ordinal);
        Assert.Contains("1 blocked", row.Body, StringComparison.Ordinal);
        Assert.Equal(scenario.Session.Id, row.SessionId);
        Assert.Equal(Now, row.WindowEnd);

        var roundTrip = AutonomyReportJson.Deserialize(row.PayloadJson);
        Assert.NotNull(roundTrip);
        Assert.Equal(report.Schema, roundTrip!.Schema);
        Assert.Equal(report.SessionId, roundTrip.SessionId);
        Assert.Equal(report.CompletedTasks.Count, roundTrip.CompletedTasks.Count);
        Assert.Equal(view.ContentHash, AutonomyReportJson.ContentHash(roundTrip));
    }

    [Fact]
    public async Task WindowEndGeneration_IsIdempotentAndRegenerationCreatesNewVersions()
    {
        using var temp = new TemporaryReportRoot();
        var (store, service) = CreateReportServices(temp, Now);
        var scenario = await AutonomyReportScenarioFactory.SeedAsync(
            Database,
            Now,
            store,
            worktreePath: temp.Worktree);

        var first = await service.GetAsync(scenario.Session.Id);
        Assert.True(first.Succeeded, first.Message);
        var repeated = await service.GenerateAtWindowEndAsync(scenario.Session.Id);
        Assert.True(repeated.Succeeded, repeated.Message);

        Assert.Equal(first.Report!.Id, repeated.Report!.Id);
        Assert.Equal(first.Report.Version, repeated.Report.Version);
        Assert.Equal(first.Report.ContentHash, repeated.Report.ContentHash);
        Assert.Equal(1, first.Report.Version);

        var regenerated = await service.RegenerateAsync(scenario.Session.Id);
        Assert.True(regenerated.Succeeded, regenerated.Message);
        Assert.Equal(2, regenerated.Report!.Version);
        Assert.Equal(first.Report.ContentHash, regenerated.Report.ContentHash);
        Assert.Equal("on_demand", regenerated.Report.Trigger);
        Assert.NotEqual(first.Report.Id, regenerated.Report.Id);

        await using (var db = Database.CreateDbContext())
        {
            var completed = await db.TaskItems.SingleAsync(task => task.Id == scenario.CompletedTask.Id);
            completed.Title = "Add the invoice parser with totals";
            await db.SaveChangesAsync();
        }

        var changed = await service.RegenerateAsync(scenario.Session.Id);
        Assert.True(changed.Succeeded, changed.Message);
        Assert.Equal(3, changed.Report!.Version);
        Assert.NotEqual(first.Report.ContentHash, changed.Report.ContentHash);
        Assert.Equal(
            "Add the invoice parser with totals",
            Assert.Single(changed.Report.Report.CompletedTasks).Title);

        await using var verify = Database.CreateDbContext();
        var rows = await verify.AutonomyReports.AsNoTracking()
            .OrderBy(report => report.Version)
            .ToArrayAsync();
        Assert.Equal([1, 2, 3], rows.Select(row => row.Version).ToArray());
        Assert.Equal(rows[0].ContentHash, rows[1].ContentHash);
        Assert.NotEqual(rows[1].ContentHash, rows[2].ContentHash);
    }

    [Fact]
    public async Task WindowEndSweep_GeneratesForAnEndedSessionNobodyReadAndIsIdempotent()
    {
        using var temp = new TemporaryReportRoot();
        var (store, service) = CreateReportServices(temp, Now);
        var ended = await AutonomyReportScenarioFactory.SeedAsync(
            Database,
            Now,
            store,
            worktreePath: temp.Worktree);
        var open = await AutonomyReportScenarioFactory.SeedAsync(
            Database,
            Now,
            store,
            sessionEnded: false,
            scheduledFor: Now.AddHours(-2),
            scheduleStartAt: Now.AddHours(-2),
            worktreePath: temp.Worktree);

        var generated = await service.GenerateDueWindowEndReportsAsync();

        Assert.Equal(1, generated);
        await using (var db = Database.CreateDbContext())
        {
            var row = await db.AutonomyReports.AsNoTracking().SingleAsync();
            Assert.Equal(ended.Session.Id, row.SessionId);
            Assert.Equal("window_end", row.Trigger);
            Assert.Equal(1, row.Version);
        }

        // The open session must not be reported early, and a second sweep must not add a version.
        Assert.Equal(0, await service.GenerateDueWindowEndReportsAsync());
        await using var verify = Database.CreateDbContext();
        Assert.DoesNotContain(
            await verify.AutonomyReports.AsNoTracking().ToArrayAsync(),
            report => report.SessionId == open.Session.Id);
    }

    [Fact]
    public async Task SessionWithOnlyTheDurableWindowEnd_IsReportedAtWindowEnd()
    {
        using var temp = new TemporaryReportRoot();
        var (store, service) = CreateReportServices(temp, Now);
        var endsAt = Now.AddMinutes(-5);
        var scenario = await AutonomyReportScenarioFactory.SeedAsync(
            Database,
            Now,
            store,
            sessionEnded: false,
            scheduledFor: Now.AddHours(-2),
            scheduleStartAt: Now.AddHours(-2),
            sessionEndsAt: endsAt,
            worktreePath: temp.Worktree);

        // The runner persists EndsAt when it starts a session and EndedAt only when it finalizes.
        // The window-end sweep must report the durable end even before finalization writes EndedAt.
        Assert.Equal(1, await service.GenerateDueWindowEndReportsAsync());

        var result = await service.GetAsync(scenario.Session.Id);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal("window_end", result.Report!.Trigger);
        Assert.Equal(ToIso(endsAt), result.Report.Report.Window.End);

        Assert.Equal(0, await service.GenerateDueWindowEndReportsAsync());
    }

    [Fact]
    public async Task OnDemandReport_IsCreatedBeforeTheWindowEndAndGetThenReadsIt()
    {
        using var temp = new TemporaryReportRoot();
        var (store, service) = CreateReportServices(temp, Now);
        var scenario = await AutonomyReportScenarioFactory.SeedAsync(
            Database,
            Now,
            store,
            sessionEnded: false,
            scheduledFor: Now.AddHours(-2),
            scheduleStartAt: Now.AddHours(-2),
            worktreePath: temp.Worktree);

        var before = await service.GetAsync(scenario.Session.Id);
        Assert.False(before.Succeeded);
        Assert.Equal(AutonomyReportError.NotReady, before.Error);

        var generated = await service.RegenerateAsync(scenario.Session.Id);
        Assert.True(generated.Succeeded, generated.Message);
        Assert.Equal("on_demand", generated.Report!.Trigger);
        Assert.Equal(1, generated.Report.Version);
        Assert.NotEqual(AutonomyReportSchema.Missing, generated.Report.Report.Window.End);
        Assert.True(
            DateTimeOffset.Parse(generated.Report.Report.Window.End) > Now,
            "The on-demand report keeps the future window end instead of inventing one.");

        var read = await service.GetAsync(scenario.Session.Id);
        Assert.True(read.Succeeded, read.Message);
        Assert.Equal(generated.Report.Id, read.Report!.Id);
        Assert.Equal(generated.Report.Version, read.Report.Version);

        var atWindowEnd = await service.GenerateAtWindowEndAsync(scenario.Session.Id);
        Assert.False(atWindowEnd.Succeeded);
        Assert.Equal(AutonomyReportError.NotReady, atWindowEnd.Error);
    }

    [Fact]
    public async Task MissingEvidenceAndReviewer_UseExplicitMissingMarkers()
    {
        using var temp = new TemporaryReportRoot();
        var (store, service) = CreateReportServices(temp, Now);
        var scenario = await AutonomyReportScenarioFactory.SeedAsync(
            Database,
            Now,
            store,
            worktreePath: temp.Worktree);

        // Remove the reviewer approvals and re-point the completed run at a task with no branch or
        // commit so the report has to say "missing" instead of filling the gaps.
        await using (var db = Database.CreateDbContext())
        {
            var approvals = await db.Approvals.ToArrayAsync();
            db.Approvals.RemoveRange(approvals);
            var run = await db.Runs.SingleAsync(row => row.Id == scenario.CompletedRun.Id);
            run.BranchName = null;
            run.CommitSha = null;
            run.VerifyCommand = null;
            run.VerifyExitCode = null;
            run.VerifyDurationMs = null;
            var blockedRun = await db.Runs.SingleAsync(row => row.Id == scenario.BlockedRun.Id);
            blockedRun.VerifyCommand = null;
            blockedRun.VerifyExitCode = null;
            blockedRun.VerifyDurationMs = null;
            await db.SaveChangesAsync();
        }

        var result = await service.GetAsync(scenario.Session.Id);
        Assert.True(result.Succeeded, result.Message);
        var payload = result.Report!.Report;

        var completed = Assert.Single(payload.CompletedTasks);
        Assert.Equal(AutonomyReportSchema.Missing, completed.Branch);
        Assert.Equal(AutonomyReportSchema.Missing, completed.Commit);
        Assert.Equal(AutonomyReportSchema.Missing, completed.VerifyCommand);
        Assert.Equal(AutonomyReportSchema.Missing, completed.VerifyExitCode);
        Assert.Equal(AutonomyReportSchema.Missing, completed.VerifyDurationMs);
        Assert.Equal(AutonomyReportSchema.Missing, completed.Review.Verdict);
        Assert.Equal(AutonomyReportSchema.Missing, completed.Review.Summary);
        Assert.Empty(completed.Review.Findings);
        Assert.Equal(AutonomyReportSchema.Missing, payload.Review.Verdict);
        Assert.Equal(AutonomyReportSchema.EvidenceMissing, payload.Evidence.Status);
        Assert.Empty(payload.Evidence.Manifest);
        Assert.Empty(payload.Evidence.ScreenshotPaths);
        Assert.Empty(payload.Tests);
        Assert.Equal(AutonomyReportSchema.RiskHigh, payload.Risk);
        Assert.Equal(AutonomyReportSchema.DecisionReject, payload.RecommendedDecision);
    }

    [Fact]
    public async Task OnDemandVersion_DoesNotSuppressTheWindowEndVersion()
    {
        using var temp = new TemporaryReportRoot();
        var (store, service) = CreateReportServices(temp, Now);
        var scenario = await AutonomyReportScenarioFactory.SeedAsync(
            Database,
            Now,
            store,
            worktreePath: temp.Worktree);

        var onDemand = await service.RegenerateAsync(scenario.Session.Id);
        Assert.True(onDemand.Succeeded, onDemand.Message);
        Assert.Equal("on_demand", onDemand.Report!.Trigger);
        Assert.Equal(1, onDemand.Report.Version);

        // The state changes after the on-demand snapshot. The window-end version must still be
        // written and must describe the changed state, not return the earlier on-demand report.
        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == scenario.CompletedTask.Id);
            task.Title = "Add the invoice parser with totals";
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, await service.GenerateDueWindowEndReportsAsync());

        var windowEnd = await service.GetAsync(scenario.Session.Id);
        Assert.True(windowEnd.Succeeded, windowEnd.Message);
        Assert.Equal("window_end", windowEnd.Report!.Trigger);
        Assert.Equal(2, windowEnd.Report.Version);
        Assert.NotEqual(onDemand.Report.ContentHash, windowEnd.Report.ContentHash);
        Assert.Equal(
            "Add the invoice parser with totals",
            Assert.Single(windowEnd.Report.Report.CompletedTasks).Title);

        // The window-end version now exists; a repeated sweep adds nothing.
        Assert.Equal(0, await service.GenerateDueWindowEndReportsAsync());
        await using var verify = Database.CreateDbContext();
        var rows = await verify.AutonomyReports.AsNoTracking()
            .OrderBy(report => report.Version)
            .ToArrayAsync();
        Assert.Equal([1, 2], rows.Select(row => row.Version).ToArray());
        Assert.Equal(["on_demand", "window_end"], rows.Select(row => row.Trigger).ToArray());
    }

    [Fact]
    public async Task StoredPayloadThatDoesNotMatchItsRow_IsRejectedInsteadOfReturningEmptyData()
    {
        using var temp = new TemporaryReportRoot();
        var (store, service) = CreateReportServices(temp, Now);
        var scenario = await AutonomyReportScenarioFactory.SeedAsync(
            Database,
            Now,
            store,
            worktreePath: temp.Worktree);

        // A pre-payload row migrated to the current schema would deserialize to an empty payload:
        // no session id and every field missing. Returning that would invent an empty report.
        await using (var db = Database.CreateDbContext())
        {
            db.AutonomyReports.Add(new AutonomyReport
            {
                SessionId = scenario.Session.Id,
                Kind = AutonomyReportKind.Outcome,
                Title = "legacy report",
                Body = "legacy",
                SchemaVersion = AutonomyReportSchema.Version,
                Version = 1,
                ContentHash = string.Empty,
                Trigger = "window_end",
                WindowStart = scenario.Session.StartedAt,
                WindowEnd = Now,
                GeneratedAt = Now,
                PayloadJson = "{}",
                CreatedAt = Now
            });
            await db.SaveChangesAsync();
        }

        var rejected = await service.GetAsync(scenario.Session.Id);
        Assert.False(rejected.Succeeded);
        Assert.Equal(AutonomyReportError.InvalidPayload, rejected.Error);
        Assert.Null(rejected.Report);

        var regenerated = await service.RegenerateAsync(scenario.Session.Id);
        Assert.True(regenerated.Succeeded, regenerated.Message);
        Assert.Equal(2, regenerated.Report!.Version);
        Assert.Equal(scenario.Session.Id, regenerated.Report.Report.SessionId);

        var read = await service.GetAsync(scenario.Session.Id);
        Assert.True(read.Succeeded, read.Message);
        Assert.Equal(2, read.Report!.Version);
        Assert.Equal(scenario.Session.Id, read.Report.Report.SessionId);
    }

    [Fact]
    public async Task ContentHash_IgnoresGeneratedTimeAndChangesWithInputs()
    {
        using var temp = new TemporaryReportRoot();
        var (store, service) = CreateReportServices(temp, Now);
        var scenario = await AutonomyReportScenarioFactory.SeedAsync(
            Database,
            Now,
            store,
            worktreePath: temp.Worktree);

        var first = await service.GetAsync(scenario.Session.Id);
        Assert.True(first.Succeeded, first.Message);

        var sameInputs = first.Report!.Report with { GeneratedAt = Now.AddHours(1) };
        Assert.Equal(
            first.Report.ContentHash,
            AutonomyReportJson.ContentHash(sameInputs));

        var changed = first.Report.Report with
        {
            Risk = AutonomyReportSchema.RiskLow,
            RecommendedDecision = AutonomyReportSchema.DecisionApprove
        };
        Assert.NotEqual(
            first.Report.ContentHash,
            AutonomyReportJson.ContentHash(changed));
    }

    [Fact]
    public async Task UnknownSession_ReturnsSessionNotFound()
    {
        using var temp = new TemporaryReportRoot();
        var (_, service) = CreateReportServices(temp, Now);

        var result = await service.GetAsync(Guid.NewGuid());
        Assert.False(result.Succeeded);
        Assert.Equal(AutonomyReportError.SessionNotFound, result.Error);

        var regenerate = await service.RegenerateAsync(Guid.NewGuid());
        Assert.False(regenerate.Succeeded);
        Assert.Equal(AutonomyReportError.SessionNotFound, regenerate.Error);
    }

    private (IReviewEvidenceStore Store, IAutonomyReportService Service) CreateReportServices(
        TemporaryReportRoot temp,
        DateTimeOffset now)
    {
        var store = new ReviewEvidenceStore(
            NullLogger<ReviewEvidenceStore>.Instance,
            Options.Create(new ReviewEvidenceOptions { RootPath = temp.Evidence }));
        var service = new AutonomyReportService(
            Database.CreateFactory(),
            store,
            new FixedTimeProvider(now),
            NullLogger<AutonomyReportService>.Instance);
        return (store, service);
    }

    private static string ToIso(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class TemporaryReportRoot : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("atrium-autonomy-report-").FullName;

        public string Evidence => Path.Combine(_root, "evidence");
        public string Worktree => Path.Combine(_root, "worktree");

        public void Dispose()
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // Temporary test data must never fail a test run.
            }
            catch (UnauthorizedAccessException)
            {
                // Temporary test data must never fail a test run.
            }
        }
    }
}
