using System.Runtime.InteropServices;
using AgentAtrium.Worker.Core;

namespace AgentAtrium.Worker.Headless;

/// <summary>
/// Cross-platform console host for the worker runtime. It exists so a worker can run inside an
/// isolated Linux environment (WSL2 or a container) without the Windows tray shell. It reads the
/// same <c>worker.json</c> contract and never writes to the host OS configuration.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        string? configPath = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--config", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                configPath = args[++i];
                continue;
            }

            if (string.Equals(args[i], "--help", StringComparison.Ordinal) || string.Equals(args[i], "-h", StringComparison.Ordinal))
            {
                Console.WriteLine("Usage: AgentAtrium.Worker.Headless [--config <worker.json>]");
                Console.WriteLine("Runs the cross-platform worker loop until SIGINT/SIGTERM. Default config:");
                Console.WriteLine(new WorkerConfigStore().Path);
                return 0;
            }

            Console.Error.WriteLine($"Unknown argument '{args[i]}'. Use --help for usage.");
            return 2;
        }

        var store = new WorkerConfigStore(configPath);
        var config = store.Load();
        if (!config.IsConfigured)
        {
            Console.Error.WriteLine($"Worker configuration is incomplete at '{store.Path}'. Server URL, token, OpenCode URL and repository root are required.");
            return 1;
        }

        await using var runtime = new WorkerRuntime();
        runtime.StatusChanged += status =>
        {
            var detail = status.ActiveCommand is { Length: > 0 } command
                ? $"{status.State}: running {command}"
                : $"{status.State}: {status.Message}";
            Console.Out.WriteLine($"{DateTimeOffset.UtcNow:O} {detail}");
        };

        using var shutdown = new CancellationTokenSource();
        runtime.RestartRequested += shutdown.Cancel;
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdown.Cancel();
        };

        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            shutdown.Cancel();
        });

        await runtime.StartAsync(config, WorkerCommandRuntimeOptions.FromConfig(config));
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, shutdown.Token);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown on SIGINT/SIGTERM.
        }
        finally
        {
            await runtime.StopAsync();
        }

        return 0;
    }
}
