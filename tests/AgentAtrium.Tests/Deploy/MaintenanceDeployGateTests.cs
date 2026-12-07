using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Tests.Deploy;

/// <summary>
/// The deploy gate contract. The CI trigger must drain the app before it asks Komodo to restart
/// the container, wait for the new process to resume the loops, and fail closed when the drain is
/// not ready. The shell self-test covers the report parsing the gate depends on.
/// </summary>
public sealed class MaintenanceDeployGateTests
{
    [Fact]
    public void CiWorkflow_PassesTheDrainGateConfigurationToTheTrigger()
    {
        var workflow = ReadRepoFile(".github/workflows/ci.yml");

        Assert.Contains("ATRIUM_MAINTENANCE_URL: ${{ secrets.ATRIUM_MAINTENANCE_URL }}", workflow);
        Assert.Contains(
            "ATRIUM_MAINTENANCE_TIMEOUT_SECONDS: ${{ vars.ATRIUM_MAINTENANCE_TIMEOUT_SECONDS }}",
            workflow);
        Assert.Contains(
            "run: bash deploy/komodo/atrium-maintenance.sh --self-test",
            workflow);
    }

    [Fact]
    public void TriggerScript_DrainsBeforeTheWebhookAndWaitsForTheResume()
    {
        var trigger = ReadRepoFile("deploy/komodo/trigger-auto-update.sh");

        var drain = trigger.IndexOf("bash \"$maintenance_script\" drain", StringComparison.Ordinal);
        var webhook = trigger.IndexOf("--request POST \"$url\"", StringComparison.Ordinal);
        var resume = trigger.IndexOf("wait-resumed", StringComparison.Ordinal);

        Assert.True(drain >= 0, "The trigger must call the drain gate.");
        Assert.True(webhook > drain, "The drain must run before the Komodo webhook.");
        Assert.True(resume > webhook, "The new app resume must be observed after the deploy trigger.");
        Assert.Contains("ATRIUM_MAINTENANCE_URL", trigger);
        Assert.Contains("atrium-maintenance.sh", trigger);
        Assert.Contains("abort", trigger);
        Assert.Contains("not ready", trigger);
    }

