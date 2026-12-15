using System.Text.Json;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Workers;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Design;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Worker.Core;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using CommandResult = AgentAtrium.Core.Processes.CommandResult;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// DS-05 and the design run pipeline: the adapter result is stored with hashes and variant rows,
/// the study moves to Review, and a failed render emits design.render_failed with actionable
/// feedback while leaving the study ready for a retry. A design run never merges.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class DesignRunServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task DS05_AdapterVariantsAreStoredWithHashesAndTheStudyMovesToReview()
    {
        var seeded = await SeedAsync();
        var artifactRoot = Path.Combine(Path.GetTempPath(), "atrium-design-run", Guid.NewGuid().ToString("N"));
        var options = new DesignStudioOptions
        {
            Adapter = "fake-adapter",
            ArtifactRoot = artifactRoot
        };
        var adapter = new FakeDesignAdapter
        {
            Render = DesignRenderResult.Ok(
            [
                new DesignRenderedVariant(
                    "a",
                    "Compact rail",
                    "Keeps the queue visible.",
                    DesignStudioLayout.StudyFolder(seeded.Study.Id) + "/VariantA.razor",
                    "<div data-design-variant=\"a\"><h1>Compact</h1></div>",
                    ".compact { color: rgb(17 24 39); }",
                    "<section>Compact</section>",
                    []),
                new DesignRenderedVariant(
                    "b",
                    "Wide studio",
                    "More canvas.",
                    DesignStudioLayout.StudyFolder(seeded.Study.Id) + "/VariantB.razor",
                    "<div data-design-variant=\"b\"><h1>Wide</h1></div>",
                    ".wide { color: rgb(79 70 229); }",
                    "<section>Wide</section>",
                    [])
            ])
        };
        var commands = new StaticCommandRunner();
        var workerRenderer = new ThrowingWorkerRenderer();
        var service = new DesignRunService(
            Database.CreateFactory(),
            new DesignAdapterRegistry([adapter], options),
            new DesignArtifactStore(Options.Create(options), NullLogger<DesignArtifactStore>.Instance),
            commands,
            new RunEventStore(Database.CreateFactory(), TimeProvider.System),
            Options.Create(options),
            TimeProvider.System,
            NullLogger<DesignRunService>.Instance,
            workerRenderer: workerRenderer);

        var outcome = await service.RunAsync(seeded.Context);

        Assert.True(outcome.Succeeded, outcome.Feedback);
        Assert.Equal(1, adapter.ValidateCalls);
        Assert.Equal(1, adapter.RenderCalls);
        Assert.Equal(0, workerRenderer.Calls);
        Assert.Contains(
            commands.Commands,
            command => command.StartsWith("git diff --name-only", StringComparison.Ordinal)
                && command.Contains("--no-renames", StringComparison.Ordinal));

        await using var db = Database.CreateDbContext();
        var study = await db.DesignStudies
            .Include(row => row.Variants)
            .AsNoTracking()
            .SingleAsync(row => row.Id == seeded.Study.Id);
        Assert.Equal(DesignStudyStatus.Review, study.Status);
        Assert.Equal(2, study.Variants.Count);

        var ordered = study.Variants.OrderBy(variant => variant.Index).ToArray();
        Assert.Equal(["Compact rail", "Wide studio"], ordered.Select(variant => variant.Name).ToArray());
        Assert.All(ordered, variant =>
        {
            Assert.Matches("^[0-9a-f]{64}$", variant.ContentHash);
            Assert.Equal(DesignVariantStatus.Rendered, variant.Status);
            Assert.StartsWith($"{seeded.Project.Id:N}/{seeded.Study.Id:N}/1/", variant.RenderPath);
            Assert.True(File.Exists(Path.Combine(artifactRoot, variant.RenderPath!.Replace('/', Path.DirectorySeparatorChar))));
            Assert.True(File.Exists(Path.Combine(artifactRoot, variant.CssPath!.Replace('/', Path.DirectorySeparatorChar))));
        });
        Assert.Equal(2, ordered.Select(variant => variant.ContentHash).Distinct().Count());

        var ready = await db.RunEvents.AsNoTracking()
            .Where(row => row.RunId == seeded.Run.Id && row.Type == DesignRunService.VariantsReadyEventType)
            .SingleOrDefaultAsync();
        Assert.NotNull(ready);
        Assert.Contains("Compact rail", ready!.PayloadJson);
        Assert.Contains(ordered[0].ContentHash!, ready.PayloadJson);

        // The pipeline itself never transitions the task or creates a merge/review decision.
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id);
        Assert.Equal(WorkItemStatus.Running, task.Status);
        Assert.Equal(0, await db.Approvals.CountAsync(row => row.RunId == seeded.Run.Id));

        try
        {
            Directory.Delete(artifactRoot, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public async Task DS05_InvalidVariantFailsTheRunWithActionableFeedbackAndTheStudyIsRetryable()
    {
        var seeded = await SeedAsync();
        var artifactRoot = Path.Combine(Path.GetTempPath(), "atrium-design-run", Guid.NewGuid().ToString("N"));
        var options = new DesignStudioOptions
        {
            Adapter = "fake-adapter",
            ArtifactRoot = artifactRoot
        };
        var adapter = new FakeDesignAdapter
        {
            Render = DesignRenderResult.Failed(
            [
                new DesignValidationIssue(
                    "script",
                    "Variant 'a': The rendered HTML contains <script>. Design variants are static; remove it.")
            ])
        };
        var service = new DesignRunService(
            Database.CreateFactory(),
            new DesignAdapterRegistry([adapter], options),
            new DesignArtifactStore(Options.Create(options), NullLogger<DesignArtifactStore>.Instance),
            new StaticCommandRunner(),
            new RunEventStore(Database.CreateFactory(), TimeProvider.System),
            Options.Create(options),
            TimeProvider.System,
            NullLogger<DesignRunService>.Instance);

        var outcome = await service.RunAsync(seeded.Context);

        Assert.False(outcome.Succeeded);
        Assert.Contains("script", outcome.Feedback, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("remove it", outcome.Feedback, StringComparison.OrdinalIgnoreCase);

        await using var db = Database.CreateDbContext();
        var study = await db.DesignStudies.AsNoTracking().SingleAsync(row => row.Id == seeded.Study.Id);
        Assert.Equal(DesignStudyStatus.BriefApproved, study.Status);
        Assert.Equal(0, await db.DesignVariants.CountAsync(row => row.StudyId == seeded.Study.Id));

        var failed = await db.RunEvents.AsNoTracking()
            .Where(row => row.RunId == seeded.Run.Id && row.Type == DesignRunService.RenderFailedEventType)
            .SingleOrDefaultAsync();
        Assert.NotNull(failed);
        Assert.Contains("remove it", failed!.PayloadJson);

        Assert.Equal(
            WorkItemStatus.Running,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id)).Status);
        Assert.Equal(0, await db.Approvals.CountAsync(row => row.RunId == seeded.Run.Id));
    }

    [Fact]
    public async Task DS05_ArtifactStoreIoFailureIsClassifiedAsInfrastructure()
    {
        var seeded = await SeedAsync();
        var artifactRoot = Path.Combine(Path.GetTempPath(), "atrium-design-file-root-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(artifactRoot, "this path is a file, not a directory");
        try
        {
            var options = new DesignStudioOptions
            {
                Adapter = "fake-adapter",
                ArtifactRoot = artifactRoot
            };
            var adapter = new FakeDesignAdapter
            {
                Render = DesignRenderResult.Ok(
                [
                    new DesignRenderedVariant(
                        "a",
                        "Compact rail",
                        "Keeps queue visible.",
                        DesignStudioLayout.StudyFolder(seeded.Study.Id) + "/VariantA.razor",
                        "<div data-design-variant=\"a\"><h1>Compact</h1></div>",
                        ".compact { color: rgb(17 24 39); }",
                        "<section>Compact</section>",
                        [])
                ])
            };
            var service = new DesignRunService(
                Database.CreateFactory(),
                new DesignAdapterRegistry([adapter], options),
                new DesignArtifactStore(Options.Create(options), NullLogger<DesignArtifactStore>.Instance),
                new StaticCommandRunner(),
                new RunEventStore(Database.CreateFactory(), TimeProvider.System),
                Options.Create(options),
                TimeProvider.System,
                NullLogger<DesignRunService>.Instance);

            var outcome = await service.RunAsync(seeded.Context);

            Assert.False(outcome.Succeeded);
            Assert.True(outcome.Infrastructure);
            Assert.Contains("could not be stored", outcome.Feedback, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { File.Delete(artifactRoot); } catch (Exception) { }
        }
    }

    [Fact]
    public async Task DS21_WorkerOwnedDesignRunRendersOnTheWorkerStoresVariantsAndNeverOpensTheServerWorktree()
    {
        using var repo = new ToyRepoFixture();
        var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        var seeded = await SeedWorkerAsync(repo, baseSha);
        var (commitSha, names) = WriteDesignCommit(repo, seeded.Study.Id, variantCount: 2);

        var artifactRoot = Path.Combine(Path.GetTempPath(), "atrium-design-worker", Guid.NewGuid().ToString("N"));
        var options = new DesignStudioOptions
        {
            Adapter = DesignStudioOptions.StaticHtmlAdapterKey,
            ArtifactRoot = artifactRoot
        };
        var serverAdapter = new NeverCalledDesignAdapter(DesignStudioOptions.StaticHtmlAdapterKey);
        var serverCommands = new StaticCommandRunner();
        var bridge = new WorkerExecutorBridge(new WorkerDesignExecutor(new WorkerConfig
        {
            RepoRoot = repo.Path,
            PathMappings = [new WorkerPathMapping(seeded.ServerWorktree, repo.Path)]
        }));
        var service = new DesignRunService(
            Database.CreateFactory(),
            new DesignAdapterRegistry([serverAdapter], options),
            new DesignArtifactStore(Options.Create(options), NullLogger<DesignArtifactStore>.Instance),
            serverCommands,
            new RunEventStore(Database.CreateFactory(), TimeProvider.System),
            Options.Create(options),
            TimeProvider.System,
            NullLogger<DesignRunService>.Instance,
            workerRenderer: new WorkerDesignRenderer(bridge));

        var context = new DesignRunContext(
            seeded.Project,
            seeded.Task,
            seeded.Handle,
            seeded.Run,
            commitSha);
        var outcome = await service.RunAsync(context);

        Assert.True(outcome.Succeeded, outcome.Feedback);

        // The app sent exactly one typed command to the worker. It never ran the adapter and never
        // ran a git/design read against the local path for this worker-owned run.
        Assert.Equal(1, bridge.Calls);
        Assert.Equal(WorkerCommandKinds.DesignRender, bridge.Kind);
        Assert.Equal(WorkerCommandTimeouts.DesignRenderWaiter, bridge.Timeout);
        Assert.Equal(0, serverAdapter.ValidateCalls);
        Assert.Equal(0, serverAdapter.RenderCalls);
        Assert.Empty(serverCommands.Commands);

        var payload = JsonSerializer.Deserialize<WorkerDesignRenderPayload>(
            bridge.PayloadJson!,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(payload);
        Assert.Equal(seeded.Project.Id, payload!.ProjectId);
        Assert.Equal(seeded.Study.Id, payload.StudyId);
        Assert.Equal(seeded.ServerWorktree, payload.WorktreePath);
        Assert.Equal("static-html", payload.AdapterKey);
        Assert.Equal(baseSha, payload.BaseRef);
        Assert.Equal(commitSha, payload.CommitSha);
        Assert.DoesNotContain("token", bridge.PayloadJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", bridge.PayloadJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("connection", bridge.PayloadJson, StringComparison.OrdinalIgnoreCase);

        await using var db = Database.CreateDbContext();
        var study = await db.DesignStudies
            .Include(row => row.Variants)
            .AsNoTracking()
            .SingleAsync(row => row.Id == seeded.Study.Id);
        Assert.Equal(DesignStudyStatus.Review, study.Status);
        Assert.Equal(2, study.Variants.Count);
        Assert.Equal(names, study.Variants.OrderBy(variant => variant.Index).Select(variant => variant.Name).ToArray());
        Assert.All(study.Variants, variant =>
        {
            Assert.Matches("^[0-9a-f]{64}$", variant.ContentHash);
            Assert.Equal(DesignVariantStatus.Rendered, variant.Status);
            Assert.True(File.Exists(Path.Combine(
                artifactRoot,
                variant.RenderPath!.Replace('/', Path.DirectorySeparatorChar))));
            Assert.True(File.Exists(Path.Combine(
                artifactRoot,
                variant.CssPath!.Replace('/', Path.DirectorySeparatorChar))));
        });

        var ready = await db.RunEvents.AsNoTracking()
            .Where(row => row.RunId == seeded.Run.Id && row.Type == DesignRunService.VariantsReadyEventType)
            .SingleOrDefaultAsync();
        Assert.NotNull(ready);
        Assert.Contains(names[0], ready!.PayloadJson);

        Assert.Equal(
            WorkItemStatus.Running,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id)).Status);

        try
        {
            Directory.Delete(artifactRoot, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public async Task DS21_WorkerValidationFailureRestoresBriefApprovedAndKeepsTheExactWorkerMessage()
    {
        using var repo = new ToyRepoFixture();
        var baseSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();
        var seeded = await SeedWorkerAsync(repo, baseSha);
        var studyFolder = DesignStudioLayout.StudyFolder(seeded.Study.Id);
        repo.WriteFile(studyFolder + "/VariantA.html", "<section><h1>No manifest</h1></section>");
        Assert.True(repo.Commit("design: add a variant without a manifest").Succeeded);
        var commitSha = repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim();

        var artifactRoot = Path.Combine(Path.GetTempPath(), "atrium-design-worker", Guid.NewGuid().ToString("N"));
        var options = new DesignStudioOptions
        {
            Adapter = DesignStudioOptions.StaticHtmlAdapterKey,
            ArtifactRoot = artifactRoot
        };
        var serverAdapter = new NeverCalledDesignAdapter(DesignStudioOptions.StaticHtmlAdapterKey);
        var serverCommands = new StaticCommandRunner();
        var bridge = new WorkerExecutorBridge(new WorkerDesignExecutor(new WorkerConfig
        {
            RepoRoot = repo.Path,
            PathMappings = [new WorkerPathMapping(seeded.ServerWorktree, repo.Path)]
        }));
        var service = new DesignRunService(
            Database.CreateFactory(),
            new DesignAdapterRegistry([serverAdapter], options),
            new DesignArtifactStore(Options.Create(options), NullLogger<DesignArtifactStore>.Instance),
            serverCommands,
            new RunEventStore(Database.CreateFactory(), TimeProvider.System),
            Options.Create(options),
            TimeProvider.System,
            NullLogger<DesignRunService>.Instance,
            workerRenderer: new WorkerDesignRenderer(bridge));

        var outcome = await service.RunAsync(new DesignRunContext(
            seeded.Project,
            seeded.Task,
            seeded.Handle,
            seeded.Run,
            commitSha));

        var expected =
            $"The design variant failed validation: The study folder '{studyFolder}' has no manifest.json. Add a manifest that lists the variants.";
        Assert.False(outcome.Succeeded);
        Assert.False(outcome.Infrastructure);
        Assert.Equal(expected, outcome.Feedback);
        Assert.Equal(1, bridge.Calls);
        Assert.Empty(serverCommands.Commands);
        Assert.Equal(0, serverAdapter.ValidateCalls);

        await using var db = Database.CreateDbContext();
        var study = await db.DesignStudies.AsNoTracking().SingleAsync(row => row.Id == seeded.Study.Id);
        Assert.Equal(DesignStudyStatus.BriefApproved, study.Status);
        Assert.Equal(0, await db.DesignVariants.CountAsync(row => row.StudyId == seeded.Study.Id));

        var failed = await db.RunEvents.AsNoTracking()
            .Where(row => row.RunId == seeded.Run.Id && row.Type == DesignRunService.RenderFailedEventType)
            .SingleOrDefaultAsync();
        Assert.NotNull(failed);
        Assert.Contains("no manifest.json", failed!.PayloadJson);

        Assert.Equal(
            WorkItemStatus.Running,
            (await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == seeded.Task.Id)).Status);

        try
        {
            Directory.Delete(artifactRoot, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }

    private async Task<SeededDesignRun> SeedAsync()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var project = new Project
        {
            Name = "design-pipeline-" + suffix,
            RepoPath = Path.Combine(Path.GetTempPath(), "atrium-design-pipeline", suffix),
            DefaultBranch = "dev",
            CreatedAt = now
        };
        var role = new Role
        {
            Name = "Designer",
            AgentName = "designer-" + suffix,
            Model = "fake/fake-model",
            SystemPrompt = "Design.",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Nova",
            Initials = "NO",
            Color = "#f472b6",
            DeskIndex = 0
        };
        var task = new TaskItem
        {
            Project = project,
            Role = role,
            Kind = TaskKind.DesignStudy,
            Title = "Design a compact board",
            Description = "Two variants.",
            AcceptanceCriteria = "Rendered for review.",
            Status = WorkItemStatus.Running,
            Attempts = 1,
            AgentAttempts = 1,
            MaxAttempts = 5,
            CreatedAt = now,
            AvailableAt = now,
            StartedAt = now,
            LeaseOwner = "design-worker",
            LeaseUntil = now.AddMinutes(10),
            ClaimedAgentId = agent.Id
        };
        var study = new DesignStudy
        {
            ProjectId = project.Id,
            Task = task,
            Title = task.Title,
            Brief = "A denser board.",
            Status = DesignStudyStatus.BriefApproved,
            Round = 1,
            VariantCount = 2,
            AdapterKey = "fake-adapter",
            CreatedAt = now,
            UpdatedAt = now
        };
        var run = new Run
        {
            TaskId = task.Id,
            AgentInstanceId = agent.Id,
            Status = RunStatus.Running,
            Attempt = 1,
            WorktreePath = Path.Combine(Path.GetTempPath(), "atrium-design-worktree", suffix),
            BranchName = "atrium/" + task.Id,
            CommitSha = new string('a', 40),
            StartedAt = now
        };

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(project, role, agent, task, study, run);
            await db.SaveChangesAsync();
        }

        var handle = new WorktreeHandle(run.WorktreePath!, run.BranchName!, project.DefaultBranch);
        return new SeededDesignRun(
            project,
            task,
            study,
            run,
            new DesignRunContext(project, task, handle, run, run.CommitSha!));
    }

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private async Task<SeededWorkerDesignRun> SeedWorkerAsync(ToyRepoFixture repo, string baseRef)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var worker = new WorkerNode
        {
            Name = "design-worker-" + suffix,
            TokenHash = WorkerTokens.Hash("token-" + suffix),
            MachineName = "tests",
            OperatingSystem = "Windows",
            HeartbeatSeconds = 30,
            LastSeenAt = now,
            CreatedAt = now
        };
        var project = new Project
        {
            Name = "worker-design-pipeline-" + suffix,
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            DefaultWorkerId = worker.Id,
            CreatedAt = now
        };
        var role = new Role
        {
            Name = "Designer",
            AgentName = "designer-" + suffix,
            Model = "fake/fake-model",
            SystemPrompt = "Design.",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Nova",
            Initials = "NO",
            Color = "#f472b6",
            DeskIndex = 0
        };
        var task = new TaskItem
        {
            Project = project,
            Role = role,
            Kind = TaskKind.DesignStudy,
            Title = "Design a compact board on a worker",
            Description = "Two variants.",
            AcceptanceCriteria = "Rendered for review.",
            Status = WorkItemStatus.Running,
            Attempts = 1,
            AgentAttempts = 1,
            MaxAttempts = 5,
            CreatedAt = now,
            AvailableAt = now,
            StartedAt = now,
            LeaseOwner = "design-worker",
            LeaseUntil = now.AddMinutes(10),
            ClaimedAgentId = agent.Id
        };
        var study = new DesignStudy
        {
            ProjectId = project.Id,
            Task = task,
            Title = task.Title,
            Brief = "A denser board.",
            Status = DesignStudyStatus.BriefApproved,
            Round = 1,
            VariantCount = 2,
            AdapterKey = DesignStudioOptions.StaticHtmlAdapterKey,
            CreatedAt = now,
            UpdatedAt = now
        };
        var serverWorktree = "/srv/atrium/worktrees/worker-design-" + suffix;
        var run = new Run
        {
            TaskId = task.Id,
            AgentInstanceId = agent.Id,
            WorkerId = worker.Id,
            Status = RunStatus.Running,
            Attempt = 1,
            WorktreePath = serverWorktree,
            BranchName = "atrium/" + task.Id,
            CommitSha = new string('a', 40),
            StartedAt = now
        };

        await using (var db = Database.CreateDbContext())
        {
            db.AddRange(worker, project, role, agent, task, study, run);
            await db.SaveChangesAsync();
        }

        return new SeededWorkerDesignRun(
            project,
            task,
            study,
            run,
            serverWorktree,
            new WorktreeHandle(serverWorktree, run.BranchName!, baseRef, worker.Id));
    }

    private static (string CommitSha, string[] Names) WriteDesignCommit(
        ToyRepoFixture repo,
        Guid studyId,
        int variantCount)
    {
        var studyFolder = DesignStudioLayout.StudyFolder(studyId);
        var names = new List<string>();
        var variants = new List<object>();

        for (var index = 0; index < variantCount; index++)
        {
            var id = ((char)('a' + index)).ToString();
            var name = "Variant " + id.ToUpperInvariant();
            var htmlPath = $"{studyFolder}/Variant{id.ToUpperInvariant()}.html";
            var cssPath = $"{studyFolder}/variant-{id}.css";
            repo.WriteFile(
                htmlPath,
                $"<section class=\"variant-{id}\"><h1>{name}</h1></section>");
            repo.WriteFile(cssPath, $".variant-{id} {{ color: rgb(17 24 39); }}");
            names.Add(name);
            variants.Add(new
            {
                id,
                name,
                rationale = "Direction " + id,
                html = htmlPath,
                css = cssPath
            });
        }

        repo.WriteFile(
            DesignStudioLayout.ManifestPath(studyId),
            JsonSerializer.Serialize(
                new
                {
                    study = studyId.ToString("N"),
                    kind = DesignStudioOptions.StaticHtmlAdapterKey,
                    variants
                },
                WebJson));
        Assert.True(repo.Commit("design: add the worker variants").Succeeded);

        return (repo.RunGit("rev-parse", "HEAD").StandardOutput.Trim(), names.ToArray());
    }

    private sealed record SeededWorkerDesignRun(
        Project Project,
        TaskItem Task,
        DesignStudy Study,
        Run Run,
        string ServerWorktree,
        WorktreeHandle Handle);

    private sealed class NeverCalledDesignAdapter(string key) : IProjectDesignAdapter
    {
        public string Key => key;

        public int ValidateCalls { get; private set; }

        public int RenderCalls { get; private set; }

        public Task<DesignValidationResult> ValidateAsync(
            DesignValidationContext context,
            CancellationToken cancellationToken = default)
        {
            ValidateCalls++;
            throw new InvalidOperationException(
                "The server-side design adapter must not run for a worker-owned design run.");
        }

        public Task<DesignRenderResult> RenderAsync(
            DesignRenderContext context,
            CancellationToken cancellationToken = default)
        {
            RenderCalls++;
            throw new InvalidOperationException(
                "The server-side design adapter must not run for a worker-owned design run.");
        }
    }

    private sealed class ThrowingWorkerRenderer : IDesignWorkerRenderer
    {
        public int Calls { get; private set; }

        public Task<WorkerDesignRenderResult> RenderAsync(
            DesignWorkerRenderRequest request,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException(
                "A server-local design run must not use the worker renderer.");
        }
    }

    private sealed class WorkerExecutorBridge(WorkerDesignExecutor executor) : IWorkerCommandBridge
    {
        public int Calls { get; private set; }

        public string? Kind { get; private set; }

        public string? PayloadJson { get; private set; }

        public TimeSpan Timeout { get; private set; }

        public Task<string> EnqueueAndWaitAsync(
            Guid workerId,
            string kind,
            object payload,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            Kind = kind;
            PayloadJson = JsonSerializer.Serialize(payload, WebJson);
            Timeout = timeout;
            return executor.ExecuteAsync(kind, PayloadJson, cancellationToken);
        }
    }

    private sealed record SeededDesignRun(
        Project Project,
        TaskItem Task,
        DesignStudy Study,
        Run Run,
        DesignRunContext Context);

    private sealed class FakeDesignAdapter : IProjectDesignAdapter
    {
        public string Key => "fake-adapter";

        public int ValidateCalls { get; private set; }

        public int RenderCalls { get; private set; }

        public DesignRenderResult Render { get; set; } = DesignRenderResult.Failed(
            [new DesignValidationIssue("not_configured", "No render result was configured.")]);

        public Task<DesignValidationResult> ValidateAsync(
            DesignValidationContext context,
            CancellationToken cancellationToken = default)
        {
            ValidateCalls++;
            return Task.FromResult(DesignValidationResult.Ok());
        }

        public Task<DesignRenderResult> RenderAsync(
            DesignRenderContext context,
            CancellationToken cancellationToken = default)
        {
            RenderCalls++;
            return Task.FromResult(Render);
        }
    }

    private sealed class StaticCommandRunner : ICommandRunner
    {
        public List<string> Commands { get; } = [];

        public Task<CommandResult> RunAsync(
            string commandLine,
            string workingDirectory,
            TimeSpan timeout,
            IReadOnlyDictionary<string, string>? environment,
            CancellationToken cancellationToken)
        {
            Commands.Add(commandLine);
            return Task.FromResult(new CommandResult(
                0,
                "src/AgentAtrium.Web/Components/DesignLab/StudyFixture/VariantA.razor\n"
                + "src/AgentAtrium.Web/Components/DesignLab/StudyFixture/VariantB.razor\n",
                string.Empty,
                TimeSpan.Zero,
                false,
                false));
        }
    }
}
