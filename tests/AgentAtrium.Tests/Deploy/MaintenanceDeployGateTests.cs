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
/// The deploy gate contract. The CI workflow must drain the app BEFORE it publishes the image, so
/// a denied drain leaves no new digest for the scheduled Komodo Global Auto Update to pull. The
/// shell scripts are exercised against a loopback HTTP app: the drain must be called, a denial must
/// abort without waking Komodo, and a deploy that never published an image must release the drain.
/// </summary>
public sealed class MaintenanceDeployGateTests
{
    [Fact]
    public void CiWorkflow_DrainsBeforePublishingTheImage()
    {
        var workflow = ReadRepoFile(".github/workflows/ci.yml");

        var drain = workflow.IndexOf("name: Drain active Atrium work before publishing", StringComparison.Ordinal);
        var build = workflow.IndexOf("name: Build image", StringComparison.Ordinal);
        var push = workflow.IndexOf("name: Push image", StringComparison.Ordinal);
        var trigger = workflow.IndexOf("name: Trigger Komodo auto-update", StringComparison.Ordinal);

        Assert.True(drain >= 0, "The workflow must run the app-wide drain in publish-image.");
        Assert.True(build > drain, "The image build must run AFTER the drain.");
        Assert.True(push > build, "The publish must happen only after a successful build.");
        Assert.True(trigger > push, "The Komodo trigger must run after the image was pushed.");

        var drainStep = workflow[drain..build];
        Assert.DoesNotContain("continue-on-error", drainStep);
        Assert.Contains("atrium-maintenance.sh drain", drainStep);
        // The gate is app-wide for every publish, not dev only. A main/tag publish must not leave
        // an ungated digest for an auto-pulling stable stack to restart mid-run.
        Assert.DoesNotContain("if: github.ref", drainStep);
        Assert.Contains("every publish", workflow, StringComparison.Ordinal);

        // Nothing may publish the image before the drain. If a push action or a raw docker push
        // ran earlier, a denied drain would leave a fresh digest for the 15-minute Komodo Global
        // Auto Update to pull, which is the exact restart this gate exists to prevent.
        var beforeDrain = workflow[..drain];
        Assert.DoesNotContain("docker/build-push-action", beforeDrain);
        Assert.DoesNotContain("docker push", beforeDrain);

        // The build is separate from the push so a build failure is provably "no image". The push
        // step itself must not be best-effort: only a successful push may reach the trigger.
        var buildStep = workflow[build..push];
        Assert.Contains("push: false", buildStep);
        Assert.Contains("load: true", buildStep);

        var pushStep = workflow[push..workflow.IndexOf("      # Best-effort and dev-only", StringComparison.Ordinal)];
        Assert.Contains("docker push", pushStep);
        Assert.DoesNotContain("continue-on-error", pushStep);
        Assert.DoesNotContain("if: always()", pushStep);

        Assert.Contains("ATRIUM_MAINTENANCE_DRAINED: '1'", workflow);
        Assert.Contains("name: Release the drain when no image was published", workflow);
        Assert.Contains("steps.push.outcome == 'skipped'", workflow);
        Assert.DoesNotContain("github.ref == 'refs/heads/dev' && steps.push.outcome", workflow);
        Assert.Contains("name: Keep the drain paused after an unknown publish outcome", workflow);
        Assert.Contains("steps.push.outcome == 'failure'", workflow);
        Assert.Contains("atrium-maintenance.sh finish", workflow);
    }

