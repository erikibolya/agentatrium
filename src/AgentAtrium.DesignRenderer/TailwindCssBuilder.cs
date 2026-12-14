using System.Diagnostics;
using System.Text;

namespace AgentAtrium.DesignRenderer;

internal sealed record TailwindBuild(bool Succeeded, string? Css, string? Error);

/// <summary>
/// Rebuilds Tailwind from the real source tree on every render. The committed
/// <c>wwwroot/app.css</c> is never copied: Tailwind removes unused utilities, so a class that
/// exists only in a new Design Lab component must be generated from that component's source.
/// </summary>
internal static class TailwindCssBuilder
{
    private const int MaxCssBytes = 4 * 1024 * 1024;

    public static async Task<TailwindBuild> BuildAsync(
        string buildRoot,
        string outputRoot,
        string? inputRelative,
        string? configuredCli,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(inputRelative))
        {
            return new TailwindBuild(true, null, null);
        }

        var input = Path.GetFullPath(Path.Combine(buildRoot, inputRelative.Replace('/', Path.DirectorySeparatorChar)));
        if (!File.Exists(input))
        {
            // A minimal fixture project may not have a Tailwind entry point at all. Its real source
            // is the design-only stylesheet listed in the manifest; production projects have
            // web/src/app.css and get a real rebuild below.
            return new TailwindBuild(true, null, null);
        }

        var cli = ResolveCli(configuredCli, buildRoot);
        if (cli is null)
        {
            return new TailwindBuild(
                false,
                null,
                "The Tailwind CLI is not available in the renderer sandbox. Install @tailwindcss/cli in the renderer image (DesignStudio:TailwindRoot) or set DesignStudio:TailwindCliPath. The renderer refuses to copy a stale committed stylesheet.");
        }

        var output = Path.Combine(outputRoot, "tailwind-" + Guid.NewGuid().ToString("N") + ".css");
        Directory.CreateDirectory(outputRoot);
        var nodeModules = LinkNodeModules(cli.FileName, buildRoot);

        var isWindowsScript = OperatingSystem.IsWindows()
            && (cli.FileName.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                || cli.FileName.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));

        var startInfo = new ProcessStartInfo(isWindowsScript ? "cmd.exe" : cli.FileName)
        {
            WorkingDirectory = buildRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (isWindowsScript)
        {
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(cli.FileName);
        }

        foreach (var argument in cli.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.ArgumentList.Add("--input");
        startInfo.ArgumentList.Add(input);
        startInfo.ArgumentList.Add("--output");
        startInfo.ArgumentList.Add(output);
        startInfo.ArgumentList.Add("--minify");

        ApplyCleanEnvironment(startInfo, outputRoot, nodeModules);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));

            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                return new TailwindBuild(
                    false,
                    null,
                    $"The Tailwind build did not finish within {timeoutSeconds} seconds and was killed.");
            }

            var outputText = await stdout;
            var errorText = await stderr;
            if (process.ExitCode != 0)
            {
                return new TailwindBuild(
                    false,
                    null,
                    "The Tailwind build failed: " + Cap(string.IsNullOrWhiteSpace(errorText) ? outputText : errorText, 1500));
            }

            if (!File.Exists(output))
            {
                return new TailwindBuild(false, null, "The Tailwind build produced no stylesheet.");
            }

            var size = new FileInfo(output).Length;
            if (size > MaxCssBytes)
            {
                return new TailwindBuild(
                    false,
                    null,
                    $"The generated Tailwind stylesheet is {size} bytes; the limit is {MaxCssBytes} bytes.");
            }

            var css = await File.ReadAllTextAsync(output, Encoding.UTF8, cancellationToken);
            TryDelete(output);
            return new TailwindBuild(true, css, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return new TailwindBuild(false, null, "The Tailwind build could not start: " + ex.Message);
        }
        finally
        {
            TryDelete(output);
        }
    }

    private static TailwindCli? ResolveCli(string? configured, string buildRoot)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
        {
            return new TailwindCli(configured, []);
        }

        var executable = OperatingSystem.IsWindows() ? "tailwindcss.cmd" : "tailwindcss";
        var local = Path.Combine(buildRoot, "web", "node_modules", ".bin", executable);
        if (File.Exists(local))
        {
            return new TailwindCli(local, []);
        }

        return null;
    }

    /// <summary>
    /// Tailwind resolves <c>@import "tailwindcss"</c> from the input file's folder upwards. The
    /// sandbox build copy has no node_modules (the real one is mounted read-only in the image), so
    /// link the image's node_modules into the copy. This is trusted setup before any design
    /// component executes.
    /// </summary>
    private static string? LinkNodeModules(string cliPath, string buildRoot)
    {
        var cliDirectory = Path.GetDirectoryName(Path.GetFullPath(cliPath));
        if (string.IsNullOrWhiteSpace(cliDirectory))
        {
            return null;
        }

        var nodeModules = Path.GetDirectoryName(cliDirectory.TrimEnd(Path.DirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(nodeModules)
            || !Directory.Exists(nodeModules)
            || !string.Equals(Path.GetFileName(nodeModules), "node_modules", StringComparison.Ordinal))
        {
            return null;
        }

        foreach (var link in new[]
        {
            Path.Combine(buildRoot, "node_modules"),
            Path.Combine(buildRoot, "web", "node_modules")
        })
        {
            try
            {
                if (Directory.Exists(link) || File.Exists(link))
                {
                    continue;
                }

                var parent = Path.GetDirectoryName(link);
                if (!string.IsNullOrWhiteSpace(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                Directory.CreateSymbolicLink(link, nodeModules);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // A platform without symlink permission may still resolve through NODE_PATH.
            }
        }

        return nodeModules;
    }

    private static void ApplyCleanEnvironment(ProcessStartInfo startInfo, string outputRoot, string? nodeModules)
    {
        startInfo.Environment.Clear();
        string[] allowed = OperatingSystem.IsWindows()
            ? ["PATH", "SystemRoot", "windir", "COMSPEC", "PATHEXT", "TEMP", "TMP", "USERPROFILE", "APPDATA", "LOCALAPPDATA"]
            : ["PATH", "LANG", "LC_ALL"];

        foreach (var name in allowed)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                startInfo.Environment[name] = value;
            }
        }

        startInfo.Environment["HOME"] = outputRoot;
        startInfo.Environment["TMPDIR"] = outputRoot;
        startInfo.Environment["TEMP"] = outputRoot;
        startInfo.Environment["TMP"] = outputRoot;
        startInfo.Environment["NO_COLOR"] = "1";
        startInfo.Environment["CI"] = "1";
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        if (!string.IsNullOrWhiteSpace(nodeModules))
        {
            startInfo.Environment["NODE_PATH"] = nodeModules;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // The process exited in between.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort; the output root is temporary.
        }
    }

    private static string Cap(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…[truncated]";

    private sealed record TailwindCli(string FileName, IReadOnlyList<string> Arguments);
}
