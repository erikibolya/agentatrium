using System.Text.Json;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// Run by two concurrent <c>dotnet test</c> suites in separate worktree copies. It reports the
/// worktree root, build output paths, testhost process, container, database, temp directory and
/// assembly path this process actually used so the parent test can prove the suites did not share
/// them. Without the probe output variable the test is a normal no-op inside the ordinary suite.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class ParallelSuiteIsolationProbeTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    public const string OutputVariable = "ATRIUM_SUITE_PROBE_OUTPUT";

    [Fact]
    public async Task Probe_ReportsTheContainerDatabaseTempAndAssemblyUsedByThisProcess()
    {
        var outputPath = Environment.GetEnvironmentVariable(OutputVariable);
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            return;
        }

        // Touch the real database so the probe proves the fixture is migrated and reachable.
        await using var db = Database.CreateDbContext();
        var projectCount = await db.Projects.CountAsync();

        var assemblyPath = typeof(ParallelSuiteIsolationProbeTests).Assembly.Location;
        var worktreeRoot = FindWorktreeRoot();
        var projectDirectory = FindProjectDirectory(assemblyPath);
        var payload = new ProbePayload(
            Environment.ProcessId,
            worktreeRoot,
            Path.GetDirectoryName(Path.GetFullPath(assemblyPath))!,
            Path.Combine(projectDirectory, "obj"),
            Fixture.ContainerId,
            Fixture.DatabaseName,
            Path.GetTempPath(),
            assemblyPath,
            projectCount);

        await File.WriteAllTextAsync(
            outputPath,
            JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private static string FindWorktreeRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AgentAtrium.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            "The worktree root could not be located from " + AppContext.BaseDirectory);
    }

    private static string FindProjectDirectory(string assemblyPath)
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(assemblyPath))!);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AgentAtrium.Tests.csproj")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            "The test project directory could not be located from " + assemblyPath);
    }

    public sealed record ProbePayload(
        int TestHostProcessId,
        string WorktreeRoot,
        string BinOutputPath,
        string ObjOutputPath,
        string ContainerId,
        string DatabaseName,
        string TempPath,
        string AssemblyPath,
        int ProjectCount);
}
