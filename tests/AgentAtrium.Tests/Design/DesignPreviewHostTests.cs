using AgentAtrium.Core.Design;
using AgentAtrium.Infrastructure.Design;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Design;

/// <summary>
/// D5 security: the live preview container is isolated from production. It runs on an internal
/// network with a loopback-only published port, a read-only root, dropped capabilities and a
/// non-root user, receives only a preview database with a <c>{database}</c> placeholder, and the
/// host refuses a preview template that is the application connection string.
/// </summary>
public sealed class DesignPreviewHostTests
{
    private const string ProductionConnection =
        "Host=production-db;Database=agentatrium;Username=atrium;Password=production-secret";
    private const string PreviewTemplate =
        "Host=preview-db;Database={database};Username=preview;Password=preview-only";

    [Fact]
    public void DS18_PlanHasNoProductionSecretsNoOutboundNetworkAndALoopbackPort()
    {
        var configuration = Configuration();
        var options = Options.Create(PreviewOptions());
        var runner = new FakeRunner();
        var host = new DockerDesignPreviewHost(options, configuration, runner);

        Assert.True(host.IsAvailable);
        var request = Request();
        var plan = DockerDesignPreviewHost.BuildPlan(
            request,
            PreviewTemplate,
            "docker-test");

        Assert.Equal("docker-test", plan.Executable);
        Assert.Contains("run", plan.Arguments);
        Assert.Contains("--detach", plan.Arguments);
        Assert.Contains("--network", plan.Arguments);
        Assert.Contains("atrium-design-preview", plan.Arguments);
        Assert.DoesNotContain("host", plan.Arguments);
        Assert.Contains("--read-only", plan.Arguments);
        Assert.Contains("--cap-drop", plan.Arguments);
        Assert.Contains("ALL", plan.Arguments);
        Assert.Contains("--security-opt", plan.Arguments);
        Assert.Contains("no-new-privileges", plan.Arguments);
        Assert.Contains("--user", plan.Arguments);
        Assert.Contains("65534:65534", plan.Arguments);
        Assert.Contains("--publish", plan.Arguments);
        Assert.Contains("127.0.0.1:4567:8080", plan.Arguments);

        // The isolated instance gets a read-only artifact copy, not the source tree or workspace.
        Assert.Contains("--mount", plan.Arguments);
        Assert.Contains(
            plan.Arguments,
            argument => argument.StartsWith("type=bind,source=D:/atrium/designs/study/variant", StringComparison.Ordinal)
                && argument.Contains("target=/preview", StringComparison.Ordinal)
                && argument.EndsWith(",readonly", StringComparison.Ordinal));
        Assert.Equal("/preview", plan.Environment["ATRIUM_PREVIEW_ARTIFACT"]);
        Assert.Contains(
            "ConnectionStrings__Atrium=" + PreviewTemplate.Replace("{database}", request.PreviewDatabaseName),
            plan.Arguments);

        // The isolated instance receives the preview database only; the production connection
        // string never appears in the plan or its environment.
        Assert.DoesNotContain(
            plan.Arguments,
            argument => argument.Contains("production-secret", StringComparison.Ordinal));
        Assert.Equal(
            PreviewTemplate.Replace("{database}", request.PreviewDatabaseName),
            plan.Environment["ConnectionStrings__Atrium"]);
        Assert.DoesNotContain(
            plan.Environment.Values,
            value => value.Contains(ProductionConnection, StringComparison.Ordinal)
                || value.Contains("production-secret", StringComparison.Ordinal));
        Assert.Equal(request.PreviewDatabaseName, plan.PreviewDatabase);
        Assert.StartsWith("atrium_dp_", plan.PreviewDatabase, StringComparison.Ordinal);
    }

    [Fact]
    public void DS18_PreviewDatabaseMustBeSeparateFromProduction()
    {
        var configuration = Configuration();
        Assert.True(DockerDesignPreviewHost.IsPreviewDatabaseIsolated(PreviewTemplate, configuration));
        Assert.False(DockerDesignPreviewHost.IsPreviewDatabaseIsolated(ProductionConnection, configuration));
        Assert.False(DockerDesignPreviewHost.IsPreviewDatabaseIsolated(
            "Host=preview-db;Database=agentatrium;Username=preview;Password=preview-only",
            configuration));

        // Reusing the production password under another database name is still a production
        // secret leak and is refused.
        Assert.False(DockerDesignPreviewHost.IsPreviewDatabaseIsolated(
            "Host=production-db;Database={database};Username=preview;Password=production-secret",
            configuration));
        Assert.False(DockerDesignPreviewHost.IsPreviewDatabaseIsolated(null, configuration));

        // A host configured with the production string is not available at all.
        var options = Options.Create(new DesignStudioOptions
        {
            LivePreviewEnabled = true,
            PreviewSigningKey = new string('k', 32),
            PreviewDatabaseConnection = ProductionConnection,
            PreviewImage = "agentatrium-design-preview:test"
        });
        var host = new DockerDesignPreviewHost(options, configuration, new FakeRunner());
        Assert.False(host.IsAvailable);
    }

