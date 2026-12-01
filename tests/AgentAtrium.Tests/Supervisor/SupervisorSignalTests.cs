using AgentAtrium.Supervisor;

namespace AgentAtrium.Tests.Supervisor;

public sealed class SupervisorSignalTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task Signal_WakesAPendingWait()
    {
        var time = new ManualTimeProvider(Now);
        using var signal = new SupervisorSignal(time);

        var wait = signal.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(wait.IsCompleted);

        signal.Signal();

        Assert.True(await wait.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Signal_BeforeTheWait_IsHeldForTheNextCaller()
    {
        var time = new ManualTimeProvider(Now);
        using var signal = new SupervisorSignal(time);

        signal.Signal();

        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(10)).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Wait_WithoutASignal_TimesOutWhenTheClockAdvances()
    {
        var time = new ManualTimeProvider(Now);
        using var signal = new SupervisorSignal(time);

        var wait = signal.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(wait.IsCompleted);

        time.Advance(TimeSpan.FromSeconds(10));

        Assert.False(await wait.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Wait_IsCancelledByTheCaller()
    {
        var time = new ManualTimeProvider(Now);
        using var signal = new SupervisorSignal(time);
        using var cancellation = new CancellationTokenSource();

        var wait = signal.WaitAsync(TimeSpan.FromSeconds(10), cancellation.Token);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => wait.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
