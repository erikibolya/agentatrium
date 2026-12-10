using AgentAtrium.Core.Design;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Design;
using AgentAtrium.Infrastructure.Knowledge;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// D5: the hybrid live preview. Starting requires a project manager and a fully configured
/// isolated host, the row stores only a token hash, the signed URL and session expire and stop
/// cleanly, the static snapshot is the fallback, and an approval writes a knowledge proposal that
/// stays proposed until a human activates it.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class DesignLivePreviewTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
    private const string SigningKey = "0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task DS18_LivePreviewRequiresManagerIsIsolatedExpiresAndStopsCleanly()
    {
        var clock = new ManualTimeProvider(Now);
        var scenario = await SeedReviewStudyAsync(clock);
        var host = new FakePreviewHost();
        var manager = NewService(clock, host, new TestProjectAccess(manage: true));
        var member = NewService(clock, host, new TestProjectAccess(manage: false));

        // A plain member cannot start a preview; the study is indistinguishable from missing.
        var denied = await member.StartAsync(scenario.ProjectId, scenario.StudyId, scenario.VariantId);
        Assert.False(denied.Succeeded);
        Assert.Equal(DesignError.DesignNotFound, denied.Error);
        Assert.Empty(host.Requests);

        var started = await manager.StartAsync(scenario.ProjectId, scenario.StudyId, scenario.VariantId);
        Assert.True(started.Succeeded, started.Message);
        Assert.Equal(DesignPreviewStatus.Ready, started.Session!.Status);
        Assert.Single(host.Requests);

        // The container request is preview-only: a dedicated database, the configured image and
        // no production connection string.
        var request = host.Requests[0];
        Assert.Equal("agentatrium-design-preview:test", request.Image);
        Assert.Equal("atrium-design-preview", request.Network);
        Assert.StartsWith("atrium_dp_", request.PreviewDatabaseName, StringComparison.Ordinal);
        Assert.DoesNotContain("production", request.PreviewDatabaseConnection, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Now.AddHours(4), request.ExpiresAt);

        var token = TokenFrom(started.Session.Url!);

        // The row stores only the token hash. Neither the raw token nor the signed URL is ever
        // persisted, so a database copy cannot replay the preview; the URL is rebuilt from the
        // session id, expiry and signing key when the studio renders it.
        await using (var db = Database.CreateDbContext())
        {
            var row = await db.DesignPreviewSessions.AsNoTracking().SingleAsync();
            Assert.Equal(DesignPreviewStatus.Ready, row.Status);
            Assert.NotNull(row.TokenHash);
            Assert.Equal(64, row.TokenHash!.Length);
            Assert.Equal(DesignPreviewService.HashToken(token), row.TokenHash);
            Assert.NotEmpty(token);
            Assert.DoesNotContain(
                db.Entry(row).Properties
                    .Select(property => property.CurrentValue)
                    .OfType<string>(),
                value => value.Contains(token, StringComparison.Ordinal));
            Assert.DoesNotContain(
                db.Model.FindEntityType(typeof(DesignPreviewSession))!.GetProperties(),
                property => property.Name == "Url");
            Assert.NotNull(row.ContainerId);
            Assert.NotNull(row.InstanceUrl);
        }

        var opened = await manager.AuthorizeOpenAsync(scenario.StudyId, started.Session.Id, token);
        Assert.Equal(DesignPreviewAccessStatus.Ok, opened.Status);
        Assert.StartsWith("http://127.0.0.1:", opened.InstanceUrl, StringComparison.Ordinal);
        Assert.Equal(
            DesignPreviewAccessStatus.InvalidToken,
            (await manager.AuthorizeOpenAsync(scenario.StudyId, started.Session.Id, "forged")).Status);

        // One active session per study: a second start reuses the running instance.
        var repeated = await manager.StartAsync(scenario.ProjectId, scenario.StudyId, scenario.VariantId);
        Assert.True(repeated.Succeeded);
        Assert.Equal(started.Session.Id, repeated.Session!.Id);
        Assert.Single(host.Requests);

        // After the TTL the same URL is refused, the reaper stops the instance and the row is
        // history. The static snapshot remains the only preview.
        clock.Advance(TimeSpan.FromHours(4).Add(TimeSpan.FromSeconds(1)));
        Assert.Equal(
            DesignPreviewAccessStatus.Expired,
            (await manager.AuthorizeOpenAsync(scenario.StudyId, started.Session.Id, token)).Status);
        Assert.Equal(1, await manager.ExpireAsync());
        Assert.Single(host.Stops);
        Assert.Equal(
            DesignPreviewAccessStatus.NotFound,
            (await manager.AuthorizeOpenAsync(scenario.StudyId, started.Session.Id, token)).Status);

        await using (var db = Database.CreateDbContext())
        {
            var row = await db.DesignPreviewSessions.AsNoTracking().SingleAsync();
            Assert.Equal(DesignPreviewStatus.Stopped, row.Status);
            Assert.NotNull(row.StoppedAt);
            Assert.Equal(DesignPreviewService.ExpiredReason, row.LastError);
            // The row keeps the token hash for audit, but the signed URL is never stored.
            Assert.Equal(DesignPreviewService.HashToken(token), row.TokenHash);
        }

        // A new start after the TTL is allowed and an explicit stop cleans it up idempotently.
        var restarted = await manager.StartAsync(scenario.ProjectId, scenario.StudyId, scenario.VariantId);
        Assert.True(restarted.Succeeded, restarted.Message);
        Assert.NotEqual(started.Session.Id, restarted.Session!.Id);

        var stopped = await manager.StopAsync(scenario.ProjectId, scenario.StudyId);
        Assert.True(stopped.Succeeded);
        Assert.Equal(DesignPreviewStatus.Stopped, stopped.Session!.Status);
        Assert.Equal(2, host.Stops.Count);

        var stoppedAgain = await manager.StopAsync(scenario.ProjectId, scenario.StudyId);
        Assert.True(stoppedAgain.Succeeded);
        Assert.Equal(2, host.Stops.Count);
    }

    [Fact]
    public async Task DS18_AStopFailureKeepsTheRowActiveUntilTheReaperConfirmsTheInstanceIsGone()
    {
        var clock = new ManualTimeProvider(Now);
        var scenario = await SeedReviewStudyAsync(clock);
        var host = new FakePreviewHost { FailStops = true };
        var manager = NewService(clock, host, new TestProjectAccess(manage: true));

        var started = await manager.StartAsync(scenario.ProjectId, scenario.StudyId, scenario.VariantId);
        Assert.True(started.Succeeded, started.Message);

        // A failed stop is never reported as success; the studio falls back to the static snapshot
        // and the row stays active so cleanup can retry instead of leaking the container.
        var stopped = await manager.StopAsync(scenario.ProjectId, scenario.StudyId);
        Assert.False(stopped.Succeeded);
        Assert.Equal(DesignError.PreviewStopFailed, stopped.Error);

        await using (var db = Database.CreateDbContext())
        {
            var row = await db.DesignPreviewSessions.AsNoTracking().SingleAsync();
            Assert.Equal(DesignPreviewStatus.StopFailed, row.Status);
            Assert.Null(row.StoppedAt);
            Assert.Equal(DesignPreviewService.StopFailedReason, row.LastError);
            Assert.NotNull(row.ContainerId);
        }

        // A new start is refused while the old instance is not confirmed gone; no second
        // container is ever created.
        var blocked = await manager.StartAsync(scenario.ProjectId, scenario.StudyId, scenario.VariantId);
        Assert.False(blocked.Succeeded);
        Assert.Single(host.Requests);

        // The reaper retries every pass, not only after the TTL. While the host still fails, the
        // row stays StopFailed.
        var stops = host.Stops.Count;
        Assert.Equal(0, await manager.ExpireAsync());
        Assert.Equal(stops + 1, host.Stops.Count);
        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                DesignPreviewStatus.StopFailed,
                (await db.DesignPreviewSessions.AsNoTracking().SingleAsync()).Status);
        }

        // Once the host confirms the removal, the same reaper pass closes the row.
        host.FailStops = false;
        Assert.Equal(1, await manager.ExpireAsync());
        await using (var db = Database.CreateDbContext())
        {
            var row = await db.DesignPreviewSessions.AsNoTracking().SingleAsync();
            Assert.Equal(DesignPreviewStatus.Stopped, row.Status);
            Assert.NotNull(row.StoppedAt);
        }
    }

    [Fact]
    public async Task DS18_ACancelledStartIsReapedByTheContainerIdRecordedBeforeTheLaunch()
    {
        var clock = new ManualTimeProvider(Now);
        var scenario = await SeedReviewStudyAsync(clock);
        var host = new FakePreviewHost();
        var manager = NewService(clock, host, new TestProjectAccess(manage: true));
        var staleId = Guid.CreateVersion7();
        const string containerName = "atrium-design-preview-stale";

        // A process crash after the container was created but before the Ready save leaves a
        // Starting row. The deterministic container name was recorded before the launch, so the
        // reaper can still stop the instance without guessing.
        await using (var db = Database.CreateDbContext())
        {
            db.DesignPreviewSessions.Add(new DesignPreviewSession
            {
                Id = staleId,
                StudyId = scenario.StudyId,
                VariantId = scenario.VariantId,
                Status = DesignPreviewStatus.Starting,
                ContainerId = containerName,
                TokenHash = new string('a', 64),
                StartedAt = Now - DesignPreviewService.StaleStartingWindow - TimeSpan.FromMinutes(1),
                ExpiresAt = Now.AddHours(4)
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, await manager.ExpireAsync());
        Assert.Contains(containerName, host.Stops);

        await using (var db = Database.CreateDbContext())
        {
            var row = await db.DesignPreviewSessions.AsNoTracking().SingleAsync(candidate => candidate.Id == staleId);
            Assert.Equal(DesignPreviewStatus.Stopped, row.Status);
            Assert.NotNull(row.StoppedAt);
        }
    }

    [Fact]
    public async Task DS18_AnUnconfiguredHostKeepsTheStaticSnapshotAndRefusesToStart()
    {
        var clock = new ManualTimeProvider(Now);
        var scenario = await SeedReviewStudyAsync(clock);
        var host = new FakePreviewHost { IsAvailable = false };
        var service = NewService(clock, host, access: null, options: new DesignStudioOptions
        {
            LivePreviewEnabled = true,
            PreviewSigningKey = SigningKey,
            PreviewDatabaseConnection = "Host=preview;Database={database};Username=p;Password=p"
        });

        Assert.False(service.Enabled);
        var started = await service.StartAsync(scenario.ProjectId, scenario.StudyId, scenario.VariantId);
        Assert.False(started.Succeeded);
        Assert.Equal(DesignError.PreviewUnavailable, started.Error);
        Assert.Empty(host.Requests);

        await using var db = Database.CreateDbContext();
        Assert.Empty(await db.DesignPreviewSessions.ToListAsync());
    }

    [Fact]
    public async Task DS18_ApprovalProposesKnowledgeThatOnlyAHumanCanActivate()
    {
        var clock = new ManualTimeProvider(Now);
        var scenario = await SeedReviewStudyAsync(clock);
        var knowledge = new KnowledgeService(Database.CreateFactory(), clock);
        var decisions = new DesignDecisionService(
            Database.CreateFactory(),
            clock,
            worktrees: null,
            events: null,
            access: null,
            logger: null,
            knowledge);

        var approved = await decisions.ApproveVariantAsync(
            scenario.ProjectId,
            scenario.StudyId,
            scenario.VariantId,
            note: "Ship the compact direction.",
            actorAccountId: scenario.Actor);
        Assert.True(approved.Succeeded, approved.Message);

        var key = DesignKnowledgeProposal.BuildKey(scenario.StudyId);
        await using (var db = Database.CreateDbContext())
        {
            var document = await db.KnowledgeDocuments
                .AsNoTracking()
                .SingleAsync(row => row.ProjectId == scenario.ProjectId && row.Key == key);
            Assert.Equal(KnowledgeStatus.Proposed, document.Status);
            Assert.Null(document.ApprovedBy);
            Assert.Contains("Design direction:", document.Title, StringComparison.Ordinal);
            Assert.Contains("Compact rail", document.Body, StringComparison.Ordinal);
            Assert.Contains("Editorial grid", document.Body, StringComparison.Ordinal);
            Assert.Contains("Too dense for the queue", document.Body, StringComparison.Ordinal);
            Assert.Contains("Make the rail calmer", document.Body, StringComparison.Ordinal);
        }

        // A duplicate approval writes no second proposal and no second task.
        var duplicate = await decisions.ApproveVariantAsync(
            scenario.ProjectId,
            scenario.StudyId,
            scenario.VariantId,
            actorAccountId: scenario.Actor);
        Assert.True(duplicate.Succeeded);
        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                1,
                await db.KnowledgeDocuments.CountAsync(
                    row => row.ProjectId == scenario.ProjectId && row.Key == key));
            Assert.Equal(1, await db.TaskItems.CountAsync(row => row.SourceDesignStudyId == scenario.StudyId));
        }

        Guid documentId;
        await using (var db = Database.CreateDbContext())
        {
            documentId = await db.KnowledgeDocuments
                .Where(row => row.ProjectId == scenario.ProjectId && row.Key == key)
                .Select(row => row.Id)
                .SingleAsync();
        }

        // The existing knowledge policy keeps it proposed: an agent cannot activate it.
        var agentAttempt = await knowledge.ApproveAsync(
            scenario.ProjectId,
            documentId,
            "agent:designer");
        Assert.False(agentAttempt.Succeeded);
        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                KnowledgeStatus.Proposed,
                (await db.KnowledgeDocuments.AsNoTracking().SingleAsync(row => row.Id == documentId)).Status);
        }

        // A human approval activates the same row.
        var humanApproval = await knowledge.ApproveAsync(
            scenario.ProjectId,
            documentId,
            KnowledgeActors.Human);
        Assert.True(humanApproval.Succeeded, humanApproval.Message);
        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                KnowledgeStatus.Active,
                (await db.KnowledgeDocuments.AsNoTracking().SingleAsync(row => row.Id == documentId)).Status);
        }
    }

    [Fact]
    public async Task DS18_DesignMetricsReportCycleTimeRoundsAndCost()
    {
        var clock = new ManualTimeProvider(Now);
        var scenario = await SeedReviewStudyAsync(clock);
        var host = new FakePreviewHost();
        var previews = NewService(clock, host, access: null);
        Assert.True((await previews.StartAsync(
            scenario.ProjectId,
            scenario.StudyId,
            scenario.VariantId)).Succeeded);

        await using (var db = Database.CreateDbContext())
        {
            var study = await db.DesignStudies.SingleAsync(row => row.Id == scenario.StudyId);
            study.Status = DesignStudyStatus.Approved;
            study.Round = 2;
            study.ApprovedAt = study.CreatedAt.AddHours(5);
            await db.SaveChangesAsync();
        }

        var metrics = await new DesignMetricsService(Database.CreateFactory(), clock)
            .GetAsync(scenario.ProjectId);

        Assert.Equal(1, metrics.Studies);
        Assert.Equal(1, metrics.Approved);
        Assert.Equal(5, metrics.AverageCycleHours);
        Assert.Equal(2, metrics.AverageRounds);
        Assert.Equal(0.75m, metrics.DesignCostUsd);
        Assert.Equal(1, metrics.ActivePreviews);

        await previews.StopAsync(scenario.ProjectId, scenario.StudyId);
        var afterStop = await new DesignMetricsService(Database.CreateFactory(), clock)
            .GetAsync(scenario.ProjectId);
        Assert.Equal(0, afterStop.ActivePreviews);
    }

    private DesignPreviewService NewService(
        TimeProvider clock,
        IProjectDesignPreviewHost host,
        IProjectAccess? access,
        DesignStudioOptions? options = null) =>
        new(
            Database.CreateFactory(),
            host,
            Options.Create(options ?? new DesignStudioOptions
            {
                LivePreviewEnabled = true,
                PreviewSigningKey = SigningKey,
                PreviewDatabaseConnection =
                    "Host=preview-db;Database={database};Username=preview;Password=preview",
                PreviewImage = "agentatrium-design-preview:test",
                PreviewRetentionHours = 4
            }),
            clock,
            access);

    private static string TokenFrom(string url)
    {
        var query = new Uri("http://localhost" + url).Query;
        return Uri.UnescapeDataString(
            query.TrimStart('?')
                .Split('&')
                .Single(part => part.StartsWith("token=", StringComparison.Ordinal))
                .Substring("token=".Length));
    }

    private async Task<SeededStudy> SeedReviewStudyAsync(ManualTimeProvider clock)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var now = clock.GetUtcNow();
        var project = new Project
        {
            Name = "design-preview-" + suffix,
            RepoPath = Path.Combine(Path.GetTempPath(), "atrium-design-preview-repo", suffix),
            DefaultBranch = "dev",
            VerifyCommand = "dotnet build",
            CreatedAt = now
        };
        var designer = new Role
        {
            Name = "Designer",
            AgentName = "designer-" + suffix,
            Model = "fake/fake-model",
            SystemPrompt = "Design.",
            PermissionsJson = "{}"
        };
        var programmer = new Role
        {
            Name = "Programmer",
            AgentName = "programmer-" + suffix,
            Model = "fake/fake-model",
            SystemPrompt = "Implement.",
            PermissionsJson = "{}"
        };
        var designerAgent = new AgentInstance
        {
            Project = project,
            Role = designer,
            DisplayName = "Nova",
            Initials = "NO",
            Color = "#f472b6",
            DeskIndex = 0
        };
        var programmerAgent = new AgentInstance
        {
            Project = project,
            Role = programmer,
            DisplayName = "Milo",
            Initials = "MI",
            Color = "#a3e635",
            DeskIndex = 1
        };

        var task = new TaskItem
        {
            Project = project,
            Role = designer,
            Kind = TaskKind.DesignStudy,
            Title = "Compact board study",
            Description = "Design the board.",
            AcceptanceCriteria = "A human approves one variant.",
            Status = WorkItemStatus.Review,
            Attempts = 1,
            MaxAttempts = 5,
            CreatedAt = now,
            AvailableAt = now
        };
        var study = new DesignStudy
        {
            ProjectId = project.Id,
            Task = task,
            Title = task.Title,
            Brief = "A denser board built from the real components.",
            Status = DesignStudyStatus.Review,
            Round = 1,
            MaxRounds = 3,
            VariantCount = 2,
            BranchName = "atrium/design-" + suffix,
            BaseCommit = new string('a', 40),
            BranchRetained = true,
            AdapterKey = DesignStudioOptions.BlazorStaticAdapterKey,
            CreatedAt = now,
            UpdatedAt = now
        };
        var approvedVariant = new DesignVariant
        {
            Study = study,
            Round = 1,
            Index = 0,
            Name = "Compact rail",
            Rationale = "Keeps the queue visible while the office gets more room.",
            ComponentPath = "Components/DesignLab/Study/VariantA.razor",
            RenderPath = "render/index.html",
            CssPath = "render/app.css",
            ContentHash = new string('b', 64),
            Status = DesignVariantStatus.Rendered,
            CreatedAt = now
        };
        var rejectedVariant = new DesignVariant
        {
            Study = study,
            Round = 1,
            Index = 1,
            Name = "Editorial grid",
            Rationale = "Too dense for the queue on a laptop screen.",
            ComponentPath = "Components/DesignLab/Study/VariantB.razor",
            RenderPath = "render-b/index.html",
            CssPath = "render-b/app.css",
            ContentHash = new string('c', 64),
            Status = DesignVariantStatus.Rendered,
            CreatedAt = now
        };

        var actor = new Account
        {
            DisplayName = "Ada Admin",
            Email = "ada+" + suffix + "@example.test",
            NormalizedEmail = ("ada+" + suffix + "@example.test").ToUpperInvariant(),
            PasswordHash = "test",
            SecurityStamp = Guid.NewGuid().ToString("N"),
            Role = AccountRole.Admin,
            CreatedAt = now
        };

        var run = new Run
        {
            Task = task,
            Agent = designerAgent,
            OpenCodeSessionId = "ses_design_" + suffix,
            Status = RunStatus.Succeeded,
            Attempt = 1,
            BranchName = study.BranchName,
            CommitSha = study.BaseCommit,
            StartedAt = now.AddMinutes(-30),
            EndedAt = now.AddMinutes(-10),
            CostUsd = 0.5m,
            ReviewCostUsd = 0.25m
        };

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, designer, programmer, designerAgent, programmerAgent, actor, run);
            db.Add(study);
            db.Add(approvedVariant);
            db.Add(rejectedVariant);
            db.Add(new DesignDecision
            {
                StudyId = study.Id,
                VariantId = rejectedVariant.Id,
                Round = 1,
                Decision = DesignDecisionKind.RequestRevision,
                ActorAccountId = actor.Id,
                Note = "Make the rail calmer and keep the queue visible.",
                CreatedAt = now.AddMinutes(-20)
            });
            db.Add(new DesignComment
            {
                StudyId = study.Id,
                VariantId = rejectedVariant.Id,
                Round = 1,
                AuthorAccountId = actor.Id,
                AuthorKind = DesignCommentAuthorKind.Human,
                Body = "Too dense for the queue.",
                CreatedAt = now.AddMinutes(-19)
            });
            await db.SaveChangesAsync();
        }

        return new SeededStudy(
            project.Id,
            study.Id,
            approvedVariant.Id,
            actor.Id);
    }

    private sealed record SeededStudy(
        Guid ProjectId,
        Guid StudyId,
        Guid VariantId,
        Guid Actor);

    private sealed class FakePreviewHost : IProjectDesignPreviewHost
    {
        public bool IsAvailable { get; set; } = true;
        public bool FailStops { get; set; }
        public List<DesignPreviewLaunchRequest> Requests { get; } = [];
        public List<string?> Stops { get; } = [];

        public Task<DesignPreviewHostResult> StartAsync(
            DesignPreviewLaunchRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(DesignPreviewHostResult.Ok(
                request.ContainerName,
                $"http://127.0.0.1:{request.HostPort}"));
        }

        public Task<DesignPreviewStopResult> StopAsync(
            string? instanceId,
            CancellationToken cancellationToken = default)
        {
            Stops.Add(instanceId);
            return Task.FromResult(FailStops
                ? DesignPreviewStopResult.Failed("The isolated preview instance could not be stopped.")
                : DesignPreviewStopResult.Ok());
        }
    }

    private sealed class TestProjectAccess(bool manage) : IProjectAccess
    {
        public Task<ProjectAccessDecision> CheckAsync(
            Guid projectId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(capability == ProjectCapability.ManageProject && !manage
                ? ProjectAccessDecision.Denied(ProjectAccessError.Forbidden, projectId)
                : ProjectAccessDecision.AllowedAccess(projectId, manage, manage));

        public Task<ProjectAccessDecision> CheckRunAsync(
            Guid runId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ProjectAccessDecision> CheckAutonomySessionAsync(
            Guid sessionId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> IsAdminAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(manage);

        public Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(null);

        public Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<Guid>?>(null);
    }
}
