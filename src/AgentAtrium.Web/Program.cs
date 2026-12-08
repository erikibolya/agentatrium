using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Infrastructure.Processes;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Api;
using AgentAtrium.Web.Components;
using AgentAtrium.Web.Infrastructure;
using AgentAtrium.Web.Mcp;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.SignalR;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// Pasted attachments cross the circuit as base64 interop messages; the 32 KB default would tear
// the circuit down before the intake could attach the file or show its limit prompt. SignalR
// copies the global hub options into every hub, including the Blazor component hub.
builder.Services.Configure<HubOptions>(BlazorCircuitTransport.ConfigureHubOptions);

builder.Services.AddAtriumHttpsRedirection();
builder.Services.AddAtriumInfrastructure(builder.Configuration);
builder.Services.AddAtriumSupervisor(builder.Configuration);
builder.Services.AddAtriumLocalization();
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
builder.Services.AddScoped<TemporaryBoostService>();
builder.Services.AddScoped<IProjectDirectory, ProjectDirectory>();
builder.Services.AddScoped<ITaskService, TaskService>();
builder.Services.AddScoped<ITaskRetryService, TaskRetryService>();
builder.Services.AddScoped<TaskFailureExplanationService>();
builder.Services.AddScoped<ITaskFailureExplanationService>(services =>
    services.GetRequiredService<TaskFailureExplanationService>());
builder.Services.AddSingleton<IFailureViewerAccess, LocalAdminFailureViewerAccess>();
builder.Services.Configure<RemediationChatOptions>(
    builder.Configuration.GetSection(RemediationChatOptions.SectionName));
builder.Services.AddSingleton<IRemediationChatAgent, OpenCodeRemediationChatAgent>();
builder.Services.AddSingleton<IRemediationChatWorktreeGuard, WorktreeRemediationChatGuard>();
builder.Services.AddScoped<IRemediationChatService, RemediationChatService>();
builder.Services.AddScoped<ITaskIntakeService, TaskIntakeService>();
builder.Services.AddScoped<IProjectService, ProjectService>();
builder.Services.AddScoped<WorkerRegistryService>();
builder.Services.AddSingleton<WorkerCommandService>();
builder.Services.AddSingleton<IWorkerCommandBridge>(services => services.GetRequiredService<WorkerCommandService>());
builder.Services.AddSingleton<IWorkerOpenCodeLiveService, WorkerOpenCodeLiveService>();
builder.Services.AddSingleton<IWorkerEvidenceFiles, WorkerCommandEvidenceFiles>();
builder.Services.AddSingleton<WorkerOpenCodeRouter>();
builder.Services.AddSingleton<IOpenCodeRunApi>(services => services.GetRequiredService<WorkerOpenCodeRouter>());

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

var app = builder.Build();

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

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseAntiforgery();

// The MCP endpoint is a read-only external surface. The guard runs before the transport so an
// unauthenticated tools/list or tools/call never reaches a tool.
app.UseAtriumMcpAuthentication();

app.MapStaticAssets();
app.MapGet("/api/health", () => Results.Ok(new { status = "ok", service = "agentatrium" }));

// Loop control is a local/LAN control surface in M2. There is no authentication yet, so do not
// publish these endpoints to the internet before the M5 auth boundary exists.
app.MapLoopApi();

// The deployment drain is called by the image deployer before a restart and by a new process at
// startup. It pauses every project loop app-wide and reports the work that is still live.
app.MapMaintenanceApi();

// Checkout preflight and explicit repair for the shared project checkout. The review gate refuses
// a stale merge target; this surface lets a human or watchdog inspect and sync it.
app.MapProjectSyncApi();

// The review decision surface follows the same local/LAN rule: no app auth in M3, no public route.
app.MapReviewApi();

// Screenshot evidence is read-only and follows the same local/LAN boundary.
app.MapReviewEvidenceApi();

// Autonomy reports are generated and regenerated on the same local/LAN control surface. Public
// exposure waits for the M5 auth boundary.
app.MapAutonomyReportApi();

// The autonomy session review page is the only human decision surface: it reads the persisted
// report and posts approve / request changes / reject for one feature at a time. Same local/LAN
// rule as the other autonomy routes.
app.MapAutonomySessionReviewApi();

// Worker registration and heartbeat. Tokens are per worker; the registry UI is local/LAN only
// until the M5 auth boundary.
app.MapWorkerApi();

// Scheduled autonomy control. Start/stop/status only; the scheduler itself runs in the supervisor
// background worker and never bypasses the normal queue or review gate.
app.MapAutonomyApi();

// Streamable HTTP MCP endpoint at the configured path (default /mcp). The catalog is read-only.
app.MapAtriumMcp();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
