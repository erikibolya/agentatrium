using System.Net;
using System.Net.Http.Json;
using AgentAtrium.Core.Audit;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Audit;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Api;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// A6 API: start/list/report/selected-create/dismiss through the real audit service and HTTP
/// surface. A foreign project or audit is 404; a member without ManageProject is 403 on writes and
/// still read-only on the report.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class AuditApiTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task AUD06_StartListReportCreateAndDismissRoundTrip()
    {
        var project = await SeedProjectAsync("audit-api");
        var current = new MutableCurrentAccount(project.AdminAccountId);
        await using var host = await AuditApiHost.StartAsync(Database, current);

        var started = await host.Client.PostAsJsonAsync(
            $"/api/projects/{project.Id}/audits",
            new AuditStartRequest(
                "Code",
                "ReportOnly",
                "High",
                8,
                1.25m,
                "worker recovery"));
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var startBody = await started.Content.ReadFromJsonAsync<AuditStartResponse>();
        Assert.NotNull(startBody);
        var auditId = startBody!.AuditId;

        var list = await host.Client.GetFromJsonAsync<AuditSummaryResponse[]>(
            $"/api/projects/{project.Id}/audits");
        var listed = Assert.Single(list!);
        Assert.Equal(auditId, listed.Id);
        Assert.Equal("Queued", listed.Status);
        Assert.Equal("Code", listed.Scope);
        Assert.Equal("ReportOnly", listed.Mode);
        Assert.Equal(0, listed.FindingCount);

        var reportResponse = await host.Client.GetAsync($"/api/audits/{auditId}");
        Assert.Equal(HttpStatusCode.OK, reportResponse.StatusCode);
        var report = await reportResponse.Content.ReadFromJsonAsync<AuditReportResponse>();
        Assert.NotNull(report);
        Assert.Equal("Queued", report!.Status);
        Assert.Equal("Ready", report.AuditTaskStatus);
        Assert.Empty(report.Findings);

        // Add two findings directly as the parser would. The API may then create/dismiss them.
        Guid highFinding;
        Guid dismissedFinding;
        await using (var db = Database.CreateDbContext())
        {
            var audit = await db.ProjectAudits.SingleAsync(row => row.Id == auditId);
            audit.Status = ProjectAuditStatus.ReportReady;
            audit.FindingCount = 2;
            var first = new AuditFinding
            {
                ProjectId = project.Id,
                ProjectAuditId = auditId,
                ReportOrder = 0,
                Severity = AuditSeverity.High,
                Area = "worker",
                Title = "Lease race",
                Evidence = "src/Lease.cs:1",
                Impact = "i",
                SuggestedFix = "f",
                TestGap = "t",
                SuggestedRole = "Programmer",
                Priority = 1,
                Status = AuditFindingStatus.Open
            };
            var second = new AuditFinding
            {
                ProjectId = project.Id,
                ProjectAuditId = auditId,
                ReportOrder = 1,
                Severity = AuditSeverity.Low,
                Area = "docs",
                Title = "Stale runbook",
                Evidence = "docs/runbook.md:2",
                Impact = "i",
                SuggestedFix = "f",
                TestGap = "t",
                SuggestedRole = "Programmer",
                Priority = 3,
                Status = AuditFindingStatus.Open
            };
            db.AuditFindings.AddRange(first, second);
            await db.SaveChangesAsync();
            highFinding = first.Id;
            dismissedFinding = second.Id;
        }

        var create = await host.Client.PostAsJsonAsync(
            $"/api/audits/{auditId}/findings/create",
            new AuditFindingIdsRequest([highFinding]));
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var created = await create.Content.ReadFromJsonAsync<AuditTaskCreateResponse>();
        Assert.NotNull(created);
        Assert.True(created!.Succeeded);
        Assert.Equal(1, created.Created);

        var dismiss = await host.Client.PostAsJsonAsync(
            $"/api/audits/{auditId}/findings/dismiss",
            new AuditDismissRequest([dismissedFinding], "Not now."));
        Assert.Equal(HttpStatusCode.OK, dismiss.StatusCode);
        var dismissed = await dismiss.Content.ReadFromJsonAsync<AuditDismissResponse>();
        Assert.NotNull(dismissed);
        Assert.True(dismissed!.Succeeded);
        Assert.Equal(1, dismissed.Dismissed);

        await using (var db = Database.CreateDbContext())
        {
            Assert.Equal(
                1,
                await db.TaskItems.CountAsync(row => row.ProjectId == project.Id &&
                                                     row.Kind == TaskKind.Implementation));
            Assert.Equal(
                AuditFindingStatus.Created,
                (await db.AuditFindings.AsNoTracking().SingleAsync(row => row.Id == highFinding)).Status);
            Assert.Equal(
                AuditFindingStatus.Dismissed,
                (await db.AuditFindings.AsNoTracking().SingleAsync(row => row.Id == dismissedFinding)).Status);
        }

        Assert.Equal(
            HttpStatusCode.NotFound,
            (await host.Client.GetAsync($"/api/audits/{Guid.NewGuid()}")).StatusCode);
    }

    [Fact]
    public async Task AUD06_AccessIsProjectScopedAndWritesRequireProjectManagement()
    {
        var first = await SeedProjectAsync("audit-first");
        var second = await SeedProjectAsync("audit-second");
        var outsider = await SeedAccountAsync("audit-outsider", AccountRole.User);
        var current = new MutableCurrentAccount(first.AdminAccountId);
        await using var host = await AuditApiHost.StartAsync(Database, current);

        var started = await host.Client.PostAsJsonAsync(
            $"/api/projects/{first.Id}/audits",
            new AuditStartRequest());
        var auditId = (await started.Content.ReadFromJsonAsync<AuditStartResponse>())!.AuditId;

        // The member can read their own report but cannot start a new audit.
        current.AccountId = first.MemberAccountId;
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync($"/api/audits/{auditId}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await host.Client.GetAsync($"/api/projects/{first.Id}/audits")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await host.Client.PostAsJsonAsync(
                $"/api/projects/{first.Id}/audits",
                new AuditStartRequest())).StatusCode);

        // A member of another project cannot see the report or its project list.
        var secondMember = new MutableCurrentAccount(second.MemberAccountId);
        await using var secondHost = await AuditApiHost.StartAsync(Database, secondMember);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await secondHost.Client.GetAsync($"/api/audits/{auditId}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await secondHost.Client.GetAsync($"/api/projects/{first.Id}/audits")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await secondHost.Client.GetAsync($"/api/audits/{auditId}")).StatusCode);

        // An account with no membership at all gets the same 404, never a confirmation.
        current.AccountId = outsider;
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await host.Client.GetAsync($"/api/projects/{first.Id}/audits")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await host.Client.GetAsync($"/api/audits/{auditId}")).StatusCode);
    }

    [Fact]
    public async Task AUD06_StartReportsMissingOrchestratorAsAConflict()
    {
        var project = await SeedProjectAsync("audit-no-orchestrator", includeOrchestrator: false);
        var current = new MutableCurrentAccount(project.AdminAccountId);
        await using var host = await AuditApiHost.StartAsync(Database, current);

        var response = await host.Client.PostAsJsonAsync(
            $"/api/projects/{project.Id}/audits",
            new AuditStartRequest());

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<AuditErrorResponse>();
        Assert.NotNull(error);
        Assert.Equal("orchestrator_missing", error!.Error);
    }

    private async Task<SeededProject> SeedProjectAsync(
        string prefix,
        bool includeOrchestrator = true)
    {
        await using var db = Database.CreateDbContext();
        var now = DateTimeOffset.UtcNow;
        var admin = await SeedAccountAsync(prefix + "-admin", AccountRole.Admin);
        var member = await SeedAccountAsync(prefix + "-member", AccountRole.User);
        var project = new Project
        {
            Name = prefix + "-" + Guid.NewGuid().ToString("N"),
            RepoPath = "/work/" + prefix + "-" + Guid.NewGuid().ToString("N"),
            DefaultBranch = "dev",
            CreatedAt = now,
            OwnerAccountId = admin
        };
        db.Projects.Add(project);

        var orchestrator = await db.Roles.SingleOrDefaultAsync(row => row.Name == "Orchestrator");
        if (orchestrator is null)
        {
            orchestrator = new Role
            {
                Name = "Orchestrator",
                AgentName = "plan",
                Model = "fake/fake",
                SystemPrompt = "plan",
                PermissionsJson = "{}"
            };
            db.Roles.Add(orchestrator);
        }

        if (includeOrchestrator)
        {
            db.Agents.Add(new AgentInstance
            {
                Project = project,
                Role = orchestrator,
                DisplayName = "Orchestrator",
                Initials = "OR",
                Color = "#ffffff",
                DeskIndex = 0
            });
        }

        var programmer = await db.Roles.SingleOrDefaultAsync(row => row.Name == "Programmer");
        if (programmer is null)
        {
            programmer = new Role
            {
                Name = "Programmer",
                AgentName = "build",
                Model = "fake/fake",
                SystemPrompt = "build",
                PermissionsJson = "{}"
            };
            db.Roles.Add(programmer);
        }

        db.Agents.Add(new AgentInstance
        {
            Project = project,
            Role = programmer,
            DisplayName = "Programmer",
            Initials = "PR",
            Color = "#ffffff",
            DeskIndex = 1
        });

        db.ProjectMemberships.Add(new ProjectMembership
        {
            Project = project,
            AccountId = member,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();
        return new SeededProject(project.Id, admin, member);
    }

    private async Task<Guid> SeedAccountAsync(string prefix, AccountRole role)
    {
        await using var db = Database.CreateDbContext();
        var account = new Account
        {
            DisplayName = prefix,
            Email = prefix + "@example.test",
            NormalizedEmail = prefix + "@example.test",
            PasswordHash = "x",
            SecurityStamp = Guid.NewGuid().ToString("N"),
            Role = role,
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        return account.Id;
    }

    private sealed record SeededProject(Guid Id, Guid AdminAccountId, Guid MemberAccountId);

    private sealed class AuditApiHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;

        private AuditApiHost(WebApplication app, HttpClient client)
        {
            _app = app;
            _client = client;
        }

        public HttpClient Client => _client;

        public static async Task<AuditApiHost> StartAsync(
            DatabaseHarness database,
            MutableCurrentAccount currentAccount)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Development"
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            var factory = database.CreateFactory();
            var time = TimeProvider.System;
            builder.Services.AddRouting();
            builder.Services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
            builder.Services.AddSingleton(time);
            builder.Services.AddSingleton<ICurrentAccount>(currentAccount);
            builder.Services.AddSingleton<IProjectAccess>(
                new ProjectAccessService(factory, currentAccount));
            builder.Services.AddSingleton(new SupervisorSignal(time));
            builder.Services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
            builder.Services.AddSingleton<IAuditRemediationService>(
                new AuditRemediationService(
                    factory,
                    time,
                    events: null,
                    logger: NullLogger<AuditRemediationService>.Instance));
            builder.Services.AddSingleton<IAuditService>(services => new AuditService(
                factory,
                services.GetRequiredService<IAuditRemediationService>(),
                time,
                services.GetRequiredService<IProjectAccess>(),
                services.GetRequiredService<SupervisorSignal>(),
                services.GetRequiredService<SupervisorEvents>()));

            var app = builder.Build();
            app.UseTestCookieAuthenticationAndApiCsrfGuard();
            app.MapAuditApi();
            await app.StartAsync();

            var address = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()!
                .Addresses
                .Single();
            var client = new HttpClient { BaseAddress = new Uri(address) };
            return new AuditApiHost(app, client);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
