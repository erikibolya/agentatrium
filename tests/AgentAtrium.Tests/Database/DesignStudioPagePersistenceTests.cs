using AgentAtrium.Core.Design;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Design;
using AgentAtrium.Tests.Web;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// DS-14's persistence half: a comment added through the real Design Studio page is stored by the
/// real DesignService with its author and round, and a fresh page render reads it back from
/// PostgreSQL instead of local component state.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class DesignStudioPagePersistenceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task DS13_ListAndStudioProjectionsTranslateAgainstPostgres()
    {
        var (projectId, studyId, accountId) = await SeedReviewStudyAsync();
        var artifactRoot = Path.Combine(
            Path.GetTempPath(),
            "atrium-design-page-artifacts",
            Guid.NewGuid().ToString("N"));
        var store = new DesignArtifactStore(
            Options.Create(new DesignStudioOptions { ArtifactRoot = artifactRoot }),
            NullLogger<DesignArtifactStore>.Instance);
        await using (var db = Database.CreateDbContext())
        {
            var variants = await db.DesignVariants
                .Where(variant => variant.StudyId == studyId)
                .OrderBy(variant => variant.Index)
                .ToArrayAsync();
            foreach (var variant in variants)
            {
                var stored = await store.SaveAsync(
                    projectId,
                    studyId,
                    variant.Round,
                    variant.Id,
                    new DesignRenderedVariant(
                        "v" + variant.Index,
                        variant.Name,
                        variant.Rationale,
                        null,
                        $"<div data-design-variant=\"v{variant.Index}\">{variant.Name}</div>",
                        ".variant { color: rgb(17 24 39); }",
                        "<div></div>",
                        []));
                variant.RenderPath = stored.RenderPath;
                variant.CssPath = stored.CssPath;
                variant.ContentHash = stored.ContentHash;
            }

            await db.SaveChangesAsync();
        }

        var service = new DesignService(
            Database.CreateFactory(),
            TimeProvider.System,
            new AllowAccess(accountId),
            artifacts: store);

        var list = await service.ListAsync(projectId);
        var item = Assert.Single(list);
        Assert.Equal(studyId, item.StudyId);
        Assert.Equal(DesignStudyStatus.Review, item.Status);
        Assert.Equal(1, item.Round);
        Assert.Equal(3, item.MaxRounds);
        Assert.Equal(3, item.MaxVariants);
        Assert.Equal(3, item.CurrentVariantCount);
        Assert.Equal("Ada Admin", item.OwnerName);

        var studio = await service.GetStudioAsync(studyId);
        Assert.NotNull(studio);
        Assert.Equal(3, studio!.CurrentRoundVariants.Count);
        Assert.Equal("Variant 0", studio.CurrentRoundVariants[0].Name);
        Assert.True(studio.CurrentRoundVariants[0].IsPreviewable);
        Assert.False(studio.RoundLimitReached);
        Assert.True(studio.CanRequestRevision);

        try
        {
            Directory.Delete(artifactRoot, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public async Task DS14_CommentPersistsAcrossAReloadWithAuthorAndRound()
    {
        var (projectId, studyId, accountId) = await SeedReviewStudyAsync();
        var service = new DesignService(Database.CreateFactory(), TimeProvider.System, new AllowAccess(accountId));

        await using (var first = CreateRenderer(service, projectId, accountId))
        {
            var page = await first.RenderAsync<DesignStudioPage>(Parameters(studyId));
            await first.Dispatcher.InvokeAsync(() => first.ClickAsync(page.ComponentId, "design-inspector-toggle"));
            await first.Dispatcher.InvokeAsync(() => first.ClickAsync(page.ComponentId, "design-panel-tab-comments"));
            await first.Dispatcher.InvokeAsync(() => first.ClickAsync(page.ComponentId, "design-comments-scope-study"));
            await first.Dispatcher.InvokeAsync(() => first.DispatchEventAsync(
                page.ComponentId,
                "data-testid",
                "design-comment-input",
                "onchange",
                new ChangeEventArgs { Value = "Persisted note: keep the queue rail visible." }));
            await first.Dispatcher.InvokeAsync(() => first.ClickAsync(
                page.ComponentId,
                "design-comment-submit"));

            var html = first.GetHtml(page.ComponentId);
            Assert.Contains("Persisted note: keep the queue rail visible.", html);
            Assert.Contains("Ada Admin · round 1", html);
        }

        await using (var second = CreateRenderer(service, projectId, accountId))
        {
            var page = await second.RenderAsync<DesignStudioPage>(Parameters(studyId));
            await second.Dispatcher.InvokeAsync(() => second.ClickAsync(page.ComponentId, "design-inspector-toggle"));
            await second.Dispatcher.InvokeAsync(() => second.ClickAsync(page.ComponentId, "design-panel-tab-comments"));
            await second.Dispatcher.InvokeAsync(() => second.ClickAsync(page.ComponentId, "design-comments-scope-study"));
            var html = second.GetHtml(page.ComponentId);
            Assert.Contains("Persisted note: keep the queue rail visible.", html);
            Assert.Contains("Ada Admin · round 1", html);
            Assert.Contains("data-design-status=\"Review\"", html);
        }

        await using var db = Database.CreateDbContext();
        var comment = await db.DesignComments.AsNoTracking().SingleAsync(row => row.StudyId == studyId);
        Assert.Equal("Persisted note: keep the queue rail visible.", comment.Body);
        Assert.Equal(accountId, comment.AuthorAccountId);
        Assert.Equal(DesignCommentAuthorKind.Human, comment.AuthorKind);
        Assert.Equal(1, comment.Round);
    }

    [Fact]
    public async Task DS14_VariantCommentPersistsWithItsVariantId()
    {
        var (projectId, studyId, accountId) = await SeedReviewStudyAsync();
        var service = new DesignService(Database.CreateFactory(), TimeProvider.System, new AllowAccess(accountId));
        Guid variantId;
        await using (var db = Database.CreateDbContext())
        {
            variantId = await db.DesignVariants
                .Where(variant => variant.StudyId == studyId && variant.Index == 0)
                .Select(variant => variant.Id)
                .SingleAsync();
        }

        await using (var first = CreateRenderer(service, projectId, accountId))
        {
            var page = await first.RenderAsync<DesignStudioPage>(Parameters(studyId));
            await first.Dispatcher.InvokeAsync(() => first.ClickAsync(page.ComponentId, "design-inspector-toggle"));
            await first.Dispatcher.InvokeAsync(() => first.ClickAsync(page.ComponentId, "design-panel-tab-comments"));
            await first.Dispatcher.InvokeAsync(() => first.DispatchEventAsync(
                page.ComponentId,
                "data-testid",
                "design-variant-comment-input",
                "onchange",
                new ChangeEventArgs { Value = "Keep the rail visible at 390 px." }));
            await first.Dispatcher.InvokeAsync(() => first.ClickAsync(
                page.ComponentId,
                "design-variant-comment-submit"));

            var html = first.GetHtml(page.ComponentId);
            Assert.Contains("Keep the rail visible at 390 px.", html);
            Assert.Contains($"data-variant-id=\"{variantId}\"", html);
        }

        await using (var second = CreateRenderer(service, projectId, accountId))
        {
            var page = await second.RenderAsync<DesignStudioPage>(Parameters(studyId));
            await second.Dispatcher.InvokeAsync(() => second.ClickAsync(page.ComponentId, "design-inspector-toggle"));
            await second.Dispatcher.InvokeAsync(() => second.ClickAsync(page.ComponentId, "design-panel-tab-comments"));
            Assert.Contains("Keep the rail visible at 390 px.", second.GetHtml(page.ComponentId));
        }

        await using var verify = Database.CreateDbContext();
        var comment = await verify.DesignComments
            .AsNoTracking()
            .SingleAsync(row => row.StudyId == studyId && row.VariantId != null);
        Assert.Equal(variantId, comment.VariantId);
        Assert.Equal(1, comment.Round);
        Assert.Equal("Keep the rail visible at 390 px.", comment.Body);
    }

    private ComponentTestRenderer CreateRenderer(IDesignService service, Guid projectId, Guid accountId)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(service);
        services.AddSingleton<IDesignPreviewService>(new DisabledPreviewService());
        services.AddSingleton<IDesignVariantRecoveryService>(new DisabledRecoveryService());
        services.AddSingleton<IProjectAccess>(new AllowAccess(accountId));
        services.AddSingleton<IProjectDirectory>(new StubDirectory(projectId));
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        services.AddSingleton<IJSRuntime>(new FakeJSRuntime());
        return new ComponentTestRenderer(services.BuildServiceProvider());
    }

    private static ParameterView Parameters(Guid studyId) =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(DesignStudioPage.StudyId)] = studyId
        });

    private async Task<(Guid ProjectId, Guid StudyId, Guid AccountId)> SeedReviewStudyAsync()
    {
        await using var db = Database.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var account = new Account
        {
            DisplayName = "Ada Admin",
            Email = $"ada-{suffix}@example.test",
            NormalizedEmail = $"ada-{suffix}@example.test",
            PasswordHash = "not-a-real-hash",
            SecurityStamp = "stamp",
            Role = AccountRole.Admin,
            CreatedAt = Now
        };
        var project = new Project
        {
            Name = "design-page-" + suffix,
            RepoPath = Path.Combine(Path.GetTempPath(), "atrium-design-page", suffix),
            DefaultBranch = "dev",
            CreatedAt = Now
        };
        var role = new Role
        {
            Name = "Designer",
            AgentName = "Designer " + suffix[..6],
            Model = "fake/fake-model",
            SystemPrompt = "Design.",
            PermissionsJson = "{}"
        };
        var task = new TaskItem
        {
            Project = project,
            Role = role,
            Kind = TaskKind.DesignStudy,
            Title = "Compact board study",
            Description = "A denser board built from the real components.",
            AcceptanceCriteria = "Three variants are rendered.",
            Status = WorkItemStatus.Review,
            Attempts = 1,
            MaxAttempts = 5,
            OwnerAccount = account,
            CreatedByAccount = account,
            CreatedAt = Now,
            AvailableAt = Now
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
            VariantCount = 3,
            AdapterKey = "blazor-static",
            CreatedAt = Now,
            UpdatedAt = Now
        };

        for (var index = 0; index < 3; index++)
        {
            study.Variants.Add(new DesignVariant
            {
                Study = study,
                Round = 1,
                Index = index,
                Name = $"Variant {index}",
                Rationale = $"Rationale {index}.",
                RenderPath = $"render/{index}",
                ContentHash = $"hash-{index}",
                Status = DesignVariantStatus.Rendered,
                CreatedAt = Now
            });
        }

        db.AddRange(account, project, role, task, study);
        await db.SaveChangesAsync();

        return (project.Id, study.Id, account.Id);
    }

    private sealed class AllowAccess(Guid accountId) : IProjectAccess
    {
        public Task<ProjectAccessDecision> CheckAsync(
            Guid projectId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.AllowedAccess(projectId, isAdmin: true, canReview: true));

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
            Task.FromResult(true);

        public Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(accountId);

        public Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<Guid>?>(null);
    }

    private sealed class DisabledPreviewService : IDesignPreviewService
    {
        public bool Enabled => false;

        public Task<DesignPreviewSessionView?> GetLatestAsync(
            Guid projectId,
            Guid studyId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<DesignPreviewSessionView?>(null);

        public Task<DesignPreviewOperationResult> StartAsync(
            Guid projectId,
            Guid studyId,
            Guid variantId,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(DesignPreviewOperationResult.Failed(
                DesignError.PreviewUnavailable,
                "disabled"));

        public Task<DesignPreviewOperationResult> StopAsync(
            Guid projectId,
            Guid studyId,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(DesignPreviewOperationResult.Failed(
                DesignError.PreviewUnavailable,
                "disabled"));

        public Task<int> ExpireAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<DesignPreviewAccessResult> AuthorizeOpenAsync(
            Guid studyId,
            Guid sessionId,
            string? token,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(DesignPreviewAccessResult.NotFound());

        public Task<DesignPreviewAccessResult> AuthorizeSessionAsync(
            Guid studyId,
            Guid sessionId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(DesignPreviewAccessResult.NotFound());
    }

    private sealed class DisabledRecoveryService : IDesignVariantRecoveryService
    {
        public Task<DesignVariantRecoveryResult> RebuildVariantAsync(
            Guid projectId,
            Guid studyId,
            Guid variantId,
            Guid? actorAccountId = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(DesignVariantRecoveryResult.Failed(
                DesignError.VariantRebuildFailed,
                "disabled"));
    }

    private sealed class StubDirectory(Guid projectId) : IProjectDirectory
    {
        public Task<IReadOnlyList<ProjectOption>> ListAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProjectOption>>(
            [
                new ProjectOption(projectId, "Design page project")
            ]);
    }
}
