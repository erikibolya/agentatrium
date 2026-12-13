using System.Text.Json;
using AgentAtrium.Tests.Database;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// Run by two concurrent <c>dotnet vstest</c> suites in separate worktree copies. It reports the
/// container, database, temp directory and assembly path this process actually used so the parent
/// test can prove the suites did not share them. Without the probe output variable the test is a
/// normal no-op inside the ordinary suite.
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

        var payload = new ProbePayload(
            Environment.ProcessId,
            fixture.ContainerId,
            fixture.DatabaseName,
            Path.GetTempPath(),
            typeof(ParallelSuiteIsolationProbeTests).Assembly.Location,
            projectCount);

        await File.WriteAllTextAsync(
            outputPath,
            JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    public sealed record ProbePayload(
        int ProcessId,
        string ContainerId,
        string DatabaseName,
        string TempPath,
        string AssemblyPath,
        int ProjectCount);
}
