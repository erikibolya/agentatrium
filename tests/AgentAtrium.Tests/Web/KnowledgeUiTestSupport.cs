using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Knowledge;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// A deterministic project access decision for knowledge rendering tests. The same server-side
/// service the page reads is what hides or shows admin/reviewer controls.
/// </summary>
internal sealed class StubKnowledgeAccess : IProjectAccess
{
    public bool IsAdmin { get; set; }

    public bool CanReview { get; set; }

    public Guid? AccountId { get; set; }

    public ProjectAccessError? Denied { get; set; }

    public Task<ProjectAccessDecision> CheckAsync(
        Guid projectId,
        ProjectCapability capability,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Denied is { } error
            ? ProjectAccessDecision.Denied(error, projectId)
            : ProjectAccessDecision.AllowedAccess(projectId, IsAdmin, CanReview));

    public Task<ProjectAccessDecision> CheckRunAsync(
        Guid runId,
        ProjectCapability capability,
        CancellationToken cancellationToken = default) =>
        CheckAsync(Guid.Empty, capability, cancellationToken);

    public Task<ProjectAccessDecision> CheckAutonomySessionAsync(
        Guid sessionId,
        ProjectCapability capability,
        CancellationToken cancellationToken = default) =>
        CheckAsync(Guid.Empty, capability, cancellationToken);

    public Task<bool> IsAdminAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(IsAdmin);

    public Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(AccountId);

    public Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlySet<Guid>?>(null);
}

internal sealed class StubCurrentAccount(Guid? accountId, bool machine = false) : ICurrentAccount
{
    public Guid? AccountId { get; set; } = accountId;

    public bool Machine { get; set; } = machine;

    public Task<CurrentAccountIdentity?> GetAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<CurrentAccountIdentity?>(
            AccountId is null && !Machine
                ? null
                : new CurrentAccountIdentity(AccountId, Machine));
}

internal static class KnowledgeUiTestSupport
{
    public static ServiceProvider CreateProvider(
        IDbContextFactory<AtriumDbContext> factory,
        IProjectAccess? access = null,
        ICurrentAccount? currentAccount = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new KnowledgeTestHostEnvironment());
        services.AddRazorComponents();
        services.AddSingleton(factory);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<AgentAtrium.Core.Knowledge.IKnowledgeCurationService>(
            new KnowledgeCurationService(factory, TimeProvider.System));
        if (access is not null)
        {
            services.AddSingleton(access);
        }

        services.AddSingleton<ICurrentAccount>(
            currentAccount ?? new StubCurrentAccount(null, machine: true));
        services.AddSingleton<KnowledgeAccessService>();
        services.AddSingleton<KnowledgeQueryService>();
        services.AddSingleton<KnowledgeCurationUiService>();
        services.AddSingleton<IProjectDirectory>(new EmptyProjectDirectory());
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new FakeJSRuntime());
        services.AddSingleton(new SupervisorSignal(TimeProvider.System));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton<IOptions<SupervisorOptions>>(Options.Create(new SupervisorOptions
        {
            ReviewerRoleName = "Reviewer"
        }));
        services.AddSingleton<ProjectSettingsService>();
        services.AddSingleton(new MetricsSettingsStore(factory, TimeProvider.System));
        services.AddSingleton<IMetricsService>(sp => new MetricsService(
            factory,
            sp.GetRequiredService<MetricsSettingsStore>(),
            TimeProvider.System));
        services.AddSingleton<IProjectLifecycleService>(new UnavailableLifecycleService());
        return services.BuildServiceProvider();
    }

    public static async Task<string> RenderAsync<TComponent>(
        ServiceProvider provider,
        Dictionary<string, object?> parameters,
        string? uri = null)
        where TComponent : IComponent
    {
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var view = ParameterView.FromDictionary(parameters);
            var output = await renderer.RenderComponentAsync<TComponent>(view);
            return output.ToHtmlString();
        });
    }

    public static async Task<Account> AddAccountAsync(
        IDbContextFactory<AtriumDbContext> factory,
        AccountRole role,
        string displayName)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var account = new Account
        {
            DisplayName = displayName,
            Email = $"{displayName.Replace(' ', '-')}-{suffix}@example.com",
            NormalizedEmail = $"{displayName.Replace(' ', '-')}-{suffix}@example.com".ToLowerInvariant(),
            PasswordHash = "test-hash",
            SecurityStamp = suffix,
            Role = role
        };
        await using var db = await factory.CreateDbContextAsync();
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        return account;
    }

    private sealed class KnowledgeTestHostEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "AgentAtrium.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = string.Empty;
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
