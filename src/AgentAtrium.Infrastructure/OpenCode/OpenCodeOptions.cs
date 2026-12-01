namespace AgentAtrium.Infrastructure.OpenCode;

public sealed class OpenCodeOptions
{
    public string BaseUrl { get; set; } = "http://127.0.0.1:4096";
    public int TimeoutSeconds { get; set; } = 3;
}
