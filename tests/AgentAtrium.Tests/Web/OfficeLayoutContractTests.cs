#pragma warning disable BL0006 // Test-only renderer walks the render tree directly.
using System.Globalization;
using System.Text.RegularExpressions;
using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Components.Office;
using AgentAtrium.Web.Models;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Independent contract tests for docs/OFFICE_LAYOUT.md. They read the rendered DOM and the canvas
/// payload rather than the implementation's private state, and they cross-check the documented
/// coordinates against the geometry module and the rendered seat/row/column values.
/// </summary>
public sealed class OfficeLayoutContractTests
{
    /// <summary>The six origins in docs/OFFICE_LAYOUT.md section 1.2.</summary>
    private static readonly (double X, double Y)[] DocumentedSixSlotOrigins =
    [
        (52.5, 430),
        (397.5, 430),
        (742.5, 430),
        (1087.5, 430),
        (52.5, 540),
        (397.5, 540)
    ];

    [Fact]
    public async Task SixSeededDesks_MatchTheDocumentedSlotRectangles()
    {
        var geometry = ReadRepoFile("web/src/office-geometry.ts");
        var designWidth = GeometryConstant(geometry, "DESIGN_WIDTH");
        var deskWidth = GeometryConstant(geometry, "DESK_WIDTH");
        var deskHeight = GeometryConstant(geometry, "DESK_HEIGHT");
        var deskGap = GeometryConstant(geometry, "DESK_GAP");
        var rowStep = GeometryConstant(geometry, "DESK_ROW_STEP");
        var deskTop = GeometryConstant(geometry, "DESK_TOP");
        var columns = (int)GeometryConstant(geometry, "DESK_COLUMNS");

        Assert.Equal(1440d, designWidth);
        Assert.Equal(300d, deskWidth);
        Assert.Equal(108d, deskHeight);
        Assert.Equal(45d, deskGap);
        Assert.Equal(110d, rowStep);
        Assert.Equal(430d, deskTop);
        Assert.Equal(4, columns);

        var totalWidth = columns * deskWidth + (columns - 1) * deskGap;
        var x0 = (designWidth - totalWidth) / 2;
        Assert.Equal(1335d, totalWidth);
        Assert.Equal(52.5d, x0);

        var computed = Enumerable.Range(0, 6)
            .Select(seat => (
                X: x0 + (seat % columns) * (deskWidth + deskGap),
                Y: deskTop + (seat / columns) * rowStep))
            .ToArray();
        Assert.Equal(DocumentedSixSlotOrigins, computed);

        var snapshot = OfficeTestSupport.CreateSnapshot();
        await using var host = await OfficeVerificationHost.StartAsync(
            snapshot,
            "live",
            OfficeTestSupport.Now);
        await host.WaitForInitAsync();

        var rows = DeskRows(host.Html);
        Assert.Equal(6, rows.Count);

        for (var seat = 0; seat < rows.Count; seat++)
        {
            Assert.Equal(seat.ToString(), AttributeValue(rows[seat], "data-seat"));
            Assert.Equal((seat / columns).ToString(), AttributeValue(rows[seat], "data-row"));
            Assert.Equal((seat % columns).ToString(), AttributeValue(rows[seat], "data-column"));
        }

        Assert.Contains("data-testid=\"office-approval-desk\"", host.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("OPEN DESK", host.Html, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(6, 5, 1)]
    [InlineData(7, 6, 1)]
    [InlineData(8, 7, 1)]
    [InlineData(12, 11, 2)]
    public async Task AdditionalAgents_FillOnlyTheNextGeneratedSlot(
        int agentCount,
        int lastSeat,
        int lastRow)
    {
        var agents = OrderedAgents(agentCount);
        var snapshot = OfficeTestSupport.CreateSnapshot(agents: agents, tasks: []);

        await using var host = await OfficeVerificationHost.StartAsync(
            snapshot,
            "live",
            OfficeTestSupport.Now);
        await host.WaitForInitAsync();

        var rows = DeskRows(host.Html);
        Assert.Equal(agentCount, rows.Count);
        Assert.Equal(lastSeat, int.Parse(AttributeValue(rows[^1], "data-seat"), CultureInfo.InvariantCulture));
        Assert.Equal(lastRow, int.Parse(AttributeValue(rows[^1], "data-row"), CultureInfo.InvariantCulture));
        Assert.Equal(
            (lastSeat % OfficeFloor.DeskColumns).ToString(),
            AttributeValue(rows[^1], "data-column"));

        var payload = host.InitPayload();
        Assert.Equal(agentCount, payload.GetProperty("desks").GetArrayLength());
        Assert.Equal(agentCount, payload.GetProperty("agents").GetArrayLength());
        Assert.DoesNotContain("OPEN DESK", host.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, CountOccurrences(host.Html, "data-testid=\"office-approval-desk\""));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ZeroAndOneAgent_RenderOnlyThatManyDesksNextToTheMeetingRoomAndApprovalDesk(int agentCount)
    {
        var agents = OrderedAgents(agentCount);
        var snapshot = OfficeTestSupport.CreateSnapshot(agents: agents, tasks: []);

        await using var host = await OfficeVerificationHost.StartAsync(
            snapshot,
            "live",
            OfficeTestSupport.Now);
        await host.WaitForInitAsync();

        var rows = DeskRows(host.Html);
        Assert.Equal(agentCount, rows.Count);

        if (agentCount == 1)
        {
            Assert.Equal("0", AttributeValue(rows[0], "data-seat"));
            Assert.Equal("0", AttributeValue(rows[0], "data-row"));
            Assert.Equal("0", AttributeValue(rows[0], "data-column"));
        }

        var payload = host.InitPayload();
        Assert.Equal(agentCount, payload.GetProperty("desks").GetArrayLength());
        Assert.Equal(agentCount, payload.GetProperty("agents").GetArrayLength());
        Assert.Equal("meeting", payload.GetProperty("meeting").GetProperty("id").GetString());
        Assert.True(payload.GetProperty("meeting").GetProperty("decoration").GetBoolean());
        Assert.DoesNotContain("OPEN DESK", host.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, CountOccurrences(host.Html, "data-testid=\"office-approval-desk\""));
    }

    [Theory]
    [InlineData(6)]
    [InlineData(12)]
    public async Task ApprovalDesk_IsNotAnAgentDeskAndDoesNotChangeTheDeskInvariant(int agentCount)
    {
        var agents = OrderedAgents(agentCount);
        var tasks = TasksWithReviewCount(0);
        var snapshot = OfficeTestSupport.CreateSnapshot(agents: agents, tasks: tasks);

        var desks = OfficeFloor.BuildDesks(agents);
        Assert.Equal(agentCount, desks.Count);
        Assert.DoesNotContain(desks, desk => desk.AgentId == Guid.Empty);
        Assert.DoesNotContain(desks, desk => desk.Name == OfficeFloor.MeetingRoom.Label);

        var approval = OfficeFloor.BuildApprovalDesk(snapshot, "live", OfficeTestSupport.Now);
        Assert.Equal("approval", approval.Id);
        Assert.Equal(0, approval.Count);
        Assert.Equal("No tasks in review.", approval.Copy);
        Assert.DoesNotContain(desks, desk => desk.AgentId.ToString() == approval.Id);

        await using var host = await OfficeVerificationHost.StartAsync(
            snapshot,
            "live",
            OfficeTestSupport.Now);
        await host.WaitForInitAsync();

        var approvalRow = ApprovalRow(host.Html);
        Assert.Equal("approval", AttributeValue(approvalRow, "data-kind"));
        Assert.Equal("0", AttributeValue(approvalRow, "data-count"));
        Assert.DoesNotContain("data-agent-id=", approvalRow, StringComparison.Ordinal);
        Assert.DoesNotContain("data-desk-index=", approvalRow, StringComparison.Ordinal);
        Assert.DoesNotContain("data-state=", approvalRow, StringComparison.Ordinal);
        Assert.DoesNotContain("data-pose=", approvalRow, StringComparison.Ordinal);
        Assert.DoesNotContain("data-testid=\"office-desk\"", approvalRow, StringComparison.Ordinal);

        Assert.Equal(agentCount, DeskRows(host.Html).Count);
        Assert.Equal(1, CountOccurrences(host.Html, "data-testid=\"office-approval-desk\""));
        Assert.Equal(
            agentCount,
            host.InitPayload().GetProperty("desks").GetArrayLength());
    }

    [Theory]
    [InlineData(0, "No tasks in review.")]
    [InlineData(3, "3 in review")]
    public async Task ApprovalDesk_CountsOnlyPersistedReviewTasks_AtZeroAndThree(
        int reviewCount,
        string expectedCopy)
    {
        var agents = OrderedAgents(6, AgentState.WaitingForApproval);
        var tasks = TasksWithReviewCount(reviewCount);
        var snapshot = OfficeTestSupport.CreateSnapshot(agents: agents, tasks: tasks);

        // WaitingForApproval is an agent state, never a review count.
        Assert.Equal(6, agents.Count(agent => agent.State == AgentState.WaitingForApproval));
        Assert.Equal(reviewCount, OfficeFloor.ReviewCount(tasks));
        Assert.Equal(reviewCount, snapshot.Tasks.Count(task => task.Status == WorkItemStatus.Review));

        var approval = OfficeFloor.BuildApprovalDesk(snapshot, "live", OfficeTestSupport.Now);
        Assert.Equal(reviewCount, approval.Count);
        Assert.Equal(expectedCopy, approval.Copy);

        await using var host = await OfficeVerificationHost.StartAsync(
            snapshot,
            "live",
            OfficeTestSupport.Now);
        await host.WaitForInitAsync();

        var approvalRow = ApprovalRow(host.Html);
        Assert.Equal(reviewCount.ToString(), AttributeValue(approvalRow, "data-count"));
        Assert.Equal(expectedCopy, SpanText(approvalRow, "data-approval-copy"));

        var approvalPayload = host.InitPayload().GetProperty("approval");
        Assert.Equal(reviewCount, approvalPayload.GetProperty("count").GetInt32());
        Assert.Equal(expectedCopy, approvalPayload.GetProperty("copy").GetString());
        Assert.Equal("live", approvalPayload.GetProperty("liveState").GetString());
        Assert.False(approvalPayload.GetProperty("paused").GetBoolean());
    }

    [Fact]
    public async Task ApprovalDesk_PausedSnapshot_KeepsTheLastGoodCountWithoutALiveClaim()
    {
        var tasks = TasksWithReviewCount(3);
        var snapshot = OfficeTestSupport.CreateSnapshot(tasks: tasks);
        var at = OfficeTestSupport.Now;

        var paused = OfficeFloor.BuildApprovalDesk(snapshot, "paused", at);
        Assert.Equal(3, paused.Count);
        Assert.True(paused.IsPaused);
        Assert.StartsWith(
            "Paused — 3 in review from the last good snapshot at ",
            paused.Copy,
            StringComparison.Ordinal);

        await using var host = await OfficeVerificationHost.StartAsync(snapshot, "live", at);
        await host.WaitForInitAsync();
        await host.UpdateAsync(snapshot, "paused", at);
        await host.WaitForUpdateAsync();

        var approval = ApprovalRow(host.Html);
        Assert.Equal("3", AttributeValue(approval, "data-count"));
        Assert.Equal("paused", AttributeValue(approval, "data-approval-live"));
        Assert.Equal("true", AttributeValue(approval, "data-paused"));
        Assert.StartsWith(
            "Paused — 3 in review from the last good snapshot at ",
            SpanText(approval, "data-approval-copy"),
            StringComparison.Ordinal);
        Assert.Contains("data-live=\"paused\"", host.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-live=\"live\"", host.Html, StringComparison.Ordinal);
    }

    /// <summary>
    /// The seven documented rows of docs/OFFICE_LAYOUT.md section 4.2, hard-coded here so a wrong
    /// colour, shape, label or glyph in the delivery cannot pass by comparing a helper to itself.
    /// </summary>
    private static readonly DocumentedRing[] DocumentedRings =
    [
        new(AgentState.Offline, "#64748b", "OFFLINE", "-", "offline",
            ["dashed", "2 px", "55%"]),
        new(AgentState.Idle, "#94a3b8", "IDLE", "z", "idle",
            ["solid 2 px ring at 40%"]),
        new(AgentState.Thinking, "#a78bfa", "THINKING", "?", "thinking",
            ["solid 2 px ring at 85%", "three staggered dots"]),
        new(AgentState.Working, "#b8f36b", "WORKING", ">", "working",
            ["solid 2 px ring at 90%"]),
        new(AgentState.WaitingForApproval, "#fbbf24", "NEEDS YOU", "!", "waiting",
            ["2 px ring", "1 px inner", "2 s pulse"]),
        new(AgentState.Error, "#f87171", "ERROR", "x", "error",
            ["1 px outer at 50%", "2 px inner", "300 ms flash"]),
        new(AgentState.Done, "#34d399", "DONE", "+", "done",
            ["solid 2 px ring", "400 ms check"])
    ];

    [Fact]
    public async Task EveryAgentState_RendersItsDocumentedLabelPoseAndRing()
    {
        var states = Enum.GetValues<AgentState>();
        Assert.Equal(DocumentedRings.Select(ring => ring.State), states);
        var agents = states
            .Select((state, index) => OfficeTestSupport.CreateAgents(states.Length, AgentState.Working)[index] with
            {
                DeskIndex = index,
                State = state,
                CurrentTask = state == AgentState.Idle ? null : $"Persisted task {index + 1}"
            })
            .ToList();
        var snapshot = OfficeTestSupport.CreateSnapshot(agents: agents, tasks: []);

        await using var host = await OfficeVerificationHost.StartAsync(
            snapshot,
            "live",
            OfficeTestSupport.Now);
        await host.WaitForInitAsync();

        var rows = DeskRows(host.Html);
        Assert.Equal(states.Length, rows.Count);

        var labels = new HashSet<string>(StringComparer.Ordinal);
        var glyphs = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < states.Length; index++)
        {
            var state = states[index];
            var documented = DocumentedRings[index];
            var row = rows[index];

            Assert.Equal(state.ToString(), AttributeValue(row, "data-state"));
            Assert.Equal(documented.Pose, AttributeValue(row, "data-pose"));
            Assert.Equal(documented.Label, SpanText(row, "data-desk-state").ToUpperInvariant());
            Assert.True(labels.Add(documented.Label), $"the {state} chip label must be unique");
            Assert.True(glyphs.Add(documented.Glyph), $"the {state} glyph must be unique");

            var legend = RingLegendRow(host.Html, state.ToString());
            Assert.Equal(documented.Glyph, AttributeValue(legend, "data-ring-glyph"));
            Assert.Contains($"border-color:{documented.Color}", legend, StringComparison.Ordinal);
            Assert.Contains($">{documented.Label}<", legend.ToUpperInvariant(), StringComparison.Ordinal);
            foreach (var fragment in documented.RingFragments)
            {
                Assert.Contains(fragment, legend, StringComparison.Ordinal);
            }
        }

        Assert.Equal(states.Length, labels.Count);
        Assert.Equal(states.Length, glyphs.Count);

        var selection = RingLegendRow(host.Html, "selection");
        Assert.Contains("Selected", selection, StringComparison.Ordinal);
        Assert.Contains("#b8f36b", selection, StringComparison.Ordinal);
        Assert.Contains("*", selection, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MeetingRoom_IsDecorationWithTheExactCopyAndNoMeetingOrApprovalState()
    {
        Assert.Equal("meeting", OfficeFloor.MeetingRoom.Id);
        Assert.Equal("MEETING", OfficeFloor.MeetingRoom.Label);
        Assert.True(OfficeFloor.MeetingRoom.Decoration);
        Assert.Contains(
            "Meeting room — decoration only. AgentAtrium does not schedule or record meetings.",
            OfficeFloor.MeetingRoom.Note,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            Enum.GetNames<AgentState>(),
            name => string.Equals(name, "Meeting", StringComparison.OrdinalIgnoreCase));

        var snapshot = OfficeTestSupport.CreateSnapshot();
        await using var host = await OfficeVerificationHost.StartAsync(
            snapshot,
            "live",
            OfficeTestSupport.Now);
        await host.WaitForInitAsync();

        Assert.Contains(
            "Meeting room — decoration only. AgentAtrium does not schedule or record meetings.",
            MeetingParagraph(host.Html),
            StringComparison.Ordinal);
        Assert.Contains(
            "Rooms are decoration. Coordination happens in tasks and review.",
            host.Html,
            StringComparison.Ordinal);

        Assert.DoesNotContain("data-kind=\"meeting\"", host.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-testid=\"office-meeting-button\"", host.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-state=\"meeting\"", host.Html, StringComparison.OrdinalIgnoreCase);

        var payload = host.InitPayload();
        var meeting = payload.GetProperty("meeting");
        Assert.True(meeting.GetProperty("decoration").GetBoolean());
        Assert.Equal("MEETING", meeting.GetProperty("label").GetString());
        Assert.False(meeting.TryGetProperty("count", out _));
        Assert.False(meeting.TryGetProperty("attendees", out _));
        Assert.False(meeting.TryGetProperty("active", out _));

        var desks = payload.GetProperty("desks").EnumerateArray().ToList();
        Assert.DoesNotContain(
            desks,
            desk => desk.GetProperty("agentId").GetString() == OfficeFloor.MeetingRoom.Id);
        Assert.DoesNotContain(
            desks,
            desk => desk.GetProperty("state").GetString() == "Meeting");
    }

    /// <summary>
    /// The renderer does not draw the room from the exported <c>MEETING_ROOM</c> constant; it places
    /// the furniture from its own literals. Pin both the documented field and the literals the
    /// canvas actually draws, so a moved room or a moved prop fails independently of the constant.
    /// </summary>
    [Fact]
    public void MeetingRoom_FieldAndDrawnFurniture_MatchTheDocumentedCoordinates()
    {
        var geometry = ReadRepoFile("web/src/office-geometry.ts");
        Assert.Contains(
            "export const MEETING_ROOM: Rect = { x: 1040, y: 128, width: 400, height: 292 };",
            geometry,
            StringComparison.Ordinal);

        var renderer = ReadRepoFile("web/src/office-pixel.ts");
        var documentedFurniture = new (string Name, int X, int Y)[]
        {
            ("whiteboard", 1140, 150),
            ("meeting-table", 1160, 290),
            ("plant", 1080, 290),
            ("plant", 1370, 240)
        };

        foreach (var (name, x, y) in documentedFurniture)
        {
            Assert.Contains(
                $"{{ name: \"{name}\", x: {x}, y: {y} }}",
                renderer,
                StringComparison.Ordinal);
            Assert.InRange(x, 1040, 1439);
            Assert.InRange(y, 128, 419);
        }

        Assert.Contains(
            "label(scene, \"MEETING · DECORATION\", 1262, 140, 9,",
            renderer,
            StringComparison.Ordinal);

        // The desk field starts at y 430, below the room's y 128..420 field.
        Assert.True(
            GeometryConstant(geometry, "DESK_TOP") >= 420,
            "the first desk row must stay below the meeting room");
    }

    private static IReadOnlyList<AgentCard> OrderedAgents(
        int count,
        AgentState state = AgentState.Working) =>
        OfficeTestSupport.CreateAgents(count, state)
            .Select((agent, index) => agent with { DeskIndex = index })
            .ToList();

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

    private static string RingLegendRow(string html, string ringState)
    {
        var match = Regex.Match(
            html,
            $"<li data-ring-state=\"{Regex.Escape(ringState)}\"[^>]*>.*?</li>",
            RegexOptions.Singleline);
        Assert.True(match.Success, $"The rendered ring legend must contain the {ringState} row.");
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

    private static double GeometryConstant(string source, string name)
    {
        var match = Regex.Match(
            source,
            $@"export const {Regex.Escape(name)} = (?<value>[0-9.]+);");
        Assert.True(match.Success, $"Expected the office geometry to declare {name}.");
        return double.Parse(match.Groups["value"].Value, CultureInfo.InvariantCulture);
    }

    private static string ReadRepoFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "AgentAtrium.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var path = Path.Combine(
            directory!.FullName,
            relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"Expected repository file {relativePath} at {path}.");
        return File.ReadAllText(path);
    }

    private sealed record DocumentedRing(
        AgentState State,
        string Color,
        string Label,
        string Glyph,
        string Pose,
        string[] RingFragments);
}
