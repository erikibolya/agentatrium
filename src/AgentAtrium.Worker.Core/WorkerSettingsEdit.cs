using AgentAtrium.Core.Workers;

namespace AgentAtrium.Worker.Core;

/// <summary>
/// The connection fields the tray Settings form edits. It is applied to a copy of the stored
/// <see cref="WorkerConfig"/>, so a normal save changes exactly these fields and keeps every
/// setting the form does not show — in particular <see cref="WorkerConfig.UpdateSourcePath"/> and
/// <see cref="WorkerConfig.UpdateInstallDirectory"/>, which the platform-triggered self-update
/// depends on. Rebuilding the config from the form fields would silently erase them.
/// </summary>
public sealed record WorkerSettingsEdit(
    string ServerUrl,
    string Token,
    string RepoRoot,
    string OpenCodeUrl,
    string OpenCodeUsername,
    string OpenCodePassword,
    int HeartbeatSeconds,
    int OpenCodeConcurrency,
    IReadOnlyList<WorkerPathMapping> PathMappings)
{
    /// <summary>Applies the edited connection fields onto a clone of the stored configuration.</summary>
    public WorkerConfig ApplyTo(WorkerConfig existing)
    {
        ArgumentNullException.ThrowIfNull(existing);

        var config = existing.Clone();
        config.ServerUrl = ServerUrl.Trim();
        config.Token = Token.Trim();
        config.RepoRoot = RepoRoot.Trim();
        config.OpenCodeUrl = OpenCodeUrl.Trim();
        config.OpenCodeUsername = OpenCodeUsername.Trim();
        config.OpenCodePassword = OpenCodePassword;
        config.HeartbeatSeconds = HeartbeatSeconds;
        config.OpenCodeConcurrency = OpenCodeConcurrency;
        config.PathMappings = PathMappings
            .Where(mapping =>
                !string.IsNullOrWhiteSpace(mapping.ServerPrefix) &&
                !string.IsNullOrWhiteSpace(mapping.LocalPrefix))
            .Select(mapping => new WorkerPathMapping(
                mapping.ServerPrefix.Trim(),
                mapping.LocalPrefix.Trim()))
            .ToList();
        return config;
    }
}
