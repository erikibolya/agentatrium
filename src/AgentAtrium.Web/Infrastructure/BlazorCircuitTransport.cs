using Microsoft.AspNetCore.SignalR;

namespace AgentAtrium.Web.Infrastructure;

/// <summary>
/// The Blazor Server circuit's inbound message limit.
///
/// A clipboard paste crosses the circuit as one interop call carrying the file's base64 text.
/// base64 inflates the payload by 4/3, and the intake accepts up to
/// <c>TaskIntakeService.MaxTotalAttachmentBytes</c> (10 MB) per paste, so a realistic screenshot or
/// a file above the 5 MB prompt is far larger than the SignalR default of 32 KB. With the default
/// the circuit is torn down before the component can attach the file or report the limit; the paste
/// is lost and the page logs <c>Connection disconnected with error</c>.
///
/// The limit is a ceiling, not a promise: the component still rejects anything over the per-file
/// and total limits, and the bridge never sends a payload larger than the clipboard handed it.
/// 32 MB holds the base64 form of the 10 MB total budget with room for a single over-limit file,
/// which is what lets the 5 MB and 10 MB prompts reach the user.
/// </summary>
public static class BlazorCircuitTransport
{
    /// <summary>The circuit receive limit in bytes: 32 MB.</summary>
    public const long MaximumReceiveMessageSize = 32 * 1024 * 1024;

    /// <summary>
    /// Applies the receive limit to the Blazor hub. <see cref="HubOptions.MaximumReceiveMessageSize"/>
    /// has a non-null 32 KB default, so the value is assigned rather than left nullable.
    /// </summary>
    public static void ConfigureHubOptions(HubOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.MaximumReceiveMessageSize = MaximumReceiveMessageSize;
    }
}
