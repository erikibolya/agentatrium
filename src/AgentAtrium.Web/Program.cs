using System.Security.Claims;
using System.Threading.RateLimiting;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Security;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Infrastructure.Processes;
using AgentAtrium.Infrastructure.Security;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Api;
using AgentAtrium.Web.Components;
using AgentAtrium.Web.Infrastructure;
using AgentAtrium.Web.Mcp;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddHttpContextAccessor();

// A Blazor circuit keeps its AuthenticationState for its whole lifetime, so the HTTP cookie
// handler alone cannot revoke an already-open tab. Replace the default provider with one that
// revalidates the security stamp periodically and immediately when an auth endpoint rotates it.
builder.Services.AddSingleton<AtriumCircuitAuthSignal>();
builder.Services.AddScoped<AuthenticationStateProvider, AtriumRevalidatingAuthenticationStateProvider>();

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddAuthorization(options =>
{
    // Anything that reaches the authorization middleware without an explicit policy needs a
    // signed-in account. The public auth pages, health probe and static assets are skipped by the
    // path boundary below instead of being marked anonymous one endpoint at a time.
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
    options.AddPolicy(AtriumPolicies.InstanceAdmin, policy =>
        policy.RequireRole(AccountRole.Admin.ToString()));
});

var securityOptions = builder.Configuration
    .GetSection(AtriumSecurityOptions.SectionName)
    .Get<AtriumSecurityOptions>() ?? new AtriumSecurityOptions();
var secureCookiePolicy = securityOptions.RequireSecureCookie && !builder.Environment.IsDevelopment()
    ? CookieSecurePolicy.Always
    : CookieSecurePolicy.SameAsRequest;

builder.Services.AddAntiforgery(options =>
{
    options.Cookie.Name = "atrium.antiforgery";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = secureCookiePolicy;
    options.HeaderName = "X-CSRF-TOKEN";
});

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = securityOptions.CookieName;
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = secureCookiePolicy;
        options.Cookie.IsEssential = true;
        options.Cookie.Path = "/";
        options.ExpireTimeSpan = TimeSpan.FromHours(Math.Max(1, securityOptions.SessionHours));
        options.SlidingExpiration = true;
        options.LoginPath = "/login";
        options.LogoutPath = "/auth/logout";
        options.AccessDeniedPath = "/login";
        options.ReturnUrlParameter = "returnUrl";

        options.Events = new CookieAuthenticationEvents
        {
            OnValidatePrincipal = async context =>
            {
                var accountIdValue = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
                var stamp = context.Principal?.FindFirstValue(AtriumClaimTypes.SecurityStamp);
                var accounts = context.HttpContext.RequestServices.GetRequiredService<AccountManager>();

                if (!Guid.TryParse(accountIdValue, out var accountId)
                    || string.IsNullOrEmpty(stamp))
                {
                    context.RejectPrincipal();
                    await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    return;
                }

                var account = await accounts.FindByIdAsync(accountId, context.HttpContext.RequestAborted);
                if (account is null
                    || account.DeactivatedAt is not null
                    || !string.Equals(account.SecurityStamp, stamp, StringComparison.Ordinal))
                {
                    // Password changes, deactivation and sign-out-everywhere rotate the stamp or
                    // set the deactivation marker, so every old cookie stops working on its next
                    // request.
                    context.RejectPrincipal();
                    await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                }
            },
            OnRedirectToLogin = context =>
            {
                if (context.Request.Path.StartsWithSegments("/api")
                    || context.Request.Path.StartsWithSegments("/_blazor"))
                {
                    // API callers and the Blazor circuit transport get status codes, not a login
                    // HTML page. App.razor renders Routes with InteractiveServer globally, so the
                    // login and registration pages are interactive too, but their forms are plain
                    // HTML posts and do not need the circuit. The /_blazor hub itself requires the
                    // cookie, so an anonymous tab fails its circuit negotiation here and keeps
                    // working as a static form instead of opening an unauthenticated circuit.
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                }

                var requested = context.Request.Path.StartsWithSegments("/auth")
                    ? "/account"
                    : context.Request.PathBase + context.Request.Path + context.Request.QueryString;
                var target = "/login?returnUrl=" + Uri.EscapeDataString(
                    ReturnUrl.Normalize(requested, "/"));
                if (context.Request.Cookies.ContainsKey(options.Cookie.Name))
                {
                    target += "&expired=1";
                }

                context.Response.Redirect(target);
                return Task.CompletedTask;
            },
            OnRedirectToAccessDenied = context =>
            {
                if (context.Request.Path.StartsWithSegments("/api")
                    || context.Request.Path.StartsWithSegments("/_blazor"))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                }

                context.Response.Redirect("/login?error=access-denied");
                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(AtriumRateLimitPolicies.Auth, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
});
 
