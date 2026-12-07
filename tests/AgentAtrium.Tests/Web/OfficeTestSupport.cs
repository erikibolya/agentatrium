using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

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
        services.AddSingleton<AgentAtrium.Web.Services.IAutonomySessionService, StubAutonomySessionService>();
    }

    public static DashboardSnapshot CreateSnapshot(
        Guid? projectId = null,
        IReadOnlyList<AgentCard>? agents = null,
        IReadOnlyList<TaskCard>? tasks = null)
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
            new SupervisorSnapshot(true, "worker-1", "running", Now.AddSeconds(-2), effectiveTasks.FirstOrDefault()?.Id));
    }

    public static IReadOnlyList<AgentCard> CreateAgents() =>
    [
        new(Guid.NewGuid(), "Aria", "Orchestrator", "AR", "#b8f36b", AgentState.Working,
            "Plan the supervisor loop", 0, Now.AddMinutes(-6), 1.82m, "sprout"),
        new(Guid.NewGuid(), "Milo", "Programmer", "MI", "#67e8f9", AgentState.Working,
            "Wire the OpenCode event stream", 1, Now.AddMinutes(-12), 3.41m, "tide"),
        new(Guid.NewGuid(), "Nova", "Designer", "NO", "#a78bfa", AgentState.Thinking,
            "Draw the pixel office", 2, Now.AddMinutes(-4), 0.94m, "ember"),
        new(Guid.NewGuid(), "Iris", "Reviewer", "IR", "#fbbf24", AgentState.WaitingForApproval,
            "Review the database schema", 3, Now.AddMinutes(-25), 0.37m, "ember"),
        new(Guid.NewGuid(), "Sol", "Programmer", "SO", "#f472b6", AgentState.Idle,
            null, 4, Now.AddMinutes(-40), 2.10m, "sprout"),
        new(Guid.NewGuid(), "Lina", "QA", "LI", "#38bdf8", AgentState.Offline,
            null, 5, Now.AddMinutes(-60), 0.00m, "tide")
    ];

    /// <summary>
    /// A roster of <paramref name="count"/> deterministic agents. Desk indexes are deliberately
    /// in reverse order so the office ordering test has something to prove.
    /// </summary>
    public static IReadOnlyList<AgentCard> CreateAgents(int count, AgentState state = AgentState.Idle)
    {
        var agents = new List<AgentCard>(count);
        for (var index = 0; index < count; index++)
        {
            agents.Add(new AgentCard(
                IdFor(index),
                $"Agent {index + 1}",
                index % 2 == 0 ? "Programmer" : "Reviewer",
                $"A{index + 1}",
                index % 2 == 0 ? "#67e8f9" : "#fbbf24",
                state,
                state == AgentState.Idle ? null : $"Persisted task {index + 1}",
                DeskIndex: count - index,
                StateChangedAt: Now.AddMinutes(-index),
                CostToday: 1.25m));
        }

        return agents;
    }

    public static Guid IdFor(int index) =>
        Guid.Parse($"00000000-0000-0000-0000-{index + 1:D12}");

    public static IReadOnlyList<TaskCard> CreateTasks()
    {
        var running = new TaskCard(
            Guid.NewGuid(), "Wire the OpenCode event stream", "Programmer", WorkItemStatus.Running, 1,
            "Milo", "MI", "#67e8f9", Now.AddMinutes(-12), "Consume session events.", Now.AddMinutes(-90),
            new TaskRunEvidence(
                Guid.NewGuid(), RunStatus.Succeeded, 2, null, 0,
                "0123456789abcdef0123456789abcdef01234567", "atrium/pixel-office",
                0.84m, Now.AddMinutes(-12), Now.AddMinutes(-8)));
        var review = new TaskCard(
            Guid.NewGuid(), "Review the database schema", "Reviewer", WorkItemStatus.Review, 2,
            "Iris", "IR", "#fbbf24", Now.AddMinutes(-25), "Check the indexes.", Now.AddMinutes(-80),
            new TaskRunEvidence(
                Guid.NewGuid(), RunStatus.Failed, 1, "VerifyFailed", 1,
                null, "atrium/review-schema", 0.21m, Now.AddMinutes(-22), Now.AddMinutes(-18)));
        var ready = new TaskCard(
            Guid.NewGuid(), "Draw the pixel office", "Designer", WorkItemStatus.Ready, 1,
            "Nova", "NO", "#a78bfa", null, "Draw the floor.", Now.AddMinutes(-70));
        var doneWithRun = new TaskCard(
            Guid.NewGuid(), "Scaffold the solution", "Programmer", WorkItemStatus.Done, 3,
            "Milo", "MI", "#67e8f9", Now.AddHours(-2), "Create the shell.", Now.AddMinutes(-60),
            new TaskRunEvidence(
                Guid.NewGuid(), RunStatus.Succeeded, 1, null, 0,
                "aaaabbbbccccddddeeeeffff0000111122223333", "atrium/scaffold",
                0.12m, Now.AddHours(-2), Now.AddMinutes(-110)));
        var doneWithoutRun = new TaskCard(
            Guid.NewGuid(), "Draft the README", "Orchestrator", WorkItemStatus.Done, 3,
            "Aria", "AR", "#b8f36b", Now.AddHours(-2.5), "Explain the product.", Now.AddMinutes(-50));

        return [running, review, ready, doneWithRun, doneWithoutRun];
    }

    public static string Serialize(object? value) => JsonSerializer.Serialize(value);

    public static JsonElement Parse(object? value) =>
        JsonDocument.Parse(Serialize(value)).RootElement.Clone();

    private sealed class ThrowingDbContextFactory : IDbContextFactory<AtriumDbContext>
    {
        public AtriumDbContext CreateDbContext() =>
            throw new InvalidOperationException("This office component test has no database.");

        public Task<AtriumDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("This office component test has no database.");
    }
}
