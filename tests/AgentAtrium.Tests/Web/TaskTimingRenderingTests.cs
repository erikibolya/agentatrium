#pragma warning disable BL0006 // The interactive test host drives the renderer directly.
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
/// in UTC so the text is deterministic. The live ticker is exercised through a real interactive
/// renderer with a manual clock, not by calling the label helper alone.
/// </summary>
public sealed class TaskTimingRenderingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 18, 42, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset AssignedAt = new(2026, 12, 6, 16, 42, 0, TimeSpan.Zero);
    private static readonly Guid TaskId = Guid.Parse("9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d");
    private static readonly Guid RunId = Guid.Parse("1f2e3d4c-5b6a-4978-8a9b-0c1d2e3f4a5b");
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(30);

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
    public async Task WaitingForApprovalRun_ShowsThePersistedStartInsteadOfNotStarted()
    {
        // The seeder's review run: started 25 minutes ago, still open, waiting for approval.
        var run = BuildRun(RunStatus.WaitingForApproval, Now.AddMinutes(-25), endedAt: null);

        var html = await RenderRowAsync(run);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-work-state=\"waiting\"", html);
        Assert.Contains("Started 25m ago", rendered);
        Assert.Contains(
            "title=\"Started 18:17; the run is waiting for approval — 25m elapsed (run #2)\"",
            rendered);
        Assert.DoesNotContain("Not started", rendered);
        Assert.Contains("Assigned 6 Dec 16:42", rendered);
        Assert.Contains("text-[#fbcfe8]", html);
    }

    [Fact]
    public async Task StartingRun_ShowsThePersistedStartInsteadOfNotStarted()
    {
        var run = BuildRun(RunStatus.Starting, Now.AddMinutes(-2), endedAt: null);

        var html = await RenderRowAsync(run);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-work-state=\"starting\"", html);
        Assert.Contains("Started 2m ago", rendered);
        Assert.Contains(
            "title=\"Started 18:40; the run is starting — 2m elapsed (run #2)\"",
            rendered);
        Assert.DoesNotContain("Not started", rendered);
        Assert.Contains("text-[#bae6fd]", html);
    }

    [Theory]
    [InlineData(RunStatus.Starting, "starting", false)]
    [InlineData(RunStatus.Running, "running", false)]
    [InlineData(RunStatus.WaitingForApproval, "waiting", false)]
    [InlineData(RunStatus.Succeeded, "ended", true)]
    [InlineData(RunStatus.Failed, "ended", true)]
    [InlineData(RunStatus.TimedOut, "ended", true)]
    [InlineData(RunStatus.Cancelled, "ended", true)]
    public async Task EveryPersistedRunStatus_RendersAStartedStateAndNeverNotStarted(
        RunStatus status,
        string expectedState,
        bool hasEnded)
    {
        var run = BuildRun(status, Now.AddMinutes(-10), hasEnded ? Now : null);

        var html = await RenderRowAsync(run);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains($"data-work-state=\"{expectedState}\"", html);
        Assert.DoesNotContain("Not started", rendered);
        Assert.Contains("Assigned 6 Dec 16:42", rendered);
    }

    [Fact]
    public async Task EndedRunWithoutAnEndTimestamp_ShowsEndedInsteadOfNotStarted()
    {
        // A terminal status with no persisted end is a data anomaly: say "Ended", never "Not started".
        var run = BuildRun(RunStatus.Failed, Now.AddMinutes(-10), endedAt: null);

        var html = await RenderRowAsync(run);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-work-state=\"ended\"", html);
        Assert.Contains(">Ended<", rendered);
        Assert.Contains("title=\"Run #2 ended but no end time was recorded\"", rendered);
        Assert.DoesNotContain("Not started", rendered);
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

    [Fact]
    public async Task RunningRun_CountsUpOnTheLiveClockAndStopsWhenTheRunEnds()
    {
        var clock = new ManualTickClock(Now, TimeZoneInfo.Utc);
        var running = BuildRun(RunStatus.Running, Now.AddMinutes(-12), endedAt: null);

        await using var row = await InteractiveRow.StartAsync(
            BuildTask(running),
            clock,
            TickInterval);

        Assert.Contains("Working 12m", row.Html);
        await WaitUntilAsync(
            () => clock.ActiveTimerCount > 0,
            "the live ticker to schedule its first tick");

        // Advancing the persisted clock re-renders from the run start: the label counts up.
        await row.AdvanceAsync(TimeSpan.FromMinutes(3));
        Assert.Contains("Working 15m", row.Html);
        Assert.DoesNotContain("Working 12m", row.Html);

        // The run ends with a persisted end time; the row switches to the total worked duration.
        await row.SetTaskAsync(
            BuildTask(BuildRun(RunStatus.Succeeded, Now.AddMinutes(-12), Now.AddMinutes(3))));
        Assert.Contains("data-work-state=\"ended\"", row.Html);
        Assert.Contains("Worked 15m", row.Html);

        // The next tick is the one that lets the loop observe the ended run; it then releases the
        // timer. Wait for that pending tick to be armed before advancing the fake clock.
        await WaitUntilAsync(
            () => clock.ActiveTimerCount > 0,
            "the pending live tick to be armed");
        await row.AdvanceWithoutRenderAsync(TickInterval);
        await WaitUntilAsync(
            () => clock.ActiveTimerCount == 0,
            "the live ticker to stop after the run ended");

        // No further tick can change the finished label.
        await row.AdvanceWithoutRenderAsync(TimeSpan.FromMinutes(5));
        Assert.Contains("Worked 15m", row.Html);
        Assert.DoesNotContain("Working ", row.Html);
    }

    private static TaskRunEvidence BuildRun(RunStatus status, DateTimeOffset startedAt, DateTimeOffset? endedAt) =>
        new(
            RunId,
            status,
            2,
            null,
            endedAt is null ? null : 0,
            null,
            null,
            0.25m,
            startedAt,
            endedAt);

    private static TaskCard BuildTask(TaskRunEvidence? latestRun) =>
        new(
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

    private static ServiceCollection CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddRazorComponents();
        return services;
    }

    private static async Task<string> RenderRowAsync(TaskRunEvidence? latestRun)
    {
        var services = CreateServices();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Task"] = BuildTask(latestRun),
                ["Clock"] = new FixedTimeProvider(Now, TimeZoneInfo.Utc),
                // Static renders never reach OnAfterRenderAsync; the live ticker has its own test.
                ["LiveTickInterval"] = TimeSpan.Zero
            });
            var output = await renderer.RenderComponentAsync<TaskRowView>(parameters);
            return output.ToHtmlString();
        });
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), $"Timed out waiting for {because}.");
    }

    /// <summary>A fixed clock with a fixed local zone so "Assigned 6 Dec 16:42" is stable.</summary>
    private sealed class FixedTimeProvider(DateTimeOffset utcNow, TimeZoneInfo zone) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;

        public override TimeZoneInfo LocalTimeZone => zone;
    }

    /// <summary>
    /// A component host backed by the real interactive renderer, so <c>OnAfterRenderAsync</c> and the
    /// live ticker actually run. The manual clock only advances when the test says so.
    /// </summary>
    private sealed class InteractiveRow : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly ComponentTestRenderer _renderer;
        private readonly RenderedComponent<TaskRowView> _row;
        private readonly ManualTickClock _clock;
        private readonly TimeSpan _tickInterval;

        private InteractiveRow(
            ServiceProvider provider,
            ComponentTestRenderer renderer,
            RenderedComponent<TaskRowView> row,
            ManualTickClock clock,
            TimeSpan tickInterval)
        {
            _provider = provider;
            _renderer = renderer;
            _row = row;
            _clock = clock;
            _tickInterval = tickInterval;
        }

        public string Html => _renderer.GetHtml(_row.ComponentId);

        public static async Task<InteractiveRow> StartAsync(
            TaskCard task,
            ManualTickClock clock,
            TimeSpan tickInterval)
        {
            var provider = CreateServices().BuildServiceProvider();
            var renderer = new ComponentTestRenderer(provider);
            var parameters = Parameters(task, clock, tickInterval);
            var row = await renderer.RenderAsync<TaskRowView>(parameters);
            return new InteractiveRow(provider, renderer, row, clock, tickInterval);
        }

        /// <summary>Advances the clock and waits for the live tick to re-render the row.</summary>
        public async Task AdvanceAsync(TimeSpan delta)
        {
            var render = _renderer.NextRenderAsync();
            _clock.Advance(delta);
            await render.WaitAsync(TimeSpan.FromSeconds(5));
        }

        /// <summary>Advances the clock without expecting a render (used after the run ended).</summary>
        public async Task AdvanceWithoutRenderAsync(TimeSpan delta)
        {
            _clock.Advance(delta);
            await Task.Delay(20);
        }

        public async Task SetTaskAsync(TaskCard task)
        {
            var parameters = Parameters(task, _clock, _tickInterval);
            var render = _renderer.NextRenderAsync();
            await _renderer.Dispatcher.InvokeAsync(() => _row.Component.SetParametersAsync(parameters));
            await render.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _provider.DisposeAsync();
        }

        private static ParameterView Parameters(TaskCard task, TimeProvider clock, TimeSpan tickInterval) =>
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Task"] = task,
                ["Clock"] = clock,
                ["LiveTickInterval"] = tickInterval
            });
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

