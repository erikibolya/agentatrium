using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Metrics;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Infrastructure;
using AgentAtrium.Web.Mcp;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Server;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The MCP catalog is closed and read-only. These assertions are the regression fence against a
/// future change that adds a create/update/approve/loop-control tool to the external surface.
/// </summary>
public sealed class McpCatalogTests
{
    private static readonly string[] ExpectedTools =
    [
        "atrium_get_agent",
        "atrium_get_board",
        "atrium_get_loop",
        "atrium_get_metrics",
        "atrium_get_project",
        "atrium_get_queue",
        "atrium_get_run",
        "atrium_get_task",
        "atrium_list_agents",
        "atrium_list_projects",
        "atrium_list_run_events",
        "atrium_list_runs",
        "atrium_list_task_transitions",
        "atrium_list_tasks",
        "knowledge.get",
        "knowledge.list",
        "knowledge.propose",
        "knowledge.search"
    ];

    [Fact]
    public void ToolCatalog_IsExactlyTheReadOnlyAllowlist()
    {
        var tools = typeof(AtriumMcpTools)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Select(method => method.GetCustomAttribute<McpServerToolAttribute>())
            .Where(attribute => attribute is not null)
            .Select(attribute => attribute!)
            .ToArray();

        Assert.Equal(ExpectedTools, tools.Select(tool => tool.Name).OrderBy(name => name).ToArray());
        Assert.All(tools, tool => Assert.False(tool.Destructive));
        Assert.All(tools, tool => Assert.True(tool.Idempotent));
        Assert.All(tools, tool => Assert.False(tool.OpenWorld));

        // Exactly one deliberate write exception exists on the machine surface: knowledge.propose.
        var propose = Assert.Single(tools, tool => !tool.ReadOnly);
        Assert.Equal("knowledge.propose", propose.Name);
        Assert.All(
            tools.Where(tool => tool.Name != "knowledge.propose"),
            tool => Assert.True(tool.ReadOnly, $"{tool.Name} must stay read-only."));
    }

    [Fact]
    public void ToolCatalog_HasNoMutationOrControlVerbExceptTheDeliberateProposal()
    {
        var forbidden = new[]
        {
            "create", "update", "delete", "approve", "reject", "start", "pause", "resume",
            "stop", "retry", "merge", "archive", "restore", "cancel", "claim", "release",
            "block", "requeue", "write", "set", "add", "remove", "kill", "interrupt"
        };

        var names = typeof(AtriumMcpTools)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Select(method => method.GetCustomAttribute<McpServerToolAttribute>()?.Name)
            .Where(name => name is not null)
            .Select(name => name!)
            .ToArray();

        Assert.Contains("knowledge.propose", names);

        foreach (var name in names.Where(name => name != "knowledge.propose"))
        {
            var suffix = name.StartsWith("atrium_", StringComparison.Ordinal)
                ? name["atrium_".Length..]
                : name;
            var verbs = suffix.Split('_', '.');
            Assert.DoesNotContain(verbs, verb => forbidden.Contains(verb, StringComparer.Ordinal));
        }
    }

    [Fact]
    public void ToolType_DependsOnlyOnReadServicesAndTheCurationProposalService()
    {
        var allowed = new HashSet<Type>
        {
            typeof(AgentAtrium.Web.Services.IDashboardService),
            typeof(AgentAtrium.Web.Services.RunQueryService),
            typeof(AgentAtrium.Web.Services.TaskQueryService),
            typeof(AgentAtrium.Web.Services.QueueQueryService),
            typeof(AgentAtrium.Web.Services.AgentQueryService),
            typeof(AgentAtrium.Web.Services.IProjectDirectory),
            typeof(AgentAtrium.Web.Services.LoopQueryService),
            typeof(AgentAtrium.Web.Services.IMetricsService),
            // The clock only derives the metrics window; it cannot change state.
            typeof(TimeProvider),
            typeof(AgentAtrium.Supervisor.SupervisorState),
            // The curation service backs knowledge.list/search/get and the single propose write.
            typeof(AgentAtrium.Core.Knowledge.IKnowledgeCurationService)
        };

        var constructor = Assert.Single(typeof(AtriumMcpTools).GetConstructors());
        Assert.All(constructor.GetParameters(), parameter => Assert.Contains(parameter.ParameterType, allowed));
    }
}

/// <summary>Pure bearer/loopback decisions, including the non-loopback case Kestrel cannot fake.</summary>
public sealed class AtriumMcpAuthTests
{
    [Fact]
    public void ConfiguredToken_RequiresAnExactBearerMatch()
    {
        var options = new AtriumMcpOptions { Token = new string('a', 32) };

        Assert.False(AtriumMcpAuth.IsAuthorized(options, null, IPAddress.Loopback));
        Assert.False(AtriumMcpAuth.IsAuthorized(options, "Bearer wrong", IPAddress.Loopback));
        Assert.False(AtriumMcpAuth.IsAuthorized(options, "Basic " + new string('a', 32), IPAddress.Loopback));
        Assert.True(AtriumMcpAuth.IsAuthorized(
            options,
            "bearer " + new string('a', 32),
            IPAddress.Loopback));
    }

    [Fact]
    public void NoToken_AcceptsOnlyLoopback()
    {
        var options = new AtriumMcpOptions { AllowLoopbackWithoutToken = true };

        Assert.True(AtriumMcpAuth.IsAuthorized(options, null, IPAddress.Loopback));
        Assert.True(AtriumMcpAuth.IsAuthorized(options, null, IPAddress.IPv6Loopback));
        Assert.False(AtriumMcpAuth.IsAuthorized(options, null, IPAddress.Parse("192.168.1.10")));
        Assert.False(AtriumMcpAuth.IsAuthorized(options, null, null));
    }

