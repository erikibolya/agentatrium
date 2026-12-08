#pragma warning disable BL0006 // Test-only renderer walks the render tree directly.
using System.Text.RegularExpressions;
using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Models;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Independent regression tests for the delivered approval desk. These tests deliberately use only
/// the component and snapshot APIs that existed before the approval desk landed, so they compile
/// against the pre-change code and fail on the missing rendered approval row/count. That makes them
/// the reproduction fence for the approval-desk delivery, not a restatement of its helpers.
/// </summary>
public sealed class ApprovalDeskRegressionTests
{
    [Theory]
    [InlineData(0, "No tasks in review.")]
    [InlineData(3, "3 in review")]
    public async Task RenderedOffice_ShowsTheApprovalDeskWithOnlyThePersistedReviewCount(
        int reviewCount,
        string expectedCopy)
    {
        var tasks = TasksWithReviewCount(reviewCount);
        var snapshot = OfficeTestSupport.CreateSnapshot(tasks: tasks);

        await using var host = await OfficeVerificationHost.StartAsync(
            snapshot,
            "live",
            OfficeTestSupport.Now);
        await host.WaitForInitAsync();

        var approval = ApprovalRow(host.Html);
        Assert.Equal(reviewCount.ToString(), AttributeValue(approval, "data-count"));
        Assert.Equal("live", AttributeValue(approval, "data-approval-live"));
        Assert.Equal("false", AttributeValue(approval, "data-paused"));
        Assert.Equal(expectedCopy, SpanText(approval, "data-approval-copy"));
        Assert.Contains(expectedCopy, host.Html, StringComparison.Ordinal);

        var approvalPayload = host.InitPayload().GetProperty("approval");
        Assert.Equal(reviewCount, approvalPayload.GetProperty("count").GetInt32());
        Assert.Equal(expectedCopy, approvalPayload.GetProperty("copy").GetString());
        Assert.Equal(reviewCount, snapshot.Tasks.Count(task => task.Status == WorkItemStatus.Review));
    }

