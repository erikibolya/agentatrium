using System.Net;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Design;
using AgentAtrium.Infrastructure.Security;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// DS-11: the static preview is a project read. An anonymous caller is refused, a non-member gets
/// 404, a member reads the stored HTML/CSS with the strict CSP/sandbox headers, and the assets
/// route rejects traversal. DS-12's endpoint half is asserted here too.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class DesignPreviewApiTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string Password = "Atrium-Design-Password-1!";

    private readonly PostgresFixture _fixture = fixture;
    private readonly string _artifactRoot = Path.Combine(
        Path.GetTempPath(),
        "atrium-design-preview",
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
    public async Task DS11_PreviewRequiresMembershipAndReturnsCspHeadersAndStoredAssets()
    {
        var admin = await CreateAccountAsync("Admin", "design-preview-admin@example.test", AccountRole.Admin);
        _ = admin;
        var seeded = await SeedDesignAsync();

        // Anonymous: the cookie gate refuses before the endpoint runs.
        using var anonymous = _factory.CreateNoRedirectClient();
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync(PreviewUrl(seeded.StudyId, seeded.VariantId))).StatusCode);
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync(AssetUrl(seeded.StudyId, seeded.VariantId, "app.css"))).StatusCode);

        using var adminClient = await SignInAsync("design-preview-admin@example.test");

        var preview = await adminClient.GetAsync(PreviewUrl(seeded.StudyId, seeded.VariantId));
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Equal("text/html", preview.Content.Headers.ContentType?.MediaType);
        var html = await preview.Content.ReadAsStringAsync();
        Assert.Contains("data-design-variant=\"a\"", html);
        Assert.Contains("Compact rail", html);
        // The stored link is replaced by the stored stylesheet so the strict CSP has no
        // cross-origin/'self' style exception.
        Assert.DoesNotContain("href=\"assets/app.css\"", html);
        Assert.Contains(".compact-rail", html);
        Assert.Contains("<style>", html);

        var csp = Assert.Single(GetHeaders(preview, "Content-Security-Policy"));
        Assert.Equal(AgentAtrium.Web.Api.DesignPreviewApi.PreviewContentSecurityPolicy, csp);
        Assert.DoesNotContain("sandbox", csp);
        Assert.Contains("default-src 'none'", csp);
        Assert.Contains("style-src 'unsafe-inline'", csp);
        Assert.Contains("img-src data:;", csp);
        Assert.Contains("font-src data:;", csp);
        Assert.Contains("base-uri 'none'", csp);
        Assert.Contains("form-action 'none'", csp);
        Assert.Contains("frame-ancestors 'self'", csp);
        Assert.Equal("nosniff", Assert.Single(GetHeaders(preview, "X-Content-Type-Options")));
        Assert.Equal("SAMEORIGIN", Assert.Single(GetHeaders(preview, "X-Frame-Options")));
        Assert.Contains("no-store", Assert.Single(GetHeaders(preview, "Cache-Control")));

        var css = await adminClient.GetAsync(AssetUrl(seeded.StudyId, seeded.VariantId, "app.css"));
        Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        Assert.Equal("text/css", css.Content.Headers.ContentType?.MediaType);
        Assert.Contains("compact-rail", await css.Content.ReadAsStringAsync());
        Assert.Equal("nosniff", Assert.Single(GetHeaders(css, "X-Content-Type-Options")));

        // Path traversal and a foreign file are indistinguishable from a missing asset.
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await adminClient.GetAsync(AssetUrl(seeded.StudyId, seeded.VariantId, "../../secret.txt"))).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await adminClient.GetAsync(AssetUrl(seeded.StudyId, seeded.VariantId, "..%2F..%2Fsecret.txt"))).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await adminClient.GetAsync(AssetUrl(seeded.StudyId, seeded.VariantId, "secret.txt"))).StatusCode);

        // A signed-in account without a membership cannot read the study or its asset.
        await CreateAccountAsync("Outsider", "design-preview-outsider@example.test", AccountRole.User);
        using var outsider = await SignInAsync("design-preview-outsider@example.test");
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await outsider.GetAsync(PreviewUrl(seeded.StudyId, seeded.VariantId))).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await outsider.GetAsync(AssetUrl(seeded.StudyId, seeded.VariantId, "app.css"))).StatusCode);
    }

    private static string PreviewUrl(Guid studyId, Guid variantId) =>
        $"/api/designs/{studyId}/variants/{variantId}/preview";

    private static string AssetUrl(Guid studyId, Guid variantId, string path) =>
        $"/api/designs/{studyId}/variants/{variantId}/assets/{path}";

    private static IEnumerable<string> GetHeaders(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values : [];

    private async Task<SeededDesign> SeedDesignAsync()
    {
        await using var db = _fixture.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var project = new Project
        {
            Name = "design-preview-project-" + suffix,
            RepoPath = Path.Combine(Path.GetTempPath(), "atrium-design-preview-repo", suffix),
            DefaultBranch = "dev",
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
        var task = new TaskItem
        {
            Project = project,
            Role = role,
            Kind = TaskKind.DesignStudy,
            Title = "Design the board",
            Description = "Two variants.",
            AcceptanceCriteria = "Rendered.",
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
            Brief = "A denser board.",
            Status = DesignStudyStatus.Review,
            Round = 1,
            VariantCount = 2,
            AdapterKey = DesignStudioOptions.BlazorStaticAdapterKey,
            CreatedAt = now,
            UpdatedAt = now
        };
        var variantId = Guid.NewGuid();
        var artifactStore = new DesignArtifactStore(
            Options.Create(new DesignStudioOptions { ArtifactRoot = _artifactRoot }),
            NullLogger<DesignArtifactStore>.Instance);
        var stored = await artifactStore.SaveAsync(
            project.Id,
            study.Id,
            1,
            variantId,
            new DesignRenderedVariant(
                "a",
                "Compact rail",
                "Keeps the queue visible.",
                DesignStudioLayout.StudyFolder(study.Id) + "/VariantA.razor",
                "<div data-design-variant=\"a\"><h1>Compact rail</h1><p>The queue stays visible.</p></div>",
                ".compact-rail { color: rgb(17 24 39); padding: 1rem; }",
                "<section class=\"compact-rail\">Compact rail</section>",
                []));

        var variant = new DesignVariant
        {
            Id = variantId,
            StudyId = study.Id,
            Round = 1,
            Index = 0,
            Name = "Compact rail",
            Rationale = "Keeps the queue visible.",
            ComponentPath = DesignStudioLayout.StudyFolder(study.Id) + "/VariantA.razor",
            RenderPath = stored.RenderPath,
            CssPath = stored.CssPath,
            ContentHash = stored.ContentHash,
            Status = DesignVariantStatus.Rendered,
            CreatedAt = now
        };

        db.AddRange(project, role, task, study, variant);
        await db.SaveChangesAsync();

        return new SeededDesign(study.Id, variantId);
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

    private sealed record SeededDesign(Guid StudyId, Guid VariantId);
}