// Pasted attachments cross the circuit as base64 interop messages; the 32 KB default would tear
// the circuit down before the intake could attach the file or show its limit prompt. SignalR
// copies the global hub options into every hub, including the Blazor component hub.
builder.Services.Configure<HubOptions>(BlazorCircuitTransport.ConfigureHubOptions);

builder.Services.AddAtriumHttpsRedirection();
builder.Services.AddAtriumInfrastructure(builder.Configuration);
builder.Services.AddAtriumSupervisor(builder.Configuration);
builder.Services.AddAtriumLocalization();
builder.Services.AddScoped<ICurrentAccount, AtriumCurrentAccount>();
builder.Services.AddScoped<IProjectAccess, ProjectAccessService>();
builder.Services.AddScoped<ProjectMembershipService>();
builder.Services.AddScoped<AdminUserService>();
builder.Services.AddScoped<DashboardService>();
builder.Services.AddScoped<IDashboardService>(services => services.GetRequiredService<DashboardService>());
builder.Services.AddScoped<ProjectLifecycleService>();
builder.Services.AddScoped<IProjectLifecycleService>(services => services.GetRequiredService<ProjectLifecycleService>());
builder.Services.AddScoped<RunQueryService>();
builder.Services.AddScoped<IRunQueryService>(services => services.GetRequiredService<RunQueryService>());
builder.Services.AddScoped<MetricsService>();
builder.Services.AddScoped<IMetricsService>(services => services.GetRequiredService<MetricsService>());
builder.Services.AddScoped<DeskTranscriptService>();
builder.Services.AddScoped<IDeskTranscriptService>(services => services.GetRequiredService<DeskTranscriptService>());
builder.Services.AddScoped<LoopControlService>();
builder.Services.AddScoped<AutonomySessionService>();
builder.Services.AddScoped<IAutonomySessionService>(services => services.GetRequiredService<AutonomySessionService>());
builder.Services.AddScoped<ReviewService>();
builder.Services.AddScoped<IReviewService>(services => services.GetRequiredService<ReviewService>());
builder.Services.AddScoped<AutonomySessionReviewService>();
builder.Services.AddScoped<IAutonomySessionReviewService>(
    services => services.GetRequiredService<AutonomySessionReviewService>());
builder.Services.AddScoped<ProjectSettingsService>();
builder.Services.AddScoped<TeamSettingsService>();
builder.Services.AddScoped<KnowledgeQueryService>();
builder.Services.AddScoped<KnowledgeAccessService>();
builder.Services.AddScoped<KnowledgeCurationUiService>();
builder.Services.AddScoped<TemporaryBoostService>();
builder.Services.AddSingleton<TemporaryBoostAutoScheduler>();
builder.Services.AddSingleton<AgentAtrium.Supervisor.IAutoBoostScheduler>(
    services => services.GetRequiredService<TemporaryBoostAutoScheduler>());
