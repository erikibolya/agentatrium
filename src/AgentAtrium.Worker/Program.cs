using AgentAtrium.Worker.Core;

namespace AgentAtrium.Worker;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // The platform-triggered self-update starts this executable with the plan file as a
        // detached process. It must not open the tray window, claim commands or heartbeat.
        if (args.Length == 2 && string.Equals(args[0], "--apply-update", StringComparison.Ordinal))
        {
            return WorkerUpdateApplier.ApplyFromPlanFile(args[1]);
        }

        ApplicationConfiguration.Initialize();
        using var context = new TrayApplicationContext();
        Application.Run(context);
        return 0;
    }
}
