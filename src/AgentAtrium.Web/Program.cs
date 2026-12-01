using AgentAtrium.Infrastructure;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Components;
using AgentAtrium.Web.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddAtriumInfrastructure(builder.Configuration);
builder.Services.AddSingleton<SupervisorState>();
builder.Services.AddHostedService<SupervisorWorker>();
builder.Services.AddScoped<DashboardService>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
    app.UseHttpsRedirection();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseAntiforgery();

app.MapStaticAssets();
app.MapGet("/api/health", () => Results.Ok(new { status = "ok", service = "agentatrium" }));
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