builder.Services.AddHostedService<TemporaryBoostReaper>();
builder.Services.AddScoped<IProjectDirectory, ProjectDirectory>();
builder.Services.AddScoped<KnowledgePageService>();
builder.Services.AddScoped<IKnowledgePageService>(services => services.GetRequiredService<KnowledgePageService>());
builder.Services.AddScoped<DesignDecisionService>();
builder.Services.AddScoped<IDesignDecisionService>(services => services.GetRequiredService<DesignDecisionService>());
builder.Services.AddScoped<IDesignService>(services => new DesignService(
    services.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<AtriumDbContext>>(),
    services.GetRequiredService<TimeProvider>(),
    services.GetService<IProjectAccess>(),
    services.GetRequiredService<IDesignDecisionService>(),
    services.GetRequiredService<AgentAtrium.Supervisor.SupervisorSignal>(),
    services.GetRequiredService<AgentAtrium.Supervisor.SupervisorEvents>(),
    services.GetRequiredService<AgentAtrium.Core.Design.IDesignArtifactStore>()));
builder.Services.AddScoped<DesignPreviewService>();
builder.Services.AddScoped<IDesignPreviewService>(services => services.GetRequiredService<DesignPreviewService>());
builder.Services.AddScoped<IDesignVariantRecoveryService, DesignVariantRecoveryService>();
builder.Services.AddScoped<IDesignMetricsService, DesignMetricsService>();
builder.Services.AddHostedService<DesignPreviewReaper>();
builder.Services.AddHttpClient(AgentAtrium.Web.Api.DesignLivePreviewApi.HttpClientName, client =>
{
    // The preview proxy only talks to a loopback instance; a bounded timeout keeps a hung
    // instance from holding a request thread.
    client.Timeout = TimeSpan.FromSeconds(20);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<ITaskService, TaskService>();
builder.Services.AddScoped<IAuditService, AuditService>();
builder.Services.AddScoped<ITaskRetryService, TaskRetryService>();
builder.Services.AddScoped<ITaskDeleteService, TaskDeleteService>();
builder.Services.AddScoped<ITaskRunNowService, TaskRunNowService>();
builder.Services.AddScoped<TaskRecoveryCoordinator>();
builder.Services.AddScoped<ITaskRecoveryService>(services =>
    services.GetRequiredService<TaskRecoveryCoordinator>());
builder.Services.AddScoped<TaskFailureExplanationService>();
builder.Services.AddScoped<ITaskFailureExplanationService>(services =>
    services.GetRequiredService<TaskFailureExplanationService>());
builder.Services.AddScoped<IFailureViewerAccess, ClaimsFailureViewerAccess>();
builder.Services.Configure<RemediationChatOptions>(
    builder.Configuration.GetSection(RemediationChatOptions.SectionName));
builder.Services.AddSingleton<IRemediationChatAgent, OpenCodeRemediationChatAgent>();
builder.Services.AddSingleton<IRemediationChatWorktreeGuard, WorktreeRemediationChatGuard>();
builder.Services.AddScoped<IRemediationChatService, RemediationChatService>();
builder.Services.Configure<RolePromptAssistantOptions>(
    builder.Configuration.GetSection(RolePromptAssistantOptions.SectionName));
builder.Services.AddSingleton<IRolePromptAssistantAgent, OpenCodeRolePromptAssistantAgent>();
// Singleton so MaxConcurrentDrafts bounds the whole application instance, not one Blazor circuit.
builder.Services.AddSingleton<IRolePromptAssistantService, RolePromptAssistantService>();
builder.Services.AddScoped<ITaskIntakeService, TaskIntakeService>();
builder.Services.AddScoped<IProjectService, ProjectService>();
builder.Services.AddScoped<WorkerRegistryService>();
builder.Services.AddSingleton<IPlatformBuildIdentity, PlatformBuildIdentity>();
builder.Services.AddSingleton<WorkerCommandService>();
builder.Services.AddSingleton<IWorkerCommandBridge>(services => services.GetRequiredService<WorkerCommandService>());
builder.Services.AddScoped<WorkerUpdateService>();
builder.Services.AddSingleton<IWorkerOpenCodeLiveService, WorkerOpenCodeLiveService>();
builder.Services.AddSingleton<IWorkerEvidenceFiles, WorkerCommandEvidenceFiles>();
builder.Services.AddSingleton<AgentAtrium.Core.Workers.IWorkerDesignFiles, WorkerCommandDesignFiles>();
builder.Services.AddSingleton<AgentAtrium.Core.Design.IDesignWorkerRenderer, WorkerDesignRenderer>();
builder.Services.AddSingleton<WorkerOpenCodeRouter>();
builder.Services.AddSingleton<IOpenCodeRunApi>(services => services.GetRequiredService<WorkerOpenCodeRouter>());
builder.Services.AddSingleton<AgentAtrium.Core.Queue.IRecoveredRunSessionInterrupter>(
    services => services.GetRequiredService<WorkerOpenCodeRouter>());

// In-process platform maintenance replaces the single-developer watchdog for loop recovery,
// stale worker-command cleanup and worker health. The coordinator is a normal singleton so the
// board can read the same health view; the hosted service only supplies the bounded timer.
builder.Services.AddOptions<PlatformMaintenanceOptions>()
    .Bind(builder.Configuration.GetSection(PlatformMaintenanceOptions.SectionName))
    .Validate(
        options => options.IntervalSeconds > 0,
        "PlatformMaintenance:IntervalSeconds must be positive.")
    .Validate(
        options => options.InitialDelaySeconds >= 0,
        "PlatformMaintenance:InitialDelaySeconds must not be negative.")
    .ValidateOnStart();
builder.Services.AddSingleton<PlatformMaintenanceCoordinator>();
builder.Services.AddHostedService<PlatformMaintenanceService>();

// Per-project working hours: a deterministic DB poll that starts/pauses loops at the window
// boundaries. It never cancels an in-flight run and never overrides a human or safety stop.
builder.Services.AddOptions<SupervisorScheduleOptions>()
    .Bind(builder.Configuration.GetSection(SupervisorScheduleOptions.SectionName))
    .Validate(
        options => options.PollSeconds > 0,
        "SupervisorSchedule:PollSeconds must be positive.")
    .Validate(
        options => options.InitialDelaySeconds >= 0,
        "SupervisorSchedule:InitialDelaySeconds must not be negative.")
    .Validate(
        options => options.ManualOverrideMinutes > 0,
        "SupervisorSchedule:ManualOverrideMinutes must be positive.")
    .ValidateOnStart();
builder.Services.AddHostedService<SupervisorScheduleService>();

// Read-only MCP surface for external AI clients. It reuses the dashboard, run, task, queue and
// metrics read services and is guarded by the bearer-token/loopback middleware below.
builder.Services.AddAtriumMcp(builder.Configuration);

// Worker-owned git/verify. Projects without an assigned worker still use the local services.
builder.Services.AddSingleton<GitWorktreeService>();
builder.Services.AddSingleton<WorkerGitWorktreeService>();
builder.Services.AddSingleton<IWorktreeService>(services => services.GetRequiredService<WorkerGitWorktreeService>());
builder.Services.AddSingleton<ProcessCommandRunner>();
builder.Services.AddSingleton<WorkerCommandRunner>();
builder.Services.AddSingleton<ICommandRunner>(services => services.GetRequiredService<WorkerCommandRunner>());

// Platform-owned checkout sync. It inspects and repairs each worker's integration checkout,
// pushes a fresh auto-sync branch and opens (or supersedes) its pull request through the worker's
// forge credentials. No local watchdog script participates in this path.
builder.Services.AddOptions<ProjectSyncOptions>()
    .Bind(builder.Configuration.GetSection(ProjectSyncOptions.SectionName))
    .Validate(
        options => options.PollIntervalSeconds > 0,
        "ProjectSync:PollIntervalSeconds must be positive.")
    .ValidateOnStart();
builder.Services.AddSingleton<WorkerProjectCheckoutService>();
builder.Services.AddSingleton<IProjectCheckoutSyncService>(
    services => services.GetRequiredService<WorkerProjectCheckoutService>());
builder.Services.AddSingleton<IAutoSyncForge, WorkerAutoSyncForge>();
builder.Services.AddSingleton<ProjectSyncStateStore>();
builder.Services.AddSingleton<ProjectSyncService>();
builder.Services.AddHostedService(
    services => services.GetRequiredService<ProjectSyncService>());

var app = builder.Build();

// The artifact root is operational state, not a secret: one line makes a preview that cannot
// find its stored file diagnosable without guessing the deployment volume.
var designStudioOptions = app.Services
    .GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentAtrium.Core.Design.DesignStudioOptions>>()
    .Value;
app.Logger.LogInformation(
    "Design Studio artifact root: {RootPath}.",
    designStudioOptions.ResolveArtifactRoot());
app.Logger.LogInformation(
    "Design Studio renderer configuration: {Configuration}",
    designStudioOptions.DescribeRendererConfiguration());

// Capture the raw peer address before forwarded headers rewrite it. The MCP loopback boundary
// trusts only a direct local connection, never a spoofed X-Forwarded-For from the proxy network.
app.UseAtriumClientOrigin();

// Behind Traefik the TLS connection ends at the proxy and the app is reached over HTTP. Consume
// the forwarded scheme before HSTS/https redirection so an HTTPS request is not redirected again.
app.UseAtriumForwardedHeaders();

// An explicit ?lang= choice is persisted to the cookie and the singleton row before the request
// culture is resolved, so the redirect and every later request render in that language.
app.UseAtriumLanguageSelection();
app.UseRequestLocalization();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();

    // Blazor Server uses a WebSocket for the circuit. Traefik terminates TLS and forwards the
    // upgrade over HTTP; redirecting the upgrade breaks the WebSocket handshake (the client then
    // falls back to long polling). Keep the redirect for ordinary HTTP requests.
    app.UseWhen(
        context => !context.Request.Headers.Upgrade.Any(
            value => string.Equals(value, "websocket", StringComparison.OrdinalIgnoreCase)),
        branch => branch.UseHttpsRedirection());
}

// The status-code re-execution page is a Blazor page and therefore needs a session. API callers,
// the auth form endpoints and the Blazor circuit transport get their real status code instead of
// an HTML re-execution. The auth forms must keep their status: re-executing the rate limiter's 429
// at /not-found would redirect an anonymous caller to the login page and hide the throttle.
app.UseWhen(
    context => !context.Request.Path.StartsWithSegments("/api")
        && !context.Request.Path.StartsWithSegments("/auth")
        && !context.Request.Path.StartsWithSegments("/_blazor"),
    branch => branch.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true));

