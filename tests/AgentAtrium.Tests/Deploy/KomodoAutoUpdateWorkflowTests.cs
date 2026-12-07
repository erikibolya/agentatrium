using System.Diagnostics;

namespace AgentAtrium.Tests.Deploy;

/// <summary>
/// The Komodo trigger is a deployment contract: the drain runs before the image push, the trigger
/// runs after it, the hook must be signed, and neither an unconfigured secret nor a Komodo outage
/// may turn a green publish red. These tests keep the workflow, the script and the runbook aligned.
/// </summary>
public sealed class KomodoAutoUpdateWorkflowTests
{
    [Fact]
    public void CiWorkflow_TriggersKomodoAfterTheImagePushOnDevOnly()
    {
        var workflow = ReadRepoFile(".github/workflows/ci.yml");

        var buildImage = workflow.IndexOf("name: Build image", StringComparison.Ordinal);
        var pushImage = workflow.IndexOf("name: Push image", StringComparison.Ordinal);
        var trigger = workflow.IndexOf("name: Trigger Komodo auto-update", StringComparison.Ordinal);

        Assert.True(buildImage >= 0, "The publish job must build the image.");
        Assert.True(pushImage > buildImage, "The image must be pushed only after a successful build.");
        Assert.True(trigger > pushImage, "The Komodo trigger must run after the image push.");

        var triggerStep = workflow[trigger..];
        Assert.Contains("if: github.ref == 'refs/heads/dev'", triggerStep);
        Assert.Contains("continue-on-error: true", triggerStep);
        Assert.Contains(
            "KOMODO_AUTO_UPDATE_WEBHOOK_URL: ${{ secrets.KOMODO_AUTO_UPDATE_WEBHOOK_URL }}",
            triggerStep);
        Assert.Contains(
            "KOMODO_AUTO_UPDATE_WEBHOOK_SECRET: ${{ secrets.KOMODO_AUTO_UPDATE_WEBHOOK_SECRET }}",
            triggerStep);
        Assert.Contains("run: bash deploy/komodo/trigger-auto-update.sh", triggerStep);
        Assert.DoesNotContain("KOMODO_AUTO_UPDATE_WEBHOOK_URL: http", triggerStep);
    }

    [Fact]
    public void CiWorkflow_RunsTheSigningSelfTestOnEveryPullRequest()
    {
        var workflow = ReadRepoFile(".github/workflows/ci.yml");

        Assert.Contains(
            "run: bash deploy/komodo/trigger-auto-update.sh --self-test",
            workflow);
    }

    [Fact]
    public void TriggerScript_IsSignedAndFailsClosedOnTheDrainGate()
    {
        var script = ReadRepoFile("deploy/komodo/trigger-auto-update.sh");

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
    }

    [Fact]
    public void SigningSelfTest_MatchesTheGithubWebhookHmac()
    {
        var result = RunScript(["--self-test"]);

        Assert.True(
            result.ExitCode == 0,
            $"Komodo webhook signing self-test failed.{Environment.NewLine}{result.Stdout}{result.Stderr}");
        Assert.Contains("self-test passed", result.Stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TriggerScript_WithoutConfiguration_WarnsAndExitsZero()
    {
        var result = RunScript([], new Dictionary<string, string>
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
    public void Runbook_DocumentsSetupRotationDisableAndTheScheduleFallback()
    {
        var runbook = ReadRepoFile("deploy/komodo/auto-update.md");

        foreach (var token in new[]
                 {
                     "KOMODO_AUTO_UPDATE_WEBHOOK_URL",
                     "KOMODO_AUTO_UPDATE_WEBHOOK_SECRET",
                     "KOMODO_AUTO_UPDATE_ENABLED",
                     "rotate",
                     "disable",
                     "15-minute",
                     "X-Hub-Signature-256",
                 })
        {
            Assert.Contains(token, runbook, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static (int ExitCode, string Stdout, string Stderr) RunScript(
        string[] arguments,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var bash = FindBash();
        Assert.True(bash is not null, "The Komodo trigger script needs bash (Git Bash on Windows).");

        var start = new ProcessStartInfo(bash!)
        {
            WorkingDirectory = RepoRoot(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("deploy/komodo/trigger-auto-update.sh");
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

        // Use the Git Bash on PATH, not C:\Windows\System32\bash.exe (WSL) or the
        // WindowsApps alias, which would run the script in a different environment.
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
