using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AgentAtrium.Tests.Worker;

/// <summary>
/// Pauses the first worker-row read after <see cref="Arm"/>, so a test can commit an operator
/// change in the exact window between the heartbeat's read and its capacity write.
/// </summary>
public sealed class HeartbeatReadGateInterceptor : DbCommandInterceptor
{
    private int _armed;

    public TaskCompletionSource Entered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TaskCompletionSource ReleaseGate { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Arm() => Volatile.Write(ref _armed, 1);

    public void Release() => ReleaseGate.TrySetResult();

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        DbDataReader result,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _armed) == 1 &&
            command.CommandText.Contains("\"Workers\"", StringComparison.Ordinal) &&
            Interlocked.Exchange(ref _armed, 0) == 1)
        {
            Entered.TrySetResult();
            await ReleaseGate.Task.WaitAsync(cancellationToken);
        }

        return result;
    }
}