app.UseAuthentication();

// The MCP endpoint is a read-only external surface with its own bearer-token/loopback guard. Run
// that guard before the cookie gate. A caller it authorises becomes an authenticated machine
// principal, so the same cookie gate and endpoint [Authorize] fallback admit it without a browser
// cookie; a caller it rejects gets the guard's JSON 401, never a login redirect.
app.UseAtriumMcpAuthentication();

// The allowlist is deliberately small and visible: login, registration, health and static assets
// are the only places an anonymous request may reach. Machine endpoints (workers and the deploy
// drain) are also allowed through because each validates its own credential and returns 401.
app.Use(async (context, next) =>
{
    if (AtriumAuthPaths.AllowsAnonymous(context.Request.Path, context.Request.Method)
        || context.User.Identity?.IsAuthenticated == true)
    {
        await next();
        return;
    }

    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    var requested = context.Request.Path.StartsWithSegments("/auth")
        ? "/account"
        : context.Request.PathBase + context.Request.Path + context.Request.QueryString;
    var target = "/login?returnUrl=" + Uri.EscapeDataString(
        ReturnUrl.Normalize(requested, "/"));
    if (context.Request.Cookies.ContainsKey(securityOptions.CookieName))
    {
        target += "&expired=1";
    }

    context.Response.Redirect(target);
});

