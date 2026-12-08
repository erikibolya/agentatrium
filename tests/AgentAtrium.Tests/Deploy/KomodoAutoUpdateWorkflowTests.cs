namespace AgentAtrium.Tests.Deploy;

/// <summary>
/// The manual Komodo trigger is a legacy, gated path. CI publishes only; the Holly gate is the
/// deployer. These tests keep the workflow from reintroducing an ungated webhook and keep the
/// manual script's signing and drain contract aligned with its runbook.
/// </summary>
public sealed class KomodoAutoUpdateWorkflowTests
{
    [Fact]
    public void CiWorkflow_DoesNotTriggerKomodoOutsideTheHollyGate()
    {
        var workflow = DeployScriptHarness.ReadRepoFile(".github/workflows/ci.yml");

        var buildImage = workflow.IndexOf("name: Build image", StringComparison.Ordinal);
        var pushImage = workflow.IndexOf("name: Push image", StringComparison.Ordinal);

        Assert.True(buildImage >= 0, "The publish job must build the image.");
        Assert.True(pushImage > buildImage, "The image must be pushed only after a successful build.");

        // A webhook from CI would restart the app outside the drain. The Holly gate owns the
        // deploy, and Global Auto Update is disabled.
        Assert.DoesNotContain("name: Trigger Komodo auto-update", workflow);
        Assert.DoesNotContain("KOMODO_AUTO_UPDATE_WEBHOOK_URL", workflow);
        Assert.DoesNotContain("KOMODO_AUTO_UPDATE_WEBHOOK_SECRET", workflow);
        Assert.DoesNotContain("KOMODO_WEBHOOK_BODY", workflow);
        Assert.DoesNotContain("ATRIUM_MAINTENANCE_DRAINED", workflow);
        Assert.Contains("deploy/komodo/holly-deploy-gate.md", workflow);
    }

    [Fact]
    public void CiWorkflow_RunsTheSigningSelfTestOnEveryPullRequest()
    {
        var workflow = DeployScriptHarness.ReadRepoFile(".github/workflows/ci.yml");

        Assert.Contains(
            "run: bash deploy/komodo/trigger-auto-update.sh --self-test",
            workflow);
    }

    [Fact]
    public void TriggerScript_IsSignedAndFailsClosedOnTheDrainGate()
    {
        var script = DeployScriptHarness.ReadRepoFile("deploy/komodo/trigger-auto-update.sh");

        Assert.Contains("X-Hub-Signature-256", script);
        Assert.Contains("openssl dgst -sha256 -hmac", script);
        Assert.Contains("--self-test", script);
        Assert.Contains("KOMODO_AUTO_UPDATE_ENABLED", script);
        Assert.Contains("::warning::", script);
        Assert.Contains("::error::", script);
        Assert.Contains("15-minute", script);
        Assert.Contains("2??)", script);
        Assert.Contains("exit 0", script);
        Assert.Contains("exit 1", script);
        Assert.Contains("ATRIUM_MAINTENANCE_DRAINED", script);
        Assert.Contains("atrium-maintenance.sh", script);
        Assert.Contains("abort", script);
        Assert.Contains("STILL PAUSED", script);
    }

    [Fact]
    public void SigningSelfTest_MatchesTheGithubWebhookHmac()
    {
        var result = DeployScriptHarness.RunScript("deploy/komodo/trigger-auto-update.sh", ["--self-test"]);

        Assert.True(
            result.ExitCode == 0,
            $"Komodo webhook signing self-test failed.{Environment.NewLine}{result.Stdout}{result.Stderr}");
        Assert.Contains("self-test passed", result.Stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TriggerScript_WithoutConfiguration_WarnsAndExitsZero()
    {
        var result = DeployScriptHarness.RunScript(
            "deploy/komodo/trigger-auto-update.sh",
            [],
            new Dictionary<string, string>
            {
                ["KOMODO_AUTO_UPDATE_WEBHOOK_URL"] = string.Empty,
                ["KOMODO_AUTO_UPDATE_WEBHOOK_SECRET"] = string.Empty,
                ["KOMODO_AUTO_UPDATE_ENABLED"] = "true",
            });

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("::warning::", result.Stdout);
        Assert.Contains("15-minute", result.Stdout);
    }

    [Fact]
    public void Runbook_DocumentsSetupRotationDisableAndTheSingleDeployerRule()
    {
        var runbook = DeployScriptHarness.ReadRepoFile("deploy/komodo/auto-update.md");

        foreach (var token in new[]
                 {
                     "KOMODO_AUTO_UPDATE_WEBHOOK_URL",
                     "KOMODO_AUTO_UPDATE_WEBHOOK_SECRET",
                     "KOMODO_AUTO_UPDATE_ENABLED",
                     "rotate",
                     "disable",
                     "15-minute",
                     "X-Hub-Signature-256",
                     "holly-deploy-gate",
                     "Global Auto Update",
                     "one deployer",
                     "auto_update = false",
                 })
        {
            Assert.Contains(token, runbook, StringComparison.OrdinalIgnoreCase);
        }
    }
}
