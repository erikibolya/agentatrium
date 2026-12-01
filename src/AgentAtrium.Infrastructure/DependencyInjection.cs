using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Infrastructure.OpenCode;
using AgentAtrium.Infrastructure.Processes;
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

        // Stateless: the store, queue and worktree service only borrow the singleton context factory per call.
        services.AddSingleton(provider => new ProjectLoopStore(
            provider.GetRequiredService<IDbContextFactory<AtriumDbContext>>(),
            provider.GetRequiredService<TimeProvider>(),
            TimeSpan.FromHours(maxLoopHours > 0 ? maxLoopHours : ProjectLoopStore.DefaultMaxLoopDuration.TotalHours)));
        services.AddSingleton<ITaskQueue, DapperTaskQueue>();
        services.AddSingleton<IWorktreeService, GitWorktreeService>();
        services.AddSingleton<IRunEventSink, RunEventStore>();

        services.Configure<OpenCodeOptions>(configuration.GetSection("OpenCode"));
        services.AddHttpClient<IOpenCodeClient, OpenCodeClient>((sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<OpenCodeOptions>>().Value;
            client.BaseAddress = new Uri(options.BaseUrl);
            client.Timeout = TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds));
        });

        services.AddHttpClient<IOpenCodeEventStream, OpenCodeEventStreamClient>(
            EventStreamHttpClientName,
            (sp, client) =>
            {
                var options = sp.GetRequiredService<IOptions<OpenCodeOptions>>().Value;
                client.BaseAddress = new Uri(options.BaseUrl);
                // The event stream is long-lived; only cancellation may end a request.
                client.Timeout = Timeout.InfiniteTimeSpan;
            });

        services.AddHttpClient<IOpenCodeRunApi, OpenCodeRunApi>(
            RunApiHttpClientName,
            (sp, client) =>
            {
                var options = sp.GetRequiredService<IOptions<OpenCodeOptions>>().Value;
                client.BaseAddress = new Uri(options.BaseUrl);
                // Run calls are bounded by per-call cancellation tokens and the wait deadline.
                client.Timeout = Timeout.InfiniteTimeSpan;
            });

        services.AddHostedService<DatabaseInitializer>();

        services.AddSingleton(new CommandRunnerOptions());
        services.AddSingleton<ICommandRunner, ProcessCommandRunner>();

        return services;
    }
}
