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
                     "ATRIUM_MAINTENANCE_KEY",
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
                     "single-deployer",
                     "komodo-schedule.sh",
                     "ATRIUM_GATE_KOMODO_URL",
                     "ATRIUM_GATE_KOMODO_PROCEDURE",
                     "/write/UpdateProcedure",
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
        // The single-deployer rule is enforced by the gate itself: it disables and verifies the
        // Komodo schedule on every pass and refuses to deploy when that fails, so the live
        // schedule cannot be a second deployer.
        Assert.Contains("single-deployer guard", gate, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("komodo-schedule.sh", gate);
        Assert.Contains("/write/UpdateProcedure", gate);
        Assert.Contains("sudo systemctl list-timers --all | grep -i atrium", gate);
        Assert.Contains("komodo-schedule.sh", autoUpdate);
        Assert.Contains("single-deployer", autoUpdate, StringComparison.OrdinalIgnoreCase);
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
    public async Task DesiredDigestAlreadyRunning_RecordsItDeployedWithoutDraining()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={OldDigest}\nstatus=failed\n");

            await using var app = await FakeMaintenanceApp.StartDeployScenarioAsync(
                drainState: "Ready",
                statusBefore: "Ready",
                statusAfter: "Resumed");
            // The remote digest is already the running container: a manual rollout or a stale
            // state file. A no-op compose would never restart the process, so the gate must record
            // the digest instead of draining and failing verification.
            var environment = GateEnvironment(app, state, NewDigest, runningDigest: NewDigest);

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                ["--once", "--", "bash", "-c", "exit 1"],
                environment);

            Assert.Equal(0, result.ExitCode);
            Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/drain");
            Assert.Equal("deployed", ReadState(state, "status"));
            Assert.Equal(NewDigest, ReadState(state, "deployed_digest"));
            Assert.Contains("already running", result.Stdout, StringComparison.OrdinalIgnoreCase);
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
                DeployArgs(app, state, marker: null, flip: true),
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
            // The test only needs two passes to prove the lock is released between them. A loaded
            // test host can spend more than the old two-second window on the first shell pass, so
            // give the loop enough time to reach the second pass without weakening the assertion.
            environment["ATRIUM_GATE_WATCH_TIMEOUT_SECONDS"] = "5";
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
                DeployArgs(app, state, marker, flip: true),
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
                DeployArgs(app, state, marker, flip: true),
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
                DeployArgs(app, state, marker, flip: true),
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
            // instanceId is the drain row's creator and does not change on restart; the restart
            // proof is resumedBy=startup, asserted through the successful exit code.
            Assert.Equal(FakeMaintenanceApp.OldInstanceId, ReadState(state, "instance_id"));
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task FirstDeployWithNoPriorDrainRow_DeploysOnce()
    {
        var temp = CreateTempDirectory();
        try
        {
            // No state file and no drain row: status is Idle with instanceId null before the drain.
            var state = Path.Combine(temp, "gate.state");
            var marker = Path.Combine(temp, "deployed.marker");

            await using var app = await FakeMaintenanceApp.StartFreshAsync("Ready");
            var environment = GateEnvironment(app, state, NewDigest);

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, state, marker, flip: true),
                environment);

            Assert.True(
                result.ExitCode == 10,
                $"Expected the first deploy to be verified. stdout: {result.Stdout} stderr: {result.Stderr}");
            Assert.True(File.Exists(marker));
            Assert.Single(app.Calls, call => call == "POST /api/maintenance/drain");
            Assert.Single(app.Calls, call => call == "POST /deploy-flip");
            Assert.Equal("deployed", ReadState(state, "status"));
            Assert.Equal(NewDigest, ReadState(state, "deployed_digest"));
            // The drain row's creator, not a new process id: the real app never rewrites it.
            Assert.Equal(FakeMaintenanceApp.OldInstanceId, ReadState(state, "instance_id"));
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task DeniedDrainThenSuccessfulDeploy_DeploysOnceAndDoesNotRestartAgain()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={OldDigest}\nstatus=deployed\n");
            var marker = Path.Combine(temp, "deployed.marker");

            await using var app = await FakeMaintenanceApp.StartFreshAsync("TimedOut");
            var environment = GateEnvironment(app, state, NewDigest);

            var denied = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, state, marker, flip: true),
                environment);

            Assert.Equal(3, denied.ExitCode);
            Assert.False(File.Exists(marker), "A denied drain must not run the deploy command.");
            Assert.DoesNotContain(app.Calls, call => call == "POST /deploy-flip");
            Assert.Equal("denied", ReadState(state, "status"));
            Assert.Equal(OldDigest, ReadState(state, "deployed_digest"));

            // The next tick is a fresh drain row; startup recovery writes the only restart proof.
            app.DrainState = "Ready";
            var retried = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, state, marker, flip: true),
                environment);

            Assert.True(
                retried.ExitCode == 10,
                $"Expected the retry to deploy. stdout: {retried.Stdout} stderr: {retried.Stderr}");
            Assert.Equal(2, app.Calls.Count(call => call == "POST /api/maintenance/drain"));
            Assert.Single(app.Calls, call => call == "POST /deploy-flip");
            Assert.Equal("deployed", ReadState(state, "status"));
            Assert.Equal(NewDigest, ReadState(state, "deployed_digest"));

            // Same digest again: no second drain and no second restart.
            var drainedCalls = app.Calls.Count(call => call == "POST /api/maintenance/drain");
            var again = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, state, marker, flip: true),
                environment);

            Assert.Equal(0, again.ExitCode);
            Assert.Equal(drainedCalls, app.Calls.Count(call => call == "POST /api/maintenance/drain"));
            Assert.Single(app.Calls, call => call == "POST /deploy-flip");
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task FailedDeployThenSuccessfulRetry_DeploysOnceAndDoesNotRestartAgain()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={OldDigest}\nstatus=deployed\n");
            var marker = Path.Combine(temp, "deployed.marker");

            await using var app = await FakeMaintenanceApp.StartFreshAsync("Ready");
            var environment = GateEnvironment(app, state, NewDigest);

            // The deploy command fails before the restart; the old container keeps answering.
            var failed = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, state, marker, flip: false),
                environment);

            Assert.Equal(4, failed.ExitCode);
            Assert.Contains(app.Calls, call => call == "POST /api/maintenance/abort");
            Assert.Equal("failed", ReadState(state, "status"));
            Assert.Equal(OldDigest, ReadState(state, "deployed_digest"));
            Assert.DoesNotContain(app.Calls, call => call == "POST /deploy-flip");

            // The retry drains a fresh row, restarts once, and startup recovery proves it.
            var retried = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, state, marker, flip: true),
                environment);

            Assert.True(
                retried.ExitCode == 10,
                $"Expected the retry to deploy. stdout: {retried.Stdout} stderr: {retried.Stderr}");
            Assert.Equal(2, app.Calls.Count(call => call == "POST /api/maintenance/drain"));
            Assert.Single(app.Calls, call => call == "POST /deploy-flip");
            Assert.Equal("deployed", ReadState(state, "status"));
            Assert.Equal(NewDigest, ReadState(state, "deployed_digest"));

            var drainedCalls = app.Calls.Count(call => call == "POST /api/maintenance/drain");
            var again = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, state, marker, flip: true),
                environment);

            Assert.Equal(0, again.ExitCode);
            Assert.Equal(drainedCalls, app.Calls.Count(call => call == "POST /api/maintenance/drain"));
            Assert.Single(app.Calls, call => call == "POST /deploy-flip");
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task ResumedWithoutTheStartupMarker_FailsVerification()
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

            // The app reports Resumed with claimsBlocked=false, but resumedBy is an explicit actor,
            // not `startup`: the real app only writes `startup` when a new process recovers the
            // drain, so this is not proof that the deploy restarted anything.
            var deploy = $"curl -fsS -X POST {app.BaseUrl}/deploy-flip >/dev/null; "
                         + $"curl -fsS -X POST {app.BaseUrl}/api/maintenance/resume >/dev/null";
            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                ["--once", "--", "bash", "-c", deploy],
                environment);

            Assert.Equal(4, result.ExitCode);
            Assert.Contains("resumedBy", result.Stderr, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(app.Calls, call => call == "POST /api/maintenance/abort");
            Assert.Equal("failed", ReadState(state, "status"));
            Assert.Equal(OldDigest, ReadState(state, "deployed_digest"));
            Assert.Contains("startup-recovery", ReadState(state, "message"), StringComparison.OrdinalIgnoreCase);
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
                DeployArgs(app, state, marker, flip: false),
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
                DeployArgs(app, state, marker: null, flip: true),
                environment);

            Assert.Equal(4, result.ExitCode);
            Assert.Contains(app.Calls, call => call == "POST /deploy-flip");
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
                DeployArgs(app, state, marker: null, flip: true),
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
    public async Task ReadinessFailure_FailsTheDeployEvenWhenTheDigestMatches()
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
            app.Ready = false;
            var environment = GateEnvironment(app, state, NewDigest);

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, state, marker: null, flip: true),
                environment);

            Assert.Equal(5, result.ExitCode);
            Assert.Contains("did not report a migrated schema", result.Stderr, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("failed", ReadState(state, "status"));
            Assert.Equal(OldDigest, ReadState(state, "deployed_digest"));
            Assert.Contains(app.Calls, call => call == "GET /api/health/ready");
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
                DeployArgs(app, state, marker, flip: true),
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
                DeployArgs(app, state, marker: null, flip: true),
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
                DeployArgs(app, state, marker, flip: true),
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
                DeployArgs(app, state, marker, flip: true),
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

            var running = ToPosix(RunningDigestPath(state));
            var deploy = $"printf '%s\\n' \"$ATRIUM_APP_IMAGE\" > '{ToPosix(marker)}'; "
                         + $"printf '%s\\n' '{NewDigest}' > '{running}'; "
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

    [Fact]
    public async Task RestartWithATemporaryUnreachableWindow_IsRecordedAsDeployed()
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
            // Generous headroom so a loaded full-suite run cannot exhaust the verify window; the
            // blackout itself is counted in status polls, so it is not wall-clock dependent.
            environment["ATRIUM_GATE_VERIFY_TIMEOUT_SECONDS"] = "30";

            // A compose restart flips the container and then stops answering for a moment: the old
            // process is gone and the new one is not listening yet. The gate must poll through
            // that window instead of recording the healthy restart as a failed deploy. The window
            // is two status polls, so the first two snapshots are unreachable on any machine speed.
            var running = ToPosix(RunningDigestPath(state));
            var deploy = $"printf '%s\\n' '{NewDigest}' > '{running}'; "
                         + $"curl -fsS -X POST {app.BaseUrl}/deploy-flip >/dev/null; "
                         + $"curl -fsS -X POST '{app.BaseUrl}/blackout?polls=2' >/dev/null";
            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                ["--once", "--", "bash", "-c", deploy],
                environment);

            Assert.True(
                result.ExitCode == 10,
                $"A restart with a short unreachable window must be verified. stdout: {result.Stdout} stderr: {result.Stderr}");
            Assert.Contains("restart in progress", result.Stdout, StringComparison.OrdinalIgnoreCase);
            // The two blacked-out snapshots must be consumed by the gate itself: the first two
            // status polls abort and the third answers. Asserting the count proves the deploy was
            // verified by polling through the window, not by a side effect of the deploy command.
            Assert.Equal(2, app.Calls.Count(call => call == "GET /api/maintenance/status (blackout)"));
            Assert.Contains(app.Calls, call => call == "GET /api/maintenance/status");
            Assert.Equal("deployed", ReadState(state, "status"));
            Assert.Equal(NewDigest, ReadState(state, "deployed_digest"));
            // instanceId is the drain row's creator and does not change on restart; the restart
            // proof is resumedBy=startup, asserted through the successful exit code.
            Assert.Equal(FakeMaintenanceApp.OldInstanceId, ReadState(state, "instance_id"));
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public void KomodoScheduleHelper_SelfTestPasses()
    {
        var result = DeployScriptHarness.RunScript("deploy/komodo/komodo-schedule.sh", ["--self-test"]);

        Assert.True(
            result.ExitCode == 0,
            $"komodo-schedule self-test failed.{Environment.NewLine}{result.Stdout}{result.Stderr}");
        Assert.Contains("komodo-schedule self-test passed", result.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SingleDeployerGuard_DisablesKomodoBeforeDeploying()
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
            await using var komodo = await FakeKomodo.StartAsync(scheduleEnabled: true);
            var environment = GateEnvironment(
                app,
                state,
                NewDigest,
                scheduleCommand: "bash deploy/komodo/komodo-schedule.sh ensure-disabled",
                komodo: komodo);

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, state, marker, flip: true),
                environment);

            Assert.True(
                result.ExitCode == 10,
                $"Expected the gated deploy. stdout: {result.Stdout} stderr: {result.Stderr}");
            Assert.False(komodo.ScheduleEnabled, "The gate must disable the Komodo schedule.");
            Assert.Contains(komodo.Calls, call => call == "POST /write/UpdateProcedure");
            Assert.Equal("test-key", komodo.LastApiKey);
            Assert.Equal("test-secret", komodo.LastApiSecret);
            Assert.True(File.Exists(marker), "The deploy must run after the drain.");
            Assert.Equal("deployed", ReadState(state, "status"));
            Assert.Equal(NewDigest, ReadState(state, "deployed_digest"));
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task SingleDeployerGuard_RefusesToDeployWhenTheScheduleCannotBeDisabled()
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
            await using var komodo = await FakeKomodo.StartAsync(scheduleEnabled: true);
            komodo.RejectWrites();
            var environment = GateEnvironment(
                app,
                state,
                NewDigest,
                scheduleCommand: "bash deploy/komodo/komodo-schedule.sh ensure-disabled",
                komodo: komodo);

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, state, marker, flip: true),
                environment);

            Assert.Equal(64, result.ExitCode);
            Assert.False(File.Exists(marker), "A schedule that cannot be disabled must not deploy.");
            Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/drain");
            Assert.True(komodo.ScheduleEnabled);
            Assert.Equal("single-deployer-unverified", ReadState(state, "status"));
            Assert.Equal(OldDigest, ReadState(state, "deployed_digest"));
            Assert.Contains("second deployer", result.Stderr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task SingleDeployerGuard_ReDisablesAReenabledScheduleWithoutADeploy()
    {
        var temp = CreateTempDirectory();
        try
        {
            // The new digest was deployed on an earlier pass. A re-enabled Komodo schedule must be
            // turned off again on this pass even though there is nothing to deploy.
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={NewDigest}\nstatus=deployed\n");

            await using var app = await FakeMaintenanceApp.StartAsync("Ready", "Resumed");
            await using var komodo = await FakeKomodo.StartAsync(scheduleEnabled: true);
            var environment = GateEnvironment(
                app,
                state,
                NewDigest,
                scheduleCommand: "bash deploy/komodo/komodo-schedule.sh ensure-disabled",
                komodo: komodo);

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                ["--once"],
                environment);

            Assert.Equal(0, result.ExitCode);
            Assert.False(komodo.ScheduleEnabled, "A re-enabled schedule must be disabled again.");
            Assert.Contains(komodo.Calls, call => call == "POST /write/UpdateProcedure");
            Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/drain");
            Assert.Contains("no new image digest", result.Stdout, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task SingleDeployerGuard_RefusesToDeployWhenKomodoIsNotConfigured()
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
            // No ATRIUM_GATE_SCHEDULE_COMMAND and no ATRIUM_GATE_KOMODO_*: the default helper cannot
            // prove the schedule is off, so the gate must fail closed.
            var environment = GateEnvironment(app, state, NewDigest, scheduleCommand: string.Empty);

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                DeployArgs(app, state, marker, flip: true),
                environment);

            Assert.Equal(64, result.ExitCode);
            Assert.False(File.Exists(marker));
            Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/drain");
            Assert.Equal("single-deployer-unverified", ReadState(state, "status"));
            Assert.Contains("ATRIUM_GATE_KOMODO", result.Stdout + result.Stderr, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDirectory(temp);
        }
    }

    [Fact]
    public async Task AssertSingleDeployerMode_VerifiesWithoutDraining()
    {
        var temp = CreateTempDirectory();
        try
        {
            var state = Path.Combine(temp, "gate.state");
            File.WriteAllText(state, $"deployed_digest={OldDigest}\nstatus=deployed\n");

            await using var app = await FakeMaintenanceApp.StartAsync("Ready", "Resumed");
            await using var komodo = await FakeKomodo.StartAsync(scheduleEnabled: true);
            var environment = GateEnvironment(
                app,
                state,
                OldDigest,
                scheduleCommand: "bash deploy/komodo/komodo-schedule.sh ensure-disabled",
                komodo: komodo);

            var result = DeployScriptHarness.RunScript(
                "deploy/komodo/holly-deploy-gate.sh",
                ["--assert-single-deployer"],
                environment);

            Assert.Equal(0, result.ExitCode);
            Assert.False(komodo.ScheduleEnabled);
            Assert.DoesNotContain(app.Calls, call => call == "POST /api/maintenance/drain");
            Assert.Contains("single deployer verified", result.Stdout, StringComparison.OrdinalIgnoreCase);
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
        string? runningDigest = null,
        string scheduleCommand = "printf 'disabled\\n'",
        FakeKomodo? komodo = null)
    {
        var environment = new Dictionary<string, string>(app.Environment(TimeSpan.FromSeconds(3)))
        {
            ["ATRIUM_MAINTENANCE_ACTOR"] = "holly-gate-test",
            ["ATRIUM_MAINTENANCE_POLL_SECONDS"] = "1",
            ["ATRIUM_GATE_STATE_FILE"] = ToPosix(statePath),
            ["ATRIUM_GATE_IMAGE"] = "ghcr.io/erikibolya/agentatrium:dev",
            ["ATRIUM_GATE_DEPLOY_COMMAND"] = string.Empty,
            ["ATRIUM_GATE_SCHEDULE_COMMAND"] = scheduleCommand,
            ["ATRIUM_GATE_DIGEST_COMMAND"] = $"printf '%s\\n' '{remoteDigest}'",
            ["ATRIUM_GATE_VERIFY_IMAGE"] = "true",
            ["ATRIUM_GATE_VERIFY_TIMEOUT_SECONDS"] = "3",
            ["ATRIUM_GATE_VERIFY_POLL_SECONDS"] = "1",
            ["ATRIUM_GATE_DEPLOY_TIMEOUT_SECONDS"] = "10",
            ["ATRIUM_GATE_LOCK_STALE_SECONDS"] = "3600",
        };

        // The default models a real deploy: the old container runs before the deploy command and
        // the command flips the digest file to the new image. An explicit runningDigest keeps the
        // old static behaviour for tests that deliberately want a digest mismatch.
        var runningDigestPath = RunningDigestPath(statePath);
        if (runningDigest is null)
        {
            File.WriteAllText(runningDigestPath, OldDigest);
            environment["ATRIUM_GATE_RUNNING_DIGEST_COMMAND"] = $"cat '{ToPosix(runningDigestPath)}'";
        }
        else
        {
            environment["ATRIUM_GATE_RUNNING_DIGEST_COMMAND"] = $"printf '%s\\n' '{runningDigest}'";
        }

        if (komodo is not null)
        {
            environment["ATRIUM_GATE_KOMODO_URL"] = komodo.BaseUrl;
            environment["ATRIUM_GATE_KOMODO_API_KEY"] = "test-key";
            environment["ATRIUM_GATE_KOMODO_API_SECRET"] = "test-secret";
            environment["ATRIUM_GATE_KOMODO_PROCEDURE"] = FakeKomodo.ProcedureId;
        }

        return environment;
    }

    private static string[] DeployArgs(FakeMaintenanceApp app, string state, string? marker, bool flip)
    {
        var script = new System.Text.StringBuilder();
        if (marker is not null)
        {
            script.Append($"printf 'deployed\\n' > '{ToPosix(marker)}'; ");
        }

        if (flip)
        {
            // A real restart makes the new image the running one. Flip the digest file before the
            // maintenance restart so the gate's verification reads the post-deploy digest.
            var runningDigestPath = RunningDigestPath(state);
            script.Append($"printf '%s\\n' '{NewDigest}' > '{ToPosix(runningDigestPath)}'; ");
            script.Append($"curl -fsS -X POST {app.BaseUrl}/deploy-flip >/dev/null");
        }
        else
        {
            script.Append("exit 1");
        }

        return ["--once", "--", "bash", "-c", script.ToString()];
    }

    /// <summary>
    /// The digest file the fake running-image command reads. It sits beside the gate state when
    /// that directory exists; an unwritable-state test gets a temp file instead so the pre-check
    /// can still read the old running image before the state write fails.
    /// </summary>
    private static string RunningDigestPath(string statePath)
    {
        var fullState = Path.GetFullPath(statePath);
        var directory = Path.GetDirectoryName(fullState);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            directory = Path.GetTempPath();
        }

        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(fullState)))[..16];
        return Path.Combine(directory, $"atrium-gate-running-{key}");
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
