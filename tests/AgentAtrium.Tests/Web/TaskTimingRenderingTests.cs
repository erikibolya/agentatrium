using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Components.Dashboard;
using AgentAtrium.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The compact board row must say when the task was assigned and how long the persisted latest run
/// has worked, instead of an unlabeled elapsed value. Every case is rendered against a fixed clock
/// in UTC so the text is deterministic.
/// </summary>
public sealed class TaskTimingRenderingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 18, 42, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset AssignedAt = new(2026, 12, 6, 16, 42, 0, TimeSpan.Zero);
    private static readonly Guid TaskId = Guid.Parse("9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d");
    private static readonly Guid RunId = Guid.Parse("1f2e3d4c-5b6a-4978-8a9b-0c1d2e3f4a5b");

    [Fact]
    public async Task RunningRun_ShowsTheAssignedStampAndALiveWorkingTimer()
    {
        var run = BuildRun(RunStatus.Running, Now.AddMinutes(-12), endedAt: null);

        var html = await RenderRowAsync(run);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"task-assigned\"", html);
        Assert.Contains("data-assigned-at=\"2026-12-06T16:42:00.0000000+00:00\"", rendered);
        Assert.Contains("Assigned 6 Dec 16:42", rendered);
        Assert.Contains("data-testid=\"task-work-timer\"", html);
        Assert.Contains("data-work-state=\"running\"", html);
        Assert.Contains("Working 12m", rendered);
        Assert.Contains("title=\"Working 12m since 18:30 (run #2)\"", rendered);
        Assert.Contains("aria-label=\"Working 12m since 18:30 (run #2)\"", rendered);
        Assert.Contains("text-[#d9f99d]", html);
        // The status chip stays: the timer is an addition, not a replacement for the chip.
        Assert.Contains("data-task-status=\"Running\"", html);
        Assert.Contains(">Working<", rendered);
    }

    [Fact]
    public async Task RunningRunPastAnHour_ShowsHoursAndMinutes()
    {
        var run = BuildRun(RunStatus.Running, Now.AddMinutes(-65), endedAt: null);

        var rendered = WebUtility.HtmlDecode(await RenderRowAsync(run));

        Assert.Contains("Working 1h 05m", rendered);
        Assert.Contains("Assigned 6 Dec 16:42", rendered);
    }

    [Fact]
    public async Task FinishedRun_ShowsTheTotalWorkedDuration()
    {
        var run = BuildRun(RunStatus.Succeeded, Now.AddMinutes(-72), Now.AddMinutes(-0));

        var html = await RenderRowAsync(run);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-work-state=\"ended\"", html);
        Assert.Contains("Worked 1h 12m", rendered);
        Assert.Contains("Worked 1h 12m from 17:30 to 18:42 (run #2)", rendered);
        Assert.Contains("Assigned 6 Dec 16:42", rendered);
        Assert.DoesNotContain("Working ", rendered);
        Assert.Contains("text-[#94a3b8]", html);
    }

    [Fact]
    public async Task TaskWithoutARun_ShowsNotStartedAndNoTimer()
    {
        var html = await RenderRowAsync(latestRun: null);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-work-state=\"none\"", html);
        Assert.Contains("Not started", rendered);
        Assert.Contains("Assigned 6 Dec 16:42", rendered);
        Assert.Contains("title=\"Not started — no run yet\"", rendered);
        Assert.DoesNotContain("Working ", rendered);
        Assert.DoesNotContain("Worked ", rendered);
    }

    [Fact]
    public async Task OldUnlabeledElapsedValue_IsGoneFromTheRow()
    {
        var runningHtml = WebUtility.HtmlDecode(await RenderRowAsync(
            BuildRun(RunStatus.Running, Now.AddMinutes(-12), endedAt: null)));
        var endedHtml = WebUtility.HtmlDecode(await RenderRowAsync(
            BuildRun(RunStatus.Succeeded, Now.AddMinutes(-12), Now)));
        var noRunHtml = WebUtility.HtmlDecode(await RenderRowAsync(latestRun: null));

        foreach (var rendered in new[] { runningHtml, endedHtml, noRunHtml })
        {
            // The old element rendered a bare "now" / "12m" / "1h 05m" with no label.
            Assert.DoesNotContain(">now<", rendered);
            Assert.DoesNotContain(">queued<", rendered);
            Assert.DoesNotContain("text-[#94a3b8] sm:block", rendered);
            Assert.DoesNotContain(">12m</span>", rendered);
            Assert.DoesNotContain(">1h 12m</span>", rendered);
        }
    }

    [Fact]
    public void WorkLabel_CountsUpFromThePersistedRunStart()
    {
        var run = BuildRun(RunStatus.Running, Now.AddMinutes(-12), endedAt: null);

        Assert.Equal("Working 12m", TaskTiming.WorkLabel(run, Now));
        // A later render of the same persisted run keeps counting; nothing is cached client-side.
        Assert.Equal("Working 15m", TaskTiming.WorkLabel(run, Now.AddMinutes(3)));
        Assert.Equal("Working 1h 15m", TaskTiming.WorkLabel(run, Now.AddMinutes(63)));
    }

    [Fact]
    public void Duration_UsesSecondsOnlyUnderOneMinute()
    {
        Assert.Equal("0s", TaskTiming.Duration(TimeSpan.Zero));
        Assert.Equal("59s", TaskTiming.Duration(TimeSpan.FromSeconds(59.4)));
        Assert.Equal("1m", TaskTiming.Duration(TimeSpan.FromSeconds(60)));
        Assert.Equal("12m", TaskTiming.Duration(TimeSpan.FromMinutes(12.9)));
        Assert.Equal("1h 00m", TaskTiming.Duration(TimeSpan.FromMinutes(60)));
        Assert.Equal("1h 05m", TaskTiming.Duration(TimeSpan.FromMinutes(65)));
        Assert.Equal("0s", TaskTiming.Duration(TimeSpan.FromMinutes(-5)));
    }

    private static TaskRunEvidence BuildRun(RunStatus status, DateTimeOffset startedAt, DateTimeOffset? endedAt) =>
        new(
            RunId,
            status,
            2,
            null,
            status == RunStatus.Running ? null : 0,
            null,
            null,
            0.25m,
            startedAt,
            endedAt);

    private static async Task<string> RenderRowAsync(TaskRunEvidence? latestRun)
    {
        var task = new TaskCard(
            TaskId,
            "Replace the elapsed value",
            "Programmer",
            latestRun is { Status: RunStatus.Running } ? WorkItemStatus.Running : WorkItemStatus.Done,
            1,
            "Milo",
            "MI",
            "#67e8f9",
            Now.AddMinutes(-30),
            "Persisted task description",
            AssignedAt,
            latestRun);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddRazorComponents();

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Task"] = task,
                ["Clock"] = new FixedTimeProvider(Now, TimeZoneInfo.Utc),
                // Keep static rendering free of the live ticker; the clock is asserted directly.
                ["LiveTickInterval"] = TimeSpan.Zero
            });
            var output = await renderer.RenderComponentAsync<TaskRowView>(parameters);
            return output.ToHtmlString();
        });
    }

    /// <summary>A fixed clock with a fixed local zone so "Assigned 6 Dec 16:42" is stable.</summary>
    private sealed class FixedTimeProvider(DateTimeOffset utcNow, TimeZoneInfo zone) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;

        public override TimeZoneInfo LocalTimeZone => zone;
    }

    private sealed class TestWebHostEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "AgentAtrium.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = string.Empty;
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
