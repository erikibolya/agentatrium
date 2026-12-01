using System.Net;

namespace AgentAtrium.Core.OpenCode;

/// <summary>Base type for failures raised by the OpenCode run API.</summary>
public abstract class OpenCodeException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>
/// OpenCode could not be reached, returned a server error, or the connection failed.
/// The supervisor may retry the call or stop the loop; the session state is unknown.
/// </summary>
public sealed class OpenCodeUnavailableException(
    string message,
    HttpStatusCode? statusCode = null,
    Exception? innerException = null)
    : OpenCodeException(message, innerException)
{
    public HttpStatusCode? StatusCode { get; } = statusCode;
}

/// <summary>
/// OpenCode answered with an unexpected status or a body that does not match the contract.
/// The raw response body is kept for logs and diagnostics.
/// </summary>
public sealed class OpenCodeProtocolException(
    string message,
    HttpStatusCode? statusCode = null,
    string? responseBody = null,
    Exception? innerException = null)
    : OpenCodeException(message, innerException)
{
    public HttpStatusCode? StatusCode { get; } = statusCode;

    public string? ResponseBody { get; } = responseBody;
}

/// <summary>The session did not stop running before the caller's deadline.</summary>
public sealed class OpenCodeTimeoutException(string message, DateTimeOffset deadline)
    : OpenCodeException(message)
{
    public DateTimeOffset Deadline { get; } = deadline;
}
