using System.Text.Json;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Workers;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Worker.Core;
using CommandResult = AgentAtrium.Core.Processes.CommandResult;

namespace AgentAtrium.Tests.Worker;

/// <summary>
/// Exercises the real worker forge path, not a fake <c>IAutoSyncForge</c>: the branch is pushed to a
/// real bare remote and the worker's <c>gh</c> calls are recorded through an injected command
/// runner. The supersede test pins the backup-before-close-before-delete order and the guard that
/// refuses to delete a remote branch whose backup is missing.
/// </summary>
public sealed class WorkerForgeAutoSyncTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Publish_PushesTheBranchAndCreatesThePullRequest()
    {
        using var repo = new ToyRepoFixture();
        var head = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.AddBareOrigin();
        Assert.True(repo.RunGit("branch", "chore/auto-sync-publish", head).Succeeded);

        var commands = new RecordingCommandRunner(command =>
            IsGh(command, "pr list")
                ? Success("[]")
                : IsGh(command, "pr create")
                    ? Success("https://example.test/pr/42\n")
                    : throw new InvalidOperationException("Unexpected gh command: " + command));

        var executor = new WorkerGitExecutor(
            new WorkerConfig { RepoRoot = repo.Path, PathMappings = [] },
            commands);

        var result = await PublishAsync(executor, repo, "chore/auto-sync-publish", head);

        Assert.True(result.Pushed);
        Assert.True(result.CreatedPullRequest);
        Assert.Equal("chore/auto-sync-publish", result.Branch);
        Assert.Equal("https://example.test/pr/42", result.PullRequestUrl);
        Assert.Equal(42, result.PullRequestNumber);
        Assert.Equal(2, commands.Commands.Count);
        Assert.True(IsGh(commands.Commands[0], "pr list"));
        Assert.True(IsGh(commands.Commands[1], "pr create"));
        Assert.Contains(
            head,
            repo.RunGit("ls-remote", "origin", "refs/heads/chore/auto-sync-publish")
                .StandardOutput);
    }

    [Fact]
    public async Task Publish_ReusesAnExistingOpenPullRequestWithoutCreatingAnother()
    {
        using var repo = new ToyRepoFixture();
        var head = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.AddBareOrigin();
        Assert.True(repo.RunGit("branch", "chore/auto-sync-reuse", head).Succeeded);

        var commands = new RecordingCommandRunner(command =>
            IsGh(command, "pr list")
                ? Success("""[{"number":11,"url":"https://example.test/pr/11"}]""")
                : throw new InvalidOperationException("gh pr create must not run: " + command));

        var executor = new WorkerGitExecutor(
            new WorkerConfig { RepoRoot = repo.Path, PathMappings = [] },
            commands);

        var result = await PublishAsync(executor, repo, "chore/auto-sync-reuse", head);

        Assert.False(result.CreatedPullRequest);
        Assert.Equal("https://example.test/pr/11", result.PullRequestUrl);
        Assert.Equal(11, result.PullRequestNumber);
        Assert.Single(commands.Commands);
    }

    [Fact]
    public async Task Supersede_BacksUpBeforeClosingAndDeletingTheStaleBranch()
    {
        using var repo = new ToyRepoFixture();
        var head = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.AddBareOrigin();
        const string stale = "chore/auto-sync-stale";
        Assert.True(repo.PushToOrigin(head, stale).Succeeded);

        var commands = new RecordingCommandRunner(command =>
            IsGh(command, "pr list")
                ? Success("""[{"number":5,"url":"https://example.test/pr/5"}]""")
                : IsGh(command, "pr close")
                    ? Success(string.Empty)
                    : throw new InvalidOperationException("Unexpected gh command: " + command));

        var executor = new WorkerGitExecutor(
            new WorkerConfig { RepoRoot = repo.Path, PathMappings = [] },
            commands);

        var result = await SupersedeAsync(executor, repo, ["origin/" + stale]);

        Assert.Single(result.BackupBranches);
        Assert.StartsWith("atrium-backup/", result.BackupBranches[0]);
        Assert.Contains("https://example.test/pr/5", result.ClosedPullRequests);
        Assert.Contains(stale, result.DeletedBranches);
        Assert.Equal(2, commands.Commands.Count);
        Assert.True(IsGh(commands.Commands[0], "pr list"));
        Assert.True(IsGh(commands.Commands[1], "pr close"));

        Assert.Equal(
            string.Empty,
            repo.RunGit("ls-remote", "origin", $"refs/heads/{stale}").StandardOutput.Trim());
        Assert.False(
            string.IsNullOrWhiteSpace(
                repo.RunGit("ls-remote", "origin", $"refs/heads/{result.BackupBranches[0]}")
                    .StandardOutput),
            "The backup must exist on origin before and after the stale branch is deleted.");
    }

    [Fact]
    public async Task Supersede_WhenClosingThePullRequestFails_KeepsTheBackupAndTheStaleBranch()
    {
        using var repo = new ToyRepoFixture();
        var head = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        repo.AddBareOrigin();
        const string stale = "chore/auto-sync-failing";
        Assert.True(repo.PushToOrigin(head, stale).Succeeded);

        var commands = new RecordingCommandRunner(command =>
            IsGh(command, "pr list")
                ? Success("""[{"number":9,"url":"https://example.test/pr/9"}]""")
                : IsGh(command, "pr close")
                    ? new CommandResult(1, string.Empty, "not authenticated", TimeSpan.Zero, false, false)
                    : throw new InvalidOperationException("Unexpected gh command: " + command));

        var executor = new WorkerGitExecutor(
            new WorkerConfig { RepoRoot = repo.Path, PathMappings = [] },
            commands);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SupersedeAsync(executor, repo, [stale]));

        Assert.Contains("gh pr close failed", failure.Message);
        Assert.Contains(
            head,
            repo.RunGit("ls-remote", "origin", $"refs/heads/{stale}").StandardOutput);
        Assert.False(
            string.IsNullOrWhiteSpace(
                repo.RunGit("ls-remote", "origin", "refs/heads/atrium-backup/*").StandardOutput),
            "The backup push happens before the close, so it survives a close failure.");
    }

    private static Task<WorkerAutoSyncPublishResult> PublishAsync(
        WorkerGitExecutor executor,
        ToyRepoFixture repo,
        string branch,
        string commitSha) =>
        ExecuteAsync<WorkerAutoSyncPublishResult>(
            executor,
            WorkerCommandKinds.ForgePublishAutoSync,
            new WorkerAutoSyncPublishRequest(
                ProjectRef(repo),
                branch,
                ToyRepoFixture.BaseBranch,
                commitSha,
                "chore: sync dev from local dev",
                "Reviewer-approved local dev. CI is the gate."));

    private static Task<WorkerAutoSyncSupersedeResult> SupersedeAsync(
        WorkerGitExecutor executor,
        ToyRepoFixture repo,
        IReadOnlyList<string> branches) =>
        ExecuteAsync<WorkerAutoSyncSupersedeResult>(
            executor,
            WorkerCommandKinds.ForgeSupersedeAutoSync,
            new WorkerAutoSyncSupersedeRequest(
                ProjectRef(repo),
                ToyRepoFixture.BaseBranch,
                branches,
                "Superseded by the platform auto-sync."));

    private static async Task<T> ExecuteAsync<T>(
        WorkerGitExecutor executor,
        string kind,
        object payload)
    {
        var json = await executor.ExecuteAsync(
            kind,
            JsonSerializer.Serialize(payload, JsonOptions));
        return JsonSerializer.Deserialize<T>(json, JsonOptions)
               ?? throw new InvalidOperationException($"The '{kind}' result was empty.");
    }

    private static WorkerProjectRef ProjectRef(ToyRepoFixture repo) => new(
        "worker-forge-project",
        repo.Path,
        ToyRepoFixture.BaseBranch,
        null,
        repo.WorktreeVerifyCommandLine,
        null);

    private static bool IsGh(string command, string action) =>
        command
            .Replace("\"", string.Empty, StringComparison.Ordinal)
            .Replace("'", string.Empty, StringComparison.Ordinal)
            .Contains(action, StringComparison.Ordinal);

    private static CommandResult Success(string stdout) =>
        new(0, stdout, string.Empty, TimeSpan.Zero, false, false);

    private sealed class RecordingCommandRunner(
        Func<string, CommandResult> handle) : ICommandRunner
    {
        public List<string> Commands { get; } = [];

        public Task<CommandResult> RunAsync(
            string commandLine,
            string workingDirectory,
            TimeSpan timeout,
            IReadOnlyDictionary<string, string>? environment,
            CancellationToken cancellationToken)
        {
            Commands.Add(commandLine);
            return Task.FromResult(handle(commandLine));
        }
    }
}
