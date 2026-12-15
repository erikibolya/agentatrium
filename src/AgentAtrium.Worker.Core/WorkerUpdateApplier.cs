using System.Diagnostics;
using System.Text.Json;

namespace AgentAtrium.Worker.Core;

/// <summary>
/// Outcome of swapping a staged build into the install directory. <see cref="InstallReady"/> is
/// false when a failed swap could not put the previous build back (or the copy fallback left a
/// partial install that could not be removed), so the caller must not start the directory.
/// </summary>
public sealed record WorkerUpdateApplyResult(
    bool Swapped,
    string? Error,
    bool InstallReady = true)
{
    public static WorkerUpdateApplyResult Success() => new(true, null);

    public static WorkerUpdateApplyResult Failed(string error, bool installReady = true) =>
        new(false, error, installReady);
}

/// <summary>
/// The process seam of the detached applier. The default implementation uses the operating system;
/// tests substitute it so a start failure or a missing confirmation can be exercised without
/// spawning a real worker.
/// </summary>
public interface IWorkerUpdateHost
{
    /// <summary>Waits for and then stops the old worker process. Best effort.</summary>
    void StopWorker(int processId);

    /// <summary>
    /// Starts a worker from an install directory. Returns its process id, or null on failure. The
    /// confirmation path is passed only to the new worker; a restored old worker gets null.
    /// </summary>
    int? StartWorker(string installDirectory, string? confirmationFilePath);

    /// <summary>
    /// Waits for the new worker to confirm its first successful heartbeat. False means the process
    /// exited, the file never appeared or it reported a different commit.
    /// </summary>
    bool WaitForConfirmation(int processId, string confirmationFilePath, string? expectedCommit, TimeSpan timeout);
}

