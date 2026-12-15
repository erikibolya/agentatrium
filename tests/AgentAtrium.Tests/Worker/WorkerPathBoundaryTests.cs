using AgentAtrium.Core.Workers;
using AgentAtrium.Worker.Core;

namespace AgentAtrium.Tests.Worker;

public sealed class WorkerPathBoundaryTests
{
    private static readonly WorkerConfig Config = new()
    {
        RepoRoot = "/home/worker/AgentAtrium",
        PathMappings =
        [
            new WorkerPathMapping(@"D:\dev\AgentAtrium", "/home/worker/AgentAtrium")
        ]
    };

    [Fact]
    public void MapInsideRoots_MapsServerWorktreeUnderTheConfiguredRepositoryRoot()
    {
        var mapper = new WorkerPathMapper(Config.PathMappings);
        var roots = WorkerPathMapper.AllowedLocalRoots(Config);

        var mapped = mapper.MapInsideRoots(
            @"D:\dev\AgentAtrium\.atrium\worktrees\abc\tests\file.cs",
            roots);

        Assert.Equal(
            Path.GetFullPath("/home/worker/AgentAtrium/.atrium/worktrees/abc/tests/file.cs"),
            mapped);
    }

    [Fact]
    public void MapInsideRoots_RejectsTraversalOutsideTheRepositoryRoot()
    {
        var mapper = new WorkerPathMapper(Config.PathMappings);
        var roots = WorkerPathMapper.AllowedLocalRoots(Config);

        var error = Assert.Throws<UnauthorizedAccessException>(
            () => mapper.MapInsideRoots(@"D:\dev\AgentAtrium\..\..\etc\passwd", roots));

        Assert.Contains("outside the configured repository roots", error.Message);
    }

    [Fact]
    public void EnsureInsideRoots_RejectsSiblingPrefixThatOnlySharesText()
    {
        var roots = new[] { "/home/worker/AgentAtrium" };

        Assert.Throws<UnauthorizedAccessException>(
            () => WorkerPathMapper.EnsureInsideRoots("/home/worker/AgentAtrium-evil/file", roots));
        Assert.Equal(
            Path.GetFullPath("/home/worker/AgentAtrium/worktree/file"),
            WorkerPathMapper.EnsureInsideRoots("/home/worker/AgentAtrium/worktree/file", roots));
    }
}
