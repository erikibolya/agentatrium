using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Security;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// DS-18 over the real HTTP surface: only a project member can start a preview, the signed URL is
/// short-lived, a forged token is refused, an expired session returns 410, stop is idempotent and
/// the status endpoint reports the persisted session. The isolated host is faked so no container
/// is started; the host's own isolation is covered by DesignPreviewHostTests.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class DesignLivePreviewApiTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string Password = "Atrium-Design-Live-Password-1!";
    private const string SigningKey = "0123456789abcdef0123456789abcdef";

    private readonly PostgresFixture _fixture = fixture;
    private readonly FakePreviewHost _host = new();
    private AtriumWebFactory _factory = null!;

    public async Task InitializeAsync()
    {
        _factory = new AtriumWebFactory(
            _fixture.ConnectionString,
            new Dictionary<string, string?>
            {
                ["DesignStudio:LivePreviewEnabled"] = "true",
                ["DesignStudio:PreviewSigningKey"] = SigningKey,
                ["DesignStudio:PreviewDatabaseConnection"] =
                    "Host=preview-db;Database={database};Username=preview;Password=preview-only",
                ["DesignStudio:PreviewImage"] = "agentatrium-design-preview:test",
                ["DesignStudio:PreviewRetentionHours"] = "4"
            },
            services =>
            {
                services.RemoveAll<IProjectDesignPreviewHost>();
                services.AddSingleton<IProjectDesignPreviewHost>(_host);
            });
        await _fixture.ResetAsync();
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task DS18_LivePreviewApiRequiresMembershipAndEnforcesTokenExpiryAndStop()
    {
        var admin = await CreateAccountAsync("Ada Admin", "live-preview-admin@example.test", AccountRole.Admin);
        await CreateAccountAsync("Outsider", "live-preview-outsider@example.test", AccountRole.User);
        var seeded = await SeedStudyAsync(admin.DisplayName);

        using var anonymous = _factory.CreateNoRedirectClient();
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await anonymous.PostAsJsonAsync(
                StartUrl(seeded.StudyId),
                new { variantId = seeded.VariantId })).StatusCode);

        using var outsider = await SignInAsync("live-preview-outsider@example.test");
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await outsider.PostAsJsonAsync(
                StartUrl(seeded.StudyId),
                new { variantId = seeded.VariantId })).StatusCode);

        using var adminClient = await SignInAsync("live-preview-admin@example.test");
        var started = await adminClient.PostAsJsonAsync(
            StartUrl(seeded.StudyId),
            new { variantId = seeded.VariantId });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        using var startedJson = JsonDocument.Parse(await started.Content.ReadAsStringAsync());
        var sessionId = startedJson.RootElement.GetProperty("id").GetGuid();
        var url = startedJson.RootElement.GetProperty("url").GetString();
        Assert.NotNull(url);
        Assert.Contains("token=", url, StringComparison.Ordinal);
        Assert.Single(_host.Requests);

        // The signed URL is a project read; an outsider and a forged token never reach the proxy.
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await outsider.GetAsync(url)).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await adminClient.GetAsync(
                $"/api/designs/{seeded.StudyId}/live-preview/{sessionId}?token=forged")).StatusCode);

        // The TTL is enforced before the proxy: an expired row returns 410 with a typed error.
        await using (var db = _fixture.CreateDbContext())
        {
            var session = await db.DesignPreviewSessions.SingleAsync(row => row.Id == sessionId);
            session.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var expired = await adminClient.GetAsync(url);
        Assert.Equal(HttpStatusCode.Gone, expired.StatusCode);
        Assert.Contains("preview_expired", await expired.Content.ReadAsStringAsync());

        var stopped = await adminClient.DeleteAsync(StopUrl(seeded.StudyId));
        Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);
        using var stoppedJson = JsonDocument.Parse(await stopped.Content.ReadAsStringAsync());
        Assert.Equal(
            DesignPreviewStatus.Stopped,
            (DesignPreviewStatus)stoppedJson.RootElement.GetProperty("status").GetInt32());

        // Stop is idempotent and the status endpoint reports the persisted history.
        Assert.Equal(
            HttpStatusCode.OK,
            (await adminClient.DeleteAsync(StopUrl(seeded.StudyId))).StatusCode);

        var status = await adminClient.GetAsync(StopUrl(seeded.StudyId));
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        using var statusJson = JsonDocument.Parse(await status.Content.ReadAsStringAsync());
        Assert.True(statusJson.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal(
            DesignPreviewStatus.Stopped,
            (DesignPreviewStatus)statusJson.RootElement
                .GetProperty("session")
                .GetProperty("status")
                .GetInt32());
    }

    [Fact]
    public async Task DS18_StartIsRefusedWhenTheHostIsNotConfigured()
    {
        var admin = await CreateAccountAsync("Config Admin", "live-preview-config@example.test", AccountRole.Admin);
        var seeded = await SeedStudyAsync(admin.DisplayName);
        _host.IsAvailable = false;

        using var adminClient = await SignInAsync("live-preview-config@example.test");
        var started = await adminClient.PostAsJsonAsync(
            StartUrl(seeded.StudyId),
            new { variantId = seeded.VariantId });

        Assert.Equal(HttpStatusCode.Conflict, started.StatusCode);
        Assert.Contains("preview_unavailable", await started.Content.ReadAsStringAsync());
        Assert.Empty(_host.Requests);

        await using var db = _fixture.CreateDbContext();
        Assert.Empty(await db.DesignPreviewSessions.ToListAsync());
    }

    private static string StartUrl(Guid studyId) => $"/api/designs/{studyId}/live-preview";

    private static string StopUrl(Guid studyId) => $"/api/designs/{studyId}/live-preview";

    private async Task<SeededStudy> SeedStudyAsync(string owner)
    {
        _ = owner;
        await using var db = _fixture.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var project = new Project
        {
            Name = "live-preview-" + suffix,
            RepoPath = Path.Combine(Path.GetTempPath(), "atrium-live-preview-repo", suffix),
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
            Brief = "A denser board.",
            Status = DesignStudyStatus.Review,
            Round = 1,
            VariantCount = 1,
            AdapterKey = DesignStudioOptions.BlazorStaticAdapterKey,
            CreatedAt = now,
            UpdatedAt = now
        };
        var variant = new DesignVariant
        {
            Study = study,
            Round = 1,
            Index = 0,
            Name = "Compact rail",
            Rationale = "Keeps the queue visible.",
            ComponentPath = "Components/DesignLab/Study/VariantA.razor",
            RenderPath = "render/index.html",
            CssPath = "render/app.css",
            ContentHash = new string('d', 64),
            Status = DesignVariantStatus.Rendered,
            CreatedAt = now
        };

        db.AddRange(project, role, task, study, variant);
        await db.SaveChangesAsync();
        return new SeededStudy(study.Id, variant.Id);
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

    private sealed record SeededStudy(Guid StudyId, Guid VariantId);

    private sealed class FakePreviewHost : IProjectDesignPreviewHost
    {
        public bool IsAvailable { get; set; } = true;
        public List<DesignPreviewLaunchRequest> Requests { get; } = [];

        public Task<DesignPreviewHostResult> StartAsync(
            DesignPreviewLaunchRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(DesignPreviewHostResult.Ok(
                request.ContainerName,
                $"http://127.0.0.1:{request.HostPort}"));
        }

        public Task StopAsync(string? instanceId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