/// <summary>
/// The install-directory half of a self-update: wait for the old process, move the old install
/// aside, swap in the staged build and start the new worker. Every failure path restores and starts
/// the old build, and the previous build stays in the backup until the new worker has confirmed a
/// heartbeat, so a build that starts and crashes cannot leave a broken install with no backup.
/// </summary>
public static class WorkerUpdateApplier
{
    public delegate void MoveDirectory(string source, string destination);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Swaps <paramref name="stagingDirectory"/> into <paramref name="installDirectory"/>. The old
    /// install is kept in <paramref name="backupDirectory"/> until the caller confirms the new
    /// process started. If the staged move fails, the old install is restored before returning.
    /// </summary>
    public static WorkerUpdateApplyResult Swap(
        string installDirectory,
        string stagingDirectory,
        string backupDirectory,
        MoveDirectory? move = null)
    {
        move ??= (source, destination) => MoveOrCopy(source, destination);
        if (!Directory.Exists(stagingDirectory))
        {
            return WorkerUpdateApplyResult.Failed(
                $"The staged build '{stagingDirectory}' does not exist.");
        }

        try
        {
            if (Directory.Exists(backupDirectory))
            {
                Directory.Delete(backupDirectory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return WorkerUpdateApplyResult.Failed(
                $"The update backup directory could not be cleared: {ex.Message}");
        }

        var hadInstall = Directory.Exists(installDirectory);
        if (hadInstall)
        {
            try
            {
                move(installDirectory, backupDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return WorkerUpdateApplyResult.Failed(
                    $"The old install directory could not be moved aside: {ex.Message}");
            }
        }

        try
        {
            move(stagingDirectory, installDirectory);
            return WorkerUpdateApplyResult.Success();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The copy fallback can fail halfway and leave a partial install behind. Remove it
            // before restoring, so the backup move has a free target and the applier never starts
            // a partial build. A restore failure reports InstallReady = false.
            var restore = RestoreOldInstall(installDirectory, backupDirectory, hadInstall, move);
            return WorkerUpdateApplyResult.Failed(
                restore.Error is null
                    ? $"The staged build could not be swapped in: {ex.Message}"
                    : $"The staged build could not be swapped in ({ex.Message}) and the old install could not be restored ({restore.Error}).",
                restore.InstallReady);
        }
    }

    /// <summary>
    /// Puts the previous build back after a failed staged move. The install directory is deleted
    /// first, whatever it contains, because the copy fallback may have created a partial install.
    /// When there was no install before the update, or the backup is missing, nothing is restored
    /// and the result is not ready to start.
    /// </summary>
    private static (string? Error, bool InstallReady) RestoreOldInstall(
        string installDirectory,
        string backupDirectory,
        bool hadInstall,
        MoveDirectory move)
    {
        try
        {
            if (Directory.Exists(installDirectory))
            {
                Directory.Delete(installDirectory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ($"the partial install could not be removed: {ex.Message}", false);
        }

        if (!hadInstall)
        {
            return (null, false);
        }

        if (!Directory.Exists(backupDirectory))
        {
            return ("the previous install backup is missing", false);
        }

        try
        {
            move(backupDirectory, installDirectory);
            return (null, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (ex.Message, false);
        }
    }

    /// <summary>
    /// The testable applier core: stop, swap, start, confirm, and only then remove the backup. Every
    /// failure after the old process stopped restores and restarts the previous build.
    /// </summary>
    public static int Apply(
        WorkerUpdatePlan plan,
        IWorkerUpdateHost host,
        TextWriter? log = null,
        MoveDirectory? move = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(host);
        log ??= TextWriter.Null;

        if (!Directory.Exists(plan.StagingDirectory))
        {
            log.WriteLine($"The staged build '{plan.StagingDirectory}' does not exist; the old worker was not stopped.");
            return 1;
        }

        log.WriteLine($"Waiting for worker process {plan.WorkerProcessId} to exit.");
        host.StopWorker(plan.WorkerProcessId);
        var swap = Swap(plan.InstallDirectory, plan.StagingDirectory, plan.BackupDirectory, move);
        log.WriteLine(swap.Swapped ? "The staged build was swapped in." : swap.Error);
        if (!swap.Swapped)
        {
            // Swap restores the old install itself when it had to move it aside. Only restart it
            // when the directory really holds the previous build; a partial install stays down.
            if (swap.InstallReady)
            {
                StartWorker(plan.InstallDirectory, host, log);
            }
            else
            {
                log.WriteLine("The old build could not be restored; no worker was started.");
            }

            return 1;
        }

        var started = host.StartWorker(plan.InstallDirectory, plan.ConfirmationFilePath);
        if (started is null)
        {
            log.WriteLine("The new worker could not be started; restoring the old build.");
            RestoreAndStartOld(plan, host, log);
            return 2;
        }

        var expected = plan.StagedCommit ?? plan.ExpectedCommit;
        var timeout = TimeSpan.FromSeconds(Math.Clamp(plan.ConfirmationTimeoutSeconds, 30, 900));
        if (!host.WaitForConfirmation(started.Value, plan.ConfirmationFilePath, expected, timeout))
        {
            log.WriteLine("The new worker did not confirm a heartbeat; restoring the old build.");
            host.StopWorker(started.Value);
            RestoreAndStartOld(plan, host, log);
            return 4;
        }

        try
        {
            if (Directory.Exists(plan.BackupDirectory))
            {
                Directory.Delete(plan.BackupDirectory, recursive: true);
            }

            log.WriteLine("The new worker confirmed a heartbeat; the previous build was removed.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The update succeeded; a leftover backup is harmless and is removed by the next update.
            log.WriteLine($"The update succeeded but the backup could not be removed: {ex.Message}");
        }

        return 0;
    }

    /// <summary>
    /// The detached updater entry point. It reads the plan, uses the real process host and turns
    /// every unexpected failure into a non-zero exit code; the old worker is already restored by
    /// the time a failure code is returned.
    /// </summary>
    public static int ApplyFromPlanFile(string planFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(planFilePath);
        var logPath = Path.ChangeExtension(planFilePath, ".log");
        using var log = OpenLog(logPath);
        try
        {
            var plan = JsonSerializer.Deserialize<WorkerUpdatePlan>(
                File.ReadAllText(planFilePath),
                JsonOptions);
            if (plan is null)
            {
                log.WriteLine("The update plan was empty.");
                return 1;
            }

            return Apply(plan, new ProcessWorkerUpdateHost(log), log);
        }
        catch (Exception ex)
        {
            try
            {
                log.WriteLine($"The update failed: {ex}");
            }
            catch (Exception)
            {
                // Logging must not mask the failure.
            }

            return 3;
        }
        finally
        {
            try
            {
                File.Delete(planFilePath);
            }
            catch (Exception)
            {
                // A leftover plan file is diagnostics, not a failure.
            }
        }
    }

    /// <summary>
    /// Moves a directory atomically. If the two paths are on different volumes (or the move is
    /// otherwise refused), it copies and deletes instead. The sibling update root normally makes
    /// the fast path possible; the fallback is what keeps an older or manually configured layout
    /// working instead of failing with "move does not work across volumes".
    /// </summary>
    public static void MoveOrCopy(string source, string destination, MoveDirectory? move = null)
    {
        try
        {
            (move ?? Directory.Move)(source, destination);
            return;
        }
        catch (IOException)
        {
            // Fall through to a copy. A locked file makes the copy fail too, before the source is
            // removed, so the caller can still restore the install.
        }

        CopyDirectory(source, destination);
        Directory.Delete(source, recursive: true);
    }

    private static void RestoreAndStartOld(WorkerUpdatePlan plan, IWorkerUpdateHost host, TextWriter log)
    {
        if (Restore(plan))
        {
            log.WriteLine("The old build was restored.");
            StartWorker(plan.InstallDirectory, host, log);
        }
        else
        {
            // Never start a directory that may still hold the failed or partial build.
            log.WriteLine("The old build could not be restored; no worker was started.");
        }
    }

    private static void StartWorker(string installDirectory, IWorkerUpdateHost host, TextWriter log)
    {
        if (host.StartWorker(installDirectory, null) is null)
        {
            log.WriteLine($"The worker in '{installDirectory}' could not be started.");
        }
    }

    private static bool Restore(WorkerUpdatePlan plan)
    {
        try
        {
            if (Directory.Exists(plan.InstallDirectory))
            {
                Directory.Delete(plan.InstallDirectory, recursive: true);
            }

            if (Directory.Exists(plan.BackupDirectory))
            {
                MoveOrCopy(plan.BackupDirectory, plan.InstallDirectory);
                return true;
            }
        }
        catch (Exception)
        {
            // Fall through to the false result.
        }

        return false;
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(
                destination,
                Path.GetRelativePath(source, directory)));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static TextWriter OpenLog(string path)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            return TextWriter.Synchronized(new StreamWriter(
                new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            {
                AutoFlush = true
            });
        }
        catch (Exception)
        {
            return TextWriter.Null;
        }
    }
}

/// <summary>
/// The operating-system host used by the real detached applier. It stops only the old worker
/// process: the applier is started as a child of that worker, so a process-tree kill would include
/// the applier itself and Windows refuses it.
/// </summary>
public sealed class ProcessWorkerUpdateHost : IWorkerUpdateHost
{
    private readonly TextWriter _log;
    private readonly TimeSpan _stopGracePeriod;

    public ProcessWorkerUpdateHost(TextWriter? log = null, TimeSpan? stopGracePeriod = null)
    {
        _log = log ?? TextWriter.Null;
        _stopGracePeriod = stopGracePeriod is { } grace && grace >= TimeSpan.Zero
            ? grace
            : TimeSpan.FromSeconds(30);
    }

    public void StopWorker(int processId)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(processId);
            if (process.WaitForExit((int)_stopGracePeriod.TotalMilliseconds))
            {
                _log.WriteLine("The old worker exited.");
                return;
            }

            // The server only queues an update on an idle worker, so terminating a host that
            // ignores the restart callback cannot interrupt work. Kill only the worker pid:
            // Kill(entireProcessTree: true) walks descendants, which includes this child
            // applier, and Windows throws "Cannot be used to terminate a process tree
            // containing the calling process". The applier must survive to swap the build.
            _log.WriteLine("The worker did not exit; stopping only that process.");
            process.Kill(entireProcessTree: false);
            if (process.WaitForExit((int)TimeSpan.FromSeconds(10).TotalMilliseconds))
            {
                _log.WriteLine("The old worker process was stopped.");
            }
            else
            {
                _log.WriteLine("The old worker process did not exit after it was stopped.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Already exited, or the host refused the stop.
            _log.WriteLine($"The worker process could not be stopped: {ex.Message}");
        }
        finally
        {
            process?.Dispose();
        }
    }

    public int? StartWorker(string installDirectory, string? confirmationFilePath)
    {
        try
        {
            var appHost = Path.Combine(installDirectory, "AgentAtrium.Worker.exe");
            ProcessStartInfo startInfo;
            if (File.Exists(appHost))
            {
                startInfo = new ProcessStartInfo
                {
                    FileName = appHost,
                    WorkingDirectory = installDirectory,
                    // Environment variables only reach the child with UseShellExecute = false;
                    // the confirmation handshake depends on it.
                    UseShellExecute = false
                };
            }
            else
            {
                var assembly = Path.Combine(installDirectory, "AgentAtrium.Worker.dll");
                if (!File.Exists(assembly))
                {
                    _log.WriteLine($"No worker executable was found in '{installDirectory}'.");
                    return null;
                }

                startInfo = new ProcessStartInfo
                {
                    FileName = "dotnet",
                    ArgumentList = { assembly },
                    WorkingDirectory = installDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
            }

            // The confirmation handshake tells the new process where to prove its heartbeat.
            // A restored old worker is started without it: it has no update code to write it.
            if (!string.IsNullOrWhiteSpace(confirmationFilePath))
            {
                startInfo.Environment[WorkerUpdateConfirmation.EnvironmentVariable] = confirmationFilePath;
            }

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                _log.WriteLine($"The worker in '{installDirectory}' could not be started.");
                return null;
            }

            _log.WriteLine($"Started '{startInfo.FileName}' as process {process.Id}.");
            return process.Id;
        }
        catch (Exception ex)
        {
            _log.WriteLine($"The worker could not be started: {ex.Message}");
            return null;
        }
    }

    public bool WaitForConfirmation(
        int processId,
        string confirmationFilePath,
        string? expectedCommit,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (WorkerUpdateConfirmation.IsConfirmed(confirmationFilePath, expectedCommit))
            {
                _log.WriteLine($"The new worker confirmed commit '{expectedCommit ?? "unknown"}'.");
                return true;
            }

            if (!IsRunning(processId))
            {
                _log.WriteLine("The new worker exited before confirming a heartbeat.");
                return false;
            }

            Thread.Sleep(500);
        }

        _log.WriteLine($"The new worker did not confirm within {timeout.TotalSeconds:0} seconds.");
        return false;
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }
}
