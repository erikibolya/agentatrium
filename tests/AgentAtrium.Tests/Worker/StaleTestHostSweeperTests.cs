using System.Text.Json;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Workers;
using AgentAtrium.Worker.Core;

namespace AgentAtrium.Tests.Worker;

/// <summary>
/// The verify build must not fail with MSB3026/MSB3027 because a finished agent session left a
/// test host holding the worktree's DLLs. Selection is path-scoped and worker wiring is asserted
/// so the sweep cannot silently disappear from <c>command.run</c>.
/// </summary>
public sealed class StaleTestHostSweeperTests
{
    private static readonly string Root = Path.Combine(
        Path.GetTempPath(),
        "atrium-sweep-tests",
        "01a25d8b090e7a0cb7002ec488a08ca8");

    [Fact]
    public void Selection_KillsOnlyTestHostsInsideTheGivenWorktree()
    {
        var hostInside = Path.Combine(Root, "tests", "AgentAtrium.Tests", "bin", "Debug", "net10.0", "testhost.exe");
        var hostInSibling = Path.Combine(Root + "-other", "tests", "AgentAtrium.Tests", "bin", "testhost.exe");
        var dotnetInside = Path.Combine(Root, "src", "AgentAtrium.Web", "bin", "Debug", "net10.0", "AgentAtrium.Web.exe");
        var hostOutside = Path.Combine(Path.GetTempPath(), "elsewhere", "testhost.exe");

        var selected = StaleTestHostSweeper.SelectStaleTestHosts(
            [
                new StaleTestHostSweeper.ProcessSnapshot(101, "testhost", hostInside),
                new StaleTestHostSweeper.ProcessSnapshot(102, "testhost", hostInSibling),
                new StaleTestHostSweeper.ProcessSnapshot(103, "AgentAtrium.Web", dotnetInside),
                new StaleTestHostSweeper.ProcessSnapshot(104, "testhost", hostOutside),
                new StaleTestHostSweeper.ProcessSnapshot(105, "testhost", null)
            ],
            Root,
            currentProcessId: 999);

        Assert.Equal(new[] { 101 }, selected);
    }

    [Fact]
    public void Selection_MatchesTheX86HostNameAndNeverTheSweeperItself()
    {
        var path = Path.Combine(Root, "tests", "bin", "testhost.x86.exe");

        var selected = StaleTestHostSweeper.SelectStaleTestHosts(
            [
                new StaleTestHostSweeper.ProcessSnapshot(201, "TestHost.x86", path),
                new StaleTestHostSweeper.ProcessSnapshot(202, "testhost", path)
            ],
            Root,
            currentProcessId: 201);

        Assert.Equal(new[] { 202 }, selected);
    }

    [Fact]
    public void NameAndRootChecks_AreBoundaryAware()
    {
        Assert.True(StaleTestHostSweeper.IsTestHostProcessName("testhost"));
        Assert.True(StaleTestHostSweeper.IsTestHostProcessName("TESTHOST.X86"));
        Assert.False(StaleTestHostSweeper.IsTestHostProcessName("testhost.exe"));
        Assert.False(StaleTestHostSweeper.IsTestHostProcessName("dotnet"));

        Assert.True(StaleTestHostSweeper.IsUnderRoot(Path.Combine(Root, "a", "testhost.exe"), Root));
        Assert.False(StaleTestHostSweeper.IsUnderRoot(Path.Combine(Root + "-other", "testhost.exe"), Root));
        Assert.False(StaleTestHostSweeper.IsUnderRoot(Root, Root));
    }

    [Fact]
    public async Task CommandRun_SweepsTheMappedWorktreeOnlyWhenTheRequestAsksForIt()
    {
        var swept = new List<string>();
        var runner = new RecordingCommandRunner();
        var config = new WorkerConfig { RepoRoot = Path.GetTempPath() };
        var executor = new WorkerGitExecutor(
            config,
            runner,
            worktree =>
            {
                swept.Add(worktree);
                return 2;
            });

        await executor.ExecuteAsync(
            WorkerCommandKinds.CommandRun,
            Serialize(new WorkerProcessRequest("dotnet build AgentAtrium.slnx", Root, 60_000, null)
            {
                SweepStaleTestHosts = true
            }));
        await executor.ExecuteAsync(
            WorkerCommandKinds.CommandRun,
            Serialize(new WorkerProcessRequest("git rev-parse HEAD", Root, 60_000, null)));

        Assert.Equal(new[] { Root }, swept);
        Assert.Equal(2, runner.WorkingDirectories.Count);
        Assert.All(runner.WorkingDirectories, directory => Assert.Equal(Root, directory));
    }

    private static string Serialize(WorkerProcessRequest request) =>
        JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private sealed class RecordingCommandRunner : ICommandRunner
    {
        public List<string> WorkingDirectories { get; } = [];

        public Task<CommandResult> RunAsync(
            string commandLine,
            string workingDirectory,
            TimeSpan timeout,
            IReadOnlyDictionary<string, string>? environment,
            CancellationToken cancellationToken)
        {
            WorkingDirectories.Add(workingDirectory);
            return Task.FromResult(new CommandResult(0, string.Empty, string.Empty, TimeSpan.Zero, false, false));
        }
    }
}
