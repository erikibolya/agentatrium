using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Models;

namespace AgentAtrium.Web.Services;

public static class DemoDashboard
{
    public static DashboardSnapshot Create()
    {
        var now = DateTimeOffset.UtcNow;

        var agents = new List<AgentCard>
        {
            new(Guid.NewGuid(), "Aria", "Orchestrator", "AR", "#b8f36b", AgentState.Working,
                "Plan the supervisor loop", 0, now.AddMinutes(-6), 1.82m),
            new(Guid.NewGuid(), "Milo", "Programmer", "MI", "#67e8f9", AgentState.Working,
                "Wire the OpenCode event stream", 1, now.AddMinutes(-12), 3.41m),
            new(Guid.NewGuid(), "Nova", "Designer", "NO", "#a78bfa", AgentState.Thinking,
                "Design the office view", 2, now.AddMinutes(-4), 0.94m),
            new(Guid.NewGuid(), "Iris", "Reviewer", "IR", "#fbbf24", AgentState.WaitingForApproval,
                "Review the database schema", 3, now.AddMinutes(-25), 0.37m),
            new(Guid.NewGuid(), "Sol", "Programmer", "SO", "#f472b6", AgentState.Idle,
                null, 4, now.AddMinutes(-40), 2.10m),
            new(Guid.NewGuid(), "Lina", "QA", "LI", "#38bdf8", AgentState.Idle,
                null, 5, now.AddMinutes(-60), 0.00m)
        };

        AgentCard Agent(string name) => agents.First(a => a.Name == name);

        var tasks = new List<TaskCard>
        {
            new(Guid.NewGuid(), "Wire the OpenCode event stream", "Programmer", WorkItemStatus.Running, 1,
                Agent("Milo").Name, Agent("Milo").Initials, Agent("Milo").Color, now.AddMinutes(-12),
                "Consume session, message and tool events and project them into the live agent state.",
                now.AddHours(-1)),
            new(Guid.NewGuid(), "Plan the supervisor loop", "Orchestrator", WorkItemStatus.Running, 1,
                Agent("Aria").Name, Agent("Aria").Initials, Agent("Aria").Color, now.AddMinutes(-6),
                "Define the claim -> run -> verify -> review loop, stop conditions and budgets.",
                now.AddMinutes(-45)),
            new(Guid.NewGuid(), "Design the office view", "Designer", WorkItemStatus.Ready, 1,
                Agent("Nova").Name, Agent("Nova").Initials, Agent("Nova").Color, null,
                "Design a top-down pixel office with desks, rooms, status rings and click targets.",
                now.AddMinutes(-30)),
            new(Guid.NewGuid(), "Add the review gate", "Reviewer", WorkItemStatus.Ready, 2,
                Agent("Iris").Name, Agent("Iris").Initials, Agent("Iris").Color, null,
                "A read-only reviewer session must approve the diff before a task can be marked done.",
                now.AddMinutes(-25)),
            new(Guid.NewGuid(), "Review the database schema", "Reviewer", WorkItemStatus.Review, 2,
                Agent("Iris").Name, Agent("Iris").Initials, Agent("Iris").Color, now.AddMinutes(-25),
                "Check indexes, cascade behaviour and budget fields against the spec.",
                now.AddMinutes(-50)),
            new(Guid.NewGuid(), "Scaffold the AgentAtrium solution", "Programmer", WorkItemStatus.Done, 3,
                Agent("Milo").Name, Agent("Milo").Initials, Agent("Milo").Color, now.AddHours(-2.8),
                "Create the .NET solution, Blazor shell, Tailwind pipeline and CI.",
                now.AddHours(-3)),
            new(Guid.NewGuid(), "Set up Postgres, EF Core and migrations", "Programmer", WorkItemStatus.Done, 3,
                Agent("Sol").Name, Agent("Sol").Initials, Agent("Sol").Color, now.AddHours(-2.5),
                "Add the durable store, initial schema and the demo seed.",
                now.AddHours(-2.6)),
            new(Guid.NewGuid(), "Draft the README", "Orchestrator", WorkItemStatus.Done, 3,
                Agent("Aria").Name, Agent("Aria").Initials, Agent("Aria").Color, now.AddMinutes(-80),
                "Explain the product, the stack, the quick start and the roadmap.",
                now.AddMinutes(-90)),
            new(Guid.NewGuid(), "Write supervisor integration tests", "QA", WorkItemStatus.Backlog, 2,
                Agent("Lina").Name, Agent("Lina").Initials, Agent("Lina").Color, null,
                "Cover claim, retry, timeout and stop conditions with a fake OpenCode server.",
                now.AddMinutes(-20)),
            new(Guid.NewGuid(), "Add budget guards", "Programmer", WorkItemStatus.Backlog, 3,
                Agent("Sol").Name, Agent("Sol").Initials, Agent("Sol").Color, null,
                "Hard-stop a run when task, project or daily budget is exhausted.",
                now.AddMinutes(-15))
        };

        return new DashboardSnapshot(
            null,
            "AgentAtrium",
            @"D:\dev\agentatrium",
            "dev",
            agents,
            BoardOrdering.Sort(tasks),
            new OpenCodeHealth(false, null, "OpenCode is not running. Start `opencode serve` to go live."),
            0,
            new SupervisorSnapshot(false, string.Empty, "idle", null, null),
            true);
    }
}