    [Fact]
    public void MaintenanceScript_UsesTheDrainStatusAbortAndResumeEndpoints()
    {
        var script = ReadRepoFile("deploy/komodo/atrium-maintenance.sh");

        foreach (var token in new[]
                 {
                     "/api/maintenance/drain",
                     "/api/maintenance/status",
                     "/api/maintenance/abort",
                     "/api/maintenance/resume",
                     "TimedOut",
                     "reviewerSessionCount",
                     "activeRunCount",
                     "wait_resumed",
                     "--self-test",
                     "return 3"
                 })
        {
            Assert.Contains(token, script, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void MaintenanceScript_ParsingSelfTestPasses()
    {
        var result = RunScript("deploy/komodo/atrium-maintenance.sh", ["--self-test"]);

        Assert.True(
            result.ExitCode == 0,
            $"Atrium maintenance parsing self-test failed.{Environment.NewLine}{result.Stdout}{result.Stderr}");
        Assert.Contains("self-test passed", result.Stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MaintenanceScript_WithNoUrlFailsClosed()
    {
        var result = RunScript(
            "deploy/komodo/atrium-maintenance.sh",
            ["drain"],
            new Dictionary<string, string>
            {
                ["ATRIUM_MAINTENANCE_URL"] = string.Empty,
                ["ATRIUM_MAINTENANCE_ENABLED"] = "true"
            });

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("ATRIUM_MAINTENANCE_URL is not set", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MaintenanceScript_CallsDrainAndWaitsForResumeAgainstTheRealHttpApi()
    {
        await using var app = await FakeMaintenanceApp.StartAsync(drainState: "Ready", statusState: "Resumed");

        var drain = RunScript(
            "deploy/komodo/atrium-maintenance.sh",
            ["drain"],
            app.Environment(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, drain.ExitCode);
        Assert.Contains("ready", drain.Stdout, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(app.Calls, call => call == "POST /api/maintenance/drain");

        var resumed = RunScript(
            "deploy/komodo/atrium-maintenance.sh",
            ["wait-resumed"],
            app.Environment(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, resumed.ExitCode);
        Assert.Contains("resumed", resumed.Stdout, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(app.Calls, call => call == "GET /api/maintenance/status");
    }

    [Fact]
    public async Task MaintenanceScript_AbortsTheGateWhenTheDrainTimesOut()
    {
        await using var app = await FakeMaintenanceApp.StartAsync(
            drainState: "TimedOut",
            statusState: "TimedOut");

        var result = RunScript(
            "deploy/komodo/atrium-maintenance.sh",
            ["drain"],
            app.Environment(TimeSpan.FromSeconds(5)));

        Assert.True(
            result.ExitCode == 3,
            $"Expected the drain gate to deny the deploy. stdout: {result.Stdout} stderr: {result.Stderr}");
        Assert.Contains("timed out", result.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(app.Calls, call => call == "POST /api/maintenance/drain");
        Assert.Contains(app.Calls, call => call == "POST /api/maintenance/abort");
        Assert.Contains("aborted", result.Stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TriggerScript_AbortsTheDrainWhenTheWebhookCannotBeSent()
    {
        // A drain that succeeded followed by a webhook that never reaches Komodo is an aborted
        // deploy: the loops must be resumed instead of staying paused until someone notices.
        await using var app = await FakeMaintenanceApp.StartAsync(
            drainState: "Ready",
            statusState: "Resumed");

        var environment = new Dictionary<string, string>(app.Environment(TimeSpan.FromSeconds(5)))
        {
            ["KOMODO_AUTO_UPDATE_ENABLED"] = "true",
            ["KOMODO_AUTO_UPDATE_WEBHOOK_URL"] = "http://127.0.0.1:1/komodo",
            ["KOMODO_AUTO_UPDATE_WEBHOOK_SECRET"] = "test-secret"
        };

        var result = RunScript("deploy/komodo/trigger-auto-update.sh", [], environment);

        // The publish job must stay green: a missed deploy is a warning, not a failed build.
        Assert.Equal(0, result.ExitCode);
        Assert.Contains(app.Calls, call => call == "POST /api/maintenance/drain");
        Assert.Contains(app.Calls, call => call == "POST /api/maintenance/abort");
        Assert.Contains("aborted", result.Stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Runbook_DocumentsTheKomodoWiringAndTimeoutAbortBehaviour()
    {
        var runbook = ReadRepoFile("deploy/komodo/drain-before-deploy.md");

        foreach (var token in new[]
                 {
                     "ATRIUM_MAINTENANCE_URL",
                     "ATRIUM_MAINTENANCE_TIMEOUT_SECONDS",
                     "/api/maintenance/drain",
                     "/api/maintenance/status",
                     "/api/maintenance/abort",
                     "TimedOut",
                     "Komodo",
                     "startup",
                     "reviewer session",
                     "single app replica"
                 })
        {
            Assert.Contains(token, runbook, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Loopback Kestrel host that answers the maintenance contract. The shell script is the code
    /// under test: this proves the deployer actually calls drain, parses the state and aborts on a
    /// timeout instead of only matching strings in the file.
    /// </summary>
    private sealed class FakeMaintenanceApp : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly List<string> _calls = [];

        private FakeMaintenanceApp(WebApplication app, string drainState, string statusState)
        {
            _app = app;
            DrainState = drainState;
            StatusState = statusState;
        }

        public string DrainState { get; }
        public string StatusState { get; }
        public string BaseUrl { get; private set; } = string.Empty;

        public IReadOnlyList<string> Calls
        {
            get
            {
                lock (_calls)
                {
                    return _calls.ToArray();
                }
            }
        }

        public IReadOnlyDictionary<string, string> Environment(TimeSpan timeout) => new Dictionary<string, string>
        {
            ["ATRIUM_MAINTENANCE_URL"] = BaseUrl,
            ["ATRIUM_MAINTENANCE_ENABLED"] = "true",
            ["ATRIUM_MAINTENANCE_ACTOR"] = "deploy-gate-test",
            ["ATRIUM_MAINTENANCE_TIMEOUT_SECONDS"] = Math.Max(1, (int)timeout.TotalSeconds).ToString(),
            ["ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS"] = Math.Max(1, (int)timeout.TotalSeconds).ToString(),
            ["ATRIUM_MAINTENANCE_POLL_SECONDS"] = "1"
        };

        public static async Task<FakeMaintenanceApp> StartAsync(string drainState, string statusState)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Development"
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();

            var app = builder.Build();
            var fake = new FakeMaintenanceApp(app, drainState, statusState);

            app.MapPost("/api/maintenance/drain", () =>
            {
                fake.Record("POST /api/maintenance/drain");
                var ready = string.Equals(fake.DrainState, "Ready", StringComparison.Ordinal);
                return Results.Json(
                    new
                    {
                        state = fake.DrainState,
                        activeRunCount = ready ? 0 : 1,
                        reviewerSessionCount = 0,
                        message = ready
                            ? "No active run or reviewer session remains."
                            : "Drain timed out with one active run."
                    },
                    statusCode: ready ? StatusCodes.Status200OK : StatusCodes.Status409Conflict);
            });

            app.MapGet("/api/maintenance/status", () =>
            {
                fake.Record("GET /api/maintenance/status");
                return Results.Json(new
                {
                    state = fake.StatusState,
                    activeRunCount = 0,
                    reviewerSessionCount = 0,
                    message = "status"
                });
            });

            app.MapPost("/api/maintenance/abort", () =>
            {
                fake.Record("POST /api/maintenance/abort");
                return Results.Json(new
                {
                    state = "Aborted",
                    activeRunCount = 1,
                    reviewerSessionCount = 0,
                    message = "Deploy aborted; loops resumed."
                });
            });

            await app.StartAsync();
            var address = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()!
                .Addresses
                .Single();
            fake.BaseUrl = new Uri(address).GetLeftPart(UriPartial.Authority);
            return fake;
        }

        private void Record(string call)
        {
            lock (_calls)
            {
                _calls.Add(call);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private static (int ExitCode, string Stdout, string Stderr) RunScript(
        string relativePath,
        string[] arguments,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var bash = FindBash();
        Assert.True(bash is not null, "The deploy scripts need bash (Git Bash on Windows).");

        var start = new ProcessStartInfo(bash!)
        {
            WorkingDirectory = RepoRoot(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(relativePath);
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                start.Environment[key] = value;
            }
        }

        using var process = Process.Start(start);
        Assert.NotNull(process);
        var stdout = process!.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout, stderr);
    }

    private static string? FindBash()
    {
        if (!OperatingSystem.IsWindows())
        {
            return "bash";
        }

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                 .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!directory.Contains("Git", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var candidate = Path.Combine(directory, "bash.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        foreach (var candidate in new[]
                 {
                     @"C:\Program Files\Git\bin\bash.exe",
                     @"C:\Program Files\Git\usr\bin\bash.exe",
                     @"C:\Program Files (x86)\Git\bin\bash.exe",
                 })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "AgentAtrium.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory!.FullName;
    }

    private static string ReadRepoFile(string relativePath)
    {
        var path = Path.Combine(RepoRoot(), relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"Expected repository file {relativePath} at {path}.");
        return File.ReadAllText(path);
    }
}
