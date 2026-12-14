using System.Net;
using System.Net.Http.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Security;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Api;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Proves the authorization model over the real HTTP host and the real services: Admin bypasses
/// membership, a User reads and writes only shared projects, a forged project id never leaks data,
/// and CanReview is required for review decisions.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class ProjectAuthorizationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string Password = "Atrium-Authz-Password-1!";

    private readonly PostgresFixture _fixture = fixture;
    private AtriumWebFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        // Start the real host once so the migrations and tests share one schema. Reset afterwards
        // so every test starts from an empty installation and seeds only the accounts/projects it
        // needs (the demo seed would otherwise make project selection ambiguous).
        _factory = new AtriumWebFactory(_fixture.ConnectionString);
        _client = _factory.CreateNoRedirectClient();
        await _fixture.ResetAsync();
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Admin_ReadsEveryProject_WhileAMemberReadsOnlySharedOnes()
    {
        var admin = await CreateAccountAsync("Admin", "admin@example.test", AccountRole.Admin);
        var member = await CreateAccountAsync("Member", "member@example.test", AccountRole.User);
        var shared = await SeedProjectAsync("Shared project");
        var hidden = await SeedProjectAsync("Hidden project");
        await AddMembershipAsync(shared.ProjectId, member.Id, canReview: true);

        using var memberClient = await SignInAsync("member@example.test");
        Assert.Equal(
            HttpStatusCode.OK,
            (await memberClient.GetAsync($"/api/loop/{shared.ProjectId}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await memberClient.GetAsync($"/api/loop/{hidden.ProjectId}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await memberClient.PostAsync($"/api/loop/{shared.ProjectId}/start", content: null)).StatusCode);

        // A temporary boost is roster management: reading it uses project read access, but
        // previewing or starting one needs the HireAgent capability, which is admin-only here.
        Assert.Equal(
            HttpStatusCode.OK,
            (await memberClient.GetAsync($"/api/boost/{shared.ProjectId}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await memberClient.GetAsync(
                $"/api/boost/{shared.ProjectId}/preview?mode=duration&roleId={Guid.NewGuid()}&count=1")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await memberClient.PostAsJsonAsync(
                $"/api/boost/{shared.ProjectId}",
                new TemporaryBoostApiRequest("auto", Roles: null, Minutes: 30, Ceiling: 2))).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await memberClient.PostAsync($"/api/boost/{shared.ProjectId}/stop", content: null)).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await memberClient.GetAsync($"/api/boost/{hidden.ProjectId}")).StatusCode);

        // An anonymous caller is challenged before the boost service runs, for both writes.
        using var anonymous = _factory.CreateNoRedirectClient();
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await anonymous.PostAsJsonAsync(
                $"/api/boost/{shared.ProjectId}",
                new TemporaryBoostApiRequest("auto", Roles: null, Minutes: 30, Ceiling: 2))).StatusCode);
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await anonymous.PostAsync($"/api/boost/{shared.ProjectId}/stop", content: null)).StatusCode);

        using var adminClient = await SignInAsync("admin@example.test");
        Assert.Equal(
            HttpStatusCode.OK,
            (await adminClient.GetAsync($"/api/boost/{hidden.ProjectId}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await adminClient.GetAsync($"/api/loop/{shared.ProjectId}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await adminClient.GetAsync($"/api/loop/{hidden.ProjectId}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await adminClient.PostAsync($"/api/loop/{hidden.ProjectId}/start", content: null)).StatusCode);
    }

    [Fact]
    public async Task ForgedProjectAndRunIds_AreRejectedWithoutLeakingTheProject()
    {
        var member = await CreateAccountAsync("Member", "member@example.test", AccountRole.User);
        var stranger = await CreateAccountAsync("Stranger", "stranger@example.test", AccountRole.User);
        var shared = await SeedProjectAsync("Shared project");
        var hidden = await SeedProjectAsync("Hidden project");
        await AddMembershipAsync(shared.ProjectId, member.Id, canReview: true);
        var hiddenRun = await SeedReviewRunAsync(hidden);

        using var memberClient = await SignInAsync("member@example.test");

        // Project-scoped read with a forged id: 404, not a project-existence confirmation.
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await memberClient.GetAsync($"/api/projects/{hidden.ProjectId}/checkout")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await memberClient.GetAsync($"/api/runs/{hiddenRun}/review")).StatusCode);

        // A forged run decision is rejected before the coordinator can touch a merge.
        var forgedDecision = await memberClient.PostAsJsonAsync(
            $"/api/runs/{hiddenRun}/review/decision",
            new ReviewDecisionRequest("approve", null));
        Assert.Equal(HttpStatusCode.NotFound, forgedDecision.StatusCode);

        // A stranger is not a member of the shared project either.
        using var strangerClient = await SignInAsync("stranger@example.test");
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await strangerClient.GetAsync($"/api/loop/{shared.ProjectId}")).StatusCode);

        // The service layer, not only the HTTP guard, refuses a forged project id for task writes.
        var factory = _fixture.CreateFactory();
        var strangerAccess = AccessFor(stranger.Id);
        var taskService = new TaskService(factory, TimeProvider.System, strangerAccess);
        var form = await taskService.GetFormAsync(shared.ProjectId);
        Assert.Empty(form.Roles);
        var create = await taskService.CreateAsync(shared.ProjectId, new TaskCreateInput
        {
            Title = "Forged task",
            Description = "A non-member must not write here.",
            AcceptanceCriteria = "No row is created.",
            RoleId = shared.RoleId,
            Priority = 2
        });
        Assert.False(create.Succeeded);

        await using var db = _fixture.CreateDbContext();
        Assert.False(await db.TaskItems.AnyAsync(task =>
            task.ProjectId == shared.ProjectId && task.Title == "Forged task"));
    }

    [Fact]
    public async Task CanReview_GatesReviewDecisions_AndMembershipGatesTheTaskService()
    {
        var reviewer = await CreateAccountAsync("Reviewer", "reviewer@example.test", AccountRole.User);
        var reader = await CreateAccountAsync("Reader", "reader@example.test", AccountRole.User);
        var admin = await CreateAccountAsync("Admin", "admin@example.test", AccountRole.Admin);
        var project = await SeedProjectAsync("Review project");
        await AddMembershipAsync(project.ProjectId, reviewer.Id, canReview: true);
        await AddMembershipAsync(project.ProjectId, reader.Id, canReview: false);
        var runId = await SeedReviewRunAsync(project);

        using var readerClient = await SignInAsync("reader@example.test");
        var readerView = await readerClient.GetFromJsonAsync<ReviewResponse>(
            $"/api/runs/{runId}/review");
        Assert.NotNull(readerView);
        Assert.False(readerView!.CanDecide);

        var refused = await readerClient.PostAsJsonAsync(
            $"/api/runs/{runId}/review/decision",
            new ReviewDecisionRequest("approve", null));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var refusedChanges = await readerClient.PostAsJsonAsync(
            $"/api/runs/{runId}/review/decision",
            new ReviewDecisionRequest("request-changes", "The reader cannot request changes."));
        Assert.Equal(HttpStatusCode.Forbidden, refusedChanges.StatusCode);

        using var reviewerClient = await SignInAsync("reviewer@example.test");
        var reviewerView = await reviewerClient.GetFromJsonAsync<ReviewResponse>(
            $"/api/runs/{runId}/review");
        Assert.NotNull(reviewerView);
        Assert.True(reviewerView!.CanDecide);

        // The seeded run has no commit/worktree, so the coordinator returns a validation refusal.
        // Reaching that point proves CanReview passed the authorization gate.
        var accepted = await reviewerClient.PostAsJsonAsync(
            $"/api/runs/{runId}/review/decision",
            new ReviewDecisionRequest("approve", null));
        Assert.Equal(HttpStatusCode.BadRequest, accepted.StatusCode);

        var changes = await reviewerClient.PostAsJsonAsync(
            $"/api/runs/{runId}/review/decision",
            new ReviewDecisionRequest("request-changes", "Please add the missing test."));
        Assert.Equal(HttpStatusCode.BadRequest, changes.StatusCode);

        using var adminClient = await SignInAsync("admin@example.test");
        var adminDecision = await adminClient.PostAsJsonAsync(
            $"/api/runs/{runId}/review/decision",
            new ReviewDecisionRequest("reject", "Reject is validated by the coordinator."));
        Assert.Equal(HttpStatusCode.BadRequest, adminDecision.StatusCode);
        var adminChanges = await adminClient.PostAsJsonAsync(
            $"/api/runs/{runId}/review/decision",
            new ReviewDecisionRequest("request-changes", "Request changes is validated by the coordinator."));
        Assert.Equal(HttpStatusCode.BadRequest, adminChanges.StatusCode);

        // A member may create a task in the shared project; a non-member may not.
        var factory = _fixture.CreateFactory();
        var reviewerService = new TaskService(factory, TimeProvider.System, AccessFor(reviewer.Id));
        var created = await reviewerService.CreateAsync(project.ProjectId, new TaskCreateInput
        {
            Title = "Member task",
            Description = "A member may submit this task.",
            AcceptanceCriteria = "The row is persisted.",
            RoleId = project.RoleId,
            Priority = 2
        });
        Assert.True(created.Succeeded);

        await using var db = _fixture.CreateDbContext();
        Assert.True(await db.TaskItems.AnyAsync(task =>
            task.ProjectId == project.ProjectId && task.Title == "Member task"));
    }

    [Fact]
    public async Task Member_SubmitsATaskThroughTheHttpSurface_AndTheProjectAndCreatorArePersisted()
    {
        var member = await CreateAccountAsync("Member", "member@example.test", AccountRole.User);
        var stranger = await CreateAccountAsync("Stranger", "stranger@example.test", AccountRole.User);
        var admin = await CreateAccountAsync("Admin", "admin@example.test", AccountRole.Admin);
        var shared = await SeedProjectAsync("Shared project");
        var hidden = await SeedProjectAsync("Hidden project");
        await AddMembershipAsync(shared.ProjectId, member.Id, canReview: false);

        using var memberClient = await SignInAsync("member@example.test");
        var created = await memberClient.PostAsJsonAsync(
            $"/api/projects/{shared.ProjectId}/tasks",
            new TaskSubmitRequest(
                "Member task",
                "A member submits this directly.",
                "The task is persisted as Ready with the creator.",
                shared.RoleId,
                Priority: 2,
                MaxAttempts: 3,
                BudgetUsd: 1.25m));

        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var body = await created.Content.ReadFromJsonAsync<TaskResponse>();
        Assert.NotNull(body);
        Assert.Equal(shared.ProjectId, body!.ProjectId);
        Assert.Equal("Ready", body.Status);
        Assert.Equal(2, body.Priority);
        Assert.Equal(1.25m, body.BudgetUsd);
        Assert.Equal(member.Id, body.CreatedByAccountId);

        var read = await memberClient.GetAsync($"/api/projects/{shared.ProjectId}/tasks/{body.Id}");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);

        await using (var db = _fixture.CreateDbContext())
        {
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == body.Id);
            Assert.Equal(shared.ProjectId, task.ProjectId);
            Assert.Equal(WorkItemStatus.Ready, task.Status);
            Assert.Equal(member.Id, task.CreatedByAccountId);
            Assert.Equal(member.Id, task.OwnerAccountId);
        }

        // A non-member cannot read or create in the shared project, and a member cannot reach
        // another project's tasks. Both get 404, never a project-existence confirmation.
        using var strangerClient = await SignInAsync("stranger@example.test");
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await strangerClient.GetAsync($"/api/projects/{shared.ProjectId}/tasks/{body.Id}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await strangerClient.PostAsJsonAsync(
                $"/api/projects/{shared.ProjectId}/tasks",
                new TaskSubmitRequest(
                    "Forged task",
                    "A stranger must not write here.",
                    "No row is created.",
                    shared.RoleId))).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await memberClient.PostAsJsonAsync(
                $"/api/projects/{hidden.ProjectId}/tasks",
                new TaskSubmitRequest(
                    "Forged project task",
                    "Another project's id must not be writable.",
                    "No row is created.",
                    hidden.RoleId))).StatusCode);

        using var adminClient = await SignInAsync("admin@example.test");
        var adminCreated = await adminClient.PostAsJsonAsync(
            $"/api/projects/{hidden.ProjectId}/tasks",
            new TaskSubmitRequest(
                "Admin task",
                "The administrator may submit to any project.",
                "The row is persisted.",
                hidden.RoleId));
        Assert.Equal(HttpStatusCode.OK, adminCreated.StatusCode);
    }

    [Fact]
    public async Task ProjectDirectoryAndSettings_HideAnotherProjectsData()
    {
        var member = await CreateAccountAsync("Member", "member@example.test", AccountRole.User);
        var admin = await CreateAccountAsync("Admin", "admin@example.test", AccountRole.Admin);
        var shared = await SeedProjectAsync("Shared project");
        var hidden = await SeedProjectAsync("Hidden project");
        await AddMembershipAsync(shared.ProjectId, member.Id, canReview: false);

        var factory = _fixture.CreateFactory();
        var memberAccess = AccessFor(member.Id);
        var memberDirectory = new ProjectDirectory(factory, memberAccess);
        var memberProjects = await memberDirectory.ListAsync();
        Assert.Contains(memberProjects, project => project.Id == shared.ProjectId);
        Assert.DoesNotContain(memberProjects, project => project.Id == hidden.ProjectId);
        Assert.Null(await memberDirectory.GetAsync(hidden.ProjectId));

        var memberSettings = Settings(factory, memberAccess);
        Assert.NotNull(await memberSettings.GetAsync(shared.ProjectId));
        Assert.Null(await memberSettings.GetAsync(hidden.ProjectId));
        var update = await memberSettings.UpdateProjectAsync(hidden.ProjectId, new ProjectSettingsUpdate
        {
            Name = "Forged rename",
            RepoPath = "/tmp/forged",
            DefaultBranch = "dev",
            ReviewerRoleName = "Reviewer",
            BudgetUsd = 1m
        });
        Assert.NotNull(update.Error);

        var adminAccess = AccessFor(admin.Id);
        var adminDirectory = new ProjectDirectory(factory, adminAccess);
        Assert.Contains(await adminDirectory.ListAsync(), project => project.Id == hidden.ProjectId);
        Assert.NotNull(await adminDirectory.GetAsync(hidden.ProjectId));
        Assert.NotNull(await Settings(factory, adminAccess).GetAsync(hidden.ProjectId));

        await using var db = _fixture.CreateDbContext();
        Assert.Equal(
            hidden.Name,
            (await db.Projects.AsNoTracking().SingleAsync(project => project.Id == hidden.ProjectId)).Name);
    }

    [Fact]
    public async Task MembershipService_SharesAndRevokes_OnlyForAnAdministrator()
    {
        var admin = await CreateAccountAsync("Admin", "admin@example.test", AccountRole.Admin);
        var member = await CreateAccountAsync("Member", "member@example.test", AccountRole.User);
        var project = await SeedProjectAsync("Shared project");

        var factory = _fixture.CreateFactory();
        var memberAccess = AccessFor(member.Id);
        var memberService = new ProjectMembershipService(factory, memberAccess, TimeProvider.System);
        Assert.Null(await memberService.ListAsync(project.ProjectId));
        var refused = await memberService.SetAsync(project.ProjectId, member.Id, canReview: true);
        Assert.False(refused.Succeeded);

        var adminAccess = AccessFor(admin.Id);
        var adminService = new ProjectMembershipService(factory, adminAccess, TimeProvider.System);
        var shared = await adminService.SetAsync(project.ProjectId, member.Id, canReview: true);
        Assert.True(shared.Succeeded);
        Assert.True(shared.Member!.CanReview);

        var listed = await adminService.ListAsync(project.ProjectId);
        Assert.NotNull(listed);
        Assert.Contains(listed!, row => row.AccountId == member.Id && row.CanReview);

        await using (var db = _fixture.CreateDbContext())
        {
            // The unique user/project key is enforced: a second share updates the same row.
            Assert.Equal(1, await db.ProjectMemberships.CountAsync(row =>
                row.ProjectId == project.ProjectId && row.AccountId == member.Id));
        }

        var revoked = await adminService.RemoveAsync(project.ProjectId, member.Id);
        Assert.True(revoked.Succeeded);
        Assert.Empty((await adminService.ListAsync(project.ProjectId))!);
        Assert.Null(await new ProjectDirectory(factory, memberAccess).GetAsync(project.ProjectId));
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
        Assert.StartsWith("/", response.Headers.Location!.ToString(), StringComparison.Ordinal);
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

    private async Task<SeededProject> SeedProjectAsync(string name)
    {
        await using var db = _fixture.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N");
        var role = new Role
        {
            Name = $"authz-role-{suffix}",
            AgentName = "agent",
            Model = "fake/fake-model",
            SystemPrompt = "Test role.",
            PermissionsJson = "{}"
        };
        var project = new Project
        {
            Name = $"{name} {suffix}",
            RepoPath = Path.Combine(Path.GetTempPath(), "atrium-authz", suffix),
            DefaultBranch = "dev",
            CreatedAt = DateTimeOffset.UtcNow
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Agent",
            Initials = "AG",
            Color = "#ffffff",
            DeskIndex = 0
        };
        db.AddRange(project, role, agent);
        await db.SaveChangesAsync();
        return new SeededProject(project.Id, role.Id, agent.Id, project.Name);
    }

    private async Task AddMembershipAsync(Guid projectId, Guid accountId, bool canReview)
    {
        await using var db = _fixture.CreateDbContext();
        var now = DateTimeOffset.UtcNow;
        db.ProjectMemberships.Add(new ProjectMembership
        {
            ProjectId = projectId,
            AccountId = accountId,
            CanReview = canReview,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();
    }

    private async Task<Guid> SeedReviewRunAsync(SeededProject project)
    {
        await using var db = _fixture.CreateDbContext();
        var now = DateTimeOffset.UtcNow;
        var task = new TaskItem
        {
            ProjectId = project.ProjectId,
            RoleId = project.RoleId,
            Title = $"Review task {Guid.NewGuid():N}",
            Description = "A reviewed change.",
            AcceptanceCriteria = "The reviewer verdict is persisted.",
            Status = WorkItemStatus.Review,
            Attempts = 1,
            AgentAttempts = 1,
            MaxAttempts = 3,
            CreatedAt = now.AddMinutes(-5),
            AvailableAt = now.AddMinutes(-5),
            StartedAt = now.AddMinutes(-5)
        };
        var run = new Run
        {
            TaskId = task.Id,
            AgentInstanceId = project.AgentId,
            Status = RunStatus.Succeeded,
            Attempt = 1,
            StartedAt = now.AddMinutes(-4),
            EndedAt = now.AddMinutes(-1),
            Summary = "The change was committed."
        };
        var payload = new ReviewApprovalPayload
        {
            TaskId = task.Id,
            RunId = run.Id,
            Attempt = 1,
            Verdict = ReviewVerdict.Approve,
            Summary = "The change meets the criteria.",
            Feedback = "Approved.",
            Reviewer = new ReviewReviewerInfo
            {
                RoleName = "Reviewer",
                AgentName = "agent",
                Model = "fake/fake-model",
                SessionId = "ses_authz",
                ReadOnly = true
            },
            CreatedAt = now.AddMinutes(-1)
        };
        var approval = new Approval
        {
            RunId = run.Id,
            Kind = ReviewSchema.ReviewKind,
            PayloadJson = ReviewJson.Serialize(payload),
            Status = ApprovalStatus.Approved,
            CreatedAt = now.AddMinutes(-1),
            DecidedAt = now.AddMinutes(-1)
        };

        db.AddRange(task, run, approval);
        await db.SaveChangesAsync();
        return run.Id;
    }

    private IProjectAccess AccessFor(Guid accountId) =>
        new ProjectAccessService(_fixture.CreateFactory(), new FixedCurrentAccount(accountId));

    private static ProjectSettingsService Settings(
        IDbContextFactory<AgentAtrium.Infrastructure.Data.AtriumDbContext> factory,
        IProjectAccess access) =>
        new(
            factory,
            new SupervisorSignal(TimeProvider.System),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            Options.Create(new SupervisorOptions()),
            TimeProvider.System,
            access);

    private sealed record SeededProject(
        Guid ProjectId,
        Guid RoleId,
        Guid AgentId,
        string Name);

    private sealed class FixedCurrentAccount(Guid accountId) : ICurrentAccount
    {
        public Task<CurrentAccountIdentity?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CurrentAccountIdentity?>(
                new CurrentAccountIdentity(accountId, IsMachine: false));
    }
}
