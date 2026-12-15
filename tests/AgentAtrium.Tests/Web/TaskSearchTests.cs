using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Models;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The search model is pure: it ranks the snapshot the board already has, so these tests drive the
/// real matching, scope and relevance rules without a database or a browser.
/// </summary>
public sealed class TaskSearchTests
{
    private static readonly DateTimeOffset Created = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Search_MatchesCaseAndDiacriticsInsensitivelyAcrossEverySearchableField()
    {
        var byTitle = Task("Vrchní menu", createdAt: Created);
        var byDescription = Task("Header cleanup", description: "Opravit české znaky v navigaci");
        var byCriteria = Task("Endpoint", acceptance: "Verify the endpoint returns 200");
        var byRole = Task("Unassigned work", role: "Reviewer");
        var byAgent = Task("Assigned work", agent: "Nova");

        var goal = Task("Platební tok", status: WorkItemStatus.Backlog, childCount: 1, childDone: 0);
        var goalChild = Task(
            "Krok jedna",
            status: WorkItemStatus.Ready,
            parentId: goal.Id,
            parentTitle: "Platební tok");

        var tasks = new[] { byTitle, byDescription, byCriteria, byRole, byAgent, goal, goalChild };

        Assert.Contains(Search(tasks, "vrchni menu"), result => result.Task.Id == byTitle.Id);
        Assert.Contains(Search(tasks, "CESKE ZNAKY"), result => result.Task.Id == byDescription.Id);
        Assert.Contains(Search(tasks, "endpoint RETURNS"), result => result.Task.Id == byCriteria.Id);
        Assert.Contains(Search(tasks, "reviewer"), result => result.Task.Id == byRole.Id);
        Assert.Contains(Search(tasks, "NOVA"), result => result.Task.Id == byAgent.Id);
        Assert.Contains(Search(tasks, "platebni tok"), result => result.Task.Id == goalChild.Id);
    }

    [Fact]
    public void Search_RequiresEveryTermAcrossFields()
    {
        var task = Task(
            "Refresh the board",
            description: "The live snapshot is re-read on the interval",
            acceptance: "The paused banner is honest");

        var tasks = new[] { task };

        Assert.Single(Search(tasks, "refresh snapshot"));
        Assert.Single(Search(tasks, "paused board"));
        Assert.Empty(Search(tasks, "refresh database"));
        Assert.Empty(Search(tasks, "snapshot criteria-missing"));
    }

    [Fact]
    public void Search_RanksTitlePrefixThenTitleContainsThenOtherFields()
    {
        var prefix = Task("Menu header", priority: 3, createdAt: Created.AddMinutes(-5));
        var contains = Task("Unify the menu", priority: 1, createdAt: Created.AddMinutes(-4));
        var other = Task("Header layout", description: "A menu lives here", priority: 1);

        var results = Search([contains, other, prefix], "menu");

        Assert.Equal(
            [prefix.Id, contains.Id, other.Id],
            results.Select(result => result.Task.Id).ToArray());
        Assert.Equal(
            [TaskSearchMatch.TitlePrefix, TaskSearchMatch.Title, TaskSearchMatch.Other],
            results.Select(result => result.Match).ToArray());
    }

    [Fact]
    public void Search_TieBreaksByPriorityThenCreatedAtThenId()
    {
        var highPriority = Task("Menu alpha", priority: 1, createdAt: Created.AddMinutes(-30));
        var lowPriority = Task("Menu beta", priority: 2, createdAt: Created.AddMinutes(-60));
        var olderSamePriority = Task("Menu gamma", priority: 1, createdAt: Created.AddMinutes(-45));

        var results = Search([lowPriority, highPriority, olderSamePriority], "menu");

        // Every title is a prefix hit, so priority decides first and the older task wins inside a
        // priority, independent of insertion order.
        Assert.Equal(
            [olderSamePriority.Id, highPriority.Id, lowPriority.Id],
            results.Select(result => result.Task.Id).ToArray());
    }

