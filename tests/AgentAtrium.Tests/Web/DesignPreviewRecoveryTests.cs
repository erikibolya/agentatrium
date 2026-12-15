using System.Net;
using System.Text.Json;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Processes;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Design;
using AgentAtrium.Infrastructure.Processes;
using AgentAtrium.Infrastructure.Security;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Api;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// DS-22: a stored variant whose index.html disappeared is not previewable in the studio read model;
/// a manager can rebuild it through the render engine and artifact store from the retained design
/// source, after which the preview endpoint serves valid HTML with the documented strict CSP.
/// A non-manager cannot trigger the rebuild.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class DesignPreviewRecoveryTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string Password = "Atrium-Design-Recovery-Password-1!";

    private readonly PostgresFixture _fixture = fixture;
    private readonly string _artifactRoot = Path.Combine(
        Path.GetTempPath(),
        "atrium-design-recovery",
        Guid.NewGuid().ToString("N"));

    private AtriumWebFactory _factory = null!;

    public async Task InitializeAsync()
    {
        _factory = new AtriumWebFactory(
            _fixture.ConnectionString,
            new Dictionary<string, string?>
            {
                ["DesignStudio:ArtifactRoot"] = _artifactRoot
            });
        await _fixture.ResetAsync();
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        try
        {
            if (Directory.Exists(_artifactRoot))
            {
                Directory.Delete(_artifactRoot, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task DS22_DeletedIndexHtmlIsHiddenFromStudioAndManagerRebuildRestoresPreview()
    {
        using var repo = new ToyRepoFixture();
        var admin = await CreateAccountAsync("Ada Admin", "design-recovery-admin@example.test", AccountRole.Admin);
        var member = await CreateAccountAsync("Mia Member", "design-recovery-member@example.test", AccountRole.User);
        var studyId = Guid.NewGuid();
        var variantId = Guid.NewGuid();
        var commitSha = WriteDesignSource(repo, studyId);
        var seeded = await SeedStudyAsync(repo, studyId, variantId, member.Id, worktreePath: repo.Path, commitSha);

        var store = ArtifactStore();
        var stale = await store.SaveAsync(
            seeded.ProjectId,
            studyId,
            1,
            variantId,
            new DesignRenderedVariant(
                "a",
                "Compact rail",
                "Keeps the queue visible.",
                DesignStudioLayout.StudyFolder(studyId) + "/VariantA.html",
                "<div data-design-variant=\"old\"><h1>Old stale HTML</h1></div>",
                ".old { color: rgb(1 2 3); }",
                "<div>old</div>",
                []));
        await using (var db = _fixture.CreateDbContext())
        {
            var variant = await db.DesignVariants.SingleAsync(row => row.Id == variantId);
            variant.RenderPath = stale.RenderPath;
            variant.CssPath = stale.CssPath;
            variant.ContentHash = stale.ContentHash;
            await db.SaveChangesAsync();
        }

        // Simulate the lost artifact mount: the row still says Rendered with a RenderPath, but
        // index.html is gone from disk.
        var indexPath = ArtifactPath(stale.RenderPath);
        Assert.True(File.Exists(indexPath));
        File.Delete(indexPath);
        Assert.False(File.Exists(indexPath));

        // The studio read model reports the truth instead of embedding a preview URL that returns JSON.
        var designService = new DesignService(
            _fixture.CreateFactory(),
            TimeProvider.System,
            new AllowAccess(admin.Id),
            artifacts: store);
        var before = await designService.GetStudioAsync(studyId);
        Assert.NotNull(before);
        var missingView = Assert.Single(before!.CurrentRoundVariants);
        Assert.False(missingView.PreviewAvailable);
        Assert.False(missingView.IsPreviewable);
        Assert.True(missingView.CanRebuild);

        using var adminClient = await SignInAsync("design-recovery-admin@example.test");
        using var memberClient = await SignInAsync("design-recovery-member@example.test");

        var broken = await adminClient.GetAsync(PreviewUrl(studyId, variantId));
        Assert.Equal(HttpStatusCode.NotFound, broken.StatusCode);
        Assert.Contains("variant_not_rendered", await broken.Content.ReadAsStringAsync());

        // A member cannot rebuild; the missing file stays missing.
        var forbidden = await memberClient.PostAsync(RebuildUrl(studyId, variantId), content: null);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.False(File.Exists(indexPath));

        // A manager rebuild re-renders the retained source and rewrites the artifact through the store.
        var rebuilt = await adminClient.PostAsync(RebuildUrl(studyId, variantId), content: null);
        Assert.Equal(HttpStatusCode.OK, rebuilt.StatusCode);
        using var rebuiltJson = JsonDocument.Parse(await rebuilt.Content.ReadAsStringAsync());
        Assert.Equal(variantId, rebuiltJson.RootElement.GetProperty("id").GetGuid());
        Assert.True(rebuiltJson.RootElement.GetProperty("isPreviewable").GetBoolean());

        DesignVariant storedRow;
        await using (var db = _fixture.CreateDbContext())
        {
            storedRow = await db.DesignVariants.AsNoTracking().SingleAsync(row => row.Id == variantId);
        }

        var expectedRenderPath = DesignStudioLayout.VariantRenderPath(seeded.ProjectId, studyId, 1, variantId);
        var expectedCssPath = DesignStudioLayout.VariantCssPath(seeded.ProjectId, studyId, 1, variantId);
        Assert.Equal(expectedRenderPath, storedRow.RenderPath);
        Assert.Equal(expectedCssPath, storedRow.CssPath);
        Assert.NotEqual(stale.ContentHash, storedRow.ContentHash);
        Assert.Matches("^[0-9a-f]{64}$", storedRow.ContentHash);

        // index.html, app.css and manifest.json were recreated by IDesignArtifactStore.
        Assert.True(File.Exists(ArtifactPath(expectedRenderPath)));
        Assert.True(File.Exists(ArtifactPath(expectedCssPath)));
        var manifestPath = Path.Combine(
            Path.GetDirectoryName(ArtifactPath(expectedRenderPath))!,
            "manifest.json");
        Assert.True(File.Exists(manifestPath));
        var htmlOnDisk = await File.ReadAllTextAsync(ArtifactPath(expectedRenderPath));
        Assert.Contains("Compact rail", htmlOnDisk);
        Assert.DoesNotContain("Old stale HTML", htmlOnDisk);
        Assert.Contains(".compact-rail", await File.ReadAllTextAsync(ArtifactPath(expectedCssPath)));
        var manifest = await File.ReadAllTextAsync(manifestPath);
        Assert.Contains(storedRow.ContentHash!, manifest);
        Assert.Contains("index.html", manifest);
        Assert.Contains("app.css", manifest);

        // The preview endpoint now serves the rebuilt document with the strict CSP and headers.
        var preview = await adminClient.GetAsync(PreviewUrl(studyId, variantId));
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Equal("text/html", preview.Content.Headers.ContentType?.MediaType);
        var html = await preview.Content.ReadAsStringAsync();
        Assert.Contains("Compact rail", html);
        Assert.Contains(".compact-rail", html);
        Assert.Contains("<style>", html);
        var csp = Assert.Single(GetHeaders(preview, "Content-Security-Policy"));
        Assert.Equal(DesignPreviewApi.PreviewContentSecurityPolicy, csp);
        Assert.Contains("default-src 'none'", csp);
        Assert.Contains("style-src 'unsafe-inline'", csp);
        Assert.Contains("base-uri 'none'", csp);
        Assert.Contains("form-action 'none'", csp);
        Assert.Contains("frame-ancestors 'self'", csp);
        Assert.Equal("nosniff", Assert.Single(GetHeaders(preview, "X-Content-Type-Options")));
        Assert.Equal("SAMEORIGIN", Assert.Single(GetHeaders(preview, "X-Frame-Options")));
        Assert.Contains("no-store", Assert.Single(GetHeaders(preview, "Cache-Control")));
        Assert.Equal("no-referrer", Assert.Single(GetHeaders(preview, "Referrer-Policy")));

        var css = await adminClient.GetAsync(
            $"/api/designs/{studyId}/variants/{variantId}/assets/app.css");
        Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        Assert.Contains(".compact-rail", await css.Content.ReadAsStringAsync());

        // The read model flips back to previewable only because the file now exists.
        var after = await designService.GetStudioAsync(studyId);
        Assert.NotNull(after);
        var restoredView = Assert.Single(after!.CurrentRoundVariants);
        Assert.True(restoredView.PreviewAvailable);
        Assert.True(restoredView.IsPreviewable);
        Assert.Equal(storedRow.RenderPath, restoredView.RenderPath);
        Assert.Equal(storedRow.ContentHash, restoredView.ContentHash);
    }

    [Fact]
    public async Task DS22_RebuildChecksOutTheRetainedDesignCommitWhenTheWorktreeWasPruned()
    {
        using var repo = new ToyRepoFixture();
        var admin = await CreateAccountAsync("Ada Admin", "design-recovery-pruned@example.test", AccountRole.Admin);
        var studyId = Guid.NewGuid();
        var variantId = Guid.NewGuid();
        var commitSha = WriteDesignSource(repo, studyId);
        var prunedPath = Path.Combine(
            Path.GetTempPath(),
            "atrium-design-pruned-worktree",
            Guid.NewGuid().ToString("N"));
        var seeded = await SeedStudyAsync(repo, studyId, variantId, memberAccountId: null, prunedPath, commitSha);

        var store = ArtifactStore();
        var stale = await store.SaveAsync(
            seeded.ProjectId,
            studyId,
            1,
            variantId,
            new DesignRenderedVariant(
                "a",
                "Compact rail",
                "Keeps the queue visible.",
                null,
                "<div data-design-variant=\"old\"><h1>Old stale HTML</h1></div>",
                ".old { color: rgb(1 2 3); }",
                "<div>old</div>",
                []));
        await using (var db = _fixture.CreateDbContext())
        {
            var variant = await db.DesignVariants.SingleAsync(row => row.Id == variantId);
            variant.RenderPath = stale.RenderPath;
            variant.CssPath = stale.CssPath;
            variant.ContentHash = stale.ContentHash;
            await db.SaveChangesAsync();
        }

        File.Delete(ArtifactPath(stale.RenderPath));
        Assert.False(Directory.Exists(prunedPath));

        using var adminClient = await SignInAsync("design-recovery-pruned@example.test");
        var rebuilt = await adminClient.PostAsync(RebuildUrl(studyId, variantId), content: null);
        Assert.True(
            rebuilt.StatusCode == HttpStatusCode.OK,
            $"Rebuild returned {(int)rebuilt.StatusCode}: {await rebuilt.Content.ReadAsStringAsync()}");

        var variantAfter = await _fixture.CreateDbContext().DesignVariants
            .AsNoTracking()
            .SingleAsync(row => row.Id == variantId);
        Assert.True(File.Exists(ArtifactPath(variantAfter.RenderPath!)));
        Assert.True(File.Exists(ArtifactPath(variantAfter.CssPath!)));
        Assert.Contains("Compact rail", await File.ReadAllTextAsync(ArtifactPath(variantAfter.RenderPath!)));

        var preview = await adminClient.GetAsync(PreviewUrl(studyId, variantId));
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Contains(".compact-rail", await preview.Content.ReadAsStringAsync());
        Assert.Equal(
            DesignPreviewApi.PreviewContentSecurityPolicy,
            Assert.Single(GetHeaders(preview, "Content-Security-Policy")));
    }

    [Fact]
    public async Task DS22_RebuildReturnsATypedErrorWhenTheRetainedSourceIsGone()
    {
        using var repo = new ToyRepoFixture();
        _ = await CreateAccountAsync("Ada Admin", "design-recovery-missing@example.test", AccountRole.Admin);
        var studyId = Guid.NewGuid();
        var variantId = Guid.NewGuid();
        var seeded = await SeedStudyAsync(
            repo,
            studyId,
            variantId,
            memberAccountId: null,
            Path.Combine(Path.GetTempPath(), "atrium-design-gone", Guid.NewGuid().ToString("N")),
            new string('f', 40));

        var store = ArtifactStore();
        var stale = await store.SaveAsync(
            seeded.ProjectId,
            studyId,
            1,
            variantId,
            new DesignRenderedVariant(
                "a",
                "Compact rail",
                "Keeps the queue visible.",
                null,
                "<div data-design-variant=\"old\"><h1>Old stale HTML</h1></div>",
                ".old { color: rgb(1 2 3); }",
                "<div>old</div>",
                []));
        await using (var db = _fixture.CreateDbContext())
        {
            var variant = await db.DesignVariants.SingleAsync(row => row.Id == variantId);
            variant.RenderPath = stale.RenderPath;
            variant.CssPath = stale.CssPath;
            variant.ContentHash = stale.ContentHash;
            await db.SaveChangesAsync();
        }

        File.Delete(ArtifactPath(stale.RenderPath));

        using var adminClient = await SignInAsync("design-recovery-missing@example.test");
        var rebuilt = await adminClient.PostAsync(RebuildUrl(studyId, variantId), content: null);
        Assert.Equal(HttpStatusCode.Conflict, rebuilt.StatusCode);
        var error = await rebuilt.Content.ReadAsStringAsync();
        Assert.Contains("design_branch_missing", error);
        Assert.False(File.Exists(ArtifactPath(stale.RenderPath)));
    }

    [Fact]
    public async Task DS22_LegacyPlaceholderArtifactIsHiddenAndNeverServedAsAValidPreview()
    {
        using var repo = new ToyRepoFixture();
        var admin = await CreateAccountAsync("Ada Admin", "design-placeholder-admin@example.test", AccountRole.Admin);
        var studyId = Guid.NewGuid();
        var variantId = Guid.NewGuid();
        var commitSha = WriteDesignSource(repo, studyId);
        var seeded = await SeedStudyAsync(repo, studyId, variantId, memberAccountId: null, repo.Path, commitSha);

        var store = ArtifactStore();
        var stored = await store.SaveAsync(
            seeded.ProjectId,
            studyId,
            1,
            variantId,
            new DesignRenderedVariant(
                "a",
                "Compact rail",
                "Keeps the queue visible.",
                null,
                "<div data-design-variant=\"a\"><h1>Compact rail</h1></div>",
                ".compact-rail { color: rgb(17 24 39); }",
                "<div>real</div>",
                []));
        await using (var db = _fixture.CreateDbContext())
        {
            var variant = await db.DesignVariants.SingleAsync(row => row.Id == variantId);
            variant.RenderPath = stored.RenderPath;
            variant.CssPath = stored.CssPath;
            variant.ContentHash = stored.ContentHash;
            await db.SaveChangesAsync();
        }

        // Simulate a placeholder written by an older build: the row and file exist, but the HTML
        // is only a reconstructed note.
        await File.WriteAllTextAsync(
            ArtifactPath(stored.RenderPath),
            "<div data-design-variant=\"a\"><p>Reconstructed placeholder: renderer unavailable.</p></div>");

        var designService = new DesignService(
            _fixture.CreateFactory(),
            TimeProvider.System,
            new AllowAccess(admin.Id),
            artifacts: store);
        var studio = await designService.GetStudioAsync(studyId);
        Assert.NotNull(studio);
        var view = Assert.Single(studio!.CurrentRoundVariants);
        Assert.False(view.PreviewAvailable);
        Assert.False(view.IsPreviewable);
        Assert.True(view.CanRebuild);

        using var adminClient = await SignInAsync("design-placeholder-admin@example.test");
        var preview = await adminClient.GetAsync(PreviewUrl(studyId, variantId));
        Assert.Equal(HttpStatusCode.NotFound, preview.StatusCode);
        var error = await preview.Content.ReadAsStringAsync();
        Assert.Contains("preview_placeholder", error);

        var rebuilt = await adminClient.PostAsync(RebuildUrl(studyId, variantId), content: null);
        Assert.Equal(HttpStatusCode.OK, rebuilt.StatusCode);
        var restored = await adminClient.GetAsync(PreviewUrl(studyId, variantId));
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        var html = await restored.Content.ReadAsStringAsync();
        Assert.Contains("Compact rail", html);
        Assert.Contains(".compact-rail", html);
    }

    [Fact]
    public async Task DS22_RebuildRejectsPlaceholderMarkupInsteadOfTreatingItAsAValidPreview()
    {
        using var repo = new ToyRepoFixture();
        var studyId = Guid.NewGuid();
        var variantId = Guid.NewGuid();
        var commitSha = WriteDesignSource(repo, studyId);
        var seeded = await SeedStudyAsync(repo, studyId, variantId, memberAccountId: null, repo.Path, commitSha);

        var options = new DesignStudioOptions
        {
            Adapter = DesignStudioOptions.StaticHtmlAdapterKey,
            ArtifactRoot = _artifactRoot
        };
        var placeholderAdapter = new PlaceholderAdapter();
        var engine = new DesignRenderEngine(
            new DesignAdapterRegistry([placeholderAdapter], options),
            Options.Create(options));
        var recoveries = new DesignVariantRecoveryService(
            _fixture.CreateFactory(),
            ArtifactStore(),
            engine,
            new ProcessCommandRunner());

        var result = await recoveries.RebuildVariantAsync(seeded.ProjectId, seeded.StudyId, seeded.VariantId);

        Assert.False(result.Succeeded);
        Assert.Equal(DesignError.VariantRebuildFailed, result.Error);
        Assert.Contains("placeholder", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(ArtifactPath(
            DesignStudioLayout.VariantRenderPath(seeded.ProjectId, seeded.StudyId, 1, seeded.VariantId))));
    }

    private sealed class PlaceholderAdapter : IProjectDesignAdapter
    {
        public string Key => DesignStudioOptions.StaticHtmlAdapterKey;

        public Task<DesignValidationResult> ValidateAsync(
            DesignValidationContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(DesignValidationResult.Ok());

        public Task<DesignRenderResult> RenderAsync(
            DesignRenderContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(DesignRenderResult.Ok(
            [
                new DesignRenderedVariant(
                    "a",
                    "Compact rail",
                    "Keeps the queue visible.",
                    DesignStudioLayout.StudyFolder(context.Validation.StudyId) + "/VariantA.razor",
                    "<div data-design-variant=\"a\"><p>Reconstructed placeholder: renderer unavailable.</p></div>",
                    ".placeholder { color: rgb(148 163 184); }",
                    "<section>placeholder</section>",
                    [])
            ]));
    }

    private DesignArtifactStore ArtifactStore() =>
        new(
            Options.Create(new DesignStudioOptions { ArtifactRoot = _artifactRoot }),
            NullLogger<DesignArtifactStore>.Instance);

    private string ArtifactPath(string relativePath) =>
        Path.Combine(_artifactRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));

    private static string PreviewUrl(Guid studyId, Guid variantId) =>
        $"/api/designs/{studyId}/variants/{variantId}/preview";

    private static string RebuildUrl(Guid studyId, Guid variantId) =>
        $"/api/designs/{studyId}/variants/{variantId}/rebuild";

    private static IEnumerable<string> GetHeaders(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values : [];

    private static string WriteDesignSource(ToyRepoFixture repo, Guid studyId)
    {
        var studyFolder = DesignStudioLayout.StudyFolder(studyId);
        repo.WriteFile(
            studyFolder + "/VariantA.html",
            "<section class=\"compact-rail\"><h1>Compact rail</h1><p>The queue stays visible.</p></section>");
        repo.WriteFile(studyFolder + "/design.css", ".compact-rail { color: rgb(17 24 39); padding: 1rem; }");
        repo.WriteFile(
            DesignStudioLayout.ManifestPath(studyId),
            JsonSerializer.Serialize(new
            {
                study = studyId.ToString("N"),
                kind = DesignStudioOptions.StaticHtmlAdapterKey,
                variants = new[]
                {
                    new
                    {
                        id = "a",
                        name = "Compact rail",
                        rationale = "Keeps the queue visible.",
                        html = studyFolder + "/VariantA.html",
                        css = studyFolder + "/design.css"
                    }
                }
            }));
        Assert.True(repo.Commit("design: add the recoverable variant").Succeeded);
        return repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
    }

    private async Task<SeededStudy> SeedStudyAsync(
        ToyRepoFixture repo,
        Guid studyId,
        Guid variantId,
        Guid? memberAccountId,
        string worktreePath,
        string commitSha)
    {
        await using var db = _fixture.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var project = new Project
        {
            Name = "design-recovery-" + suffix,
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            CreatedAt = now
        };
        var role = new Role
        {
            Name = "designer-" + suffix,
            AgentName = "designer-" + suffix,
            Model = "fake/fake-model",
            SystemPrompt = "Design.",
            PermissionsJson = "{}"
        };
        var designer = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Nova",
            Initials = "NO",
            Color = "#f472b6",
            DeskIndex = 0
        };
        var task = new TaskItem
        {
            Project = project,
            Role = role,
            Kind = TaskKind.DesignStudy,
            Title = "Design the compact board",
            Description = "One recoverable variant.",
            AcceptanceCriteria = "A variant is rendered and previewable.",
            Status = WorkItemStatus.Review,
            Attempts = 1,
            MaxAttempts = 5,
            CreatedAt = now,
            AvailableAt = now
        };
        var study = new DesignStudy
        {
            Id = studyId,
            ProjectId = project.Id,
            Task = task,
            Title = task.Title,
            Brief = "A denser board.",
            Status = DesignStudyStatus.Review,
            Round = 1,
            MaxRounds = 3,
            VariantCount = 1,
            AdapterKey = DesignStudioOptions.StaticHtmlAdapterKey,
            CreatedAt = now,
            UpdatedAt = now
        };
        var run = new Run
        {
            TaskId = task.Id,
            AgentInstanceId = designer.Id,
            Status = RunStatus.Succeeded,
            Attempt = 1,
            WorktreePath = worktreePath,
            BranchName = "atrium/" + task.Id,
            CommitSha = commitSha,
            StartedAt = now.AddMinutes(-5),
            EndedAt = now.AddMinutes(-4)
        };
        var variant = new DesignVariant
        {
            Id = variantId,
            StudyId = studyId,
            Round = 1,
            Index = 0,
            Name = "Compact rail",
            Rationale = "Keeps the queue visible.",
            ComponentPath = DesignStudioLayout.StudyFolder(studyId) + "/VariantA.html",
            Status = DesignVariantStatus.Rendered,
            CreatedAt = now
        };

        db.AddRange(project, role, designer, task, study, run, variant);
        if (memberAccountId is { } memberId)
        {
            db.ProjectMemberships.Add(new ProjectMembership
            {
                ProjectId = project.Id,
                AccountId = memberId,
                CanReview = false,
                CreatedAt = now,
                UpdatedAt = now
            });
        }

        await db.SaveChangesAsync();
        return new SeededStudy(project.Id, studyId, variantId);
    }

    private async Task<HttpClient> SignInAsync(string email)
    {
        var client = _factory.CreateNoRedirectClient();
        var token = await AuthFormHelpers.GetTokenAsync(client, "/login");
        var response = await client.PostAsync(
            "/auth/login",
            AuthFormHelpers.Form(
                token,
                ("email", email),
                ("password", Password),
                ("rememberMe", "true")));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return client;
    }

    private async Task<Account> CreateAccountAsync(string displayName, string email, AccountRole role)
    {
        using var scope = _factory.Services.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<AccountManager>();
        var result = await accounts.RegisterAsync(displayName, email, Password, Password);
        Assert.Equal(RegistrationStatus.Success, result.Status);
        Assert.NotNull(result.Account);

        if (role != AccountRole.User)
        {
            await using var db = _fixture.CreateDbContext();
            var account = await db.Accounts.SingleAsync(row => row.Id == result.Account!.Id);
            account.Role = role;
            await db.SaveChangesAsync();
        }

        return result.Account!;
    }

    private sealed record SeededStudy(Guid ProjectId, Guid StudyId, Guid VariantId);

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
}
