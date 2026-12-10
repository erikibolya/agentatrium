using AgentAtrium.Core.Design;
using AgentAtrium.Core.Workers;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Writes the approved-design reference copy into a worker-owned implementation worktree through
/// the existing <c>files.write</c> worker command. The server never mounts the worker checkout.
/// </summary>
public sealed class WorkerCommandDesignFiles(WorkerCommandService commands) : IWorkerDesignFiles
{
    private static readonly TimeSpan WriteTimeout = WorkerCommandTimeouts.FileWrite;

    public async Task WriteAsync(
        Guid workerId,
        string approvedPath,
        IReadOnlyList<ApprovedDesignFile> files,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(approvedPath);
        ArgumentNullException.ThrowIfNull(files);

        var separator = approvedPath.Contains('\\') ? '\\' : '/';
        foreach (var file in files)
        {
            var target = approvedPath.TrimEnd('/', '\\')
                + separator
                + file.RelativePath.Replace('/', separator).Replace('\\', separator);

            await commands.EnqueueAndWaitAsync(
                workerId,
                WorkerCommandKinds.FileWrite,
                new WorkerFileWriteRequest(
                    target,
                    Convert.ToBase64String(file.Content),
                    Overwrite: true),
                WriteTimeout,
                cancellationToken);
        }
    }
}
