using AgentAtrium.Core.Audit;
using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// A7 UI: the project audit history, the start dialog, the read-only report, selection/create and
/// manager-only actions. The tests drive the rendered test ids, not only handlers.
/// </summary>
public sealed class AuditUiTests
{
    private static readonly Guid ProjectId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid AuditId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid TaskId = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid FindingHigh = Guid.Parse("44444444-4444-4444-8444-444444444444");
    private static readonly Guid FindingLow = Guid.Parse("55555555-5555-4555-8555-555555555555");
    private static readonly Guid FindingCreated = Guid.Parse("66666666-6666-4666-8666-666666666666");
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AUD07_ListRendersHistoryAndTheRunAuditDialogStartsAnAudit()
    {
        var service = new FakeAuditService
        {
            List = [Summary()]
        };
        await using var renderer = new ComponentTestRenderer(Services(service, canManage: true));
        var page = await renderer.RenderAsync<AuditListPage>(ParameterView.FromDictionary(
            new Dictionary<string, object?> { [nameof(AuditListPage.Project)] = ProjectId }));

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"audit-list-page\"", html);
        Assert.Contains("data-testid=\"nav-audits\"", html);
        Assert.Contains("data-testid=\"audit-list-item\"", html);
        Assert.Contains("data-testid=\"audit-list-status\"", html);
        Assert.Contains("Report ready", html);
        Assert.Contains("data-testid=\"audit-list-severities\"", html);
        Assert.Contains("1 critical", html);
        Assert.Contains("3 finding(s)", html);
        Assert.Contains("data-testid=\"run-audit-button\"", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "run-audit-button",
            "onclick",
            new MouseEventArgs()));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"run-audit-dialog\"", html);
        Assert.Contains("data-testid=\"audit-scope\"", html);
        Assert.Contains("data-testid=\"audit-mode\"", html);
        Assert.Contains("data-testid=\"audit-threshold\"", html);
        Assert.Contains("data-testid=\"audit-max\"", html);
        Assert.Contains("data-testid=\"audit-focus\"", html);
        Assert.Contains("Report only", html);
        Assert.Contains("High", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "audit-submit",
            "onclick",
            new MouseEventArgs()));

        Assert.NotNull(service.LastStart);
        Assert.Equal(ProjectId, service.LastProjectId);
        Assert.Equal(AuditScope.Code, service.LastStart!.Scope);
        Assert.Equal(AuditMode.ReportOnly, service.LastStart.Mode);
        Assert.Equal(AuditSeverity.High, service.LastStart.AutoThreshold);
        Assert.Equal(8, service.LastStart.AutoMaxTasks);
        Assert.Equal($"/audits/{AuditId}", service.Navigation!.LastUri);
    }

    [Fact]
    public async Task AUD07_ReportRendersTheReadOnlyFindingsTableAndSelectionCreatesTasks()
    {
        var service = new FakeAuditService
        {
            Project = ProjectId,
            Report = Report()
        };
        await using var renderer = new ComponentTestRenderer(Services(service, canManage: true));
        var page = await renderer.RenderAsync<AuditReportPage>(ReportParameters());

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"audit-report-page\"", html);
        Assert.Contains("data-testid=\"audit-readonly-banner\"", html);
        Assert.Contains("This audit is read-only", html);
        Assert.Contains("Findings are proposals", html);
        Assert.Contains("data-testid=\"audit-summary\"", html);
        Assert.Contains("Two issues were found.", html);
        Assert.Contains("data-testid=\"audit-findings-table\"", html);
        Assert.Equal(3, Count(html, "data-testid=\"audit-finding\""));
        Assert.Contains("data-testid=\"audit-finding-severity\"", html);
        Assert.Contains("Critical", html);
        Assert.Contains("src/Worker/Lease.cs:42", html);
        Assert.Contains("data-testid=\"audit-finding-actions\"", html);
        Assert.Contains("data-testid=\"audit-create-selected\"", html);
        Assert.Contains("data-testid=\"audit-dismiss-selected\"", html);
        Assert.Contains("data-testid=\"audit-raw-report\"", html);

        // Select all at/above the default High severity: one Open High finding, not the Low or
        // the already-created one.
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(
            page.ComponentId,
            "audit-select-above"));
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("1 selected", html);

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(
            page.ComponentId,
            "audit-create-selected"));

        Assert.NotNull(service.LastCreate);
        Assert.Equal([FindingHigh], service.LastCreate!.ToArray());
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"audit-action-message\"", html);
        Assert.Contains("1 task(s) created", html);
    }

    [Fact]
    public async Task AUD07_NonManagerSeesTheReportReadOnlyWithoutSelectionOrActions()
    {
        var service = new FakeAuditService
        {
            Project = ProjectId,
            Report = Report()
        };
        await using var renderer = new ComponentTestRenderer(Services(service, canManage: false));
        var page = await renderer.RenderAsync<AuditReportPage>(ReportParameters());

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"audit-report-page\"", html);
        Assert.Contains("data-testid=\"audit-report-title\"", html);
        Assert.Contains("data-testid=\"audit-manager-only\"", html);
        Assert.DoesNotContain("data-testid=\"audit-finding-actions\"", html);
        Assert.DoesNotContain("data-testid=\"audit-finding-select\"", html);
        Assert.DoesNotContain("data-testid=\"audit-create-selected\"", html);
    }

    [Fact]
    public async Task AUD07_ForeignAuditRendersNotFound()
    {
        var service = new FakeAuditService { Project = null };
        await using var renderer = new ComponentTestRenderer(Services(service, canManage: true));
        var page = await renderer.RenderAsync<AuditReportPage>(ReportParameters());

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"audit-report-not-found\"", html);
        Assert.Contains("was not found", html);
    }

    [Fact]
    public async Task AUD07_ManagerCanDismissAnOpenFindingWithAReason()
    {
        var service = new FakeAuditService
        {
            Project = ProjectId,
            Report = Report()
        };
        await using var renderer = new ComponentTestRenderer(Services(service, canManage: true));
        var page = await renderer.RenderAsync<AuditReportPage>(ReportParameters());

        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(
            page.ComponentId,
            "audit-select-above"));
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "audit-dismiss-reason",
            "onchange",
            new ChangeEventArgs { Value = "Not worth a task." }));
        await renderer.Dispatcher.InvokeAsync(() => renderer.ClickAsync(
            page.ComponentId,
            "audit-dismiss-selected"));

        Assert.NotNull(service.LastDismiss);
        Assert.Equal([FindingHigh], service.LastDismiss!.Value.Ids.ToArray());
        Assert.Equal("Not worth a task.", service.LastDismiss.Value.Reason);
        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"audit-action-message\"", html);
        Assert.Contains("1 finding(s) dismissed", html);
    }

    private static AuditSummaryView Summary() => new(
        AuditId,
        ProjectId,
        TaskId,
        "Audit: Code — Atrium",
        AuditScope.Code,
        AuditMode.AutoCreate,
        ProjectAuditStatus.ReportReady,
        AuditSeverity.High,
        8,
        3,
        new AuditSeverityCounts(1, 1, 1, 0, 0),
        null,
        "account:test",
        Now,
        Now,
        null);

    private static AuditReportView Report() => new(
        AuditId,
        ProjectId,
        TaskId,
        "Audit: Code — Atrium",
        AuditScope.Code,
        AuditMode.AutoCreate,
        ProjectAuditStatus.ReportReady,
        "Two issues were found.",
        "worker recovery",
        AuditSeverity.High,
        8,
        3,
        null,
        "account:test",
        Now,
        Now,
        Now.AddMinutes(3),
        WorkItemStatus.Done,
        null,
        null,
        null,
        new AuditSeverityCounts(1, 1, 1, 0, 0),
        [
            new AuditFindingView(
                FindingHigh,
                AuditSeverity.High,
                "worker",
                "Lease race",
                "src/Worker/Lease.cs:42",
                "A recovered run can write late.",
                "Take the lease check into the transaction.",
                "Concurrent recovery test.",
                "Programmer",
                1,
                AuditFindingStatus.Open,
                null,
                null,
                null,
                null),
            new AuditFindingView(
                FindingLow,
                AuditSeverity.Low,
                "docs",
                "Stale runbook",
                "docs/RUNBOOK.md:9",
                "Operators follow a stale command.",
                "Update the runbook.",
                "Docs check.",
                "Programmer",
                3,
                AuditFindingStatus.Open,
                null,
                null,
                null,
                null),
            new AuditFindingView(
                FindingCreated,
                AuditSeverity.Medium,
                "tests",
                "Already tasked",
                "tests/a.cs:1",
                "Coverage gap.",
                "Add the test.",
                "The test itself.",
                "QA",
                2,
                AuditFindingStatus.Created,
                Guid.NewGuid(),
                "Add the missing test",
                WorkItemStatus.Ready,
                null)
        ]);

    private static ParameterView ReportParameters() =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(AuditReportPage.AuditId)] = AuditId
        });

    private static ServiceProvider Services(FakeAuditService service, bool canManage)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAuditService>(service);
        services.AddSingleton<IProjectAccess>(new FakeProjectAccess(canManage));
        services.AddSingleton<IProjectDirectory>(new FakeProjectDirectory());
        service.Navigation = new StubNavigationManager();
        services.AddSingleton<NavigationManager>(service.Navigation);
        return services.BuildServiceProvider();
    }

    private static int Count(string html, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = html.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private sealed class FakeAuditService : IAuditService
    {
        public AuditStartResult StartResult { get; set; } = AuditStartResult.Started(AuditId);
        public AuditStartInput? LastStart { get; private set; }
        public Guid? LastProjectId { get; private set; }
        public IReadOnlyList<AuditSummaryView> List { get; set; } = [];
        public AuditReportView? Report { get; set; }
        public Guid? Project { get; set; } = ProjectId;
        public IReadOnlyList<Guid>? LastCreate { get; private set; }
        public (IReadOnlyList<Guid> Ids, string? Reason)? LastDismiss { get; private set; }
        public StubNavigationManager? Navigation { get; set; }

        public Task<AuditStartResult> StartAsync(
            Guid projectId,
            AuditStartInput input,
            CancellationToken cancellationToken = default)
        {
            LastProjectId = projectId;
            LastStart = input;
            return Task.FromResult(StartResult);
        }

        public Task<IReadOnlyList<AuditSummaryView>> ListAsync(
            Guid projectId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(List);

        public Task<AuditReportView?> GetAsync(
            Guid projectId,
            Guid auditId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Report);

        public Task<Guid?> FindProjectAsync(
            Guid auditId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Project);

        public Task<AuditTaskCreateView> CreateTasksAsync(
            Guid projectId,
            Guid auditId,
            IReadOnlyCollection<Guid> findingIds,
            CancellationToken cancellationToken = default)
        {
            LastCreate = findingIds.ToArray();
            var result = new AuditRemediationResult(
                true,
                false,
                1,
                0,
                0,
                0,
                0,
                findingIds.Select(id => new AuditRemediationItem(
                    id,
                    AuditRemediationOutcome.Created,
                    Guid.NewGuid(),
                    null)).ToArray(),
                null);
            return Task.FromResult(new AuditTaskCreateView(true, false, false, null, result));
        }

        public Task<AuditDismissView> DismissAsync(
            Guid projectId,
            Guid auditId,
            IReadOnlyCollection<Guid> findingIds,
            string? reason,
            CancellationToken cancellationToken = default)
        {
            LastDismiss = (findingIds.ToArray(), reason);
            var result = new AuditDismissResult(true, false, findingIds.Count, [], null);
            return Task.FromResult(new AuditDismissView(true, false, false, null, result));
        }
    }

    private sealed class FakeProjectAccess(bool canManage) : IProjectAccess
    {
        public Task<ProjectAccessDecision> CheckAsync(
            Guid projectId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(capability == ProjectCapability.ManageProject && !canManage
                ? ProjectAccessDecision.Denied(ProjectAccessError.Forbidden, projectId)
                : ProjectAccessDecision.AllowedAccess(projectId, canManage, canManage));

        public Task<ProjectAccessDecision> CheckRunAsync(
            Guid runId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ProjectAccessDecision> CheckAutonomySessionAsync(
            Guid sessionId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> IsAdminAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(canManage);

        public Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(Guid.Parse("77777777-7777-4777-8777-777777777777"));

        public Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<Guid>?>(null);
    }

    private sealed class FakeProjectDirectory : IProjectDirectory
    {
        public Task<IReadOnlyList<ProjectOption>> ListAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProjectOption>>([new ProjectOption(ProjectId, "Atrium")]);

        public Task<ProjectOption?> GetBasicAsync(
            Guid projectId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<ProjectOption?>(new ProjectOption(ProjectId, "Atrium"));
    }

    private sealed class StubNavigationManager : NavigationManager
    {
        public StubNavigationManager()
        {
            Initialize("http://localhost/", "http://localhost/");
        }

        public string? LastUri { get; private set; }

        protected override void NavigateToCore(string uri, bool forceLoad)
        {
            LastUri = uri;
        }
    }
}
