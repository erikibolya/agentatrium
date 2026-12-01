using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class AtriumSeederTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task SeedAsync_WithoutOptions_KeepsTheDocumentedDefaults()
    {
        await Database.SeedAsync();

        await using var db = Database.CreateDbContext();
        var project = await db.Projects.SingleAsync();

        Assert.Equal("AgentAtrium", project.Name);
        Assert.Equal(@"D:\dev\agentatrium", project.RepoPath);
        Assert.Equal("dev", project.DefaultBranch);
        Assert.Equal("dotnet restore AgentAtrium.slnx", project.SetupCommand);
        Assert.Equal("dotnet test AgentAtrium.slnx", project.VerifyCommand);

        var models = await db.Roles
            .OrderBy(role => role.Name)
            .ToDictionaryAsync(role => role.Name, role => role.Model);

        Assert.Equal("anthropic/claude-sonnet-5-5", models["Orchestrator"]);
        Assert.Equal("anthropic/claude-sonnet-5-5", models["Programmer"]);
        Assert.Equal("openai/gpt-5.4", models["Designer"]);
        Assert.Equal("anthropic/claude-sonnet-5-5", models["Reviewer"]);
        Assert.Equal("openai/gpt-5.4-mini", models["QA"]);

        var agentNames = await db.Roles
            .OrderBy(role => role.Name)
            .ToDictionaryAsync(role => role.Name, role => role.AgentName);

        Assert.Equal("orchestrator", agentNames["Orchestrator"]);
        Assert.Equal("programmer", agentNames["Programmer"]);
        Assert.Equal("designer", agentNames["Designer"]);
        Assert.Equal("reviewer", agentNames["Reviewer"]);
        Assert.Equal("qa", agentNames["QA"]);

        // The default seed still includes the demo board, runs and events.
        Assert.NotEmpty(await db.TaskItems.ToListAsync());
        Assert.NotEmpty(await db.Runs.ToListAsync());
        Assert.NotEmpty(await db.RunEvents.ToListAsync());
    }

    [Fact]
    public void FromConfiguration_WithoutTheSection_KeepsTheDefaults()
    {
        var options = AtriumSeedOptions.FromConfiguration(new ConfigurationBuilder().Build());

        Assert.Equal(AtriumSeedOptions.DefaultProjectName, options.ProjectName);
        Assert.Equal(AtriumSeedOptions.DefaultRepoPath, options.RepoPath);
        Assert.Equal(AtriumSeedOptions.DefaultBranchName, options.DefaultBranch);
        Assert.Equal(AtriumSeedOptions.DefaultSetupCommand, options.SetupCommand);
        Assert.Equal(AtriumSeedOptions.DefaultVerifyCommand, options.VerifyCommand);
        Assert.Null(options.Model);
        Assert.Null(options.AgentName);
        Assert.True(options.IncludeDemoData);
    }

    [Fact]
    public async Task SeedAsync_AppliesConfiguredOverridesToTheProjectAndEveryRole()
    {
        var options = AtriumSeedOptions.FromConfiguration(PreviewConfiguration());
        await using var db = Database.CreateDbContext();

        await AtriumSeeder.SeedAsync(db, options);

        var project = await db.Projects.SingleAsync();
        Assert.Equal("AgentAtrium Preview", project.Name);
        Assert.Equal("/mnt/c/Users/eriki/source/repos/AgentAtrium", project.RepoPath);
        Assert.Equal("dev", project.DefaultBranch);
        Assert.Equal("dotnet restore AgentAtrium.slnx", project.SetupCommand);
        Assert.Equal("dotnet test AgentAtrium.slnx", project.VerifyCommand);

        var roles = await db.Roles.ToListAsync();
        Assert.Equal(5, roles.Count);
        Assert.All(roles, role => Assert.Equal("openai/gpt-5.4#high", role.Model));
        Assert.All(roles, role => Assert.Equal("build", role.AgentName));

        // IncludeDemoData=false leaves the board and run history empty.
        Assert.Empty(await db.TaskItems.ToListAsync());
        Assert.Empty(await db.Runs.ToListAsync());
        Assert.Empty(await db.RunEvents.ToListAsync());
        Assert.Empty(await db.Approvals.ToListAsync());
    }

    [Fact]
    public async Task SeedAsync_WithoutDemoData_CreatesOnlyTheProjectTeamAndStoppedLoop()
    {
        var options = new AtriumSeedOptions { IncludeDemoData = false };
        await using var db = Database.CreateDbContext();

        await AtriumSeeder.SeedAsync(db, options);

        var project = await db.Projects.SingleAsync();
        Assert.Equal("AgentAtrium", project.Name);
        Assert.Equal(5, await db.Roles.CountAsync());
        Assert.Equal(6, await db.Agents.CountAsync());
        var loop = await db.ProjectLoops.SingleAsync();
        Assert.Equal(project.Id, loop.ProjectId);
        Assert.Equal(LoopStatus.Stopped, loop.Status);
        Assert.Equal(ProjectLoopActors.Seed, loop.UpdatedBy);

        Assert.Empty(await db.TaskItems.ToListAsync());
        Assert.Empty(await db.Runs.ToListAsync());
        Assert.Empty(await db.RunEvents.ToListAsync());
        Assert.Empty(await db.Approvals.ToListAsync());

        var agents = await db.Agents.ToListAsync();
        Assert.All(agents, agent =>
        {
            Assert.Equal(AgentState.Idle, agent.State);
            Assert.Null(agent.CurrentTask);
            Assert.Equal(0m, agent.CostToday);
            Assert.NotNull(agent.StateChangedAt);
        });
    }

    [Fact]
    public async Task SeedAsync_RejectsABlankAgentNameOverrideWithoutWritingAnything()
    {
        await using var db = Database.CreateDbContext();
        var options = new AtriumSeedOptions { AgentName = "   " };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AtriumSeeder.SeedAsync(db, options));

        Assert.Contains("AgentAtrium:Seed:AgentName", error.Message);
        Assert.False(await db.Projects.AnyAsync());
    }

    [Fact]
    public async Task SeedAsync_LeavesExistingProjectsUntouchedOnARerun()
    {
        var preview = AtriumSeedOptions.FromConfiguration(PreviewConfiguration());

        await using (var first = Database.CreateDbContext())
        {
            await AtriumSeeder.SeedAsync(first);
        }

        await using (var second = Database.CreateDbContext())
        {
            await AtriumSeeder.SeedAsync(second, preview);
        }

        await using var db = Database.CreateDbContext();
        var project = await db.Projects.SingleAsync();
        Assert.Equal("AgentAtrium", project.Name);
        Assert.Equal(@"D:\dev\agentatrium", project.RepoPath);
        Assert.Equal(5, await db.Roles.CountAsync());
    }

    [Fact]
    public async Task SeedAsync_RejectsAnInvalidModelOverrideWithoutWritingAnything()
    {
        await using var db = Database.CreateDbContext();
        var options = new AtriumSeedOptions { Model = "not-a-model" };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AtriumSeeder.SeedAsync(db, options));

        Assert.Contains("AgentAtrium:Seed:Model", error.Message);
        Assert.Contains("provider/id", error.Message);
        Assert.False(await db.Projects.AnyAsync());
    }

    [Fact]
    public void FromConfiguration_RejectsAnInvalidModelOverrideClearly()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentAtrium:Seed:Model"] = "openai/gpt-5.4#"
            })
            .Build();

        var error = Assert.Throws<InvalidOperationException>(
            () => AtriumSeedOptions.FromConfiguration(configuration));

        Assert.Contains("AgentAtrium:Seed:Model", error.Message);
        Assert.Contains("variant", error.Message);
    }

    [Fact]
    public void FromConfiguration_RejectsABlankAgentNameClearly()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentAtrium:Seed:AgentName"] = "   "
            })
            .Build();

        var error = Assert.Throws<InvalidOperationException>(
            () => AtriumSeedOptions.FromConfiguration(configuration));

        Assert.Contains("AgentAtrium:Seed:AgentName", error.Message);
    }

    [Fact]
    public async Task DatabaseInitializer_SeedsTheConfiguredProject()
    {
        var initializer = new DatabaseInitializer(
            Database.CreateFactory(),
            PreviewConfiguration(),
            NullLogger<DatabaseInitializer>.Instance);

        await initializer.StartAsync(CancellationToken.None);

        await using var db = Database.CreateDbContext();
        var project = await db.Projects.SingleAsync();
        Assert.Equal("AgentAtrium Preview", project.Name);
        Assert.Equal("/mnt/c/Users/eriki/source/repos/AgentAtrium", project.RepoPath);
        Assert.All(await db.Roles.ToListAsync(), role =>
        {
            Assert.Equal("openai/gpt-5.4#high", role.Model);
            Assert.Equal("build", role.AgentName);
        });
        Assert.Empty(await db.TaskItems.ToListAsync());
        Assert.Empty(await db.Runs.ToListAsync());
    }

    [Fact]
    public async Task DatabaseInitializer_RejectsAnInvalidModelBeforeTouchingTheDatabase()
    {
        var factory = new RecordingFactory();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentAtrium:Seed:Model"] = "missing-provider"
            })
            .Build();
        var initializer = new DatabaseInitializer(
            factory,
            configuration,
            NullLogger<DatabaseInitializer>.Instance);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => initializer.StartAsync(CancellationToken.None));

        Assert.Contains("AgentAtrium:Seed:Model", error.Message);
        Assert.False(factory.WasCalled);
    }

    [Fact]
    public void ModelOverrideNormalizesProviderIdAndVariant()
    {
        var options = new AtriumSeedOptions { Model = "  openrouter/anthropic/claude-sonnet-4#high  " };
        options.Normalize();
        options.Validate();

        Assert.Equal("openrouter/anthropic/claude-sonnet-4#high", options.ResolveModel());
    }

    private static IConfiguration PreviewConfiguration() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentAtrium:Seed:ProjectName"] = "AgentAtrium Preview",
                ["AgentAtrium:Seed:RepoPath"] = "/mnt/c/Users/eriki/source/repos/AgentAtrium",
                ["AgentAtrium:Seed:DefaultBranch"] = "dev",
                ["AgentAtrium:Seed:SetupCommand"] = "dotnet restore AgentAtrium.slnx",
                ["AgentAtrium:Seed:VerifyCommand"] = "dotnet test AgentAtrium.slnx",
                ["AgentAtrium:Seed:Model"] = "openai/gpt-5.4#high",
                ["AgentAtrium:Seed:AgentName"] = "build",
                ["AgentAtrium:Seed:IncludeDemoData"] = "false"
            })
            .Build();

    private sealed class RecordingFactory : IDbContextFactory<AtriumDbContext>
    {
        public bool WasCalled { get; private set; }

        public AtriumDbContext CreateDbContext()
        {
            WasCalled = true;
            throw new InvalidOperationException("The initializer must validate the seed options first.");
        }

        public Task<AtriumDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            WasCalled = true;
            return Task.FromException<AtriumDbContext>(
                new InvalidOperationException("The initializer must validate the seed options first."));
        }
    }
}