    [Fact]
    public void ShortConfiguredToken_IsRejectedAtStartup()
    {
        var options = new AtriumMcpOptions { Token = "too-short" };

        Assert.Throws<InvalidOperationException>(() => AtriumMcpOptions.Validate(options));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/api")]
    [InlineData("/api/mcp")]
    [InlineData("/office")]
    [InlineData("/office-preview")]
    [InlineData("/office-preview/stream")]
    [InlineData("/_blazor")]
    public void McpPathOverAnAppRoute_IsRejectedAtStartup(string path)
    {
        // The guard authenticates the caller before the cookie gate, so an MCP path that shadowed
        // an app route would let a machine credential replace the browser cookie there.
        var options = new AtriumMcpOptions { Path = path, Token = new string('a', 32) };

        Assert.Throws<InvalidOperationException>(() => AtriumMcpOptions.Validate(options));
    }

    /// <summary>
    /// The reserved list is hand-maintained, so a new page could quietly become an MCP path. Derive
    /// every routable page's first segment from the committed <c>@page</c> directives and prove each
    /// one is refused; a page added without reserving its route fails here.
    /// </summary>
    [Fact]
    public void McpPathOverEveryRealPageRoute_IsRejectedAtStartup()
    {
        var routes = PageRouteRoots();
        Assert.Contains("/", routes);
        Assert.Contains("/office-preview", routes);

        foreach (var route in routes)
        {
            var options = new AtriumMcpOptions { Path = route, Token = new string('a', 32) };
            var error = Record.Exception(() => AtriumMcpOptions.Validate(options));
            Assert.True(
                error is InvalidOperationException,
                $"The MCP machine path '{route}' must be refused because a page route uses it.");
        }
    }

    private static string[] PageRouteRoots()
    {
        var pages = Path.Combine(RepoRoot(), "src", "AgentAtrium.Web", "Components", "Pages");
        Assert.True(Directory.Exists(pages), $"Expected the page directory at {pages}.");

        var roots = new List<string>();
        foreach (var file in Directory.EnumerateFiles(pages, "*.razor"))
        {
            foreach (var line in File.ReadLines(file))
            {
                if (!line.StartsWith("@page", StringComparison.Ordinal))
                {
                    continue;
                }

                var start = line.IndexOf('"');
                var end = line.LastIndexOf('"');
                Assert.True(start >= 0 && end > start, $"Malformed @page directive in {file}: {line}");

                var template = line[(start + 1)..end];
                var trimmed = template.TrimStart('/');
                var separator = trimmed.IndexOf('/');
                roots.Add(separator < 0 ? "/" + trimmed : "/" + trimmed[..separator]);
            }
        }

        Assert.NotEmpty(roots);
        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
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

    [Fact]
    public void NoToken_RefusesTheLoopbackFallbackForForwardedRequests()
    {
        var options = new AtriumMcpOptions { AllowLoopbackWithoutToken = true };

        // A proxy that rewrote the peer address to loopback still represents a remote client.
        Assert.False(AtriumMcpAuth.IsAuthorized(
            options,
            null,
            IPAddress.Loopback,
            receivedForwardedHeaders: true));
        Assert.True(AtriumMcpAuth.IsAuthorized(
            options,
            null,
            IPAddress.Loopback,
            receivedForwardedHeaders: false));
    }

    /// <summary>
    /// A container on the trusted Traefik network can send "X-Forwarded-For: 127.0.0.1". The
    /// forwarded-headers middleware rewrites RemoteIpAddress to loopback, but the peer captured
    /// before it must stay non-loopback and the loopback fallback must refuse the request.
    /// </summary>
    [Fact]
    public async Task SpoofedForwardedLoopback_FromAProxyNetworkPeer_IsStillRefused()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ForwardedHeaders:KnownNetworks"] = AtriumForwardedHeaders.DefaultTraefikNetwork
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        var provider = services.BuildServiceProvider();

        var context = new DefaultHttpContext
        {
            RequestServices = provider
        };
        context.Connection.RemoteIpAddress = IPAddress.Parse("172.28.5.5");
        context.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
        context.Request.Headers["X-Forwarded-Proto"] = "https";

        IPAddress? capturedOriginal = null;
        IPAddress? capturedRewritten = null;

        // UseAtriumForwardedHeaders captures the peer itself, so the ordering cannot be broken by a
        // host that forgets the explicit capture call.
        var app = new ApplicationBuilder(provider);
        app.UseAtriumForwardedHeaders();
        app.Use(async (ctx, next) =>
        {
            capturedOriginal = ctx.GetOriginalClientIpAddress();
            capturedRewritten = ctx.Connection.RemoteIpAddress;
            await next();
        });

        await app.Build()(context);

        Assert.Equal("127.0.0.1", capturedRewritten?.ToString());
        Assert.Equal("172.28.5.5", capturedOriginal?.ToString());

        var options = new AtriumMcpOptions { AllowLoopbackWithoutToken = true };
        Assert.False(AtriumMcpAuth.IsAuthorized(
            options,
            null,
            capturedOriginal,
            receivedForwardedHeaders: true));
    }
}

/// <summary>
/// Drives the real Streamable HTTP endpoint on loopback Kestrel: handshake, auth refusal, the
/// read-only catalog, persisted reads, filters, pagination, empty states and a real MCP client.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class McpServerTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private const string Token = "atrium-mcp-test-token-0123456789";

    [Fact]
    public async Task HandshakeAndToolsList_ExposeTheReadOnlyCatalog()
    {
        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);

        using var initialize = await RpcAsync(host.Client, 1, "initialize", new
        {
            protocolVersion = "2025-11-25",
            capabilities = new { },
            clientInfo = new { name = "atrium-tests", version = "1.0.0" }
        });

