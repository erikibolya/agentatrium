using System.Collections.Concurrent;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The server-wide fan-out for security-stamp changes. An HTTP sign-out-everywhere or password
/// change rotates the stamp in the database; the cookie handler rejects future requests, but an
/// already-open Blazor circuit still holds its cached <c>AuthenticationState</c>. The HTTP endpoint
/// publishes the account id here so every circuit that belongs to that account revalidates and
/// terminates immediately instead of waiting for the periodic safety net.
/// </summary>
public sealed class AtriumCircuitAuthSignal(ILogger<AtriumCircuitAuthSignal> logger)
{
    private static readonly TimeSpan CallbackTimeout = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<long, Func<Guid, Task>> _subscribers = new();
    private long _nextId;

    /// <summary>Registers a circuit callback. Dispose the returned handle when the circuit ends.</summary>
    public IDisposable Subscribe(Func<Guid, Task> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var id = Interlocked.Increment(ref _nextId);
        _subscribers[id] = callback;
        return new Subscription(this, id);
    }

    /// <summary>
    /// Tells every live circuit to re-check the account. A circuit that does not belong to the
    /// account ignores the signal. Callback failures are isolated: one dead circuit must not stop
    /// the others or turn a successful password change into an error response.
    /// </summary>
    public async Task NotifySecurityStampChangedAsync(Guid accountId)
    {
        foreach (var (id, callback) in _subscribers)
        {
            try
            {
                await callback(accountId).WaitAsync(CallbackTimeout);
            }
            catch (TimeoutException)
            {
                logger.LogWarning(
                    "Circuit {SubscriptionId} did not revalidate within {TimeoutSeconds}s after a security-stamp change.",
                    id,
                    CallbackTimeout.TotalSeconds);
            }
            catch (Exception exception)
            {
                // The circuit ended between the snapshot and the callback. Nothing to revoke.
                logger.LogDebug(
                    exception,
                    "Circuit {SubscriptionId} could not revalidate after a security-stamp change.",
                    id);
            }
        }
    }

    private sealed class Subscription(AtriumCircuitAuthSignal owner, long id) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner._subscribers.TryRemove(id, out _);
            }
        }
    }
}
