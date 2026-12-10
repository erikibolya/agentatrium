using System.Security.Cryptography;

namespace AgentAtrium.Core.Design;

/// <summary>
/// The one content hash for a rendered design variant. The artifact store, the worker design
/// result and the handoff all use it, so a hash computed on a worker can be compared with the
/// server-side stored artifact without a second definition drifting.
/// </summary>
public static class DesignContentHash
{
    public static string Compute(byte[] html, byte[] css, byte[] component)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendPart(hash, html);
        AppendPart(hash, css);
        AppendPart(hash, component);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public static string Compute(string html, string css, string? component) =>
        Compute(
            System.Text.Encoding.UTF8.GetBytes(html),
            System.Text.Encoding.UTF8.GetBytes(css),
            System.Text.Encoding.UTF8.GetBytes(component ?? string.Empty));

    private static void AppendPart(IncrementalHash hash, byte[] content)
    {
        Span<byte> length = stackalloc byte[8];
        BitConverter.TryWriteBytes(length, (long)content.Length);
        hash.AppendData(length);
        hash.AppendData(content);
    }
}