        var result = initialize.RootElement.GetProperty("result");
        Assert.Equal("agentatrium-tests", result.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.Equal("2025-11-25", result.GetProperty("protocolVersion").GetString());

        using var list = await RpcAsync(host.Client, 2, "tools/list", new { });
        var tools = list.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        Assert.Equal(18, tools.Length);
        Assert.All(tools, tool =>
        {
            Assert.False(tool.GetProperty("annotations").GetProperty("destructiveHint").GetBoolean());
            if (tool.GetProperty("name").GetString() == "knowledge.propose")
            {
                Assert.False(tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
            }
            else
            {
                Assert.True(tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
            }
        });

        Assert.DoesNotContain(
            tools,
            tool => tool.GetProperty("name").GetString() is "atrium_create_task" or "atrium_start_loop");

        var tasksTool = Assert.Single(
            tools,
            tool => tool.GetProperty("name").GetString() == "atrium_list_tasks");
        var schema = tasksTool.GetProperty("inputSchema");
        Assert.Equal("object", schema.GetProperty("type").GetString());
        var properties = schema.GetProperty("properties")
            .EnumerateObject()
            .Select(property => property.Name)
            .ToArray();
        foreach (var parameter in new[]
                 {
                     "projectId", "status", "priority", "role", "parentTaskId", "search", "limit", "offset"
                 })
        {
            Assert.Contains(
                properties,
                name => string.Equals(name, parameter, StringComparison.OrdinalIgnoreCase));
        }

        var runEventsTool = Assert.Single(
            tools,
            tool => tool.GetProperty("name").GetString() == "atrium_list_run_events");
        Assert.Contains(
            runEventsTool.GetProperty("inputSchema")
                .GetProperty("properties")
                .EnumerateObject()
                .Select(property => property.Name),
            name => string.Equals(name, "type", StringComparison.OrdinalIgnoreCase));

        var metricsTool = Assert.Single(
            tools,
            tool => tool.GetProperty("name").GetString() == "atrium_get_metrics");
        var metricsProperties = metricsTool.GetProperty("inputSchema")
            .GetProperty("properties")
            .EnumerateObject()
            .Select(property => property.Name)
            .ToArray();
        foreach (var parameter in new[] { "projectId", "roleId", "windowDays", "timeZoneId" })
        {
            Assert.Contains(
                metricsProperties,
                name => string.Equals(name, parameter, StringComparison.OrdinalIgnoreCase));
        }

        Assert.DoesNotContain(
            metricsProperties,
            name => string.Equals(name, "targetDays", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task MissingOrWrongBearerToken_IsRefusedBeforeTheTransport()
    {
        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);

        using (var noToken = new HttpClient { BaseAddress = new Uri(host.BaseAddress) })
        {
            var response = await PostInitializeAsync(noToken);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("Bearer", response.Headers.WwwAuthenticate.Single().Scheme);
        }

        using (var wrong = new HttpClient { BaseAddress = new Uri(host.BaseAddress) })
        {
            wrong.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "wrong-token-value-0123456789");
            var response = await PostInitializeAsync(wrong);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        var tools = await CallToolAsync(host.Client, "atrium_list_projects", new { });
        Assert.Equal(JsonValueKind.Array, tools.GetProperty("items").ValueKind);
    }

    [Fact]
    public async Task NoTokenOnLoopback_UsesThePreviewBoundary()
    {
        await using var host = await AtriumMcpHost.StartAsync(Database, token: null, Now);

        using var initialize = await RpcAsync(host.Client, 1, "initialize", new
        {
            protocolVersion = "2025-11-25",
            capabilities = new { },
            clientInfo = new { name = "atrium-tests", version = "1.0.0" }
        });

        Assert.True(initialize.RootElement.TryGetProperty("result", out _));
    }

    /// <summary>
    /// A request that carries forwarding headers reached the app through a proxy. Even if it spoofs
    /// a loopback client, the tokenless loopback fallback must refuse it.
    /// </summary>
    [Fact]
    public async Task NoTokenOnLoopback_RefusesAForwardedRequest()
    {
        await using var host = await AtriumMcpHost.StartAsync(Database, token: null, Now);

        var response = await PostInitializeAsync(
            host.Client,
            request => request.Headers.Add("X-Forwarded-For", "127.0.0.1"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        // The direct loopback call without forwarding headers still uses the preview boundary.
        using var direct = await PostInitializeAsync(host.Client);
        Assert.Equal(HttpStatusCode.OK, direct.StatusCode);
    }

    [Fact]
    public async Task ProjectsAndTasks_ApplyFiltersSearchAndPagination()
    {
        var seed = await SeedAsync();
        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);

        var projects = await CallToolAsync(host.Client, "atrium_list_projects", new { });
        Assert.Equal(1, projects.GetProperty("total").GetInt32());
        Assert.Equal(seed.Project.Id, projects.GetProperty("items")[0].GetProperty("id").GetGuid());

        var archived = await CallToolAsync(host.Client, "atrium_list_projects", new { includeArchived = true });
        Assert.Equal(1, archived.GetProperty("total").GetInt32());

        var blocked = await CallToolAsync(host.Client, "atrium_list_tasks", new
        {
            projectId = seed.Project.Id,
            status = "Blocked"
        });
        Assert.Equal(1, blocked.GetProperty("total").GetInt32());
        var blockedTask = blocked.GetProperty("items")[0];
        Assert.Equal("HumanBlocked", blockedTask.GetProperty("stopReason").GetString());
        Assert.Equal("Waiting for the owner.", blockedTask.GetProperty("stopDetail").GetString());

        var search = await CallToolAsync(host.Client, "atrium_list_tasks", new
        {
            projectId = seed.Project.Id,
            search = "invoice acceptance flow"
        });
        Assert.Equal(1, search.GetProperty("total").GetInt32());
        Assert.Equal(seed.Goal.Id, search.GetProperty("items")[0].GetProperty("id").GetGuid());

        var children = await CallToolAsync(host.Client, "atrium_list_tasks", new
        {
            projectId = seed.Project.Id,
            parentTaskId = seed.Goal.Id
        });
        Assert.Equal(1, children.GetProperty("total").GetInt32());
        Assert.Equal(seed.Child.Id, children.GetProperty("items")[0].GetProperty("id").GetGuid());

        var page = await CallToolAsync(host.Client, "atrium_list_tasks", new
        {
            projectId = seed.Project.Id,
            limit = 2,
            offset = 1
        });
        Assert.Equal(2, page.GetProperty("items").GetArrayLength());
        Assert.True(page.GetProperty("total").GetInt32() > 2);
        Assert.Equal(2, page.GetProperty("limit").GetInt32());
        Assert.Equal(1, page.GetProperty("offset").GetInt32());
        Assert.True(page.GetProperty("hasMore").GetBoolean());

        var detail = await CallToolAsync(host.Client, "atrium_get_task", new { taskId = seed.Dependent.Id });
        Assert.Equal("dep-scope", detail.GetProperty("workScope").GetString());
        Assert.Equal("Acceptance for the dependent task.", detail.GetProperty("acceptanceCriteria").GetString());
        Assert.Single(detail.GetProperty("dependsOn").EnumerateArray());
        Assert.Equal(seed.Claimable.Id, detail.GetProperty("dependsOn")[0].GetProperty("id").GetGuid());
        Assert.Equal("Ready", detail.GetProperty("dependsOn")[0].GetProperty("status").GetString());

        var noMatches = await CallToolAsync(host.Client, "atrium_list_tasks", new
        {
            projectId = seed.Project.Id,
            priority = 1
        });
        Assert.Equal(0, noMatches.GetProperty("total").GetInt32());

        var priority = await CallToolAsync(host.Client, "atrium_list_tasks", new
        {
            projectId = seed.Project.Id,
            priority = 2
        });
        Assert.True(priority.GetProperty("total").GetInt32() >= 2);
        Assert.Contains(
            priority.GetProperty("items").EnumerateArray(),
            task => task.GetProperty("id").GetGuid() == seed.Goal.Id);

        var roleName = detail.GetProperty("role").GetString();
        Assert.False(string.IsNullOrWhiteSpace(roleName));
        var byRole = await CallToolAsync(host.Client, "atrium_list_tasks", new
        {
            projectId = seed.Project.Id,
            role = roleName
        });
        Assert.True(byRole.GetProperty("total").GetInt32() >= 2);
        Assert.All(
            byRole.GetProperty("items").EnumerateArray(),
            task => Assert.Equal(roleName, task.GetProperty("role").GetString()));
    }

    [Fact]
    public async Task Queue_GroupsClaimableAndWaitStates()
    {
        var seed = await SeedAsync();
        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);

        var queue = await CallToolAsync(host.Client, "atrium_get_queue", new
        {
            projectId = seed.Project.Id,
            limit = 50
        });

        Assert.True(queue.GetProperty("readyCount").GetInt32() >= 2);
        Assert.True(queue.GetProperty("claimableCount").GetInt32() >= 2);
        Assert.Equal(1, queue.GetProperty("blockedCount").GetInt32());
        Assert.Equal(1, queue.GetProperty("reviewCount").GetInt32());
        Assert.Equal(1, queue.GetProperty("activeCount").GetInt32());
        Assert.Equal(1, queue.GetProperty("dependencyWaitCount").GetInt32());
        Assert.Equal(1, queue.GetProperty("scopeWaitCount").GetInt32());
        Assert.Equal(1, queue.GetProperty("backoffCount").GetInt32());
        Assert.Equal(1, queue.GetProperty("attemptsExhaustedCount").GetInt32());

        var blocked = queue.GetProperty("blocked")[0];
        Assert.Equal(seed.Blocked.Id, blocked.GetProperty("id").GetGuid());
        Assert.Equal("HumanBlocked", blocked.GetProperty("stopReason").GetString());

        var dependency = queue.GetProperty("dependencyWaits")[0];
        Assert.Equal(seed.Dependent.Id, dependency.GetProperty("id").GetGuid());
        Assert.Contains(seed.Claimable.Title, dependency.GetProperty("waitReason").GetString());

        var scope = queue.GetProperty("scopeWaits")[0];
        Assert.Equal(seed.ScopeWait.Id, scope.GetProperty("id").GetGuid());
        Assert.Contains("shared", scope.GetProperty("waitReason").GetString());

        Assert.Contains(
            queue.GetProperty("claimable").EnumerateArray(),
            task => task.GetProperty("id").GetGuid() == seed.Claimable.Id);

        // The read model and the authoritative claim predicate must agree on what is claimable.
        Assert.Equal(queue.GetProperty("readyCount").GetInt32(), queue.GetProperty("claimableCount").GetInt32());
        Assert.False(queue.GetProperty("projectArchived").GetBoolean());
    }

    [Fact]
    public async Task Queue_ForAnArchivedProject_ReportsNoClaimableRowsAndMatchesReadyCount()
    {
        var seed = await SeedAsync();
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(candidate => candidate.Id == seed.Project.Id);
            project.ArchivedAt = Now.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);

        var queue = await CallToolAsync(host.Client, "atrium_get_queue", new
        {
            projectId = seed.Project.Id,
            limit = 50
        });

        Assert.True(queue.GetProperty("projectArchived").GetBoolean());
        Assert.Equal(0, queue.GetProperty("readyCount").GetInt32());
        Assert.Equal(0, queue.GetProperty("claimableCount").GetInt32());
        Assert.Empty(queue.GetProperty("claimable").EnumerateArray());

        // The claim predicate refuses an archived project, so the Ready rows must not be advertised
        // as claimable. They keep their persisted Ready status and explain why they are parked.
        Assert.Equal(queue.GetProperty("readyCount").GetInt32(), queue.GetProperty("claimableCount").GetInt32());
        Assert.True(queue.GetProperty("archivedCount").GetInt32() >= 1);
        Assert.All(queue.GetProperty("archived").EnumerateArray(), task =>
        {
            Assert.Equal("Ready", task.GetProperty("status").GetString());
            Assert.False(task.GetProperty("claimable").GetBoolean());
            Assert.Contains("archived", task.GetProperty("waitReason").GetString(), StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task Runs_ApplyFiltersAndScrubEventPayloads()
    {
        var seed = await SeedAsync();
        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);

        var runs = await CallToolAsync(host.Client, "atrium_list_runs", new
        {
            projectId = seed.Project.Id,
            status = "Succeeded"
        });
        Assert.Equal(1, runs.GetProperty("total").GetInt32());
        var listItem = runs.GetProperty("items")[0];
        Assert.Equal(seed.ReviewRun.Id, listItem.GetProperty("id").GetGuid());
        Assert.Equal("Review task", listItem.GetProperty("taskTitle").GetString());
        Assert.Equal(0.5m, listItem.GetProperty("costUsd").GetDecimal());
        Assert.Equal(1000, listItem.GetProperty("tokens").GetInt64());

        var run = await CallToolAsync(host.Client, "atrium_get_run", new { runId = seed.ReviewRun.Id });
        var json = JsonSerializer.Serialize(run);
        Assert.DoesNotContain("promptText", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("openCodeSessionId", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("verifyStdout", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("worktreePath", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Implemented the review screen.", run.GetProperty("summary").GetString());

        var events = await CallToolAsync(host.Client, "atrium_list_run_events", new
        {
            runId = seed.ReviewRun.Id,
            type = "run.started"
        });
        Assert.Equal(1, events.GetProperty("total").GetInt32());
        var payload = events.GetProperty("items")[0].GetProperty("payloadJson").GetString();
        Assert.Contains("[redacted]", payload);
        Assert.DoesNotContain("super-secret", payload);
        Assert.DoesNotContain("hunter2", payload);
        Assert.DoesNotContain("abc.def.ghi", payload);
        Assert.DoesNotContain("should-not-leak", payload);

        var runPage = await CallToolAsync(host.Client, "atrium_list_runs", new
        {
            projectId = seed.Project.Id,
            limit = 2,
            offset = 0
        });
        Assert.Equal(3, runPage.GetProperty("total").GetInt32());
        Assert.Equal(2, runPage.GetProperty("items").GetArrayLength());
        Assert.True(runPage.GetProperty("hasMore").GetBoolean());

        var lastRun = await CallToolAsync(host.Client, "atrium_list_runs", new
        {
            projectId = seed.Project.Id,
            limit = 2,
            offset = 2
        });
        Assert.Equal(3, lastRun.GetProperty("total").GetInt32());
        Assert.Single(lastRun.GetProperty("items").EnumerateArray());
        Assert.False(lastRun.GetProperty("hasMore").GetBoolean());

        var eventPage = await CallToolAsync(host.Client, "atrium_list_run_events", new
        {
            runId = seed.ReviewRun.Id,
            limit = 1,
            offset = 1
        });
        Assert.Equal(2, eventPage.GetProperty("total").GetInt32());
        Assert.Single(eventPage.GetProperty("items").EnumerateArray());
        Assert.Equal(1, eventPage.GetProperty("offset").GetInt32());
        Assert.False(eventPage.GetProperty("hasMore").GetBoolean());
    }

    [Fact]
    public async Task AgentsAndLoop_ReadPersistedState_AndCreatingNoLoopRowWritesNothing()
    {
        var seed = await SeedAsync();
        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);

        var agents = await CallToolAsync(host.Client, "atrium_list_agents", new
        {
            projectId = seed.Project.Id,
            state = "Working"
        });
        Assert.Equal(1, agents.GetProperty("total").GetInt32());
        var agentJson = JsonSerializer.Serialize(agents);
        Assert.DoesNotContain("tokenHash", agentJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("permissions", agentJson, StringComparison.OrdinalIgnoreCase);

        var agent = await CallToolAsync(host.Client, "atrium_get_agent", new { agentId = seed.Agent.Id });
        Assert.Equal("Working", agent.GetProperty("state").GetString());
        Assert.Equal("Build the OCR screen", agent.GetProperty("currentTask").GetString());

        var loop = await CallToolAsync(host.Client, "atrium_get_loop", new { projectId = seed.Project.Id });
        Assert.Equal("Stopped", loop.GetProperty("status").GetString());

        await using var db = Database.CreateDbContext();
        Assert.Empty(await db.ProjectLoops.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Loop_ReturnsPersistedStopReasonAndDeadline()
    {
        var seed = await SeedAsync();
        await using (var db = Database.CreateDbContext())
        {
            db.ProjectLoops.Add(new ProjectLoop
            {
                ProjectId = seed.Project.Id,
                Status = LoopStatus.Running,
                StartedAt = Now.AddHours(-1),
                DeadlineAt = Now.AddHours(7),
                UpdatedAt = Now.AddMinutes(-5),
                UpdatedBy = ProjectLoopActors.Supervisor,
                LastHeartbeatAt = Now.AddMinutes(-1)
            });
            await db.SaveChangesAsync();
        }

        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);
        var loop = await CallToolAsync(host.Client, "atrium_get_loop", new { projectId = seed.Project.Id });

        Assert.Equal("Running", loop.GetProperty("status").GetString());
        Assert.Equal(Now.AddHours(7), loop.GetProperty("deadlineAt").GetDateTimeOffset());
        Assert.Equal(seed.Project.Id, loop.GetProperty("projectId").GetGuid());
    }

    [Fact]
    public async Task Loop_ReturnsThePersistedStopReasonAndDetail()
    {
        var seed = await SeedAsync();
        await using (var db = Database.CreateDbContext())
        {
            db.ProjectLoops.Add(new ProjectLoop
            {
                ProjectId = seed.Project.Id,
                Status = LoopStatus.Stopped,
                StopReason = LoopStopReason.QueueEmpty,
                StopDetail = "No claimable work remains.",
                StartedAt = Now.AddHours(-2),
                DeadlineAt = Now.AddHours(6),
                UpdatedAt = Now.AddMinutes(-1),
                UpdatedBy = ProjectLoopActors.Supervisor
            });
            await db.SaveChangesAsync();
        }

        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);
        var loop = await CallToolAsync(host.Client, "atrium_get_loop", new { projectId = seed.Project.Id });

        Assert.Equal("Stopped", loop.GetProperty("status").GetString());
        Assert.Equal("QueueEmpty", loop.GetProperty("stopReason").GetString());
        Assert.Equal("No claimable work remains.", loop.GetProperty("stopDetail").GetString());
        Assert.Equal(Now.AddHours(6), loop.GetProperty("deadlineAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task TaskTransitions_ReadThePersistedTimeline()
    {
        var seed = await SeedAsync();
        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);

        var transitions = await CallToolAsync(host.Client, "atrium_list_task_transitions", new
        {
            projectId = seed.Project.Id
        });

        Assert.Equal(1, transitions.GetProperty("total").GetInt32());
        var transition = transitions.GetProperty("items")[0];
        Assert.Equal(seed.Review.Id, transition.GetProperty("taskId").GetGuid());
        Assert.Equal(seed.ReviewRun.Id, transition.GetProperty("runId").GetGuid());
        Assert.Equal("task.transitioned", transition.GetProperty("type").GetString());
        Assert.Equal("Running", transition.GetProperty("from").GetString());
        Assert.Equal("Review", transition.GetProperty("to").GetString());
        Assert.Equal("supervisor", transition.GetProperty("actor").GetString());
        Assert.Equal("ok", transition.GetProperty("detail").GetString());
        Assert.Equal(1, transition.GetProperty("attempt").GetInt32());

        var future = await CallToolAsync(host.Client, "atrium_list_task_transitions", new
        {
            projectId = seed.Project.Id,
            since = Now.AddMinutes(1)
        });
        Assert.Equal(0, future.GetProperty("total").GetInt32());
        Assert.Empty(future.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Loop_ReportsTheProjectRosterCapacitySeparatelyFromTheProcessWidePool()
    {
        await using var db = Database.CreateDbContext();
        var first = await TestData.SeedTaskGraphAsync(db);
        var second = await TestData.SeedTaskGraphAsync(db);

        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);
        // The pool spans both projects; each project still owns only one agent.
        host.Services.GetRequiredService<SupervisorState>().SetCapacity(2);

        var firstLoop = await CallToolAsync(
            host.Client,
            "atrium_get_loop",
            new { projectId = first.Project.Id });
        Assert.Equal(1, firstLoop.GetProperty("projectCapacity").GetInt32());
        Assert.Equal(2, firstLoop.GetProperty("poolCapacity").GetInt32());
        // The legacy field keeps its old process-wide value so existing clients are not broken.
        Assert.Equal(2, firstLoop.GetProperty("maxConcurrentRuns").GetInt32());

        var secondLoop = await CallToolAsync(
            host.Client,
            "atrium_get_loop",
            new { projectId = second.Project.Id });
        Assert.Equal(1, secondLoop.GetProperty("projectCapacity").GetInt32());
        Assert.Equal(2, secondLoop.GetProperty("poolCapacity").GetInt32());

        // A second agent on the first project raises only that project's capacity.
        db.Agents.Add(new AgentInstance
        {
            ProjectId = first.Project.Id,
            RoleId = first.Role.Id,
            DisplayName = "Second builder",
            Initials = "SB",
            Color = "#000000",
            DeskIndex = 1
        });
        await db.SaveChangesAsync();

        var widenedLoop = await CallToolAsync(
            host.Client,
            "atrium_get_loop",
            new { projectId = first.Project.Id });
        Assert.Equal(2, widenedLoop.GetProperty("projectCapacity").GetInt32());
        Assert.Equal(2, widenedLoop.GetProperty("poolCapacity").GetInt32());

        var unchangedLoop = await CallToolAsync(
            host.Client,
            "atrium_get_loop",
            new { projectId = second.Project.Id });
        Assert.Equal(1, unchangedLoop.GetProperty("projectCapacity").GetInt32());
    }

    [Fact]
    public async Task Board_ExposesActiveDoneGoalsAgentsAndLoop()
    {
        var seed = await SeedAsync();
        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);

        var board = await CallToolAsync(host.Client, "atrium_get_board", new { projectId = seed.Project.Id });

        Assert.Equal(seed.Project.Id, board.GetProperty("projectId").GetGuid());
        Assert.False(board.GetProperty("openCodeOnline").GetBoolean());
        Assert.Contains(
            board.GetProperty("activeTasks").EnumerateArray(),
            task => task.GetProperty("id").GetGuid() == seed.Goal.Id);
        Assert.Contains(
            board.GetProperty("doneTasks").EnumerateArray(),
            task => task.GetProperty("id").GetGuid() == seed.Done.Id);
        Assert.Single(board.GetProperty("goals").EnumerateArray());
        Assert.Single(board.GetProperty("agents").EnumerateArray());
        Assert.Equal("Stopped", board.GetProperty("loop").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Metrics_ReturnThroughputDurationsUtilizationAndHiring()
    {
        var seed = await SeedAsync();
        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);

        var metrics = await CallToolAsync(host.Client, "atrium_get_metrics", new
        {
            projectId = seed.Project.Id,
            windowDays = 7
        });

        Assert.Equal(seed.Project.Id, metrics.GetProperty("projectId").GetGuid());
        var summary = metrics.GetProperty("summary");
        Assert.Equal(1, summary.GetProperty("completed").GetInt32());
        Assert.Equal(3, summary.GetProperty("runs").GetInt32());
        Assert.Equal(0.85m, summary.GetProperty("totalCost").GetDecimal());
        Assert.True(summary.GetProperty("averageQueueWait").ValueKind != JsonValueKind.Null);
        Assert.True(summary.GetProperty("averageRunDuration").ValueKind != JsonValueKind.Null);

        var role = Assert.Single(metrics.GetProperty("roles").EnumerateArray());
        Assert.Equal(seed.Agent.RoleId, role.GetProperty("roleId").GetGuid());
        Assert.Equal(1, role.GetProperty("agentCount").GetInt32());
        Assert.True(role.GetProperty("utilizationPercent").ValueKind != JsonValueKind.Null);

        var hiring = Assert.Single(metrics.GetProperty("hiring").EnumerateArray());
        Assert.Equal(seed.Agent.RoleId, hiring.GetProperty("roleId").GetGuid());
        Assert.True(hiring.GetProperty("sampleSize").GetInt32() >= 1);
    }

    [Fact]
    public async Task Metrics_MatchTheMetricsDashboardForTheSameWindow()
    {
        var seed = await SeedAsync();
        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);

        var query = AtriumMcpTools.BuildMetricsQuery(
            seed.Project.Id,
            roleId: null,
            windowDays: 7,
            timeZoneId: "UTC",
            now: host.Now);
        MetricsDashboard? expected;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            expected = await scope.ServiceProvider
                .GetRequiredService<IMetricsService>()
                .GetAsync(query);
        }

        Assert.NotNull(expected);

        var metrics = await CallToolAsync(host.Client, "atrium_get_metrics", new
        {
            projectId = seed.Project.Id,
            windowDays = 7,
            timeZoneId = "UTC"
        });

        // The MCP read is the dashboard's own read model: no second formula table.
        Assert.Equal(expected!.ProjectId, metrics.GetProperty("projectId").GetGuid());
        Assert.Equal(
            expected.Range.StartUtc,
            metrics.GetProperty("range").GetProperty("startUtc").GetDateTimeOffset());
        Assert.Equal(
            expected.Range.EndUtc,
            metrics.GetProperty("range").GetProperty("endUtc").GetDateTimeOffset());
        Assert.Equal(
            expected.Summary.Completed,
            metrics.GetProperty("summary").GetProperty("completed").GetInt32());
        Assert.Equal(
            expected.Summary.Runs,
            metrics.GetProperty("summary").GetProperty("runs").GetInt32());
        Assert.Equal(
            expected.Summary.TotalCost,
            metrics.GetProperty("summary").GetProperty("totalCost").GetDecimal());
        Assert.Equal(
            expected.Summary.ReviewerApproved,
            metrics.GetProperty("summary").GetProperty("reviewerApproved").GetInt32());
        Assert.Equal(
            expected.Roles.Select(role => role.RoleId),
            metrics.GetProperty("roles").EnumerateArray().Select(role => role.GetProperty("roleId").GetGuid()));
        Assert.Equal(
            expected.Roles.Select(role => role.UtilizationPercent),
            metrics.GetProperty("roles").EnumerateArray()
                .Select(role => role.GetProperty("utilizationPercent").ValueKind == JsonValueKind.Null
                    ? (double?)null
                    : role.GetProperty("utilizationPercent").GetDouble()));
        Assert.Equal(
            expected.Hiring.Select(item => item.Outcome),
            metrics.GetProperty("hiring").EnumerateArray()
                .Select(item => Enum.Parse<HiringOutcome>(item.GetProperty("outcome").GetString()!)));
        Assert.Equal(expected.EmptyReason, metrics.GetProperty("emptyReason").GetString());
    }

    [Fact]
    public async Task Metrics_ReportAnHonestEmptyStateForAProjectWithNoWork()
    {
        await SeedAsync();
        Project empty;
        await using (var db = Database.CreateDbContext())
        {
            empty = TestData.NewProject("Empty metrics project");
            db.Projects.Add(empty);
            await db.SaveChangesAsync();
        }

        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);

        var metrics = await CallToolAsync(host.Client, "atrium_get_metrics", new
        {
            projectId = empty.Id,
            windowDays = 7
        });

        Assert.Equal(empty.Id, metrics.GetProperty("projectId").GetGuid());
        Assert.Equal(0, metrics.GetProperty("summary").GetProperty("completed").GetInt32());
        Assert.Equal(0, metrics.GetProperty("summary").GetProperty("runs").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(metrics.GetProperty("emptyReason").GetString()));
    }

    [Fact]
    public async Task Resources_ListAndReadTheReadOnlyGuaranteeAndProjects()
    {
        var seed = await SeedAsync();
        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);

        using var list = await RpcAsync(host.Client, 10, "resources/list", new { });
        var resources = list.RootElement.GetProperty("result").GetProperty("resources").EnumerateArray().ToArray();
        Assert.Contains(resources, resource => resource.GetProperty("uri").GetString() == "atrium://read-only");
        Assert.Contains(resources, resource => resource.GetProperty("uri").GetString() == "atrium://projects");

        using var guarantee = await RpcAsync(host.Client, 11, "resources/read", new
        {
            uri = "atrium://read-only"
        });
        var guaranteeText = guarantee.RootElement
            .GetProperty("result")
            .GetProperty("contents")[0]
            .GetProperty("text")
            .GetString();
        Assert.Contains("atrium_list_projects", guaranteeText);
        Assert.Contains("\"readOnly\":true", guaranteeText);

        using var projectsRead = await RpcAsync(host.Client, 12, "resources/read", new
        {
            uri = "atrium://projects"
        });
        var projectsText = projectsRead.RootElement
            .GetProperty("result")
            .GetProperty("contents")[0]
            .GetProperty("text")
            .GetString();
        Assert.Contains(seed.Project.Id.ToString(), projectsText);

        using var projectRead = await RpcAsync(host.Client, 13, "resources/read", new
        {
            uri = $"atrium://projects/{seed.Project.Id}"
        });
        var projectText = projectRead.RootElement
            .GetProperty("result")
            .GetProperty("contents")[0]
            .GetProperty("text")
            .GetString();
        Assert.Contains("MCP project", projectText);
    }

    [Fact]
    public async Task EmptyDatabase_ReturnsEmptyPagesAndAnEmptyBoard()
    {
        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);

        var projects = await CallToolAsync(host.Client, "atrium_list_projects", new { });
        Assert.Equal(0, projects.GetProperty("total").GetInt32());
        Assert.Equal(0, projects.GetProperty("items").GetArrayLength());

        var tasks = await CallToolAsync(host.Client, "atrium_list_tasks", new { });
        Assert.Equal(0, tasks.GetProperty("total").GetInt32());

        var board = await CallToolAsync(host.Client, "atrium_get_board", new { });
        Assert.Equal(JsonValueKind.Null, board.GetProperty("projectId").ValueKind);
        Assert.Equal(0, board.GetProperty("activeTasks").GetArrayLength());
    }

    [Fact]
    public async Task UnknownToolAndUnknownIds_ReturnTypedErrorsWithoutWriting()
    {
        var seed = await SeedAsync();
        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);

        using var unknown = await RpcAsync(host.Client, 3, "tools/call", new
        {
            name = "atrium_create_task",
            arguments = new { title = "not allowed" }
        });
        Assert.True(
            unknown.RootElement.TryGetProperty("error", out _) ||
            unknown.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());

        using var missingProject = await RpcAsync(host.Client, 4, "tools/call", new
        {
            name = "atrium_get_loop",
            arguments = new { projectId = Guid.NewGuid() }
        });
        Assert.True(missingProject.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Contains(
            "was not found",
            missingProject.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());

        await using var db = Database.CreateDbContext();
        Assert.Equal(1, await db.Projects.CountAsync());
        Assert.Equal(0, await db.ProjectLoops.CountAsync());
    }

    [Fact]
    public async Task RealMcpClient_ListsToolsAndCallsAReadTool()
    {
        var seed = await SeedAsync();
        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);

        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(host.BaseAddress + "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string>
            {
                ["Authorization"] = $"Bearer {Token}"
            }
        });

        await using var client = await McpClient.CreateAsync(transport);
        var tools = await client.ListToolsAsync();
        Assert.Equal(18, tools.Count);
        Assert.All(
            tools.Where(tool => tool.Name != "knowledge.propose"),
            tool => Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint));
        Assert.False(
            tools.Single(tool => tool.Name == "knowledge.propose").ProtocolTool.Annotations?.ReadOnlyHint);

        var result = await client.CallToolAsync(
            "atrium_list_projects",
            new Dictionary<string, object?>());
        Assert.NotEqual(true, result.IsError);
        var text = result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().First().Text;
        using var document = JsonDocument.Parse(text);
        Assert.Equal(seed.Project.Id, document.RootElement.GetProperty("items")[0].GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task KnowledgePropose_IsTheOnlyWrite_AndAlwaysPersistsProposed()
    {
        var seed = await SeedAsync();
        await using var host = await AtriumMcpHost.StartAsync(Database, Token, Now);

        using var list = await RpcAsync(host.Client, 21, "tools/list", new { });
        var proposeTool = Assert.Single(
            list.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray(),
            tool => tool.GetProperty("name").GetString() == "knowledge.propose");
        Assert.False(proposeTool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        Assert.False(proposeTool.GetProperty("annotations").GetProperty("destructiveHint").GetBoolean());

        var properties = proposeTool.GetProperty("inputSchema")
            .GetProperty("properties")
            .EnumerateObject()
            .Select(property => property.Name)
            .ToArray();
        foreach (var parameter in new[] { "projectId", "scope", "roleId", "title", "body", "tags", "source" })
        {
            Assert.Contains(properties, name => string.Equals(name, parameter, StringComparison.OrdinalIgnoreCase));
        }

        var proposed = await CallToolAsync(host.Client, "knowledge.propose", new
        {
            projectId = seed.Project.Id,
            scope = "Project",
            title = "Review the MCP proposal path",
            body = "A machine may propose knowledge, but a human must approve it before any agent uses it.",
            tags = new[] { "mcp", "curation" },
            source = "Run"
        });
        Assert.Equal("Proposed", proposed.GetProperty("status").GetString());
        Assert.Equal("agent:mcp", proposed.GetProperty("author").GetString());
        Assert.Equal("Run", proposed.GetProperty("sourceKind").GetString());
        var entryId = proposed.GetProperty("id").GetGuid();

        // Every read tool must hide the proposal: list, search and get are active-only.
        var active = await CallToolAsync(host.Client, "knowledge.list", new { projectId = seed.Project.Id });
        Assert.Equal(0, active.GetProperty("total").GetInt32());

        var search = await CallToolAsync(host.Client, "knowledge.search", new
        {
            projectId = seed.Project.Id,
            query = "MCP proposal path"
        });
        Assert.Equal(0, search.GetProperty("total").GetInt32());

        using var get = await RpcAsync(host.Client, 22, "tools/call", new
        {
            name = "knowledge.get",
            arguments = new { projectId = seed.Project.Id, entryId }
        });
        Assert.True(get.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());

        await using var db = Database.CreateDbContext();
        var row = await db.KnowledgeEntries.SingleAsync(entry => entry.Id == entryId);
        Assert.Equal(KnowledgeStatus.Proposed, row.Status);
        Assert.Null(row.ApprovedBy);
        Assert.Null(row.ApprovedAt);
        Assert.Equal(KnowledgeSourceKind.Run, row.SourceKind);
        Assert.Equal("agent:mcp", row.Author);
    }

    private static async Task<HttpResponseMessage> PostInitializeAsync(
        HttpClient client,
        Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new
                {
                    protocolVersion = "2025-11-25",
                    capabilities = new { },
                    clientInfo = new { name = "atrium-tests", version = "1.0.0" }
                }
            })
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        configure?.Invoke(request);
        return await client.SendAsync(request);
    }

    private static async Task<JsonDocument> RpcAsync(
        HttpClient client,
        int id,
        string method,
        object parameters)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent(new
            {
                jsonrpc = "2.0",
                id,
                method,
                @params = parameters
            })
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");

        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(ExtractMessage(body, id));
    }

    private static async Task<JsonElement> CallToolAsync(
        HttpClient client,
        string tool,
        object arguments)
    {
        using var document = await RpcAsync(client, 99, "tools/call", new
        {
            name = tool,
            arguments
        });

        var result = document.RootElement.GetProperty("result");
        if (result.TryGetProperty("isError", out var isError) && isError.GetBoolean())
        {
            throw new Xunit.Sdk.XunitException(
                $"Tool '{tool}' failed: {result.GetProperty("content")[0].GetProperty("text").GetString()}");
        }

        if (result.TryGetProperty("structuredContent", out var structured) &&
            structured.ValueKind == JsonValueKind.Object)
        {
            return structured.Clone();
        }

        var text = result.GetProperty("content")[0].GetProperty("text").GetString()
            ?? throw new Xunit.Sdk.XunitException($"Tool '{tool}' returned no text.");
        using var parsed = JsonDocument.Parse(text);
        return parsed.RootElement.Clone();
    }

    private static StringContent JsonContent(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static string ExtractMessage(string body, int id)
    {
        if (body.TrimStart().StartsWith('{'))
        {
            return body;
        }

        var fallback = body;
        foreach (var line in body.Split('\n'))
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var data = line["data:".Length..].Trim();
            if (data.Length == 0)
            {
                continue;
            }

            fallback = data;
            try
            {
                using var document = JsonDocument.Parse(data);
                if (document.RootElement.TryGetProperty("id", out var responseId) &&
                    responseId.TryGetInt32(out var number) &&
                    number == id)
                {
                    return data;
                }
            }
            catch (JsonException)
            {
                // Keep the last non-JSON data line as a fallback; the caller will fail clearly.
            }
        }

        return fallback;
    }

    private async Task<Seed> SeedAsync()
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);

        graph.Project.ArchivedAt = null;
        graph.Project.Name = "MCP project";
        graph.Task.Title = "Build the invoice OCR screen";
        graph.Task.Description = "Upload a receipt and extract the invoice.";
        graph.Task.AcceptanceCriteria = "The invoice acceptance flow confirms every parsed field.";
        graph.Task.Priority = 2;
        graph.Task.Status = WorkItemStatus.Ready;
        graph.Task.WorkScope = "shared";
        graph.Task.CreatedAt = Now.AddDays(-3);
        graph.Task.AvailableAt = Now.AddMinutes(-10);

        var child = NewTask(graph, "Child step", WorkItemStatus.Ready, Now.AddDays(-2));
        child.ParentTaskId = graph.Task.Id;
        var claimable = NewTask(graph, "Claimable task", WorkItemStatus.Ready, Now.AddDays(-2).AddMinutes(1));
        var dependent = NewTask(graph, "Dependent task", WorkItemStatus.Ready, Now.AddDays(-2).AddMinutes(2));
        dependent.DependsOnTaskIds = [claimable.Id];
        dependent.WorkScope = "dep-scope";
        dependent.AcceptanceCriteria = "Acceptance for the dependent task.";
        var scopeWait = NewTask(graph, "Scope wait task", WorkItemStatus.Ready, Now.AddDays(-2).AddMinutes(3));
        scopeWait.WorkScope = "shared";
        var backoff = NewTask(graph, "Backoff task", WorkItemStatus.Ready, Now.AddDays(-2).AddMinutes(4));
        backoff.AvailableAt = Now.AddHours(1);
        var exhausted = NewTask(graph, "Exhausted task", WorkItemStatus.Ready, Now.AddDays(-2).AddMinutes(5));
        exhausted.AgentAttempts = 3;
        exhausted.MaxAttempts = 3;
        var blocked = NewTask(graph, "Blocked task", WorkItemStatus.Blocked, Now.AddDays(-2).AddMinutes(6));
        blocked.StopReason = TaskStopReason.HumanBlocked;
        blocked.StopDetail = "Waiting for the owner.";
        var review = NewTask(graph, "Review task", WorkItemStatus.Review, Now.AddDays(-2).AddMinutes(7));
        var active = NewTask(graph, "Active task", WorkItemStatus.Running, Now.AddDays(-2).AddMinutes(8));
        active.StartedAt = Now.AddMinutes(-20);
        var done = NewTask(graph, "Done task", WorkItemStatus.Done, Now.AddDays(-2).AddMinutes(9));
        done.StartedAt = Now.AddHours(-6);
        done.CompletedAt = Now.AddHours(-4);

        var reviewRun = new Run
        {
            Task = review,
            Agent = graph.Agent,
            Status = RunStatus.Succeeded,
            Attempt = 1,
            StartedAt = Now.AddHours(-2),
            EndedAt = Now.AddHours(-1),
            CostUsd = 0.5m,
            Tokens = 1000,
            CommitSha = "abc123",
            BranchName = "atrium/review",
            VerifyExitCode = 0,
            Summary = "Implemented the review screen.",
            PromptText = "This prompt must not leave Atrium.",
            OpenCodeSessionId = "ses_must_not_leak",
            VerifyStdout = "token=must-not-leak",
            WorktreePath = "D:/secret/worktree"
        };

        var failedRun = new Run
        {
            Task = done,
            Agent = graph.Agent,
            Status = RunStatus.Failed,
            Attempt = 1,
            StartedAt = Now.AddHours(-7),
            EndedAt = Now.AddHours(-6).AddMinutes(-30),
            CostUsd = 0.25m,
            Tokens = 250,
            FailureReason = "VerifyFailed"
        };

        var activeRun = new Run
        {
            Task = active,
            Agent = graph.Agent,
            Status = RunStatus.Running,
            Attempt = 1,
            StartedAt = Now.AddMinutes(-20),
            CostUsd = 0.1m,
            Tokens = 100
        };

        var reviewEvent1 = new RunEvent
        {
            Run = reviewRun,
            Type = "run.started",
            PayloadJson = """{"token":"super-secret","password":"hunter2","message":"started with bearer abc.def.ghi","note":"api_key=should-not-leak"}""",
            CreatedAt = Now.AddHours(-2)
        };
        var reviewEvent2 = new RunEvent
        {
            Run = reviewRun,
            Type = "task.transitioned",
            PayloadJson = $$"""{"taskId":"{{review.Id}}","from":"Running","to":"Review","actor":"supervisor","reason":"Succeeded","detail":"ok","attempt":1}""",
            CreatedAt = Now.AddHours(-1)
        };

        graph.Agent.State = AgentState.Working;
        graph.Agent.CurrentTask = "Build the OCR screen";
        graph.Agent.StateChangedAt = Now.AddMinutes(-30);

        db.TaskItems.AddRange(child, claimable, dependent, scopeWait, backoff, exhausted, blocked, review, active, done);
        db.Runs.AddRange(reviewRun, failedRun, activeRun);
        db.RunEvents.AddRange(reviewEvent1, reviewEvent2);
        db.Approvals.Add(new Approval
        {
            Run = reviewRun,
            Kind = ReviewSchema.ReviewKind,
            Status = ApprovalStatus.Approved,
            PayloadJson = ReviewJson.Serialize(new ReviewApprovalPayload
            {
                TaskId = review.Id,
                RunId = reviewRun.Id,
                Attempt = 1,
                Verdict = ReviewVerdict.Approve,
                Summary = "Looks good.",
                Feedback = "Ship it.",
                Reviewer = new ReviewReviewerInfo
                {
                    RoleName = "Reviewer",
                    AgentName = "Iris",
                    SessionId = "ses_reviewer_must_not_leak"
                },
                CreatedAt = Now.AddHours(-1)
            }),
            CreatedAt = Now.AddHours(-1)
        });

        await db.SaveChangesAsync();

        return new Seed(
            graph.Project,
            graph.Agent,
            graph.Task,
            child,
            claimable,
            dependent,
            scopeWait,
            blocked,
            review,
            active,
            done,
            reviewRun,
            failedRun);
    }

    private static TaskItem NewTask(TaskGraph graph, string title, WorkItemStatus status, DateTimeOffset createdAt) =>
        new()
        {
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            Title = title,
            Description = $"Description for {title}.",
            AcceptanceCriteria = $"Acceptance for {title}.",
            Status = status,
            Priority = status == WorkItemStatus.Ready ? 2 : 3,
            CreatedAt = createdAt,
            AvailableAt = Now.AddMinutes(-10)
        };

    private sealed record Seed(
        Project Project,
        AgentInstance Agent,
        TaskItem Goal,
        TaskItem Child,
        TaskItem Claimable,
        TaskItem Dependent,
        TaskItem ScopeWait,
        TaskItem Blocked,
        TaskItem Review,
        TaskItem Active,
        TaskItem Done,
        Run ReviewRun,
        Run FailedRun);
}
