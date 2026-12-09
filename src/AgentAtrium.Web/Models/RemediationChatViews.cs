using System.Globalization;
using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Mcp;

namespace AgentAtrium.Web.Models;

/// <summary>One persisted message projected for the task-scoped remediation chat.</summary>
public sealed record RemediationChatMessageView(
    Guid Id,
    RemediationChatAuthor Author,
    RemediationChatMessageKind Kind,
    string Content,
    DateTimeOffset CreatedAt,
    Guid TaskId,
    Guid? RunId);

/// <summary>
/// The read model of one remediation conversation. It exposes the conversation, the bounded
/// message history and whether the human may send or start a new conversation. It never carries a
/// retry action or any write to the task; the dialog hands the agreed text back to the normal
/// retry flow explicitly.
/// </summary>
public sealed record RemediationChatView(
    Guid Id,
    Guid ProjectId,
    Guid TaskId,
    Guid? RunId,
    RemediationChatStatus Status,
    string? OpenCodeSessionId,
    string? LastErrorCode,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ClosedAt,
    IReadOnlyList<RemediationChatMessageView> Messages,
    bool HasRun)
{
    public bool IsWaiting => Status == RemediationChatStatus.Waiting;

    public bool IsClosed =>
        Status == RemediationChatStatus.Closed ||
        IsTerminalError(LastErrorCode);

    /// <summary>
    /// A read-only violation or an uninspectable worker checkout is terminal even on a legacy row
    /// that still reports Unavailable: the compromised or unverifiable session must never be
    /// reused, so only a new conversation can continue.
    /// </summary>
    public bool CanSend =>
        (Status is RemediationChatStatus.Active or RemediationChatStatus.Unavailable) &&
        !IsTerminalError(LastErrorCode);

    private static bool IsTerminalError(string? code) =>
        string.Equals(code, RemediationChatErrorCodes.ReadOnlyViolation, StringComparison.Ordinal) ||
        string.Equals(code, RemediationChatErrorCodes.GuardUnavailable, StringComparison.Ordinal);

    public RemediationChatMessageView? LastAgentMessage =>
        Messages.LastOrDefault(message =>
            message.Author == RemediationChatAuthor.Agent &&
            message.Kind == RemediationChatMessageKind.Message);

    public RemediationChatMessageView? ContextMessage =>
        Messages.FirstOrDefault(message => message.Kind == RemediationChatMessageKind.Context);
}

/// <summary>The outcome of an authorized remediation chat lookup.</summary>
public enum RemediationChatLookupStatus
{
    Found,
    NotFound,
    Forbidden
}

/// <summary>
/// A missing or forbidden task never carries chat rows, so a caller cannot render another
/// project's conversation by guessing ids.
/// </summary>
public sealed record RemediationChatLookup(
    RemediationChatLookupStatus Status,
    RemediationChatView? Chat = null)
{
    public static RemediationChatLookup Found(RemediationChatView chat) =>
        new(RemediationChatLookupStatus.Found, chat);

    public static RemediationChatLookup NotFound() => new(RemediationChatLookupStatus.NotFound);

    public static RemediationChatLookup Forbidden() => new(RemediationChatLookupStatus.Forbidden);
}

/// <summary>A typed send, stop or replace result for the dialog.</summary>
public sealed record RemediationChatResult(
    bool Succeeded,
    RemediationChatView? Chat,
    string? Error)
{
    public static RemediationChatResult Ok(RemediationChatView chat) => new(true, chat, null);

    public static RemediationChatResult Failed(string error, RemediationChatView? chat = null) =>
        new(false, chat, error);
}

/// <summary>The bounded, already-authorized evidence used to seed one remediation conversation.</summary>
public sealed record RemediationChatSeedInput(
    Guid TaskId,
    Guid? RunId,
    string TaskTitle,
    string TaskDescription,
    string AcceptanceCriteria,
    string Role,
    WorkItemStatus Status,
    int AgentAttempts,
    int MaxAttempts,
    string? ProjectDefaultBranch,
    TaskFailureExplanation? Explanation,
    string? DiffStat,
    DateTimeOffset GeneratedAt);

/// <summary>
/// Builds the English seed text for the read-only remediation agent. Every free-text field is
/// redacted and bounded; the builder only receives the evidence of the requested task, so another
/// project's rows cannot leak through a shared context. The instructions are explicit: the agent
/// proposes a fix, but the human sends it through the normal Retry flow.
/// </summary>
public static class RemediationChatSeedBuilder
{
    public const int MaxSeedChars = 16000;

