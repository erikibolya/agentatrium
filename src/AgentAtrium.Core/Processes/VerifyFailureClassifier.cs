using System.Text.RegularExpressions;

namespace AgentAtrium.Core.Processes;

/// <summary>The disposition of one failed verify command.</summary>
public enum VerifyFailureClass
{
    /// <summary>The command succeeded; there is nothing to classify.</summary>
    Succeeded,

    /// <summary>
    /// The task never got a fair verify attempt: the worker/OpenCode lane disappeared, the verify
    /// command timed out, or an orphaned test host kept a worktree DLL locked so the build could
    /// not copy it. This is retried on the infrastructure budget and does not spend an agent
    /// attempt.
    /// </summary>
    Infrastructure,

    /// <summary>A real compile, build or test failure that belongs to the task.</summary>
    VerifyFailed
}

/// <summary>
/// Classifies a failed verify command before the supervisor persists it. A stale <c>testhost</c>
/// keeps a run worktree's <c>bin</c> DLL open, so the next build fails while MSBuild copies it
/// (MSB3026/MSB3027). That failure says nothing about the code the builder wrote: the lock is
/// infrastructure and the task must go back to Ready without spending an agent attempt. The same
/// is true when the worker lane vanished before it could run the command or the command timed out.
/// </summary>
/// <remarks>
/// Only the MSBuild copy-lock diagnostic, the timeout and the worker-lane marker are
/// infrastructure. A compiler error, a failing test, or any other run failure stays
/// <see cref="VerifyFailureClass.VerifyFailed"/> so the builder receives the real feedback.
/// Keeping this classification in Core lets the executor and the tests share one definition
/// instead of matching strings in two places.
/// </remarks>
public static class VerifyFailureClassifier
{
    /// <summary>MSBuild's "could not copy because the file is locked" warning/error code.</summary>
    public const string LockCopyCode = "MSB3026";

    /// <summary>MSBuild's "could not copy the file" error code.</summary>
    public const string LockCopyErrorCode = "MSB3027";

    /// <summary>Marker used by the persisted-failure classifier for an MSB3026 lock.</summary>
    public const string Msb3026Marker = LockCopyCode;

    /// <summary>Marker used by the persisted-failure classifier for an MSB3027 lock.</summary>
    public const string Msb3027Marker = LockCopyErrorCode;

    /// <summary>True when the command result is a stale testhost/DLL lock.</summary>
    public static bool IsStaleTestHostLock(CommandResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return IsStaleTestHostLock(result.Stdout, result.Stderr);
    }

    /// <summary>
    /// True when either stream carries an actual MSBuild copy-lock diagnostic (an
    /// <c>error</c>/<c>warning MSB3026</c> or <c>MSB3027</c> line in the English or Czech MSBuild
    /// locale saying it could not copy a build output file) and no genuine compile or test
    /// failure is present. A mere mention of the codes inside test output, assertion text or
    /// theory data is not a lock, and a failing test (English or Czech vstest output) wins over a
    /// lock warning/error that accompanies it.
    /// </summary>
    public static bool IsStaleTestHostLock(string? stdout, string? stderr) =>
        (ContainsLockDiagnostic(stdout) || ContainsLockDiagnostic(stderr)) &&
        !HasRealFailureEvidence(stdout) &&
        !HasRealFailureEvidence(stderr);

    /// <summary>
    /// True when verify output names a recognized MSBuild copy lock (MSB3026/MSB3027), which
    /// happens when a stale test host still holds a worktree DLL. Also accepts the persisted
    /// combined feedback; a failing test that merely mentions a code is not a lock.
    /// </summary>
    public static bool IsLockedWorktreeOutput(string? output) =>
        IsStaleTestHostLock(output, null);

    /// <summary>Classifies one verify command result.</summary>
    public static VerifyFailureClass Classify(CommandResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.Succeeded)
        {
            return VerifyFailureClass.Succeeded;
        }

        // A worker or OpenCode lane that disappeared before the command could run, a timeout,
        // and a stale testhost holding a worktree DLL are all infrastructure: the task never got
        // its verify attempt and retries on the infrastructure budget.
        if (result.InfrastructureFailure ||
            result.TimedOut ||
            IsStaleTestHostLock(result))
        {
            return VerifyFailureClass.Infrastructure;
        }

        return VerifyFailureClass.VerifyFailed;
    }

    /// <summary>
    /// The precise reason written to <c>Run.FailureReason</c> for a classified failure. A success
    /// returns null because no failure reason is written.
    /// </summary>
    public static AgentAtrium.Core.Domain.RunFailureReason? FailureReason(
        VerifyFailureClass classification) => classification switch
    {
        VerifyFailureClass.Infrastructure => AgentAtrium.Core.Domain.RunFailureReason.Infrastructure,
        VerifyFailureClass.VerifyFailed => AgentAtrium.Core.Domain.RunFailureReason.VerifyFailed,
        _ => null
    };

    // An MSBuild diagnostic line, optionally prefixed by its origin (path(line,col):), whose
    // severity/code is MSB3026/MSB3027 and whose message is the copy failure. MSBuild localizes
    // the message (this host runs cs-CZ), while the severity and code stay English:
    //   error MSB3027: Could not copy "obj\x.dll" to "bin\x.dll". ...
    //   error MSB3027: Soubor obj\x.dll nelze zkopírovat do umístění bin\x.dll. ...
    // Arbitrary text that just names a code never matches.
    private static readonly Regex LockDiagnostic = new(
        @"^[ \t]*(?:[^\r\n]*\(\d+,\d+\):[ \t]*)?(?:error|warning)[ \t]+(?:MSB3026|MSB3027)[ \t]*:[ \t]*(?:Could not copy[ \t]+""[^""\r\n]+""(?:[ \t]+to[ \t]+""[^""\r\n]+"")?|Soubor[ \t]+\S[^\r\n]*?[ \t]+nelze zkopírovat do umístění[ \t]+\S)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A real test-suite failure summary or failing test line from vstest/dotnet test/xUnit in
    // English or Czech (the host prints "Neúspěšné! - Neúspěšné: N" and "Neúspěšné <test>").
    private static readonly Regex TestFailure = new(
        @"^[ \t]*(?:Failed![ \t]*-?[ \t]*Failed:[ \t]*\d+|Failed[ \t]+\S+\.\S+|Neúspěšné![ \t]*-?[ \t]*Neúspěšné:[ \t]*\d+|Neúspěšné[ \t]+\S+\.\S+|\[FAIL\]|Test Run Failed\.)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A compiler error from a real source failure (never an MSBuild copy-lock code).
    private static readonly Regex CompilerError = new(
        @"(?:^|:[ \t]*)error[ \t]+(?:CS|BC|FS)\d+[ \t]*:",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool ContainsLockDiagnostic(string? text) =>
        !string.IsNullOrEmpty(text) && LockDiagnostic.IsMatch(text);

    private static bool HasRealFailureEvidence(string? text) =>
        !string.IsNullOrEmpty(text) &&
        (TestFailure.IsMatch(text) || CompilerError.IsMatch(text));
}
