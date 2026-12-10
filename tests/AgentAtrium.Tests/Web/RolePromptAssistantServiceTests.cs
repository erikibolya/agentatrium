using System.Text;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The AI role authoring flow against PostgreSQL and a fake read-only seam. Every successful test
/// also asserts the persisted role count, because the assistant must never write a row by itself.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class RolePromptAssistantServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly string ValidDraft = """
        {
          "displayName": "Release manager",
          "agentName": "release-manager",
          "model": "deepseek/deepseek-flash",
          "systemPrompt": "Own release readiness. Never merge without a verified build.",
          "permissions": { "edit": "deny", "shell": "ask", "subagent": "deny" }
        }
        """;

    [Fact]
    public async Task DraftAsync_SuccessfulDraft_ReturnsEveryFieldAndPersistsNothing()
    {
        var graph = await SeedAsync();
        var before = await CountRolesAsync();
        var agent = new FakeRoleAssistantAgent { Answer = ValidDraft };
        var service = CreateService(agent);

        var result = await service.DraftAsync(graph.Project.Id, "A role that owns releases.");

        Assert.True(result.Succeeded, result.Message);
        Assert.Null(result.Code);
        var draft = Assert.IsType<RolePromptDraft>(result.Draft);
        Assert.Equal("Release manager", draft.DisplayName);
        Assert.Equal("release-manager", draft.AgentName);
        Assert.Equal("deepseek/deepseek-flash", draft.Model);
        Assert.Equal(
            "Own release readiness. Never merge without a verified build.",
            draft.SystemPrompt);
        Assert.Equal(
            "{\"edit\":\"deny\",\"shell\":\"ask\",\"subagent\":\"deny\"}",
            draft.PermissionsJson);

        // The seam only saw the neutral agent, an existing scratch directory and the bounded prompt.
        Assert.Equal(1, agent.CreateCalls);
        Assert.Equal("atrium-role-assistant", agent.AgentName);
        Assert.Equal("deepseek-flash", agent.Model?.Id);
        Assert.Equal("deepseek", agent.Model?.ProviderId);
        Assert.True(agent.DirectoryExisted);
        Assert.StartsWith(
            Path.Combine(graph.Project.RepoPath, ".atrium", "role-assistant"),
            agent.DirectoryPath,
            StringComparison.Ordinal);
        Assert.Contains(graph.Project.Name, agent.LastPrompt);
        Assert.Contains("Shared library", agent.LastPrompt);
        Assert.Contains(graph.Role.Name, agent.LastPrompt);
        Assert.Contains("A role that owns releases.", agent.LastPrompt);
        Assert.Equal(1, agent.AskCalls);
        Assert.Equal(1, agent.StopCalls);

        // The scratch directory is removed after the draft; nothing is left behind.
        Assert.False(Directory.Exists(agent.DirectoryPath));

        // Nothing was written by the assistant.
        Assert.Equal(before, await CountRolesAsync());
    }

    [Fact]
    public async Task DraftAsync_AfterApply_SavesOnlyThroughTheOrdinaryCreateRolePath()
    {
        var graph = await SeedAsync();
        var before = await CountRolesAsync();
        var agent = new FakeRoleAssistantAgent { Answer = ValidDraft };
        var assistant = CreateService(agent);

        var result = await assistant.DraftAsync(graph.Project.Id, "A role that owns releases.");
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(before, await CountRolesAsync());

        // The dialog only prefills the create form; this call is the human confirmation.
        var draft = result.Draft!;
        var settings = CreateSettings();
        var created = await settings.CreateRoleAsync(
            graph.Project.Id,
            new RoleSettingsInput
            {
                Name = draft.DisplayName,
                AgentName = draft.AgentName,
                Model = draft.Model,
                SystemPrompt = draft.SystemPrompt,
                PermissionsJson = draft.PermissionsJson
            });

        Assert.True(created.Succeeded, created.Error);
        Assert.Equal(before + 1, await CountRolesAsync());

        await using var db = Database.CreateDbContext();
        var role = await db.Roles.AsNoTracking().SingleAsync(row => row.Name == "Release manager");
        Assert.Equal("release-manager", role.AgentName);
        Assert.Equal("deepseek/deepseek-flash", role.Model);
        Assert.Equal(
            "Own release readiness. Never merge without a verified build.",
            role.SystemPrompt);
        using var permissions = System.Text.Json.JsonDocument.Parse(role.PermissionsJson);
        Assert.Equal("deny", permissions.RootElement.GetProperty("edit").GetString());
        Assert.Equal("ask", permissions.RootElement.GetProperty("shell").GetString());
        Assert.Equal("deny", permissions.RootElement.GetProperty("subagent").GetString());
    }

    [Fact]
    public async Task DraftAsync_MissingOrUnsafeSharedRoleFailsBeforeAnySession()
    {
        var graph = await SeedAsync();
        var agent = new FakeRoleAssistantAgent { Answer = ValidDraft };
        var service = CreateService(agent);

        await using (var db = Database.CreateDbContext())
        {
            db.Roles.Remove(await db.Roles.SingleAsync(row => row.Name == "Reviewer"));
            await db.SaveChangesAsync();
        }

        var missing = await service.DraftAsync(graph.Project.Id, "A short brief.");
        Assert.Equal(RolePromptAssistantFailureCode.RoleMissing, missing.Code);
        Assert.Equal(0, agent.CreateCalls);

        await using (var db = Database.CreateDbContext())
        {
            db.Roles.Add(new Role
            {
                Name = "Reviewer",
                AgentName = "reviewer",
                Model = "deepseek/deepseek-flash",
                SystemPrompt = "Review one change.",
                PermissionsJson = """{"edit":"allow"}"""
            });
            await db.SaveChangesAsync();
        }

        var unsafeResult = await service.DraftAsync(graph.Project.Id, "A short brief.");
        Assert.Equal(RolePromptAssistantFailureCode.RoleUnsafe, unsafeResult.Code);
        Assert.Equal(0, agent.CreateCalls);
    }

    [Fact]
    public async Task DraftAsync_InvalidModelOrCollidingAgentNameFailsBeforeAnySession()
    {
        var graph = await SeedAsync();
        var agent = new FakeRoleAssistantAgent { Answer = ValidDraft };
        var service = CreateService(agent);

        await using (var db = Database.CreateDbContext())
        {
            var reviewer = await db.Roles.SingleAsync(row => row.Name == "Reviewer");
            reviewer.Model = "not-a-model";
            await db.SaveChangesAsync();
        }

        var model = await service.DraftAsync(graph.Project.Id, "A short brief.");
        Assert.Equal(RolePromptAssistantFailureCode.ModelInvalid, model.Code);
        Assert.Equal(0, agent.CreateCalls);

        await using (var db = Database.CreateDbContext())
        {
            var reviewer = await db.Roles.SingleAsync(row => row.Name == "Reviewer");
            reviewer.Model = "deepseek/deepseek-flash";
            reviewer.AgentName = "atrium-role-assistant";
            await db.SaveChangesAsync();
        }

        // The neutralisation guard rejects a configured agent name that any role already uses.
        var colliding = await service.DraftAsync(graph.Project.Id, "A short brief.");
        Assert.Equal(RolePromptAssistantFailureCode.RoleUnsafe, colliding.Code);
        Assert.Equal(0, agent.CreateCalls);
    }

    [Fact]
    public async Task DraftAsync_Timeout_ReturnsTypedFailureAndWritesNoRole()
    {
        var graph = await SeedAsync();
        var before = await CountRolesAsync();
        var agent = new FakeRoleAssistantAgent
        {
            AskException = new RolePromptAssistantAgentException(
                RolePromptAssistantFailureCode.Timeout,
                "timed out")
        };
        var service = CreateService(agent);

        var result = await service.DraftAsync(graph.Project.Id, "A short brief.");

        Assert.False(result.Succeeded);
        Assert.Equal(RolePromptAssistantFailureCode.Timeout, result.Code);
        Assert.Null(result.Draft);
        Assert.Equal(1, agent.StopCalls);
        Assert.Equal(before, await CountRolesAsync());
    }

    [Fact]
    public async Task DraftAsync_MalformedOutput_ReturnsTypedInvalidOutputAndWritesNoRole()
    {
        var graph = await SeedAsync();
        var before = await CountRolesAsync();
        var agent = new FakeRoleAssistantAgent { Answer = "not a role, sorry" };
        var service = CreateService(agent);

        var result = await service.DraftAsync(graph.Project.Id, "A short brief.");

        Assert.False(result.Succeeded);
        Assert.Equal(RolePromptAssistantFailureCode.InvalidOutput, result.Code);
        Assert.Null(result.Draft);
        Assert.Equal(before, await CountRolesAsync());
    }

    [Fact]
    public async Task DraftAsync_EmptyOutput_ReturnsTypedEmptyOutputAndWritesNoRole()
    {
        var graph = await SeedAsync();
        var before = await CountRolesAsync();
        var agent = new FakeRoleAssistantAgent { Answer = "   " };
        var service = CreateService(agent);

        var result = await service.DraftAsync(graph.Project.Id, "A short brief.");

        Assert.False(result.Succeeded);
        Assert.Equal(RolePromptAssistantFailureCode.EmptyOutput, result.Code);
        Assert.Equal(before, await CountRolesAsync());
    }

    [Theory]
    [InlineData(1001)]
    [InlineData(2001)]
    public async Task DraftAsync_OversizedBrief_ReturnsTypedFailureBeforeAnySession(int characters)
    {
        var graph = await SeedAsync();
        var before = await CountRolesAsync();
        var agent = new FakeRoleAssistantAgent { Answer = ValidDraft };
        var service = CreateService(agent);

        var result = await service.DraftAsync(graph.Project.Id, new string('é', characters));

        Assert.False(result.Succeeded);
        Assert.Equal(RolePromptAssistantFailureCode.BriefTooLong, result.Code);
        Assert.Equal(0, agent.CreateCalls);
        Assert.Equal(before, await CountRolesAsync());
    }

    [Fact]
    public async Task DraftAsync_SecondConcurrentDraft_IsBusyAndNeverQueues()
    {
        var graph = await SeedAsync();
        var agent = new FakeRoleAssistantAgent
        {
            Answer = ValidDraft,
            BlockAsk = true
        };
        var service = CreateService(agent);

        var first = service.DraftAsync(graph.Project.Id, "First brief.");
        await agent.AskEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = await service.DraftAsync(graph.Project.Id, "Second brief.");
        Assert.False(second.Succeeded);
        Assert.Equal(RolePromptAssistantFailureCode.Busy, second.Code);
        Assert.Equal(1, agent.AskCalls);

        agent.ReleaseAsk();
        var completed = await first;
        Assert.True(completed.Succeeded, completed.Message);
        Assert.Equal(1, agent.AskCalls);
    }

    [Fact]
    public async Task DraftAsync_RedactsSecretsFromBriefPromptAndDraft()
    {
        var graph = await SeedAsync();
        var agent = new FakeRoleAssistantAgent
        {
            Answer = """
                {
                  "displayName": "Safe role",
                  "agentName": "safe-role",
                  "systemPrompt": "Never print token=supersecret or password=hunter2.",
                  "permissions": {}
                }
                """
        };
        var logger = new RecordingLogger<RolePromptAssistantService>();
        var service = CreateService(agent, logger: logger);

        var result = await service.DraftAsync(
            graph.Project.Id,
            "Draft a role. token=supersecret password=hunter2");

        Assert.True(result.Succeeded, result.Message);
        Assert.DoesNotContain("supersecret", agent.LastPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", agent.LastPrompt, StringComparison.Ordinal);
        Assert.Contains("[redacted]", agent.LastPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("supersecret", result.Draft!.SystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", result.Draft.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("[redacted]", result.Draft.SystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain(
            logger.Messages,
            message => message.Contains("supersecret", StringComparison.Ordinal) ||
                       message.Contains("hunter2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DraftAsync_ConfirmedDraft_PersistsOnlyRedactedFieldsAndNoSecret()
    {
        var graph = await SeedAsync();
        var agent = new FakeRoleAssistantAgent
        {
            Answer = """
                {
                  "displayName": "Safe release role",
                  "agentName": "safe-release-role",
                  "systemPrompt": "Never print token=supersecret or password=hunter2.",
                  "permissions": { "edit": "deny" }
                }
                """
        };
        var assistant = CreateService(agent);

        var result = await assistant.DraftAsync(
            graph.Project.Id,
            "Draft a release role. token=supersecret");
        Assert.True(result.Succeeded, result.Message);

        var draft = result.Draft!;
        var created = await CreateSettings().CreateRoleAsync(
            graph.Project.Id,
            new RoleSettingsInput
            {
                Name = draft.DisplayName,
                AgentName = draft.AgentName,
                Model = draft.Model,
                SystemPrompt = draft.SystemPrompt,
                PermissionsJson = draft.PermissionsJson
            });
        Assert.True(created.Succeeded, created.Error);

        await using var db = Database.CreateDbContext();
        var role = await db.Roles.AsNoTracking()
            .SingleAsync(row => row.Name == "Safe release role");
        Assert.DoesNotContain("supersecret", role.SystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", role.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("[redacted]", role.SystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("supersecret", role.PermissionsJson, StringComparison.Ordinal);
    }

    [Fact]
    public void RolePromptAssistantSeam_ExposesOnlyCreatePromptAndStop()
    {
        var methods = typeof(IRolePromptAssistantAgent)
            .GetMethods()
            .Select(method => method.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(new[] { "AskAsync", "CreateSessionAsync", "StopAsync" }, methods);
        Assert.DoesNotContain(methods, name =>
            name.Contains("Edit", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Shell", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RolePromptBuilder_RedactsAndBoundsThePrompt()
    {
        var context = new RolePromptContext(
            "Alpha",
            "dev",
            "Human",
            "cs",
            ["Reviewer", "Programmer"],
            ["Aria"],
            "Shared library",
            "Shared across projects");
        var brief = string.Join('\n', Enumerable.Repeat("token=supersecret", 2000));

        var prompt = RolePromptBuilder.Build(brief, context, 2_048);

        Assert.Contains("Alpha", prompt);
        Assert.Contains("Shared library", prompt);
        Assert.Contains("Reviewer", prompt);
        Assert.DoesNotContain("supersecret", prompt, StringComparison.Ordinal);
        Assert.Contains("[redacted]", prompt, StringComparison.Ordinal);
        Assert.EndsWith(RolePromptBuilder.TruncatedMarker.Trim(), prompt, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(prompt) <= 2_048);
        Assert.DoesNotContain(
            prompt,
            character => char.IsControl(character) && character is not '\n' and not '\t');
    }

    [Fact]
    public void RolePromptDraftParser_ToleratesOneFenceAndRejectsInvalidRoles()
    {
        var fenced = "```json\n" + ValidDraft + "\n```";

        Assert.True(
            RolePromptDraftParser.TryParse(fenced, 16_384, out var draft, out var reason),
            reason);
        Assert.Equal("Release manager", draft!.DisplayName);

        Assert.False(RolePromptDraftParser.TryParse(
            ValidDraft + "\nHere is some trailing prose.",
            16_384,
            out _,
            out _));
        Assert.False(RolePromptDraftParser.TryParse(
            """{"displayName":"N","agentName":"n","systemPrompt":"p","permissions":{},"extra":true}""",
            16_384,
            out _,
            out _));
        Assert.False(RolePromptDraftParser.TryParse(
            """{"displayName":"N","agentName":"bad name","systemPrompt":"p","permissions":{}}""",
            16_384,
            out _,
            out _));
        Assert.False(RolePromptDraftParser.TryParse(
            """{"displayName":"N","agentName":"n","systemPrompt":"p","permissions":{"edit":"maybe"}}""",
            16_384,
            out _,
            out _));
        Assert.False(RolePromptDraftParser.TryParse(
            """{"displayName":"N","agentName":"n","model":"not-a-model","systemPrompt":"p","permissions":{}}""",
            16_384,
            out _,
            out _));
        Assert.False(RolePromptDraftParser.TryParse(
            """{"displayName":"N","agentName":"n","systemPrompt":"","permissions":{}}""",
            16_384,
            out _,
            out _));
        Assert.False(RolePromptDraftParser.TryParse(
            """{"displayName":"N","agentName":"n","systemPrompt":"a prompt longer than the cap","permissions":{}}""",
            4,
            out _,
            out _));
    }

    [Fact]
    public void RolePromptDraftParser_PreservesAValidLongPromptAndRejectsOneOverTheCap()
    {
        // A prompt between the redaction default (4,000) and the documented cap (16,384) is a
        // valid full prompt and must survive intact, not be silently cut by the redactor.
        var longPrompt = new string('p', 5_000);
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            displayName = "Long prompt role",
            agentName = "long-prompt-role",
            systemPrompt = longPrompt,
            permissions = new { edit = "deny" }
        });

        Assert.True(
            RolePromptDraftParser.TryParse(json, 16_384, out var draft, out var reason),
            reason);
        Assert.Equal(longPrompt, draft!.SystemPrompt);

        // The same answer is an invalid draft when the configured cap is smaller; it is never
        // truncated into a prompt that would pass the cap.
        Assert.False(RolePromptDraftParser.TryParse(json, 4_000, out _, out _));
    }

    private RolePromptAssistantService CreateService(
        IRolePromptAssistantAgent agent,
        RolePromptAssistantOptions? options = null,
        ILogger<RolePromptAssistantService>? logger = null) =>
        new(
            Database.CreateFactory(),
            agent,
            TimeProvider.System,
            Options.Create(options ?? new RolePromptAssistantOptions()),
            logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<RolePromptAssistantService>.Instance);

    private ProjectSettingsService CreateSettings() =>
        new(
            Database.CreateFactory(),
            new AgentAtrium.Supervisor.SupervisorSignal(TimeProvider.System),
            new AgentAtrium.Supervisor.SupervisorEvents(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentAtrium.Supervisor.SupervisorEvents>.Instance),
            Options.Create(new AgentAtrium.Supervisor.SupervisorOptions { ReviewerRoleName = "Reviewer" }),
            TimeProvider.System);

    private async Task<TaskGraph> SeedAsync()
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        db.Roles.Add(new Role
        {
            Name = "Reviewer",
            AgentName = "reviewer",
            Model = "deepseek/deepseek-flash",
            SystemPrompt = "Review one change and report a verdict.",
            PermissionsJson = """{"edit":"deny","shell":"deny","subagent":"deny"}"""
        });
        await db.SaveChangesAsync();
        Directory.CreateDirectory(graph.Project.RepoPath);
        return graph;
    }

    private async Task<int> CountRolesAsync()
    {
        await using var db = Database.CreateDbContext();
        return await db.Roles.CountAsync();
    }

    private sealed class FakeRoleAssistantAgent : IRolePromptAssistantAgent
    {
        private readonly TaskCompletionSource _askGate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string? Answer { get; init; }
        public Exception? AskException { get; init; }
        public bool BlockAsk { get; init; }
        public int CreateCalls { get; private set; }
        public int AskCalls { get; private set; }
        public int StopCalls { get; private set; }
        public string? AgentName { get; private set; }
        public string? DirectoryPath { get; private set; }
        public OpenCodeModelRef? Model { get; private set; }
        public string? LastPrompt { get; private set; }
        public bool DirectoryExisted { get; private set; }
        public TaskCompletionSource AskEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> CreateSessionAsync(
            string directory,
            string title,
            string agentName,
            OpenCodeModelRef? model = null,
            CancellationToken cancellationToken = default)
        {
            CreateCalls++;
            AgentName = agentName;
            DirectoryPath = directory;
            Model = model;
            DirectoryExisted = Directory.Exists(directory);
            return Task.FromResult("session-1");
        }

        public async Task<string?> AskAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default)
        {
            AskCalls++;
            LastPrompt = text;
            AskEntered.TrySetResult();
            if (BlockAsk)
            {
                await _askGate.Task.WaitAsync(cancellationToken);
            }

            if (AskException is not null)
            {
                throw AskException;
            }

            return Answer;
        }

        public Task StopAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            StopCalls++;
            return Task.CompletedTask;
        }

        public void ReleaseAsk() => _askGate.TrySetResult();
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
