using AgentAtrium.Web.Components.Projects;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The shared lifecycle dialog is rendered with a recording service. The assertions read the
/// actual rendered dialog tree: exact copy, required attributes, disabled buttons and the typed
/// refusal payload the service returned.
/// </summary>
public sealed class ProjectLifecycleDialogTests
{
    private static readonly Guid ProjectId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid ReplacementId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid ArchivedId = Guid.Parse("33333333-3333-4333-8333-333333333333");

    [Fact]
    public async Task DeleteDialog_RendersTheDocumentedConsequencesAndStaysDisabledUntilNameAndReplacementMatch()
    {
        var service = new RecordingLifecycleService
        {
            DeleteResult = ProjectDeleteResult.Success(Counts(4, 3, 2, 1, 2, 2, 1, 3, 4), ReplacementId)
        };
        var completed = new List<ProjectLifecycleDialogOutcome>();
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var component = await RenderDeleteAsync(renderer, completed);
            var html = renderer.GetHtml(component.ComponentId);

            Assert.Contains("data-testid=\"project-delete-dialog\"", html);
            Assert.Contains("role=\"dialog\"", html);
            Assert.Contains("aria-modal=\"true\"", html);
            Assert.Contains("Delete \"Alpha\" permanently?", html);
            Assert.Contains("What will be removed", html);
            Assert.Contains("The project row, its settings, budget and loop state.", html);
            Assert.Contains("2 agents and their desks.", html);
            Assert.Contains("4 tasks, 3 runs, 2 run events and 1 review approvals.", html);
            Assert.Contains("2 worktrees under D:/worktrees/Alpha.", html);
            Assert.Contains("1 local branches named atrium/<taskId> (1 not merged into dev).", html);
            Assert.Contains("taskId", html);
            Assert.Contains("What will be kept", html);
            Assert.Contains("D:/repos/Alpha", html);
            Assert.Contains("Every other project and every path outside this project's recorded worktrees, evidence and intake folders.", html);
            Assert.Contains("data-testid=\"project-delete-name\"", html);
            Assert.Contains("data-testid=\"project-delete-name-hint\"", html);
            Assert.Contains("The project name is case-sensitive.", html);

            // Counts belong to the line they describe, not to the project-row line.
            Assert.Contains("<li data-count=\"agents\">", html);
            Assert.Contains("<li data-count=\"tasks\">", html);
            Assert.Contains("<span data-count=\"runs\"", html);
            Assert.Contains("<span data-count=\"run-events\"", html);
            Assert.Contains("<span data-count=\"approvals\"", html);
            Assert.Contains("<li data-count=\"worktrees\">", html);
            Assert.Contains("<li data-count=\"branches\">", html);
            Assert.Contains("<span data-count=\"unmerged-branches\"", html);
            Assert.Contains("<li data-count=\"evidence\">", html);
            Assert.Contains("<li data-count=\"intake\">", html);

            Assert.Contains("data-testid=\"project-delete-replacement\"", html);
            Assert.Contains("role=\"radiogroup\"", html);
            Assert.Contains("aria-labelledby=", html);
            Assert.Contains("aria-describedby=", html);
            Assert.Contains("data-testid=\"project-delete-replacement-option\"", html);
            Assert.Contains("type=\"radio\"", html);
            Assert.Contains("Beta (archived — will be restored)", html);
            Assert.Contains("Gamma (archived — will be restored)", html);
            Assert.Contains("data-archived=\"true\"", html);
            Assert.DoesNotContain("(active)", html);
            Assert.DoesNotContain("data-testid=\"project-delete-replacement-empty\"", html);
            Assert.DoesNotContain("Leave the atrium empty", html);
            Assert.Contains("This is the last active project. Choose the project the board should open after Alpha is deleted. Only archived projects are available; the chosen project is restored when you confirm.", html);
            Assert.Contains("data-testid=\"project-delete-replacement-required\"", html);
            Assert.Contains("Choose a replacement project before deleting. At least one project must stay active.", html);
            Assert.Contains("data-testid=\"project-delete-confirm\" disabled", html);
            Assert.Contains("data-testid=\"project-delete-cancel\"", html);

            await component.Component.SetNameAsync("alpha");
            html = renderer.GetHtml(component.ComponentId);
            Assert.Contains("data-testid=\"project-delete-name-error\"", html);
            Assert.Contains("The project name does not match.", html);
            Assert.Contains("aria-invalid=\"true\"", html);
            Assert.Contains("data-testid=\"project-delete-confirm\" disabled", html);

            await component.Component.SetNameAsync("  Alpha  ");
            html = renderer.GetHtml(component.ComponentId);
            Assert.DoesNotContain("data-testid=\"project-delete-name-error\"", html);
            Assert.DoesNotContain("aria-invalid=\"true\"", html);
            Assert.Contains("data-testid=\"project-delete-confirm\" disabled", html);

            await component.Component.SelectReplacementAsync(ReplacementId);
            html = renderer.GetHtml(component.ComponentId);
            Assert.DoesNotContain("data-testid=\"project-delete-confirm\" disabled", html);
            Assert.Contains("The board will open Beta after the delete.", html);
            Assert.Contains("data-testid=\"project-lifecycle-status-message\"", html);
            Assert.True(component.Component.CanConfirm);

            await component.Component.ConfirmAsync();

            var call = Assert.Single(service.DeleteCalls);
            Assert.Equal(ProjectId, call.ProjectId);
            Assert.Equal("human", call.Actor);
            Assert.Equal("Alpha", call.Confirmation);
            Assert.Equal(ReplacementId, call.ReplacementProjectId);
            var outcome = Assert.Single(completed);
            Assert.Equal(ProjectLifecycleDialogAction.Delete, outcome.Action);
            Assert.Equal(ProjectLifecycleError.None, outcome.Error);
            Assert.Equal(ReplacementId, outcome.ReplacementProjectId);
        }
    }

    [Fact]
    public async Task DeleteDialog_RequiresAnExplicitArchivedReplacementWhenTheProjectIsTheLastActiveOne()
    {
        var service = new RecordingLifecycleService
        {
            DeleteResult = ProjectDeleteResult.Success(Counts(), ReplacementId)
        };
        var completed = new List<ProjectLifecycleDialogOutcome>();
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var component = await RenderDeleteAsync(renderer, completed);
            await component.Component.SetNameAsync("Alpha");

            var html = renderer.GetHtml(component.ComponentId);
            Assert.Contains("data-testid=\"project-delete-replacement-required\"", html);
            Assert.Contains("data-testid=\"project-delete-confirm\" disabled", html);

            // Enter does not bypass the required radio group.
            await component.Component.HandleNameKeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
            Assert.Empty(service.DeleteCalls);
            html = renderer.GetHtml(component.ComponentId);
            Assert.Contains("data-testid=\"project-lifecycle-error\"", html);
            Assert.Contains("data-reason=\"replacement_required\"", html);

            await component.Component.SelectReplacementAsync(ReplacementId);
            html = renderer.GetHtml(component.ComponentId);
            Assert.DoesNotContain("data-testid=\"project-delete-confirm\" disabled", html);

            await component.Component.ConfirmAsync();
            var call = Assert.Single(service.DeleteCalls);
            Assert.Equal(ReplacementId, call.ReplacementProjectId);
        }
    }

    [Fact]
    public async Task DeleteDialog_WithNoArchivedReplacementCannotConfirmAndSaysWhy()
    {
        var service = new RecordingLifecycleService
        {
            DeleteResult = ProjectDeleteResult.Failure(ProjectLifecycleError.ReplacementRequired, "not configured")
        };
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var component = await renderer.RenderAsync<ProjectLifecycleDialog>(
                Parameters(ProjectOption(), ProjectLifecycleDialogAction.Delete, [], requiresReplacement: true, []));
            await component.Component.SetNameAsync("Alpha");

            var html = renderer.GetHtml(component.ComponentId);
            Assert.Contains("data-testid=\"project-delete-replacement-none\"", html);
            Assert.Contains("There is no other project to choose as the replacement.", html);
            Assert.Contains("data-testid=\"project-delete-confirm\" disabled", html);

            await component.Component.ConfirmAsync();
            Assert.Empty(service.DeleteCalls);
        }
    }

    [Fact]
    public async Task DeleteDialog_HidesTheReplacementPickerWhenAnotherActiveProjectExists()
    {
        var service = new RecordingLifecycleService
        {
            DeleteResult = ProjectDeleteResult.Success(Counts(), null)
        };
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var component = await RenderDeleteAsync(renderer, [], requiresReplacement: false);
            var html = renderer.GetHtml(component.ComponentId);
            Assert.DoesNotContain("data-testid=\"project-delete-replacement\"", html);

            await component.Component.SetNameAsync("Alpha");
            html = renderer.GetHtml(component.ComponentId);
            Assert.DoesNotContain("data-testid=\"project-delete-confirm\" disabled", html);

            await component.Component.ConfirmAsync();
            var call = Assert.Single(service.DeleteCalls);
            Assert.Null(call.ReplacementProjectId);
        }
    }

    [Fact]
    public async Task DeleteDialog_RendersTheActiveRunRefusalFromTheServiceResult()
    {
        const string serviceDetail = "Run 019a1b2c is Running for \"Fix login\". Stop the run and wait until it ends, or explicitly select cleanup.";
        var service = new RecordingLifecycleService
        {
            DeleteResult = ProjectDeleteResult.Failure(ProjectLifecycleError.ActiveRun, serviceDetail)
        };
        var completed = new List<ProjectLifecycleDialogOutcome>();
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var component = await RenderDeleteAsync(renderer, completed, requiresReplacement: false);
            await component.Component.SetNameAsync("Alpha");
            await component.Component.ConfirmAsync();

            var html = renderer.GetHtml(component.ComponentId);
            Assert.Contains("data-testid=\"project-lifecycle-blockers\"", html);
            Assert.Contains("data-testid=\"project-lifecycle-blocker\"", html);
            Assert.Contains("data-reason=\"active_run\"", html);
            Assert.Contains("Delete is blocked", html);
            Assert.Contains("Run 019a1b2c is Running for \"Fix login\". Stop the run and wait until it ends before deleting \"Alpha\".", html);
            Assert.DoesNotContain("or explicitly select cleanup", html);
            Assert.Contains(">Close<", html);
            Assert.DoesNotContain("data-testid=\"project-delete-confirm\"", html);
            Assert.Empty(completed);
        }
    }

    [Fact]
    public async Task DeleteDialog_ShowsTheResolvedDefaultWorktreeRootWhenNoneIsConfigured()
    {
        var service = new RecordingLifecycleService();
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var project = ProjectOption() with { WorktreeRoot = null };
            var component = await renderer.RenderAsync<ProjectLifecycleDialog>(
                Parameters(project, ProjectLifecycleDialogAction.Delete, [], requiresReplacement: false, []));

            var html = renderer.GetHtml(component.ComponentId);
            Assert.Contains("2 worktrees under D:/repos/Alpha/.atrium/worktrees.", html);
            Assert.DoesNotContain("2 worktrees under D:/repos/Alpha.", html);
        }
    }

    [Fact]
    public async Task DeleteDialog_EnterAfterABlockerDoesNotResendTheDelete()
    {
        const string serviceDetail = "Run 019a1b2c is Running for \"Fix login\". Stop the run and wait until it ends, or explicitly select cleanup.";
        var service = new RecordingLifecycleService
        {
            DeleteResult = ProjectDeleteResult.Failure(ProjectLifecycleError.ActiveRun, serviceDetail)
        };
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var component = await RenderDeleteAsync(renderer, [], requiresReplacement: false);
            await component.Component.SetNameAsync("Alpha");
            await component.Component.ConfirmAsync();
            Assert.Single(service.DeleteCalls);

            // Enter must not clear the blocker and send a second delete.
            await component.Component.HandleNameKeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

            var html = renderer.GetHtml(component.ComponentId);
            Assert.Single(service.DeleteCalls);
            Assert.Contains("data-reason=\"active_run\"", html);
            Assert.Contains("data-testid=\"project-lifecycle-blocker\"", html);
            Assert.DoesNotContain("data-testid=\"project-delete-confirm\"", html);
            Assert.False(component.Component.CanConfirm);
        }
    }

    [Theory]
    [InlineData(
        ProjectLifecycleError.LiveLease,
        "live_lease",
        "The supervisor holds a live lease on \"Fix login\" until 2026-12-05T10:00:00.0000000+00:00. Stop the loop or wait for the lease to expire, or explicitly select cleanup.",
        "The supervisor holds a live lease on \"Fix login\" until 2026-12-05T10:00:00.0000000+00:00. Stop the loop or wait for the lease to expire, then try again.")]
    [InlineData(
        ProjectLifecycleError.ActiveSession,
        "active_session",
        "OpenCode reports session ses_123 as active. Interrupt it and wait until it is idle, or explicitly select cleanup.",
        "OpenCode reports session ses_123 as active for \"Alpha\". Interrupt it and wait until it is idle before deleting \"Alpha\".")]
    [InlineData(
        ProjectLifecycleError.OpenCodeUnreachable,
        "opencode_unreachable",
        "AgentAtrium cannot reach OpenCode, so it cannot prove that no session is active. Restore the connection or explicitly select cleanup.",
        "AgentAtrium cannot reach OpenCode, so it cannot prove that no session is active. Restore the OpenCode connection and try again.")]
    public async Task DeleteDialog_MapsEveryBlockerToDocumentedCopyWithoutTheCleanupClause(
        ProjectLifecycleError error,
        string reason,
        string serviceMessage,
        string expected)
    {
        var service = new RecordingLifecycleService
        {
            DeleteResult = ProjectDeleteResult.Failure(error, serviceMessage)
        };
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var component = await RenderDeleteAsync(renderer, [], requiresReplacement: false);
            await component.Component.SetNameAsync("Alpha");
            await component.Component.ConfirmAsync();

            var html = renderer.GetHtml(component.ComponentId);
            Assert.Contains($"data-reason=\"{reason}\"", html);
            Assert.Contains(expected, html);
            Assert.DoesNotContain("explicitly select cleanup", html);
            Assert.DoesNotContain(serviceMessage, html);
        }
    }

    [Fact]
    public async Task DeleteDialog_MapsAPreCommitConflictToTheDocumentedNoChangeCopy()
    {
        var service = new RecordingLifecycleService
        {
            DeleteResult = ProjectDeleteResult.Failure(
                ProjectLifecycleError.Conflict,
                "The project loop was started while the delete was being prepared. Nothing was deleted; reload and try again.")
        };
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var component = await RenderDeleteAsync(renderer, [], requiresReplacement: false);
            await component.Component.SetNameAsync("Alpha");
            await component.Component.ConfirmAsync();

            var html = renderer.GetHtml(component.ComponentId);
            Assert.Contains("data-testid=\"project-lifecycle-error\"", html);
            Assert.Contains("data-reason=\"race\"", html);
            Assert.Contains("Nothing was deleted.", html);
            Assert.Contains("The project is unchanged.", html);
            Assert.DoesNotContain("Nothing was deleted; reload and try again.", html);
            Assert.DoesNotContain("data-testid=\"project-lifecycle-blockers\"", html);
        }
    }

    [Fact]
    public async Task DeleteDialog_EnterInTheNameFieldSendsOnlyWhenTheNameMatches()
    {
        var service = new RecordingLifecycleService
        {
            DeleteResult = ProjectDeleteResult.Success(Counts(), null)
        };
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var component = await RenderDeleteAsync(renderer, [], requiresReplacement: false);

            await component.Component.SetNameAsync("alpha");
            await component.Component.HandleNameKeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
            Assert.Empty(service.DeleteCalls);
            Assert.Contains("data-testid=\"project-delete-name-error\"", renderer.GetHtml(component.ComponentId));

            await component.Component.SetNameAsync("Alpha");
            await component.Component.HandleNameKeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
            Assert.Single(service.DeleteCalls);
        }
    }

    [Fact]
    public async Task DeleteDialog_RendersThePostCommitCleanupFailureAsAWarningWithoutRetry()
    {
        const string detail = "The project row and its dependent rows were deleted, but some workspace artifacts could not be removed: worktree 'D:/worktrees/Alpha': access denied. The repository checkout was kept.";
        var service = new RecordingLifecycleService
        {
            DeleteResult = new ProjectDeleteResult(
                ProjectLifecycleError.CleanupFailed,
                detail,
                Counts(1, 1, 0, 0, 0, 1, 0, 0, 0),
                null)
        };
        var completed = new List<ProjectLifecycleDialogOutcome>();
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var component = await RenderDeleteAsync(renderer, completed, requiresReplacement: false);
            await component.Component.SetNameAsync("Alpha");
            await component.Component.ConfirmAsync();

            var html = renderer.GetHtml(component.ComponentId);
            Assert.Contains("data-testid=\"project-lifecycle-error\"", html);
            Assert.Contains("data-reason=\"cleanup_failed\"", html);
            Assert.Contains(detail, html);
            Assert.DoesNotContain("Nothing was deleted", html);

            // The rows are gone, so there is no retry and no confirm button; only Close remains.
            Assert.DoesNotContain("data-testid=\"project-delete-confirm\"", html);
            Assert.Contains("data-testid=\"project-delete-cancel\"", html);
            Assert.Contains(">Close<", html);
            Assert.Empty(completed);

            // Closing the terminal warning reports the completed delete, so the page can reload
            // the directory and navigate away from the deleted project.
            await component.Component.CloseAsync();
            var outcome = Assert.Single(completed);
            Assert.Equal(ProjectLifecycleDialogAction.Delete, outcome.Action);
            Assert.Equal(ProjectLifecycleError.CleanupFailed, outcome.Error);
            Assert.Equal(detail, outcome.Message);
        }
    }

    [Fact]
    public async Task ArchiveDialog_RendersReversibleCopyAndCallsTheServiceWithoutANameField()
    {
        var service = new RecordingLifecycleService
        {
            ArchiveResult = ProjectArchiveResult.Success(Counts(), DateTimeOffset.UtcNow)
        };
        var completed = new List<ProjectLifecycleDialogOutcome>();
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var component = await renderer.RenderAsync<ProjectLifecycleDialog>(
                Parameters(ProjectOption(), ProjectLifecycleDialogAction.Archive, [], requiresReplacement: false, completed));

            var html = renderer.GetHtml(component.ComponentId);
            Assert.Contains("data-testid=\"project-archive-dialog\"", html);
            Assert.Contains("Archive \"Alpha\"?", html);
            Assert.Contains("What will be kept", html);
            Assert.Contains("Tasks, runs, agents, approvals, evidence, intake files, worktrees and branches are kept as read-only history.", html);
            Assert.Contains("The loop is stopped and no new work starts while the project is archived. A run already in flight finishes and stays in the history.", html);
            Assert.Contains("Keep project active", html);
            Assert.Contains("Archive project", html);
            Assert.DoesNotContain("data-testid=\"project-delete-name\"", html);
            Assert.DoesNotContain("data-testid=\"project-delete-replacement\"", html);
            Assert.Contains("data-testid=\"project-archive-cancel\" autofocus", html);
            Assert.DoesNotContain("data-testid=\"project-archive-confirm\" disabled", html);

            await component.Component.ConfirmAsync();
            Assert.Single(service.ArchiveCalls);
            var outcome = Assert.Single(completed);
            Assert.Equal(ProjectLifecycleDialogAction.Archive, outcome.Action);
            Assert.Contains("archived", outcome.Message);
        }
    }

    [Fact]
    public async Task RestoreDialog_RendersTheRestoreContractAndCallsTheService()
    {
        var service = new RecordingLifecycleService
        {
            RestoreResult = ProjectRestoreResult.Success(DateTimeOffset.UtcNow)
        };
        var completed = new List<ProjectLifecycleDialogOutcome>();
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        {
            var project = ProjectOption() with { ArchivedAt = DateTimeOffset.UtcNow };
            var component = await renderer.RenderAsync<ProjectLifecycleDialog>(
                Parameters(project, ProjectLifecycleDialogAction.Restore, [], requiresReplacement: false, completed));

            var html = renderer.GetHtml(component.ComponentId);
            Assert.Contains("data-testid=\"project-restore-dialog\"", html);
            Assert.Contains("Restore \"Alpha\"?", html);
            Assert.Contains("puts it back in the project switcher", html);
            Assert.Contains("Keep project archived", html);
            Assert.Contains("Restore project", html);
            Assert.Contains("data-testid=\"project-restore-cancel\" autofocus", html);

            await component.Component.ConfirmAsync();
            Assert.Single(service.RestoreCalls);
            var outcome = Assert.Single(completed);
            Assert.Equal(ProjectLifecycleDialogAction.Restore, outcome.Action);
        }
    }

    [Fact]
    public async Task Dialog_ActivatesTheFocusTrapAndPassesTheReturnFocusTarget()
    {
        var service = new RecordingLifecycleService();
        var js = new FakeJSRuntime();
        var (provider, renderer) = CreateRenderer(service, js);
        var completed = new List<ProjectLifecycleDialogOutcome>();

        await using (provider)
        await using (renderer)
        {
            var component = await renderer.RenderAsync<ProjectLifecycleDialog>(
                Parameters(ProjectOption(), ProjectLifecycleDialogAction.Archive, [], false, completed, "project-card-menu-1"));

            await BoundedWait.UntilAsync(
                () => js.Module.CallsFor("activateDialog").Count == 1,
                "the dialog to activate its focus trap");

            var activation = Assert.Single(js.Module.CallsFor("activateDialog"));
            Assert.Equal("project-card-menu-1", activation.Args![1]);
            Assert.Contains("data-testid=\"project-archive-cancel\"", (string)activation.Args![2]!);
            Assert.Contains(js.RuntimeCalls, call => call.Identifier == "import");
        }
    }

    [Fact]
    public async Task DeleteDialog_CzechCulture_RendersCzechCopyAndLocalizedMismatch()
    {
        var service = new RecordingLifecycleService
        {
            DeleteResult = ProjectDeleteResult.Success(Counts(1, 1, 1, 1, 1, 1, 1, 1, 1), ReplacementId)
        };
        var completed = new List<ProjectLifecycleDialogOutcome>();
        var (provider, renderer) = CreateRenderer(service);

        await using (provider)
        await using (renderer)
        using (new CultureScope("cs"))
        {
            var component = await RenderDeleteAsync(renderer, completed);
            var html = renderer.GetHtml(component.ComponentId);

            Assert.Contains("Trvale smazat \"Alpha\"?", html);
            Assert.Contains("Co zůstane", html);
            Assert.Contains("Název projektu rozlišuje velká a malá písmena.", html);
            Assert.Contains("Před smazáním vyberte náhradní projekt.", html);
            Assert.Contains("Beta (archivováno — bude obnoveno)", html);
            Assert.Contains("Gamma (archivováno — bude obnoveno)", html);
            Assert.DoesNotContain("will be restored", html);
            Assert.DoesNotContain("What will be kept", html);
            Assert.DoesNotContain("The project name is case-sensitive.", html);

            await component.Component.SetNameAsync("alpha");
            html = renderer.GetHtml(component.ComponentId);
            Assert.Contains("Název projektu nesouhlasí.", html);
            Assert.DoesNotContain("The project name does not match.", html);
        }
    }

    private static async Task<RenderedComponent<ProjectLifecycleDialog>> RenderDeleteAsync(
        ComponentTestRenderer renderer,
        List<ProjectLifecycleDialogOutcome> completed,
        bool requiresReplacement = true)
    {
        var replacementOptions = new[]
        {
            new ProjectOption(ReplacementId, "Beta", "D:/repos/Beta", "dev", "D:/worktrees/Beta",
                ArchivedAt: DateTimeOffset.UtcNow.AddDays(-2)),
            new ProjectOption(ArchivedId, "Gamma", "D:/repos/Gamma", "dev", "D:/worktrees/Gamma",
                ArchivedAt: DateTimeOffset.UtcNow.AddDays(-1))
        };

        return await renderer.RenderAsync<ProjectLifecycleDialog>(
            Parameters(ProjectOption(), ProjectLifecycleDialogAction.Delete, replacementOptions, requiresReplacement, completed));
    }

    private static ParameterView Parameters(
        ProjectOption project,
        ProjectLifecycleDialogAction action,
        IReadOnlyList<ProjectOption> replacements,
        bool requiresReplacement,
        List<ProjectLifecycleDialogOutcome> completed,
        string? returnFocusId = null) =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["Open"] = true,
            ["Action"] = action,
            ["Project"] = project,
            ["ReplacementOptions"] = replacements,
            ["RequiresReplacement"] = requiresReplacement,
            ["ReturnFocusId"] = returnFocusId,
            ["OnCompleted"] = EventCallback.Factory.Create<ProjectLifecycleDialogOutcome>(
                new object(),
                completed.Add)
        });

    private static (ServiceProvider Provider, ComponentTestRenderer Renderer) CreateRenderer(
        RecordingLifecycleService service,
        FakeJSRuntime? js = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IProjectLifecycleService>(service);
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(js ?? new FakeJSRuntime());
        var provider = services.BuildServiceProvider();
        return (provider, new ComponentTestRenderer(provider));
    }

    private static ProjectOption ProjectOption() => new(
        ProjectId,
        "Alpha",
        "D:/repos/Alpha",
        "dev",
        "D:/worktrees/Alpha",
        25m,
        null,
        Counts(4, 3, 2, 1, 2, 2, 1, 3, 4, 1));

    private static ProjectArtifactCounts Counts(
        int tasks = 0,
        int runs = 0,
        int runEvents = 0,
        int approvals = 0,
        int agents = 0,
        int worktrees = 0,
        int branches = 0,
        int evidence = 0,
        int intake = 0,
        int unmergedBranches = 0) =>
        new(tasks, runs, runEvents, approvals, agents, worktrees, branches, evidence, intake, unmergedBranches);

    private sealed class RecordingLifecycleService : IProjectLifecycleService
    {
        public ProjectArchiveResult ArchiveResult { get; set; } =
            ProjectArchiveResult.Failure(ProjectLifecycleError.Conflict, "not configured");

        public ProjectRestoreResult RestoreResult { get; set; } =
            ProjectRestoreResult.Failure(ProjectLifecycleError.Conflict, "not configured");

        public ProjectDeleteResult DeleteResult { get; set; } =
            ProjectDeleteResult.Failure(ProjectLifecycleError.Conflict, "not configured");

        public List<ArchiveCall> ArchiveCalls { get; } = [];

        public List<RestoreCall> RestoreCalls { get; } = [];

        public List<DeleteCall> DeleteCalls { get; } = [];

        public Task<ProjectArchiveResult> ArchiveAsync(
            Guid projectId,
            string actor,
            CancellationToken cancellationToken = default)
        {
            ArchiveCalls.Add(new ArchiveCall(projectId, actor));
            return Task.FromResult(ArchiveResult);
        }

        public Task<ProjectRestoreResult> RestoreAsync(
            Guid projectId,
            string actor,
            CancellationToken cancellationToken = default)
        {
            RestoreCalls.Add(new RestoreCall(projectId, actor));
            return Task.FromResult(RestoreResult);
        }

        public Task<ProjectDeleteResult> DeleteAsync(
            Guid projectId,
            string actor,
            string confirmation,
            Guid? replacementProjectId = null,
            ProjectCleanupOptions? cleanupOptions = null,
            CancellationToken cancellationToken = default)
        {
            DeleteCalls.Add(new DeleteCall(projectId, actor, confirmation, replacementProjectId));
            return Task.FromResult(DeleteResult);
        }
    }

    private sealed record ArchiveCall(Guid ProjectId, string Actor);

    private sealed record RestoreCall(Guid ProjectId, string Actor);

    private sealed record DeleteCall(Guid ProjectId, string Actor, string Confirmation, Guid? ReplacementProjectId);

    /// <summary>Applies one UI culture for the duration of a render and restores the previous one.</summary>
    private sealed class CultureScope : IDisposable
    {
        private readonly System.Globalization.CultureInfo _previousCulture;
        private readonly System.Globalization.CultureInfo _previousUiCulture;

        public CultureScope(string culture)
        {
            var resolved = System.Globalization.CultureInfo.GetCultureInfo(culture);
            _previousCulture = System.Globalization.CultureInfo.CurrentCulture;
            _previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
            System.Globalization.CultureInfo.CurrentCulture = resolved;
            System.Globalization.CultureInfo.CurrentUICulture = resolved;
        }

        public void Dispose()
        {
            System.Globalization.CultureInfo.CurrentCulture = _previousCulture;
            System.Globalization.CultureInfo.CurrentUICulture = _previousUiCulture;
        }
    }
}
