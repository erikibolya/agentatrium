namespace AgentAtrium.Core.Domain;

/// <summary>
/// How the platform publishes reviewer-approved local default commits to the remote auto-sync
/// pull request. It never changes the local review/merge/verify path; it only controls when
/// <c>ProjectSyncService</c> opens or supersedes the auto-sync PR.
/// </summary>
public enum PublishPolicy
{
    /// <summary>
    /// The historical behavior: publish whenever the local default is ahead of its remote and the
    /// project is quiet. One task or small burst produces one auto-sync pull request.
    /// </summary>
    Stable,

    /// <summary>
    /// Batch multiple reviewed commits into one auto-sync pull request. Publish only when the
    /// pending commit count, oldest pending commit age, deterministic idle flush, or a human
    /// "Publish now" request fires.
    /// </summary>
    Rapid
}

/// <summary>
/// The validated bounds and defaults for the project-level auto-sync publish policy. The defaults
/// are deliberately stable/safe; thresholds are per project and persisted in PostgreSQL.
/// </summary>
public static class PublishPolicyRules
{
    public const int DefaultBatchMinCommits = 5;
    public const int MinBatchMinCommits = 1;
    public const int MaxBatchMinCommits = 100;

    public const int DefaultBatchMaxAgeMinutes = 60;
    public const int MinBatchMaxAgeMinutes = 1;
    public const int MaxBatchMaxAgeMinutes = 1440;

    public static int NormalizeMinCommits(int value) =>
        value <= 0 ? DefaultBatchMinCommits :
        Math.Clamp(value, MinBatchMinCommits, MaxBatchMinCommits);

    public static int NormalizeMaxAgeMinutes(int value) =>
        value <= 0 ? DefaultBatchMaxAgeMinutes :
        Math.Clamp(value, MinBatchMaxAgeMinutes, MaxBatchMaxAgeMinutes);

    public static bool IsValidMinCommits(int value) =>
        value is >= MinBatchMinCommits and <= MaxBatchMinCommits;

    public static bool IsValidMaxAgeMinutes(int value) =>
        value is >= MinBatchMaxAgeMinutes and <= MaxBatchMaxAgeMinutes;

    public static string DisplayName(PublishPolicy policy) => policy.ToString();
}
