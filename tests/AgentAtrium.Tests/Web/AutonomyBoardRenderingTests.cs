#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using AgentAtrium.Core.Autonomy;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Autonomy;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Acceptance coverage for the autonomous-development entry point, its dialog, the session banner
/// and the persisted report page. The dialog and banner are rendered through the real components
/// over the suite's PostgreSQL database; actions drive the rendered controls and then the tests
/// re-read the durable schedule, session, proposal, task and report rows.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class AutonomyBoardRenderingTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task OpenButton_ShowsEveryDialogFieldAndThePersistedHumanMode()
    {
        var graph = await SeedProjectAsync();

        await using var host = await DialogHost.StartAsync(Database, graph.Project.Id, graph.Project.Name);
        Assert.Contains("data-testid=\"autonomy-open\"", host.Html);
        Assert.DoesNotContain("data-testid=\"autonomy-dialog\"", host.Html);

        await host.ClickAsync("autonomy-open");

        Assert.Contains("data-testid=\"autonomy-dialog\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-project\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-start\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-end\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-cadence\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-timezone\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-budget\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-max-proposals\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-submit\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-review-mode\"", host.Html);
        Assert.Contains("data-review-mode=\"Human\"", host.Html);
        Assert.Contains(">One-off<", host.Html);
        Assert.Contains(">Every 30 minutes<", host.Html);
        Assert.Contains(">Every 60 minutes<", host.Html);
        Assert.Contains(">Daily<", host.Html);
        Assert.Contains(">Weekly<", host.Html);
        Assert.Contains(">Europe/Prague<", host.Html);
    }

    [Fact]
    public async Task Submit_WithMissingAndOutOfRangeFields_RendersTheAccessibleErrorSummary()
    {
        var graph = await SeedProjectAsync();
        await using var host = await DialogHost.StartAsync(Database, graph.Project.Id, graph.Project.Name);
        await host.ClickAsync("autonomy-open");

        // Type into the rendered controls, then submit through the real button. The timezone is a
        // closed select, so a forged/unknown value can only arrive through tampering; setting it
        // here proves the server-side validation still rejects it.
        await host.SetInputAsync("autonomy-start", string.Empty);
        await host.SetInputAsync("autonomy-end", string.Empty);
        await host.SetInputAsync("autonomy-cadence", string.Empty);
        await host.SetInputAsync("autonomy-budget", "-1");
        await host.SetInputAsync("autonomy-max-proposals", "11");
        host.Dialog.Component.TimeZoneId = "Nowhere/Nope";

        await host.ClickAsync("autonomy-submit");

        Assert.Contains("data-testid=\"autonomy-dialog-errors\"", host.Html);
        Assert.Contains("role=\"alert\"", host.Html);
        Assert.Contains("Enter a start time.", host.Html);
        Assert.Contains("Enter an end time.", host.Html);
        Assert.Contains("Choose a cadence.", host.Html);
        Assert.Contains("Unknown timezone", host.Html);
        Assert.Contains("Budget cap must be between", host.Html);
        Assert.Contains("Max proposals must be between 0 and 10.", host.Html);
        Assert.Equal(6, host.Dialog.Component.Errors.Count);
        Assert.Equal(0, await CountSchedulesAsync());
        Assert.Equal(0, await CountSessionsAsync());
    }

    [Fact]
    public async Task Submit_WithEndBeforeStart_RefusesAsAFieldError()
    {
        var graph = await SeedProjectAsync();
        await using var host = await DialogHost.StartAsync(Database, graph.Project.Id, graph.Project.Name);
        await host.ClickAsync("autonomy-open");

        await host.SetInputAsync("autonomy-start", Now.UtcDateTime.AddHours(1).ToString("yyyy-MM-ddTHH:mm"));
        await host.SetInputAsync("autonomy-end", Now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm"));
        await host.SetInputAsync("autonomy-timezone", "UTC");

        await host.ClickAsync("autonomy-submit");

        Assert.Contains("data-testid=\"autonomy-error-end\"", host.Html);
        Assert.Contains("End must be after start.", host.Html);
        Assert.Equal(0, await CountSchedulesAsync());
    }

    [Fact]
    public async Task Submit_ByTypingIntoTheRenderedFields_PersistsTheTypedSchedule()
    {
        var graph = await SeedProjectAsync();
        await using var host = await DialogHost.StartAsync(Database, graph.Project.Id, graph.Project.Name);
        await host.ClickAsync("autonomy-open");

        // Type through every rendered control instead of assigning the component properties, so
        // the test covers the markup value, the @bind handler and the wall-clock parse path.
        await host.SetInputAsync("autonomy-start", "2026-12-07T08:55");
        await host.SetInputAsync("autonomy-end", "2026-12-07T11:00");
        await host.SetInputAsync("autonomy-cadence", "interval-30");
        await host.SetInputAsync("autonomy-timezone", "UTC");
        await host.SetInputAsync("autonomy-budget", "12");
        await host.SetInputAsync("autonomy-max-proposals", "2");
        await host.SetInputAsync("autonomy-objective", "Typed through the rendered objective field.");

        Assert.Equal(new DateTime(2026, 12, 7, 8, 55, 0), host.Dialog.Component.Start);
        Assert.Equal(new DateTime(2026, 12, 7, 11, 0, 0), host.Dialog.Component.End);
        Assert.Equal("interval-30", host.Dialog.Component.Cadence);
        Assert.Equal("UTC", host.Dialog.Component.TimeZoneId);
        Assert.Equal(12m, host.Dialog.Component.BudgetCapUsd);
        Assert.Equal(2, host.Dialog.Component.MaxProposals);
        Assert.Equal("Typed through the rendered objective field.", host.Dialog.Component.Objective);
        Assert.Contains("value=\"2026-12-07T08:55\"", host.Html);
        Assert.Contains("value=\"2026-12-07T11:00\"", host.Html);
        Assert.Contains("Typed through the rendered objective field.", host.Html);

        await host.ClickAsync("autonomy-submit");

        Assert.Contains("Autonomy session started.", host.Html);

        await using var db = Database.CreateDbContext();
        var schedule = await db.AutonomySchedules.AsNoTracking().SingleAsync();
        Assert.Equal(AutonomyRecurrence.Interval, schedule.Recurrence);
        Assert.Equal(30, schedule.IntervalMinutes);
        Assert.Equal("UTC", schedule.TimeZoneId);
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 8, 55, 0, TimeSpan.Zero), schedule.StartAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 11, 0, 0, TimeSpan.Zero), schedule.EndAt);
        Assert.Equal(12m, schedule.BudgetCapUsd);
        Assert.Equal(2, schedule.MaxProposals);
        Assert.Contains("Typed through the rendered objective field.", schedule.Objective);

        var session = await db.AutonomySessions.AsNoTracking().SingleAsync();
        Assert.Equal(schedule.Id, session.ScheduleId);
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 8, 55, 0, TimeSpan.Zero), session.ScheduledFor);
        Assert.Equal(AutonomySessionStatus.WaitingForDecision, session.Status);
    }

    [Fact]
    public async Task AutonomousReviewMode_ShowsTheBlockingMessageAndNeverChangesTheProjectMode()
    {
        var graph = await SeedProjectAsync(ReviewMode.Autonomous);
        await using var host = await DialogHost.StartAsync(Database, graph.Project.Id, graph.Project.Name);
        await host.ClickAsync("autonomy-open");

        Assert.Contains("data-testid=\"autonomy-blocking-message\"", host.Html);
        Assert.Contains("data-review-mode=\"Autonomous\"", host.Html);
        Assert.Contains("Autonomy is blocked in Autonomous review mode", host.Html);
        Assert.Contains("Switch Review mode to Human in Settings", host.Html);

        // The submit control is disabled in this mode, so the browser would never fire its
        // handler. Assert the visible block plus the disabled control and the untouched
        // persisted mode instead of pretending to click a control a user cannot activate.
        await host.SetInputAsync("autonomy-start", Now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm"));
        await host.SetInputAsync("autonomy-end", Now.UtcDateTime.AddMinutes(60).ToString("yyyy-MM-ddTHH:mm"));
        await host.SetInputAsync("autonomy-timezone", "UTC");

        Assert.Contains(" disabled", TagFor(host.Html, "autonomy-submit"));
        Assert.Equal(0, await CountSchedulesAsync());
        Assert.Equal(0, await CountSessionsAsync());

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            ReviewMode.Autonomous,
            (await db.Projects.AsNoTracking().SingleAsync(row => row.Id == graph.Project.Id)).ReviewMode);
    }

    [Fact]
    public async Task AutonomousReviewMode_ProgrammaticStart_RendersTheErrorSummaryWithoutChangingTheMode()
    {
        var graph = await SeedProjectAsync(ReviewMode.Autonomous);
        await using var host = await DialogHost.StartAsync(Database, graph.Project.Id, graph.Project.Name);
        await host.ClickAsync("autonomy-open");

        await host.SetInputAsync("autonomy-start", Now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm"));
        await host.SetInputAsync("autonomy-end", Now.UtcDateTime.AddMinutes(60).ToString("yyyy-MM-ddTHH:mm"));
        await host.SetInputAsync("autonomy-timezone", "UTC");

        // The rendered Start control is disabled, but a future caller could invoke the component
        // action directly. That branch must still render its error instead of returning silently.
        await host.StartViaComponentAsync();

        Assert.Contains("data-testid=\"autonomy-dialog-errors\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-error-reviewMode\"", host.Html);
        Assert.Contains("Autonomy is blocked in Autonomous review mode", host.Html);
        Assert.Contains("data-review-mode=\"Autonomous\"", host.Html);
        Assert.Equal(0, await CountSchedulesAsync());
        Assert.Equal(0, await CountSessionsAsync());

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            ReviewMode.Autonomous,
            (await db.Projects.AsNoTracking().SingleAsync(row => row.Id == graph.Project.Id)).ReviewMode);
    }

    [Fact]
    public async Task Dialog_FollowsTheIncomingProjectIdAndReReadsThatProjectsMode()
    {
        var human = await SeedProjectAsync();
        var autonomous = await SeedProjectAsync(
            ReviewMode.Autonomous,
            roleName: $"Orchestrator-{Guid.NewGuid():N}");
        var projects = new[]
        {
            new ProjectSummary(human.Project.Id, human.Project.Name),
            new ProjectSummary(autonomous.Project.Id, autonomous.Project.Name)
        };

        await using var host = await DialogHost.StartAsync(Database, human.Project.Id, human.Project.Name);
        await host.ClickAsync("autonomy-open");
        Assert.Equal(human.Project.Id, host.Dialog.Component.SelectedProjectId);
        Assert.Contains("data-review-mode=\"Human\"", host.Html);

        await host.SwitchProjectAsync(projects, autonomous.Project.Id);

        Assert.Equal(autonomous.Project.Id, host.Dialog.Component.SelectedProjectId);
        Assert.Contains("data-review-mode=\"Autonomous\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-blocking-message\"", host.Html);
        Assert.DoesNotContain($"value=\"{human.Project.Id}\" selected", host.Html);
    }

    [Fact]
    public async Task ActiveSession_BlocksASecondStartAndPersistsNoExtraSchedule()
    {
        var graph = await SeedProjectAsync();
        await SeedSessionAsync(
            graph.Project.Id,
            AutonomySessionStatus.Running,
            stopReason: null,
            scheduledFor: Now.AddMinutes(-10),
            endsAt: Now.AddMinutes(50));

        await using var host = await DialogHost.StartAsync(Database, graph.Project.Id, graph.Project.Name);
        await host.ClickAsync("autonomy-open");

        Assert.Contains("data-testid=\"autonomy-active-session-message\"", host.Html);
        Assert.Contains("Stop it from the banner before starting another one", host.Html);
        Assert.Contains(" disabled", TagFor(host.Html, "autonomy-submit"));

        await host.SetInputAsync("autonomy-start", Now.UtcDateTime.AddMinutes(-1).ToString("yyyy-MM-ddTHH:mm"));
        await host.SetInputAsync("autonomy-end", Now.UtcDateTime.AddMinutes(59).ToString("yyyy-MM-ddTHH:mm"));
        await host.SetInputAsync("autonomy-timezone", "UTC");

        Assert.Contains(" disabled", TagFor(host.Html, "autonomy-submit"));
        Assert.Equal(0, await CountSchedulesAsync());
        Assert.Equal(1, await CountSessionsAsync());
    }

    [Fact]
    public async Task StartAfterAnExternalSessionAppears_IsRefusedByTheServerWithoutASecondRow()
    {
        var graph = await SeedProjectAsync();
        await using var host = await DialogHost.StartAsync(Database, graph.Project.Id, graph.Project.Name);
        await host.ClickAsync("autonomy-open");
        Assert.DoesNotContain("data-testid=\"autonomy-active-session-message\"", host.Html);

        // The supervisor (or another tab) starts a session after this dialog read the project.
        // The dialog's own board view is deliberately stale; the persisted guard must still stop
        // a second schedule from being written.
        await SeedSessionAsync(
            graph.Project.Id,
            AutonomySessionStatus.Running,
            stopReason: null,
            scheduledFor: Now.AddMinutes(-1),
            endsAt: Now.AddMinutes(59));

        await host.SetInputAsync("autonomy-start", Now.UtcDateTime.AddMinutes(-1).ToString("yyyy-MM-ddTHH:mm"));
        await host.SetInputAsync("autonomy-end", Now.UtcDateTime.AddMinutes(59).ToString("yyyy-MM-ddTHH:mm"));
        await host.SetInputAsync("autonomy-timezone", "UTC");
        await host.ClickAsync("autonomy-submit");

        Assert.Contains("data-testid=\"autonomy-error-project\"", host.Html);
        Assert.Contains(AutonomyMessages.ActiveSession, host.Html);
        Assert.Equal(0, await CountSchedulesAsync());
        Assert.Equal(1, await CountSessionsAsync());
    }

    [Fact]
    public async Task OneOffSchedule_SubmitsAndPersistsTheScheduleAndItsFirstSession()
    {
        var graph = await SeedProjectAsync();
        await using var host = await DialogHost.StartAsync(Database, graph.Project.Id, graph.Project.Name);
        await host.ClickAsync("autonomy-open");

        var start = Now.UtcDateTime.AddMinutes(-1);
        await host.SetInputAsync("autonomy-start", start.ToString("yyyy-MM-ddTHH:mm"));
        await host.SetInputAsync("autonomy-end", start.AddMinutes(60).ToString("yyyy-MM-ddTHH:mm"));
        await host.SetInputAsync("autonomy-cadence", "one-off");
        await host.SetInputAsync("autonomy-timezone", "UTC");
        await host.SetInputAsync("autonomy-budget", "10");
        await host.SetInputAsync("autonomy-max-proposals", "1");
        await host.SetInputAsync("autonomy-objective", "Improve the login flow.");

        await host.ClickAsync("autonomy-submit");

        Assert.Contains("data-testid=\"autonomy-message\"", host.Html);
        Assert.Contains("Autonomy session started.", host.Html);
        Assert.NotNull(host.Dialog.Component.Board?.Session);
        Assert.StartsWith("Autonomy: Improve the login flow.", host.Dialog.Component.Board!.Session!.CurrentTaskTitle);

        await using var db = Database.CreateDbContext();
        var schedule = await db.AutonomySchedules.AsNoTracking().SingleAsync();
        Assert.Equal(graph.Project.Id, schedule.ProjectId);
        Assert.Equal(AutonomyRecurrence.OneOff, schedule.Recurrence);
        Assert.Equal("UTC", schedule.TimeZoneId);
        Assert.Equal(new DateTimeOffset(start, TimeSpan.Zero), schedule.StartAt);
        Assert.Equal(new DateTimeOffset(start.AddMinutes(60), TimeSpan.Zero), schedule.EndAt);
        Assert.Equal(60, schedule.DurationMinutes);
        Assert.Equal(1, schedule.MaxProposals);
        Assert.Equal(10m, schedule.BudgetCapUsd);
        Assert.Contains("Improve the login flow.", schedule.Objective);

        var session = await db.AutonomySessions.AsNoTracking().SingleAsync();
        Assert.Equal(schedule.Id, session.ScheduleId);
        Assert.Equal(new DateTimeOffset(start, TimeSpan.Zero), session.ScheduledFor);
        Assert.Equal(session.ScheduledFor.AddMinutes(60), session.EndsAt);
        Assert.Equal(AutonomySessionStatus.WaitingForDecision, session.Status);
        Assert.Equal(1, await db.AutonomyProposals.AsNoTracking().CountAsync());
        Assert.Equal(1, await db.TaskItems.AsNoTracking().CountAsync(task => task.AutonomySessionId == session.Id));
    }

    [Theory]
    [InlineData("interval-30", AutonomyRecurrence.Interval, 30)]
    [InlineData("interval-60", AutonomyRecurrence.Interval, 60)]
    [InlineData("daily", AutonomyRecurrence.Daily, null)]
    [InlineData("weekly", AutonomyRecurrence.Weekly, null)]
    public async Task RecurringSchedules_SubmitAndPersistTheirCadence(
        string cadence,
        AutonomyRecurrence recurrence,
        int? intervalMinutes)
    {
        var graph = await SeedProjectAsync();
        await using var host = await DialogHost.StartAsync(Database, graph.Project.Id, graph.Project.Name);
        await host.ClickAsync("autonomy-open");

        var start = Now.UtcDateTime.AddMinutes(-1);
        await host.SetInputAsync("autonomy-start", start.ToString("yyyy-MM-ddTHH:mm"));
        await host.SetInputAsync("autonomy-end", start.AddMinutes(120).ToString("yyyy-MM-ddTHH:mm"));
        await host.SetInputAsync("autonomy-cadence", cadence);
        await host.SetInputAsync("autonomy-timezone", "UTC");
        await host.SetInputAsync("autonomy-budget", "15");
        await host.SetInputAsync("autonomy-max-proposals", "2");

        await host.ClickAsync("autonomy-submit");

        Assert.NotNull(host.Dialog.Component.Board?.Session);
        await using var db = Database.CreateDbContext();
        var schedule = await db.AutonomySchedules.AsNoTracking().SingleAsync();
        Assert.Equal(recurrence, schedule.Recurrence);
        Assert.Equal(intervalMinutes, schedule.IntervalMinutes);
        Assert.Equal(2, schedule.MaxProposals);
        Assert.Equal(15m, schedule.BudgetCapUsd);
        Assert.Equal("UTC", schedule.TimeZoneId);
        Assert.NotNull(schedule.EndAt);

        if (recurrence == AutonomyRecurrence.Weekly)
        {
            Assert.NotEqual(AutonomyWeekday.None, schedule.DaysOfWeek);
            Assert.Equal(start.DayOfWeek, ToDayOfWeek(schedule.DaysOfWeek));
        }

        var session = await db.AutonomySessions.AsNoTracking().SingleAsync();
        Assert.Equal(schedule.Id, session.ScheduleId);
    }

    [Theory]
    [InlineData("active", AutonomySessionStatus.Running, null, 50, true)]
    [InlineData("ending", AutonomySessionStatus.Running, null, 3, true)]
    [InlineData("report-ready", AutonomySessionStatus.Completed, AutonomyStopReason.EndTimeReached, -1, false)]
    [InlineData("stopped", AutonomySessionStatus.Cancelled, AutonomyStopReason.StoppedByHuman, -1, false)]
    [InlineData("refused", AutonomySessionStatus.Skipped, AutonomyStopReason.ReviewModeAutonomous, -1, false)]
    public async Task Banner_RendersEveryPersistedStateWithTheWindowTaskAndReportLink(
        string expectedState,
        AutonomySessionStatus status,
        AutonomyStopReason? stopReason,
        int endsInMinutes,
        bool hasStop)
    {
        var graph = await SeedProjectAsync();
        var session = await SeedSessionAsync(
            graph.Project.Id,
            status,
            stopReason,
            scheduledFor: Now.AddMinutes(-10),
            endsAt: Now.AddMinutes(endsInMinutes),
            summary: status == AutonomySessionStatus.Completed ? "The session completed its proposal." : null,
            error: stopReason == AutonomyStopReason.ReviewModeAutonomous
                ? "Autonomy is blocked in Autonomous review mode."
                : null);
        await SeedProposalAsync(session.Id, "Autonomy: Harden the login flow", 1);
        var task = await SeedTaskAsync(
            graph,
            session.Id,
            "Harden the login flow",
            status == AutonomySessionStatus.Running ? WorkItemStatus.Running : WorkItemStatus.Done,
            runCost: 5m);

        await using var host = await BannerHost.StartAsync(Database, graph.Project.Id);

        Assert.Contains("data-testid=\"autonomy-banner\"", host.Html);
        Assert.Contains($"data-state=\"{expectedState}\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-banner-window\"", host.Html);
        Assert.Contains($"data-start=\"{session.ScheduledFor:O}\"", host.Html);
        // A session with no schedule has no persisted wall-clock zone, so the banner labels its
        // UTC instants honestly instead of pretending to know the operator's local zone.
        Assert.Contains("data-timezone=\"UTC\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-banner-remaining\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-banner-proposals\"", host.Html);
        Assert.Contains("1 / 2", host.Html);
        Assert.Contains("data-testid=\"autonomy-banner-budget\"", host.Html);
        Assert.Contains("$5.00 / $25.00", host.Html);
        Assert.Contains("data-testid=\"autonomy-banner-task\"", host.Html);
        Assert.Contains("Harden the login flow", host.Html);
        Assert.Contains($"data-task-id=\"{task.Id}\"", host.Html);
        Assert.Contains($"href=\"/autonomy/sessions/{session.Id}\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-banner-report-link\"", host.Html);

        if (hasStop)
        {
            Assert.Contains("data-testid=\"autonomy-banner-stop\"", host.Html);
        }
        else
        {
            Assert.DoesNotContain("data-testid=\"autonomy-banner-stop\"", host.Html);
        }

        if (expectedState == "ending")
        {
            Assert.Contains(">3m<", host.Html);
        }
        else if (expectedState == "active")
        {
            Assert.Contains(">50m<", host.Html);
        }
    }

    [Fact]
    public async Task Banner_FormatsTheWindowInThePersistedScheduleTimezone()
    {
        var graph = await SeedProjectAsync();
        var schedule = await SeedScheduleAsync(
            graph.Project.Id,
            "Asia/Tokyo",
            startAt: Now.AddMinutes(-10),
            endAt: Now.AddMinutes(50));
        var session = await SeedSessionAsync(
            graph.Project.Id,
            AutonomySessionStatus.Running,
            stopReason: null,
            scheduledFor: Now.AddMinutes(-10),
            endsAt: Now.AddMinutes(50),
            scheduleId: schedule.Id);
        await SeedTaskAsync(graph, session.Id, "Harden the login flow", WorkItemStatus.Running);

        await using var host = await BannerHost.StartAsync(Database, graph.Project.Id);

        // The session instants are UTC; the operator entered them in Asia/Tokyo. The banner must
        // show the same wall clock the dialog submitted and label the zone it used.
        Assert.Contains("data-timezone=\"Asia/Tokyo\"", host.Html);
        Assert.Contains("2026-12-07 17:50 → 2026-12-07 18:50 Asia/Tokyo", host.Html);
        Assert.Contains("Harden the login flow", host.Html);
    }

    [Fact]
    public async Task StopAction_PersistsStoppedByHumanAndRendersTheStoppedState()
    {
        var graph = await SeedProjectAsync();
        var session = await SeedSessionAsync(
            graph.Project.Id,
            AutonomySessionStatus.Running,
            stopReason: null,
            scheduledFor: Now.AddMinutes(-10),
            endsAt: Now.AddMinutes(50));
        var task = await SeedTaskAsync(graph, session.Id, "Harden the login flow", WorkItemStatus.Running);
        var queued = await SeedTaskAsync(graph, session.Id, "Queued follow-up", WorkItemStatus.Ready);

        await using var host = await BannerHost.StartAsync(Database, graph.Project.Id);
        Assert.Contains("data-state=\"active\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-banner-stop\"", host.Html);

        await host.ClickAsync("autonomy-banner-stop");

        Assert.Contains("data-state=\"stopped\"", host.Html);
        Assert.Contains("Autonomy session stopped.", host.Html);
        Assert.DoesNotContain("data-testid=\"autonomy-banner-stop\"", host.Html);
        Assert.Contains("Harden the login flow", host.Html);

        await using var db = Database.CreateDbContext();
        var persisted = await db.AutonomySessions.AsNoTracking().SingleAsync(row => row.Id == session.Id);
        Assert.Equal(AutonomySessionStatus.Cancelled, persisted.Status);
        Assert.Equal(AutonomyStopReason.StoppedByHuman, persisted.StopReason);
        Assert.NotNull(persisted.EndedAt);

        // In-flight work finishes under the normal supervisor semantics; only queued autonomy
        // work is cancelled by the session stop.
        var persistedTask = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == task.Id);
        Assert.Equal(WorkItemStatus.Running, persistedTask.Status);
        var persistedQueued = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == queued.Id);
        Assert.Equal(WorkItemStatus.Cancelled, persistedQueued.Status);
    }

    [Fact]
    public async Task Banner_ReReadsOnEveryRefreshAndCountsDownThePersistedWindow()
    {
        var graph = await SeedProjectAsync();
        await SeedSessionAsync(
            graph.Project.Id,
            AutonomySessionStatus.Running,
            stopReason: null,
            scheduledFor: Now.AddMinutes(-10),
            endsAt: Now.AddMinutes(50));

        await using var host = await BannerHost.StartAsync(Database, graph.Project.Id);
        Assert.Contains("data-state=\"active\"", host.Html);
        Assert.Contains("data-remaining-minutes=\"50\"", host.Html);

        // The live board re-renders every few seconds. Advancing the shared clock and refreshing
        // with the same project id must move the remaining time and the derived state.
        host.Clock.Advance(TimeSpan.FromMinutes(48));
        await host.RefreshAsync();

        Assert.Contains("data-state=\"ending\"", host.Html);
        Assert.Contains("data-remaining-minutes=\"2\"", host.Html);
        Assert.Contains(">2m<", host.Html);
    }

    [Fact]
    public async Task Banner_ShowsASessionTheSupervisorCreatesAfterTheInitialRender()
    {
        var graph = await SeedProjectAsync();

        await using var host = await BannerHost.StartAsync(Database, graph.Project.Id);
        Assert.DoesNotContain("data-testid=\"autonomy-banner\"", host.Html);

        // The supervisor writes the session outside this circuit; a refresh must pick it up.
        await SeedSessionAsync(
            graph.Project.Id,
            AutonomySessionStatus.Running,
            stopReason: null,
            scheduledFor: Now.AddMinutes(-1),
            endsAt: Now.AddMinutes(59));

        await host.RefreshAsync();

        Assert.Contains("data-testid=\"autonomy-banner\"", host.Html);
        Assert.Contains("data-state=\"active\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-banner-stop\"", host.Html);
    }

    [Fact]
    public async Task Banner_UsesTheLiveClockForRemainingTime_NotTheTimestampOfTheLastRead()
    {
        var projectId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var clock = new ManualTimeProvider(Now);

        // This board is intentionally frozen at the first read's timestamp. Re-reading it must not
        // resurrect the old instant: remaining time and the ending transition come from Clock.
        var staleBoard = new AutonomyBoardView(
            ProjectId: projectId,
            ProjectName: "Live project",
            ReviewMode: ReviewMode.Human,
            LoopStatus: LoopStatus.Running,
            CanStart: false,
            BlockingMessage: null,
            Session: new AutonomySessionCard(
                Id: sessionId,
                ProjectId: projectId,
                ScheduleId: null,
                Objective: "Keep the board honest.",
                Status: AutonomySessionStatus.Running,
                StopReason: null,
                StopDetail: null,
                Summary: null,
                ScheduledFor: Now.AddMinutes(-10),
                EndsAt: Now.AddMinutes(50),
                StartedAt: Now.AddMinutes(-10),
                EndedAt: null,
                MaxProposals: 2,
                ProposalCount: 1,
                BudgetCapUsd: 25m,
                SpendUsd: 0m,
                CurrentTaskTitle: "Harden the login flow",
                CurrentTaskId: taskId,
                CurrentTaskStatus: WorkItemStatus.Running,
                ReportCount: 0),
            RecentSessions: [],
            HumanQueueCount: 0,
            Now: Now);

        await using var host = await BannerHost.StartWithServiceAsync(
            new FrozenBoardAutonomyService(staleBoard),
            clock,
            projectId);

        Assert.Contains("data-state=\"active\"", host.Html);
        Assert.Contains("data-remaining-minutes=\"50\"", host.Html);
        Assert.Contains("Harden the login flow", host.Html);
        Assert.Contains($"href=\"/autonomy/sessions/{sessionId}\"", host.Html);

        clock.Advance(TimeSpan.FromMinutes(48));
        await host.RefreshAsync();

        Assert.Contains("data-state=\"ending\"", host.Html);
        Assert.Contains("data-remaining-minutes=\"2\"", host.Html);
        Assert.Contains(">2m<", host.Html);
    }

    [Fact]
    public async Task Banner_SwitchesToThePersistedTerminalStateOnRefreshWithoutAManualReload()
    {
        var graph = await SeedProjectAsync();
        var session = await SeedSessionAsync(
            graph.Project.Id,
            AutonomySessionStatus.Running,
            stopReason: null,
            scheduledFor: Now.AddMinutes(-10),
            endsAt: Now.AddMinutes(50));

        await using var host = await BannerHost.StartAsync(Database, graph.Project.Id);
        Assert.Contains("data-state=\"active\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-banner-stop\"", host.Html);

        // The supervisor completes the session while the board stays open.
        await using (var db = Database.CreateDbContext())
        {
            var row = await db.AutonomySessions.SingleAsync(candidate => candidate.Id == session.Id);
            row.Status = AutonomySessionStatus.Completed;
            row.StopReason = AutonomyStopReason.EndTimeReached;
            row.EndedAt = Now;
            row.Summary = "The session completed its proposal.";
            await db.SaveChangesAsync();
        }

        await host.RefreshAsync();

        Assert.Contains("data-state=\"report-ready\"", host.Html);
        Assert.DoesNotContain("data-testid=\"autonomy-banner-stop\"", host.Html);
        Assert.Contains($"href=\"/autonomy/sessions/{session.Id}\"", host.Html);
    }

    [Fact]
    public async Task NoSession_RendersNoBannerAndInventsNothing_EvenWhenTheLoopIsPaused()
    {
        var graph = await SeedProjectAsync(loopStatus: LoopStatus.Paused);

        await using var host = await BannerHost.StartAsync(Database, graph.Project.Id);

        Assert.DoesNotContain("data-testid=\"autonomy-banner\"", host.Html);
        Assert.DoesNotContain("autonomy-banner-stop", host.Html);
        Assert.DoesNotContain("No linked task yet", host.Html);
        Assert.Equal(0, await CountSessionsAsync());
    }

    [Fact]
    public async Task ActiveSession_WithPausedSupervisor_RendersThePausedHint()
    {
        var graph = await SeedProjectAsync(loopStatus: LoopStatus.Paused);
        await SeedSessionAsync(
            graph.Project.Id,
            AutonomySessionStatus.Running,
            stopReason: null,
            scheduledFor: Now.AddMinutes(-10),
            endsAt: Now.AddMinutes(50));

        await using var host = await BannerHost.StartAsync(Database, graph.Project.Id);

        Assert.Contains("data-testid=\"autonomy-banner\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-banner-paused\"", host.Html);
        Assert.Contains("Supervisor paused", host.Html);
        Assert.Contains("data-state=\"active\"", host.Html);
    }

    [Fact]
    public async Task ReportLink_OpensTheSessionReviewAndTheFullReportStaysReachable()
    {
        var graph = await SeedProjectAsync();
        var session = await SeedSessionAsync(
            graph.Project.Id,
            AutonomySessionStatus.Completed,
            AutonomyStopReason.EndTimeReached,
            scheduledFor: Now.AddMinutes(-70),
            endsAt: Now.AddMinutes(-10),
            summary: "The session completed its proposal.");
        var proposal = await SeedProposalAsync(session.Id, "Autonomy: Harden the login flow", 1);
        await SeedTaskAsync(graph, session.Id, "Harden the login flow", WorkItemStatus.Done);
        await SeedReportAsync(session.Id, "Outcome", "Proposal validated", "The login-flow change passed review.");

        await using (var banner = await BannerHost.StartAsync(Database, graph.Project.Id))
        {
            // The banner's Report action goes straight to the session review page, the only human
            // decision surface; it never strands the human on a read-only report.
            Assert.Contains($"href=\"/autonomy/sessions/{session.Id}\"", banner.Html);
            Assert.Contains("data-testid=\"autonomy-banner-report-link\"", banner.Html);
        }

        await using var host = await ReportHost.StartAsync(Database, session.Id);

        Assert.Contains("data-testid=\"autonomy-report\"", host.Html);
        Assert.Contains($"data-session-id=\"{session.Id}\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-report-status\"", host.Html);
        Assert.Contains("data-status=\"Completed\"", host.Html);
        Assert.Contains("The session completed its proposal.", host.Html);
        Assert.Contains("Harden the login flow", host.Html);
        Assert.Contains("Autonomy: Harden the login flow", host.Html);
        Assert.Contains("data-testid=\"autonomy-report-body\"", host.Html);
        Assert.Contains("The login-flow change passed review.", host.Html);
        Assert.Contains($"data-proposal-status=\"{AutonomyProposalStatus.Submitted}\"", host.Html);
        // The raw report is still reachable directly, and it links back to the decision surface.
        Assert.Contains("data-testid=\"autonomy-report-review-link\"", host.Html);
        Assert.Contains($"href=\"/autonomy/sessions/{session.Id}\"", host.Html);
        Assert.NotNull(proposal);
    }

    [Theory]
    [InlineData("board")]
    [InlineData("office")]
    public async Task Home_RendersTheAutonomyButtonWithoutInventingASessionOnBothViews(string view)
    {
        var graph = await SeedProjectAsync();
        await using var host = await HomeHost.StartAsync(Database, graph.Project.Id, graph.Project.Name, view);

        Assert.Contains("data-testid=\"autonomy-open\"", host.Html);
        Assert.DoesNotContain("data-testid=\"autonomy-banner\"", host.Html);

        await host.ClickAsync("autonomy-open");
        Assert.Contains("data-testid=\"autonomy-dialog\"", host.Html);
        Assert.Contains("data-review-mode=\"Human\"", host.Html);
    }

    [Fact]
    public async Task Home_LiveRefresh_ShowsASupervisorSessionAndCountsDownTheRemainingTime()
    {
        var graph = await SeedProjectAsync();
        await using var host = await HomeHost.StartAsync(
            Database,
            graph.Project.Id,
            graph.Project.Name,
            "board",
            refreshInterval: TimeSpan.FromMilliseconds(200));

        Assert.DoesNotContain("data-testid=\"autonomy-banner\"", host.Html);

        // The supervisor writes a session outside this circuit. The live board's own periodic
        // refresh must pick it up without a manual reload or a remount of the banner.
        await SeedSessionAsync(
            graph.Project.Id,
            AutonomySessionStatus.Running,
            stopReason: null,
            scheduledFor: Now.AddMinutes(-10),
            endsAt: Now.AddMinutes(50));

        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("data-testid=\"autonomy-banner\""),
            "the supervisor's session to appear on the live board");
        Assert.Contains("data-state=\"active\"", host.Html);
        Assert.Contains("data-remaining-minutes=\"50\"", host.Html);

        // Elapsed time reaches the banner through the shared clock on the next live refresh,
        // so the countdown and the ending transition are not frozen at the initial read.
        host.Clock.Advance(TimeSpan.FromMinutes(48));
        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("data-remaining-minutes=\"2\""),
            "the live banner to count down");

        Assert.Contains("data-state=\"ending\"", host.Html);
        Assert.Contains(">2m<", host.Html);
        Assert.Contains("data-testid=\"autonomy-banner-stop\"", host.Html);
    }

    [Fact]
    public async Task Home_LiveRefresh_SwitchesTheBannerToReportReadyWhenTheSessionCompletes()
    {
        var graph = await SeedProjectAsync();
        var session = await SeedSessionAsync(
            graph.Project.Id,
            AutonomySessionStatus.Running,
            stopReason: null,
            scheduledFor: Now.AddMinutes(-10),
            endsAt: Now.AddMinutes(50));

        await using var host = await HomeHost.StartAsync(
            Database,
            graph.Project.Id,
            graph.Project.Name,
            "board",
            refreshInterval: TimeSpan.FromMilliseconds(200));

        Assert.Contains("data-state=\"active\"", host.Html);
        Assert.Contains("data-testid=\"autonomy-banner-stop\"", host.Html);

        // The supervisor completes the session while the board stays open. The live refresh must
        // re-read the persisted row, drop the Stop control and show report-ready without a manual
        // reload; an ended session may not keep showing Active/Stop because the banner cached it.
        await using (var db = Database.CreateDbContext())
        {
            var row = await db.AutonomySessions.SingleAsync(candidate => candidate.Id == session.Id);
            row.Status = AutonomySessionStatus.Completed;
            row.StopReason = AutonomyStopReason.EndTimeReached;
            row.EndedAt = Now;
            row.Summary = "The session completed its proposal.";
            await db.SaveChangesAsync();
        }

        await BoundedWait.UntilAsync(
            () => host.ContainsAsync("data-state=\"report-ready\""),
            "the live banner to show the persisted terminal state");

        Assert.DoesNotContain("data-testid=\"autonomy-banner-stop\"", host.Html);
        Assert.Contains($"href=\"/autonomy/sessions/{session.Id}\"", host.Html);
    }

    private static DayOfWeek ToDayOfWeek(AutonomyWeekday days) => days switch
    {
        AutonomyWeekday.Monday => DayOfWeek.Monday,
        AutonomyWeekday.Tuesday => DayOfWeek.Tuesday,
        AutonomyWeekday.Wednesday => DayOfWeek.Wednesday,
        AutonomyWeekday.Thursday => DayOfWeek.Thursday,
        AutonomyWeekday.Friday => DayOfWeek.Friday,
        AutonomyWeekday.Saturday => DayOfWeek.Saturday,
        _ => DayOfWeek.Sunday
    };

    private async Task<int> CountSchedulesAsync()
    {
        await using var db = Database.CreateDbContext();
        return await db.AutonomySchedules.AsNoTracking().CountAsync();
    }

    private static string TagFor(string html, string testId)
    {
        var start = html.IndexOf($"data-testid=\"{testId}\"", StringComparison.Ordinal);
        Assert.True(start >= 0, $"No element with data-testid=\"{testId}\".");
        var end = html.IndexOf('>', start);
        return html[start..end];
    }

    private async Task<int> CountSessionsAsync()
    {
        await using var db = Database.CreateDbContext();
        return await db.AutonomySessions.AsNoTracking().CountAsync();
    }

    private async Task<ProjectGraph> SeedProjectAsync(
        ReviewMode reviewMode = ReviewMode.Human,
        LoopStatus loopStatus = LoopStatus.Running,
        string roleName = "Orchestrator")
    {
        await using var db = Database.CreateDbContext();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var project = TestData.NewProject($"autonomy-board-{suffix}");
        project.ReviewMode = reviewMode;

        var role = new Role
        {
            Name = roleName,
            AgentName = "orchestrator",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Aria",
            Initials = "AR",
            Color = "#ffffff",
            DeskIndex = 0
        };

        db.AddRange(project, role, agent);
        db.ProjectLoops.Add(new ProjectLoop
        {
            ProjectId = project.Id,
            Status = loopStatus,
            StartedAt = loopStatus is LoopStatus.Running or LoopStatus.Paused ? Now.AddHours(-1) : null,
            DeadlineAt = loopStatus is LoopStatus.Running or LoopStatus.Paused ? Now.AddHours(7) : null,
            UpdatedAt = Now,
            UpdatedBy = ProjectLoopActors.Human
        });
        await db.SaveChangesAsync();
        return new ProjectGraph(project, role, agent);
    }

    private async Task<AutonomySchedule> SeedScheduleAsync(
        Guid projectId,
        string timeZoneId,
        DateTimeOffset startAt,
        DateTimeOffset endAt)
    {
        var schedule = new AutonomySchedule
        {
            Id = Guid.CreateVersion7(),
            ProjectId = projectId,
            Name = $"autonomy-window-{Guid.NewGuid():N}",
            Objective = "Improve the board.",
            Recurrence = AutonomyRecurrence.OneOff,
            TimeZoneId = timeZoneId,
            StartAt = startAt,
            EndAt = endAt,
            DurationMinutes = 60,
            MaxProposals = 2,
            BudgetCapUsd = 25m,
            CreatedAt = Now.AddHours(-1)
        };

        await using var db = Database.CreateDbContext();
        db.AutonomySchedules.Add(schedule);
        await db.SaveChangesAsync();
        return schedule;
    }

    private async Task<AutonomySession> SeedSessionAsync(
        Guid projectId,
        AutonomySessionStatus status,
        AutonomyStopReason? stopReason,
        DateTimeOffset scheduledFor,
        DateTimeOffset endsAt,
        string? summary = null,
        string? error = null,
        Guid? scheduleId = null)
    {
        var session = new AutonomySession
        {
            Id = Guid.CreateVersion7(),
            ProjectId = projectId,
            ScheduleId = scheduleId,
            OccurrenceKey = $"manual:{Guid.NewGuid():N}",
            ScheduledFor = scheduledFor,
            Status = status,
            Objective = "Improve the board.",
            StopReason = stopReason,
            EndsAt = endsAt,
            MaxProposals = 2,
            BudgetCapUsd = 25m,
            CreatedAt = scheduledFor.AddMinutes(-1),
            StartedAt = status is AutonomySessionStatus.Planned or AutonomySessionStatus.Skipped
                ? null
                : scheduledFor,
            EndedAt = status is AutonomySessionStatus.Completed or AutonomySessionStatus.Failed
                or AutonomySessionStatus.Cancelled or AutonomySessionStatus.Skipped
                ? endsAt
                : null,
            Summary = summary,
            Error = error
        };

        await using var db = Database.CreateDbContext();
        db.AutonomySessions.Add(session);
        await db.SaveChangesAsync();
        return session;
    }

    private async Task<AutonomyProposal> SeedProposalAsync(Guid sessionId, string title, int ordinal)
    {
        var proposal = new AutonomyProposal
        {
            Id = Guid.CreateVersion7(),
            SessionId = sessionId,
            Ordinal = ordinal,
            Title = title,
            Summary = "A small, independently verifiable improvement.",
            Rationale = "The session selected this improvement.",
            Status = AutonomyProposalStatus.Submitted,
            CreatedAt = Now.AddMinutes(-8)
        };

        await using var db = Database.CreateDbContext();
        db.AutonomyProposals.Add(proposal);
        await db.SaveChangesAsync();
        return proposal;
    }

    private async Task<TaskItem> SeedTaskAsync(
        ProjectGraph graph,
        Guid sessionId,
        string title,
        WorkItemStatus status,
        decimal? runCost = null)
    {
        var task = new TaskItem
        {
            Id = Guid.CreateVersion7(),
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            Title = title,
            Description = "autonomy work",
            AcceptanceCriteria = "done",
            Status = status,
            Priority = 2,
            Attempts = status == WorkItemStatus.Running ? 1 : 0,
            MaxAttempts = 3,
            CreatedAt = Now.AddMinutes(-9),
            AvailableAt = Now.AddMinutes(-9),
            StartedAt = status is WorkItemStatus.Running or WorkItemStatus.Done ? Now.AddMinutes(-8) : null,
            CompletedAt = status == WorkItemStatus.Done ? Now.AddMinutes(-3) : null,
            WorkScope = AutonomyWorkScope.ForSession(sessionId),
            AutonomySessionId = sessionId
        };

        await using var db = Database.CreateDbContext();
        db.TaskItems.Add(task);

        if (runCost is { } cost)
        {
            db.Runs.Add(new Run
            {
                Id = Guid.CreateVersion7(),
                TaskId = task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = Now.AddMinutes(-7),
                EndedAt = Now.AddMinutes(-4),
                CostUsd = cost
            });
        }

        await db.SaveChangesAsync();
        return task;
    }

    private async Task SeedReportAsync(Guid sessionId, string kind, string title, string body)
    {
        await using var db = Database.CreateDbContext();
        db.AutonomyReports.Add(new AutonomyReport
        {
            Id = Guid.CreateVersion7(),
            SessionId = sessionId,
            Kind = Enum.Parse<AutonomyReportKind>(kind),
            Title = title,
            Body = body,
            CreatedAt = Now.AddMinutes(-2)
        });
        await db.SaveChangesAsync();
    }

    private static ServiceProvider BuildProvider(DatabaseHarness database)
    {
        var factory = database.CreateFactory();
        var clock = new ManualTimeProvider(Now);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(new ProjectLoopStore(factory, clock));
        services.AddSingleton(new SupervisorSignal(clock));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton(Options.Create(new SupervisorOptions
        {
            WorkerId = "autonomy-board-test",
            MaxConsecutiveFailures = 3
        }));
        services.AddSingleton(Options.Create(new AutonomyOptions
        {
            DefaultDurationMinutes = 60,
            DefaultMaxProposals = 1,
            DefaultBudgetCapUsd = 25m
        }));
        services.AddSingleton<IAutonomyReportService>(provider => new AutonomyReportService(
            factory,
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            clock,
            NullLogger<AutonomyReportService>.Instance));
        services.AddSingleton<AutonomySessionRunner>();
        services.AddSingleton<AutonomySessionService>();
        services.AddSingleton<IAutonomySessionService>(provider => provider.GetRequiredService<AutonomySessionService>());
        return services.BuildServiceProvider();
    }

    private sealed record ProjectGraph(Project Project, Role Role, AgentInstance Agent);

    /// <summary>
    /// Reads the open-element chain that contains an offset of the rendered markup. The chain is
    /// what the browser uses when it resolves a fixed overlay's containing block, so it is the
    /// only honest input for a clipping fence in a renderer test that has no layout engine.
    /// </summary>
    private static class HtmlAncestors
    {
        private static readonly HashSet<string> VoidElements = new(StringComparer.OrdinalIgnoreCase)
        {
            "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"
        };

        private static readonly System.Text.RegularExpressions.Regex TagPattern = new(
            "<(?<close>/?)(?<name>[a-zA-Z][a-zA-Z0-9:-]*)(?:\"[^\"]*\"|'[^']*'|[^>\"'])*>",
            System.Text.RegularExpressions.RegexOptions.Compiled);

        public static readonly System.Text.RegularExpressions.Regex ClassAttribute = new(
            "class=\"(?<class>[^\"]*)\"",
            System.Text.RegularExpressions.RegexOptions.Compiled);

        public static IReadOnlyList<Element> Of(string html, int index)
        {
            var stack = new List<Element>();
            foreach (System.Text.RegularExpressions.Match match in TagPattern.Matches(html[..index]))
            {
                var name = match.Groups["name"].Value;
                var tag = match.Value;
                if (VoidElements.Contains(name) || tag.TrimEnd().EndsWith("/>", StringComparison.Ordinal))
                {
                    continue;
                }

                if (match.Groups["close"].Value == "/")
                {
                    var last = stack.FindLastIndex(element => string.Equals(element.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (last >= 0)
                    {
                        stack.RemoveRange(last, stack.Count - last);
                    }

                    continue;
                }

                stack.Add(new Element(name.ToLowerInvariant(), tag));
            }

            return stack;
        }
    }

    private sealed record Element(string Name, string TagText)
    {
        public IReadOnlyList<string> ClassTokens
        {
            get
            {
                var match = HtmlAncestors.ClassAttribute.Match(TagText);
                return match.Success
                    ? match.Groups["class"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    : [];
            }
        }
    }

    private sealed class DialogHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private ParameterView _parameters;

        private DialogHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            ParameterView parameters,
            RenderedComponent<AutonomyDevelopmentDialog> dialog)
        {
            _provider = provider;
            _renderer = renderer;
            _parameters = parameters;
            Dialog = dialog;
        }

        public RenderedComponent<AutonomyDevelopmentDialog> Dialog { get; }

        public string Html => _renderer.GetHtml(Dialog.ComponentId);

        public static async Task<DialogHost> StartAsync(DatabaseHarness database, Guid projectId, string projectName)
        {
            var provider = BuildProvider(database);
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Projects"] = new[] { new ProjectSummary(projectId, projectName) },
                ["ProjectId"] = projectId
            });

            var dialog = await renderer.RenderAsync<AutonomyDevelopmentDialog>(parameters);
            return new DialogHost(provider, renderer, parameters, dialog);
        }

        /// <summary>Re-renders the same dialog with a new project parameter, as the board does.</summary>
        public async Task SwitchProjectAsync(IReadOnlyList<ProjectSummary> projects, Guid projectId)
        {
            _parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Projects"] = projects,
                ["ProjectId"] = projectId
            });

            Task nextRender = Task.CompletedTask;
            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                nextRender = _renderer.NextRenderAsync();
                await Dialog.Component.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task ClickAsync(string testId)
        {
            Task nextRender = Task.CompletedTask;
            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                await _renderer.DispatchEventAsync(
                    Dialog.ComponentId,
                    "data-testid",
                    testId,
                    "onclick",
                    new MouseEventArgs());

                nextRender = _renderer.NextRenderAsync();
                await Dialog.Component.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        /// <summary>
        /// Invokes the component's <c>StartAsync</c> directly, as a non-UI caller could. The rendered
        /// Start control is disabled in review mode, so this fences the component's own guard rather
        /// than only the disabled attribute.
        /// </summary>
        public async Task StartViaComponentAsync()
        {
            Task nextRender = Task.CompletedTask;
            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                nextRender = _renderer.NextRenderAsync();
                await Dialog.Component.StartAsync();
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        /// <summary>
        /// Types into the rendered control the browser would dispatch a change for. This exercises
        /// the real <c>@bind</c> path instead of assigning the component's backing property.
        /// </summary>
        public async Task SetInputAsync(string testId, string value)
        {
            Task nextRender = Task.CompletedTask;
            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                nextRender = _renderer.NextRenderAsync();
                await _renderer.DispatchEventAsync(
                    Dialog.ComponentId,
                    "data-testid",
                    testId,
                    "onchange",
                    new ChangeEventArgs { Value = value });
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    private sealed class BannerHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly ParameterView _parameters;
        private readonly RenderedComponent<AutonomySessionBanner> _banner;

        private BannerHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            ParameterView parameters,
            RenderedComponent<AutonomySessionBanner> banner)
        {
            _provider = provider;
            _renderer = renderer;
            _parameters = parameters;
            _banner = banner;
        }

        public string Html => _renderer.GetHtml(_banner.ComponentId);

        /// <summary>The shared clock the banner renders from; advancing it simulates elapsed time.</summary>
        public ManualTimeProvider Clock => (ManualTimeProvider)_provider.GetRequiredService<TimeProvider>();

        public static async Task<BannerHost> StartAsync(DatabaseHarness database, Guid projectId)
        {
            var provider = BuildProvider(database);
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ProjectId"] = projectId
            });

            var banner = await renderer.RenderAsync<AutonomySessionBanner>(parameters);
            return new BannerHost(provider, renderer, parameters, banner);
        }

        /// <summary>Starts the banner over a frozen read service so only the clock can move time.</summary>
        public static async Task<BannerHost> StartWithServiceAsync(
            IAutonomySessionService service,
            ManualTimeProvider clock,
            Guid projectId)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(service);
            services.AddSingleton<TimeProvider>(clock);

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ProjectId"] = projectId
            });

            var banner = await renderer.RenderAsync<AutonomySessionBanner>(parameters);
            return new BannerHost(provider, renderer, parameters, banner);
        }

        /// <summary>
        /// Re-renders the banner with the same project id, which is what the live board's refresh
        /// does every few seconds. It must re-read the persisted session, not keep a cached row.
        /// </summary>
        public async Task RefreshAsync()
        {
            Task nextRender = Task.CompletedTask;
            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                nextRender = _renderer.NextRenderAsync();
                await _banner.Component.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task ClickAsync(string testId)
        {
            Task nextRender = Task.CompletedTask;
            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                await _renderer.DispatchEventAsync(
                    _banner.ComponentId,
                    "data-testid",
                    testId,
                    "onclick",
                    new MouseEventArgs());

                nextRender = _renderer.NextRenderAsync();
                await _banner.Component.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    private sealed class ReportHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly RenderedComponent<AutonomySessionPage> _page;

        private ReportHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            RenderedComponent<AutonomySessionPage> page)
        {
            _provider = provider;
            _renderer = renderer;
            _page = page;
        }

        public string Html => _renderer.GetHtml(_page.ComponentId);

        public static async Task<ReportHost> StartAsync(DatabaseHarness database, Guid sessionId)
        {
            var provider = BuildProvider(database);
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["SessionId"] = sessionId
            });

            var page = await renderer.RenderAsync<AutonomySessionPage>(parameters);
            return new ReportHost(provider, renderer, page);
        }

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    private sealed class HomeHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly ParameterView _parameters;
        private readonly RenderedComponent<Home> _home;

        private HomeHost(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            ParameterView parameters,
            RenderedComponent<Home> home)
        {
            _provider = provider;
            _renderer = renderer;
            _parameters = parameters;
            _home = home;
        }

        public string Html => _renderer.GetHtml(_home.ComponentId);

        /// <summary>The shared clock the live board and its banner render from.</summary>
        public ManualTimeProvider Clock => (ManualTimeProvider)_provider.GetRequiredService<TimeProvider>();

        public Task<bool> ContainsAsync(string value) =>
            _renderer.Dispatcher.InvokeAsync(() => Html.Contains(value, StringComparison.Ordinal));

        public static async Task<HomeHost> StartAsync(
            DatabaseHarness database,
            Guid projectId,
            string projectName,
            string view,
            TimeSpan? refreshInterval = null)
        {
            var factory = database.CreateFactory();
            var clock = new ManualTimeProvider(Now);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
            var js = new FakeJSRuntime();
            services.AddSingleton<IJSRuntime>(js);
            services.AddSingleton<NavigationManager>(new StubNavigationManager());
            services.AddSingleton<IDashboardService>(new StaticDashboardService(BuildSnapshot(projectId, projectName)));
            services.AddSingleton<IRunQueryService>(new EmptyRunQueryService());
            services.AddSingleton<ITaskService>(new StubTaskService());
            services.AddSingleton<ITaskIntakeService>(new StubTaskIntakeService());
            services.AddSingleton<IReviewService, StubReviewService>();
            services.AddSingleton<IProjectDirectory>(new EmptyProjectDirectory());
            services.AddSingleton<ITaskRetryService>(new StubTaskRetryService());

            services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(new ProjectLoopStore(factory, clock));
            services.AddSingleton(new SupervisorState(clock));
            services.AddSingleton(new SupervisorSignal(clock));
            services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
            services.AddSingleton(Options.Create(new SupervisorOptions
            {
                WorkerId = "autonomy-board-home-test",
                MaxConsecutiveFailures = 3
            }));
            services.AddSingleton(Options.Create(new AutonomyOptions
            {
                DefaultDurationMinutes = 60,
                DefaultMaxProposals = 1,
                DefaultBudgetCapUsd = 25m
            }));
            services.AddSingleton<ITaskQueue>(new DapperTaskQueue(factory));
            services.AddSingleton<LoopControlService>();
            services.AddSingleton<IAutonomyReportService>(provider => new AutonomyReportService(
            factory,
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            clock,
            NullLogger<AutonomyReportService>.Instance));
        services.AddSingleton<AutonomySessionRunner>();
            services.AddSingleton<AutonomySessionService>();
            services.AddSingleton<IAutonomySessionService>(provider => provider.GetRequiredService<AutonomySessionService>());
            services.AddRazorComponents();

            var provider = services.BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["RefreshInterval"] = refreshInterval ?? TimeSpan.Zero,
                ["InitialView"] = view,
                ["ProjectId"] = projectId
            });

            var home = await renderer.RenderAsync<Home>(parameters);
            return new HomeHost(provider, renderer, parameters, home);
        }

        public async Task ClickAsync(string testId)
        {
            Task nextRender = Task.CompletedTask;
            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                await _renderer.DispatchEventAsync(
                    _home.ComponentId,
                    "data-testid",
                    testId,
                    "onclick",
                    new MouseEventArgs());

                nextRender = _renderer.NextRenderAsync();
                await _home.Component.SetParametersAsync(_parameters);
            });

            await nextRender.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    private sealed class FrozenBoardAutonomyService(AutonomyBoardView board) : IAutonomySessionService
    {
        public event Action? Changed
        {
            add { }
            remove { }
        }

        public Task<AutonomyBoardView?> GetBoardAsync(
            Guid projectId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<AutonomyBoardView?>(projectId == board.ProjectId ? board : null);

        public Task<AutonomyActionResult> StartAsync(
            AutonomyStartInput input,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The frozen read service cannot start a session.");

        public Task<AutonomyActionResult> StopAsync(
            Guid projectId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The frozen read service cannot stop a session.");

        public Task<AutonomySessionDetail?> GetSessionAsync(
            Guid sessionId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<AutonomySessionDetail?>(null);
    }

    private sealed class StaticDashboardService(DashboardSnapshot snapshot) : IDashboardService
    {
        public Task<DashboardSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<DashboardSnapshot?>(snapshot);
    }

    private sealed class EmptyRunQueryService : IRunQueryService
    {
        public Task<RunDetail?> GetAsync(Guid runId, CancellationToken cancellationToken = default) =>
            Task.FromResult<RunDetail?>(null);
    }

    private static DashboardSnapshot BuildSnapshot(Guid projectId, string projectName) => new(
        projectId,
        projectName,
        "/tmp/autonomy-home",
        "dev",
        [
            new AgentCard(
                Guid.Parse("11111111-1111-4111-8111-111111111111"),
                "Aria",
                "Orchestrator",
                "AR",
                "#38bdf8",
                AgentState.Idle,
                null,
                0,
                null,
                0m)
        ],
        [],
        new OpenCodeHealth(false, null, "offline"),
        0,
        new SupervisorSnapshot(false, string.Empty, "idle", null, null),
        [new ProjectSummary(projectId, projectName)]);
}
