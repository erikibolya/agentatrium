namespace AgentAtrium.Tests.Deploy;

/// <summary>
/// The Holly deploy gate is the only production deployer. These tests drive the real shell gate
/// against a loopback maintenance API and prove: a denied drain runs no deploy; a new digest
/// deploys only after Ready; a failed deploy keeps the old container and releases the drain; a
/// second gate run is refused by the lock; and a digest mismatch fails verification.
/// </summary>
public sealed class HollyDeployGateTests
{
    private const string OldDigest = "sha256:1111111111111111111111111111111111111111111111111111111111111111";
    private const string NewDigest = "sha256:2222222222222222222222222222222222222222222222222222222222222222";
    private const string WrongDigest = "sha256:3333333333333333333333333333333333333333333333333333333333333333";

    [Fact]
    public void GateSelfTest_Passes()
    {
        var result = DeployScriptHarness.RunScript("deploy/komodo/holly-deploy-gate.sh", ["--self-test"]);

        Assert.True(
            result.ExitCode == 0,
            $"Holly deploy gate self-test failed.{Environment.NewLine}{result.Stdout}{result.Stderr}");
        Assert.Contains("holly-deploy-gate self-test passed", result.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void Runbook_DocumentsTheGateSingleDeployerAndRunbookSelfTest()
    {
        var runbook = DeployScriptHarness.ReadRepoFile("deploy/komodo/holly-deploy-gate.md");

        foreach (var token in new[]
                 {
                     "ATRIUM_MAINTENANCE_URL",
                     "ATRIUM_GATE_IMAGE",
                     "ATRIUM_GATE_DEPLOY_COMMAND",
                     "ATRIUM_GATE_STATE_FILE",
                     "ATRIUM_GATE_CONTAINER",
                     "ghcr",
                     "digest",
                     "drain",
                     "Ready",
                     "Resumed",
                     "claimsBlocked",
                     "instanceId",
                     "Global Auto Update",
                     "auto_update = false",
                     "one deployer",
                     "lock",
                     "abort",
                     "old container",
                     "failed",
                     "systemd",
                     "timer",
                     "self-test",
                     "not be published",
                     "StateDirectory",
                     "ATRIUM_APP_IMAGE",
                     "docker compose",
                     "pull app",
                     "blocked handoff",
                     "writable",
                 })
        {
            Assert.Contains(token, runbook, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void SystemdUnits_RunTheGateFromTheTimer()
    {
        var service = DeployScriptHarness.ReadRepoFile(
            "deploy/komodo/systemd/agentatrium-deploy-gate.service");
        var timer = DeployScriptHarness.ReadRepoFile(
            "deploy/komodo/systemd/agentatrium-deploy-gate.timer");

        Assert.Contains("holly-deploy-gate.sh --once", service);
        Assert.Contains("EnvironmentFile=/etc/agentatrium/deploy-gate.env", service);
        // The unprivileged service user needs a writable state directory or the gate refuses to
        // drain (exit 73) and would otherwise never persist the deployed digest.
        Assert.Contains("StateDirectory=agentatrium", service);
        Assert.Contains("StateDirectoryMode=0750", service);
        Assert.Contains("OnUnitActiveSec=5min", timer);
        Assert.Contains("Unit=agentatrium-deploy-gate.service", timer);
    }

    [Fact]
    public void SingleDeployerRule_DisablesKomodoAutoUpdateAndCIWebhook()
    {
        var workflow = DeployScriptHarness.ReadRepoFile(".github/workflows/ci.yml");
        var autoUpdate = DeployScriptHarness.ReadRepoFile("deploy/komodo/auto-update.md");
        var preview = DeployScriptHarness.ReadRepoFile("deploy/preview/komodo.md");
        var gate = DeployScriptHarness.ReadRepoFile("deploy/komodo/holly-deploy-gate.md");
        var gateScript = DeployScriptHarness.ReadRepoFile("deploy/komodo/holly-deploy-gate.sh");

        Assert.DoesNotContain("name: Trigger Komodo auto-update", workflow);
        Assert.DoesNotContain("KOMODO_AUTO_UPDATE_WEBHOOK_URL", workflow);
        Assert.DoesNotContain("docker push", gateScript);
        Assert.Contains("auto_update = false", autoUpdate);
        Assert.Contains("auto_update = false", preview);
        Assert.Contains("one deployer", gate, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Global Auto Update", gate);
        // The live disable is a handoff, not a repository edit: the runbook must say so and carry
        // the verification the operator records.
        Assert.Contains("blocked handoff", gate, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sudo systemctl list-timers --all | grep -i atrium", gate);
        Assert.Contains("blocked handoff", autoUpdate, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LiveStack_RunsThePublishedGhcrImageNotALocalBuild()
    {
        var liveOverride = DeployScriptHarness.ReadRepoFile("deploy/preview/compose.komodo.yaml");
        var baseCompose = DeployScriptHarness.ReadRepoFile("deploy/preview/compose.yaml");
        var previewRunbook = DeployScriptHarness.ReadRepoFile("deploy/preview/komodo.md");
        var gateRunbook = DeployScriptHarness.ReadRepoFile("deploy/komodo/holly-deploy-gate.md");

        // The live override drops the build and runs the GHCR image the gate watches. A local-only
        // tag would never match the gate's running-digest verification.
        Assert.Contains("build: !reset null", liveOverride);
        Assert.Contains("${ATRIUM_APP_IMAGE:-ghcr.io/erikibolya/agentatrium:dev}", liveOverride);
        Assert.DoesNotContain("agentatrium-preview:local", liveOverride);
        Assert.Contains("${ATRIUM_APP_IMAGE:-", baseCompose);

        // The recommended deploy command pulls the image before the restart, and the gate injects
        // the exact drained digest as ATRIUM_APP_IMAGE.
        Assert.Contains("pull app", previewRunbook);
        Assert.Contains("ATRIUM_APP_IMAGE", previewRunbook);
        Assert.Contains("ATRIUM_APP_IMAGE", gateRunbook);
        Assert.Contains("docker compose", gateRunbook);
        Assert.DoesNotContain("ATRIUM_GATE_DEPLOY_COMMAND=komodo-cli deploy", gateRunbook);
    }

    [Fact]
    public async Task SuccessfulDeployCommandWithoutARestart_FailsAndReleasesTheDrain()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={OldDigest}\nstatus=deployed\n");

            await using var app = await FakeMaintenanceApp.StartDeployScenarioAsync(
                drainState: "Ready",
                statusBefore: "Ready",
                statusAfter: "Resumed");
            var environment = GateEnvironment(app, state, NewDigest);

            // Command exits 0 but never restarts the app: the instance id cannot change, so the
            // gate must not record the digest as deployed.
            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                ["--once", "--", "bash", "-c", "exit 0"],
                environment);

            Assert.Equal(4, result.ExitCode);
            Assert.Contains(app.Calls, call => call == "POST /api/maintenance/abort");
            Assert.Equal("failed", ReadState(state, "status"));
            Assert.Equal(OldDigest, ReadState(state, "deployed_digest"));
            Assert.Contains("old container still runs", ReadState(state, "message"), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task MissingRevisionCheck_FailsClosedAfterTheRestart()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={OldDigest}\nstatus=deployed\n");

            await using var app = await FakeMaintenanceApp.StartDeployScenarioAsync(
                drainState: "Ready",
                statusBefore: "Ready",
                statusAfter: "Resumed");
            var environment = GateEnvironment(app, state, NewDigest);
            environment["ATRIUM_GATE_RUNNING_DIGEST_COMMAND"] = string.Empty;
            environment["ATRIUM_GATE_CONTAINER"] = string.Empty;

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, marker: null, flip: true),
                environment);

            Assert.Equal(5, result.ExitCode);
            Assert.Equal("failed", ReadState(state, "status"));
            Assert.Equal(OldDigest, ReadState(state, "deployed_digest"));
            Assert.Contains("no running-image revision check", result.Stderr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task Watch_ReleasesTheLockBetweenPasses()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={OldDigest}\nstatus=deployed\n");

            await using var app = await FakeMaintenanceApp.StartAsync("Ready", "Resumed");
            var environment = GateEnvironment(app, state, OldDigest);
            environment["ATRIUM_GATE_WATCH_TIMEOUT_SECONDS"] = "2";
            environment["ATRIUM_GATE_POLL_SECONDS"] = "1";

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                ["--watch"],
                environment);

            Assert.Equal(0, result.ExitCode);
            Assert.DoesNotContain("another deploy-gate run holds", result.Stderr, StringComparison.OrdinalIgnoreCase);
            var passes = result.Stdout.Split("no new image digest", StringSplitOptions.None).Length - 1;
            Assert.True(passes >= 2, $"Expected at least two watch passes; stdout: {result.Stdout}");
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task NoNewDigest_RunsNoDeploy()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={OldDigest}\nstatus=deployed\n");
            var marker = Path.Combine(temp, "deployed.marker");

            await using var app = await FakeMaintenanceApp.StartAsync("Ready", "Resumed");
            var environment = GateEnvironment(app, state, OldDigest);

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, marker, flip: true),
                environment);

            Assert.Equal(0, result.ExitCode);
            Assert.False(File.Exists(marker), "A deploy command must not run without a new digest.");
            Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/drain");
            Assert.Contains("no new image digest", result.Stdout, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task DeniedDrain_RunsNoDeployAndKeepsTheOldContainer()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={OldDigest}\nstatus=deployed\n");
            var marker = Path.Combine(temp, "deployed.marker");

            await using var app = await FakeMaintenanceApp.StartDeployScenarioAsync(
                drainState: "TimedOut",
                statusBefore: "TimedOut",
                statusAfter: "Resumed");
            var environment = GateEnvironment(app, state, NewDigest);

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, marker, flip: true),
                environment);

            Assert.Equal(3, result.ExitCode);
            Assert.False(File.Exists(marker), "A denied drain must not run the deploy command.");
            Assert.DoesNotContain(app.Calls, call => call == "POST /deploy-flip");
            Assert.Contains(app.Calls, call => call == "POST /api/maintenance/drain");
            Assert.Contains(app.Calls, call => call == "POST /api/maintenance/abort");

            Assert.Equal("denied", ReadState(state, "status"));
            Assert.Equal(OldDigest, ReadState(state, "deployed_digest"));
            Assert.Equal(NewDigest, ReadState(state, "desired_digest"));
            Assert.Contains("deploy denied", result.Stderr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task ReadyDrain_DeploysOnlyAfterDrainAndVerifiesTheNewInstance()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={OldDigest}\nstatus=deployed\n");
            var marker = Path.Combine(temp, "deployed.marker");

            await using var app = await FakeMaintenanceApp.StartDeployScenarioAsync(
                drainState: "Ready",
                statusBefore: "Ready",
                statusAfter: "Resumed");
            var environment = GateEnvironment(app, state, NewDigest);

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, marker, flip: true),
                environment);

            Assert.True(
                result.ExitCode == 10,
                $"Expected a verified deploy (exit 10). stdout: {result.Stdout} stderr: {result.Stderr}");
            Assert.True(File.Exists(marker), "The deploy command must run after a Ready drain.");
            Assert.Contains(app.Calls, call => call == "POST /api/maintenance/drain");
            Assert.Contains(app.Calls, call => call == "POST /deploy-flip");
            Assert.Contains("deploy verified", result.Stdout, StringComparison.OrdinalIgnoreCase);

            Assert.Equal("deployed", ReadState(state, "status"));
            Assert.Equal(NewDigest, ReadState(state, "deployed_digest"));
            Assert.Equal(FakeMaintenanceApp.NewInstanceId, ReadState(state, "instance_id"));
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task FailedDeploy_KeepsTheOldContainerAndReleasesTheDrain()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={OldDigest}\nstatus=deployed\n");
            var marker = Path.Combine(temp, "deployed.marker");

            await using var app = await FakeMaintenanceApp.StartDeployScenarioAsync(
                drainState: "Ready",
                statusBefore: "Ready",
                statusAfter: "Resumed");
            var environment = GateEnvironment(app, state, NewDigest);

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, marker, flip: false),
                environment);

            Assert.Equal(4, result.ExitCode);
            Assert.True(File.Exists(marker), "The deploy command started; it failed before restarting.");
            Assert.Contains(app.Calls, call => call == "POST /api/maintenance/drain");
            Assert.Contains(app.Calls, call => call == "POST /api/maintenance/abort");
            Assert.DoesNotContain(app.Calls, call => call == "POST /deploy-flip");

            Assert.Equal("failed", ReadState(state, "status"));
            Assert.Equal(OldDigest, ReadState(state, "deployed_digest"));
            Assert.Contains("old container still runs", result.Stderr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task NewInstanceThatDoesNotReopen_FailsAndReleasesTheDrain()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={OldDigest}\nstatus=deployed\n");

            await using var app = await FakeMaintenanceApp.StartDeployScenarioAsync(
                drainState: "Ready",
                statusBefore: "Ready",
                statusAfter: "Draining");
            var environment = GateEnvironment(app, state, NewDigest);

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, marker: null, flip: true),
                environment);

