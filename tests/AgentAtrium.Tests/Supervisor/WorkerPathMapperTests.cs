using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// The server-side half of the path mapping. A mapping must return the worker's real directory:
/// an exact prefix maps to the local root with its separator, Windows-style local paths match
/// case-insensitively, and the join always uses the local path's own separator.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class WorkerPathMapperTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task MapAsync_MapsAnExactPrefixToTheLocalRootWithoutLosingTheWindowsSeparator()
    {
        var (mapper, workerId) = await CreateMapperAsync(new WorkerPathMapping("/mnt/user", @"Z:\"));

        Assert.Equal(@"Z:\", await mapper.MapAsync(workerId, "/mnt/user"));
        Assert.Equal(@"Z:\", await mapper.MapAsync(workerId, "/mnt/user/"));
        Assert.Equal(@"Z:\repos\app", await mapper.MapAsync(workerId, "/mnt/user/repos/app"));
    }

    [Fact]
    public async Task MapAsync_MatchesWindowsLocalPrefixesCaseInsensitively()
    {
        var (mapper, workerId) = await CreateMapperAsync(new WorkerPathMapping("/mnt/user", @"Z:\"));

        Assert.Equal(@"Z:\", await mapper.MapAsync(workerId, "/MNT/USER"));
        Assert.Equal(@"Z:\repos\app", await mapper.MapAsync(workerId, "/MNT/User/repos/app"));
    }

    [Fact]
    public async Task MapAsync_KeepsUnixLocalPrefixesCaseSensitive()
    {
        var (mapper, workerId) = await CreateMapperAsync(new WorkerPathMapping("/mnt/user", "/srv/atrium"));

        Assert.Equal("/srv/atrium/repos/app", await mapper.MapAsync(workerId, "/mnt/user/repos/app"));
        Assert.Equal("/MNT/user/repos/app", await mapper.MapAsync(workerId, "/MNT/user/repos/app"));
    }

    [Fact]
    public async Task MapAsync_HandlesTrailingSeparatorsOnBothSides()
    {
        var (mapper, workerId) = await CreateMapperAsync(new WorkerPathMapping("/mnt/user/", "/srv/atrium/"));

        Assert.Equal("/srv/atrium", await mapper.MapAsync(workerId, "/mnt/user"));
        Assert.Equal("/srv/atrium", await mapper.MapAsync(workerId, "/mnt/user/"));
        Assert.Equal("/srv/atrium/repos", await mapper.MapAsync(workerId, "/mnt/user/repos"));
    }

    [Fact]
    public async Task MapAsync_JoinsUncAndWindowsRootsWithTheLocalSeparator()
    {
        var (unc, uncWorkerId) = await CreateMapperAsync(new WorkerPathMapping("/mnt/user", @"\\server\share\"));

        Assert.Equal(@"\\server\share\", await unc.MapAsync(uncWorkerId, "/mnt/user"));
        Assert.Equal(@"\\server\share\repos\app", await unc.MapAsync(uncWorkerId, "/mnt/user/repos/app"));

        var (bareUnc, bareUncWorkerId) =
            await CreateMapperAsync(new WorkerPathMapping("/mnt/archive", @"\\server\share"));

        Assert.Equal(@"\\server\share", await bareUnc.MapAsync(bareUncWorkerId, "/mnt/archive"));
        Assert.Equal(
            @"\\server\share\repos\app",
            await bareUnc.MapAsync(bareUncWorkerId, "/mnt/archive/repos/app"));

        var (drive, driveWorkerId) = await CreateMapperAsync(new WorkerPathMapping("/mnt/other", @"Y:\dev"));

        Assert.Equal(@"Y:\dev\repos\app", await drive.MapAsync(driveWorkerId, "/mnt/other/repos/app"));
    }

    [Fact]
    public async Task MapAsync_UsesTheLongestPrefixAndLeavesUnmappedPathsAlone()
    {
        var (mapper, workerId) = await CreateMapperAsync(
            new WorkerPathMapping("/mnt/user", @"Z:\"),
            new WorkerPathMapping("/mnt/user/Development", @"Y:\dev"));

        Assert.Equal(
            @"Y:\dev\repos\app",
            await mapper.MapAsync(workerId, "/mnt/user/Development/repos/app"));
        Assert.Equal(@"Z:\other", await mapper.MapAsync(workerId, "/mnt/user/other"));
        Assert.Equal("/not/mapped", await mapper.MapAsync(workerId, "/not/mapped"));
    }

    [Fact]
    public async Task UnmapAsync_ReversesTheLongestLocalPrefixWithoutChangingTheMappingDirection()
    {
        var (mapper, workerId) = await CreateMapperAsync(
            new WorkerPathMapping("/mnt/user", @"Z:\"),
            new WorkerPathMapping("/mnt/user/Development", @"Y:\dev"));

        Assert.Equal(
            "/mnt/user/Development/repos/app",
            await mapper.UnmapAsync(workerId, @"Y:\dev\repos\app"));
        Assert.Equal("/mnt/user/other", await mapper.UnmapAsync(workerId, @"Z:\other"));
        Assert.Equal("/not/mapped", await mapper.UnmapAsync(workerId, "/not/mapped"));
    }

    [Fact]
    public async Task UnmapAsync_MatchesWindowsLocalRootsCaseInsensitivelyAndKeepsUnixRootsCaseSensitive()
    {
        var (windows, windowsWorkerId) = await CreateMapperAsync(
            new WorkerPathMapping("/mnt/user", @"Z:\"));

        // The local prefix matches case-insensitively; the remainder keeps the case it reported.
        Assert.Equal(
            "/mnt/user/REPOS/app",
            await windows.UnmapAsync(windowsWorkerId, @"z:\REPOS\app"));

        var (unix, unixWorkerId) = await CreateMapperAsync(
            new WorkerPathMapping("/mnt/user", "/srv/atrium"));

        Assert.Equal(
            "/mnt/user/repos/app",
            await unix.UnmapAsync(unixWorkerId, "/srv/atrium/repos/app"));
        Assert.Equal(
            "/SRV/atrium/repos/app",
            await unix.UnmapAsync(unixWorkerId, "/SRV/atrium/repos/app"));
    }

    [Fact]
    public async Task UnmapAsync_PreservesAWindowsServerPrefixAndSeparator()
    {
        var (mapper, workerId) = await CreateMapperAsync(
            new WorkerPathMapping(@"D:\dev", @"Z:\"));

        Assert.Equal(@"Z:\repos\app", await mapper.MapAsync(workerId, @"D:\dev\repos\app"));
        Assert.Equal(@"D:\dev", await mapper.UnmapAsync(workerId, @"Z:\"));
        Assert.Equal(@"D:\dev\repos\app", await mapper.UnmapAsync(workerId, @"Z:\repos\app"));
        Assert.True(await mapper.IsSameWorkerDirectoryAsync(
            workerId,
            @"D:\dev\repos\app",
            @"z:\repos\app"));
    }

    [Fact]
    public async Task UnmapAsync_HandlesRootsAndTrailingSeparators()
    {
        var (drive, driveWorkerId) = await CreateMapperAsync(
            new WorkerPathMapping("/mnt/user", @"Z:\"));

        Assert.Equal("/mnt/user", await drive.UnmapAsync(driveWorkerId, @"Z:\"));
        Assert.Equal("/mnt/user", await drive.UnmapAsync(driveWorkerId, "Z:"));
        Assert.Equal("/mnt/user/repos", await drive.UnmapAsync(driveWorkerId, @"Z:\repos/"));

        var (unc, uncWorkerId) = await CreateMapperAsync(
            new WorkerPathMapping("/mnt/user", @"\\server\share\"));

        Assert.Equal("/mnt/user", await unc.UnmapAsync(uncWorkerId, @"\\server\share"));
        Assert.Equal(
            "/mnt/user/repos/app",
            await unc.UnmapAsync(uncWorkerId, @"\\server\share\repos\app"));
    }

    [Fact]
    public async Task IsSameWorkerDirectoryAsync_UsesTheWorkersLocalCaseRuleNotTheServerHostRule()
    {
        var (windows, windowsWorkerId) = await CreateMapperAsync(
            new WorkerPathMapping("/mnt/user", @"Z:\"));

        Assert.True(await windows.IsSameWorkerDirectoryAsync(
            windowsWorkerId,
            "/mnt/user/repos/app",
            @"Z:\repos\app"));
        Assert.True(await windows.IsSameWorkerDirectoryAsync(
            windowsWorkerId,
            "/MNT/USER/Repos/App",
            @"z:\repos\app"));
        Assert.False(await windows.IsSameWorkerDirectoryAsync(
            windowsWorkerId,
            "/mnt/user/repos/app",
            @"Z:\other"));
        Assert.True(await windows.IsSameWorkerDirectoryAsync(
            windowsWorkerId,
            "/mnt/user/",
            @"Z:\"));

        var (unix, unixWorkerId) = await CreateMapperAsync(
            new WorkerPathMapping("/mnt/user", "/srv/atrium"));

        Assert.True(await unix.IsSameWorkerDirectoryAsync(
            unixWorkerId,
            "/mnt/user/repos/app",
            "/srv/atrium/repos/app"));
        Assert.False(await unix.IsSameWorkerDirectoryAsync(
            unixWorkerId,
            "/mnt/user/repos/app",
            "/SRV/atrium/repos/app"));
    }

    [Fact]
    public async Task IsSameWorkerDirectoryAsync_WithoutAMappingComparesTheSameFilesystemPath()
    {
        var (mapper, workerId) = await CreateMapperAsync();

        Assert.True(await mapper.IsSameWorkerDirectoryAsync(
            workerId,
            "/server/worktree",
            "/server/worktree/"));
        Assert.False(await mapper.IsSameWorkerDirectoryAsync(
            workerId,
            "/server/worktree",
            "/server/other-worktree"));
        Assert.False(await mapper.IsSameWorkerDirectoryAsync(
            workerId,
            "/server/worktree",
            string.Empty));
    }

    private async Task<(WorkerPathMapper Mapper, Guid WorkerId)> CreateMapperAsync(
        params WorkerPathMapping[] mappings)
    {
        var workerId = Guid.NewGuid();
        await using (var db = Database.CreateDbContext())
        {
            db.Workers.Add(new WorkerNode
            {
                Id = workerId,
                Name = "path-mapper-" + workerId.ToString("N"),
                TokenHash = "test-token-hash-" + workerId.ToString("N"),
                PathMappingsJson = JsonSerializer.Serialize(mappings)
            });
            await db.SaveChangesAsync();
        }

        return (new WorkerPathMapper(Database.CreateFactory()), workerId);
    }
}
