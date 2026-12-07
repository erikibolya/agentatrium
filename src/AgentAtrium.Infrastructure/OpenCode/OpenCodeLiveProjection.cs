using AgentAtrium.Core.OpenCode;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Infrastructure.OpenCode;

/// <summary>Timing knobs for the live OpenCode projection loop.</summary>
public sealed class OpenCodeLiveProjectionOptions
{
    /// <summary>
    /// How often the projection re-reads the active-session API so events missed while the stream
    /// was down cannot leave a stale or duplicate session behind.
    /// </summary>
    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Delay before reopening the stream after a drop.</summary>
    public TimeSpan StreamRetryDelay { get; set; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Reads the OpenCode event stream, normalizes each event and applies it to the in-memory
/// <see cref="IOpenCodeLiveState"/>; then resyncs from the active-session API on start, after a
/// stream interruption and on a periodic tick. Malformed payloads and transient failures are
/// logged and never stop the loop.
/// </summary>
public sealed class OpenCodeLiveProjection(
    IOpenCodeEventStream stream,
    IOpenCodeClient client,
    IOpenCodeLiveState state,
    TimeProvider time,
    IOptions<OpenCodeLiveProjectionOptions> options,
    ILogger<OpenCodeLiveProjection> logger)
{
    private readonly SemaphoreSlim ReconcileGate = new(1, 1);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await ReconcileSafeAsync("startup", cancellationToken).ConfigureAwait(false);

        using var tickCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tick = ReconcilePeriodicallyAsync(tickCancellation.Token);

        try
        {
            await ReadStreamAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The host is stopping.
        }
        finally
        {
            await tickCancellation.CancelAsync().ConfigureAwait(false);
            try
            {
                await tick.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected shutdown of the periodic resync.
            }
        }
    }

    private async Task ReadStreamAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;

        while (!cancellationToken.IsCancellationRequested)
        {
            var delivered = false;
            try
            {
                await foreach (var signal in stream.ReadSignalsAsync(cancellationToken).ConfigureAwait(false))
                {
                    switch (signal.Kind)
                    {
                        case OpenCodeStreamSignalKind.Connected:
                            // The adapter reports every subscription (including each reconnect),
                            // so "live" never depends on the first event arriving.
                            state.SetConnection(true, time.GetUtcNow());
                            await ReconcileSafeAsync("stream connected", cancellationToken)
                                .ConfigureAwait(false);
                            break;

                        case OpenCodeStreamSignalKind.Disconnected:
                            // A transient drop keeps the enumeration open while the adapter
                            // reconnects; this signal is the only honest offline transition.
                            state.SetConnection(false, time.GetUtcNow());
                            await ReconcileSafeAsync("stream disconnected", cancellationToken)
                                .ConfigureAwait(false);
                            break;

                        case OpenCodeStreamSignalKind.Event:
                            if (signal.Event is { } raw)
                            {
                                delivered = true;
                                state.SetConnection(true, time.GetUtcNow());
                                Apply(raw);
                            }

                            break;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // A stream failure is never fatal to the projection. The session API resync below
                // repairs whatever the gap missed.
                logger.LogWarning(
                    exception,
                    "OpenCode event stream interrupted; resyncing live sessions");
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            state.SetConnection(false, time.GetUtcNow());
            await ReconcileSafeAsync("stream ended", cancellationToken).ConfigureAwait(false);

            if (!delivered)
            {
                logger.LogDebug("OpenCode event stream produced no events; retrying shortly");
            }

            try
            {
                await Task.Delay(settings.StreamRetryDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task ReconcilePeriodicallyAsync(CancellationToken cancellationToken)
    {
        var interval = options.Value.ReconcileInterval;
        if (interval <= TimeSpan.Zero)
        {
            return;
        }

        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await ReconcileSafeAsync("periodic tick", cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
    }

    private async Task ReconcileSafeAsync(string reason, CancellationToken cancellationToken)
    {
        // The reconnect path and the periodic tick can reconcile at the same time. Fetching and
        // applying under one gate keeps an older API read from re-adding a session the newer
        // read already removed.
        await ReconcileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ReconcileCoreAsync(reason, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReconcileGate.Release();
        }
    }

    private async Task ReconcileCoreAsync(string reason, CancellationToken cancellationToken)
    {
        try
        {
            var health = await client.GetHealthAsync(cancellationToken).ConfigureAwait(false);
            if (!health.IsOnline)
            {
                state.SetConnection(false, time.GetUtcNow());
                logger.LogDebug(
                    "OpenCode is offline during live reconciliation ({Reason}); keeping the last projection",
                    reason);
                return;
            }

            var active = await client.GetActiveSessionsAsync(cancellationToken).ConfigureAwait(false);
            state.Reconcile(active, time.GetUtcNow());
            logger.LogDebug(
                "Reconciled {Count} active OpenCode session(s) ({Reason})",
                active.Count,
                reason);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // A transient API failure must not clear the live projection.
            logger.LogWarning(
                exception,
                "OpenCode live reconciliation failed ({Reason}); keeping the last projection",
                reason);
        }
    }

    private void Apply(OpenCodeEvent raw)
    {
        OpenCodeLiveEvent normalized;
        try
        {
            normalized = OpenCodeLiveEventNormalizer.Normalize(raw);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "OpenCode event {Type} could not be normalized; ignoring it",
                raw.Type);
            return;
        }

        if (!normalized.IsKnown)
        {
            logger.LogDebug(
                "Ignoring unknown or malformed OpenCode event {Type}",
                normalized.RawType ?? raw.Type);
            return;
        }

        try
        {
            state.Apply(normalized, raw.ReceivedAt == default ? time.GetUtcNow() : raw.ReceivedAt);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "OpenCode event {Type} could not be applied; ignoring it",
                normalized.RawType ?? raw.Type);
        }
    }
}

/// <summary>Hosted wrapper that keeps the live projection running for the lifetime of the app.</summary>
public sealed class OpenCodeLiveProjectionService(OpenCodeLiveProjection projection)
    : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        projection.RunAsync(stoppingToken);
}
