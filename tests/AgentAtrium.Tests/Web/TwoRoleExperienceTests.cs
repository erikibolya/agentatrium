using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.RegularExpressions;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Security;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Api;
using AgentAtrium.Web.Components.Layout;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Components.Projects;
using AgentAtrium.Web.Components.Runs;
using AgentAtrium.Web.Infrastructure;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Independent acceptance fence for the two-role experience, the navigation contract and the
/// server-side security model. Every external entry point is the real HTTP host with a real
/// cookie session; component interactions run against the host's real services and PostgreSQL
/// rows, never an in-memory substitute for the persisted state.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class TwoRoleExperienceTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string AdminPassword = "Atrium-Bootstrap-Admin-9!";
    private const string MemberPassword = "Atrium-Member-User-8!";
    private const string ReaderPassword = "Atrium-Reader-User-7!";
    private const string OutsiderPassword = "Atrium-Outsider-User-6!";
    private const string AdminEmail = "ada.admin@example.test";
    private const string AdminName = "Ada Admin";
    private const string MemberEmail = "mia.member@example.test";
    private const string MemberName = "Mia Member";
    private const string ReaderEmail = "nora.reader@example.test";
    private const string ReaderName = "Nora Reader";
    private const string OutsiderEmail = "oscar.outsider@example.test";
    private const string OutsiderName = "Oscar Outsider";
    private const string LegacyProjectName = "Legacy seeded project";
    private const string CreatedProjectName = "Billing rewrite";

    private readonly PostgresFixture _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task BootstrapRegisterShareSwitchSubmitAndReview_TwoRoleFlowWithRealCookies()
    {
        using var factory = CreateHostFactory();
        using var adminClient = factory.CreateNoRedirectClient();
        Assert.Equal(HttpStatusCode.OK, (await adminClient.GetAsync("/login")).StatusCode);

        // Bootstrap ran once at startup while the account table was empty.
        var admin = await ReadAccountAsync(AdminEmail);
        Assert.Equal(AccountRole.Admin, admin.Role);
        Assert.True(admin.IsBootstrapAdmin);
        Assert.NotEqual(AdminPassword, admin.PasswordHash);
        Assert.DoesNotContain(AdminPassword, admin.PasswordHash, StringComparison.Ordinal);

        // Admin signs in through the real form and gets a real HttpOnly cookie.
        var adminLogin = await SignInAsync(adminClient, AdminEmail, AdminPassword);
        Assert.NotNull(AuthCookie(adminLogin));

        using var memberClient = factory.CreateNoRedirectClient();
        var member = await RegisterAsync(memberClient, MemberName, MemberEmail, MemberPassword);
        Assert.Equal(AccountRole.User, member.Role);
        Assert.False(member.IsBootstrapAdmin);
        Assert.NotEqual(MemberPassword, member.PasswordHash);
        Assert.DoesNotContain(MemberPassword, member.PasswordHash, StringComparison.Ordinal);

        using var readerClient = factory.CreateNoRedirectClient();
        var reader = await RegisterAsync(readerClient, ReaderName, ReaderEmail, ReaderPassword);
        Assert.Equal(AccountRole.User, reader.Role);

        using var outsiderClient = factory.CreateNoRedirectClient();
        var outsider = await RegisterAsync(outsiderClient, OutsiderName, OutsiderEmail, OutsiderPassword);
        Assert.Equal(AccountRole.User, outsider.Role);

        // Admin creates a project through the real NewProjectDialog component + ProjectService.
        var createdProjectId = await CreateProjectThroughDialogAsync(factory, admin);
        var createdProject = await ReadProjectAsync(createdProjectId);
        Assert.Equal(CreatedProjectName, createdProject.Name);
        Assert.Equal(admin.Id, createdProject.OwnerAccountId);
        await using (var db = _fixture.CreateDbContext())
        {
            var ownerMembership = await db.ProjectMemberships.AsNoTracking().SingleAsync(row =>
                row.ProjectId == createdProjectId && row.AccountId == admin.Id);
            Assert.True(ownerMembership.CanReview);
        }

        var legacyProject = await ReadProjectByNameAsync(LegacyProjectName);

        // Admin grants access over the real cookie-authenticated HTTP API.
        var grantMember = await adminClient.PostAsJsonAsync(
            $"/api/projects/{createdProjectId}/members/by-email",
            new ProjectMemberEmailRequest(MemberEmail, CanReview: true));
        Assert.Equal(HttpStatusCode.OK, grantMember.StatusCode);
        var memberGrant = await grantMember.Content.ReadFromJsonAsync<ProjectMemberResponse>();
        Assert.NotNull(memberGrant);
        Assert.Equal(member.Id, memberGrant!.AccountId);
        Assert.True(memberGrant.CanReview);

        var grantReader = await adminClient.PostAsJsonAsync(
            $"/api/projects/{createdProjectId}/members/by-email",
            new ProjectMemberEmailRequest(ReaderEmail, CanReview: false));
        Assert.Equal(HttpStatusCode.OK, grantReader.StatusCode);
        var readerGrant = await grantReader.Content.ReadFromJsonAsync<ProjectMemberResponse>();
        Assert.NotNull(readerGrant);
        Assert.Equal(reader.Id, readerGrant!.AccountId);
        Assert.False(readerGrant.CanReview);

        // A member sees only the projects they were granted, not the seeded legacy project.
        var memberBoard = await memberClient.GetStringAsync("/");
        Assert.Contains(CreatedProjectName, memberBoard);
        Assert.DoesNotContain(LegacyProjectName, memberBoard);
        Assert.Contains("data-testid=\"project-switcher\"", memberBoard);
        Assert.DoesNotContain("data-testid=\"nav-projects\"", memberBoard);
        Assert.DoesNotContain("data-testid=\"nav-workers\"", memberBoard);
        Assert.DoesNotContain("data-testid=\"nav-settings\"", memberBoard);

        // Share the legacy project as well so the live Home circuit starts on one project and the
        // User can switch to the newly shared project in place.
        var legacyGrant = await adminClient.PostAsJsonAsync(
            $"/api/projects/{legacyProject.Id}/members/by-email",
            new ProjectMemberEmailRequest(MemberEmail, CanReview: false));
        Assert.Equal(HttpStatusCode.OK, legacyGrant.StatusCode);

        var submitTitle = "Member submitted task";
        Guid submittedTaskId;
        await using (var home = await HostedHome.StartAsync(factory, member, "http://localhost/"))
        {
            Assert.Contains(LegacyProjectName, home.Html);
            Assert.DoesNotContain(CreatedProjectName, home.Html);

            // The header switcher is the same component wired to Home's in-place selection.
            var switcher = await home.RenderAsync<ProjectSwitcher>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["ProjectId"] = legacyProject.Id,
                    ["OnSelect"] = EventCallback.Factory.Create<Guid>(
                        this,
                        projectId => home.Page.SelectProjectByIdAsync(projectId))
                }));
            await home.InvokeAsync(async () =>
            {
                await switcher.Component.OpenAsync();
                await switcher.Component.RefreshUiAsync();
            });
            var switcherHtml = home.Renderer.GetHtml(switcher.ComponentId);
            Assert.Contains("data-testid=\"project-switcher\"", switcherHtml);
            Assert.Contains($"data-project-id=\"{legacyProject.Id}\"", switcherHtml);
            Assert.Contains($"data-project-id=\"{createdProjectId}\"", switcherHtml);

            // Switching in place keeps the live circuit: no NavigationManager navigation, only
            // history.replaceState with the addressable query, and the new board is loaded.
            await home.InvokeAsync(() => switcher.Component.ChooseAsync(
                new ProjectOption(createdProjectId, CreatedProjectName)));
            await BoundedWait.UntilAsync(
                () => home.Html.Contains(CreatedProjectName, StringComparison.Ordinal) &&
                      !home.Html.Contains(LegacyProjectName, StringComparison.Ordinal),
                "the board to switch to the selected project in place");
            Assert.Empty(home.Navigation.Navigations);
            Assert.Contains(
                home.Js.RuntimeCalls,
                call => call.Identifier == "history.replaceState" &&
                        call.Args is { Length: >= 3 } &&
                        call.Args[2]?.ToString() == $"/?project={createdProjectId}");

            // Submit through the real Submit task dialog nested inside Home.
            await home.InvokeAsync(() =>
            {
                home.Page.OpenSubmitTaskAsync();
                return Task.CompletedTask;
            });
            await BoundedWait.UntilAsync(
                () => home.Html.Contains("data-testid=\"submit-task-title\"", StringComparison.Ordinal),
                "the submit task form to load its roles");
            await home.ChangeAsync("submit-task-title", submitTitle);
            await home.ChangeAsync("submit-task-description", "Submitted by a project member through the board.");
            await home.ChangeAsync("submit-task-acceptance", "The task is persisted Ready and visible in the queued tab.");
            await home.ClickAsync("submit-task-send");
            await BoundedWait.UntilAsync(
                async () =>
                {
                    await using var check = _fixture.CreateDbContext();
                    return await check.TaskItems.AnyAsync(task =>
                        task.ProjectId == createdProjectId && task.Title == submitTitle);
                },
                "the submitted task to be persisted");
            await BoundedWait.UntilAsync(
                () => home.Html.Contains(submitTitle, StringComparison.Ordinal) &&
                      home.Html.Contains("data-testid=\"task-message\"", StringComparison.Ordinal),
                "the queued task to render on the board");

            await using var db = _fixture.CreateDbContext();
            var task = await db.TaskItems.AsNoTracking().SingleAsync(row =>
                row.ProjectId == createdProjectId && row.Title == submitTitle);
            submittedTaskId = task.Id;
            Assert.Equal(WorkItemStatus.Ready, task.Status);
            Assert.Equal(member.Id, task.CreatedByAccountId);
            Assert.Equal(member.Id, task.OwnerAccountId);
            Assert.Equal(createdProjectId, task.ProjectId);
        }

        // Reviewer-approved waiting work in the created project: one run for the CanReview member
        // to decide, one kept pending for the denied paths.
        using var repo = new ToyRepoFixture();
        var memberReview = await SeedWaitingReviewAsync(createdProject, repo, "Member can decide this review");
        var deniedReview = await SeedWaitingReviewAsync(createdProject, repo, "Denied review decision candidate");

        // The real cookie session sees CanDecide=true and decides through the rendered ReviewPanel.
        var reviewView = await memberClient.GetFromJsonAsync<ReviewResponse>(
            $"/api/runs/{memberReview.RunId}/review");
        Assert.NotNull(reviewView);
        Assert.True(reviewView!.CanDecide);

        await using (var reviewHost = RoleHost.Start(factory, member))
        {
            var detail = await reviewHost.RunWithContextAsync(async () =>
            {
                var runQuery = reviewHost.Provider.GetRequiredService<RunQueryService>();
                return await runQuery.GetAsync(memberReview.RunId);
            });
            Assert.NotNull(detail);
            Assert.True(detail!.CanDecide);
            var panel = await reviewHost.RenderAsync<ReviewPanel>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(ReviewPanel.Detail)] = detail,
                    [nameof(ReviewPanel.OnDecided)] = EventCallback.Empty
                }));
            var initial = reviewHost.Renderer.GetHtml(panel.ComponentId);
            Assert.Contains("data-can-decide=\"true\"", initial);
            Assert.Contains("data-testid=\"review-request-changes\"", initial);

            panel.Component.SetFeedback("Please add the missing regression test.");
            await reviewHost.InvokeClickAsync(panel.ComponentId, "review-request-changes");
            await BoundedWait.UntilAsync(
                async () =>
                {
                    await using var check = _fixture.CreateDbContext();
                    var task = await check.TaskItems.AsNoTracking().SingleAsync(row => row.Id == memberReview.TaskId);
                    return task.Status == WorkItemStatus.Ready &&
                           await check.Approvals.AnyAsync(row =>
                               row.RunId == memberReview.RunId && row.Kind == ReviewSchema.DecisionKind);
                },
                "the permitted member review decision to persist");

            await using var db = _fixture.CreateDbContext();
            var decision = await db.Approvals.AsNoTracking().SingleAsync(row =>
                row.RunId == memberReview.RunId && row.Kind == ReviewSchema.DecisionKind);
            var payload = ReviewJson.Deserialize<ReviewDecisionPayload>(decision.PayloadJson)!;
            Assert.Equal(ReviewDecisionKind.RequestChanges, payload.Decision);
            Assert.Equal(member.Id, payload.AccountId);
            Assert.Equal("Please add the missing regression test.", payload.Feedback);
        }

        var decidedView = await memberClient.GetFromJsonAsync<ReviewResponse>(
            $"/api/runs/{memberReview.RunId}/review");
        Assert.NotNull(decidedView);
        Assert.False(decidedView!.CanDecide);
        Assert.Equal("RequestChanges", decidedView.Decision!.Decision);
        Assert.Equal("Ready", decidedView.TaskStatus);

        // A member without CanReview reads the project and task, but gets no review controls and a
        // 403 from the decision endpoint. The HTML stays readable without leaking controls.
        Assert.Equal(
            HttpStatusCode.OK,
            (await readerClient.GetAsync(
                $"/api/projects/{createdProjectId}/tasks/{submittedTaskId}")).StatusCode);
        var readerReview = await readerClient.GetFromJsonAsync<ReviewResponse>(
            $"/api/runs/{deniedReview.RunId}/review");
        Assert.NotNull(readerReview);
        Assert.False(readerReview!.CanDecide);
        var readerDecision = await readerClient.PostAsJsonAsync(
            $"/api/runs/{deniedReview.RunId}/review/decision",
            new ReviewDecisionRequest("request-changes", "A reader may not decide."));
        Assert.Equal(HttpStatusCode.Forbidden, readerDecision.StatusCode);
        var readerRunPage = await readerClient.GetAsync($"/runs/{deniedReview.RunId}");
        Assert.NotEqual(HttpStatusCode.Redirect, readerRunPage.StatusCode);
        var readerHtml = await readerRunPage.Content.ReadAsStringAsync();
        Assert.Contains("data-testid=\"review-panel\"", readerHtml);
        Assert.Contains("data-can-decide=\"false\"", readerHtml);
        Assert.DoesNotContain("data-testid=\"review-request-changes\"", readerHtml);
        Assert.DoesNotContain("data-testid=\"review-approve\"", readerHtml);
        Assert.DoesNotContain("data-testid=\"review-reject\"", readerHtml);

        // The non-member gets 404 on every project/run surface and no data in the rendered pages.
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await outsiderClient.GetAsync(
                $"/api/projects/{createdProjectId}/tasks/{submittedTaskId}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await outsiderClient.PostAsJsonAsync(
                $"/api/projects/{createdProjectId}/tasks",
                new TaskSubmitRequest(
                    "Forged task",
                    "A non-member must not submit.",
                    "No row is created.",
                    await ReadRoleIdAsync(createdProjectId)))).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await outsiderClient.GetAsync($"/api/runs/{deniedReview.RunId}/review")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await outsiderClient.PostAsJsonAsync(
                $"/api/runs/{deniedReview.RunId}/review/decision",
                new ReviewDecisionRequest("request-changes", "A non-member may not decide."))).StatusCode);
        var outsiderRun = await outsiderClient.GetAsync($"/runs/{deniedReview.RunId}");
        var outsiderRunHtml = await outsiderRun.Content.ReadAsStringAsync();
        Assert.DoesNotContain(deniedReview.TaskTitle, outsiderRunHtml);
        Assert.DoesNotContain("data-testid=\"review-request-changes\"", outsiderRunHtml);
        var outsiderBoard = await outsiderClient.GetStringAsync($"/?project={createdProjectId}");
        Assert.DoesNotContain(createdProject.Name, outsiderBoard);
        Assert.DoesNotContain(deniedReview.TaskTitle, outsiderBoard);

        // The denial stands in the database: no decision was recorded for the pending review, and
        // the forged submission created no task.
        await using (var db = _fixture.CreateDbContext())
        {
            Assert.Equal(
                WorkItemStatus.Review,
                (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == deniedReview.TaskId)).Status);
            Assert.False(await db.Approvals.AnyAsync(row =>
                row.RunId == deniedReview.RunId && row.Kind == ReviewSchema.DecisionKind));
            Assert.False(await db.TaskItems.AnyAsync(task => task.Title == "Forged task"));
            Assert.False(await db.ProjectMemberships.AnyAsync(row =>
                row.ProjectId == createdProjectId && row.AccountId == outsider.Id));
        }
    }

    [Fact]
    public async Task NavigationAndAdminSurfaces_MatchTheContractForAdminAndUser()
    {
        using var factory = CreateHostFactory();
        using var adminClient = factory.CreateNoRedirectClient();
        Assert.Equal(HttpStatusCode.OK, (await adminClient.GetAsync("/login")).StatusCode);
        var admin = await ReadAccountAsync(AdminEmail);
        await SignInAsync(adminClient, AdminEmail, AdminPassword);

        using var userClient = factory.CreateNoRedirectClient();
        var user = await RegisterAsync(userClient, MemberName, MemberEmail, MemberPassword);
        var createdProjectId = await CreateProjectThroughDialogAsync(factory, admin);
        var createdProject = await ReadProjectAsync(createdProjectId);
        await GrantAsync(adminClient, createdProjectId, MemberEmail, canReview: true);

        // Main navigation for both roles: no Projects tab, no Workers/Settings/Admin in the
        // primary navigation, and the header switcher + account trigger are present.
        foreach (var html in new[]
                 {
                     await adminClient.GetStringAsync("/"),
                     await userClient.GetStringAsync("/")
                 })
        {
            Assert.Contains("data-testid=\"app-nav\"", html);
            Assert.Contains("data-testid=\"nav-board\"", html);
            Assert.Contains("data-testid=\"nav-office\"", html);
            Assert.Contains("data-testid=\"nav-designs\"", html);
            Assert.Contains("data-testid=\"nav-audits\"", html);
            Assert.Contains("data-testid=\"nav-metrics\"", html);
            Assert.DoesNotContain("data-testid=\"nav-runs\"", html);
            Assert.DoesNotContain("data-testid=\"nav-knowledge\"", html);
            Assert.DoesNotContain("data-testid=\"theme-toggle\"", html);
            Assert.DoesNotContain("data-testid=\"language-switcher\"", html);
            Assert.DoesNotContain("data-testid=\"app-github\"", html);
            Assert.Contains("data-testid=\"project-switcher\"", html);
            Assert.Contains("data-testid=\"app-account\"", html);
            Assert.DoesNotContain("data-testid=\"nav-projects\"", html);
            Assert.DoesNotContain("href=\"/projects\"", html);
            Assert.DoesNotContain("data-testid=\"nav-workers\"", html);
            Assert.DoesNotContain("href=\"/workers\"", html);
            Assert.DoesNotContain("data-testid=\"nav-settings\"", html);
            Assert.DoesNotContain("data-testid=\"nav-admin\"", html);
        }

        // The account menu exposes profile and sign-out to both roles; only Admin sees the
        // Administration entry, which is the sole route to Workers and instance settings.
        await using (var adminHost = RoleHost.Start(factory, admin))
        {
            var menu = await adminHost.RenderAsync<AccountMenu>(ParameterView.Empty);
            var menuHtml = adminHost.Renderer.GetHtml(menu.ComponentId);
            Assert.Contains("data-testid=\"app-account\"", menuHtml);
            await adminHost.InvokeAsync(async () =>
            {
                await menu.Component.OpenAsync();
                await menu.Component.RefreshUiAsync();
            });
            menuHtml = adminHost.Renderer.GetHtml(menu.ComponentId);
            Assert.Contains("data-testid=\"account-menu-profile\"", menuHtml);
            Assert.Contains("href=\"/account\"", menuHtml);
            Assert.Contains("data-testid=\"account-menu-admin\"", menuHtml);
            Assert.Contains("href=\"/admin/settings\"", menuHtml);
            Assert.Contains("data-testid=\"account-menu-signout\"", menuHtml);
            Assert.Contains("action=\"/auth/logout\"", menuHtml);
            Assert.DoesNotContain("data-testid=\"account-menu-workers\"", menuHtml);
        }

        await using (var userHost = RoleHost.Start(factory, user))
        {
            var menu = await userHost.RenderAsync<AccountMenu>(ParameterView.Empty);
            await userHost.InvokeAsync(async () =>
            {
                await menu.Component.OpenAsync();
                await menu.Component.RefreshUiAsync();
            });
            var menuHtml = userHost.Renderer.GetHtml(menu.ComponentId);
            Assert.Contains("data-testid=\"account-menu-profile\"", menuHtml);
            Assert.Contains("data-testid=\"account-menu-signout\"", menuHtml);
            Assert.DoesNotContain("data-testid=\"account-menu-admin\"", menuHtml);
            Assert.DoesNotContain("/admin/settings", menuHtml);
        }

        // Switcher contract through the real directory: Admin gets New project + project settings
        // and can open the dialog; a User gets only permitted projects and no admin affordances.
        await using (var adminHost = RoleHost.Start(factory, admin))
        {
            var switcher = await adminHost.RenderAsync<ProjectSwitcher>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["ProjectId"] = createdProjectId
                }));
            await adminHost.InvokeAsync(async () =>
            {
                await switcher.Component.OpenAsync();
                await switcher.Component.RefreshUiAsync();
            });
            var html = adminHost.Renderer.GetHtml(switcher.ComponentId);
            Assert.Contains($"data-project-id=\"{createdProjectId}\"", html);
            Assert.Contains("data-testid=\"project-switcher-new\"", html);
            Assert.Contains("data-testid=\"project-switcher-settings\"", html);
            await adminHost.InvokeAsync(() => switcher.Component.OpenNewProjectAsync());
            html = adminHost.Renderer.GetHtml(switcher.ComponentId);
            Assert.Contains("data-testid=\"new-project-dialog\"", html);
            Assert.Contains("data-testid=\"new-project-name\"", html);
        }

        await using (var userHost = RoleHost.Start(factory, user))
        {
            var switcher = await userHost.RenderAsync<ProjectSwitcher>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["ProjectId"] = createdProjectId
                }));
            await userHost.InvokeAsync(async () =>
            {
                await switcher.Component.OpenAsync();
                await switcher.Component.RefreshUiAsync();
            });
            var html = userHost.Renderer.GetHtml(switcher.ComponentId);
            Assert.Contains($"data-project-id=\"{createdProjectId}\"", html);
            Assert.DoesNotContain(LegacyProjectName, html);
            Assert.DoesNotContain("data-testid=\"project-switcher-new\"", html);
            Assert.DoesNotContain("data-testid=\"project-switcher-settings\"", html);

            await userHost.InvokeAsync(() => switcher.Component.OpenNewProjectAsync());
            Assert.False(switcher.Component.NewProjectOpen);
            Assert.DoesNotContain("data-testid=\"new-project-dialog\"", userHost.Renderer.GetHtml(switcher.ComponentId));
        }

        // Project switcher preserves page, route parameters and query string on non-Home pages.
        await using (var userHost = RoleHost.Start(factory, user, "http://localhost/runs?tab=queued&project=" + createdProjectId + "#timeline"))
        {
            var switcher = await userHost.RenderAsync<ProjectSwitcher>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["ProjectId"] = createdProjectId
                }));
            var legacy = await ReadProjectByNameAsync(LegacyProjectName);
            await userHost.InvokeAsync(() => switcher.Component.ChooseAsync(
                new ProjectOption(legacy.Id, legacy.Name)));
            Assert.Equal($"/runs?tab=queued&project={legacy.Id}#timeline", Assert.Single(userHost.Navigation.Navigations));
        }

        // Workers live only under Administration, and Settings/Workers/Administration are denied to
        // a User on the server with no instance data.
        var adminSettings = await adminClient.GetAsync("/admin/settings");
        Assert.Equal(HttpStatusCode.OK, adminSettings.StatusCode);
        var adminSettingsHtml = await adminSettings.Content.ReadAsStringAsync();
        Assert.Contains("data-testid=\"admin-settings-page\"", adminSettingsHtml);
        Assert.Contains("data-testid=\"workers-panel\"", adminSettingsHtml);

        foreach (var route in new[] { "/admin/settings", "/administration", "/workers", "/settings", $"/settings/{createdProjectId}" })
        {
            var denied = await userClient.GetAsync(route);
            Assert.True(denied.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Forbidden);
            var body = await denied.Content.ReadAsStringAsync();
            Assert.DoesNotContain("Worker registry", body);
            Assert.DoesNotContain("Atrium settings", body);
            Assert.DoesNotContain(createdProject.Name, body);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await userClient.GetAsync("/api/workers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await userClient.GetAsync("/api/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await userClient.GetAsync($"/api/projects/{createdProjectId}/members")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await adminClient.GetAsync("/api/workers")).StatusCode);
    }

    [Fact]
    public async Task SecurityModel_BlocksAnonymousForgedLastAdminSecretsAndCsrf_OnTheRealHost()
    {
        var logs = new CapturingLoggerProvider();
        using var factory = new AtriumWebFactory(
            _fixture.ConnectionString,
            BootstrapSettings(),
            services => services.AddSingleton<ILoggerProvider>(logs));
        using var adminClient = factory.CreateNoRedirectClient();
        Assert.Equal(HttpStatusCode.OK, (await adminClient.GetAsync("/login")).StatusCode);
        var admin = await ReadAccountAsync(AdminEmail);
        var adminLogin = await SignInAsync(adminClient, AdminEmail, AdminPassword);
        var adminCookie = AuthCookie(adminLogin);
        Assert.NotNull(adminCookie);

        using var userClient = factory.CreateNoRedirectClient();
        var user = await RegisterAsync(userClient, MemberName, MemberEmail, MemberPassword);

        using var outsiderClient = factory.CreateNoRedirectClient();
        var outsiderAccount = await RegisterAsync(outsiderClient, OutsiderName, OutsiderEmail, OutsiderPassword);
        Assert.Equal(AccountRole.User, outsiderAccount.Role);

        var createdProjectId = await CreateProjectThroughDialogAsync(factory, admin);
        await GrantAsync(adminClient, createdProjectId, MemberEmail, canReview: false);
        var hiddenProject = await SeedProjectAsync("Hidden project " + Guid.NewGuid().ToString("N"));
        var hiddenTask = await SeedTaskAsync(hiddenProject.Id, "Hidden task");
        var hiddenRun = await SeedMinimalRunAsync(hiddenProject.Id, hiddenTask.Id);

        // Anonymous callers are blocked by the cookie gate: pages redirect, APIs return 401.
        using var anonymous = factory.CreateNoRedirectClient();
        var anonymousPage = await anonymous.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, anonymousPage.StatusCode);
        Assert.StartsWith("/login?returnUrl=", anonymousPage.Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/api/projects/{createdProjectId}/members")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(
            $"/api/projects/{createdProjectId}/tasks",
            new TaskSubmitRequest("Anon", "No cookie.", "No row.", null))).StatusCode);

        // Forged project/run ids never confirm existence: the regular member receives 404.
        Assert.Equal(HttpStatusCode.NotFound, (await userClient.GetAsync($"/api/loop/{hiddenProject.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await userClient.GetAsync($"/api/projects/{hiddenProject.Id}/tasks/{hiddenTask.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await userClient.PostAsJsonAsync(
            $"/api/projects/{hiddenProject.Id}/tasks",
            new TaskSubmitRequest("Forged", "No access.", "No row.", await ReadRoleIdAsync(createdProjectId)))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await userClient.GetAsync($"/api/runs/{hiddenRun.RunId}/review")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await userClient.PostAsJsonAsync(
            $"/api/runs/{hiddenRun.RunId}/review/decision",
            new ReviewDecisionRequest("request-changes", "Forged run."))).StatusCode);

        // The last active administrator cannot be demoted or deactivated through HTTP.
        var lastDemote = await adminClient.PostAsJsonAsync(
            $"/api/admin/users/{admin.Id}/role",
            new AdminUserRoleRequest("User"));
        Assert.Equal(HttpStatusCode.Conflict, lastDemote.StatusCode);
        var lastDemoteBody = await lastDemote.Content.ReadFromJsonAsync<ProjectAccessErrorResponse>();
        Assert.Equal("last_admin", lastDemoteBody!.Error);
        var lastDeactivate = await adminClient.PostAsJsonAsync(
            $"/api/admin/users/{admin.Id}/active",
            new AdminUserActiveRequest(false));
        Assert.Equal(HttpStatusCode.Conflict, lastDeactivate.StatusCode);
        await using (var db = _fixture.CreateDbContext())
        {
            var stored = await db.Accounts.AsNoTracking().SingleAsync(row => row.Id == admin.Id);
            Assert.Equal(AccountRole.Admin, stored.Role);
            Assert.Null(stored.DeactivatedAt);
        }

        // CSRF: cross-origin cookie API writes are refused before the handler and change nothing;
        // a missing antiforgery token on the auth forms creates no account and sets no cookie.
        using (var crossOrigin = new HttpRequestMessage(HttpMethod.Post,
                   $"/api/projects/{createdProjectId}/members/by-email")
               {
                   Content = JsonContent.Create(new ProjectMemberEmailRequest(OutsiderEmail, CanReview: true))
               })
        {
            crossOrigin.Headers.Add("Origin", "https://evil.example");
            crossOrigin.Headers.Add("Sec-Fetch-Site", "same-site");
            var refused = await adminClient.SendAsync(crossOrigin);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            var refusedBody = await refused.Content.ReadFromJsonAsync<AtriumApiCsrfError>();
            Assert.Equal(AtriumApiCsrfGuard.ErrorCode, refusedBody!.Error);
            Assert.DoesNotContain("evil.example", await refused.Content.ReadAsStringAsync());
        }

        using (var crossSiteReview = new HttpRequestMessage(HttpMethod.Post,
                   $"/api/runs/{hiddenRun.RunId}/review/decision")
               {
                   Content = JsonContent.Create(new ReviewDecisionRequest("request-changes", "cross-site"))
               })
        {
            crossSiteReview.Headers.Add("Sec-Fetch-Site", "cross-site");
            var refused = await adminClient.SendAsync(crossSiteReview);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        var outsider = await ReadAccountAsync(OutsiderEmail);
        await using (var db = _fixture.CreateDbContext())
        {
            Assert.False(await db.ProjectMemberships.AnyAsync(row =>
                row.ProjectId == createdProjectId && row.AccountId == outsider.Id));
            Assert.Equal(1, await db.ProjectMemberships.CountAsync(row =>
                row.ProjectId == createdProjectId && row.AccountId == user.Id));
        }

        // A same-origin browser write is accepted.
        using (var sameOrigin = new HttpRequestMessage(HttpMethod.Post,
                   $"/api/projects/{createdProjectId}/members/by-email")
               {
                   Content = JsonContent.Create(new ProjectMemberEmailRequest(OutsiderEmail, CanReview: true))
               })
        {
            sameOrigin.Headers.Add("Origin", adminClient.BaseAddress!.GetLeftPart(UriPartial.Authority));
            sameOrigin.Headers.Add("Sec-Fetch-Site", "same-origin");
            var accepted = await adminClient.SendAsync(sameOrigin);
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        }

        using (var noToken = factory.CreateNoRedirectClient())
        {
            var missingToken = await noToken.PostAsync(
                "/auth/register",
                AuthFormHelpers.Form(
                    token: null,
                    ("displayName", "No Token"),
                    ("email", "no-token@example.test"),
                    ("password", MemberPassword),
                    ("confirmPassword", MemberPassword)));
            Assert.Equal(HttpStatusCode.Redirect, missingToken.StatusCode);
            Assert.StartsWith("/register?error=antiforgery", missingToken.Headers.Location!.ToString());
            Assert.Null(AuthCookie(missingToken));
        }

        await using (var db = _fixture.CreateDbContext())
        {
            Assert.False(await db.Accounts.AnyAsync(row => row.NormalizedEmail == "no-token@example.test"));
        }

        // Passwords, hashes, security stamps, cookie values and antiforgery tokens are absent from
        // every HTML/JSON surface and from the captured application logs.
        var userStored = await ReadAccountAsync(MemberEmail);
        var adminStored = await ReadAccountAsync(AdminEmail);
        var secrets = new[]
        {
            AdminPassword,
            MemberPassword,
            ReaderPassword,
            OutsiderPassword,
            userStored.PasswordHash,
            adminStored.PasswordHash,
            userStored.SecurityStamp,
            adminStored.SecurityStamp,
            adminCookie!,
            "atrium.auth="
        };

        var surfaces = new List<string>
        {
            await userClient.GetStringAsync("/"),
            await userClient.GetStringAsync("/account"),
            await adminClient.GetStringAsync("/admin/settings"),
            await adminClient.GetStringAsync("/admin/users"),
            await adminClient.GetStringAsync("/api/admin/users"),
            await adminClient.GetStringAsync($"/api/projects/{createdProjectId}/members"),
            await adminClient.GetStringAsync("/api/accounts")
        };

        // When the org has a run review HTML surface, include it too.
        surfaces.Add(await adminClient.GetStringAsync($"/runs/{hiddenRun.RunId}").ContinueWith(task =>
            task.Status == TaskStatus.RanToCompletion ? task.Result : string.Empty));

        foreach (var surface in surfaces)
        {
            foreach (var secret in secrets)
            {
                Assert.DoesNotContain(secret, surface, StringComparison.Ordinal);
            }
        }

        var logText = string.Join("\n", logs.Messages);
        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(secret, logText, StringComparison.Ordinal);
        }
    }

    private async Task<Guid> CreateProjectThroughDialogAsync(AtriumWebFactory factory, Account admin)
    {
        await using var host = RoleHost.Start(factory, admin);
        Guid? created = null;
        var onCreated = EventCallback.Factory.Create<Guid>(
            this,
            projectId =>
            {
                created = projectId;
                return Task.CompletedTask;
            });
        var dialog = await host.RenderAsync<NewProjectDialog>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(NewProjectDialog.Open)] = true,
                [nameof(NewProjectDialog.OnCreated)] = onCreated
            }));
        var html = host.Renderer.GetHtml(dialog.ComponentId);
        Assert.Contains("data-testid=\"new-project-dialog\"", html);
        Assert.Contains("data-testid=\"new-project-name\"", html);

        dialog.Component.Input.Name = CreatedProjectName;
        dialog.Component.Input.RepoPath = Path.Combine(Path.GetTempPath(), "atrium-two-role", Guid.NewGuid().ToString("N"));
        dialog.Component.Input.DefaultBranch = "dev";
        dialog.Component.Input.VerifyCommand = "dotnet build AgentAtrium.slnx";
        await host.InvokeAsync(() => dialog.Component.CreateAsync());
        Assert.NotNull(created);
        return created!.Value;
    }

    private async Task<WaitingReview> SeedWaitingReviewAsync(Project project, ToyRepoFixture repo, string title)
    {
        var now = DateTimeOffset.UtcNow;
        Guid taskId;
        Guid agentId;
        Guid roleId;
        await using (var db = _fixture.CreateDbContext())
        {
            var tracked = await db.Projects.SingleAsync(row => row.Id == project.Id);
            tracked.RepoPath = repo.Path;
            tracked.DefaultBranch = ToyRepoFixture.BaseBranch;
            tracked.VerifyCommand = repo.WorktreeVerifyCommandLine;

            var agents = await db.Agents.AsNoTracking()
                .Include(row => row.Role)
                .Where(row => row.ProjectId == project.Id)
                .ToListAsync();
            var programmerAgent = agents.First(agent => agent.Role.Name.Equals("Programmer", StringComparison.OrdinalIgnoreCase));
            agentId = programmerAgent.Id;
            roleId = programmerAgent.RoleId;

            var task = new TaskItem
            {
                ProjectId = project.Id,
                RoleId = roleId,
                Title = title,
                Description = "A waiting review for the two-role acceptance flow.",
                AcceptanceCriteria = "The permitted member can decide; a non-member and a reader cannot.",
                Status = WorkItemStatus.Review,
                Priority = 1,
                Attempts = 1,
                AgentAttempts = 1,
                MaxAttempts = 3,
                CreatedAt = now.AddMinutes(-5),
                AvailableAt = now.AddMinutes(-5),
                StartedAt = now.AddMinutes(-5)
            };
            db.TaskItems.Add(task);
            await db.SaveChangesAsync();
            taskId = task.Id;
        }

        TaskItem taskRow;
        await using (var db = _fixture.CreateDbContext())
        {
            project = await db.Projects.AsNoTracking().SingleAsync(row => row.Id == project.Id);
            taskRow = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == taskId);
        }

        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var ensured = await worktrees.EnsureWithResultAsync(project, taskRow);
        var handle = ensured.Handle;
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "reviewed-change.txt"), "the reviewed change\n");
        await File.WriteAllTextAsync(Path.Combine(handle.Path, "verified.marker"), "verified\n");
        var commitSha = await worktrees.CommitAllAsync(handle, "feat: reviewed change");
        var diffStat = await worktrees.DiffStatAgainstBaseAsync(handle);

        await using (var db = _fixture.CreateDbContext())
        {
            var run = new Run
            {
                TaskId = taskId,
                AgentInstanceId = agentId,
                OpenCodeSessionId = "ses_two_role_" + taskId.ToString("N")[..8],
                Status = RunStatus.Succeeded,
                Attempt = 1,
                WorktreePath = handle.Path,
                BranchName = handle.Branch,
                CommitSha = commitSha,
                DiffStat = diffStat,
                VerifyCommand = project.VerifyCommand,
                VerifyExitCode = 0,
                VerifyStdout = "verified\n",
                VerifyStderr = string.Empty,
                VerifyDurationMs = 12,
                StartedAt = now.AddMinutes(-2),
                EndedAt = now.AddMinutes(-1),
                CostUsd = 0.01m,
                Tokens = 100,
                Summary = "A reviewed change was committed."
            };
            var payload = new ReviewApprovalPayload
            {
                TaskId = taskId,
                RunId = run.Id,
                Attempt = 1,
                Verdict = ReviewVerdict.Approve,
                Summary = "The change meets the criteria.",
                Findings =
                [
                    new ReviewFinding("reviewed-change.txt", 1, ReviewFindingSeverity.Nit, "Looks good.")
                ],
                Feedback = "Approved with a note.",
                Reviewer = new ReviewReviewerInfo
                {
                    RoleName = "Reviewer",
                    AgentName = "reviewer",
                    Model = "fake/fake-model",
                    SessionId = "ses_two_role_review_" + taskId.ToString("N")[..8],
                    Directory = handle.Path,
                    ReadOnly = true
                },
                CommitSha = commitSha,
                BranchName = handle.Branch,
                WorktreePath = handle.Path,
                DiffStat = diffStat,
                Verify = new ReviewVerifyEvidence(project.VerifyCommand, 0, 12, "verified\n", string.Empty),
                CreatedAt = now.AddMinutes(-1),
                CostUsd = 0.01m,
                Tokens = 200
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
            db.Runs.Add(run);
            db.Approvals.Add(approval);
            await db.SaveChangesAsync();
            return new WaitingReview(run.Id, taskId, title);
        }
    }

    private AtriumWebFactory CreateHostFactory() =>
        new(
            _fixture.ConnectionString,
            BootstrapSettings(),
            services =>
            {
                // Component rendering outside a live Blazor circuit resolves cascading auth state
                // through the host scope. Use the request/role principal instead of the circuit-
                // only provider while keeping every other service and authorization check real.
                services.RemoveAll<AuthenticationStateProvider>();
                services.AddScoped<AuthenticationStateProvider, TestAuthenticationStateProvider>();
            });

    private Dictionary<string, string?> BootstrapSettings() => new()
    {
        ["AgentAtrium:Seed:ProjectName"] = LegacyProjectName,
        ["AgentAtrium:Seed:RepoPath"] = Path.Combine(Path.GetTempPath(), "atrium-two-role", "legacy-seeded"),
        ["AgentAtrium:Seed:DefaultBranch"] = "dev",
        ["AgentAtrium:Security:BootstrapAdmin:Enabled"] = "true",
        ["AgentAtrium:Security:BootstrapAdmin:Email"] = AdminEmail,
        ["AgentAtrium:Security:BootstrapAdmin:DisplayName"] = AdminName,
        ["AgentAtrium:Security:BootstrapAdmin:Password"] = AdminPassword
    };

    private async Task<HttpResponseMessage> SignInAsync(HttpClient client, string email, string password)
    {
        var token = await AuthFormHelpers.GetTokenAsync(client, "/login");
        var response = await client.PostAsync(
            "/auth/login",
            AuthFormHelpers.Form(
                token,
                ("email", email),
                ("password", password),
                ("rememberMe", "true")));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location!.ToString());
        return response;
    }

    private async Task<Account> RegisterAsync(
        HttpClient client,
        string displayName,
        string email,
        string password)
    {
        var token = await AuthFormHelpers.GetTokenAsync(client, "/register");
        var response = await client.PostAsync(
            "/auth/register",
            AuthFormHelpers.Form(
                token,
                ("displayName", displayName),
                ("email", email),
                ("password", password),
                ("confirmPassword", password),
                ("returnUrl", "/")));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location!.ToString());
        Assert.NotNull(AuthCookie(response));
        return await ReadAccountAsync(email);
    }

    private async Task GrantAsync(HttpClient adminClient, Guid projectId, string email, bool canReview)
    {
        var response = await adminClient.PostAsJsonAsync(
            $"/api/projects/{projectId}/members/by-email",
            new ProjectMemberEmailRequest(email, canReview));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<Account> ReadAccountAsync(string email)
    {
        var normalized = email.Trim().ToLowerInvariant();
        await using var db = _fixture.CreateDbContext();
        return await db.Accounts.AsNoTracking().SingleAsync(row => row.NormalizedEmail == normalized);
    }

    private async Task<Project> ReadProjectAsync(Guid projectId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Projects.AsNoTracking().SingleAsync(row => row.Id == projectId);
    }

    private async Task<Project> ReadProjectByNameAsync(string name)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Projects.AsNoTracking().SingleAsync(row => row.Name == name);
    }

    private async Task<Guid> ReadRoleIdAsync(Guid projectId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Agents.AsNoTracking()
            .Where(row => row.ProjectId == projectId)
            .Select(row => row.RoleId)
            .FirstAsync();
    }

    private async Task<Project> SeedProjectAsync(string name)
    {
        await using var db = _fixture.CreateDbContext();
        var project = new Project
        {
            Name = name,
            RepoPath = Path.Combine(Path.GetTempPath(), "atrium-security", Guid.NewGuid().ToString("N")),
            DefaultBranch = "dev",
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project;
    }

    private async Task<TaskItem> SeedTaskAsync(Guid projectId, string title)
    {
        await using var db = _fixture.CreateDbContext();
        var task = new TaskItem
        {
            ProjectId = projectId,
            Title = title,
            Description = "Hidden task.",
            AcceptanceCriteria = "Hidden.",
            Status = WorkItemStatus.Ready,
            CreatedAt = DateTimeOffset.UtcNow,
            AvailableAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        db.TaskItems.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private async Task<WaitingReview> SeedMinimalRunAsync(Guid projectId, Guid taskId)
    {
        await using var db = _fixture.CreateDbContext();
        var role = new Role
        {
            Name = "hidden-role-" + Guid.NewGuid().ToString("N"),
            AgentName = "agent",
            Model = "fake/fake-model",
            SystemPrompt = "Hidden.",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            ProjectId = projectId,
            Role = role,
            DisplayName = "Hidden Agent",
            Initials = "HA",
            Color = "#ffffff",
            DeskIndex = 0
        };
        db.Roles.Add(role);
        db.Agents.Add(agent);
        await db.SaveChangesAsync();
        var task = await db.TaskItems.SingleAsync(row => row.Id == taskId);
        task.RoleId = role.Id;
        task.Status = WorkItemStatus.Review;
        var run = new Run
        {
            TaskId = taskId,
            AgentInstanceId = agent.Id,
            Status = RunStatus.Succeeded,
            Attempt = 1,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
            EndedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            Summary = "Hidden run."
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();
        return new WaitingReview(run.Id, taskId, task.Title);
    }

    private static string? AuthCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            return null;
        }

        return values.FirstOrDefault(value =>
            value.StartsWith("atrium.auth=", StringComparison.OrdinalIgnoreCase));
    }

    private sealed record WaitingReview(Guid RunId, Guid TaskId, string TaskTitle);

    private static ClaimsPrincipal PrincipalFor(Account account) => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.NameIdentifier, account.Id.ToString()),
        new Claim(ClaimTypes.Name, account.DisplayName),
        new Claim(ClaimTypes.Email, account.Email),
        new Claim(ClaimTypes.Role, account.Role.ToString()),
        new Claim(AtriumClaimTypes.DisplayName, account.DisplayName),
        new Claim(AtriumClaimTypes.SecurityStamp, account.SecurityStamp),
        new Claim(AtriumClaimTypes.BootstrapAdmin, account.IsBootstrapAdmin ? "true" : "false")
    ], CookieAuthenticationDefaults.AuthenticationScheme));

    private sealed class FixedAuthenticationStateProvider(ClaimsPrincipal principal) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(principal));
    }

    private static class RoleContext
    {
        public static readonly AsyncLocal<ClaimsPrincipal?> Principal = new();
    }

    private sealed class TestAuthenticationStateProvider(IHttpContextAccessor accessor) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            var user = RoleContext.Principal.Value;
            if (user?.Identity?.IsAuthenticated != true)
            {
                user = accessor.HttpContext?.User;
            }

            if (user?.Identity?.IsAuthenticated != true)
            {
                user = new ClaimsPrincipal(new ClaimsIdentity());
            }

            return Task.FromResult(new AuthenticationState(user));
        }
    }

    private sealed class OfflineOpenCodeClient : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(false, null, "offline in the two-role test host"));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>([]);

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            Task.FromException<OpenCodeSessionTranscript>(new OpenCodeSessionNotFoundException(sessionId));
    }

    private sealed class OverlayServiceProvider(
        IServiceProvider inner,
        IReadOnlyDictionary<Type, object?> overrides) : IServiceProvider, IServiceProviderIsService
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IServiceProvider))
            {
                return this;
            }

            return overrides.TryGetValue(serviceType, out var value) ? value : inner.GetService(serviceType);
        }

        public bool IsService(Type serviceType) =>
            serviceType == typeof(IServiceProvider) ||
            overrides.ContainsKey(serviceType) ||
            (inner.GetService(typeof(IServiceProviderIsService)) is IServiceProviderIsService isService &&
             isService.IsService(serviceType));
    }

    private sealed class RoleHost : IAsyncDisposable
    {
        private readonly IServiceScope _scope;
        private readonly IHttpContextAccessor _accessor;
        private readonly HttpContext _httpContext;
        private readonly ClaimsPrincipal _principal;

        private RoleHost(
            IServiceScope scope,
            OverlayServiceProvider provider,
            ComponentTestRenderer renderer,
            FakeJSRuntime js,
            StubNavigationManager navigation,
            IHttpContextAccessor accessor,
            HttpContext httpContext,
            ClaimsPrincipal principal)
        {
            _scope = scope;
            Provider = provider;
            Renderer = renderer;
            Js = js;
            Navigation = navigation;
            _accessor = accessor;
            _httpContext = httpContext;
            _principal = principal;
        }

        public IServiceProvider Provider { get; }
        public ComponentTestRenderer Renderer { get; }
        public FakeJSRuntime Js { get; }
        public StubNavigationManager Navigation { get; }

        public static RoleHost Start(AtriumWebFactory factory, Account account, string? uri = null)
        {
            var scope = factory.Services.CreateScope();
            var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
            var principal = PrincipalFor(account);
            var httpContext = new DefaultHttpContext
            {
                User = principal,
                RequestServices = scope.ServiceProvider
            };
            accessor.HttpContext = httpContext;
            RoleContext.Principal.Value = principal;
            var js = new FakeJSRuntime();
            var navigation = new StubNavigationManager(uri);
            var overrides = new Dictionary<Type, object?>
            {
                [typeof(IJSRuntime)] = js,
                [typeof(NavigationManager)] = navigation,
                [typeof(AuthenticationStateProvider)] = new FixedAuthenticationStateProvider(principal),
                [typeof(IOpenCodeClient)] = new OfflineOpenCodeClient()
            };
            var provider = new OverlayServiceProvider(scope.ServiceProvider, overrides);
            var renderer = new ComponentTestRenderer(provider);
            return new RoleHost(scope, provider, renderer, js, navigation, accessor, httpContext, principal);
        }

        public Task<RenderedComponent<T>> RenderAsync<T>(ParameterView parameters)
            where T : IComponent =>
            Renderer.Dispatcher.InvokeAsync(async () =>
            {
                SetContext();
                return await Renderer.RenderAsync<T>(parameters);
            });

        public Task<T> RunWithContextAsync<T>(Func<Task<T>> action) =>
            Renderer.Dispatcher.InvokeAsync(async () =>
            {
                SetContext();
                return await action();
            });

        public void SetContext()
        {
            _accessor.HttpContext = _httpContext;
            RoleContext.Principal.Value = _principal;
        }

        public Task InvokeAsync(Func<Task> action) =>
            Renderer.Dispatcher.InvokeAsync(async () =>
            {
                SetContext();
                await action();
            });

        public Task InvokeClickAsync(int componentId, string testId) =>
            Renderer.Dispatcher.InvokeAsync(async () =>
            {
                SetContext();
                await Renderer.DispatchEventAsync(
                    componentId,
                    "data-testid",
                    testId,
                    "onclick",
                    new MouseEventArgs());
            });

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeAsync();
            _scope.Dispose();
            RoleContext.Principal.Value = null;
            _accessor.HttpContext = null;
        }
    }

    private sealed class HostedHome : IAsyncDisposable
    {
        private readonly RoleHost _host;
        private readonly RenderedComponent<Home> _home;
        private readonly ParameterView _parameters;

        private HostedHome(RoleHost host, RenderedComponent<Home> home, ParameterView parameters)
        {
            _host = host;
            _home = home;
            _parameters = parameters;
        }

        public Home Page => _home.Component;
        public int HomeId => _home.ComponentId;
        public ComponentTestRenderer Renderer => _host.Renderer;
        public FakeJSRuntime Js => _host.Js;
        public StubNavigationManager Navigation => _host.Navigation;
        public string Html => Renderer.GetHtml(HomeId);

        public static async Task<HostedHome> StartAsync(AtriumWebFactory factory, Account account, string uri)
        {
            var host = RoleHost.Start(factory, account, uri);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["RefreshInterval"] = TimeSpan.Zero
            });
            var home = await host.RenderAsync<Home>(parameters);
            return new HostedHome(host, home, parameters);
        }

        public Task<RenderedComponent<T>> RenderAsync<T>(ParameterView parameters)
            where T : IComponent => _host.RenderAsync<T>(parameters);

        public Task InvokeAsync(Func<Task> action) =>
            Renderer.Dispatcher.InvokeAsync(async () =>
            {
                _host.SetContext();
                await action();
                await Page.SetParametersAsync(_parameters);
            });

        public Task ChangeAsync(string testId, string value) =>
            Renderer.Dispatcher.InvokeAsync(async () =>
            {
                _host.SetContext();
                await Renderer.DispatchEventAsync(
                    HomeId,
                    "data-testid",
                    testId,
                    "onchange",
                    new ChangeEventArgs { Value = value });
            });

        public Task ClickAsync(string testId) =>
            Renderer.Dispatcher.InvokeAsync(async () =>
            {
                _host.SetContext();
                await Renderer.DispatchEventAsync(
                    HomeId,
                    "data-testid",
                    testId,
                    "onclick",
                    new MouseEventArgs());
                await Page.SetParametersAsync(_parameters);
            });

        public async ValueTask DisposeAsync() => await _host.DisposeAsync();
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(CapturingLoggerProvider provider, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                provider.Messages.Enqueue(
                    $"{logLevel}:{category}:{formatter(state, exception)}" +
                    (exception is null ? string.Empty : " " + exception));
            }
        }
    }
}
