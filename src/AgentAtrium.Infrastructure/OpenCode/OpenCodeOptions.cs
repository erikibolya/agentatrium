namespace AgentAtrium.Infrastructure.OpenCode;

public sealed class OpenCodeOptions
{
    public const string DefaultEventPath = "/event";
    public const string DefaultUsername = "opencode";

    public string BaseUrl { get; set; } = "http://127.0.0.1:4096";

    /// <summary>
    /// HTTP Basic auth username for a password-protected OpenCode server. The published server
    /// default is <c>opencode</c>; a local unauthenticated server leaves <see cref="Password"/>
    /// empty and no Authorization header is sent.
    /// </summary>
    public string Username { get; set; } = DefaultUsername;

    /// <summary>
    /// HTTP Basic auth password. Empty means "no auth". Supply it from the environment or a
    /// secret file (<c>OpenCode__Password</c>); never commit it to an appsettings file.
    /// </summary>
    public string Password { get; set; } = string.Empty;

    public int TimeoutSeconds { get; set; } = 3;
    public string EventPath { get; set; } = DefaultEventPath;
    public int ReconnectBaseDelayMs { get; set; } = 500;
    public int ReconnectMaxDelayMs { get; set; } = 15000;

    /// <summary>
    /// Keeps the password out of logs and diagnostics. Options must never be logged with the
    /// secret, and this makes an accidental <c>{Options}</c> interpolation safe.
    /// </summary>
    public override string ToString() =>
        $"{nameof(OpenCodeOptions)} {{ BaseUrl = {BaseUrl}, Username = {Username}, " +
        $"Password = {(string.IsNullOrEmpty(Password) ? "<empty>" : "***")}, " +
        $"TimeoutSeconds = {TimeoutSeconds}, EventPath = {EventPath}, " +
        $"ReconnectBaseDelayMs = {ReconnectBaseDelayMs}, ReconnectMaxDelayMs = {ReconnectMaxDelayMs} }}";
}