/// <summary>
/// A clock whose timers only fire through <see cref="Advance"/>; implementing the timer contract
/// lets the real <c>Task.Delay</c> in the component tick from the fake time source.
/// </summary>
internal sealed class ManualTickClock : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now;

    public ManualTickClock(DateTimeOffset utcNow, TimeZoneInfo localZone)
    {
        _now = utcNow;
        LocalTimeZone = localZone;
    }

    public override TimeZoneInfo LocalTimeZone { get; }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>Timers that are still waiting; zero means no live ticker is scheduled.</summary>
    public int ActiveTimerCount
    {
        get
        {
            lock (_gate)
            {
                return _timers.Count(timer => timer.IsActive);
            }
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public override long GetTimestamp()
    {
        lock (_gate)
        {
            return _now.UtcTicks;
        }
    }

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (_gate)
        {
            _timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan delta)
    {
        List<ManualTimer> due;
        lock (_gate)
        {
            _now += delta;
            due = _timers.Where(timer => timer.IsDue(_now)).ToList();
        }

        foreach (var timer in due)
        {
            timer.Fire(_now);
        }
    }

    private void Remove(ManualTimer timer)
    {
        lock (_gate)
        {
            _timers.Remove(timer);
        }
    }

    private sealed class ManualTimer(
        ManualTickClock provider,
        TimerCallback callback,
        object? state) : ITimer
    {
        private DateTimeOffset _dueAt;
        private TimeSpan _period;
        private bool _active;

        public bool IsActive
        {
            get
            {
                lock (provider._gate)
                {
                    return _active && !IsDisposed;
                }
            }
        }

        private bool IsDisposed { get; set; }

        public bool IsDue(DateTimeOffset now) => IsActive && now >= _dueAt;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (provider._gate)
            {
                if (IsDisposed)
                {
                    return false;
                }

                _period = period;
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    _active = false;
                }
                else
                {
                    _dueAt = provider._now + dueTime;
                    _active = true;
                }

                return true;
            }
        }

        public void Fire(DateTimeOffset now)
        {
            lock (provider._gate)
            {
                if (!IsActive)
                {
                    return;
                }

                if (_period == Timeout.InfiniteTimeSpan)
                {
                    _active = false;
                }
                else
                {
                    _dueAt = now + _period;
                }
            }

            callback(state);
        }

        public void Dispose()
        {
            if (IsDisposed)
            {
                return;
            }

            IsDisposed = true;
            _active = false;
            provider.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
