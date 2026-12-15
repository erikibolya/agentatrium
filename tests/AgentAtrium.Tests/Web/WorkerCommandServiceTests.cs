using System.Data.Common;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AgentAtrium.Tests.Web;

/// <summary>The reverse-RPC command queue: enqueue, claim, complete, timeout and offline.</summary>
[Collection(DatabaseCollection.Name)]
public sealed class WorkerCommandServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task EnqueueAndNextAndComplete_RoundTripsThroughPostgres()
    {
        var clock = TimeProvider.System;
        var registry = new WorkerRegistryService(Database.CreateFactory(), clock);
        var commands = new WorkerCommandService(Database.CreateFactory(), clock, new PlatformMaintenanceAuditStore(Database.CreateFactory()));
        var workerId = await CreateWorkerAsync(registry);

        var wait = commands.EnqueueAndWaitAsync(
            workerId,
            "test.echo",
            new { value = 42 },
            TimeSpan.FromSeconds(10));

        var command = await NextAsync(commands, workerId);
        Assert.NotNull(command);
        Assert.Equal("test.echo", command!.Kind);
        Assert.Contains("\"value\": 42", command.PayloadJson, StringComparison.Ordinal);

        Assert.NotNull(await commands.CompleteAsync(
            workerId,
            command.Id,
            new WorkerCommandResultRequest(true, """{"value":42}""", null)));

        Assert.Equal("""{"value": 42}""", await wait);
        await using var db = Database.CreateDbContext();
        var row = await db.WorkerCommands.AsNoTracking().SingleAsync();
        Assert.Equal(WorkerCommandStatus.Completed, row.Status);
        Assert.Equal("""{"value": 42}""", row.ResultJson);
        Assert.NotNull(row.CompletedAt);
    }

    [Fact]
    public async Task NextAsync_WithLaneCapacity_SkipsAFullLaneAndClaimsTheNextAvailableLane()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);

        // The oldest command belongs to the OpenCode lane, which the worker does not advertise
        // because its queue is full. The Git command is newer and has the nearest deadline, so it
        // must be claimed while the OpenCode commands stay Pending.
        var openCodeLong = await InsertPendingCommandAsync(
            workerId,
            start,
            start.AddMinutes(10),
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/work","title":"long"}""");
        var git = await InsertPendingCommandAsync(
            workerId,
            start.AddSeconds(1),
            start.AddMinutes(1),
            WorkerCommandKinds.GitResolveHandle);
        var openCodeNext = await InsertPendingCommandAsync(
            workerId,
            start.AddSeconds(2),
            start.AddMinutes(12),
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/work","title":"next"}""");

        var claimed = await commands.NextAsync(workerId, ["Git"]);

        Assert.NotNull(claimed);
        Assert.Equal(git, claimed!.Id);
        await using (var db = Database.CreateDbContext())
        {
            var rows = await db.WorkerCommands.AsNoTracking().ToDictionaryAsync(command => command.Id);
            Assert.Equal(WorkerCommandStatus.Running, rows[git].Status);
            Assert.Equal(WorkerCommandStatus.Pending, rows[openCodeLong].Status);
            Assert.Equal(WorkerCommandStatus.Pending, rows[openCodeNext].Status);
        }

        // A worker with no free lane claims nothing, and the unclaimable rows are not failed.
        Assert.Null(await commands.NextAsync(workerId, []));
        await using (var afterEmptyClaim = Database.CreateDbContext())
        {
            Assert.Equal(
                2,
                await afterEmptyClaim.WorkerCommands.CountAsync(command =>
                    command.Status == WorkerCommandStatus.Pending));
        }

        // Once the OpenCode lane has room, deadline-first order claims the 10-minute command
        // before the 12-minute one even though both were enqueued earlier.
        var firstOpenCode = await commands.NextAsync(workerId, ["OpenCode"]);
        Assert.NotNull(firstOpenCode);
        Assert.Equal(openCodeLong, firstOpenCode!.Id);

        var secondOpenCode = await commands.NextAsync(workerId, ["OpenCode"]);
        Assert.NotNull(secondOpenCode);
        Assert.Equal(openCodeNext, secondOpenCode!.Id);
    }

    [Fact]
    public async Task DesignRender_ClaimsOnlyOnTheDesignRenderLane()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);

        var design = await InsertPendingCommandAsync(
            workerId,
            start,
            start.Add(WorkerCommandTimeouts.DesignRender),
            WorkerCommandKinds.DesignRender,
            """{"projectId":"00000000-0000-0000-0000-000000000001"}""");

        // A worker whose design lane is full can never claim the render for another lane.
        Assert.Null(await commands.NextAsync(workerId, ["Git", "CommandRun", "FileWrite"]));

        var claimed = await commands.NextAsync(workerId, ["DesignRender"]);
        Assert.NotNull(claimed);
        Assert.Equal(design, claimed!.Id);
        Assert.Equal(
            start + WorkerCommandTimeouts.DesignRender,
            claimed.ExpiresAt);
    }

    [Fact]
    public async Task NextAsync_ResolvesReviewerAndChatPayloadsIntoTheirReservedLanes()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);

        var run = await InsertPendingCommandAsync(
            workerId,
            start,
            start.AddMinutes(10),
            WorkerCommandKinds.OpenCodeWait,
            """{"sessionId":"ses_run","deadline":"2026-12-09T12:10:00+00:00"}""");
        var review = await InsertPendingCommandAsync(
            workerId,
            start.AddSeconds(1),
            start.AddMinutes(10),
            WorkerCommandKinds.OpenCodeWait,
            """{"sessionId":"ses_review","reviewer":true,"deadline":"2026-12-09T12:10:00+00:00"}""");
        var chat = await InsertPendingCommandAsync(
            workerId,
            start.AddSeconds(2),
            start.AddMinutes(10),
            WorkerCommandKinds.OpenCodeWait,
            """{"sessionId":"ses_chat","chat":true,"deadline":"2026-12-09T12:10:00+00:00"}""");

        // The SQL lane discriminator must agree with WorkerCommandLanes.Resolve: a run claim may
        // not take the reserved reviewer or chat commands.
        var runClaim = await commands.NextAsync(workerId, ["OpenCode"]);
        Assert.NotNull(runClaim);
        Assert.Equal(run, runClaim!.Id);

        var reviewClaim = await commands.NextAsync(workerId, ["OpenCodeReview"]);
        Assert.NotNull(reviewClaim);
        Assert.Equal(review, reviewClaim!.Id);

        var chatClaim = await commands.NextAsync(workerId, ["OpenCodeChat"]);
        Assert.NotNull(chatClaim);
        Assert.Equal(chat, chatClaim!.Id);
    }

    [Fact]
    public async Task FullTestSuiteCommandRun_ClaimsOnlyOnTheTestSuiteLane()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);

        var suite = await InsertPendingCommandAsync(
            workerId,
            start,
            start.AddMinutes(5),
            WorkerCommandKinds.CommandRun,
            """{"commandLine":"dotnet test AgentAtrium.slnx","workingDirectory":"/wt","fullTestSuite":true}""");

        // The suite lane is full: the command must stay Pending even though CommandRun is free.
        Assert.Null(await commands.NextAsync(workerId, ["CommandRun"]));
        await using (var db = Database.CreateDbContext())
        {
            var row = await db.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == suite);
            Assert.Equal(WorkerCommandStatus.Pending, row.Status);
        }

        // A regular command.run still belongs to the CommandRun lane, never to TestSuite.
        var regular = await InsertPendingCommandAsync(
            workerId,
            start.AddSeconds(1),
            start.AddMinutes(10),
            WorkerCommandKinds.CommandRun,
            """{"commandLine":"dotnet --version","workingDirectory":"/wt"}""");
        var regularClaim = await commands.NextAsync(workerId, ["CommandRun"]);
        Assert.NotNull(regularClaim);
        Assert.Equal(regular, regularClaim!.Id);

        // Once the suite lane has capacity, the full-suite command is claimed there.
        var suiteClaim = await commands.NextAsync(workerId, ["TestSuite"]);
        Assert.NotNull(suiteClaim);
        Assert.Equal(suite, suiteClaim!.Id);
        await using (var db = Database.CreateDbContext())
        {
            var rows = await db.WorkerCommands.AsNoTracking().ToDictionaryAsync(command => command.Id);
            Assert.Equal(WorkerCommandStatus.Running, rows[suite].Status);
            Assert.Equal(WorkerCommandStatus.Running, rows[regular].Status);
        }
    }

    [Fact]
    public async Task ConcurrentClaims_ReturnDistinctCommands()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);
        var first = await InsertPendingCommandAsync(workerId, start, start.AddMinutes(5));
        var second = await InsertPendingCommandAsync(workerId, start.AddSeconds(1), start.AddMinutes(5));

        var claimed = await Task.WhenAll(
            commands.NextAsync(workerId, ["Git"]),
            commands.NextAsync(workerId, ["Git"]));

        Assert.NotNull(claimed[0]);
        Assert.NotNull(claimed[1]);
        Assert.NotEqual(claimed[0]!.Id, claimed[1]!.Id);
        Assert.Equal(
            new[] { first, second }.OrderBy(id => id),
            new[] { claimed[0].Id, claimed[1].Id }.OrderBy(id => id));
    }

    [Fact]
    public async Task EnqueueAndWait_AtThePerKindPendingCap_ThrowsBackpressureWithoutInserting()
    {
        var clock = TimeProvider.System;
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);
        var now = clock.GetUtcNow();

        for (var index = 0; index < WorkerCommandService.MaxPendingCommandsPerKind; index++)
        {
            await InsertPendingCommandAsync(
                workerId,
                now.AddSeconds(index),
                now.AddMinutes(5),
                "test.echo");
        }

        var error = await Assert.ThrowsAsync<WorkerCommandBackpressureException>(() =>
            commands.EnqueueAndWaitAsync(
                workerId,
                "test.echo",
                new { value = 1 },
                TimeSpan.FromSeconds(5)));

        Assert.Contains("cap", error.Message, StringComparison.OrdinalIgnoreCase);
        await using var db = Database.CreateDbContext();
        Assert.Equal(
            WorkerCommandService.MaxPendingCommandsPerKind,
            await db.WorkerCommands.CountAsync(command => command.Kind == "test.echo"));
    }

    [Fact]
    public async Task PendingCap_OnTheRunLane_DoesNotBackpressureTheReviewerLane()
    {
        var clock = TimeProvider.System;
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);
        var now = clock.GetUtcNow();
        const string runWait = """{"sessionId":"ses_run","deadline":"2026-12-09T12:10:00+00:00"}""";

        for (var index = 0; index < WorkerCommandService.MaxPendingCommandsPerKind; index++)
        {
            await InsertPendingCommandAsync(
                workerId,
                now.AddSeconds(-index - 1),
                now.AddMinutes(10),
                WorkerCommandKinds.OpenCodeWait,
                runWait);
        }

        // The run lane is at its cap, so another run wait is backpressured...
        await Assert.ThrowsAsync<WorkerCommandBackpressureException>(() =>
            commands.EnqueueAndWaitAsync(
                workerId,
                WorkerCommandKinds.OpenCodeWait,
                new { sessionId = "ses_run_2", deadline = "2026-12-09T12:10:00+00:00" },
                TimeSpan.FromSeconds(5)));

        // ...but the reserved reviewer lane has its own share and accepts the same kind.
        var wait = commands.EnqueueAndWaitAsync(
            workerId,
            WorkerCommandKinds.OpenCodeWait,
            new
            {
                sessionId = "ses_review",
                reviewer = true,
                deadline = "2026-12-09T12:10:00+00:00"
            },
            TimeSpan.FromSeconds(10));

        WorkerCommandView? claimed = null;
        for (var attempt = 0; attempt < 50 && claimed is null; attempt++)
        {
            claimed = await commands.NextAsync(workerId, ["OpenCodeReview"]);
            if (claimed is null)
            {
                await Task.Delay(10);
            }
        }

        Assert.NotNull(claimed);
        Assert.NotNull(await commands.CompleteAsync(
            workerId,
            claimed!.Id,
            new WorkerCommandResultRequest(true, """{"ok":true}""", null)));
        Assert.Equal("""{"ok": true}""", await wait.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task EnqueueLiveCommand_AtTheLiveCap_SupersedesTheOldestPendingPoll()
    {
        var clock = TimeProvider.System;
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);
        var now = clock.GetUtcNow();

        var oldestId = await InsertPendingCommandAsync(
            workerId,
            now.AddSeconds(-10),
            now.AddHours(1),
            WorkerCommandKinds.OpenCodeLive);
        for (var index = 1; index < WorkerCommandService.MaxPendingLiveCommands; index++)
        {
            await InsertPendingCommandAsync(
                workerId,
                now.AddSeconds(-10 + index),
                now.AddHours(1),
                WorkerCommandKinds.OpenCodeLive);
        }

        var wait = commands.EnqueueAndWaitAsync(
            workerId,
            WorkerCommandKinds.OpenCodeLive,
            new { timeoutMilliseconds = 100 },
            TimeSpan.FromSeconds(10));

        // The live cap keeps the queue bounded by settling the oldest poll before the new row is
        // inserted; the other pending polls are untouched.
        Guid newestId = Guid.Empty;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && newestId == Guid.Empty)
        {
            await using var db = Database.CreateDbContext();
            var live = await db.WorkerCommands
                .AsNoTracking()
                .Where(command => command.Kind == WorkerCommandKinds.OpenCodeLive)
                .ToListAsync();
            if (live.Count == WorkerCommandService.MaxPendingLiveCommands + 1)
            {
                newestId = live.OrderByDescending(command => command.CreatedAt).First().Id;
            }
            else
            {
                await Task.Delay(10);
            }
        }

        Assert.NotEqual(Guid.Empty, newestId);

        // The new poll's short deadline makes it the first claim even though the old polls were
        // enqueued earlier; completing it releases the waiting caller.
        var claimed = await commands.NextAsync(workerId, ["OpenCodeLive"]);
        Assert.NotNull(claimed);
        Assert.Equal(newestId, claimed!.Id);
        Assert.NotNull(await commands.CompleteAsync(
            workerId,
            newestId,
            new WorkerCommandResultRequest(true, """{"ok":true}""", null)));
        Assert.Equal("""{"ok": true}""", await wait.WaitAsync(TimeSpan.FromSeconds(5)));

        await using var after = Database.CreateDbContext();
        var rows = await after.WorkerCommands.AsNoTracking().ToListAsync();
        var superseded = rows.Single(command => command.Id == oldestId);
        Assert.Equal(WorkerCommandStatus.Failed, superseded.Status);
        Assert.Equal(WorkerCommandFailureReason.WorkerCommandSuperseded, superseded.FailureReason);
        Assert.Contains("superseded", superseded.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            WorkerCommandService.MaxPendingLiveCommands,
            rows.Count(command =>
                command.Kind == WorkerCommandKinds.OpenCodeLive &&
                command.Status != WorkerCommandStatus.Failed));
    }

    [Fact]
    public async Task EnqueueAndWait_AtThePerKindPendingCap_DoesNotCountExpiredRows()
    {
        var clock = TimeProvider.System;
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);
        var now = clock.GetUtcNow();

        for (var index = 0; index < WorkerCommandService.MaxPendingCommandsPerKind; index++)
        {
            await InsertPendingCommandAsync(
                workerId,
                now.AddSeconds(index),
                now.AddSeconds(-1),
                "test.echo");
        }

        // The expired backlog must not occupy the cap once a new command arrives; the enqueue
        // settles those rows itself and the new command is still accepted.
        var wait = commands.EnqueueAndWaitAsync(
            workerId,
            "test.echo",
            new { value = 2 },
            TimeSpan.FromSeconds(10));
        WorkerCommandView? claimed = null;
        for (var attempt = 0; attempt < 50 && claimed is null; attempt++)
        {
            claimed = await commands.NextAsync(workerId);
            if (claimed is null)
            {
                await Task.Delay(10);
            }
        }

        Assert.NotNull(claimed);
        Assert.NotNull(await commands.CompleteAsync(
            workerId,
            claimed.Id,
            new WorkerCommandResultRequest(true, """{"value":2}""", null)));
        Assert.Equal("""{"value": 2}""", await wait.WaitAsync(TimeSpan.FromSeconds(5)));

        // The enqueue settled the expired backlog itself; those rows can no longer occupy the cap
        // even if the worker never polls.
        await using var after = Database.CreateDbContext();
        Assert.Equal(
            WorkerCommandService.MaxPendingCommandsPerKind,
            await after.WorkerCommands.CountAsync(command =>
                command.Kind == "test.echo" &&
                command.Status == WorkerCommandStatus.Failed &&
                command.FailureReason == WorkerCommandFailureReason.WorkerCommandExpired));
    }

    [Fact]
    public async Task EnqueueAndWait_TimesOutAndMarksTheCommandFailed()
    {
        var clock = TimeProvider.System;
        var registry = new WorkerRegistryService(Database.CreateFactory(), clock);
        var commands = new WorkerCommandService(Database.CreateFactory(), clock, new PlatformMaintenanceAuditStore(Database.CreateFactory()));
        var workerId = await CreateWorkerAsync(registry);

        await Assert.ThrowsAsync<WorkerCommandTimeoutException>(() =>
            commands.EnqueueAndWaitAsync(
                workerId,
                "test.slow",
                new { },
                TimeSpan.FromMilliseconds(50)));

        await using var db = Database.CreateDbContext();
        var command = await db.WorkerCommands.AsNoTracking().SingleAsync();
        Assert.Equal(WorkerCommandStatus.Failed, command.Status);
        Assert.Contains("timed out", command.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EnqueueAndWait_RejectsAnOfflineWorker()
    {
        var clock = TimeProvider.System;
        var registry = new WorkerRegistryService(Database.CreateFactory(), clock);
        var commands = new WorkerCommandService(Database.CreateFactory(), clock, new PlatformMaintenanceAuditStore(Database.CreateFactory()));
        var created = await registry.CreateAsync("offline-pc");
        Assert.True(created.Succeeded);

        await Assert.ThrowsAsync<WorkerUnavailableException>(() =>
            commands.EnqueueAndWaitAsync(
                created.Worker!.Id,
                "test.echo",
                new { },
                TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task SlowHeartbeat_KeepsTheWorkerOnlineForEnqueueAndClaimAndTheSweep()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry, heartbeatSeconds: 300);

        // 200 seconds is past the old fixed 180-second window but inside the derived 900-second one.
        clock.Advance(TimeSpan.FromSeconds(200));

        var wait = commands.EnqueueAndWaitAsync(
            workerId,
            "test.echo",
            new { value = 7 },
            TimeSpan.FromMinutes(1));
        var claimed = await NextAsync(commands, workerId);
        Assert.NotNull(claimed);

        // The sweep must not fail a running command for a healthy slow worker.
        var failed = await commands.FailStaleCommandsAsync();
        Assert.Empty(failed);

        Assert.NotNull(await commands.CompleteAsync(
            workerId,
            claimed.Id,
            new WorkerCommandResultRequest(true, """{"value":7}""", null)));
        clock.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal("""{"value": 7}""", await wait.WaitAsync(TimeSpan.FromSeconds(5)));

        await using var db = Database.CreateDbContext();
        var row = await db.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == claimed.Id);
        Assert.Equal(WorkerCommandStatus.Completed, row.Status);
    }

    [Fact]
    public async Task SlowHeartbeat_GoesOfflineAndItsRunningCommandIsFailedAfterThreeIntervals()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry, heartbeatSeconds: 300);
        var commandId = await InsertPendingCommandAsync(workerId, start);
        Assert.NotNull(await commands.NextAsync(workerId));

        // Keep the lease alive so only the heartbeat window can fail the command.
        await using (var db = Database.CreateDbContext())
        {
            var row = await db.WorkerCommands.SingleAsync(command => command.Id == commandId);
            row.LeaseUntil = start.AddHours(2);
            await db.SaveChangesAsync();
        }

        clock.Advance(TimeSpan.FromSeconds(901));

        await Assert.ThrowsAsync<WorkerUnavailableException>(() =>
            commands.EnqueueAndWaitAsync(
                workerId,
                "test.echo",
                new { },
                TimeSpan.FromSeconds(1)));

        var failed = await commands.FailStaleCommandsAsync();
        var stale = Assert.Single(failed);
        Assert.Equal(commandId, stale.CommandId);
        Assert.Equal(WorkerCommandFailureReason.WorkerOffline, stale.Reason);

        await using var after = Database.CreateDbContext();
        var failedRow = await after.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == commandId);
        Assert.Equal(WorkerCommandStatus.Failed, failedRow.Status);
        Assert.Equal(WorkerCommandFailureReason.WorkerOffline, failedRow.FailureReason);
    }

    [Fact]
    public async Task EnqueueLiveCommand_PrunesOnlyOldCompletedLiveReceipts()
    {
        var clock = TimeProvider.System;
        var registry = new WorkerRegistryService(Database.CreateFactory(), clock);
        var commands = new WorkerCommandService(Database.CreateFactory(), clock, new PlatformMaintenanceAuditStore(Database.CreateFactory()));
        var workerId = await CreateWorkerAsync(registry);
        var now = DateTimeOffset.UtcNow;

        await using (var db = Database.CreateDbContext())
        {
            db.WorkerCommands.AddRange(
                NewCommand(workerId, WorkerCommandKinds.OpenCodeLive, WorkerCommandStatus.Completed, now.AddMinutes(-12)),
                NewCommand(workerId, WorkerCommandKinds.OpenCodeLive, WorkerCommandStatus.Failed, now.AddMinutes(-8)),
                NewCommand(workerId, WorkerCommandKinds.OpenCodeLive, WorkerCommandStatus.Completed, now.AddMinutes(-1)),
                NewCommand(workerId, WorkerCommandKinds.OpenCodeWait, WorkerCommandStatus.Completed, now.AddMinutes(-30)));
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<WorkerCommandTimeoutException>(() =>
            commands.EnqueueAndWaitAsync(
                workerId,
                WorkerCommandKinds.OpenCodeLive,
                new { timeoutMilliseconds = 100 },
                TimeSpan.FromMilliseconds(200)));

        await using var after = Database.CreateDbContext();
        var live = await after.WorkerCommands
            .AsNoTracking()
            .Where(command => command.Kind == WorkerCommandKinds.OpenCodeLive)
            .OrderBy(command => command.CreatedAt)
            .ToListAsync();

        // Two old receipts are pruned, the recent live receipt and the new failed poll stay, and
        // an unrelated command kind is never touched by the live retention.
        Assert.Equal(2, live.Count);
        Assert.All(live, command => Assert.True(command.CreatedAt >= now.AddMinutes(-2)));
        Assert.Contains(
            await after.WorkerCommands.AsNoTracking().ToListAsync(),
            command => command.Kind == WorkerCommandKinds.OpenCodeWait);
    }

    [Fact]
    public async Task FailStaleCommands_PrunesOnlyOldTerminalNonLiveReceipts()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);

        var oldCompletedId = Guid.CreateVersion7();
        var oldFailedId = Guid.CreateVersion7();
        var oldWithoutCompletedAtId = Guid.CreateVersion7();
        var recentId = Guid.CreateVersion7();
        var oldLiveId = Guid.CreateVersion7();
        var oldPendingId = Guid.CreateVersion7();
        var oldRunningId = Guid.CreateVersion7();

        await using (var db = Database.CreateDbContext())
        {
            db.WorkerCommands.AddRange(
                new WorkerCommand
                {
                    Id = oldCompletedId,
                    WorkerId = workerId,
                    Kind = "test.echo",
                    PayloadJson = "{}",
                    ResultJson = """{"old":true}""",
                    Status = WorkerCommandStatus.Completed,
                    CreatedAt = start.AddDays(-8),
                    CompletedAt = start.AddDays(-8).AddSeconds(1)
                },
                new WorkerCommand
                {
                    Id = oldFailedId,
                    WorkerId = workerId,
                    Kind = "test.echo",
                    PayloadJson = "{}",
                    Status = WorkerCommandStatus.Failed,
                    Error = "old failure",
                    CreatedAt = start.AddDays(-8),
                    CompletedAt = start.AddDays(-8).AddSeconds(1)
                },
                new WorkerCommand
                {
                    Id = oldWithoutCompletedAtId,
                    WorkerId = workerId,
                    Kind = "test.echo",
                    PayloadJson = "{}",
                    ResultJson = """{"legacy":true}""",
                    Status = WorkerCommandStatus.Completed,
                    CreatedAt = start.AddDays(-8),
                    CompletedAt = null
                },
                new WorkerCommand
                {
                    Id = recentId,
                    WorkerId = workerId,
                    Kind = "test.echo",
                    PayloadJson = "{}",
                    ResultJson = """{"recent":true}""",
                    Status = WorkerCommandStatus.Completed,
                    CreatedAt = start.AddMinutes(-10),
                    CompletedAt = start.AddMinutes(-10).AddSeconds(1)
                },
                new WorkerCommand
                {
                    Id = oldLiveId,
                    WorkerId = workerId,
                    Kind = WorkerCommandKinds.OpenCodeLive,
                    PayloadJson = "{}",
                    ResultJson = """{"live":true}""",
                    Status = WorkerCommandStatus.Completed,
                    CreatedAt = start.AddDays(-8),
                    CompletedAt = start.AddDays(-8).AddSeconds(1)
                },
                new WorkerCommand
                {
                    Id = oldPendingId,
                    WorkerId = workerId,
                    Kind = "test.echo",
                    PayloadJson = "{}",
                    Status = WorkerCommandStatus.Pending,
                    CreatedAt = start.AddDays(-8),
                    ExpiresAt = start.AddMinutes(10)
                },
                new WorkerCommand
                {
                    Id = oldRunningId,
                    WorkerId = workerId,
                    Kind = "test.echo",
                    PayloadJson = "{}",
                    Status = WorkerCommandStatus.Running,
                    CreatedAt = start.AddDays(-8),
                    StartedAt = start.AddMinutes(-1),
                    LeaseUntil = start.AddMinutes(10)
                });
            await db.SaveChangesAsync();
        }

        var failed = await commands.FailStaleCommandsAsync();

        Assert.Empty(failed);
        await using var after = Database.CreateDbContext();
        var remaining = await after.WorkerCommands.AsNoTracking().Select(command => command.Id).ToListAsync();
        Assert.DoesNotContain(oldCompletedId, remaining);
        Assert.DoesNotContain(oldFailedId, remaining);
        Assert.DoesNotContain(oldWithoutCompletedAtId, remaining);
        Assert.Contains(recentId, remaining);
        Assert.Contains(oldLiveId, remaining);
        Assert.Contains(oldPendingId, remaining);
        Assert.Contains(oldRunningId, remaining);
    }

    [Fact]
    public async Task HeartbeatWithoutAnActiveCommand_FailsTheRunningCommandAndTheWaiterSeesIt()
    {
        var clock = TimeProvider.System;
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);

        var wait = commands.EnqueueAndWaitAsync(
            workerId,
            "test.echo",
            new { value = 1 },
            TimeSpan.FromSeconds(10));
        var claimed = await NextAsync(commands, workerId);
        var instance = Guid.CreateVersion7();

        // A command that started outside the claim grace and is absent from the heartbeat is
        // genuinely lost. Backdate the claim; a claim made now is covered by the regression test
        // below because the heartbeat list is snapshotted before the request is sent.
        await using (var backdate = Database.CreateDbContext())
        {
            var backdated = await backdate.WorkerCommands.SingleAsync(command => command.Id == claimed.Id);
            backdated.StartedAt = DateTimeOffset.UtcNow - WorkerCommandTimeouts.ClaimOwnershipGrace - TimeSpan.FromSeconds(5);
            await backdate.SaveChangesAsync();
        }

        var result = await commands.ExtendLeasesAsync(workerId, instance, []);

        Assert.Equal(0, result.Extended);
        Assert.Equal(1, result.Failed);
        var error = await Assert.ThrowsAsync<WorkerCommandFailedException>(() => wait);
        Assert.Contains(instance.ToString(), error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("active", error.Message, StringComparison.OrdinalIgnoreCase);

        await using var db = Database.CreateDbContext();
        var row = await db.WorkerCommands.AsNoTracking().SingleAsync();
        Assert.Equal(WorkerCommandStatus.Failed, row.Status);
        Assert.Equal(WorkerCommandFailureReason.WorkerInstanceAbandoned, row.FailureReason);
        Assert.NotNull(row.CompletedAt);
        Assert.Null(row.LeaseUntil);
        Assert.Contains(instance.ToString(), row.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(claimed.Id, row.Id);
    }

    [Fact]
    public async Task HeartbeatWithTheActiveCommand_ExtendsThatLeaseAndLeavesItRunning()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);

        var commandId = await InsertPendingCommandAsync(workerId, start);
        var claimed = await commands.NextAsync(workerId);
        Assert.NotNull(claimed);
        Assert.Equal(commandId, claimed!.Id);
        Assert.Equal(start + WorkerCommandTimeouts.CommandLease, claimed.LeaseUntil);

        clock.Advance(TimeSpan.FromMinutes(4));
        var result = await commands.ExtendLeasesAsync(workerId, Guid.CreateVersion7(), [claimed.Id]);

        Assert.Equal(1, result.Extended);
        Assert.Equal(0, result.Failed);
        await using var db = Database.CreateDbContext();
        var row = await db.WorkerCommands.AsNoTracking().SingleAsync();
        Assert.Equal(WorkerCommandStatus.Running, row.Status);
        Assert.Equal(start + TimeSpan.FromMinutes(14), row.LeaseUntil);
        Assert.Null(row.FailureReason);
        Assert.Null(row.CompletedAt);
    }

    [Fact]
    public async Task HeartbeatThatRacesAClaim_DoesNotAbandonTheJustStartedCommand()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);

        var commandId = await InsertPendingCommandAsync(workerId, start);
        var claimed = await commands.NextAsync(workerId);
        Assert.NotNull(claimed);
        Assert.Equal(commandId, claimed!.Id);

        // The heartbeat's active list was snapshotted before the request was sent; the claim
        // committed while that request was in flight, so the list legitimately omits it. A beat
        // inside the claim grace must not fail the command.
        var instance = Guid.CreateVersion7();
        var raced = await commands.ExtendLeasesAsync(workerId, instance, []);
        Assert.Equal(0, raced.Failed);

        await using (var db = Database.CreateDbContext())
        {
            var row = await db.WorkerCommands.AsNoTracking().SingleAsync();
            Assert.Equal(WorkerCommandStatus.Running, row.Status);
            Assert.Null(row.FailureReason);
            Assert.Equal(start + WorkerCommandTimeouts.CommandLease, row.LeaseUntil);
        }

        // Once the claim is older than the grace, an unlisted Running row is genuinely lost and
        // the next beat settles it, so the waiter never waits for the full lease.
        clock.Advance(WorkerCommandTimeouts.ClaimOwnershipGrace + TimeSpan.FromSeconds(1));
        var settled = await commands.ExtendLeasesAsync(workerId, instance, []);
        Assert.Equal(1, settled.Failed);

        await using var after = Database.CreateDbContext();
        var failed = await after.WorkerCommands.AsNoTracking().SingleAsync();
        Assert.Equal(WorkerCommandStatus.Failed, failed.Status);
        Assert.Equal(WorkerCommandFailureReason.WorkerInstanceAbandoned, failed.FailureReason);
        Assert.Contains(instance.ToString(), failed.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ANewWorkerInstance_FailsThePriorInstancesRunningCommand()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);

        var commandId = await InsertPendingCommandAsync(workerId, start);
        var claimed = await commands.NextAsync(workerId);
        Assert.NotNull(claimed);

        var firstInstance = Guid.CreateVersion7();
        var firstBeat = await commands.ExtendLeasesAsync(workerId, firstInstance, [claimed!.Id]);
        Assert.Equal(1, firstBeat.Extended);
        Assert.Equal(0, firstBeat.Failed);

        // The worker restarted: the new instance reports no command from the old process. The
        // claim must be older than the claim grace first, because a beat sent while a claim is in
        // flight legitimately does not list it.
        clock.Advance(WorkerCommandTimeouts.ClaimOwnershipGrace + TimeSpan.FromSeconds(1));
        var secondInstance = Guid.CreateVersion7();
        var secondBeat = await commands.ExtendLeasesAsync(workerId, secondInstance, []);

        Assert.Equal(0, secondBeat.Extended);
        Assert.Equal(1, secondBeat.Failed);
        await using var db = Database.CreateDbContext();
        var row = await db.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == commandId);
        Assert.Equal(WorkerCommandStatus.Failed, row.Status);
        Assert.Equal(WorkerCommandFailureReason.WorkerInstanceAbandoned, row.FailureReason);
        Assert.Contains(secondInstance.ToString(), row.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Heartbeat_ExtendsTheListedCommandAndFailsTheOtherRunningCommand()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);

        var firstId = await InsertPendingCommandAsync(workerId, start);
        var secondId = await InsertPendingCommandAsync(workerId, start.AddSeconds(1));
        var first = await commands.NextAsync(workerId);
        var second = await commands.NextAsync(workerId);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(firstId, first!.Id);
        Assert.Equal(secondId, second!.Id);

        clock.Advance(TimeSpan.FromMinutes(3));
        var result = await commands.ExtendLeasesAsync(workerId, Guid.CreateVersion7(), [first.Id]);

        Assert.Equal(1, result.Extended);
        Assert.Equal(1, result.Failed);
        await using var db = Database.CreateDbContext();
        var rows = await db.WorkerCommands.AsNoTracking().ToDictionaryAsync(command => command.Id);
        Assert.Equal(WorkerCommandStatus.Running, rows[firstId].Status);
        Assert.Equal(start + TimeSpan.FromMinutes(13), rows[firstId].LeaseUntil);
        Assert.Null(rows[firstId].FailureReason);
        Assert.Equal(WorkerCommandStatus.Failed, rows[secondId].Status);
        Assert.Equal(WorkerCommandFailureReason.WorkerInstanceAbandoned, rows[secondId].FailureReason);
    }

    [Fact]
    public async Task AnOlderWorkerWithoutAnInstanceId_StillExtendsEveryRunningCommand()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);

        await InsertPendingCommandAsync(workerId, start);
        var claimed = await commands.NextAsync(workerId);
        Assert.NotNull(claimed);

        clock.Advance(TimeSpan.FromMinutes(2));
        var result = await commands.ExtendLeasesAsync(workerId, null, null);

        Assert.Equal(1, result.Extended);
        Assert.Equal(0, result.Failed);
        await using var db = Database.CreateDbContext();
        var row = await db.WorkerCommands.AsNoTracking().SingleAsync();
        Assert.Equal(WorkerCommandStatus.Running, row.Status);
        Assert.Equal(start + TimeSpan.FromMinutes(12), row.LeaseUntil);
        Assert.Null(row.FailureReason);
    }

    [Fact]
    public async Task EnqueueAndWait_PersistsTheDeadlineAndNextRefusesTheExpiredCommand()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new FrozenTimerTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);
        using var stopWaiting = new CancellationTokenSource();

        var wait = commands.EnqueueAndWaitAsync(
            workerId,
            "test.slow",
            new { },
            TimeSpan.FromMinutes(1),
            stopWaiting.Token);

        // The timer proves the waiter already inserted the row and parked before its deadline.
        await clock.TimerCreated.WaitAsync(TimeSpan.FromSeconds(5));
        await using (var before = Database.CreateDbContext())
        {
            var pending = await before.WorkerCommands.AsNoTracking().SingleAsync();
            Assert.Equal(WorkerCommandStatus.Pending, pending.Status);
            Assert.Equal(start + TimeSpan.FromMinutes(1), pending.ExpiresAt);
        }

        clock.UtcNow = start.AddMinutes(2);
        var claimed = await commands.NextAsync(workerId);

        Assert.Null(claimed);
        await using (var after = Database.CreateDbContext())
        {
            var row = await after.WorkerCommands.AsNoTracking().SingleAsync();
            Assert.Equal(WorkerCommandStatus.Failed, row.Status);
            Assert.Equal(WorkerCommandFailureReason.WorkerCommandExpired, row.FailureReason);
            Assert.Contains("expired", row.Error, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(row.CompletedAt);
            Assert.Null(row.LeaseUntil);
        }

        stopWaiting.Cancel();
        var outcome = await Record.ExceptionAsync(
            () => wait.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(
            outcome is WorkerCommandFailedException or OperationCanceledException,
            outcome?.ToString() ?? "The waiter completed successfully after its command expired.");
    }

    [Fact]
    public async Task ExpiredPendingCommand_IsFailedByTheMaintenanceSweepEvenWithALiveWorker()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var audits = new PlatformMaintenanceAuditStore(factory);
        var commands = new WorkerCommandService(factory, clock, audits);
        var workerId = await CreateWorkerAsync(registry);
        var commandId = await InsertPendingCommandAsync(
            workerId,
            start.AddMinutes(-2),
            expiresAt: start.AddMinutes(-1));

        var failed = await commands.FailStaleCommandsAsync();

        var stale = Assert.Single(failed);
        Assert.Equal(commandId, stale.CommandId);
        Assert.Equal(WorkerCommandFailureReason.WorkerCommandExpired, stale.Reason);
        await using (var db = Database.CreateDbContext())
        {
            var row = await db.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == commandId);
            Assert.Equal(WorkerCommandStatus.Failed, row.Status);
            Assert.Equal(WorkerCommandFailureReason.WorkerCommandExpired, row.FailureReason);
            Assert.Contains("expired", row.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(start, row.CompletedAt);
            Assert.Null(row.LeaseUntil);
            var audit = await db.PlatformMaintenanceActions.AsNoTracking().SingleAsync();
            Assert.Equal(PlatformMaintenanceActionKinds.StaleWorkerCommandFailed, audit.Kind);
            Assert.Equal(nameof(WorkerCommandFailureReason.WorkerCommandExpired), audit.Reason);
        }
    }

    [Fact]
    public async Task ExpiredRunningCommand_WithoutPending_IsFailedByNextAsync()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);
        var commandId = await InsertRunningCommandAsync(
            workerId,
            start.AddMinutes(-20),
            start.AddMinutes(-1));

        // No Pending command is claimable, so the old claim transaction rolled the stale-lease
        // sweep back and left this orphan Running forever.
        Assert.Null(await commands.NextAsync(workerId));

        await using var db = Database.CreateDbContext();
        var row = await db.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == commandId);
        Assert.Equal(WorkerCommandStatus.Failed, row.Status);
        Assert.Equal(WorkerCommandFailureReason.CommandLeaseExpired, row.FailureReason);
        Assert.Contains("lease expired", row.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(start, row.CompletedAt);
        Assert.Null(row.LeaseUntil);
    }

    [Fact]
    public async Task ExpiredRunningCommand_WithoutPending_IsFailedByTheMaintenanceSweep()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);
        var commandId = await InsertRunningCommandAsync(
            workerId,
            start.AddMinutes(-20),
            start.AddMinutes(-1));

        var failed = await commands.FailStaleCommandsAsync();

        var stale = Assert.Single(failed);
        Assert.Equal(commandId, stale.CommandId);
        Assert.Equal(WorkerCommandFailureReason.CommandLeaseExpired, stale.Reason);
        await using var db = Database.CreateDbContext();
        var row = await db.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == commandId);
        Assert.Equal(WorkerCommandStatus.Failed, row.Status);
        Assert.Equal(WorkerCommandFailureReason.CommandLeaseExpired, row.FailureReason);
        Assert.Equal(start, row.CompletedAt);
        Assert.Null(row.LeaseUntil);
        var audit = await db.PlatformMaintenanceActions.AsNoTracking().SingleAsync();
        Assert.Equal(PlatformMaintenanceActionKinds.StaleWorkerCommandFailed, audit.Kind);
        Assert.Equal(commandId, audit.WorkerCommandId);
    }

    [Fact]
    public async Task LivePendingCommand_WithAFutureDeadline_IsStillClaimable()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);
        var commandId = await InsertPendingCommandAsync(
            workerId,
            start,
            expiresAt: start.AddMinutes(5));

        var claimed = await commands.NextAsync(workerId);

        Assert.NotNull(claimed);
        Assert.Equal(commandId, claimed!.Id);
        await using var db = Database.CreateDbContext();
        var row = await db.WorkerCommands.AsNoTracking().SingleAsync();
        Assert.Equal(WorkerCommandStatus.Running, row.Status);
        Assert.Null(row.FailureReason);
    }

    [Fact]
    public async Task CompletionThatRacesTheExpirySweep_KeepsTheCompletedResult()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var gate = new TerminalUpdateGate();
        var factory = Database.CreateRetryingFactory(
            builder => builder.AddInterceptors(gate));
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);
        var commandId = Guid.CreateVersion7();
        await using (var db = Database.CreateDbContext())
        {
            db.WorkerCommands.Add(new WorkerCommand
            {
                Id = commandId,
                WorkerId = workerId,
                Kind = "test.echo",
                PayloadJson = "{}",
                Status = WorkerCommandStatus.Running,
                CreatedAt = start.AddMinutes(-20),
                StartedAt = start.AddMinutes(-20),
                LeaseUntil = start.AddMinutes(-1)
            });
            await db.SaveChangesAsync();
        }

        var sweep = commands.FailStaleCommandsAsync();
        await gate.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        // The worker finishes after the sweep read the expired lease but before its terminal write.
        Assert.NotNull(await commands.CompleteAsync(
            workerId,
            commandId,
            new WorkerCommandResultRequest(true, """{"value":42}""", null)));

        gate.Release();
        var failed = await sweep.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(failed);
        await using var after = Database.CreateDbContext();
        var row = await after.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == commandId);
        Assert.Equal(WorkerCommandStatus.Completed, row.Status);
        Assert.Equal("""{"value": 42}""", row.ResultJson);
        Assert.Null(row.FailureReason);
    }

    [Fact]
    public async Task SweepThatLosesTheCompletionRace_AuditsOnlyTheRowItActuallyFailed()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var gate = new TerminalUpdateGate();
        var factory = Database.CreateRetryingFactory(
            builder => builder.AddInterceptors(gate));
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);
        var completedByWorkerId = await InsertRunningCommandAsync(
            workerId,
            start.AddMinutes(-20),
            start.AddMinutes(-1));
        var abandonedId = await InsertRunningCommandAsync(
            workerId,
            start.AddMinutes(-19),
            start.AddMinutes(-1));

        var sweep = commands.FailStaleCommandsAsync();
        await gate.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        // The oldest candidate completes after the sweep read it but before its terminal write.
        Assert.NotNull(await commands.CompleteAsync(
            workerId,
            completedByWorkerId,
            new WorkerCommandResultRequest(true, """{"value":42}""", null)));

        gate.Release();
        var failed = await sweep.WaitAsync(TimeSpan.FromSeconds(5));

        var stale = Assert.Single(failed);
        Assert.Equal(abandonedId, stale.CommandId);
        await using var db = Database.CreateDbContext();
        var rows = await db.WorkerCommands.AsNoTracking().ToDictionaryAsync(command => command.Id);
        Assert.Equal(WorkerCommandStatus.Completed, rows[completedByWorkerId].Status);
        Assert.Equal("""{"value": 42}""", rows[completedByWorkerId].ResultJson);
        Assert.Equal(WorkerCommandStatus.Failed, rows[abandonedId].Status);
        Assert.Equal(
            WorkerCommandFailureReason.CommandLeaseExpired,
            rows[abandonedId].FailureReason);

        // Only the row whose terminal update applied may have an audit row. Recording the first
        // candidate before its conditional update would falsely claim that the completed result was
        // failed by maintenance.
        var audit = await db.PlatformMaintenanceActions.AsNoTracking().SingleAsync();
        Assert.Equal(PlatformMaintenanceActionKinds.StaleWorkerCommandFailed, audit.Kind);
        Assert.Equal(abandonedId, audit.WorkerCommandId);
    }

    [Fact]
    public async Task HeartbeatLeaseExtensionThatRacesTheSweep_KeepsTheCommandRunning()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var gate = new TerminalUpdateGate();
        var factory = Database.CreateRetryingFactory(
            builder => builder.AddInterceptors(gate));
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);
        var commandId = await InsertRunningCommandAsync(
            workerId,
            start.AddMinutes(-20),
            start.AddMinutes(-1));

        var sweep = commands.FailStaleCommandsAsync();
        await gate.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        // The heartbeat renews the lease the sweep observed as expired, before the sweep's
        // conditional terminal write runs.
        var lease = await commands.ExtendLeasesAsync(workerId, Guid.CreateVersion7(), [commandId]);
        Assert.Equal(1, lease.Extended);
        Assert.Equal(0, lease.Failed);

        gate.Release();
        var failed = await sweep.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(failed);
        await using var db = Database.CreateDbContext();
        var row = await db.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == commandId);
        Assert.Equal(WorkerCommandStatus.Running, row.Status);
        Assert.Equal(start + WorkerCommandTimeouts.CommandLease, row.LeaseUntil);
        Assert.Null(row.FailureReason);
        Assert.Null(row.CompletedAt);
        Assert.Empty(await db.PlatformMaintenanceActions.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task DuplicateCompletion_WithTheSameResult_IsAcknowledgedWithoutChangingTheRow()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);
        var commandId = await InsertPendingCommandAsync(workerId, start);
        Assert.NotNull(await commands.NextAsync(workerId));

        var first = await commands.CompleteAsync(
            workerId,
            commandId,
            new WorkerCommandResultRequest(true, """{"value":42}""", null));

        Assert.NotNull(first);
        Assert.Equal(WorkerCommandCompletionOutcome.Applied, first!.Outcome);

        clock.Advance(TimeSpan.FromMinutes(1));
        var duplicate = await commands.CompleteAsync(
            workerId,
            commandId,
            new WorkerCommandResultRequest(true, """{"value":42}""", null));

        Assert.NotNull(duplicate);
        Assert.Equal(WorkerCommandCompletionOutcome.AlreadyCompleted, duplicate!.Outcome);
        Assert.Equal(WorkerCommandStatus.Completed, duplicate.Status);
        Assert.Null(duplicate.Error);

        await using var db = Database.CreateDbContext();
        var row = await db.WorkerCommands.AsNoTracking().SingleAsync();
        Assert.Equal(WorkerCommandStatus.Completed, row.Status);
        Assert.Equal("""{"value": 42}""", row.ResultJson);
        // The duplicate is an ack, not a second completion: the original timestamp is preserved.
        Assert.Equal(start, row.CompletedAt);
        Assert.Null(row.LeaseUntil);
    }

    [Fact]
    public async Task DuplicateCompletion_WithADifferentResult_DoesNotOverwriteTheCompletedResult()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);
        var commandId = await InsertPendingCommandAsync(workerId, start);
        Assert.NotNull(await commands.NextAsync(workerId));

        Assert.NotNull(await commands.CompleteAsync(
            workerId,
            commandId,
            new WorkerCommandResultRequest(true, """{"value":42}""", null)));

        clock.Advance(TimeSpan.FromMinutes(1));
        var conflicting = await commands.CompleteAsync(
            workerId,
            commandId,
            new WorkerCommandResultRequest(true, """{"value":99}""", null));

        Assert.NotNull(conflicting);
        Assert.Equal(WorkerCommandCompletionOutcome.CompletedMismatch, conflicting!.Outcome);
        Assert.Equal(WorkerCommandStatus.Completed, conflicting.Status);

        await using var db = Database.CreateDbContext();
        var row = await db.WorkerCommands.AsNoTracking().SingleAsync();
        Assert.Equal(WorkerCommandStatus.Completed, row.Status);
        Assert.Equal("""{"value": 42}""", row.ResultJson);
        Assert.Equal(start, row.CompletedAt);
    }

    [Fact]
    public async Task FailureCompletionAfterACompletedRow_DoesNotOverwriteTheCompletedResult()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);
        var commandId = await InsertPendingCommandAsync(workerId, start);
        Assert.NotNull(await commands.NextAsync(workerId));

        Assert.NotNull(await commands.CompleteAsync(
            workerId,
            commandId,
            new WorkerCommandResultRequest(true, """{"value":42}""", null)));

        clock.Advance(TimeSpan.FromMinutes(1));
        var conflicting = await commands.CompleteAsync(
            workerId,
            commandId,
            new WorkerCommandResultRequest(false, null, "the command failed on a duplicate path"));

        Assert.NotNull(conflicting);
        Assert.Equal(WorkerCommandCompletionOutcome.CompletedMismatch, conflicting!.Outcome);
        Assert.Equal(WorkerCommandStatus.Completed, conflicting.Status);

        await using var db = Database.CreateDbContext();
        var row = await db.WorkerCommands.AsNoTracking().SingleAsync();
        Assert.Equal(WorkerCommandStatus.Completed, row.Status);
        Assert.Equal("""{"value": 42}""", row.ResultJson);
        Assert.Null(row.Error);
        Assert.Equal(start, row.CompletedAt);
    }

    [Fact]
    public async Task CompletionAfterTheRowFailed_IsReportedTerminallyWithoutOverwritingTheFailure()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);
        var commandId = await InsertPendingCommandAsync(workerId, start);
        Assert.NotNull(await commands.NextAsync(workerId));

        // A new worker instance abandons the previous claim once it is older than the claim grace,
        // which writes a terminal failure.
        clock.Advance(WorkerCommandTimeouts.ClaimOwnershipGrace + TimeSpan.FromSeconds(1));
        var abandoned = await commands.ExtendLeasesAsync(workerId, Guid.CreateVersion7(), []);
        Assert.Equal(1, abandoned.Failed);

        var completion = await commands.CompleteAsync(
            workerId,
            commandId,
            new WorkerCommandResultRequest(true, """{"value":42}""", null));

        Assert.NotNull(completion);
        Assert.Equal(WorkerCommandCompletionOutcome.AlreadyFailed, completion!.Outcome);
        Assert.Equal(WorkerCommandStatus.Failed, completion.Status);
        Assert.Contains("active", completion.Error, StringComparison.OrdinalIgnoreCase);

        await using var db = Database.CreateDbContext();
        var row = await db.WorkerCommands.AsNoTracking().SingleAsync();
        Assert.Equal(WorkerCommandStatus.Failed, row.Status);
        Assert.Equal(WorkerCommandFailureReason.WorkerInstanceAbandoned, row.FailureReason);
        Assert.Null(row.ResultJson);
        Assert.Contains("active", row.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NextAsync_ForARevokedWorker_ReturnsNothingEvenWithAPendingCommand()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);

        await registry.RevokeAsync(workerId);

        // A Pending row that appears after the revocation (auth-to-claim / enqueue race) must still
        // be unclaimable: the claim SQL joins Workers and requires RevokedAt IS NULL.
        var commandId = await InsertPendingCommandAsync(workerId, start, start.AddMinutes(10));

        Assert.Null(await commands.NextAsync(workerId));
        Assert.Null(await commands.NextAsync(workerId, ["Git"]));

        await using (var db = Database.CreateDbContext())
        {
            var row = await db.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == commandId);
            Assert.Equal(WorkerCommandStatus.Pending, row.Status);
            Assert.Null(row.StartedAt);
            Assert.Null(row.LeaseUntil);
        }

        // The maintenance sweep is the backstop for a Pending row that raced the revocation.
        var failed = await commands.FailStaleCommandsAsync();
        var stale = Assert.Single(failed);
        Assert.Equal(commandId, stale.CommandId);
        Assert.Equal(WorkerCommandFailureReason.WorkerRevoked, stale.Reason);
        await using (var after = Database.CreateDbContext())
        {
            var row = await after.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == commandId);
            Assert.Equal(WorkerCommandStatus.Failed, row.Status);
            Assert.Equal(WorkerCommandFailureReason.WorkerRevoked, row.FailureReason);
            Assert.Contains("revoked", row.Error, StringComparison.OrdinalIgnoreCase);
            var audit = await after.PlatformMaintenanceActions.AsNoTracking().SingleAsync();
            Assert.Equal(PlatformMaintenanceActionKinds.WorkerCommandRevoked, audit.Kind);
            Assert.Equal(commandId, audit.WorkerCommandId);
        }
    }

    [Fact]
    public async Task NextAsync_OutsideThePresenceWindow_ReturnsNothing()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);
        var commandId = await InsertPendingCommandAsync(workerId, start, start.AddMinutes(10));

        clock.Advance(TimeSpan.FromSeconds(WorkerTokens.OnlineSeconds + 1));

        Assert.Null(await commands.NextAsync(workerId));

        await using var db = Database.CreateDbContext();
        var row = await db.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == commandId);
        Assert.Equal(WorkerCommandStatus.Pending, row.Status);
        Assert.Null(row.StartedAt);
    }

    [Fact]
    public async Task RevokeAsync_FailsPendingCommandsAndTheWaiterObservesTheTypedReason()
    {
        var clock = TimeProvider.System;
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);

        var wait = commands.EnqueueAndWaitAsync(
            workerId,
            "test.echo",
            new { value = 1 },
            TimeSpan.FromMinutes(1));
        var commandId = await WaitForPendingCommandAsync();

        await registry.RevokeAsync(workerId);

        var error = await Assert.ThrowsAsync<WorkerCommandFailedException>(
            () => wait.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("revoked", error.Message, StringComparison.OrdinalIgnoreCase);

        await using var db = Database.CreateDbContext();
        var row = await db.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == commandId);
        Assert.Equal(WorkerCommandStatus.Failed, row.Status);
        Assert.Equal(WorkerCommandFailureReason.WorkerRevoked, row.FailureReason);
        Assert.NotNull(row.CompletedAt);
        Assert.Null(row.LeaseUntil);
        Assert.Contains("revoked", row.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RevokeAsync_StopsRenewingARunningCommandAndTheSweepSettlesIt()
    {
        var clock = TimeProvider.System;
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var workerId = await CreateWorkerAsync(registry);

        var beforeRevoke = DateTimeOffset.UtcNow;
        var wait = commands.EnqueueAndWaitAsync(
            workerId,
            "test.echo",
            new { value = 1 },
            TimeSpan.FromMinutes(1));
        var claimed = await NextAsync(commands, workerId);

        await registry.RevokeAsync(workerId);

        // The revoked heartbeat is rejected, so this direct call stands in for a heartbeat that
        // authenticated just before the revoke committed. It must not extend the lease; it settles
        // the running row instead.
        var lease = await commands.ExtendLeasesAsync(workerId, Guid.CreateVersion7(), [claimed.Id]);
        Assert.Equal(0, lease.Extended);
        Assert.Equal(1, lease.Failed);

        var error = await Assert.ThrowsAsync<WorkerCommandFailedException>(
            () => wait.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("revoked", error.Message, StringComparison.OrdinalIgnoreCase);

        await using var db = Database.CreateDbContext();
        var row = await db.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == claimed.Id);
        Assert.Equal(WorkerCommandStatus.Failed, row.Status);
        Assert.Equal(WorkerCommandFailureReason.WorkerRevoked, row.FailureReason);
        Assert.True(row.CompletedAt >= beforeRevoke);
        Assert.Null(row.LeaseUntil);
        var audit = await db.PlatformMaintenanceActions.AsNoTracking().SingleAsync();
        Assert.Equal(PlatformMaintenanceActionKinds.WorkerCommandRevoked, audit.Kind);
        Assert.Equal(claimed.Id, audit.WorkerCommandId);
        Assert.Equal(nameof(WorkerCommandFailureReason.WorkerRevoked), audit.Reason);
    }

    [Fact]
    public async Task RevokeAsync_LeavesANonRevokedWorkersCommandsClaimable()
    {
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var factory = Database.CreateFactory();
        var registry = new WorkerRegistryService(factory, clock);
        var commands = new WorkerCommandService(factory, clock, new PlatformMaintenanceAuditStore(factory));
        var revokedWorkerId = await CreateWorkerAsync(registry);

        var other = await registry.CreateAsync("other-pc");
        Assert.True(other.Succeeded, other.Error);
        Assert.NotNull(await registry.HeartbeatAsync(
            other.Token,
            new WorkerHeartbeatRequest(null, null, null, [])));

        var revokedCommandId = await InsertPendingCommandAsync(revokedWorkerId, start, start.AddMinutes(10));
        var otherCommandId = await InsertPendingCommandAsync(other.Worker!.Id, start, start.AddMinutes(10));

        await registry.RevokeAsync(revokedWorkerId);

        Assert.Null(await commands.NextAsync(revokedWorkerId));
        var otherClaim = await commands.NextAsync(other.Worker.Id);
        Assert.NotNull(otherClaim);
        Assert.Equal(otherCommandId, otherClaim!.Id);
        Assert.NotNull(await commands.CompleteAsync(
            other.Worker.Id,
            otherClaim.Id,
            new WorkerCommandResultRequest(true, """{"ok":true}""", null)));

        await using var db = Database.CreateDbContext();
        var rows = await db.WorkerCommands.AsNoTracking().ToDictionaryAsync(command => command.Id);
        Assert.Equal(WorkerCommandStatus.Failed, rows[revokedCommandId].Status);
        Assert.Equal(WorkerCommandFailureReason.WorkerRevoked, rows[revokedCommandId].FailureReason);
        Assert.Equal(WorkerCommandStatus.Completed, rows[otherCommandId].Status);
        Assert.Null(rows[otherCommandId].FailureReason);
    }

    private async Task<Guid> WaitForPendingCommandAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            await using var db = Database.CreateDbContext();
            var command = await db.WorkerCommands.AsNoTracking().SingleOrDefaultAsync();
            if (command is not null)
            {
                return command.Id;
            }

            await Task.Delay(10);
        }

        throw new Xunit.Sdk.XunitException("The enqueued worker command was not persisted.");
    }

    private async Task<Guid> InsertRunningCommandAsync(
        Guid workerId,
        DateTimeOffset createdAt,
        DateTimeOffset leaseUntil)
    {
        var commandId = Guid.CreateVersion7();
        await using var db = Database.CreateDbContext();
        db.WorkerCommands.Add(new WorkerCommand
        {
            Id = commandId,
            WorkerId = workerId,
            Kind = "test.echo",
            PayloadJson = "{}",
            Status = WorkerCommandStatus.Running,
            CreatedAt = createdAt,
            StartedAt = createdAt,
            LeaseUntil = leaseUntil
        });
        await db.SaveChangesAsync();
        return commandId;
    }

    private async Task<Guid> InsertPendingCommandAsync(
        Guid workerId,
        DateTimeOffset createdAt,
        DateTimeOffset? expiresAt = null,
        string kind = "test.echo",
        string payloadJson = "{}")
    {
        var commandId = Guid.CreateVersion7();
        await using var db = Database.CreateDbContext();
        db.WorkerCommands.Add(new WorkerCommand
        {
            Id = commandId,
            WorkerId = workerId,
            Kind = kind,
            PayloadJson = payloadJson,
            Status = WorkerCommandStatus.Pending,
            CreatedAt = createdAt,
            ExpiresAt = expiresAt
        });
        await db.SaveChangesAsync();
        return commandId;
    }

    private static WorkerCommand NewCommand(
        Guid workerId,
        string kind,
        WorkerCommandStatus status,
        DateTimeOffset createdAt) => new()
        {
            WorkerId = workerId,
            Kind = kind,
            PayloadJson = "{}",
            Status = status,
            CreatedAt = createdAt,
            CompletedAt = createdAt.AddSeconds(1)
        };

    private static async Task<WorkerCommandView> NextAsync(
        WorkerCommandService commands,
        Guid workerId)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var command = await commands.NextAsync(workerId);
            if (command is not null)
            {
                return command;
            }

            await Task.Delay(20);
        }

        throw new Xunit.Sdk.XunitException("The worker command was not claimable.");
    }

    private static async Task<Guid> CreateWorkerAsync(
        WorkerRegistryService registry,
        int? heartbeatSeconds = null)
    {
        var created = await registry.CreateAsync("erik-pc");
        Assert.True(created.Succeeded, created.Error);
        Assert.NotNull(await registry.HeartbeatAsync(
            created.Token,
            new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", [], HeartbeatSeconds: heartbeatSeconds)));
        return created.Worker!.Id;
    }

    /// <summary>
    /// A clock whose delays never fire. The enqueueing waiter stays parked while the test advances
    /// absolute time, so the expired claim path is reached without the waiter's own timeout racing
    /// it. Cancelling the waiter ends the test cleanly.
    /// </summary>
    private sealed class FrozenTimerTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private readonly TaskCompletionSource _timerCreated =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DateTimeOffset UtcNow { get; set; } = start;

        public Task TimerCreated => _timerCreated.Task;

        public override DateTimeOffset GetUtcNow() => UtcNow;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            _timerCreated.TrySetResult();
            return new NeverTimer();
        }

        private sealed class NeverTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Holds the sweep at its terminal command UPDATE so the test can commit a worker result in the
    /// window between the candidate read and the failure write. It matches only the update that
    /// carries a FailureReason and no ResultJson, which is the maintenance write.
    /// </summary>
    private sealed class TerminalUpdateGate : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _gateTaken;

        public Task Entered => _entered.Task;

        public void Release() => _release.TrySetResult();

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await HoldAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await HoldAsync(command, cancellationToken);
            return result;
        }

        private async Task HoldAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if (Interlocked.CompareExchange(ref _gateTaken, 1, 0) != 0)
            {
                return;
            }

            if (!command.CommandText.Contains("\"FailureReason\"", StringComparison.Ordinal) ||
                command.CommandText.Contains("\"ResultJson\"", StringComparison.Ordinal))
            {
                Interlocked.Exchange(ref _gateTaken, 0);
                return;
            }

            _entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
        }
    }
}