    [Fact]
    public async Task PausedRefresh_KeepsTheLastGoodReviewCountAndNeverClaimsLive()
    {
        var tasks = TasksWithReviewCount(3);
        var snapshot = OfficeTestSupport.CreateSnapshot(tasks: tasks);
        var at = OfficeTestSupport.Now;

        await using var host = await OfficeVerificationHost.StartAsync(snapshot, "live", at);
        await host.WaitForInitAsync();

        await host.UpdateAsync(snapshot, "paused", at);
        await host.WaitForUpdateAsync();

        var approvalPayload = host.UpdatePayload().GetProperty("approval");
        Assert.Equal(3, approvalPayload.GetProperty("count").GetInt32());
        Assert.True(approvalPayload.GetProperty("paused").GetBoolean());
        Assert.Equal("paused", approvalPayload.GetProperty("liveState").GetString());
        Assert.StartsWith(
            "Paused — 3 in review from the last good snapshot at ",
            approvalPayload.GetProperty("copy").GetString(),
            StringComparison.Ordinal);

        var approval = ApprovalRow(host.Html);
        Assert.Equal("3", AttributeValue(approval, "data-count"));
        Assert.Equal("paused", AttributeValue(approval, "data-approval-live"));
        Assert.Equal("true", AttributeValue(approval, "data-paused"));
        Assert.Contains(
            "Paused — 3 in review from the last good snapshot at ",
            SpanText(approval, "data-approval-copy"),
            StringComparison.Ordinal);

        Assert.Contains("data-live=\"paused\"", host.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-live=\"live\"", host.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SixSeededDesks_RenderInTheDocumentedSeatOrderWithTheMeetingRoomAndApprovalDesk()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();

        await using var host = await OfficeVerificationHost.StartAsync(
            snapshot,
            "live",
            OfficeTestSupport.Now);
        await host.WaitForInitAsync();

        var rows = DeskRows(host.Html);
        Assert.Equal(6, rows.Count);

        var expected = snapshot.Agents
            .OrderBy(agent => agent.DeskIndex)
            .ThenBy(agent => agent.Id)
            .ToList();

        for (var index = 0; index < expected.Count; index++)
        {
            var row = rows[index];
            var agent = expected[index];

            Assert.Equal(index.ToString(), AttributeValue(row, "data-seat"));
            Assert.Equal((index / 4).ToString(), AttributeValue(row, "data-row"));
            Assert.Equal((index % 4).ToString(), AttributeValue(row, "data-column"));
            Assert.Equal(agent.DeskIndex.ToString(), AttributeValue(row, "data-desk-index"));
            Assert.Equal(agent.Id.ToString(), AttributeValue(row, "data-agent-id"));
            Assert.Equal(agent.Name, SpanText(row, "data-desk-name"));
            Assert.Equal(agent.Role, SpanText(row, "data-desk-role"));
            Assert.Equal($"Desk {agent.DeskIndex + 1}", SpanText(row, "data-desk-tag"));
        }

        Assert.Equal(1, CountOccurrences(host.Html, "data-testid=\"office-approval-desk\""));
        Assert.Contains(
            "Meeting room — decoration only. AgentAtrium does not schedule or record meetings.",
            host.Html,
            StringComparison.Ordinal);
        Assert.Contains(
            "Rooms are decoration. Coordination happens in tasks and review.",
            host.Html,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApprovalDesk_DoesNotInventMeetingOrApprovalStateOrDecisions()
    {
        var snapshot = OfficeTestSupport.CreateSnapshot();

        await using var host = await OfficeVerificationHost.StartAsync(
            snapshot,
            "live",
            OfficeTestSupport.Now);
        await host.WaitForInitAsync();

        var approval = ApprovalRow(host.Html);
        Assert.DoesNotContain("data-agent-id=", approval, StringComparison.Ordinal);
        Assert.DoesNotContain("data-state=", approval, StringComparison.Ordinal);
        Assert.DoesNotContain("data-pose=", approval, StringComparison.Ordinal);
        Assert.DoesNotContain("data-desk-index=", approval, StringComparison.Ordinal);
        Assert.DoesNotContain("data-desk-select", approval, StringComparison.Ordinal);
        Assert.DoesNotContain("Approve", approval, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Reject", approval, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Join", approval, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Schedule", approval, StringComparison.OrdinalIgnoreCase);

        var meeting = MeetingParagraph(host.Html);
        Assert.DoesNotContain("No meetings today", meeting, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("0 meetings", meeting, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Next meeting", meeting, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Attendees", meeting, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Meeting history", meeting, StringComparison.OrdinalIgnoreCase);

        var payload = host.InitPayload();
        var meetingPayload = payload.GetProperty("meeting");
        Assert.Equal("MEETING", meetingPayload.GetProperty("label").GetString());
        Assert.True(meetingPayload.GetProperty("decoration").GetBoolean());

        var approvalPayload = payload.GetProperty("approval");
        Assert.False(approvalPayload.TryGetProperty("state", out _));
        Assert.False(approvalPayload.TryGetProperty("meeting", out _));
        Assert.False(approvalPayload.TryGetProperty("attendees", out _));

        foreach (var agent in payload.GetProperty("agents").EnumerateArray())
        {
            Assert.False(
                string.Equals(
                    "Meeting",
                    agent.GetProperty("state").GetString(),
                    StringComparison.OrdinalIgnoreCase),
                "An agent state must never be invented as a meeting.");
        }

        foreach (var desk in payload.GetProperty("desks").EnumerateArray())
        {
            Assert.False(
                string.Equals(
                    "Meeting",
                    desk.GetProperty("state").GetString(),
                    StringComparison.OrdinalIgnoreCase),
                "A desk state must never be invented as a meeting.");
        }

        Assert.DoesNotContain("data-state=\"meeting\"", host.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-kind=\"meeting\"", host.Html, StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<TaskCard> TasksWithReviewCount(int reviewCount)
    {
        Assert.InRange(reviewCount, 0, 5);

        var statuses = new[]
        {
            WorkItemStatus.Running,
            WorkItemStatus.Ready,
            WorkItemStatus.Done,
            WorkItemStatus.Blocked,
            WorkItemStatus.Backlog
        };
        var tasks = OfficeTestSupport.CreateTasks()
            .Select((task, index) => task with
            {
                Status = index < reviewCount ? WorkItemStatus.Review : statuses[index % statuses.Length]
            })
            .ToList();

        for (var index = tasks.Count; index < reviewCount; index++)
        {
            tasks.Add(OfficeTestSupport.CreateTasks()[0] with
            {
                Status = WorkItemStatus.Review,
                Title = $"Extra review task {index + 1}"
            });
        }

        Assert.Equal(reviewCount, tasks.Count(task => task.Status == WorkItemStatus.Review));
        return tasks;
    }

    private static IReadOnlyList<string> DeskRows(string html) =>
        Regex.Matches(
                html,
                "<li data-testid=\"office-desk\"[^>]*>.*?</li>",
                RegexOptions.Singleline)
            .Select(match => match.Value)
            .ToList();

    private static string ApprovalRow(string html)
    {
        var match = Regex.Match(
            html,
            "<li data-testid=\"office-approval-desk\"[^>]*>.*?</li>",
            RegexOptions.Singleline);
        Assert.True(match.Success, "The rendered office must contain one approval desk row.");
        return match.Value;
    }

    private static string MeetingParagraph(string html)
    {
        var match = Regex.Match(
            html,
            "<p data-testid=\"office-meeting-decoration\"[^>]*>.*?</p>",
            RegexOptions.Singleline);
        Assert.True(match.Success, "The rendered office must contain the meeting decoration copy.");
        return match.Value;
    }

    private static string AttributeValue(string tag, string attribute)
    {
        var match = Regex.Match(
            tag,
            $"{Regex.Escape(attribute)}=\"([^\"]*)\"",
            RegexOptions.Singleline);
        Assert.True(match.Success, $"Expected {attribute} in the rendered element: {tag}");
        return match.Groups[1].Value;
    }

    private static string SpanText(string row, string attribute)
    {
        var match = Regex.Match(
            row,
            $"<span {Regex.Escape(attribute)}[^>]*>(.*?)</span>",
            RegexOptions.Singleline);
        Assert.True(match.Success, $"Expected a {attribute} span in the rendered row: {row}");
        return match.Groups[1].Value;
    }

    private static int CountOccurrences(string value, string token)
    {
        var count = 0;
        var index = 0;
        while ((index = value.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += token.Length;
        }

        return count;
    }
}