            Assert.Equal(4, result.ExitCode);
            Assert.Contains(app.Calls, call => call == "POST /deploy-flip");
            Assert.Contains(app.Calls, call => call == "POST /api/maintenance/abort");
            Assert.Equal("failed", ReadState(state, "status"));
            Assert.Equal(OldDigest, ReadState(state, "deployed_digest"));
            Assert.Contains("did not reopen", ReadState(state, "message"), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task DigestMismatch_FailsVerification()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={OldDigest}\nstatus=deployed\n");

            await using var app = await FakeMaintenanceApp.StartDeployScenarioAsync(
                drainState: "Ready",
                statusBefore: "Ready",
                statusAfter: "Resumed");
            var environment = GateEnvironment(app, state, NewDigest, runningDigest: WrongDigest);

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, marker: null, flip: true),
                environment);

            Assert.Equal(5, result.ExitCode);
            Assert.Contains(app.Calls, call => call == "POST /deploy-flip");
            Assert.Equal("failed", ReadState(state, "status"));
            Assert.Equal(OldDigest, ReadState(state, "deployed_digest"));
            Assert.Contains("digest does not match", result.Stderr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task LockHeld_RefusesASecondDeployer()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={OldDigest}\nstatus=deployed\n");
            Directory.CreateDirectory(state + ".lock");
            var marker = Path.Combine(temp, "deployed.marker");

            await using var app = await FakeMaintenanceApp.StartDeployScenarioAsync(
                drainState: "Ready",
                statusBefore: "Ready",
                statusAfter: "Resumed");
            var environment = GateEnvironment(app, state, NewDigest);

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, marker, flip: true),
                environment);

            Assert.Equal(17, result.ExitCode);
            Assert.False(File.Exists(marker), "A second deployer must not run the deploy command.");
            Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/drain");
            Assert.Contains("another deploy-gate run", result.Stderr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task Baseline_RecordsTheDigestWithoutDrainingOrDeploying()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            var marker = Path.Combine(temp, "deployed.marker");

            await using var app = await FakeMaintenanceApp.StartAsync("Ready", "Resumed");
            var environment = GateEnvironment(app, state, NewDigest);

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                ["--baseline", "--", "bash", "-c", $"printf 'deployed\\n' > '{ToPosix(marker)}'"],
                environment);

            Assert.Equal(0, result.ExitCode);
            Assert.False(File.Exists(marker));
            Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/drain");
            Assert.Equal("deployed", ReadState(state, "status"));
            Assert.Equal(NewDigest, ReadState(state, "deployed_digest"));
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task MissingDeployCommand_FailsBeforeDraining()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={OldDigest}\nstatus=deployed\n");

            await using var app = await FakeMaintenanceApp.StartAsync("Ready", "Resumed");
            var environment = GateEnvironment(app, state, NewDigest);

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                ["--once"],
                environment);

            Assert.Equal(64, result.ExitCode);
            Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/drain");
            Assert.Equal("misconfigured", ReadState(state, "status"));
            Assert.Equal(OldDigest, ReadState(state, "deployed_digest"));
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task MissingMaintenanceUrl_FailsBeforeDraining()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={OldDigest}\nstatus=deployed\n");

            await using var app = await FakeMaintenanceApp.StartAsync("Ready", "Resumed");
            var environment = GateEnvironment(app, state, NewDigest);
            environment["ATRIUM_MAINTENANCE_URL"] = string.Empty;

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, marker: null, flip: true),
                environment);

            Assert.Equal(64, result.ExitCode);
            Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/drain");
            Assert.Equal("misconfigured", ReadState(state, "status"));
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task DisabledGate_RefusesToDeployUngated()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={OldDigest}\nstatus=deployed\n");
            var marker = Path.Combine(temp, "deployed.marker");

            await using var app = await FakeMaintenanceApp.StartAsync("Ready", "Resumed");
            var environment = GateEnvironment(app, state, NewDigest);
            environment["ATRIUM_MAINTENANCE_ENABLED"] = "false";

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, marker, flip: true),
                environment);

            Assert.Equal(64, result.ExitCode);
            Assert.False(File.Exists(marker));
            Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/drain");
            Assert.Equal("misconfigured", ReadState(state, "status"));
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task UnwritableStateDirectory_FailsLoudlyBeforeDraining()
    {
        var temp = CreateTempDirectory();
        try
        {
            // The state parent is a regular file, so mkdir -p and every subsequent write fail.
            var blockedParent = Path.Combine(temp, "blocked-state");
            File.WriteAllText(blockedParent, "not a directory");
            var state = Path.Combine(blockedParent, "gate.state");
            var marker = Path.Combine(temp, "deployed.marker");

            await using var app = await FakeMaintenanceApp.StartDeployScenarioAsync(
                drainState: "Ready",
                statusBefore: "Ready",
                statusAfter: "Resumed");
            var environment = GateEnvironment(app, state, NewDigest);

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, marker, flip: true),
                environment);

            Assert.Equal(73, result.ExitCode);
            Assert.False(File.Exists(marker), "An unwritable state directory must not deploy.");
            Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/drain");
            Assert.Contains("not writable", result.Stderr, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("StateDirectory", result.Stderr, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task DeployCommand_ReceivesTheDrainedDigestAsAtriumAppImage()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={OldDigest}\nstatus=deployed\n");
            var marker = Path.Combine(temp, "image.txt");

            await using var app = await FakeMaintenanceApp.StartDeployScenarioAsync(
                drainState: "Ready",
                statusBefore: "Ready",
                statusAfter: "Resumed");
            var environment = GateEnvironment(app, state, NewDigest);

            var deploy = $"printf '%s\\n' \"$ATRIUM_APP_IMAGE\" > '{ToPosix(marker)}'; "
                         + $"curl -fsS -X POST {app.BaseUrl}/deploy-flip >/dev/null";
            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                ["--once", "--", "bash", "-c", deploy],
                environment);

            Assert.Equal(10, result.ExitCode);
            // The deploy command must target the immutable digest, not the moving :dev tag, so a
            // pull cannot race past the revision that was drained.
            Assert.Equal(
                $"ghcr.io/erikibolya/agentatrium@{NewDigest}",
                File.ReadAllText(marker).Trim());
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    private static Dictionary<string, string> GateEnvironment(
        FakeMaintenanceApp app,
        string statePath,
        string remoteDigest,
        string? runningDigest = null)
    {
        var environment = new Dictionary<string, string>(app.Environment(TimeSpan.FromSeconds(3)))
        {
            ["ATRIUM_MAINTENANCE_ACTOR"] = "holly-gate-test",
            ["ATRIUM_MAINTENANCE_POLL_SECONDS"] = "1",
            ["ATRIUM_GATE_STATE_FILE"] = ToPosix(statePath),
            ["ATRIUM_GATE_IMAGE"] = "ghcr.io/erikibolya/agentatrium:dev",
            ["ATRIUM_GATE_DEPLOY_COMMAND"] = string.Empty,
            ["ATRIUM_GATE_DIGEST_COMMAND"] = $"printf '%s\\n' '{remoteDigest}'",
            ["ATRIUM_GATE_RUNNING_DIGEST_COMMAND"] = $"printf '%s\\n' '{runningDigest ?? remoteDigest}'",
            ["ATRIUM_GATE_VERIFY_IMAGE"] = "true",
            ["ATRIUM_GATE_VERIFY_TIMEOUT_SECONDS"] = "3",
            ["ATRIUM_GATE_DEPLOY_TIMEOUT_SECONDS"] = "10",
            ["ATRIUM_GATE_LOCK_STALE_SECONDS"] = "3600",
        };
        return environment;
    }

    private static string[] DeployArgs(FakeMaintenanceApp app, string? marker, bool flip)
    {
        var script = new System.Text.StringBuilder();
        if (marker is not null)
        {
            script.Append($"printf 'deployed\\n' > '{ToPosix(marker)}'; ");
        }

        if (flip)
        {
            script.Append($"curl -fsS -X POST {app.BaseUrl}/deploy-flip >/dev/null");
        }
        else
        {
            script.Append("exit 1");
        }

        return ["--once", "--", "bash", "-c", script.ToString()];
    }

    private static string ReadState(string path, string key)
    {
        if (!File.Exists(path))
        {
            return string.Empty;
        }

        foreach (var line in File.ReadAllLines(path))
        {
            var separator = line.IndexOf('=');
            if (separator > 0 && line[..separator] == key)
            {
                return line[(separator + 1)..];
            }
        }

        return string.Empty;
    }

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(
            DeployScriptHarness.RepoRoot(),
            ".agentatrium",
            "test-tmp",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void DeleteTempDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static string ToPosix(string path) => path.Replace('\\', '/');
}