    [Fact]
    public void Search_OnlyReturnsTheOpenWorkSetIncludingGoalChildrenAndBlockedAndNeverDoneOrCancelled()
    {
        var active = Task("Shared active work", priority: 1);
        var blocked = Task("Shared blocked work", status: WorkItemStatus.Blocked, priority: 4);
        var done = Task("Shared done work", status: WorkItemStatus.Done);
        var cancelled = Task("Shared cancelled work", status: WorkItemStatus.Cancelled);
        var goal = Task("Shared goal", status: WorkItemStatus.Backlog, priority: 2, childCount: 2, childDone: 0);
        var activeChild = Task(
            "Shared step",
            status: WorkItemStatus.Ready,
            priority: 3,
            parentId: goal.Id,
            parentTitle: "Shared goal");
        var doneChild = Task(
            "Shared finished step",
            status: WorkItemStatus.Done,
            parentId: goal.Id,
            parentTitle: "Shared goal");
        var doneGoal = Task("Shared done goal", status: WorkItemStatus.Done, childCount: 1, childDone: 1);
        var doneGoalChild = Task(
            "Shared old step",
            status: WorkItemStatus.Ready,
            parentId: doneGoal.Id,
            parentTitle: "Shared done goal");

        var tasks = new[]
        {
            active,
            blocked,
            done,
            cancelled,
            goal,
            activeChild,
            doneChild,
            doneGoal,
            doneGoalChild
        };

        var results = Search(tasks, "shared");

        Assert.Equal(
            [active.Id, goal.Id, activeChild.Id, blocked.Id],
            results.Select(result => result.Task.Id).ToArray());
        Assert.Contains(results, result => result.Task.Status == WorkItemStatus.Blocked);
        Assert.DoesNotContain(results, result => result.Task.Status == WorkItemStatus.Done);
        Assert.DoesNotContain(results, result => result.Task.Status == WorkItemStatus.Cancelled);
        Assert.DoesNotContain(results, result => result.Task.Id == doneGoalChild.Id);
    }

    [Fact]
    public void Search_WithoutAQueryReturnsNoSuggestions()
    {
        var tasks = new[] { Task("Any task") };

        Assert.Empty(TaskSearch.Search(tasks, null));
        Assert.Empty(TaskSearch.Search(tasks, string.Empty));
        Assert.Empty(TaskSearch.Search(tasks, "   "));
    }

    [Fact]
    public void Highlight_MarksEveryTermAndKeepsTheOriginalText()
    {
        const string text = "Vrchní MENU a menu";
        var segments = TaskSearch.Highlight(text, "vrchni menu");

        Assert.Equal(text, string.Concat(segments.Select(segment => segment.Text)));
        Assert.Equal(
            ["Vrchní", "MENU", "menu"],
            segments.Where(segment => segment.Highlighted).Select(segment => segment.Text).ToArray());
        Assert.Contains(segments, segment => segment is { Text: " a ", Highlighted: false });
    }

    [Fact]
    public void Highlight_MatchesDiacriticsAndReturnsOnePlainSegmentWithoutAQuery()
    {
        var highlighted = TaskSearch.Highlight("český znak", "cesky");
        Assert.Equal("český", Assert.Single(highlighted, segment => segment.Highlighted).Text);

        var plain = Assert.Single(TaskSearch.Highlight("No query here", null));
        Assert.Equal("No query here", plain.Text);
        Assert.False(plain.Highlighted);

        Assert.Empty(TaskSearch.Highlight(null, "query"));
    }

    [Fact]
    public void ActiveTasks_MatchesTheOpenWorkSetAndKeepsGoalChildrenVisible()
    {
        var active = Task("Active");
        var blocked = Task("Failed row", status: WorkItemStatus.Blocked);
        var done = Task("Done", status: WorkItemStatus.Done);
        var cancelled = Task("Cancelled", status: WorkItemStatus.Cancelled);
        var goal = Task("Goal", status: WorkItemStatus.Backlog, childCount: 1, childDone: 0);
        var child = Task("Step", parentId: goal.Id, parentTitle: "Goal");
        var doneGoal = Task("Done goal", status: WorkItemStatus.Done, childCount: 1, childDone: 1);
        var doneGoalChild = Task("Done goal step", status: WorkItemStatus.Ready, parentId: doneGoal.Id);

        var activeTasks = TaskSearch.ActiveTasks(
            [active, blocked, done, cancelled, goal, child, doneGoal, doneGoalChild]);

        Assert.Equal(
            [active.Id, blocked.Id, goal.Id, child.Id],
            activeTasks.Select(task => task.Id).ToArray());
    }

    private static IReadOnlyList<TaskSearchResult> Search(IEnumerable<TaskCard> tasks, string query) =>
        TaskSearch.Search(tasks, query);

    private static TaskCard Task(
        string title,
        string role = "Programmer",
        WorkItemStatus status = WorkItemStatus.Ready,
        int priority = 2,
        string? agent = null,
        string? description = null,
        string? acceptance = null,
        DateTimeOffset? createdAt = null,
        Guid? parentId = null,
        string? parentTitle = null,
        int childCount = 0,
        int childDone = 0) => new(
            Id: Guid.NewGuid(),
            Title: title,
            Role: role,
            Status: status,
            Priority: priority,
            AgentName: agent,
            AgentInitials: null,
            AgentColor: null,
            StartedAt: null,
            Description: description,
            CreatedAt: createdAt ?? Created,
            LatestRun: null,
            ParentTaskId: parentId,
            ParentTitle: parentTitle,
            ChildTaskCount: childCount,
            ChildTasksDone: childDone,
            ChildTasksRunning: 0,
            AcceptanceCriteria: acceptance);
}
