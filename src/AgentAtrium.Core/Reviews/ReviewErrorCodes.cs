namespace AgentAtrium.Core.Reviews;

/// <summary>
/// Stable reviewer error codes and the classification the review policy uses. A reviewer session
/// that never ran because the worker/OpenCode lane timed out or was unavailable is an
/// infrastructure failure: the completed run is kept in Review and the reviewer is retried on the
/// separate infrastructure budget instead of returning the builder's work to the queue.
/// </summary>
public static class ReviewErrorCodes
{
    /// <summary>Creating the reviewer session failed at the worker/OpenCode lane.</summary>
    public const string InfrastructureFailed = "ReviewInfrastructureFailed";

    /// <summary>The reviewer session did not become idle before the configured deadline.</summary>
    public const string Timeout = "ReviewTimeout";

    /// <summary>The wait call failed at the worker/OpenCode lane.</summary>
    public const string OpenCodeFailed = "ReviewOpenCodeFailed";

    /// <summary>The reviewer result could not be collected through the worker lane.</summary>
    public const string EvidenceFailed = "ReviewEvidenceFailed";

    /// <summary>Another process or tick holds the run's durable reviewer attempt.</summary>
    public const string InProgress = "ReviewInProgress";

    /// <summary>The durable reviewer claim was lost before a verdict could be persisted.</summary>
    public const string ClaimLost = "ReviewClaimLost";

    public static bool IsInfrastructure(string? code) =>
        code is InfrastructureFailed or Timeout or OpenCodeFailed or EvidenceFailed;
}