    [Fact]
    public async Task DS18_HostCreatesTheInternalNetworkStartsAndStopsTheInstance()
    {
        var runner = new FakeRunner
        {
            ExitCodes =
            {
                ["network inspect"] = 1,
                ["network create"] = 0,
                ["run"] = 0,
                ["rm"] = 0
            }
        };
        var host = new DockerDesignPreviewHost(
            Options.Create(PreviewOptions()),
            Configuration(),
            runner);

        var started = await host.StartAsync(Request());
        Assert.True(started.Succeeded, started.Error);
        Assert.Equal("atrium-design-preview-test", started.InstanceId);
        Assert.Equal("http://127.0.0.1:4567", started.InstanceUrl);
        Assert.Equal(3, runner.Calls.Count);
        Assert.Contains(runner.Calls, call => call.Contains("network inspect"));
        Assert.Contains(runner.Calls, call => call.Contains("network create --internal"));
        Assert.Contains(runner.Calls, call => call.Contains("run"));

        var stopped = await host.StopAsync(started.InstanceId);
        Assert.True(stopped.Succeeded);
        Assert.Contains(runner.Calls, call => call.Contains("rm --force atrium-design-preview-test"));

        // An instance id that could be an argument injection is never passed to the CLI.
        var before = runner.Calls.Count;
        var refused = await host.StopAsync("; rm -rf /");
        Assert.False(refused.Succeeded);
        Assert.Equal(before, runner.Calls.Count);
    }

    [Fact]
    public async Task DS18_AStopFailureIsReportedSoTheReaperCanRetry()
    {
        var runner = new FakeRunner { ExitCodes = { ["rm"] = 1 } };
        var host = new DockerDesignPreviewHost(
            Options.Create(PreviewOptions()),
            Configuration(),
            runner);

        var failed = await host.StopAsync("atrium-design-preview-test");
        Assert.False(failed.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(failed.Error));

        // An already removed container is the desired state, not a failed cleanup.
        var alreadyGone = new FakeRunner
        {
            ExitCodes = { ["rm"] = 1 },
            StandardError = "Error response from daemon: No such container: atrium-design-preview-test"
        };
        var goneHost = new DockerDesignPreviewHost(
            Options.Create(PreviewOptions()),
            Configuration(),
            alreadyGone);
        Assert.True((await goneHost.StopAsync("atrium-design-preview-test")).Succeeded);
    }

    private static DesignStudioOptions PreviewOptions() => new()
    {
        LivePreviewEnabled = true,
        PreviewSigningKey = new string('k', 32),
        PreviewDatabaseConnection = PreviewTemplate,
        PreviewImage = "agentatrium-design-preview:test",
        PreviewNetwork = "atrium-design-preview",
        PreviewBindAddress = "127.0.0.1",
        PreviewDockerPath = "docker-test"
    };

    private static IConfiguration Configuration() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Atrium"] = ProductionConnection
            })
            .Build();

    private static DesignPreviewLaunchRequest Request() => new(
        Guid.Parse("11111111-1111-4111-8111-111111111111"),
        Guid.Parse("22222222-2222-4222-8222-222222222222"),
        Guid.Parse("33333333-3333-4333-8333-333333333333"),
        Guid.Parse("44444444-4444-4444-8444-444444444444"),
        1,
        "atrium-design-preview-test",
        "agentatrium-design-preview:test",
        "atrium-design-preview",
        "127.0.0.1",
        4567,
        "atrium_dp_test",
        PreviewTemplate,
        "D:/atrium/designs/study/variant",
        new DateTimeOffset(2026, 12, 10, 13, 0, 0, TimeSpan.Zero),
        "512m",
        "1",
        128);

    private sealed class FakeRunner : IDesignPreviewProcessRunner
    {
        public List<string> Calls { get; } = [];
        public Dictionary<string, int> ExitCodes { get; } = new(StringComparer.Ordinal);
        public string StandardError { get; set; } = string.Empty;

        public Task<DesignPreviewProcessResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default)
        {
            var call = executable + " " + string.Join(' ', arguments);
            Calls.Add(call);
            var key = ExitCodes.Keys.FirstOrDefault(candidate => call.Contains(candidate, StringComparison.Ordinal));
            var exitCode = key is null ? 0 : ExitCodes[key];
            return Task.FromResult(new DesignPreviewProcessResult(
                exitCode,
                string.Empty,
                exitCode == 0 ? string.Empty : StandardError));
        }
    }
}
