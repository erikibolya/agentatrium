namespace AgentAtrium.Infrastructure.OpenCode;

public sealed class OpenCodeOptions
{
    public const string DefaultEventPath = "/event";

    public string BaseUrl { get; set; } = "http://127.0.0.1:4096";
    public int TimeoutSeconds { get; set; } = 3;
    public string EventPath { get; set; } = DefaultEventPath;
    public int ReconnectBaseDelayMs { get; set; } = 500;
    public int ReconnectMaxDelayMs { get; set; } = 15000;
}
