using System.Diagnostics;
using System.Text.Json;

namespace AgentAtrium.Worker.Core;

/// <summary>Outcome of swapping a staged build into the install directory.</summary>
public sealed record WorkerUpdateApplyResult(bool Swapped, string? Error)
{
    public static WorkerUpdateApplyResult Success() => new(true, null);

    public static WorkerUpdateApplyResult Failed(string error) => new(false, error);
}

/// <summary>
/// The install-directory half of a self-update: wait for the old process, move the old install
/// aside, swap in the staged build and start the new worker. Every failure path restores and starts
/// the old build, so a failed update leaves the worker running.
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
        move ??= Directory.Move;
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
            if (hadInstall && !Directory.Exists(installDirectory) && Directory.Exists(backupDirectory))
            {
                try
                {
                    move(backupDirectory, installDirectory);
                }
                catch (Exception restore) when (restore is IOException or UnauthorizedAccessException)
                {
                    return WorkerUpdateApplyResult.Failed(
                        $"The staged build could not be swapped in ({ex.Message}) and the old install could not be restored ({restore.Message}).");
                }
            }

            return WorkerUpdateApplyResult.Failed(
                $"The staged build could not be swapped in: {ex.Message}");
        }
    }

    /// <summary>
    /// The detached updater entry point. It waits for the old worker to exit, swaps the staged build,
    /// starts the new one and restores the old one if any step fails.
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

            log.WriteLine($"Waiting for worker process {plan.WorkerProcessId} to exit.");
            StopOldProcess(plan.WorkerProcessId, TimeSpan.FromSeconds(30), log);
            var swap = Swap(plan.InstallDirectory, plan.StagingDirectory, plan.BackupDirectory);
            log.WriteLine(swap.Swapped ? "The staged build was swapped in." : swap.Error);
            if (!swap.Swapped)
            {
                StartOldWorker(plan, log);
                return 1;
            }

            if (!TryStartWorker(plan.InstallDirectory, log))
            {
                log.WriteLine("The new worker could not be started; restoring the old build.");
                var restore = Restore(plan);
                log.WriteLine(restore ? "The old build was restored." : "The old build could not be restored.");
                if (restore)
                {
                    TryStartWorker(plan.InstallDirectory, log);
                }

                return 2;
            }

            try
            {
                if (Directory.Exists(plan.BackupDirectory))
                {
                    Directory.Delete(plan.BackupDirectory, recursive: true);
                }

                log.WriteLine("The new worker started; the previous build was removed.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The update succeeded; a leftover backup is harmless and can be cleaned manually.
                log.WriteLine($"The update succeeded but the backup could not be removed: {ex.Message}");
            }

            return 0;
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
                Directory.Move(plan.BackupDirectory, plan.InstallDirectory);
                return true;
            }
        }
        catch (Exception)
        {
            // Fall through to the false result.
        }

        return false;
    }

    private static void StartOldWorker(WorkerUpdatePlan plan, TextWriter log)
    {
        if (!TryStartWorker(plan.InstallDirectory, log) && Directory.Exists(plan.BackupDirectory))
        {
            try
            {
                Directory.Move(plan.BackupDirectory, plan.InstallDirectory);
                TryStartWorker(plan.InstallDirectory, log);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.WriteLine($"The old worker could not be restarted: {ex.Message}");
            }
        }
    }

    private static bool TryStartWorker(string installDirectory, TextWriter log)
    {
        try
        {
            var appHost = Path.Combine(installDirectory, "AgentAtrium.Worker.exe");
            if (File.Exists(appHost))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = appHost,
                    WorkingDirectory = installDirectory,
                    UseShellExecute = true
                });
                log.WriteLine($"Started '{appHost}'.");
                return true;
            }

            var assembly = Path.Combine(installDirectory, "AgentAtrium.Worker.dll");
            if (File.Exists(assembly))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "dotnet",
                    ArgumentList = { assembly },
                    WorkingDirectory = installDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                log.WriteLine($"Started 'dotnet {assembly}'.");
                return true;
            }

            log.WriteLine($"No worker executable was found in '{installDirectory}'.");
            return false;
        }
        catch (Exception ex)
        {
            log.WriteLine($"The worker could not be started: {ex.Message}");
            return false;
        }
    }

    private static void StopOldProcess(int processId, TimeSpan timeout, TextWriter log)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(processId);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // The process already exited.
            return;
        }

        try
        {
            if (process.WaitForExit((int)timeout.TotalMilliseconds))
            {
                log.WriteLine("The old worker exited.");
                return;
            }

            // A headless or embedded host may not act on the restart callback. The server only
            // queues an update on an idle worker, so terminating it here cannot interrupt work.
            log.WriteLine("The old worker did not exit; stopping it.");
            process.Kill(entireProcessTree: true);
            process.WaitForExit((int)TimeSpan.FromSeconds(10).TotalMilliseconds);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // The process exited between lookup and wait, or the host refused the stop.
            log.WriteLine($"The old worker could not be stopped: {ex.Message}");
        }
        finally
        {
            process?.Dispose();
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
