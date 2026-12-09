using System.Diagnostics;
using System.Text;

namespace AgentAtrium.Tests.Fixtures;

/// <summary>
/// Creates a disposable temporary git repository for supervisor tests.
/// The repository starts on <see cref="BaseBranch"/> with one initial commit and an OS-specific
/// verify script that succeeds only when <c>verified.marker</c> exists in the repository root.
/// It is a SHA-1 repository by default (SHA-256 is available for hash-format tests) and git runs
/// under the C locale, so messages and hashes are stable across machines.
/// </summary>
public sealed class ToyRepoFixture : IDisposable
{
    public const string BaseBranch = "dev";
    public const string InitialCommitMessage = "chore: initial commit";

    private const string GitIdentityName = "AgentAtrium Tests";
    private const string GitIdentityEmail = "tests@agentatrium.local";

    // Fixed timestamps keep commit metadata reproducible across runs.
    private const string FixedGitDate = "2024-01-01T00:00:00+00:00";
    private const int ProcessTimeoutMilliseconds = 60_000;

    private int _disposed;

    /// <summary>Creates a disposable toy repository.</summary>
    /// <param name="repositoryName">
    /// Optional final directory name. Tests that exercise shell quoting pass a name containing
    /// spaces; it must be a plain directory name, not a path.
    /// </param>
    /// <param name="objectFormat">Git object format, <c>sha1</c> unless a test asks for <c>sha256</c>.</param>
    public ToyRepoFixture(string? repositoryName = null, string objectFormat = "sha1")
    {
        if (repositoryName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(repositoryName);
            if (System.IO.Path.IsPathRooted(repositoryName) ||
                repositoryName.Contains('/') ||
                repositoryName.Contains('\\') ||
                repositoryName is "." or "..")
            {
                throw new ArgumentException(
                    "The repository name must be a plain directory name.",
                    nameof(repositoryName));
            }
        }

        if (string.IsNullOrWhiteSpace(objectFormat))
        {
            throw new ArgumentException("An object format is required.", nameof(objectFormat));
        }

        ObjectFormat = objectFormat;
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "agentatrium-fixtures",
            repositoryName ?? "toy-repo-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(Path);

        try
        {
            Initialize();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Absolute path of the repository root.</summary>
    public string Path { get; }

    /// <summary>Git object format, <c>sha1</c> unless a test asks for <c>sha256</c>.</summary>
    public string ObjectFormat { get; }

    /// <summary>
    /// The OS-specific verify script path. Run it through a shell (<c>cmd</c> on Windows,
    /// <c>sh</c> elsewhere), use <see cref="VerifyCommandLine"/> or use <see cref="RunVerify"/>.
    /// </summary>
    public string VerifyCommand => OperatingSystem.IsWindows()
        ? System.IO.Path.Combine(Path, "verify.cmd")
        : System.IO.Path.Combine(Path, "verify.sh");

    /// <summary>
    /// Full shell command line that runs <see cref="VerifyCommand"/> and is directly usable as
    /// <c>ICommandRunner.RunAsync</c>'s command line. The command line has no shell prefix; the
    /// runner adds <c>cmd.exe /d /c</c> or <c>/bin/sh -c</c> itself. This mirrors the project
    /// contract: <c>Project.VerifyCommand</c> is a command line, not a bare script path.
    /// </summary>
    public string VerifyCommandLine => OperatingSystem.IsWindows()
        ? $"call \"{VerifyCommand}\""
        : QuoteForPosixShell(VerifyCommand);

    /// <summary>
    /// Full command line for a run worktree: the script is resolved relative to the working
    /// directory, which is the linked worktree rather than the main checkout. Use this when a test
    /// runs the verify command inside a worktree; <see cref="VerifyCommandLine"/> points at the
    /// main checkout's script on purpose.
    /// </summary>
    public string WorktreeVerifyCommandLine => OperatingSystem.IsWindows()
        ? "call verify.cmd"
        : "sh './verify.sh'";

    /// <summary>Runs git in the repository and returns its exit code and output without throwing on failure.</summary>
    public CommandResult RunGit(params string[] arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return Execute("git", arguments, Path, includeGitDates: true);
    }

    /// <summary>
    /// Writes a UTF-8 file relative to the repository root and returns its absolute path.
    /// Paths that escape the repository are rejected.
    /// </summary>
    public string WriteFile(string relativePath, string content)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ArgumentException("A relative path is required.", nameof(relativePath));
        }

        ArgumentNullException.ThrowIfNull(content);

        var fullPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(Path, relativePath));
        var relative = System.IO.Path.GetRelativePath(Path, fullPath);
        if (relative == ".." ||
            relative.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            System.IO.Path.IsPathRooted(relative))
        {
            throw new ArgumentException($"'{relativePath}' resolves outside the repository.", nameof(relativePath));
        }

