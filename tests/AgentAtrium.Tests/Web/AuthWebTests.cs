using System.Net;
using System.Security.Claims;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Security;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Api;
using AgentAtrium.Web.Infrastructure;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Exercises the real HTTP forms, cookie lifecycle and authorization boundary. The factory keeps
/// the app's authentication wiring and the test database, but removes the external-work workers.
/// </summary>
[Collection(DatabaseCollectionC.Name)]
public sealed class AuthWebTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string Password = "Atrium-Valid-Password-1!";
    private const string NewPassword = "Atrium-New-Password-2!";

    private readonly PostgresFixture _fixture = fixture;
    private AtriumWebFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _factory = new AtriumWebFactory(
            _fixture.ConnectionString,
            new Dictionary<string, string?>
            {
                ["Maintenance:ApiKey"] = "atrium-test-maintenance-key"
            });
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
    public async Task AnonymousRequests_ReachOnlyAuthHealthAndStaticAssets()
    {
        var app = await _client.GetAsync("/projects");
        Assert.Equal(HttpStatusCode.Redirect, app.StatusCode);
        Assert.StartsWith("/login?returnUrl=", app.Headers.Location!.ToString());

        var api = await _client.GetAsync($"/api/loop/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);

        // Every human API is cookie-only, including the checkout inspection/repair surface. An
        // anonymous caller gets 401 and never a login redirect (which an API client cannot use).
        var checkout = await _client.GetAsync($"/api/projects/{Guid.NewGuid()}/checkout");
        Assert.Equal(HttpStatusCode.Unauthorized, checkout.StatusCode);
        var sync = await _client.PostAsync(
            $"/api/projects/{Guid.NewGuid()}/sync",
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, sync.StatusCode);

        // The machine maintenance surface has its own deployment key; with no key configured
        // every request is denied.
        var maintenance = await _client.GetAsync("/api/maintenance/status");
        Assert.Equal(HttpStatusCode.Unauthorized, maintenance.StatusCode);

        var health = await _client.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        var login = await _client.GetAsync("/login");
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Contains("data-testid=\"login-form\"", await login.Content.ReadAsStringAsync());

        var register = await _client.GetAsync("/register");
        Assert.Equal(HttpStatusCode.OK, register.StatusCode);
        Assert.Contains("data-testid=\"register-form\"", await register.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task McpMachineSurface_Returns401InsteadOfALoginRedirect_AndAcceptsItsOwnToken()
    {
        // /mcp is a machine surface, not an app route. Its bearer-token/loopback guard must run
        // before the cookie gate: an anonymous caller gets the guard's 401 JSON, never the login
        // page, and a valid token reaches the transport without an app cookie.
        const string token = "atrium-test-mcp-token-0123456789";
        using var factory = new AtriumWebFactory(
            _fixture.ConnectionString,
            new Dictionary<string, string?>
            {
                ["Atrium:Mcp:Enabled"] = "true",
                ["Atrium:Mcp:Path"] = "/mcp",
                ["Atrium:Mcp:Token"] = token
            });
        using var client = factory.CreateNoRedirectClient();

        var anonymous = await client.PostAsync(
            "/mcp",
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Null(anonymous.Headers.Location);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var authorized = await client.SendAsync(request);
        Assert.NotEqual(HttpStatusCode.Unauthorized, authorized.StatusCode);
    }

    [Fact]
    public async Task McpMachinePrincipal_ResolvesAsMachine_AndItsProjectReadCarriesNoAdminOrReviewGrant()
    {
        // The MCP guard installs this exact principal (name id, name, role "Mcp"). The real
        // ICurrentAccount must map it to a machine identity with no account, and the public
        // project decision must stay read-only: Allowed, IsAdmin=false, CanReview=false.
        var http = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, "atrium-mcp"),
                    new Claim(ClaimTypes.Name, "AgentAtrium MCP"),
                    new Claim(ClaimTypes.Role, "Mcp")
                ], authenticationType: "AtriumMcp"))
            }
        };
        var currentAccount = new AtriumCurrentAccount(
            http,
            new ServiceCollection().BuildServiceProvider());
        var identity = await currentAccount.GetAsync();

        Assert.NotNull(identity);
        Assert.True(identity!.IsMachine);
        Assert.Null(identity.AccountId);

        var project = new Project
        {
            Name = $"machine-read-{Guid.NewGuid():N}",
            RepoPath = Path.Combine(Path.GetTempPath(), "atrium-auth", Guid.NewGuid().ToString("N")),
            DefaultBranch = "dev",
            CreatedAt = DateTimeOffset.UtcNow
        };
        await using (var db = _fixture.CreateDbContext())
        {
            db.Projects.Add(project);
            await db.SaveChangesAsync();
        }

        var access = new ProjectAccessService(_fixture.CreateFactory(), currentAccount);
        var decision = await access.CheckAsync(project.Id, ProjectCapability.Read);

        Assert.True(decision.Allowed);
        Assert.False(decision.IsAdmin);
        Assert.False(decision.CanReview);
        Assert.False(await access.IsAdminAsync());
    }

    [Fact]
    public async Task AnonymousRequests_ToEveryAppRouteIncludingTrailingSlash_AreRedirected()
    {
        // "/office/" is the regression this test exists for: Blazor ignores the trailing slash, so
        // "/office/" renders the protected "/office" page. A directory-prefix allowlist would hand
        // that page to an anonymous visitor. Every route below is an app route and must redirect.
        string[] routes =
        [
            "/",
            "/projects",
            "/projects/",
            "/office",
            "/office/",
            "/office-preview",
            "/office-preview/",
            "/account",
            "/account/",
            "/workers",
            "/workers/",
            "/runs",
            "/runs/",
            $"/runs/{Guid.NewGuid()}",
            "/settings",
            "/settings/",
            $"/settings/{Guid.NewGuid()}",
            $"/autonomy/{Guid.NewGuid()}",
            "/Error",
            "/not-found"
        ];

        foreach (var route in routes)
        {
            var response = await _client.GetAsync(route);

            Assert.True(
                response.StatusCode == HttpStatusCode.Redirect,
                $"{route} returned {(int)response.StatusCode} instead of a redirect to login.");
            Assert.True(
                response.Headers.Location!.ToString().StartsWith("/login?returnUrl=", StringComparison.Ordinal),
                $"{route} redirected to {response.Headers.Location} instead of login.");
        }
    }

    [Fact]
    public async Task AnonymousRequests_CanStillLoadOfficeAndFrameworkAssets()
    {
        // Static files stay reachable even though the "/office/" directory prefix is no longer a
        // blanket allow: the page route and the art share a path segment.
        foreach (var asset in new[] { "/office/office-assets.json", "/office/desk.png", "/js/theme.js", "/app.css" })
        {
            var response = await _client.GetAsync(asset);
            Assert.True(
                response.StatusCode == HttpStatusCode.OK,
                $"{asset} returned {(int)response.StatusCode} for an anonymous client.");
        }
    }

    [Fact]
    public async Task AnonymousRequests_WithAStateChangingMethod_AreNotAdmittedByAStaticExtension()
    {
        // The static-asset rule only covers GET/HEAD. A state-changing request whose path merely
        // ends in an asset extension must still hit the cookie gate, so a future API route cannot
        // become anonymous because of its file name.
        foreach (var path in new[] { "/office/office-assets.json", "/reports/weekly.css" })
        {
            var response = await _client.PostAsync(path, content: null);

            Assert.True(
                response.StatusCode == HttpStatusCode.Redirect,
                $"POST {path} returned {(int)response.StatusCode} instead of the login redirect.");
            Assert.StartsWith(
                "/login?returnUrl=",
                response.Headers.Location!.ToString(),
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EveryPageEndpoint_RequiresAuthorizationExceptTheTwoAuthPages()
    {
        // The path gate is the first layer. This is the second: every routable Razor component
        // endpoint carries the [Authorize] metadata from _Imports.razor, so a widened allowlist
        // cannot render a page anonymously. /login and /register are the only opt-outs.
        var pageEndpoints = _factory.Services
            .GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .Select(endpoint => endpoint as RouteEndpoint)
            .Where(endpoint => endpoint?.Metadata.GetMetadata<ComponentTypeMetadata>() is not null)
            .ToList();

        Assert.NotEmpty(pageEndpoints);

        foreach (var endpoint in pageEndpoints)
        {
            var route = endpoint!.RoutePattern.RawText ?? string.Empty;
            var anonymousByDesign = route is "/login" or "/register";
            var allowAnonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;

            Assert.True(
                allowAnonymous == anonymousByDesign,
                $"{route} has AllowAnonymous={allowAnonymous}; only /login and /register may be anonymous.");
            if (!anonymousByDesign)
            {
                Assert.NotNull(endpoint.Metadata.GetMetadata<IAuthorizeData>());
            }
        }

        // The shared circuit transport is not anonymous either. The login and registration pages
        // are plain SSR forms, so an anonymous visitor never needs a circuit; the endpoint returns
        // 401 instead of redirecting so the client fails cleanly.
        var hub = _factory.Services
            .GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(endpoint => endpoint.RoutePattern.RawText == "/_blazor");
        Assert.Null(hub.Metadata.GetMetadata<IAllowAnonymous>());
    }

    [Fact]
    public void EveryApiEndpoint_IsCookieProtectedExceptTheAuthFormsAndMachineSurfaces()
    {
        // The page fence above mirrors the HTTP API fence: a future MapGet/MapPost must not become
        // anonymously reachable because someone forgot an attribute. The only anonymous HTTP
        // endpoints are the auth forms (reachable before a session exists), the health probes, and
        // the two machine surfaces that verify their own credential (maintenance key, worker
        // bearer token).
        static bool IsOwnCredentialSurface(string route) =>
            route == "/api/health"
            || route.StartsWith("/api/health/", StringComparison.Ordinal)
            || route == "/api/maintenance"
            || route.StartsWith("/api/maintenance/", StringComparison.Ordinal)
            || route == "/api/worker"
            || route.StartsWith("/api/worker/", StringComparison.Ordinal)
            || route is "/auth/login" or "/auth/register" or "/auth/logout";

        var fallback = _factory.Services
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<AuthorizationOptions>>()
            .Value.FallbackPolicy;
        Assert.NotNull(fallback);

        var apiEndpoints = _factory.Services
            .GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint =>
            {
                var route = endpoint.RoutePattern.RawText ?? string.Empty;
                return route.StartsWith("/api", StringComparison.OrdinalIgnoreCase)
                    || route.StartsWith("/auth", StringComparison.OrdinalIgnoreCase);
            })
            .ToList();

        Assert.NotEmpty(apiEndpoints);
        Assert.Contains(apiEndpoints, endpoint =>
            endpoint.RoutePattern.RawText == "/auth/login");
        Assert.Contains(apiEndpoints, endpoint =>
            endpoint.RoutePattern.RawText == "/api/projects/{projectId:guid}/checkout");

        foreach (var endpoint in apiEndpoints)
        {
            var route = endpoint.RoutePattern.RawText ?? string.Empty;
            var allowAnonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;

            if (IsOwnCredentialSurface(route))
            {
                Assert.True(
                    allowAnonymous,
                    $"{route} must accept its own credential without a cookie.");
                continue;
            }

            // Everything else either carries [Authorize] metadata or falls through to the
            // authenticated fallback policy. It must never be marked anonymous.
            Assert.True(
                endpoint.Metadata.GetMetadata<IAuthorizeData>() is not null
                    || fallback.Requirements.Any(
                        requirement => requirement
                            is Microsoft.AspNetCore.Authorization.Infrastructure
                                .DenyAnonymousAuthorizationRequirement),
                $"{route} has no authorization requirement.");
            Assert.Null(endpoint.Metadata.GetMetadata<IAllowAnonymous>());
        }
    }

    [Fact]
    public async Task CookieApiPost_RequiresSameOriginProvenance_AndAllowsNonBrowserCallers()
    {
        var admin = await CreateAdminAsync("csrf-admin@example.com");
        await LoginAsync(_client, admin.Email, Password);
        var projectId = await SeedStoppedLoopAsync();

        // A non-browser first-party caller (test client, CLI, Blazor circuit service call) sends
        // neither provenance header. It is still admitted by the cookie gate and endpoint auth.
        var headerless = await _client.PostAsync($"/api/loop/{projectId}/start", content: null);
        Assert.Equal(HttpStatusCode.OK, headerless.StatusCode);
        await AssertLoopStatusAsync(projectId, LoopStatus.Running);

        // A same-site but different-origin page is the residual SameSite=Lax does not cover. The
        // guard refuses it before the handler and the loop row keeps its state.
        var crossSite = new HttpRequestMessage(HttpMethod.Post, $"/api/loop/{projectId}/stop");
        crossSite.Headers.Add("Origin", "https://evil.example");
        var rejected = await _client.SendAsync(crossSite);

        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        var payload = await rejected.Content.ReadAsStringAsync();
        Assert.Contains($"\"error\":\"{AtriumApiCsrfGuard.ErrorCode}\"", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("evil.example", payload, StringComparison.Ordinal);
        await AssertLoopStatusAsync(projectId, LoopStatus.Running);

        var crossSiteFetch = new HttpRequestMessage(HttpMethod.Post, $"/api/loop/{projectId}/stop");
        crossSiteFetch.Headers.Add("Sec-Fetch-Site", "cross-site");
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(crossSiteFetch)).StatusCode);
        await AssertLoopStatusAsync(projectId, LoopStatus.Running);

        // The browser's normal same-origin write carries both headers and is accepted.
        var sameOrigin = new HttpRequestMessage(HttpMethod.Post, $"/api/loop/{projectId}/stop");
        sameOrigin.Headers.Add("Origin", SameOrigin);
        sameOrigin.Headers.Add("Sec-Fetch-Site", "same-origin");
        var accepted = await _client.SendAsync(sameOrigin);

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        await AssertLoopStatusAsync(projectId, LoopStatus.Stopped);
    }

    [Fact]
    public async Task CookieApiGet_IgnoresCrossSiteProvenance_AndAnonymousPostsStay401()
    {
        var admin = await CreateAdminAsync("csrf-read@example.com");
        await LoginAsync(_client, admin.Email, Password);
        var projectId = await SeedStoppedLoopAsync();

        // Safe methods have no side effect to forge, so a cross-site GET is not blocked.
        var read = new HttpRequestMessage(HttpMethod.Get, $"/api/loop/{projectId}");
        read.Headers.Add("Origin", "https://evil.example");
        read.Headers.Add("Sec-Fetch-Site", "cross-site");
        var response = await _client.SendAsync(read);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // The origin guard is not an authentication replacement: an anonymous /api write still
        // gets the cookie gate's 401 even when its provenance is also cross-site.
        using var anonymous = _factory.CreateNoRedirectClient();
        var post = new HttpRequestMessage(HttpMethod.Post, $"/api/loop/{projectId}/start");
        post.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync(post)).StatusCode);
    }

    [Fact]
    public async Task MaintenanceMachinePost_WithACookieAndCrossSiteOrigin_StillUsesItsKey()
    {
        // The deploy surface is a machine surface. It must keep working with its key even when a
        // browser cookie is present and the provenance header is cross-site; it must never be
        // asked for a browser CSRF token.
        var admin = await CreateAdminAsync("csrf-maintenance@example.com");
        await LoginAsync(_client, admin.Email, Password);

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/maintenance/resume");
        request.Headers.Add(MaintenanceApi.KeyHeader, "atrium-test-maintenance-key");
        request.Headers.Add("Origin", "https://evil.example");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task AnonymousCircuitTransport_IsRejectedWith401()
    {
        var negotiate = await _client.PostAsync("/_blazor/negotiate?negotiateVersion=1", content: null);

        Assert.Equal(HttpStatusCode.Unauthorized, negotiate.StatusCode);
    }

    [Fact]
    public async Task Register_ThroughTheRealForm_HashesPasswordCreatesUserAndLogoutClearsTheCookie()
    {
        var token = await AuthFormHelpers.GetTokenAsync(_client, "/register");
        var response = await PostRegisterAsync(_client, token, "Ada Lovelace", "Ada@Example.COM", Password, Password);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location!.ToString());

        var account = await ReadAccountAsync("ada@example.com");
        Assert.Equal("Ada Lovelace", account.DisplayName);
        Assert.Equal("Ada@Example.COM", account.Email);
        Assert.Equal("ada@example.com", account.NormalizedEmail);
        Assert.Equal(AccountRole.User, account.Role);
        Assert.False(account.IsBootstrapAdmin);
        Assert.NotEqual(Password, account.PasswordHash);
        Assert.DoesNotContain("Atrium-Valid", account.PasswordHash, StringComparison.Ordinal);
        Assert.True(account.PasswordHash.Length > 40);
        // Registration signs the new account in, so the sign-in time is recorded with it.
        Assert.NotNull(account.LastLoginAt);

        var authCookie = AuthCookieHeader(response);
        Assert.NotNull(authCookie);
        Assert.DoesNotContain("secure", authCookie, StringComparison.OrdinalIgnoreCase);
        var accountPage = await _client.GetAsync("/account");
        Assert.Equal(HttpStatusCode.OK, accountPage.StatusCode);
        var accountHtml = await accountPage.Content.ReadAsStringAsync();
        Assert.Contains("Ada@Example.COM", accountHtml);
        Assert.Contains("User", accountHtml);
        // The profile record shows the recorded sign-in, not the never-signed-in placeholder.
        Assert.Contains("Last sign-in", accountHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("This is the first sign-in", accountHtml, StringComparison.Ordinal);

        var logoutToken = AuthFormHelpers.ExtractToken(accountHtml);
        var logout = await _client.PostAsync("/auth/logout", AuthFormHelpers.Form(logoutToken));
        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        Assert.Equal("/login?message=signedout", logout.Headers.Location!.ToString());

        var after = await _client.GetAsync("/account");
        Assert.Equal(HttpStatusCode.Redirect, after.StatusCode);
        Assert.StartsWith("/login?returnUrl=", after.Headers.Location!.ToString());
    }

    [Fact]
    public async Task DuplicateEmailAndWeakPassword_AreRejectedWithoutCreatingAnAccount()
    {
        var firstToken = await AuthFormHelpers.GetTokenAsync(_client, "/register");
        var first = await PostRegisterAsync(
            _client,
            firstToken,
            "Ada Lovelace",
            "ada@example.com",
            Password,
            Password);
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);

        using var duplicateClient = _factory.CreateNoRedirectClient();
        var duplicateToken = await AuthFormHelpers.GetTokenAsync(duplicateClient, "/register");
        var duplicate = await PostRegisterAsync(
            duplicateClient,
            duplicateToken,
            "Another Ada",
            "ADA@EXAMPLE.COM",
            Password,
            Password);

        Assert.Equal(HttpStatusCode.Redirect, duplicate.StatusCode);
        Assert.StartsWith("/register?error=validation", duplicate.Headers.Location!.ToString());

        await using (var db = _fixture.CreateDbContext())
        {
            Assert.Equal(1, await db.Accounts.CountAsync());
        }

        // The duplicate takes the same generic validation path as any rejected form: the page
        // never confirms that the address already exists.
        var duplicatePage = await _client.GetAsync("/register?error=validation");
        var duplicateHtml = WebUtility.HtmlDecode(await duplicatePage.Content.ReadAsStringAsync());
        Assert.Contains("couldn't create an account", duplicateHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("already exists", duplicateHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("duplicate", duplicateHtml, StringComparison.OrdinalIgnoreCase);

        using var weakClient = _factory.CreateNoRedirectClient();
        var weakToken = await AuthFormHelpers.GetTokenAsync(weakClient, "/register");
        var weak = await PostRegisterAsync(weakClient, weakToken, "Weak User", "weak@example.com", "Short1!", "Short1!");
        Assert.Equal(HttpStatusCode.Redirect, weak.StatusCode);
        Assert.StartsWith("/register?error=weak", weak.Headers.Location!.ToString());

        await using (var db = _fixture.CreateDbContext())
        {
            Assert.Equal(1, await db.Accounts.CountAsync());
        }
    }

    [Fact]
    public async Task Login_HonoursRememberMeAndOnlyRedirectsToLocalReturnUrls()
    {
        await CreateAccountAsync("grace@example.com");
        using var persistent = _factory.CreateNoRedirectClient();

        var token = await AuthFormHelpers.GetTokenAsync(persistent, "/login");
        var response = await PostLoginAsync(
            persistent,
            token,
            "grace@example.com",
            Password,
            returnUrl: "https://evil.example/steal",
            rememberMe: true);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location!.ToString());
        Assert.Contains(
            "expires=",
            AuthCookieHeader(response) ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);

        using var session = _factory.CreateNoRedirectClient();
        var sessionToken = await AuthFormHelpers.GetTokenAsync(session, "/login");
        var local = await PostLoginAsync(
            session,
            sessionToken,
            "grace@example.com",
            Password,
            returnUrl: "/projects",
            rememberMe: false);
        Assert.Equal(HttpStatusCode.Redirect, local.StatusCode);
        Assert.Equal("/projects", local.Headers.Location!.ToString());
        Assert.DoesNotContain(
            "expires=",
            AuthCookieHeader(local) ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);

        using var protocolRelative = _factory.CreateNoRedirectClient();
        var protocolToken = await AuthFormHelpers.GetTokenAsync(protocolRelative, "/login");
        var hostile = await PostLoginAsync(
            protocolRelative,
            protocolToken,
            "grace@example.com",
            Password,
            returnUrl: "//evil.example",
            rememberMe: false);
        Assert.Equal("/", hostile.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Login_CookieIsHttpOnlySameSiteLaxAndSessionScopedByDefault()
    {
        await CreateAccountAsync("cookie@example.com");
        using var client = _factory.CreateNoRedirectClient();
        var token = await AuthFormHelpers.GetTokenAsync(client, "/login");

        var response = await PostLoginAsync(client, token, "cookie@example.com", Password, rememberMe: false);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var authCookie = AuthCookieHeader(response);
        Assert.NotNull(authCookie);

        // The session cookie is script-inaccessible, scoped to the whole site and sent on the
        // top-level auth POSTs (Lax). Test hosts run on plain HTTP with RequireSecureCookie=false,
        // so Secure is deliberately absent here; production sets it through configuration.
        Assert.Contains("httponly", authCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", authCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", authCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secure", authCookie, StringComparison.OrdinalIgnoreCase);

        // Without remember-me the ticket is a session cookie: no persistent Expires/Max-Age.
        Assert.DoesNotContain("expires=", authCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("max-age=", authCookie, StringComparison.OrdinalIgnoreCase);

        // The cookie handler itself is configured for a sliding 8-hour session, so an active
        // operator is not signed out mid-work while an idle browser still expires.
        var cookieOptions = _factory.Services
            .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        Assert.True(cookieOptions.SlidingExpiration);
        Assert.Equal(TimeSpan.FromHours(8), cookieOptions.ExpireTimeSpan);
    }

    [Fact]
    public async Task Registration_IgnoresASubmittedRoleAndCreatesANormalUser()
    {
        // The rendered form has no role field. An attacker can still POST one; the server must
        // not read it, so open registration can never mint an administrator.
        var token = await AuthFormHelpers.GetTokenAsync(_client, "/register");
        var response = await _client.PostAsync(
            "/auth/register",
            AuthFormHelpers.Form(
                token,
                ("displayName", "Role Probe"),
                ("email", "role-probe@example.com"),
                ("password", Password),
                ("confirmPassword", Password),
                ("role", "Admin"),
                ("returnUrl", "/")));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var account = await ReadAccountAsync("role-probe@example.com");
        Assert.Equal(AccountRole.User, account.Role);
        Assert.False(account.IsBootstrapAdmin);
    }

    [Fact]
    public async Task ExpiredLoginPage_ExplainsTheExpiredSession()
    {
        var page = await _client.GetAsync("/login?expired=1&returnUrl=%2Faccount");

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync());
        Assert.Contains("Your session expired. Sign in again.", html, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"login-form\"", html);
    }

    [Fact]
    public async Task AuthForms_RequireAForgeryToken()
    {
        await CreateAccountAsync("no-csrf@example.com");

        var missing = await _client.PostAsync(
            "/auth/login",
            AuthFormHelpers.Form(
                token: null,
                ("email", "no-csrf@example.com"),
                ("password", Password)));

        Assert.NotEqual(HttpStatusCode.OK, missing.StatusCode);
        Assert.Null(AuthCookieHeader(missing));

        var after = await _client.GetAsync("/account");
        Assert.Equal(HttpStatusCode.Redirect, after.StatusCode);
    }

    [Fact]
    public async Task AuthForms_AreRateLimitedAfterTheDocumentedFixedWindow()
    {
        // The documented form limit is 20 requests per minute per remote IP. This host has a single
        // client/partition, so the 21st real login POST must be refused before the handler runs.
        // The rejects below are ordinary invalid-credential redirects, not rate-limit responses.
        var token = await AuthFormHelpers.GetTokenAsync(_client, "/login");
        var form = AuthFormHelpers.Form(
            token,
            ("email", "nobody@example.com"),
            ("password", Password),
            ("returnUrl", "/"));

        for (var attempt = 1; attempt <= 20; attempt++)
        {
            var allowed = await _client.PostAsync("/auth/login", form);
            Assert.Equal(HttpStatusCode.Redirect, allowed.StatusCode);
        }

        var limited = await _client.PostAsync("/auth/login", form);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Null(AuthCookieHeader(limited));
    }

    [Fact]
    public async Task PasswordChange_SignsOutEveryOtherSessionAndRotatesTheStamp()
    {
        await CreateAccountAsync("katherine@example.com");
        var before = await ReadAccountAsync("katherine@example.com");

        using var first = _factory.CreateNoRedirectClient();
        using var second = _factory.CreateNoRedirectClient();
        await LoginAsync(first, "katherine@example.com", Password);
        await LoginAsync(second, "katherine@example.com", Password);

        Assert.Equal(HttpStatusCode.OK, (await first.GetAsync("/account")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await second.GetAsync("/account")).StatusCode);

        var accountHtml = await second.GetStringAsync("/account");
        var changeToken = AuthFormHelpers.ExtractToken(accountHtml);
        var changed = await second.PostAsync(
            "/auth/password/change",
            AuthFormHelpers.Form(
                changeToken,
                ("currentPassword", Password),
                ("newPassword", NewPassword),
                ("confirmNewPassword", NewPassword)));

        Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        Assert.Equal("/login?message=password-changed", changed.Headers.Location!.ToString());

        // The first browser still holds a completed cookie, but the stamp no longer matches.
        var firstAfter = await first.GetAsync("/account");
        Assert.Equal(HttpStatusCode.Redirect, firstAfter.StatusCode);
        Assert.StartsWith("/login?returnUrl=", firstAfter.Headers.Location!.ToString());
        Assert.Contains("expired=1", firstAfter.Headers.Location!.ToString());

        var after = await ReadAccountAsync("katherine@example.com");
        Assert.NotEqual(before.SecurityStamp, after.SecurityStamp);
        Assert.NotNull(after.PasswordChangedAt);

        using var oldPassword = _factory.CreateNoRedirectClient();
        var oldToken = await AuthFormHelpers.GetTokenAsync(oldPassword, "/login");
        var oldLogin = await PostLoginAsync(oldPassword, oldToken, "katherine@example.com", Password);
        Assert.StartsWith("/login?error=invalid", oldLogin.Headers.Location!.ToString());

        using var newPasswordClient = _factory.CreateNoRedirectClient();
        var newToken = await AuthFormHelpers.GetTokenAsync(newPasswordClient, "/login");
        var newLogin = await PostLoginAsync(newPasswordClient, newToken, "katherine@example.com", NewPassword);
        Assert.Equal(HttpStatusCode.Redirect, newLogin.StatusCode);
        Assert.Equal("/", newLogin.Headers.Location!.ToString());
    }

    private string SameOrigin => _client.BaseAddress!.GetLeftPart(UriPartial.Authority);

    private async Task<Account> CreateAccountAsync(string email)
    {
        var accounts = _factory.Services.GetRequiredService<AccountManager>();
        var result = await accounts.RegisterAsync("Test User", email, Password, Password);
        Assert.Equal(RegistrationStatus.Success, result.Status);
        return result.Account!;
    }

    /// <summary>
    /// Registers a normal account and promotes the persisted row. The cookie is minted after the
    /// promotion, so the request's role claim and the database agree.
    /// </summary>
    private async Task<Account> CreateAdminAsync(string email)
    {
        var account = await CreateAccountAsync(email);
        await using var db = _fixture.CreateDbContext();
        var row = await db.Accounts.SingleAsync(candidate => candidate.Id == account.Id);
        row.Role = AccountRole.Admin;
        await db.SaveChangesAsync();
        return row;
    }

    private async Task<Guid> SeedStoppedLoopAsync()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = $"csrf-{suffix}",
            RepoPath = Path.Combine(Path.GetTempPath(), "atrium-csrf", suffix),
            DefaultBranch = "dev",
            CreatedAt = DateTimeOffset.UtcNow
        };

        await using var db = _fixture.CreateDbContext();
        db.Projects.Add(project);
        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = project.Id,
            Status = LoopStatus.Stopped,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = ProjectLoopActors.Human
        });
        await db.SaveChangesAsync();
        return project.Id;
    }

    private async Task AssertLoopStatusAsync(Guid projectId, LoopStatus expected)
    {
        await using var db = _fixture.CreateDbContext();
        var row = await db.ProjectLoops.AsNoTracking()
            .SingleAsync(loop => loop.ProjectId == projectId);
        Assert.Equal(expected, row.Status);
    }

    private async Task LoginAsync(HttpClient client, string email, string password)
    {
        var token = await AuthFormHelpers.GetTokenAsync(client, "/login");
        var response = await PostLoginAsync(client, token, email, password);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location!.ToString());
    }

    private async Task<Account> ReadAccountAsync(string normalizedEmail)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Accounts.AsNoTracking()
            .SingleAsync(account => account.NormalizedEmail == normalizedEmail);
    }

    private static Task<HttpResponseMessage> PostRegisterAsync(
        HttpClient client,
        string token,
        string displayName,
        string email,
        string password,
        string confirmPassword) =>
        client.PostAsync(
            "/auth/register",
            AuthFormHelpers.Form(
                token,
                ("displayName", displayName),
                ("email", email),
                ("password", password),
                ("confirmPassword", confirmPassword),
                ("returnUrl", "/")));

    private static Task<HttpResponseMessage> PostLoginAsync(
        HttpClient client,
        string token,
        string email,
        string password,
        string returnUrl = "/",
        bool rememberMe = false) =>
        client.PostAsync(
            "/auth/login",
            AuthFormHelpers.Form(
                token,
                ("email", email),
                ("password", password),
                ("returnUrl", returnUrl),
                ("rememberMe", rememberMe ? "true" : "false")));

    private static string? AuthCookieHeader(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            return null;
        }

        return values.FirstOrDefault(value =>
            value.StartsWith("atrium.auth=", StringComparison.OrdinalIgnoreCase));
    }
}
