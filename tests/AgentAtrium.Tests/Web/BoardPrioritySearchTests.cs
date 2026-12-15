#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Independent acceptance coverage for the two board features on the merged dev tree. The board is
/// rendered through the real <see cref="Home"/> component over the suite's PostgreSQL database, so
/// every assertion checks both the rendered order/selection and the persisted <c>TaskItems</c> row.
/// Priority is driven through the row and the detail sidebar; search opens through the header
/// button and the Ctrl/Cmd+K bridge and is exercised term-by-term.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class BoardPrioritySearchTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Board_RowPriorityChoice_PersistsAndReordersAfterRefresh()
    {
        var seed = await SeedAsync(
            new TaskSeed("QA Alpha", "Programmer", WorkItemStatus.Ready, Priority: 1, BaseTime.AddMinutes(1)),
            new TaskSeed("QA Gamma", "Programmer", WorkItemStatus.Ready, Priority: 2, BaseTime.AddMinutes(2)),
            new TaskSeed("QA Beta", "Programmer", WorkItemStatus.Ready, Priority: 3, BaseTime.AddMinutes(3)));
        await using var host = await StartAsync(seed.ProjectId);

        AssertBoardOrder(host.Html, "QA Alpha", "QA Gamma", "QA Beta");
        var firstChip = TagForTestId(host.Html, "task-priority-button");
        Assert.Contains($"data-task-id=\"{seed.Id("QA Alpha")}\"", firstChip);
        Assert.Contains("data-priority=\"1\"", firstChip);

        await host.ClickAsync("task-priority-button");
        Assert.Contains("data-testid=\"priority-popover\"", host.Html);
        await host.ClickAsync("priority-option-4");

        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-message\"", StringComparison.Ordinal),
            "the priority status message");

        var persisted = await ReadTaskAsync(seed.Id("QA Alpha"));
        Assert.Equal(4, persisted.Priority);
        Assert.Equal(WorkItemStatus.Ready, persisted.Status);
        Assert.Equal(BaseTime.AddMinutes(1), persisted.CreatedAt);

        AssertBoardOrder(host.Html, "QA Gamma", "QA Beta", "QA Alpha");
        Assert.Contains("data-priority=\"4\"", RowTag(host.Html, seed.Id("QA Alpha")));
        Assert.Contains("Priority set to P4", WebUtility.HtmlDecode(host.Html));
    }

    [Fact]
    public async Task Board_SidebarPriorityChoice_PersistsReordersAndKeepsTheSelection()
    {
        var seed = await SeedAsync(
            new TaskSeed("QA Alpha", "Programmer", WorkItemStatus.Ready, Priority: 2, BaseTime.AddMinutes(1)),
            new TaskSeed("QA Beta", "Programmer", WorkItemStatus.Ready, Priority: 3, BaseTime.AddMinutes(2)));
        await using var host = await StartAsync(seed.ProjectId);

        AssertBoardOrder(host.Html, "QA Alpha", "QA Beta");
        await host.ClickAsync("task-row-select");
        Assert.Contains("Selected task", host.Html);
        Assert.Contains("data-testid=\"task-priority-button-sidebar\"", host.Html);

        await host.ClickAsync("task-priority-button-sidebar");
        await host.ClickAsync("priority-option-4-sidebar");

        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-message\"", StringComparison.Ordinal),
            "the sidebar priority status message");

        var persisted = await ReadTaskAsync(seed.Id("QA Alpha"));
        Assert.Equal(4, persisted.Priority);
        Assert.Equal(WorkItemStatus.Ready, persisted.Status);

        AssertBoardOrder(host.Html, "QA Beta", "QA Alpha");
        Assert.Contains("Priority set to P4", WebUtility.HtmlDecode(host.Html));

        // The refresh kept the selection, so the sidebar still describes the task at its new value.
        var sidebar = ExtractSidebar(host.Html);
        Assert.Contains("Selected task", sidebar);
        Assert.Contains("QA Alpha", sidebar);
        Assert.Contains("data-priority=\"4\"", TagForTestId(sidebar, "task-priority-button-sidebar"));
    }

    [Fact]
    public async Task Board_MoveDown_PersistsTheAdjacentPriorityAndMovesTheRow()
    {
        var seed = await SeedAsync(
            new TaskSeed("QA Alpha", "Programmer", WorkItemStatus.Ready, Priority: 1, BaseTime.AddMinutes(3)),
            new TaskSeed("QA Gamma", "Programmer", WorkItemStatus.Ready, Priority: 2, BaseTime.AddMinutes(1)),
            new TaskSeed("QA Beta", "Programmer", WorkItemStatus.Ready, Priority: 3, BaseTime.AddMinutes(4)));
        await using var host = await StartAsync(seed.ProjectId);

        AssertBoardOrder(host.Html, "QA Alpha", "QA Gamma", "QA Beta");

        await host.ClickAsync("task-priority-button");
        await host.ClickAsync("priority-move-down");

        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-message\"", StringComparison.Ordinal),
            "the move-down status message");

        var persisted = await ReadTaskAsync(seed.Id("QA Alpha"));
        Assert.Equal(2, persisted.Priority);
        Assert.Equal(WorkItemStatus.Ready, persisted.Status);
        Assert.Equal(BaseTime.AddMinutes(3), persisted.CreatedAt);

        // Alpha joins the P2 band, but Gamma is older, so Gamma now leads the board.
        AssertBoardOrder(host.Html, "QA Gamma", "QA Alpha", "QA Beta");
        Assert.Contains("data-priority=\"2\"", RowTag(host.Html, seed.Id("QA Alpha")));
    }

    [Fact]
    public async Task Board_SidebarMoveUp_PersistsTheAdjacentPriorityAndMovesTheRow()
    {
        var seed = await SeedAsync(
            new TaskSeed("QA Alpha", "Programmer", WorkItemStatus.Ready, Priority: 4, BaseTime.AddMinutes(1)),
            new TaskSeed("QA Beta", "Programmer", WorkItemStatus.Ready, Priority: 3, BaseTime.AddMinutes(2)),
            new TaskSeed("QA Gamma", "Programmer", WorkItemStatus.Ready, Priority: 2, BaseTime.AddMinutes(3)));
        await using var host = await StartAsync(seed.ProjectId);

        AssertBoardOrder(host.Html, "QA Gamma", "QA Beta", "QA Alpha");

        // Select the last row so the sidebar hosts the control without relying on row order.
        await host.InvokeAsync(() => host.Page.SelectTaskAsync(Card(seed.Id("QA Alpha"), "QA Alpha")));
        Assert.Contains("data-testid=\"task-priority-button-sidebar\"", host.Html);

        await host.ClickAsync("task-priority-button-sidebar");
        await host.ClickAsync("priority-move-up-sidebar");

        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-message\"", StringComparison.Ordinal),
            "the sidebar move-up status message");

        var persisted = await ReadTaskAsync(seed.Id("QA Alpha"));
        Assert.Equal(3, persisted.Priority);
        Assert.Equal(WorkItemStatus.Ready, persisted.Status);
        Assert.Equal(BaseTime.AddMinutes(1), persisted.CreatedAt);

        // Alpha joins P3 as the older task, so it moves above Beta.
        AssertBoardOrder(host.Html, "QA Gamma", "QA Alpha", "QA Beta");
        Assert.Contains(
            "data-priority=\"3\"",
            TagForTestId(ExtractSidebar(host.Html), "task-priority-button-sidebar"));
    }

    [Fact]
    public async Task Board_NewStatusTabsKeepTheirOrderBandsWhenPriorityChanges()
    {
        var seed = await SeedAsync(
            new TaskSeed("QA Review", "Programmer", WorkItemStatus.Review, Priority: 5, BaseTime.AddMinutes(1)),
            new TaskSeed("QA Running", "Programmer", WorkItemStatus.Running, Priority: 1, BaseTime.AddMinutes(2)),
            new TaskSeed("QA Ready", "Programmer", WorkItemStatus.Ready, Priority: 5, BaseTime.AddMinutes(3)),
            new TaskSeed("QA Backlog", "Programmer", WorkItemStatus.Backlog, Priority: 1, BaseTime.AddMinutes(4)));
        await using var host = await StartAsync(seed.ProjectId);

        // Queued is priority-first: the P1 Backlog row leads the P5 Ready row.
        Assert.Equal("queued", ExtractPanelTab(host.Html));
        AssertBoardOrder(host.Html, "QA Backlog", "QA Ready");

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("progress"); return Task.CompletedTask; });
        Assert.Equal("progress", ExtractPanelTab(host.Html));
        AssertBoardOrder(host.Html, "QA Review", "QA Running");

        await host.InvokeAsync(() => { host.Page.SelectBoardTab("queued"); return Task.CompletedTask; });
        await host.InvokeAsync(() => host.Page.SelectTaskAsync(Card(seed.Id("QA Ready"), "QA Ready")));
        await host.ClickAsync("task-priority-button-sidebar");
        await host.ClickAsync("priority-option-1-sidebar");

        await host.WaitForAsync(
            () => host.Html.Contains("data-testid=\"task-message\"", StringComparison.Ordinal),
            "the priority status message");

        Assert.Equal(1, (await ReadTaskAsync(seed.Id("QA Ready"))).Priority);

        // Both are P1 now; Ready is older than Backlog, so it leads the Queued tab.
        AssertBoardOrder(host.Html, "QA Ready", "QA Backlog");

        // The In progress bands are independent of that priority change.
        await host.InvokeAsync(() => { host.Page.SelectBoardTab("progress"); return Task.CompletedTask; });
        AssertBoardOrder(host.Html, "QA Review", "QA Running");
    }

    [Fact]
    public async Task Board_DoneAndCancelledRows_ExposeReadOnlyPriorityAndNoMoves()
    {
        var seed = await SeedAsync(
            new TaskSeed("QA Active", "Programmer", WorkItemStatus.Ready, Priority: 3, BaseTime.AddMinutes(1)),
            new TaskSeed("QA Shipped", "Programmer", WorkItemStatus.Done, Priority: 2, BaseTime.AddHours(-1)),
            new TaskSeed("QA Abandoned", "Programmer", WorkItemStatus.Cancelled, Priority: 1, BaseTime.AddHours(-2)));
        await using var host = await StartAsync(seed.ProjectId);

        Assert.Contains("data-testid=\"task-priority-button\"", host.Html);
        Assert.DoesNotContain("QA Shipped", ExtractBoard(host.Html));
        Assert.DoesNotContain("QA Abandoned", ExtractBoard(host.Html));

        await host.InvokeAsync(() =>
        {
            host.Page.SelectBoardTab("done");
            return Task.CompletedTask;
        });

        var board = ExtractBoard(host.Html);
        Assert.Contains("QA Shipped", board);
        Assert.Contains("QA Abandoned", board);
        Assert.Equal(2, CountOccurrences(board, "data-testid=\"priority-readonly\""));
        Assert.Contains($"data-priority=\"2\"", RowTag(host.Html, seed.Id("QA Shipped")));
        Assert.Contains($"data-priority=\"1\"", RowTag(host.Html, seed.Id("QA Abandoned")));
        Assert.DoesNotContain("data-testid=\"task-priority-control\"", board);
        Assert.DoesNotContain("data-testid=\"task-priority-button\"", board);
        Assert.DoesNotContain("data-testid=\"priority-move-up\"", board);
        Assert.DoesNotContain("data-testid=\"priority-move-down\"", board);

        foreach (var (title, id) in new[]
                 {
                     ("QA Shipped", seed.Id("QA Shipped")),
                     ("QA Abandoned", seed.Id("QA Abandoned"))
                 })
        {
            await host.InvokeAsync(() => host.Page.SelectTaskAsync(Card(id, title)));
            var sidebar = ExtractSidebar(host.Html);
            Assert.Contains("Selected task", sidebar);
            Assert.Contains("data-testid=\"priority-readonly-sidebar\"", sidebar);
            Assert.DoesNotContain("data-testid=\"task-priority-button-sidebar\"", sidebar);
            Assert.DoesNotContain("data-testid=\"priority-move-up-sidebar\"", sidebar);
            Assert.DoesNotContain("data-testid=\"priority-move-down-sidebar\"", sidebar);
        }
    }

    [Fact]
    public async Task Search_OpensFromTheButtonAndTheShortcutBridge_AndEscapeClosesIt()
    {
        var seed = await SeedAsync(
            new TaskSeed("QA Search target", "Programmer", WorkItemStatus.Ready, Priority: 2, BaseTime));
        await using var host = await StartAsync(seed.ProjectId);

        Assert.Contains("data-testid=\"search-button\"", host.Html);
        Assert.Contains("aria-keyshortcuts=\"Control+K Meta+K\"", host.Html);
        Assert.Contains(
            host.Js.RuntimeCalls,
            call => call.Identifier == "import" && call.Args?[0]?.ToString() == "./js/task-search.js");
        Assert.Contains(
            host.Js.Module.CallsFor("registerShortcut"),
            call => call.Args is { Length: 1 });

        // Open through the real header button.
        await host.ClickAsync("search-button");
        Assert.True(host.Page.SearchOpen);
        Assert.NotNull(host.Page.SearchDialog);
        Assert.Contains("data-testid=\"search-dialog\"", host.Html);
        Assert.Contains("data-testid=\"search-hint\"", host.Html);
        Assert.DoesNotContain("data-testid=\"search-results\"", host.Html);

        // Esc closes and returns focus to the trigger.
        await host.InvokeAsync(() =>
            host.Page.SearchDialog!.HandleKeyDownAsync(new KeyboardEventArgs { Key = "Escape" }));
        Assert.False(host.Page.SearchOpen);
        Assert.DoesNotContain("data-testid=\"search-dialog\"", host.Html);
        Assert.Contains(
            host.Js.Module.CallsFor("focus"),
            call => call.Args?[0]?.ToString() == "board-search-trigger");

        // Ctrl/Cmd+K reaches the same open path through the registered DotNet bridge.
        var registration = Assert.Single(host.Js.Module.CallsFor("registerShortcut"));
        var reference = Assert.IsType<DotNetObjectReference<Home>>(registration.Args?[0]);
        await host.InvokeAsync(() => reference.Value.OpenSearchFromShortcutAsync());
        Assert.True(host.Page.SearchOpen);
        Assert.Contains("data-testid=\"search-dialog\"", host.Html);
    }

    [Fact]
    public async Task Search_MatchesOnlyTheOpenWorkSetAcrossTitleDescriptionCriteriaAndRole()
    {
        var seed = await SeedAsync(
            new TaskSeed(
                "Kuchyň menu",
                "Programmer",
                WorkItemStatus.Ready,
                Priority: 1,
                BaseTime.AddMinutes(1),
                Description: "Install the header"),
            new TaskSeed(
                "Header polish",
                "Programmer",
                WorkItemStatus.Ready,
                Priority: 2,
                BaseTime.AddMinutes(2),
                Description: "Opravit kuchyně rozvržení"),
            new TaskSeed(
                "Endpoint check",
                "Programmer",
                WorkItemStatus.Ready,
                Priority: 3,
                BaseTime.AddMinutes(3),
                Acceptance: "Kuchyn endpoint returns 200"),
            new TaskSeed(
                "Role match",
                "Kuchyň",
                WorkItemStatus.Ready,
                Priority: 4,
                BaseTime.AddMinutes(4)),
            new TaskSeed(
                "Kuchyň blocked",
                "Programmer",
                WorkItemStatus.Blocked,
                Priority: 2,
                BaseTime.AddMinutes(5)),
            new TaskSeed(
                "Opravit header",
                "Programmer",
                WorkItemStatus.Ready,
                Priority: 5,
                BaseTime.AddMinutes(6),
                Description: "Opravit the header"),
            new TaskSeed(
                "Kuchyň shipped",
                "Programmer",
                WorkItemStatus.Done,
                Priority: 1,
                BaseTime.AddHours(-1)),
            new TaskSeed(
                "Kuchyň abandoned",
                "Programmer",
                WorkItemStatus.Cancelled,
                Priority: 1,
                BaseTime.AddHours(-2)));
        await using var host = await StartAsync(seed.ProjectId);

        await host.ClickAsync("search-button");
        var dialog = host.Page.SearchDialog!;
        await host.InvokeAsync(() => dialog.OnInputAsync(new ChangeEventArgs { Value = "kuchyn" }));

        // One open task per field: title, description, acceptance criteria, role and Failed/Blocked.
        var expected = new[]
        {
            seed.Id("Kuchyň menu"),
            seed.Id("Header polish"),
            seed.Id("Endpoint check"),
            seed.Id("Role match"),
            seed.Id("Kuchyň blocked")
        };
        Assert.Equal(
            expected.OrderBy(id => id).ToArray(),
            dialog.Results.Select(result => result.Task.Id).OrderBy(id => id).ToArray());
        Assert.Equal(5, dialog.Results.Count);

        var searchHtml = ExtractSearchDialog(host.Html);
        Assert.Equal(5, CountOccurrences(searchHtml, "data-testid=\"search-result\""));
        Assert.Contains("5 results", WebUtility.HtmlDecode(searchHtml));
        foreach (var expectedId in expected)
        {
            Assert.Contains($"data-task-id=\"{expectedId}\"", searchHtml);
        }

        // Terminal work and a task with only one of the terms never become suggestions.
        Assert.DoesNotContain($"data-task-id=\"{seed.Id("Kuchyň shipped")}\"", searchHtml);
        Assert.DoesNotContain($"data-task-id=\"{seed.Id("Kuchyň abandoned")}\"", searchHtml);
        Assert.DoesNotContain($"data-task-id=\"{seed.Id("Opravit header")}\"", searchHtml);
        Assert.Contains("data-testid=\"search-highlight\"", searchHtml);

        // Multi-term AND across fields: description + title only for this pair.
        await host.InvokeAsync(() => dialog.OnInputAsync(new ChangeEventArgs { Value = "kuchyn opravit" }));
        Assert.Equal([seed.Id("Header polish")], dialog.Results.Select(result => result.Task.Id));

        // Different terms may match different fields: title "Endpoint" + acceptance "Kuchyn".
        await host.InvokeAsync(() => dialog.OnInputAsync(new ChangeEventArgs { Value = "kuchyn endpoint" }));
        Assert.Equal([seed.Id("Endpoint check")], dialog.Results.Select(result => result.Task.Id));
    }

    [Fact]
    public async Task Search_CopyMentionsQueuedInProgressAndFailedAndNeverSaysActive()
    {
        var seed = await SeedAsync(
            new TaskSeed("QA Copy", "Programmer", WorkItemStatus.Ready, Priority: 2, BaseTime));
        await using var host = await StartAsync(seed.ProjectId);

        Assert.Contains(
            "Search queued, in-progress and failed tasks · Ctrl/Cmd+K",
            WebUtility.HtmlDecode(host.Html));

        await host.ClickAsync("search-button");
        var dialog = host.Page.SearchDialog!;
        var searchHtml = WebUtility.HtmlDecode(ExtractSearchDialog(host.Html));

        Assert.Contains("Search queued, in-progress and failed tasks", searchHtml);
        Assert.Contains("Search queued, in-progress and failed tasks…", searchHtml);
        Assert.Contains("Type to search queued, in-progress and failed tasks.", searchHtml);
        Assert.Contains("failed", searchHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Search active tasks", searchHtml);
        Assert.DoesNotContain("active board", searchHtml);
        Assert.DoesNotContain("Active task suggestions", searchHtml);

        await host.InvokeAsync(() => dialog.OnInputAsync(new ChangeEventArgs { Value = "qa copy" }));
        var withResults = WebUtility.HtmlDecode(ExtractSearchDialog(host.Html));
        Assert.Contains("Queued, in-progress and failed task suggestions", withResults);

        await host.InvokeAsync(() => dialog.OnInputAsync(new ChangeEventArgs { Value = "no such copy" }));
        var noResults = WebUtility.HtmlDecode(ExtractSearchDialog(host.Html));
        Assert.Contains("No queued, in-progress or failed task matches", noResults);
        Assert.DoesNotContain("No active task matches", noResults);
    }

    [Fact]
    public async Task Search_SelectingFailedResultOpensFailedTabAndSelectsRow()
    {
        var seed = await SeedAsync(
            new TaskSeed("QA Stuck", "Programmer", WorkItemStatus.Blocked, Priority: 2, BaseTime),
            new TaskSeed("QA Shipped", "Programmer", WorkItemStatus.Done, Priority: 1, BaseTime.AddHours(-1)));
        await using var host = await StartAsync(seed.ProjectId);

        await host.ClickAsync("search-button");
        var dialog = host.Page.SearchDialog!;
        await host.InvokeAsync(() => dialog.OnInputAsync(new ChangeEventArgs { Value = "stuck" }));

        Assert.Equal([seed.Id("QA Stuck")], dialog.Results.Select(result => result.Task.Id));
        await host.ClickAsync("search-result");

        Assert.False(host.Page.SearchOpen);
        Assert.Null(host.Page.SearchDialog);
        Assert.Equal(seed.Id("QA Stuck"), host.Page.SelectedTaskId);
        Assert.Equal("failed", ExtractPanelTab(host.Html));
        Assert.Contains(
            "aria-selected=\"true\"",
            TagForTestId(host.Html, "board-tab-failed"));
        var board = ExtractBoard(host.Html);
        Assert.Contains($"data-task-id=\"{seed.Id("QA Stuck")}\"", board);
        Assert.Contains("QA Stuck", ExtractSidebar(host.Html));
        Assert.Contains(
            host.Js.Module.CallsFor("scrollToTask"),
            call => call.Args?[0]?.ToString() == seed.Id("QA Stuck").ToString());
    }

    [Fact]
    public async Task Search_ArrowKeysMoveTheActiveSuggestion_AndEnterSelectsAndCloses()
    {
        var seed = await SeedAsync(
            new TaskSeed("QA Menu Alpha", "Programmer", WorkItemStatus.Ready, Priority: 2, BaseTime.AddMinutes(1)),
            new TaskSeed("QA Menu Beta", "Programmer", WorkItemStatus.Ready, Priority: 3, BaseTime.AddMinutes(2)));
        await using var host = await StartAsync(seed.ProjectId);

        await host.ClickAsync("search-button");
        var dialog = host.Page.SearchDialog!;
        await host.InvokeAsync(() => dialog.OnInputAsync(new ChangeEventArgs { Value = "QA menu" }));

        Assert.Equal(
            [seed.Id("QA Menu Alpha"), seed.Id("QA Menu Beta")],
            dialog.Results.Select(result => result.Task.Id));
        Assert.Equal(0, dialog.ActiveIndex);

        await host.InvokeAsync(() => dialog.HandleKeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" }));
        Assert.Equal(1, dialog.ActiveIndex);
        Assert.Contains("aria-selected=\"true\"", TagContaining(host.Html, "id=\"task-search-result-1\""));

        await host.InvokeAsync(() => dialog.HandleKeyDownAsync(new KeyboardEventArgs { Key = "ArrowUp" }));
        Assert.Equal(0, dialog.ActiveIndex);

        await host.InvokeAsync(() => dialog.HandleKeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" }));
        await host.InvokeAsync(() => dialog.HandleKeyDownAsync(new KeyboardEventArgs { Key = "Enter" }));

        Assert.False(host.Page.SearchOpen);
        Assert.Null(host.Page.SearchDialog);
        Assert.Equal(seed.Id("QA Menu Beta"), host.Page.SelectedTaskId);
        Assert.DoesNotContain("data-testid=\"search-dialog\"", host.Html);
        Assert.Contains("QA Menu Beta", ExtractSidebar(host.Html));
        Assert.Contains(
            host.Js.Module.CallsFor("scrollToTask"),
            call => call.Args?[0]?.ToString() == seed.Id("QA Menu Beta").ToString());
    }

    [Fact]
    public async Task Search_EmptyQueryAndNoResults_ShowTheirStatesAndIgnoreEnter()
    {
        var seed = await SeedAsync(
            new TaskSeed("QA Nothing", "Programmer", WorkItemStatus.Ready, Priority: 2, BaseTime));
        await using var host = await StartAsync(seed.ProjectId);

        await host.ClickAsync("search-button");
        var dialog = host.Page.SearchDialog!;

        // Empty query: hint, no listbox and no false count.
        Assert.Contains("data-testid=\"search-hint\"", host.Html);
        Assert.DoesNotContain("data-testid=\"search-results\"", host.Html);
        Assert.DoesNotContain("data-testid=\"search-result-count\"", host.Html);

        // A whitespace-only query is still the empty-query state.
        await host.InvokeAsync(() => dialog.OnInputAsync(new ChangeEventArgs { Value = "   " }));
        Assert.Contains("data-testid=\"search-hint\"", host.Html);
        Assert.DoesNotContain("data-testid=\"search-results\"", host.Html);

        await host.InvokeAsync(() => dialog.OnInputAsync(new ChangeEventArgs { Value = "no such work" }));
        Assert.Empty(dialog.Results);
        Assert.Contains("data-testid=\"search-no-results\"", host.Html);
        Assert.DoesNotContain("data-testid=\"search-results\"", host.Html);
        Assert.Contains("0 results", WebUtility.HtmlDecode(host.Html));

        await host.InvokeAsync(() => dialog.HandleKeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" }));
        await host.InvokeAsync(() => dialog.HandleKeyDownAsync(new KeyboardEventArgs { Key = "Enter" }));
        Assert.True(host.Page.SearchOpen);
        Assert.Null(host.Page.SelectedTaskId);

        await host.InvokeAsync(() => dialog.HandleKeyDownAsync(new KeyboardEventArgs { Key = "Escape" }));
        Assert.False(host.Page.SearchOpen);
        Assert.DoesNotContain("data-testid=\"search-dialog\"", host.Html);
    }

    [Fact]
    public async Task Search_ClickingASuggestion_SelectsTheTaskAndClosesTheDialog()
    {
        var seed = await SeedAsync(
            new TaskSeed("QA Click Alpha", "Programmer", WorkItemStatus.Ready, Priority: 2, BaseTime.AddMinutes(1)),
            new TaskSeed("QA Click Beta", "Programmer", WorkItemStatus.Ready, Priority: 3, BaseTime.AddMinutes(2)));
        await using var host = await StartAsync(seed.ProjectId);

        await host.ClickAsync("search-button");
        var dialog = host.Page.SearchDialog!;
        await host.InvokeAsync(() => dialog.OnInputAsync(new ChangeEventArgs { Value = "QA click" }));

        var first = dialog.Results[0].Task;
        await host.ClickAsync("search-result");

        Assert.False(host.Page.SearchOpen);
        Assert.Equal(first.Id, host.Page.SelectedTaskId);
        Assert.DoesNotContain("data-testid=\"search-dialog\"", host.Html);
        Assert.Contains(first.Title, ExtractSidebar(host.Html));
    }

    private static TaskCard Card(Guid id, string title) => new(
        id,
        title,
        "Programmer",
        WorkItemStatus.Ready,
        3,
        null,
        null,
        null,
        null,
        null,
        BaseTime);

    private async Task<TaskItem> ReadTaskAsync(Guid taskId)
    {
        await using var db = Database.CreateDbContext();
        return await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == taskId);
    }

    private async Task<BoardHost> StartAsync(Guid projectId)
    {
        var factory = Database.CreateFactory();
        var supervisor = new SupervisorState(TimeProvider.System);
        var dashboard = new DashboardService(factory, new OfflineOpenCodeClient(), supervisor);
        var tasks = new TaskService(factory, TimeProvider.System);
        return await BoardHost.StartAsync(projectId, factory, dashboard, tasks);
    }

    private async Task<SeededBoard> SeedAsync(params TaskSeed[] seeds)
    {
        await using var db = Database.CreateDbContext();
        var project = new Project
        {
            Name = "QA priority and search project",
            RepoPath = "/tmp/atrium-qa-board",
            DefaultBranch = "dev",
            CreatedAt = BaseTime.AddDays(-1)
        };
        db.Projects.Add(project);

        var roles = new Dictionary<string, Role>(StringComparer.Ordinal);
        var agents = new Dictionary<string, AgentInstance>(StringComparer.Ordinal);
        var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);

        foreach (var seed in seeds)
        {
            if (!roles.TryGetValue(seed.Role, out var role))
            {
                role = new Role
                {
                    Name = seed.Role,
                    AgentName = $"agent-{seed.Role}",
                    SystemPrompt = "QA",
                    PermissionsJson = "{}"
                };
                roles[seed.Role] = role;
                db.Roles.Add(role);
            }

            if (!agents.TryGetValue(seed.Role, out var agent))
            {
                agent = new AgentInstance
                {
                    Project = project,
                    Role = role,
                    DisplayName = $"QA {seed.Role}",
                    Initials = new string(seed.Role.Take(2).ToArray()).ToUpperInvariant(),
                    Color = "#38bdf8",
                    DeskIndex = agents.Count,
                    State = AgentState.Idle
                };
                agents[seed.Role] = agent;
                db.Agents.Add(agent);
            }

            var task = new TaskItem
            {
                Project = project,
                Role = role,
                Title = seed.Title,
                Description = seed.Description ?? $"{seed.Title} description",
                AcceptanceCriteria = seed.Acceptance ?? $"{seed.Title} acceptance",
                Status = seed.Status,
                Priority = seed.Priority,
                Attempts = 0,
                MaxAttempts = 3,
                CreatedAt = seed.CreatedAt,
                AvailableAt = seed.CreatedAt
            };

            ids[seed.Title] = task.Id;
            db.TaskItems.Add(task);
        }

        await db.SaveChangesAsync();
        return new SeededBoard(project.Id, ids);
    }

    private static string ExtractBoard(string html)
    {
        var start = html.IndexOf("data-testid=\"board\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "Missing the board section.");
        var end = html.IndexOf("</section>", start, StringComparison.Ordinal);
        Assert.True(end > start, "The board section did not close.");
        return html[start..end];
    }

    private static string ExtractPanelTab(string html)
    {
        var tag = TagContaining(html, "data-testid=\"board-panel\"");
        return tag.Split("data-board-tab=\"", 2)[1].Split('"')[0];
    }

    private static string ExtractSidebar(string html)
    {
        var start = html.IndexOf("data-testid=\"board-detail-sidebar\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "Missing the detail sidebar.");
        var end = html.IndexOf("</aside>", start, StringComparison.Ordinal);
        Assert.True(end > start, "The detail sidebar did not close.");
        return html[start..end];
    }

    private static string ExtractSearchDialog(string html)
    {
        var start = html.IndexOf("data-testid=\"search-dialog\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "Missing the search dialog.");
        return html[start..];
    }

    private static string RowTag(string html, Guid taskId)
    {
        var marker = $"data-task-id=\"{taskId}\"";
        var index = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(index >= 0, $"Missing the row for task {taskId}.");
        var start = html.LastIndexOf("<div data-testid=\"task-row\"", index, StringComparison.Ordinal);
        Assert.True(start >= 0, $"The row for task {taskId} has no task-row wrapper.");
        var end = html.IndexOf('>', start);
        return html[start..end];
    }

    private static string TagForTestId(string html, string testId) =>
        TagContaining(html, $"data-testid=\"{testId}\"");

    private static string TagContaining(string html, string marker)
    {
        var index = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(index >= 0, $"Missing {marker}.");
        var start = html.LastIndexOf('<', index);
        var end = html.IndexOf('>', index);
        Assert.True(start >= 0 && end > index, $"The tag containing {marker} did not close.");
        return html[start..end];
    }

    private static void AssertBoardOrder(string html, params string[] titles)
    {
        var board = ExtractBoard(html);
        var positions = titles
            .Select(title =>
            {
                var position = board.IndexOf(title, StringComparison.Ordinal);
                Assert.True(position >= 0, $"The board did not render \"{title}\". Board: {WebUtility.HtmlDecode(board)}");
                return position;
            })
            .ToArray();

        for (var index = 1; index < positions.Length; index++)
        {
            Assert.True(
                positions[index - 1] < positions[index],
                $"Expected the board order {string.Join(" → ", titles)}; \"{titles[index - 1]}\" was not before \"{titles[index]}\".");
        }
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private sealed record TaskSeed(
        string Title,
        string Role,
        WorkItemStatus Status,
        int Priority,
        DateTimeOffset CreatedAt,
        string? Description = null,
        string? Acceptance = null);

    private sealed record SeededBoard(Guid ProjectId, IReadOnlyDictionary<string, Guid> Ids)
    {
        public Guid Id(string title) => Ids[title];
    }

    private sealed class OfflineOpenCodeClient : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(false, null, "offline"));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>([]);

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            Task.FromException<OpenCodeSessionTranscript>(new OpenCodeSessionNotFoundException(sessionId));
    }

    private sealed class StubRunQueryService : IRunQueryService
    {
        public Task<RunDetail?> GetAsync(Guid runId, CancellationToken cancellationToken = default) =>
            Task.FromResult<RunDetail?>(null);
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("http://localhost/", "http://localhost/");

        protected override void NavigateToCore(string uri, bool forceLoad)
        {
        }
    }

    /// <summary>
    /// Renders the real <see cref="Home"/> over the PostgreSQL fixture and keeps the renderer,
    /// dispatcher and JS bridge available for a user-visible interaction.
    /// </summary>
    private sealed class BoardHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly RenderedComponent<Home> _home;
        private readonly ParameterView _parameters;

        private BoardHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            FakeJSRuntime js,
            RenderedComponent<Home> home,
            ParameterView parameters)
        {
            _provider = provider;
            _renderer = renderer;
            Js = js;
            _home = home;
            _parameters = parameters;
        }

        public Home Page => _home.Component;

        public FakeJSRuntime Js { get; }

        public string Html => _renderer.GetHtml(_home.ComponentId);

        public static async Task<BoardHost> StartAsync(
            Guid projectId,
            IDbContextFactory<AtriumDbContext> factory,
            IDashboardService dashboard,
            ITaskService tasks)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());

            var js = new FakeJSRuntime();
            services.AddSingleton<IJSRuntime>(js);
            services.AddSingleton<NavigationManager>(new TestNavigationManager());

            HomeLiveRenderingTests.AddBoardServices(services);

            // The board reads and writes the real PostgreSQL fixture, not a fake snapshot.
            services.AddSingleton(factory);
            services.AddSingleton(dashboard);
            services.AddSingleton(tasks);
            services.AddSingleton<IRunQueryService>(new StubRunQueryService());
            services.AddSingleton<ITaskIntakeService>(new StubTaskIntakeService());
            services.AddRazorComponents();

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["RefreshInterval"] = TimeSpan.Zero,
                ["ProjectId"] = projectId
            });

            var home = await renderer.RenderAsync<Home>(parameters);
            return new BoardHost(provider, renderer, js, home, parameters);
        }

        public async Task InvokeAsync(Func<Task> action)
        {
            Task nextRender = Task.CompletedTask;

            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                await action();
                nextRender = _renderer.NextRenderAsync();
                await Page.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task ClickAsync(string testId)
        {
            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                await _renderer.ClickAsync(_home.ComponentId, testId);
                await Task.Yield();
            });
        }

        public Task WaitForAsync(Func<bool> condition, string description) =>
            BoundedWait.UntilAsync(() => _renderer.Dispatcher.InvokeAsync(condition), description);

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }
}