        var directory = System.IO.Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(fullPath, content);
        return fullPath;
    }

    /// <summary>Stages all changes and commits them. Returns the failing git result when nothing was committed.</summary>
    public CommandResult Commit(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            throw new ArgumentException("A commit message is required.", nameof(message));
        }

        var add = RunGit("add", "--all");
        return add.Succeeded ? RunGit("commit", "-m", message) : add;
    }

    /// <summary>
    /// Creates a disposable bare repository inside <c>.git</c> and registers it as <c>origin</c>.
    /// Keeping it inside the git directory means it never dirties the checkout, and it is removed
    /// with the fixture. The caller pushes the refs it wants the remote to expose.
    /// </summary>
    public string AddBareOrigin()
    {
        var remotePath = System.IO.Path.Combine(
            Path,
            ".git",
            "toy-origin-" + Guid.NewGuid().ToString("N") + ".git");

        RequireSuccess(RunGit("init", "--bare", remotePath), "git init --bare origin");
        RequireSuccess(RunGit("remote", "add", "origin", remotePath), "git remote add origin");
        return remotePath;
    }

    /// <summary>Pushes a local commit to a branch on the fixture's bare <c>origin</c>.</summary>
    public CommandResult PushToOrigin(string commitSha, string branch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commitSha);
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        return RunGit("push", "origin", $"{commitSha}:refs/heads/{branch}");
    }

    /// <summary>Deletes a branch from the fixture's bare <c>origin</c>.</summary>
    public CommandResult DeleteOriginBranch(string branch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        return RunGit("push", "origin", "--delete", $"refs/heads/{branch}");
    }

    /// <summary>Refreshes the remote-tracking refs from the fixture's bare <c>origin</c>.</summary>
    public CommandResult FetchOrigin() => RunGit("fetch", "--prune", "origin");

    /// <summary>Runs the OS-specific verify script with the repository root as the working directory.</summary>
    public CommandResult RunVerify()
    {
        return OperatingSystem.IsWindows()
            ? Execute("cmd.exe", ["/c", "call", VerifyCommand], Path, includeGitDates: false)
            : Execute("/bin/sh", [VerifyCommand], Path, includeGitDates: false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        try
        {
            if (Directory.Exists(Path))
            {
                ClearAttributes(Path);
                Directory.Delete(Path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            // Best effort: a leftover temp directory must not fail a test.
        }
    }

    private static void ClearAttributes(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            ReturnSpecialDirectories = false
        };

        foreach (var entry in Directory.EnumerateFileSystemEntries(root, "*", options))
        {
            TrySetNormalAttributes(entry);
        }

        TrySetNormalAttributes(root);
    }

    private static void TrySetNormalAttributes(string path)
    {
        try
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException)
        {
            // The entry vanished or is locked; the delete below reports it if fatal.
        }
    }

    private void Initialize()
    {
        RequireSuccess(
            RunGit("init", "--initial-branch", BaseBranch, $"--object-format={ObjectFormat}"),
            "git init");
        RequireSuccess(RunGit("config", "user.name", GitIdentityName), "git config user.name");
        RequireSuccess(RunGit("config", "user.email", GitIdentityEmail), "git config user.email");
        RequireSuccess(RunGit("config", "commit.gpgsign", "false"), "git config commit.gpgsign");
        RequireSuccess(RunGit("config", "core.autocrlf", "false"), "git config core.autocrlf");

        WriteFile(
            "README.md",
            "# Toy repository\n\nDeterministic git fixture for AgentAtrium supervisor tests.\n");

        WriteFile(
            "verify.sh",
            """
            #!/bin/sh
            # Toy verification: succeeds only when verified.marker exists next to this script.
            set -eu
            here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
            if [ -f "$here/verified.marker" ]; then
                echo "verified"
                exit 0
            fi

            echo "missing verified.marker" >&2
            exit 1

            """);

        WriteFile(
            "verify.cmd",
            """
            @echo off
            setlocal
            if exist "%~dp0verified.marker" (
              echo verified
              exit /b 0
            )
            >&2 echo missing verified.marker
            exit /b 1

            """);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                System.IO.Path.Combine(Path, "verify.sh"),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        RequireSuccess(Commit(InitialCommitMessage), "initial commit");
    }

    private static string QuoteForPosixShell(string value) => "'" + value.Replace("'", "'\\''") + "'";

    private static void RequireSuccess(CommandResult result, string operation)
    {
        if (!result.Succeeded)
        {
            throw new InvalidOperationException($"{operation} failed: {result}");
        }
    }

    private static CommandResult Execute(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        bool includeGitDates)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GIT_PAGER"] = "cat";
        startInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        startInfo.Environment["LC_ALL"] = "C";
        startInfo.Environment["LANG"] = "C";
        if (includeGitDates)
        {
            startInfo.Environment["GIT_AUTHOR_DATE"] = FixedGitDate;
            startInfo.Environment["GIT_COMMITTER_DATE"] = FixedGitDate;
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start '{fileName}'.");

        process.StandardInput.Close();

        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(ProcessTimeoutMilliseconds))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // The process ended between the timeout and the kill.
            }

            throw new InvalidOperationException(
                $"'{fileName} {string.Join(' ', arguments)}' timed out after {ProcessTimeoutMilliseconds} ms.");
        }

        Task.WaitAll(standardOutput, standardError);
        return new CommandResult(process.ExitCode, standardOutput.Result, standardError.Result);
    }
}