// SameSite=Lax already blocks the ordinary cross-site top-level POST. This second fence refuses
// an unsafe /api request whose Origin/Sec-Fetch-Site provenance names another origin, so a
// same-site page cannot submit a cookie-authenticated write. It runs after the cookie gate (an
// anonymous /api request keeps its 401) and skips the two machine surfaces, which validate their
// own deployment key or worker token. Requests with neither header are non-browser first-party
// callers and still reach endpoint authorization without a browser CSRF token.
app.UseAtriumApiCsrfGuard();

// Explicit UseAuthorization suppresses the framework's automatic global one and keeps the
// endpoint metadata (RequireAuthorization / AllowAnonymous) consistent with the gate above.
app.UseAuthorization();
app.UseRateLimiter();
app.UseAntiforgery();

// The MCP guard already runs before the cookie gate. Static assets and the health probe are the
// only app endpoints that are anonymous here; the MCP path is admitted by its own guard.
app.MapStaticAssets().AllowAnonymous();
app.MapGet("/api/health", () => Results.Ok(new { status = "ok", service = "agentatrium" }))
    .AllowAnonymous();
app.MapGet("/api/health/ready", async (
        DatabaseReadinessProbe readinessProbe,
        CancellationToken cancellationToken) =>
    {
        var readiness = await readinessProbe.CheckAsync(cancellationToken);
        var payload = new
        {
            status = readiness.Status,
            database = readiness.Status == DatabaseReadinessProbe.MigrationsPending
                ? "ok"
                : readiness.Status,
            migrations = readiness.AppliedMigrations,
            pending = readiness.PendingMigrations
        };
        return readiness.Ready
            ? Results.Ok(payload)
            : Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable);
    })
    .AllowAnonymous();

