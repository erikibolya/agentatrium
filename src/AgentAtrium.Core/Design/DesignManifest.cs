using System.Text.Json;

namespace AgentAtrium.Core.Design;

/// <summary>
/// The only entry point a design run reads. The manifest names the variants and the files the
/// Designer wrote inside the study folder; nothing outside that folder is referenced.
/// </summary>
public sealed class DesignManifest
{
    /// <summary>The study id; the adapter rejects a manifest for another study.</summary>
    public string? Study { get; set; }

    /// <summary>Optional adapter hint; <c>blazor-static</c> or <c>static-html</c>.</summary>
    public string? Kind { get; set; }

    public List<DesignManifestVariant> Variants { get; set; } = [];

    public static DesignManifest? TryRead(string json, out string? error)
    {
        error = null;
        try
        {
            var manifest = JsonSerializer.Deserialize<DesignManifest>(
                json,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    PropertyNameCaseInsensitive = true,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });

            if (manifest is null)
            {
                error = "The manifest is empty.";
                return null;
            }

            return manifest;
        }
        catch (JsonException ex)
        {
            error = "The manifest is not valid JSON: " + ex.Message;
            return null;
        }
    }
}

/// <summary>One variant entry in the design manifest.</summary>
public sealed class DesignManifestVariant
{
    /// <summary>Stable short id used in the rendered document marker.</summary>
    public string? Id { get; set; }

    public string? Name { get; set; }
    public string? Rationale { get; set; }

    /// <summary>Blazor variant: the Razor component path.</summary>
    public string? Component { get; set; }

    /// <summary>Static HTML fallback: the hand-written HTML file path.</summary>
    public string? Html { get; set; }

    /// <summary>Optional design-only stylesheet appended to the real Tailwind CSS.</summary>
    public string? Css { get; set; }

    public List<string>? Viewports { get; set; }
}