    [Fact]
    public void CiWorkflow_PassesTheDrainGateConfigurationToTheDrainAndTrigger()
    {
        var workflow = ReadRepoFile(".github/workflows/ci.yml");

        Assert.Contains("ATRIUM_MAINTENANCE_URL: ${{ secrets.ATRIUM_MAINTENANCE_URL }}", workflow);
        Assert.Contains(
            "ATRIUM_MAINTENANCE_TIMEOUT_SECONDS: ${{ vars.ATRIUM_MAINTENANCE_TIMEOUT_SECONDS }}",
            workflow);
        Assert.Contains("run: bash deploy/komodo/atrium-maintenance.sh drain", workflow);
        Assert.Contains("run: bash deploy/komodo/trigger-auto-update.sh", workflow);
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

        Assert.True(drain >= 0, "The trigger must call the drain gate when the caller has not drained.");
        Assert.True(webhook > drain, "The drain must run before the Komodo webhook.");
        Assert.True(resume > webhook, "The new app resume must be observed after the deploy trigger.");
        Assert.Contains("ATRIUM_MAINTENANCE_URL", trigger);
        Assert.Contains("ATRIUM_MAINTENANCE_DRAINED", trigger);
        Assert.Contains("atrium-maintenance.sh", trigger);
        Assert.Contains("abort", trigger);
        Assert.Contains("STILL PAUSED", trigger);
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
                     "finish",
                     "bootstrap",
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
    public async Task MaintenanceScript_WithoutTheDeploymentKeyFailsClosedBeforeCallingTheApp()
    {
        await using var app = await FakeMaintenanceApp.StartAsync(drainState: "Ready", statusState: "Resumed");

        var environment = new Dictionary<string, string>(app.Environment(TimeSpan.FromSeconds(5)))
        {
            ["ATRIUM_MAINTENANCE_KEY"] = string.Empty
        };

        var result = RunScript("deploy/komodo/atrium-maintenance.sh", ["drain"], environment);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("ATRIUM_MAINTENANCE_KEY is not set", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("Maintenance__ApiKey", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/drain");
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
        // The script must send the deployment key in the header; the real API returns 401 without it.
        Assert.Contains(app.Calls, call => call == "key:deploy-gate-test-key");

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
    public async Task MaintenanceScript_FinishReleasesAStillPausedDrain()
    {
        await using var app = await FakeMaintenanceApp.StartAsync(drainState: "Ready", statusState: "Ready");

        var result = RunScript(
            "deploy/komodo/atrium-maintenance.sh",
            ["finish"],
            app.Environment(TimeSpan.FromSeconds(5)));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(app.Calls, call => call == "GET /api/maintenance/status");
        Assert.Contains(app.Calls, call => call == "POST /api/maintenance/abort");
    }

    [Fact]
    public async Task MaintenanceScript_FinishDoesNothingAfterASuccessfulResume()
    {
        await using var app = await FakeMaintenanceApp.StartAsync(drainState: "Ready", statusState: "Resumed");

        var result = RunScript(
            "deploy/komodo/atrium-maintenance.sh",
            ["finish"],
            app.Environment(TimeSpan.FromSeconds(5)));

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/abort");
    }

    [Fact]
    public async Task TriggerScript_RequiresTheDrainGateBeforeWakingKomodo()
    {
        await using var app = await FakeMaintenanceApp.StartAsync(drainState: "Ready", statusState: "Resumed");

        var environment = new Dictionary<string, string>(app.KomodoEnvironment(TimeSpan.FromSeconds(5)))
        {
            ["ATRIUM_MAINTENANCE_URL"] = string.Empty,
            ["ATRIUM_MAINTENANCE_ENABLED"] = "true"
        };

        var result = RunScript("deploy/komodo/trigger-auto-update.sh", [], environment);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Refusing to wake Komodo", result.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(app.Calls, call => call == "POST /komodo");
    }

    [Fact]
    public async Task TriggerScript_RequiresTheDrainGateEvenWhenTheCallerClaimsItAlreadyDrained()
    {
        // ATRIUM_MAINTENANCE_DRAINED=1 only says CI drained before the push. It must not turn a
        // missing gate URL into an ungated deploy: without the URL the trigger cannot prove the
        // drain or observe the resume, so it refuses to wake Komodo.
        await using var app = await FakeMaintenanceApp.StartAsync(drainState: "Ready", statusState: "Resumed");

        var environment = new Dictionary<string, string>(app.KomodoEnvironment(TimeSpan.FromSeconds(5)))
        {
            ["ATRIUM_MAINTENANCE_URL"] = string.Empty,
            ["ATRIUM_MAINTENANCE_ENABLED"] = "true",
            ["ATRIUM_MAINTENANCE_DRAINED"] = "1"
        };

        var result = RunScript("deploy/komodo/trigger-auto-update.sh", [], environment);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Refusing to wake Komodo", result.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(app.Calls, call => call == "POST /komodo");
    }

    [Fact]
    public async Task TriggerScript_DoesNotWakeKomodoWhenTheDrainIsDenied()
    {
        await using var app = await FakeMaintenanceApp.StartAsync(drainState: "TimedOut", statusState: "TimedOut");

        var result = RunScript(
            "deploy/komodo/trigger-auto-update.sh",
            [],
            app.KomodoEnvironment(TimeSpan.FromSeconds(5)));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(app.Calls, call => call == "POST /api/maintenance/drain");
        Assert.Contains(app.Calls, call => call == "POST /api/maintenance/abort");
        Assert.DoesNotContain(app.Calls, call => call == "POST /komodo");
    }

    [Fact]
    public async Task TriggerScript_DoesNotDrainAgainWhenCiAlreadyDrainedBeforeThePublish()
    {
        await using var app = await FakeMaintenanceApp.StartAsync(drainState: "Ready", statusState: "Resumed");

        var environment = new Dictionary<string, string>(app.KomodoEnvironment(TimeSpan.FromSeconds(5)))
        {
            ["ATRIUM_MAINTENANCE_DRAINED"] = "1"
        };

        var result = RunScript("deploy/komodo/trigger-auto-update.sh", [], environment);

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/drain");
        Assert.Contains(app.Calls, call => call == "POST /komodo");
        Assert.Contains(app.Calls, call => call == "GET /api/maintenance/status");
    }

    [Fact]
    public async Task TriggerScript_KeepsTheDrainPausedWhenTheWebhookCannotBeSent()
    {
        // The image is already published by CI. Aborting the drain would resume the loops and let
        // the scheduled Global Auto Update restart the app mid-run, so the gate must stay paused.
        await using var app = await FakeMaintenanceApp.StartAsync(
            drainState: "Ready",
            statusState: "Resumed");

        var environment = new Dictionary<string, string>(app.Environment(TimeSpan.FromSeconds(5)))
        {
            ["KOMODO_AUTO_UPDATE_ENABLED"] = "true",
            ["KOMODO_AUTO_UPDATE_WEBHOOK_URL"] = "http://127.0.0.1:1/komodo",
            ["KOMODO_AUTO_UPDATE_WEBHOOK_SECRET"] = "test-secret",
            ["ATRIUM_MAINTENANCE_DRAINED"] = "1"
        };

        var result = RunScript("deploy/komodo/trigger-auto-update.sh", [], environment);

        // The publish stays green: a missed webhook is a warning, not a failed build. The schedule
        // performs the deploy and the new process resumes.
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("STILL PAUSED", result.Stdout + result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/abort");
    }

    [Fact]
    public async Task GatedDeployScript_RunsTheDeployOnlyAfterAReadyDrain()
    {
        await using var app = await FakeMaintenanceApp.StartAsync(drainState: "Ready", statusState: "Resumed");

        var result = RunScript(
            "deploy/komodo/gated-deploy.sh",
            ["--", "echo", "DEPLOY_COMMAND_RAN"],
            app.Environment(TimeSpan.FromSeconds(5)));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("DEPLOY_COMMAND_RAN", result.Stdout, StringComparison.Ordinal);
        Assert.Contains(app.Calls, call => call == "POST /api/maintenance/drain");
        Assert.Contains(app.Calls, call => call == "GET /api/maintenance/status");
    }

    [Fact]
    public async Task GatedDeployScript_DoesNotRunTheDeployWhenTheDrainIsDenied()
    {
        await using var app = await FakeMaintenanceApp.StartAsync(drainState: "TimedOut", statusState: "TimedOut");

        var result = RunScript(
            "deploy/komodo/gated-deploy.sh",
            ["--", "echo", "DEPLOY_COMMAND_RAN"],
            app.Environment(TimeSpan.FromSeconds(5)));

        Assert.Equal(3, result.ExitCode);
        Assert.DoesNotContain("DEPLOY_COMMAND_RAN", result.Stdout, StringComparison.Ordinal);
        Assert.Contains(app.Calls, call => call == "POST /api/maintenance/abort");
    }

    [Fact]
    public void Runbook_DocumentsTheKomodoWiringTimeoutAbortAndBootstrapBehaviour()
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
                     "Global Auto Update",
                     "schedule",
                     "before",
                     "publish",
                     "bootstrap",
                     "startup",
                     "reviewer session",
                     "single app replica"
                 })
        {
            Assert.Contains(token, runbook, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Loopback Kestrel host that answers the maintenance contract and accepts a Komodo webhook.
    /// The shell scripts are the code under test: this proves the deployer actually calls drain,
    /// parses the state, refuses to wake Komodo on denial and does not abort a published deploy.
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
            ["ATRIUM_MAINTENANCE_DRAINED"] = "0",
            ["ATRIUM_MAINTENANCE_ACTOR"] = "deploy-gate-test",
            ["ATRIUM_MAINTENANCE_KEY"] = "deploy-gate-test-key",
            ["ATRIUM_MAINTENANCE_TIMEOUT_SECONDS"] = Math.Max(1, (int)timeout.TotalSeconds).ToString(),
            ["ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS"] = Math.Max(1, (int)timeout.TotalSeconds).ToString(),
            ["ATRIUM_MAINTENANCE_POLL_SECONDS"] = "1"
        };

        public IReadOnlyDictionary<string, string> KomodoEnvironment(TimeSpan timeout)
        {
            var environment = new Dictionary<string, string>(Environment(timeout))
            {
                ["KOMODO_AUTO_UPDATE_ENABLED"] = "true",
                ["KOMODO_AUTO_UPDATE_WEBHOOK_URL"] = BaseUrl + "/komodo",
                ["KOMODO_AUTO_UPDATE_WEBHOOK_SECRET"] = "test-secret"
            };
            return environment;
        }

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

            app.MapPost("/api/maintenance/drain", (HttpContext http) =>
            {
                fake.Record("POST /api/maintenance/drain");
                fake.Record("key:" + http.Request.Headers["X-Atrium-Maintenance-Key"].ToString());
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

            app.MapPost("/komodo", () =>
            {
                fake.Record("POST /komodo");
                return Results.StatusCode(StatusCodes.Status202Accepted);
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