app.MapAuthApi();

// All human-facing control surfaces require the cookie. The maintenance API is a machine surface
// and checks its own deployment key; the worker API checks per-worker bearer tokens.
app.MapLoopApi();
app.MapTemporaryBoostApi();

// The deployment drain is called by the image deployer before a restart and by a new process at
// startup. It pauses every project loop app-wide and reports the work that is still live.
app.MapMaintenanceApi();

// Checkout preflight and explicit repair for the shared project checkout. The review gate refuses
// a stale merge target; this surface lets a human or watchdog inspect and sync it.
app.MapProjectSyncApi();

// Administrator-only project sharing and revocation. The group re-checks the admin role on every
// call; the project page only renders the same controls after the same check.
app.MapProjectMembershipApi();
app.MapTaskApi();
app.MapAuditApi();

// Administrator-only account administration: paginated users, global role changes and
// deactivation. A regular user is refused by the same server-side check on every call.
app.MapAdminUserApi();

app.MapReviewApi();
app.MapReviewEvidenceApi();
app.MapDesignPreviewApi();
app.MapDesignLivePreviewApi();
app.MapAutonomyReportApi();
app.MapKnowledgeApi();
app.MapKnowledgeCurationApi();

// The autonomy session review page is the only human decision surface: it reads the persisted
// report and posts approve / request changes / reject for one feature at a time. It sits behind
// the cookie gate above like every other human-facing route.
app.MapAutonomySessionReviewApi();

// Worker registration and heartbeat. Tokens are per worker, so the machine surface keeps its own
// bearer check; the registry UI is a human page behind the cookie gate.
app.UseWorkerCompletionBodyLimit();
app.MapWorkerApi();
app.MapAutonomyApi();

// Streamable HTTP MCP endpoint at the configured path (default /mcp). The catalog is read-only.
app.MapAtriumMcp();

// Each routable Razor component becomes its own endpoint, and the [Authorize] attribute from
// _Imports.razor becomes endpoint metadata. The endpoint is deliberately NOT marked anonymous:
// a page can only be reached anonymously when the page itself opts out with [AllowAnonymous]
// (only /login and /register do). The path gate above is the first layer; this endpoint
// authorization is the second, so widening the allowlist alone cannot expose a page.
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

/// <summary>Entry point marker for the integration test host.</summary>
public partial class Program;
