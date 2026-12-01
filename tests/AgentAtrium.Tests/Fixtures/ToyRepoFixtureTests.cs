using AgentAtrium.Infrastructure.Processes;

namespace AgentAtrium.Tests.Fixtures;

public sealed class ToyRepoFixtureTests
{
    [Fact]
    public void CreatesRepositoryOnDevBranchWithInitialCommit()
    {
        using var repo = new ToyRepoFixture();

        Assert.True(Directory.Exists(repo.Path));

        var branch = repo.RunGit("rev-parse", "--abbrev-ref", "HEAD");
        Assert.True(branch.Succeeded, branch.ToString());
        Assert.Equal(ToyRepoFixture.BaseBranch, branch.StandardOutput.Trim());

        var log = repo.RunGit("log", "--oneline");
        Assert.True(log.Succeeded, log.ToString());
        Assert.Single(log.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries));

        var status = repo.RunGit("status", "--porcelain");
        Assert.True(status.Succeeded, status.ToString());
        Assert.Equal(string.Empty, status.StandardOutput.Trim());

        Assert.Equal("AgentAtrium Tests", repo.RunGit("config", "--get", "user.name").StandardOutput.Trim());
        Assert.Equal("tests@agentatrium.local", repo.RunGit("config", "--get", "user.email").StandardOutput.Trim());
        Assert.Equal("false", repo.RunGit("config", "--get", "commit.gpgsign").StandardOutput.Trim());
        Assert.Equal("false", repo.RunGit("config", "--get", "core.autocrlf").StandardOutput.Trim());
        Assert.Equal("sha1", repo.ObjectFormat);
        Assert.Equal("sha1", repo.RunGit("rev-parse", "--show-object-format").StandardOutput.Trim());

        Assert.True(File.Exists(Path.Combine(repo.Path, "verify.sh")));
        Assert.True(File.Exists(Path.Combine(repo.Path, "verify.cmd")));
    }

    [Fact]
    public void Commit_StagesAndRecordsChange()
    {
        using var repo = new ToyRepoFixture();

        var written = repo.WriteFile("src/app.txt", "hello from the toy repo\n");
        Assert.Equal(Path.Combine(repo.Path, "src", "app.txt"), written);
        Assert.Equal("hello from the toy repo\n", File.ReadAllText(written));

        var commit = repo.Commit("feat: add app file");
        Assert.True(commit.Succeeded, commit.ToString());

        var subject = repo.RunGit("log", "-1", "--pretty=%s");
        Assert.Equal("feat: add app file", subject.StandardOutput.Trim());

        var tracked = repo.RunGit("ls-files");
        Assert.Contains("src/app.txt", tracked.StandardOutput);

        var status = repo.RunGit("status", "--porcelain");
        Assert.Equal(string.Empty, status.StandardOutput.Trim());
    }

    [Fact]
    public void VerifyCommand_FailsWithoutMarkerAndSucceedsWithMarker()
    {
        using var repo = new ToyRepoFixture();

        Assert.Equal(
            Path.Combine(repo.Path, OperatingSystem.IsWindows() ? "verify.cmd" : "verify.sh"),
            repo.VerifyCommand);
        Assert.True(File.Exists(repo.VerifyCommand));
        Assert.Contains(repo.VerifyCommand, repo.VerifyCommandLine);

        var before = repo.RunVerify();
        Assert.False(before.Succeeded, before.ToString());
        Assert.Equal(1, before.ExitCode);
        Assert.Contains("missing verified.marker", before.CombinedOutput);

        repo.WriteFile("verified.marker", "verified\n");

        var after = repo.RunVerify();
        Assert.True(after.Succeeded, after.ToString());
        Assert.Equal(0, after.ExitCode);
        Assert.Contains("verified", after.StandardOutput);
    }

    [Fact]
    public void VerifyCommandLine_IsShellCommandWithoutAShellPrefix()
    {
        using var repo = new ToyRepoFixture();

        var expected = OperatingSystem.IsWindows()
            ? $"call \"{repo.VerifyCommand}\""
            : $"'{repo.VerifyCommand}'";

        Assert.Equal(expected, repo.VerifyCommandLine);
        Assert.DoesNotContain("cmd.exe", repo.VerifyCommandLine);
        Assert.DoesNotContain("/bin/sh", repo.VerifyCommandLine);
    }

    [Fact]
    public async Task VerifyCommandLine_RunsThroughProcessCommandRunner()
    {
        using var repo = new ToyRepoFixture();
        var runner = new ProcessCommandRunner();
        var timeout = TimeSpan.FromSeconds(60);

        var before = await runner.RunAsync(
            repo.VerifyCommandLine, repo.Path, timeout, environment: null, CancellationToken.None);

        Assert.False(before.Succeeded);
        Assert.Equal(1, before.ExitCode);
        Assert.Contains("missing verified.marker", before.Stderr);

        repo.WriteFile("verified.marker", "verified\n");

        var after = await runner.RunAsync(
            repo.VerifyCommandLine, repo.Path, timeout, environment: null, CancellationToken.None);

        Assert.True(after.Succeeded, after.ToString());
        Assert.Equal(0, after.ExitCode);
        Assert.Contains("verified", after.Stdout);
    }

    [Fact]
    public void RunGit_ReturnsFailureWithoutThrowing()
    {
        using var repo = new ToyRepoFixture();

        var result = repo.RunGit("rev-parse", "--verify", "no-such-branch");

        Assert.False(result.Succeeded);
        Assert.NotEqual(0, result.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(result.StandardError));
    }

    [Fact]
    public void Dispose_RemovesTemporaryDirectory()
    {
        var repo = new ToyRepoFixture();
        var path = repo.Path;

        Assert.True(Directory.Exists(path));

        repo.Dispose();

        Assert.False(Directory.Exists(path));
    }
}