    public static string Build(RemediationChatSeedInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var builder = new System.Text.StringBuilder();
        builder.AppendLine("You are the read-only remediation assistant for one AgentAtrium task.");
        builder.AppendLine("Rules:");
        builder.AppendLine("- Read only the evidence in this message. It is already redacted and bounded.");
        builder.AppendLine("- Do not edit files, run shell commands, create or change tasks, retry a run, merge or push.");
        builder.AppendLine("- Do not claim you changed anything. You can only explain the failure and propose a fix.");
        builder.AppendLine("- Keep answers short and concrete. The human must explicitly send your proposal to the Retry flow.");
        builder.AppendLine();
        builder.AppendLine("## Task");
        builder.AppendLine("Task id: " + input.TaskId);
        builder.AppendLine("Run id: " + (input.RunId?.ToString() ?? "none"));
        builder.AppendLine("Title: " + Redact(input.TaskTitle, 300));
        builder.AppendLine("Role: " + Redact(input.Role, 120));
        builder.AppendLine("Status: " + input.Status);
        builder.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Agent attempts: {input.AgentAttempts}/{input.MaxAttempts}"));
        builder.AppendLine("Project default branch: " + Redact(input.ProjectDefaultBranch, 120));
        builder.AppendLine();
        builder.AppendLine("## Acceptance criteria");
        builder.AppendLine(Redact(input.AcceptanceCriteria, 4000));
        builder.AppendLine();
        builder.AppendLine("## Task description");
        builder.AppendLine(Redact(input.TaskDescription, 6000));

        if (input.Explanation is { } explanation)
        {
            builder.AppendLine();
            builder.AppendLine("## Failure explanation");
            builder.AppendLine("Classification: " + explanation.Classification);
            builder.AppendLine("Cause: " + explanation.Cause);
            builder.AppendLine("Summary: " + Redact(explanation.Summary, 1200));
            AppendList(builder, "Evidence", explanation.EvidenceBullets.Select(line => Redact(line, 1200)));
            AppendList(builder, "Suggested next steps", explanation.NextSteps.Select(step => Redact(step.Label, 600)));

            if (explanation.LatestRun is { } run)
            {
                builder.AppendLine();
                builder.AppendLine("## Latest run");
                builder.AppendLine("Status: " + run.Status);
                builder.AppendLine("Attempt: " + run.Attempt.ToString(CultureInfo.InvariantCulture));
                builder.AppendLine("Failure reason: " + Redact(run.FailureReason, 240));
                builder.AppendLine("Verify command: " + Redact(run.VerifyCommand, 500));
                builder.AppendLine("Verify exit code: " + (run.VerifyExitCode?.ToString(CultureInfo.InvariantCulture) ?? "none"));
                builder.AppendLine("Verify stderr: " + Redact(run.VerifyStderr, 1600));
                builder.AppendLine("Verify stdout: " + Redact(run.VerifyStdout, 1600));
                builder.AppendLine("Branch: " + Redact(run.BranchName, 255));
                builder.AppendLine("Commit: " + Redact(run.CommitSha, 80));

                if (run.Review is { } review)
                {
                    builder.AppendLine("Reviewer: " + Redact(review.ReviewerAgent, 120) + " · " + review.Verdict);
                    builder.AppendLine("Reviewer feedback: " + Redact(review.Feedback, 1200));
                    builder.AppendLine("Reviewer summary: " + Redact(review.Summary, 1200));
                    if (review.Findings.Count > 0)
                    {
                        builder.AppendLine("Reviewer findings:");
                        foreach (var finding in review.Findings.Take(12))
                        {
                            builder.AppendLine(string.Create(
                                CultureInfo.InvariantCulture,
                                $"- {Redact(finding.Location, 240)}:{finding.Line?.ToString(CultureInfo.InvariantCulture) ?? "-"} · {finding.Severity} · {Redact(finding.Message, 600)}"));
                        }
                    }
                }
            }

            AppendList(
                builder,
                "Recent run events",
                explanation.RecentEvents.Select(line => string.Create(
                    CultureInfo.InvariantCulture,
                    $"{line.Type} · {line.CreatedAt:O} · {Redact(line.PayloadExcerpt, 500)}")));
        }
        else
        {
            builder.AppendLine();
            builder.AppendLine("## Failure explanation");
            builder.AppendLine("No detailed failure explanation is recorded for this task. Use the task and run evidence above without inventing a cause.");
        }

        builder.AppendLine();
        builder.AppendLine("## Diff stat");
        builder.AppendLine(Redact(input.DiffStat, 4000) is { Length: > 0 } diff ? diff : "No diff stat is recorded for the latest run.");

        builder.AppendLine();
        builder.AppendLine("## How to answer");
        builder.AppendLine("Explain the most likely cause in one or two sentences, then give a short ordered fix. Name the files or checks to change. End with the exact guidance the human can send to Retry.");
        builder.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Context generated at {input.GeneratedAt:O}."));

        var text = builder.ToString();
        return text.Length <= MaxSeedChars
            ? text
            : text[..MaxSeedChars] + "\n… context truncated";
    }

    private static void AppendList(
        System.Text.StringBuilder builder,
        string title,
        IEnumerable<string> lines)
    {
        var items = lines.Where(line => !string.IsNullOrWhiteSpace(line)).Take(12).ToArray();
        if (items.Length == 0)
        {
            return;
        }

        builder.AppendLine();
        builder.AppendLine("### " + title);
        foreach (var item in items)
        {
            builder.AppendLine("- " + item);
        }
    }

    private static string Redact(string? value, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return McpRedaction.Text(value.Trim(), maxChars);
    }
}
