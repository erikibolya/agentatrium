using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Shared fixtures for the office component tests. The office sidebar embeds the real
/// <see cref="AgentAtrium.Web.Components.Dashboard.LoopPanel"/>, so the provider needs loop
/// services even when the test snapshot has no persisted project.
/// </summary>
internal static class OfficeTestSupport
{
    public static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    public static void AddLoopServices(IServiceCollection services)
    {
        services.AddLogging();
        var factory = new ThrowingDbContextFactory();
        var time = TimeProvider.System;

        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
        services.AddSingleton(time);
        services.AddSingleton(new ProjectLoopStore(factory, time));
        services.AddSingleton<ITaskQueue>(new DapperTaskQueue(factory));
        services.AddSingleton(new SupervisorState(time));
        services.AddSingleton(new SupervisorSignal(time));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton<LoopControlService>();
    }

    public static DashboardSnapshot CreateSnapshot(
        Guid? projectId = null,
        IReadOnlyList<AgentCard>? agents = null,
        IReadOnlyList<TaskCard>? tasks = null,
        bool isDemo = false)
    {
        var effectiveAgents = agents ?? CreateAgents();
        var effectiveTasks = tasks ?? CreateTasks();

        return new DashboardSnapshot(
            projectId,
            "AgentAtrium",
            "/srv/dev/agentatrium",
            "dev",
            effectiveAgents,
            effectiveTasks,
            new OpenCodeHealth(true, "1.4.2", "OpenCode API reachable"),
            3,
            new SupervisorSnapshot(true, "worker-1", "running", Now.AddSeconds(-2), effectiveTasks.FirstOrDefault()?.Id),
            isDemo);
    }

    public static IReadOnlyList<AgentCard> CreateAgents() =>
    [
        new(Guid.NewGuid(), "Aria", "Orchestrator", "AR", "#b8f36b", AgentState.Working,
            "Plan the supervisor loop", 0, Now.AddMinutes(-6), 1.82m),
        new(Guid.NewGuid(), "Milo", "Programmer", "MI", "#67e8f9", AgentState.Working,
            "Wire the OpenCode event stream", 1, Now.AddMinutes(-12), 3.41m),
        new(Guid.NewGuid(), "Nova", "Designer", "NO", "#a78bfa", AgentState.Thinking,
            "Draw the pixel office", 2, Now.AddMinutes(-4), 0.94m),
        new(Guid.NewGuid(), "Iris", "Reviewer", "IR", "#fbbf24", AgentState.WaitingForApproval,
            "Review the database schema", 3, Now.AddMinutes(-25), 0.37m),
        new(Guid.NewGuid(), "Sol", "Programmer", "SO", "#f472b6", AgentState.Idle,
            null, 4, Now.AddMinutes(-40), 2.10m),
        new(Guid.NewGuid(), "Lina", "QA", "LI", "#38bdf8", AgentState.Offline,
            null, 5, Now.AddMinutes(-60), 0.00m)
    ];

    public static IReadOnlyList<TaskCard> CreateTasks() =>
    [
        new(Guid.NewGuid(), "Wire the OpenCode event stream", "Programmer", WorkItemStatus.Running, 1,
            "Milo", "MI", "#67e8f9", Now.AddMinutes(-12), "Consume session events.", Now.AddMinutes(-90)),
        new(Guid.NewGuid(), "Review the database schema", "Reviewer", WorkItemStatus.Review, 2,
            "Iris", "IR", "#fbbf24", Now.AddMinutes(-25), "Check the indexes.", Now.AddMinutes(-80)),
        new(Guid.NewGuid(), "Draw the pixel office", "Designer", WorkItemStatus.Ready, 1,
            "Nova", "NO", "#a78bfa", null, "Draw the floor.", Now.AddMinutes(-70)),
        new(Guid.NewGuid(), "Scaffold the solution", "Programmer", WorkItemStatus.Done, 3,
            "Milo", "MI", "#67e8f9", Now.AddHours(-2), "Create the shell.", Now.AddMinutes(-60)),
        new(Guid.NewGuid(), "Draft the README", "Orchestrator", WorkItemStatus.Done, 3,
            "Aria", "AR", "#b8f36b", Now.AddHours(-2.5), "Explain the product.", Now.AddMinutes(-50))
    ];

    public static string Serialize(object? value) => JsonSerializer.Serialize(value);

    public static JsonElement Parse(object? value) =>
        JsonDocument.Parse(Serialize(value)).RootElement.Clone();

    private sealed class ThrowingDbContextFactory : IDbContextFactory<AtriumDbContext>
    {
        public AtriumDbContext CreateDbContext() =>
            throw new InvalidOperationException("This office component test has no database.");
    }
}

/// <summary>Fake module loader used by the office component tests.</summary>
internal sealed class RecordingJSRuntime : IJSRuntime
{
    public RecordingJSObjectReference Module { get; } = new();

    public List<string> Imports { get; } = [];

    public ValueTask<TValue> InvokeAsync<TValue>(
        string identifier,
        object?[]? args)
        => InvokeAsync<TValue>(identifier, CancellationToken.None, args);

    public ValueTask<TValue> InvokeAsync<TValue>(
        string identifier,
        CancellationToken cancellationToken,
        object?[]? args)
    {
        if (identifier == "import")
        {
            Imports.Add(args?[0] as string ?? string.Empty);
            return ValueTask.FromResult((TValue)(object)Module);
        }

        throw new InvalidOperationException($"Unexpected IJSRuntime call '{identifier}'.");
    }
}

internal sealed class RecordingJSObjectReference : IJSObjectReference
{
    public List<RecordedJsCall> Calls { get; } = [];

    public bool Disposed { get; private set; }

    public ValueTask<TValue> InvokeAsync<TValue>(
        string identifier,
        object?[]? args)
        => InvokeAsync<TValue>(identifier, CancellationToken.None, args);

    public ValueTask<TValue> InvokeAsync<TValue>(
        string identifier,
        CancellationToken cancellationToken,
        object?[]? args)
    {
        Calls.Add(new RecordedJsCall(identifier, args?.ToArray() ?? []));
        return ValueTask.FromResult(default(TValue)!);
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

internal sealed record RecordedJsCall(string Identifier, object?[] Args);
