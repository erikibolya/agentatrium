using Microsoft.Extensions.Logging;

namespace AgentAtrium.Supervisor;

/// <summary>
/// In-process notification that the supervisor state or the durable project loop may have changed.
/// The worker raises it after every tick and the loop control service raises it after every
/// accepted human action. The Blazor board subscribes so it can re-read the row immediately; a
/// five-second poll remains the fallback.
/// </summary>
/// <remarks>
/// A subscriber must never break the worker, so handler failures are logged and ignored.
/// </remarks>
public sealed class SupervisorEvents(ILogger<SupervisorEvents> logger)
{
    public event Action? Changed;

    public void NotifyChanged()
    {
        var subscribers = Changed;
        if (subscribers is null)
        {
            return;
        }

        foreach (var subscriber in subscribers.GetInvocationList().Cast<Action>())
        {
            try
            {
                subscriber();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "A supervisor state subscriber failed; the worker continues.");
            }
        }
    }
}
