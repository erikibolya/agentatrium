using System.Net;

namespace AgentAtrium.Infrastructure.OpenCode;

/// <summary>
/// A non-retryable failure of the OpenCode event stream, for example an invalid
/// base URL (404) or missing credentials (401/403).
/// </summary>
public sealed class OpenCodeEventStreamException : Exception
{
    public OpenCodeEventStreamException(string message, HttpStatusCode? statusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode? StatusCode { get; }
}
