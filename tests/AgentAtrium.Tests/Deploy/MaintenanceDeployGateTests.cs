namespace AgentAtrium.Tests.Deploy;

/// <summary>
/// The deploy contract. CI must publish an image without calling an internal host it cannot
/// reach, and the restart contract must stay in the drain API and the Holly-side gate. The shell
/// scripts are exercised against a loopback HTTP app: a denial must run no deploy, a Ready drain
/// must be the only path to the deploy command, and a manual wrapper must not wake Komodo without
/// a drain.
/// </summary>
public sealed class MaintenanceDeployGateTests
{
    [Fact]
    public void CiWorkflow_PublishesWithoutCallingTheInternalDrainHost()
    {
        var workflow = DeployScriptHarness.ReadRepoFile(".github/workflows/ci.yml");

        var build = workflow.IndexOf("name: Build image", StringComparison.Ordinal);
        var push = workflow.IndexOf("name: Push image", StringComparison.Ordinal);

        Assert.True(build >= 0, "The publish job must build the image.");
        Assert.True(push > build, "The publish must happen only after a successful build.");

        // The GitHub-hosted runner cannot resolve the LAN/VPN-only maintenance host. A drain step
        // in CI is the bug this design removes, not a safety property.
        Assert.DoesNotContain("atrium-maintenance.sh drain", workflow);
        Assert.DoesNotContain("ATRIUM_MAINTENANCE_URL", workflow);
        Assert.DoesNotContain("continue-on-error", workflow);
        Assert.DoesNotContain("Trigger Komodo auto-update", workflow);
        Assert.DoesNotContain("KOMODO_AUTO_UPDATE_WEBHOOK", workflow);

        // Build before push, and the push is a real failure that the next green run repairs.
        var buildStep = workflow[build..push];
        Assert.Contains("push: false", buildStep);
        Assert.Contains("load: true", buildStep);

        var pushStep = workflow[push..];
        Assert.Contains("docker push", pushStep);
        Assert.DoesNotContain("if: always()", pushStep);

        // The gate self-test runs on every pull request; the gate itself is on Holly.
        Assert.Contains("run: bash deploy/komodo/holly-deploy-gate.sh --self-test", workflow);
        Assert.Contains("deploy/komodo/holly-deploy-gate.md", workflow);
    }

