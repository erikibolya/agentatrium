using AgentAtrium.Core.Audit;
using AgentAtrium.Core.Autonomy;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Audit;
using AgentAtrium.Infrastructure.Autonomy;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Infrastructure.Design;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Infrastructure.Knowledge;
using AgentAtrium.Infrastructure.OpenCode;
using AgentAtrium.Infrastructure.Processes;
using AgentAtrium.Infrastructure.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Infrastructure;

public static class DependencyInjection
{
    public const string EventStreamHttpClientName = "opencode-event-stream";
    public const string RunApiHttpClientName = "opencode-run-api";

    public static IServiceCollection AddAtriumInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        // Hosted services such as DatabaseInitializer read deployment options from configuration.
        // The web host registers this; tests and host-only DI setups may not.
        services.TryAddSingleton(configuration);

        var connectionString = configuration.GetConnectionString("Atrium")
            ?? "Host=localhost;Port=5433;Database=agentatrium;Username=agentatrium;Password=agentatrium;Timeout=3";

        services.AddDbContextFactory<AtriumDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql =>
                npgsql.EnableRetryOnFailure(3, TimeSpan.FromSeconds(2), null)));

        // The loop store timestamps rows through TimeProvider so the supervisor can be driven by a
        // manual clock in tests. MaxLoopHours is the same configuration key the supervisor options
        // bind; the store needs it to stamp DeadlineAt on Start.
        services.TryAddSingleton(TimeProvider.System);
        var maxLoopHours = configuration.GetValue<int?>("Supervisor:MaxLoopHours")
            ?? (int)ProjectLoopStore.DefaultMaxLoopDuration.TotalHours;

        var maxInfrastructureFailures = configuration.GetValue<int?>("Supervisor:MaxInfrastructureFailures")
            ?? DapperTaskQueue.DefaultMaxInfrastructureFailures;

        // Stateless: the store, queue and worktree service only borrow the singleton context factory per call.
        services.AddSingleton(provider => new ProjectLoopStore(
            provider.GetRequiredService<IDbContextFactory<AtriumDbContext>>(),
            provider.GetRequiredService<TimeProvider>(),
            TimeSpan.FromHours(maxLoopHours > 0 ? maxLoopHours : ProjectLoopStore.DefaultMaxLoopDuration.TotalHours)));
        services.AddSingleton(provider => new SupervisorScheduleStore(
            provider.GetRequiredService<IDbContextFactory<AtriumDbContext>>(),
            provider.GetRequiredService<TimeProvider>()));
        // Fail closed when no worker/OpenCode bridge is registered: recovery cannot prove an
        // orphaned session stopped, so it marks the checkout unsafe instead of letting the next
        // attempt reuse it. The web host replaces this with the routing interrupter.
        services.TryAddSingleton<IRecoveredRunSessionInterrupter, UnavailableRecoveredRunSessionInterrupter>();
        services.AddSingleton<ITaskQueue>(provider => new DapperTaskQueue(
            provider.GetRequiredService<IDbContextFactory<AtriumDbContext>>(),
            provider.GetRequiredService<TimeProvider>(),
            maxInfrastructureFailures,
            provider.GetService<IRecoveredRunSessionInterrupter>()));
        services.AddSingleton<MaintenanceDrainStore>();
        services.AddSingleton<PlatformMaintenanceAuditStore>();
        services.AddSingleton<LanguageSettingStore>();
        services.AddSingleton<DatabaseReadinessProbe>();
        // One rule keeps a goal's persisted status in step with its children for both the
        // supervisor tick and every task lifecycle writer.
        services.AddSingleton<IGoalStatusReconciler, GoalStatusReconciler>();
        services.TryAddSingleton<AgentAtrium.Core.Localization.ILanguageSettingSource>(
            provider => provider.GetRequiredService<LanguageSettingStore>());
        services.TryAddSingleton(provider => new ProjectCheckoutMutationGate(
            provider.GetService<IWorktreeMutationAuthority>()));
        services.AddSingleton<IWorktreeService, GitWorktreeService>();
        services.AddSingleton<IRunEventSink, RunEventStore>();

        // Metrics thresholds are a durable singleton row with documented defaults.
        services.AddSingleton<MetricsSettingsStore>(provider => new MetricsSettingsStore(
            provider.GetRequiredService<IDbContextFactory<AtriumDbContext>>(),
            provider.GetRequiredService<TimeProvider>()));
        services.Configure<ReviewEvidenceOptions>(configuration.GetSection(ReviewEvidenceOptions.SectionName));
        services.TryAddSingleton<IWorkerEvidenceFiles, NullWorkerEvidenceFiles>();
        services.TryAddSingleton<AgentAtrium.Core.Workers.IWorkerDesignFiles, AgentAtrium.Core.Workers.NullWorkerDesignFiles>();
        services.AddSingleton<IReviewEvidenceStore, ReviewEvidenceStore>();
        services.AddScoped<IAutonomyReportService, AutonomyReportService>();

        // Knowledge curation is scoped: every operation reads the project scope from the caller
        // and never caches another project's rows.
        services.AddScoped<IKnowledgeCurationService, KnowledgeCurationService>();

        // The shared finding-to-task factory. Auto-create and the human selection surface both
        // resolve this singleton; it borrows a context per call and keeps no project state.
        services.TryAddSingleton<IAuditRemediationService, AuditRemediationService>();

        services.Configure<OpenCodeOptions>(configuration.GetSection("OpenCode"));
        services.AddHttpClient<IOpenCodeClient, OpenCodeClient>((sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<OpenCodeOptions>>().Value;
            OpenCodeHttpClientConfiguration.Configure(
                options,
                client,
                TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)));
        });

        services.AddHttpClient<IOpenCodeEventStream, OpenCodeEventStreamClient>(
            EventStreamHttpClientName,
            (sp, client) =>
            {
                var options = sp.GetRequiredService<IOptions<OpenCodeOptions>>().Value;
                // The event stream is long-lived; only cancellation may end a request.
                OpenCodeHttpClientConfiguration.Configure(options, client, Timeout.InfiniteTimeSpan);
            });

        services.AddHttpClient<IOpenCodeRunApi, OpenCodeRunApi>(
            RunApiHttpClientName,
            (sp, client) =>
            {
                var options = sp.GetRequiredService<IOptions<OpenCodeOptions>>().Value;
                // Run calls are bounded by per-call cancellation tokens and the wait deadline.
                OpenCodeHttpClientConfiguration.Configure(options, client, Timeout.InfiniteTimeSpan);
            });

        // The live projection is in-memory only (SPEC section 9): no schema, no run rows. The
        // board and the office both read this same projection through the dashboard snapshot.
        services.AddSingleton<IOpenCodeLiveState, OpenCodeLiveState>();
        services.Configure<OpenCodeLiveProjectionOptions>(
            configuration.GetSection("OpenCode:Projection"));
        services.AddSingleton<OpenCodeLiveProjection>();
        services.AddHostedService<OpenCodeLiveProjectionService>();

        services.AddHostedService<DatabaseInitializer>();

        // First-party accounts. The password hasher is ASP.NET Core Identity's PBKDF2 hasher; only
        // the hash is persisted. Bootstrap runs after the migration/seed and creates the first
        // admin only while the account table is empty.
        services.AddOptions<AtriumSecurityOptions>()
            .Bind(configuration.GetSection(AtriumSecurityOptions.SectionName))
            .Validate(
                options => options.SessionHours > 0 && options.RememberMeDays > 0,
                "AgentAtrium:Security session and remember-me lifetimes must be positive.")
            .Validate(
                options => (!options.BootstrapAdmin.Enabled && !options.BootstrapAdmin.RecoveryEnabled)
                    || (!string.IsNullOrWhiteSpace(options.BootstrapAdmin.Email)
                        && !string.IsNullOrWhiteSpace(options.BootstrapAdmin.Password)),
                "AgentAtrium:Security:BootstrapAdmin email and password are required when bootstrap or recovery is enabled.")
            .ValidateOnStart();
        services.TryAddSingleton<IPasswordHasher<Account>, PasswordHasher<Account>>();
        services.AddSingleton<AccountManager>();
        services.AddHostedService<AdminBootstrapService>();

        // Ends every autonomy session window in a durable report even when no caller reads it.
        // The sweep is idempotent, so a manual read or a future runner generating the same report
        // does not create a duplicate version.
        services.AddHostedService<AutonomyReportWindowService>();

        services.AddSingleton(new CommandRunnerOptions());
        services.AddSingleton<ICommandRunner, ProcessCommandRunner>();

        // Design Studio artifacts and adapters. The renderer is a separate process; the store and
        // the adapter run in the app, the artifact folder is outside the repository.
        services.Configure<DesignStudioOptions>(configuration.GetSection(DesignStudioOptions.SectionName));
        services.AddSingleton<IDesignArtifactStore, DesignArtifactStore>();
        services.AddSingleton<DesignRendererSandbox>();
        services.AddSingleton<IProjectDesignAdapter, BlazorStaticDesignAdapter>();
        services.AddSingleton<IProjectDesignAdapter, StaticHtmlDesignAdapter>();
        services.AddSingleton(provider => new DesignAdapterRegistry(
            provider.GetServices<IProjectDesignAdapter>(),
            provider.GetRequiredService<IOptions<DesignStudioOptions>>().Value));
        services.AddSingleton<DesignRenderEngine>();

        // The on-demand live preview host. It starts an isolated preview-only container with an
        // internal network and a separate database; without a configured host the studio keeps the
        // static snapshot and never offers a live action.
        services.AddSingleton<IDesignPreviewProcessRunner, SystemDesignPreviewProcessRunner>();
        services.AddSingleton<IProjectDesignPreviewHost, DockerDesignPreviewHost>();

        // Project knowledge is a durable, project-scoped store. Prompt construction is bounded and
        // deterministic; embeddings are optional and a disabled/unreachable provider degrades to
        // full-text instead of failing a run. Hybrid retrieval fuses PostgreSQL full-text with
        // optional portable vectors, and both stores share one embedding configuration.
        services.Configure<KnowledgeRetrievalOptions>(
            configuration.GetSection(KnowledgeRetrievalOptions.SectionName));
        services.Configure<KnowledgeEmbeddingOptions>(
            configuration.GetSection(KnowledgeEmbeddingOptions.SectionName));
        services.AddHttpClient<IEmbeddingClient, HttpEmbeddingClient>((sp, client) =>
        {
            var embeddingOptions = sp.GetRequiredService<IOptions<KnowledgeEmbeddingOptions>>().Value;
            if (Uri.TryCreate(embeddingOptions.BaseUrl, UriKind.Absolute, out var baseUrl))
            {
                client.BaseAddress = baseUrl;
            }

            client.Timeout = TimeSpan.FromSeconds(Math.Max(1, embeddingOptions.TimeoutSeconds));
        });
        services.AddScoped<IKnowledgeRetrievalService, KnowledgeRetrievalService>();
        services.Configure<KnowledgeOptions>(configuration.GetSection(KnowledgeOptions.SectionName));
        services.AddHttpClient<IEmbeddingProvider, HttpEmbeddingProvider>((sp, client) =>
        {
            var embeddingOptions = sp.GetRequiredService<IOptions<KnowledgeEmbeddingOptions>>().Value;
            if (Uri.TryCreate(embeddingOptions.BaseUrl, UriKind.Absolute, out var baseUrl))
            {
                client.BaseAddress = baseUrl;
            }

            client.Timeout = TimeSpan.FromSeconds(Math.Max(1, embeddingOptions.TimeoutSeconds));
        });
        // The service is stateless apart from the singleton factory, clock, options and logger, so
        // it is a singleton. That keeps the singleton supervisor loop able to resolve the transient
        // executor without a scoped-service validation failure.
        services.AddSingleton<KnowledgeService>();
        services.AddSingleton<IKnowledgeService>(provider => provider.GetRequiredService<KnowledgeService>());

        // Post-run extraction is deterministic, opt-in and idempotent. It is a singleton for the
        // same reason: the executor and the reviewer gate are resolved from the supervisor loop.
        services.Configure<KnowledgeExtractionOptions>(
            configuration.GetSection(KnowledgeExtractionOptions.SectionName));
        services.AddSingleton<IKnowledgeProposalExtractor, KnowledgeProposalExtractor>();

        // The one trusted non-human writer of active guideline documents. It owns only the four
        // stable keys and never calls the human approval methods; every other machine writer stays
        // on the propose-only path.
        services.Configure<KnowledgeAutoCurationOptions>(
            configuration.GetSection(KnowledgeAutoCurationOptions.SectionName));
        services.AddSingleton<KnowledgeAutoCurator>();
        services.AddSingleton<IKnowledgeAutoCurator>(provider =>
            provider.GetRequiredService<KnowledgeAutoCurator>());

        return services;
    }
}
