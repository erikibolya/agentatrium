using System.Diagnostics;
using System.Text.Json;
using AgentAtrium.Worker.Core;

namespace AgentAtrium.UpdateProbe;

/// <summary>
/// Test-only process probe for the self-update applier. The same executable plays three roles:
/// the old worker that spawns the applier as a child, the detached applier itself, and the staged
/// new worker that writes the heartbeat confirmation file.
/// </summary>
internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static int Main(string[] args)
    {
        if (args.Length == 2 && string.Equals(args[0], "--apply-update", StringComparison.Ordinal))
        {
            return ApplyFromPlan(args[1]);
        }

        if (args.Length == 5 && string.Equals(args[0], "old-worker", StringComparison.Ordinal))
        {
            return RunOldWorker(args[1], args[2], args[3], args[4]);
        }

        return RunNewWorker();
    }

    private static int ApplyFromPlan(string planFilePath)
    {
        var logPath = Path.ChangeExtension(planFilePath, ".log");
        using var log = new StreamWriter(
            new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        {
            AutoFlush = true
        };

        try
        {
            var plan = JsonSerializer.Deserialize<WorkerUpdatePlan>(
                File.ReadAllText(planFilePath),
                JsonOptions)
                ?? throw new InvalidOperationException("The update plan was empty.");
            var grace = int.TryParse(
                Environment.GetEnvironmentVariable("AGENTATRIUM_TEST_STOP_GRACE_MS"),
                out var milliseconds)
                ? TimeSpan.FromMilliseconds(milliseconds)
                : TimeSpan.FromSeconds(30);
            return WorkerUpdateApplier.Apply(
                plan,
                new ProcessWorkerUpdateHost(log, grace),
                log);
        }
        catch (Exception ex)
        {
            log.WriteLine($"The update failed: {ex}");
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

    private static int RunOldWorker(string pidFile, string goFile, string childPidFile, string planFilePath)
    {
        File.WriteAllText(pidFile, Environment.ProcessId.ToString());
        while (!File.Exists(goFile))
        {
            Thread.Sleep(25);
        }

        var startInfo = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("--apply-update");
        startInfo.ArgumentList.Add(planFilePath);
        using var applier = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The probe applier could not be started.");
        File.WriteAllText(childPidFile, applier.Id.ToString());

        // Wait to be stopped by the applier. A graceful exit would not exercise the forced stop
        // that used to fail with a process-tree kill containing the applier itself.
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    private static int RunNewWorker()
    {
        var confirmationPath = WorkerUpdateConfirmation.PathFromEnvironment();
        if (!string.IsNullOrWhiteSpace(confirmationPath))
        {
            var commit = Environment.GetEnvironmentVariable("AGENTATRIUM_TEST_COMMIT") ?? "new1234";
            WorkerUpdateConfirmation.TryWrite(confirmationPath, commit, DateTimeOffset.UtcNow);
        }

        return 0;
    }
}
