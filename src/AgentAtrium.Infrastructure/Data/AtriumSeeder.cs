using AgentAtrium.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Infrastructure.Data;

public static class AtriumSeeder
{
    /// <summary>Seeds the local development defaults, exactly as before seed options existed.</summary>
    public static Task SeedAsync(AtriumDbContext db, CancellationToken cancellationToken = default) =>
        SeedAsync(db, new AtriumSeedOptions(), cancellationToken);

    /// <summary>
    /// Seeds the demo project, roles, agents and tasks once. The first project in the database
    /// wins: a deployment-specific seed never edits an existing installation.
    /// </summary>
    public static async Task SeedAsync(
        AtriumDbContext db,
        AtriumSeedOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(options);

        options.Normalize();
        options.Validate();
        var modelOverride = options.ResolveModel();
        var agentNameOverride = options.AgentName;

        if (await db.Projects.AnyAsync(cancellationToken))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;

        var orchestrator = new Role
        {
            Name = "Orchestrator",
            AgentName = agentNameOverride ?? "orchestrator",
            Model = modelOverride ?? "anthropic/claude-sonnet-5-5",
            SystemPrompt = "Decompose goals into small tasks. Delegate only. Never edit application code.",
            PermissionsJson = """{"edit":"deny","shell":"deny","subagent":"allow"}"""
        };

        var programmer = new Role
        {
            Name = "Programmer",
            AgentName = agentNameOverride ?? "programmer",
            Model = modelOverride ?? "anthropic/claude-sonnet-5-5",
            SystemPrompt = "Implement one task in its worktree. Run the verify command. Never merge.",
            PermissionsJson = """{"edit":"allow","shell":"ask","subagent":"deny"}"""
        };

        var designer = new Role
        {
            Name = "Designer",
            AgentName = agentNameOverride ?? "designer",
            Model = modelOverride ?? "openai/gpt-5.4",
            SystemPrompt = "Produce interaction specs and visual direction. Prefer small, testable changes.",
            PermissionsJson = """{"edit":"allow","shell":"deny","subagent":"deny"}"""
        };

        var reviewer = new Role
        {
            Name = "Reviewer",
            AgentName = agentNameOverride ?? "reviewer",
            Model = modelOverride ?? "anthropic/claude-sonnet-5-5",
            SystemPrompt = "Review the diff against acceptance criteria. Approve or reject with evidence. Read only.",
            PermissionsJson = """{"edit":"deny","shell":"deny","subagent":"deny"}"""
        };

        var qa = new Role
        {
            Name = "QA",
            AgentName = agentNameOverride ?? "qa",
            Model = modelOverride ?? "openai/gpt-5.4-mini",
            SystemPrompt = "Write and run tests. Reproduce failures before fixes. Report exact commands and output.",
            PermissionsJson = """{"edit":"allow","shell":"allow","subagent":"deny"}"""
        };

        var project = new Project
        {
            Name = options.ProjectName,
            RepoPath = options.RepoPath,
            DefaultBranch = options.DefaultBranch,
            SetupCommand = string.IsNullOrEmpty(options.SetupCommand) ? null : options.SetupCommand,
            VerifyCommand = options.VerifyCommand,
            BudgetUsd = 25m,
            CreatedAt = now.AddDays(-2),
            // A seeded project is active; archive is an explicit human action.
            ArchivedAt = null
        };

        // A fresh database is migrated before it is seeded, so the backfill in M2QueueAndRuns has
        // no projects to work on. Seed the loop row explicitly to keep one loop per project on
        // both paths: migrated existing database and fresh seed.
        var loop = new ProjectLoop
        {
            Project = project,
            Status = LoopStatus.Stopped,
            UpdatedAt = now.AddDays(-2),
            UpdatedBy = ProjectLoopActors.Seed
        };

        var aria = new AgentInstance
        {
            Project = project,
            Role = orchestrator,
            DisplayName = "Aria",
            Initials = "AR",
            Color = "#b8f36b",
            Avatar = AgentAvatars.All[0].Id,
            DeskIndex = 0,
            State = AgentState.Working,
            CurrentTask = "Plan the supervisor loop",
            StateChangedAt = now.AddMinutes(-6),
            CostToday = 1.82m
        };

        var milo = new AgentInstance
        {
            Project = project,
            Role = programmer,
            DisplayName = "Milo",
            Initials = "MI",
            Color = "#67e8f9",
            Avatar = AgentAvatars.All[2].Id,
            DeskIndex = 1,
            State = AgentState.Working,
            CurrentTask = "Wire the OpenCode event stream",
            StateChangedAt = now.AddMinutes(-12),
            CostToday = 3.41m
        };

        var nova = new AgentInstance
        {
            Project = project,
            Role = designer,
            DisplayName = "Nova",
            Initials = "NO",
            Color = "#a78bfa",
            Avatar = AgentAvatars.All[1].Id,
            DeskIndex = 2,
            State = AgentState.Thinking,
            CurrentTask = "Design the office view",
            StateChangedAt = now.AddMinutes(-4),
            CostToday = 0.94m
        };

        var iris = new AgentInstance
        {
            Project = project,
            Role = reviewer,
            DisplayName = "Iris",
            Initials = "IR",
            Color = "#fbbf24",
            Avatar = AgentAvatars.All[1].Id,
            DeskIndex = 3,
            State = AgentState.WaitingForApproval,
            CurrentTask = "Review the database schema",
            StateChangedAt = now.AddMinutes(-25),
            CostToday = 0.37m
        };

        var sol = new AgentInstance
        {
            Project = project,
            Role = programmer,
            DisplayName = "Sol",
            Initials = "SO",
            Color = "#f472b6",
            Avatar = AgentAvatars.All[0].Id,
            DeskIndex = 4,
            State = AgentState.Idle,
            StateChangedAt = now.AddMinutes(-40),
            CostToday = 2.10m
        };

        var lina = new AgentInstance
        {
            Project = project,
            Role = qa,
            DisplayName = "Lina",
            Initials = "LI",
            Color = "#38bdf8",
            Avatar = AgentAvatars.All[2].Id,
            DeskIndex = 5,
            State = AgentState.Idle,
            StateChangedAt = now.AddMinutes(-60),
            CostToday = 0.00m
        };

        // A fresh database is migrated before it is seeded, so the AddProjectTeams backfill has no
        // projects to work on. Seed the project's default team explicitly, exactly as the backfill
        // would create it, and put the whole seeded roster in it. Roles stay shared.
        var team = new Team
        {
            Project = project,
            Name = Team.DefaultName,
            Slug = Team.DefaultSlug,
            Color = Team.DefaultColor,
            IsDefault = true,
            CreatedAt = now.AddDays(-2),
            UpdatedAt = now.AddDays(-2)
        };

        foreach (var agent in new[] { aria, milo, nova, iris, sol, lina })
        {
            agent.Team = team;
        }

        db.Projects.Add(project);
        db.Teams.Add(team);
        db.ProjectLoops.Add(loop);
        db.Roles.AddRange(orchestrator, programmer, designer, reviewer, qa);
        db.Agents.AddRange(aria, milo, nova, iris, sol, lina);

        if (!options.IncludeDemoData)
        {
            // A deployment seed is not a demo. Keep the team visible but idle, and never create
            // demo tasks, runs, events or an approval that the supervisor could mistake for work.
            foreach (var agent in new[] { aria, milo, nova, iris, sol, lina })
            {
                agent.State = AgentState.Idle;
                agent.CurrentTask = null;
                agent.StateChangedAt = now;
                agent.CostToday = 0m;
            }

            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        var scaffold = new TaskItem
        {
            Project = project,
            Role = programmer,
            Title = "Scaffold the AgentAtrium solution",
            Description = "Create the .NET solution, Blazor shell, Tailwind pipeline and CI.",
            AcceptanceCriteria = "Solution builds; app renders a shell; CI is green.",
            Status = WorkItemStatus.Done,
            Priority = 3,
            CreatedAt = now.AddHours(-3),
            StartedAt = now.AddHours(-2.8),
            CompletedAt = now.AddHours(-2.5)
        };

        var database = new TaskItem
        {
            Project = project,
            Role = programmer,
            Title = "Set up Postgres, EF Core and migrations",
            Description = "Add the durable store, initial schema and the demo seed.",
            AcceptanceCriteria = "Migration applies; seed is idempotent; tests are green.",
            Status = WorkItemStatus.Done,
            Priority = 3,
            CreatedAt = now.AddHours(-2.6),
            StartedAt = now.AddHours(-2.5),
            CompletedAt = now.AddHours(-2.0)
        };

        var openCodeStream = new TaskItem
        {
            Project = project,
            Role = programmer,
            Title = "Wire the OpenCode event stream",
            Description = "Consume session, message and tool events and project them into the live agent state.",
            AcceptanceCriteria = "Active sessions appear in the dashboard; tool calls are visible; reconnect is safe.",
            Status = WorkItemStatus.Running,
            Priority = 1,
            CreatedAt = now.AddHours(-1),
            StartedAt = now.AddMinutes(-12)
        };

        var supervisorPlan = new TaskItem
        {
            Project = project,
            Role = orchestrator,
            Title = "Plan the supervisor loop",
            Description = "Define the claim -> run -> verify -> review loop, stop conditions and budgets.",
            AcceptanceCriteria = "A written spec with state transitions, stop conditions and safety gates.",
            Status = WorkItemStatus.Running,
            Priority = 1,
            CreatedAt = now.AddMinutes(-45),
            StartedAt = now.AddMinutes(-6)
        };

        var office = new TaskItem
        {
            Project = project,
            Role = designer,
            Title = "Design the office view",
            Description = "Design a top-down pixel office with desks, rooms, status rings and click targets.",
            AcceptanceCriteria = "A first layout with 6 desks, a meeting room and an approval desk.",
            Status = WorkItemStatus.Ready,
            Priority = 1,
            CreatedAt = now.AddMinutes(-30)
        };

        var reviewGate = new TaskItem
        {
            Project = project,
            Role = reviewer,
            Title = "Add the review gate",
            Description = "A read-only reviewer session must approve the diff before a task can be marked done.",
            AcceptanceCriteria = "Rejected work returns to Ready with structured feedback.",
            Status = WorkItemStatus.Ready,
            Priority = 2,
            CreatedAt = now.AddMinutes(-25)
        };

        var schemaReview = new TaskItem
        {
            Project = project,
            Role = reviewer,
            Title = "Review the database schema",
            Description = "Check indexes, cascade behaviour and budget fields against the spec.",
            AcceptanceCriteria = "A verdict with findings and a clear approve/reject decision.",
            Status = WorkItemStatus.Review,
            Priority = 2,
            CreatedAt = now.AddMinutes(-50),
            StartedAt = now.AddMinutes(-25)
        };

        var readme = new TaskItem
        {
            Project = project,
            Role = orchestrator,
            Title = "Draft the README",
            Description = "Explain the product, the stack, the quick start and the roadmap.",
            AcceptanceCriteria = "A new contributor can run the app from a clean checkout.",
            Status = WorkItemStatus.Done,
            Priority = 3,
            CreatedAt = now.AddMinutes(-90),
            StartedAt = now.AddMinutes(-80),
            CompletedAt = now.AddMinutes(-70)
        };

        var tests = new TaskItem
        {
            Project = project,
            Role = qa,
            Title = "Write supervisor integration tests",
            Description = "Cover claim, retry, timeout and stop conditions with a fake OpenCode server.",
            AcceptanceCriteria = "The loop is deterministic in tests; no sleeps.",
            Status = WorkItemStatus.Backlog,
            Priority = 2,
            CreatedAt = now.AddMinutes(-20)
        };

        var budgets = new TaskItem
        {
            Project = project,
            Role = programmer,
            Title = "Add budget guards",
            Description = "Hard-stop a run when task, project or daily budget is exhausted.",
            AcceptanceCriteria = "The supervisor records the stop reason and surfaces it in the UI.",
            Status = WorkItemStatus.Backlog,
            Priority = 3,
            CreatedAt = now.AddMinutes(-15)
        };

        var miloRun = new Run
        {
            Task = openCodeStream,
            Agent = milo,
            OpenCodeSessionId = "ses_demo_milo_01",
            Status = RunStatus.Running,
            StartedAt = now.AddMinutes(-12),
            CostUsd = 0.84m,
            Tokens = 18400
        };

        var ariaRun = new Run
        {
            Task = supervisorPlan,
            Agent = aria,
            OpenCodeSessionId = "ses_demo_aria_01",
            Status = RunStatus.Running,
            StartedAt = now.AddMinutes(-6),
            CostUsd = 0.42m,
            Tokens = 9100
        };

        var irisRun = new Run
        {
            Task = schemaReview,
            Agent = iris,
            OpenCodeSessionId = "ses_demo_iris_01",
            Status = RunStatus.WaitingForApproval,
            StartedAt = now.AddMinutes(-25),
            CostUsd = 0.37m,
            Tokens = 7200
        };

        var scaffoldRun = new Run
        {
            Task = scaffold,
            Agent = milo,
            OpenCodeSessionId = "ses_demo_done_01",
            Status = RunStatus.Succeeded,
            StartedAt = now.AddHours(-2.8),
            EndedAt = now.AddHours(-2.5),
            CostUsd = 0.61m,
            Tokens = 12800,
            Summary = "Solution scaffolded and build green."
        };

        var databaseRun = new Run
        {
            Task = database,
            Agent = sol,
            OpenCodeSessionId = "ses_demo_done_02",
            Status = RunStatus.Succeeded,
            StartedAt = now.AddHours(-2.5),
            EndedAt = now.AddHours(-2.0),
            CostUsd = 1.12m,
            Tokens = 21400,
            Summary = "Postgres and EF Core wired; initial migration applied."
        };

        var readmeRun = new Run
        {
            Task = readme,
            Agent = aria,
            OpenCodeSessionId = "ses_demo_done_03",
            Status = RunStatus.Succeeded,
            StartedAt = now.AddMinutes(-80),
            EndedAt = now.AddMinutes(-70),
            CostUsd = 0.33m,
            Tokens = 6100,
            Summary = "README drafted."
        };

        db.TaskItems.AddRange(
            scaffold, database, openCodeStream, supervisorPlan, office, reviewGate, schemaReview, readme, tests, budgets);
        db.Runs.AddRange(miloRun, ariaRun, irisRun, scaffoldRun, databaseRun, readmeRun);

        db.RunEvents.AddRange(
            new RunEvent
            {
                Run = miloRun,
                Type = "session.created",
                PayloadJson = """{"agent":"programmer","worktree":"atrium/task-03"}""",
                CreatedAt = now.AddMinutes(-12)
            },
            new RunEvent
            {
                Run = miloRun,
                Type = "tool.read",
                PayloadJson = """{"path":"src/AgentAtrium.Web/Program.cs"}""",
                CreatedAt = now.AddMinutes(-11)
            },
            new RunEvent
            {
                Run = miloRun,
                Type = "tool.edit",
                PayloadJson = """{"path":"src/AgentAtrium.Web/Components/Pages/Home.razor"}""",
                CreatedAt = now.AddMinutes(-8)
            },
            new RunEvent
            {
                Run = miloRun,
                Type = "reasoning",
                PayloadJson = """{"summary":"Checking how session.tool.* maps to the agent state machine."}""",
                CreatedAt = now.AddMinutes(-3)
            },
            new RunEvent
            {
                Run = ariaRun,
                Type = "session.created",
                PayloadJson = """{"agent":"orchestrator"}""",
                CreatedAt = now.AddMinutes(-6)
            },
            new RunEvent
            {
                Run = ariaRun,
                Type = "subagent.started",
                PayloadJson = """{"agent":"programmer","task":"Wire the OpenCode event stream"}""",
                CreatedAt = now.AddMinutes(-5)
            },
            new RunEvent
            {
                Run = ariaRun,
                Type = "reasoning",
                PayloadJson = """{"summary":"The programmer owns the event stream; I own the loop and the stop conditions."}""",
                CreatedAt = now.AddMinutes(-2)
            },
            new RunEvent
            {
                Run = irisRun,
                Type = "session.created",
                PayloadJson = """{"agent":"reviewer"}""",
                CreatedAt = now.AddMinutes(-25)
            },
            new RunEvent
            {
                Run = irisRun,
                Type = "tool.read",
                PayloadJson = """{"path":"src/AgentAtrium.Infrastructure/Data/AtriumDbContext.cs"}""",
                CreatedAt = now.AddMinutes(-24)
            },
            new RunEvent
            {
                Run = irisRun,
                Type = "permission.requested",
                PayloadJson = """{"command":"dotnet ef migrations add Initial","reason":"writes the database schema"}""",
                CreatedAt = now.AddMinutes(-20)
            });

        db.Approvals.Add(new Approval
        {
            Run = irisRun,
            Kind = "permission",
            PayloadJson = """{"command":"dotnet ef migrations add Initial","reason":"writes the database schema"}""",
            Status = ApprovalStatus.Pending,
            CreatedAt = now.AddMinutes(-20)
        });

        await db.SaveChangesAsync(cancellationToken);
    }
}
