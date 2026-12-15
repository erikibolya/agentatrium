using System.Security.Claims;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Security;
using AgentAtrium.Web.Components.Layout;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The top-right account menu is the single entry to the profile and, for administrators, the
/// instance-wide Atrium settings. It shows the signed-in identity, closes on Escape or backdrop
/// and returns focus to its trigger.
/// </summary>
public sealed class AccountMenuTests
{
    [Fact]
    public async Task UserMenu_SeesProfileAndSignOut_ButNotAdministration()
    {
        var js = new FakeJSRuntime();
        var services = CreateServices(js, isAdmin: false);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await renderer.RenderAsync<AccountMenu>(ParameterView.Empty);

        var closed = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-testid=\"account-menu-root\"", closed);
        Assert.Contains("data-testid=\"app-account\"", closed);
        Assert.Contains("data-testid=\"app-account-name\"", closed);
        Assert.Contains(">Una User</span>", closed);
        Assert.Contains("aria-haspopup=\"dialog\"", closed);
        Assert.Contains("aria-controls=\"account-menu-popover\"", closed);
        Assert.DoesNotContain("data-testid=\"account-menu-popover\"", closed);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            component.ComponentId,
            "data-testid",
            "app-account",
            "onclick",
            new MouseEventArgs()));

        var html = renderer.GetHtml(component.ComponentId);
        Assert.True(component.Component.IsOpen);
        Assert.False(component.Component.IsAdmin);
        Assert.Contains("aria-expanded=\"true\"", html);
        Assert.Contains("data-testid=\"account-menu-popover\"", html);
        Assert.Contains("data-testid=\"account-menu-identity\"", html);
        Assert.Contains("Una User", html);
        Assert.Contains("una@example.test", html);
        Assert.Contains("data-testid=\"account-menu-role\"", html);
        Assert.Contains(">User</p>", html);
        Assert.Contains("data-testid=\"account-menu-profile\"", html);
        Assert.Contains("href=\"/account\"", html);
        Assert.Contains("data-testid=\"account-menu-runs\"", html);
        Assert.Contains("href=\"/runs\"", html);
        Assert.Contains(">Runs</a>", html);
        Assert.Contains("data-testid=\"account-menu-knowledge\"", html);
        Assert.Contains("href=\"/knowledge\"", html);
        Assert.Contains(">Knowledge</a>", html);
        Assert.Contains("data-testid=\"account-menu-signout\"", html);
        Assert.Contains("action=\"/auth/logout\"", html);
        Assert.DoesNotContain("data-testid=\"account-menu-admin\"", html);
        Assert.DoesNotContain("/admin/settings", html);
        Assert.DoesNotContain("Administration", html);
    }

    [Fact]
    public async Task AdminMenu_SeesIdentityAndAdministrationEntry_WithResponsiveNarrowMarkup()
    {
        var js = new FakeJSRuntime();
        var services = CreateServices(js, isAdmin: true, admin: true);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await renderer.RenderAsync<AccountMenu>(ParameterView.Empty);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            component.ComponentId,
            "data-testid",
            "app-account",
            "onclick",
            new MouseEventArgs()));

        var html = renderer.GetHtml(component.ComponentId);
        Assert.True(component.Component.IsAdmin);
        Assert.Contains("Ada Admin", html);
        Assert.Contains("ada@example.test", html);
        Assert.Contains(">Administrator</p>", html);
        Assert.Contains("data-testid=\"account-menu-profile\"", html);
        Assert.Contains("data-testid=\"account-menu-admin\"", html);
        Assert.Contains("href=\"/admin/settings\"", html);
        Assert.Contains(">Administration", html);
        Assert.Contains(">Atrium settings", html);
        Assert.Contains("data-testid=\"account-menu-runs\"", html);
        Assert.Contains("data-testid=\"account-menu-knowledge\"", html);
        Assert.Contains("data-testid=\"account-menu-signout\"", html);

        // The narrow layout keeps the trigger compact and the popover viewport-bounded so the
        // project switcher and header never move off-screen.
        Assert.Contains("shrink-0", html);
        Assert.Contains("hidden max-w-28 truncate", html);
        Assert.Contains("lg:block", html);
        Assert.Contains("fixed inset-0 z-40", html);
        Assert.Contains("fixed left-2 right-2 top-[4.25rem]", html);
        Assert.Contains("sm:absolute sm:left-auto sm:right-0 sm:top-auto sm:mt-2 sm:w-[min(92vw,22rem)]", html);
        Assert.Contains("max-h-[min(55vh,18rem)] overflow-y-auto", html);
    }

    [Fact]
    public async Task Menu_ClosesOnEscapeAndBackdrop_AndReturnsFocusToTrigger()
    {
        var js = new FakeJSRuntime();
        var services = CreateServices(js, isAdmin: true, admin: true);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await renderer.RenderAsync<AccountMenu>(ParameterView.Empty);

        await component.Component.OpenAsync();
        await component.Component.RefreshUiAsync();
        Assert.True(component.Component.IsOpen);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            component.ComponentId,
            "data-testid",
            "account-menu-popover",
            "onkeydown",
            new KeyboardEventArgs { Key = "Escape" }));

        Assert.False(component.Component.IsOpen);
        Assert.Contains(js.Module.CallsFor("focusById"), call =>
            (string?)call.Args![0] == "account-menu-trigger");
        Assert.DoesNotContain("data-testid=\"account-menu-popover\"", renderer.GetHtml(component.ComponentId));

        await component.Component.OpenAsync();
        await component.Component.RefreshUiAsync();
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            component.ComponentId,
            "data-testid",
            "account-menu-backdrop",
            "onclick",
            new MouseEventArgs()));

        Assert.False(component.Component.IsOpen);
        Assert.Equal(2, js.Module.CallsFor("focusById").Count(call =>
            (string?)call.Args![0] == "account-menu-trigger"));

        // Escape on the closed trigger is safe; ArrowDown opens it again.
        await component.Component.HandleTriggerKeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        Assert.False(component.Component.IsOpen);
        await component.Component.HandleTriggerKeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        Assert.True(component.Component.IsOpen);
    }

    [Fact]
    public async Task AccountMenu_DestinationsKeepTheSelectedProject_AndUseTheAccountMenuTestIds()
    {
        var projectId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
        var js = new FakeJSRuntime();
        var services = CreateServices(js, isAdmin: false);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new ComponentTestRenderer(provider);
        var component = await renderer.RenderAsync<AccountMenu>(ParameterView.FromDictionary(
            new Dictionary<string, object?> { [nameof(AccountMenu.ProjectId)] = projectId }));

        await component.Component.OpenAsync();
        await component.Component.RefreshUiAsync();

        var html = renderer.GetHtml(component.ComponentId);
        Assert.Contains("data-testid=\"account-menu-runs\"", html);
        Assert.Contains($"href=\"/runs?project={projectId}\"", html);
        Assert.Contains("data-testid=\"account-menu-knowledge\"", html);
        Assert.Contains($"href=\"/knowledge?project={projectId}\"", html);
        Assert.Contains("data-testid=\"account-menu-profile\"", html);
    }

    private static ServiceCollection CreateServices(
        FakeJSRuntime js,
        bool isAdmin,
        bool admin = false)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IJSRuntime>(js);
        services.AddSingleton<IProjectAccess>(new FixedAccess(isAdmin));
        services.AddSingleton<AuthenticationStateProvider>(
            new FixedAuthenticationStateProvider(CreatePrincipal(isAdmin, admin)));
        return services;
    }

    private static ClaimsPrincipal CreatePrincipal(bool isAdmin, bool admin)
    {
        var role = isAdmin ? AccountRole.Admin : AccountRole.User;
        var name = admin ? "Ada Admin" : "Una User";
        var email = admin ? "ada@example.test" : "una@example.test";
        return new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString("N")),
            new Claim(ClaimTypes.Name, name),
            new Claim(ClaimTypes.Email, email),
            new Claim(ClaimTypes.Role, role.ToString()),
            new Claim(AtriumClaimTypes.DisplayName, name)
        ], "Test"));
    }

    private sealed class FixedAuthenticationStateProvider(ClaimsPrincipal principal) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(principal));
    }

    private sealed class FixedAccess(bool isAdmin) : IProjectAccess
    {
        public Task<ProjectAccessDecision> CheckAsync(
            Guid projectId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.Denied(ProjectAccessError.Forbidden, projectId));

        public Task<ProjectAccessDecision> CheckRunAsync(
            Guid runId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.Denied(ProjectAccessError.ProjectNotFound, Guid.Empty));

        public Task<ProjectAccessDecision> CheckAutonomySessionAsync(
            Guid sessionId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.Denied(ProjectAccessError.ProjectNotFound, Guid.Empty));

        public Task<bool> IsAdminAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(isAdmin);

        public Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(null);

        public Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<Guid>?>(new HashSet<Guid>());
    }
}
