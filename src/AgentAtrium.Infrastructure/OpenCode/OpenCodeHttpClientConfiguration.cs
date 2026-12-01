using System.Net.Http.Headers;
using System.Text;

namespace AgentAtrium.Infrastructure.OpenCode;

/// <summary>
/// The single implementation every OpenCode HttpClient uses to resolve its base address,
/// timeout and HTTP Basic auth. The health, event-stream and run-api clients must all call
/// <see cref="Configure"/> so auth behaviour cannot drift between them.
/// </summary>
public static class OpenCodeHttpClientConfiguration
{
    /// <summary>
    /// Applies the shared OpenCode client settings. A blank password leaves the client
    /// unauthenticated so local servers keep working; any other password sends
    /// <c>Authorization: Basic ...</c> on every request, including the SSE stream.
    /// </summary>
    public static void Configure(OpenCodeOptions options, HttpClient client, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(client);

        client.BaseAddress = new Uri(options.BaseUrl);
        client.Timeout = timeout;

        // Assign even when null so a reused client cannot keep an Authorization header after a
        // configuration change to an empty password.
        client.DefaultRequestHeaders.Authorization = CreateAuthorizationHeader(options);
    }

    /// <summary>
    /// Builds the Basic auth header value, or <see langword="null"/> when no password is
    /// configured. The value contains the secret and must never be logged or persisted.
    /// </summary>
    public static AuthenticationHeaderValue? CreateAuthorizationHeader(OpenCodeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrEmpty(options.Password))
        {
            return null;
        }

        var username = string.IsNullOrEmpty(options.Username)
            ? OpenCodeOptions.DefaultUsername
            : options.Username;
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{options.Password}"));
        return new AuthenticationHeaderValue("Basic", token);
    }
}
