namespace AgentAtrium.Infrastructure.OpenCode;

public sealed class OpenCodeOptions
{
    public string BaseUrl { get; set; } = "http://127.0.0.1:4096";
    public int TimeoutSeconds { get; set; } = 3;
    public string EventPath { get; set; } = "/event";
    public int ReconnectBaseDelayMs { get; set; } = 500;
    public int ReconnectMaxDelayMs { get; set; } = 15000;
}
