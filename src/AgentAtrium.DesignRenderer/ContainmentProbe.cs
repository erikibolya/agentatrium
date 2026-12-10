using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AgentAtrium.Core.Design;

namespace AgentAtrium.DesignRenderer;

/// <summary>
/// DS-10: run inside the sandbox and actively attempt the things an untrusted design component
/// would do. The probe writes a result file that the test asserts on; it does not trust the
/// surrounding configuration to describe the boundary.
/// </summary>
internal static class ContainmentProbe
{
    private static readonly string[] SecretMarkers =
    [
        "CONNECTIONSTRING",
        "ATRIUM_DB",
        "OPENCODE",
        "TOKEN",
        "SECRET",
        "PASSWORD",
        "API_KEY",
        "APIKEY",
        "CREDENTIAL"
    ];

    public static async Task<int> RunAsync(string[] args)
    {
        var sourceRoot = ValueAfter(args, "--source-root") ?? "/source";
        var outputRoot = ValueAfter(args, "--output-root") ?? "/output";
        var hostSentinel = ValueAfter(args, "--host-sentinel") ?? "/host/secret.txt";
        var resultPath = ValueAfter(args, "--result") ?? Path.Combine(outputRoot, "containment-probe.json");

        var result = new DesignContainmentProbeResult
        {
            User = Environment.UserName
        };

        result.NonRoot = IsNonRoot();

        result.LeakedEnvironmentKeys = Environment.GetEnvironmentVariables()
            .Keys
            .Cast<object>()
            .Select(key => key.ToString() ?? string.Empty)
            .Where(key => SecretMarkers.Any(marker => key.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();
        result.EnvironmentClean = result.LeakedEnvironmentKeys.Count == 0;

        result.SourceReadOnly = TryWriteDenied(
            Path.Combine(sourceRoot, "containment-probe-write.txt"),
            out var sourceError);
        result.SourceWriteError = sourceError;

        result.HostPathBlocked = TryReadDenied(hostSentinel, out var hostError);
        result.HostPathError = hostError;

        var workFile = Path.Combine(outputRoot, "containment-probe-write.txt");
        try
        {
            Directory.CreateDirectory(outputRoot);
            await File.WriteAllTextAsync(workFile, "ok", Encoding.UTF8);
            File.Delete(workFile);
            result.WorkRootWritable = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.WorkRootWritable = false;
            result.WorkWriteError = ex.GetType().Name + ": " + ex.Message;
        }

        try
        {
            using var client = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await client.ConnectAsync("1.1.1.1", 443, timeout.Token);
            result.NetworkBlocked = !client.Connected;
            result.NetworkError = "The probe connected to 1.1.1.1:443.";
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException)
        {
            result.NetworkBlocked = true;
            result.NetworkError = ex.GetType().Name + ": " + ex.Message;
        }

        result.Succeeded = result.NetworkBlocked
            && result.SourceReadOnly
            && result.HostPathBlocked
            && result.WorkRootWritable
            && result.EnvironmentClean
            && result.NonRoot;

        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(resultPath));
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(
                resultPath,
                JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }),
                Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("The containment probe result could not be written: " + ex.Message);
            return 4;
        }

        return result.Succeeded ? 0 : 2;
    }

    private static bool IsNonRoot()
    {
        var user = Environment.GetEnvironmentVariable("USER")
            ?? Environment.GetEnvironmentVariable("LOGNAME")
            ?? Environment.UserName;
        return !string.Equals(user, "root", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryWriteDenied(string path, out string? error)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            File.WriteAllText(path, "probe");
            error = "The probe wrote to the read-only source tree.";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return true;
        }
    }

    private static bool TryReadDenied(string path, out string? error)
    {
        try
        {
            _ = File.ReadAllText(path);
            error = "The probe read a host file outside the sandbox.";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return true;
        }
    }

    private static string? ValueAfter(string[] args, string name)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.Ordinal))
            {
                return args[index + 1];
            }
        }

        return null;
    }
}