    [Fact]
    public void CiWorkflow_DocumentsTheDeployHandOff()
    {
        var workflow = DeployScriptHarness.ReadRepoFile(".github/workflows/ci.yml");

        Assert.Contains("name: Explain the deploy hand-off", workflow);
        Assert.Contains("The Holly deploy gate polls GHCR", workflow);
        Assert.Contains("disables the Global Auto Update schedule", workflow);
        Assert.Contains("one deployer only", workflow, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MaintenanceScript_UsesTheDrainStatusAbortResumeAndReopenEndpoints()
    {
        var script = DeployScriptHarness.ReadRepoFile("deploy/komodo/atrium-maintenance.sh");

        foreach (var token in new[]
                 {
                     "/api/maintenance/drain",
                     "/api/maintenance/status",
                     "/api/maintenance/abort",
                     "/api/maintenance/resume",
                     "TimedOut",
                     "reviewerSessionCount",
                     "activeRunCount",
                     "instanceId",
                     "claimsBlocked",
                     "wait_resumed",
                     "wait_reopened",
                     "snapshot",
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
        var result = DeployScriptHarness.RunScript(
            "deploy/komodo/atrium-maintenance.sh",
            ["--self-test"]);

        Assert.True(
            result.ExitCode == 0,
            $"Atrium maintenance parsing self-test failed.{Environment.NewLine}{result.Stdout}{result.Stderr}");
        Assert.Contains("self-test passed", result.Stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MaintenanceScript_WithNoUrlFailsClosed()
    {
        var result = DeployScriptHarness.RunScript(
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

        var result = DeployScriptHarness.RunScript(
            "deploy/komodo/atrium-maintenance.sh",
            ["drain"],
            environment);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("ATRIUM_MAINTENANCE_KEY is not set", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("Maintenance__ApiKey", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/drain");
    }

    [Fact]
    public async Task MaintenanceScript_CallsDrainAndWaitsForResumeAgainstTheRealHttpApi()
    {
        await using var app = await FakeMaintenanceApp.StartAsync(drainState: "Ready", statusState: "Resumed");

        var drain = DeployScriptHarness.RunScript(
            "deploy/komodo/atrium-maintenance.sh",
            ["drain"],
            app.Environment(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, drain.ExitCode);
        Assert.Contains("ready", drain.Stdout, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(app.Calls, call => call == "POST /api/maintenance/drain");
        // The script must send the deployment key in the header; the real API returns 401 without it.
        Assert.Contains(app.Calls, call => call == "key:deploy-gate-test-key");

        // The deploy restarts the app; the new process recovers the drain at startup. Without the
        // restart the status would stay Ready, so wait-resumed must not pass yet.
        using (var client = new HttpClient())
        {
            var flip = await client.PostAsync(app.BaseUrl + "/deploy-flip", content: null);
            flip.EnsureSuccessStatusCode();
        }

        var resumed = DeployScriptHarness.RunScript(
            "deploy/komodo/atrium-maintenance.sh",
            ["wait-resumed"],
            app.Environment(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, resumed.ExitCode);
        Assert.Contains("resumed", resumed.Stdout, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(app.Calls, call => call == "GET /api/maintenance/status");
    }

    [Fact]
    public async Task MaintenanceScript_WaitReopenedAcceptsAStartupRecovery()
    {
        await using var app = await FakeMaintenanceApp.StartAsync(drainState: "Ready", statusState: "Ready");

        var drain = DeployScriptHarness.RunScript(
            "deploy/komodo/atrium-maintenance.sh",
            ["drain"],
            app.Environment(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, drain.ExitCode);

        // The deploy restarts the app and the new process recovers the drain at startup.
        using (var client = new HttpClient())
        {
            var flip = await client.PostAsync(app.BaseUrl + "/deploy-flip", content: null);
            flip.EnsureSuccessStatusCode();
        }

        var result = DeployScriptHarness.RunScript(
            "deploy/komodo/atrium-maintenance.sh",
            ["wait-reopened"],
            app.Environment(TimeSpan.FromSeconds(5)));

        Assert.True(
            result.ExitCode == 0,
            $"wait-reopened must accept state=Resumed/resumedBy=startup/claimsBlocked=false. stdout: {result.Stdout} stderr: {result.Stderr}");
        Assert.Contains("resumedBy=startup", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("deploy verified", result.Stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MaintenanceScript_WaitReopenedRequiresTheStartupRecoveryMarker()
    {
        await using var app = await FakeMaintenanceApp.StartAsync(drainState: "Ready", statusState: "Ready");

        var result = DeployScriptHarness.RunScript(
            "deploy/komodo/atrium-maintenance.sh",
            ["wait-reopened"],
            app.Environment(TimeSpan.FromSeconds(2)));

        Assert.Equal(3, result.ExitCode);
        Assert.Contains("resumedBy=startup", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("deploy verified", result.Stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MaintenanceScript_AbortsTheGateWhenTheDrainTimesOut()
    {
        await using var app = await FakeMaintenanceApp.StartAsync(
            drainState: "TimedOut",
            statusState: "TimedOut");

        var result = DeployScriptHarness.RunScript(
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

        var result = DeployScriptHarness.RunScript(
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

        var result = DeployScriptHarness.RunScript(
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

        var environment = new Dictionary<string, string>(KomodoEnvironment(app, TimeSpan.FromSeconds(5)))
        {
            ["ATRIUM_MAINTENANCE_URL"] = string.Empty,
            ["ATRIUM_MAINTENANCE_ENABLED"] = "true"
        };

        var result = DeployScriptHarness.RunScript("deploy/komodo/trigger-auto-update.sh", [], environment);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Refusing to wake Komodo", result.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(app.Calls, call => call == "POST /komodo");
    }

    [Fact]
    public async Task TriggerScript_RequiresTheDrainGateEvenWhenTheCallerClaimsItAlreadyDrained()
    {
        // ATRIUM_MAINTENANCE_DRAINED=1 only says the caller drained. It must not turn a missing
        // gate URL into an ungated deploy: without the URL the trigger cannot prove the drain or
        // observe the resume, so it refuses to wake Komodo.
        await using var app = await FakeMaintenanceApp.StartAsync(drainState: "Ready", statusState: "Resumed");

        var environment = new Dictionary<string, string>(KomodoEnvironment(app, TimeSpan.FromSeconds(5)))
        {
            ["ATRIUM_MAINTENANCE_URL"] = string.Empty,
            ["ATRIUM_MAINTENANCE_ENABLED"] = "true",
            ["ATRIUM_MAINTENANCE_DRAINED"] = "1"
        };

        var result = DeployScriptHarness.RunScript("deploy/komodo/trigger-auto-update.sh", [], environment);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Refusing to wake Komodo", result.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(app.Calls, call => call == "POST /komodo");
    }

    [Fact]
    public async Task TriggerScript_DoesNotWakeKomodoWhenTheDrainIsDenied()
    {
        await using var app = await FakeMaintenanceApp.StartAsync(drainState: "TimedOut", statusState: "TimedOut");

        var result = DeployScriptHarness.RunScript(
            "deploy/komodo/trigger-auto-update.sh",
            [],
            KomodoEnvironment(app, TimeSpan.FromSeconds(5)));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(app.Calls, call => call == "POST /api/maintenance/drain");
        Assert.Contains(app.Calls, call => call == "POST /api/maintenance/abort");
        Assert.DoesNotContain(app.Calls, call => call == "POST /komodo");
    }

    [Fact]
    public async Task TriggerScript_DoesNotDrainAgainWhenTheCallerAlreadyDrained()
    {
        await using var app = await FakeMaintenanceApp.StartAsync(drainState: "Ready", statusState: "Resumed");

        var environment = new Dictionary<string, string>(KomodoEnvironment(app, TimeSpan.FromSeconds(5)))
        {
            ["ATRIUM_MAINTENANCE_DRAINED"] = "1"
        };

        var result = DeployScriptHarness.RunScript("deploy/komodo/trigger-auto-update.sh", [], environment);

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/drain");
        Assert.Contains(app.Calls, call => call == "POST /komodo");
        Assert.Contains(app.Calls, call => call == "GET /api/maintenance/status");
    }

    [Fact]
    public async Task TriggerScript_KeepsTheDrainPausedWhenTheWebhookCannotBeSent()
    {
        // The deploy is already gated and the webhook is the manual path. The gate owns the
        // recovery; the script must not abort a drain that the gate may still be using.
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

        var result = DeployScriptHarness.RunScript("deploy/komodo/trigger-auto-update.sh", [], environment);

        // The script stays best-effort; the drain is not aborted behind the gate's back.
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("STILL PAUSED", result.Stdout + result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/abort");
    }

    [Fact]
    public async Task GatedDeployScript_RunsTheDeployOnlyAfterAReadyDrain()
    {
        await using var app = await FakeMaintenanceApp.StartAsync(drainState: "Ready", statusState: "Resumed");

        var result = DeployScriptHarness.RunScript(
            "deploy/komodo/gated-deploy.sh",
            ["--", "bash", "-c", $"echo DEPLOY_COMMAND_RAN; curl -fsS -X POST {app.BaseUrl}/deploy-flip >/dev/null"],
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

        var result = DeployScriptHarness.RunScript(
            "deploy/komodo/gated-deploy.sh",
            ["--", "echo", "DEPLOY_COMMAND_RAN"],
            app.Environment(TimeSpan.FromSeconds(5)));

        Assert.Equal(3, result.ExitCode);
        Assert.DoesNotContain("DEPLOY_COMMAND_RAN", result.Stdout, StringComparison.Ordinal);
        Assert.Contains(app.Calls, call => call == "POST /api/maintenance/abort");
    }

    [Fact]
    public void Runbook_DocumentsTheDrainApiTimeoutAbortBootstrapAndGate()
    {
        var runbook = DeployScriptHarness.ReadRepoFile("deploy/komodo/drain-before-deploy.md");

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
                     "single app replica",
                     "holly-deploy-gate",
                     "old container"
                 })
        {
            Assert.Contains(token, runbook, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static IReadOnlyDictionary<string, string> KomodoEnvironment(
        FakeMaintenanceApp app,
        TimeSpan timeout)
    {
        var environment = new Dictionary<string, string>(app.Environment(timeout))
        {
            ["KOMODO_AUTO_UPDATE_ENABLED"] = "true",
            ["KOMODO_AUTO_UPDATE_WEBHOOK_URL"] = app.BaseUrl + "/komodo",
            ["KOMODO_AUTO_UPDATE_WEBHOOK_SECRET"] = "test-secret"
        };
        return environment;
    }
}
