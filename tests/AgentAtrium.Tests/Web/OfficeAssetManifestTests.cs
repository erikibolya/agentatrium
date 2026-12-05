using System.Security.Cryptography;
using System.Text.Json;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The office scene is a committed asset contract. These tests keep the v2 manifest, the
/// third-party credit and every composed PNG in sync.
/// </summary>
public sealed class OfficeAssetManifestTests
{
    [Fact]
    public void Manifest_RecordsThePackCreditAndEveryCommittedAsset()
    {
        var manifestPath = RepoPath("src/AgentAtrium.Web/wwwroot/office/office-assets.json");
        using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var root = document.RootElement;

        Assert.Equal("AgentAtrium Office Pack", root.GetProperty("pack").GetString());
        Assert.Equal("2.0.0", root.GetProperty("version").GetString());
        Assert.Contains("Coppercrumb", root.GetProperty("credit").GetString());
        Assert.Contains("coppercrumb.itch.io/cozy-office-workplace", root.GetProperty("credit").GetString());
        Assert.Contains("Coppercrumb", root.GetProperty("licence").GetString());
        Assert.Equal("web/tools/import-coppercrumb-assets.py", root.GetProperty("source").GetString());

        var files = root.GetProperty("files").EnumerateArray().ToDictionary(
            file => file.GetProperty("file").GetString()!,
            file => file);

        foreach (var expected in new[]
                 {
                     "room-shell.png", "characters.png", "desk.png", "chair.png", "sofa.png",
                     "bookshelf.png", "plant.png", "coffee-table.png", "coffee-machine.png",
                     "counter.png", "fridge.png", "vending-machine.png", "water-cooler.png",
                     "whiteboard.png", "meeting-table.png", "table-tennis.png", "window.png",
                     "clock.png"
                 })
        {
            Assert.True(files.ContainsKey(expected), $"Manifest is missing {expected}.");
        }

        foreach (var (name, file) in files)
        {
            var path = RepoPath($"src/AgentAtrium.Web/wwwroot/office/{name}");
            Assert.True(File.Exists(path), $"Missing office asset {name}.");

            var (width, height) = ReadPngSize(path);
            Assert.Equal(file.GetProperty("width").GetInt32(), width);
            Assert.Equal(file.GetProperty("height").GetInt32(), height);
            Assert.Equal(
                file.GetProperty("sha256").GetString(),
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant());
        }

        // The live canvas draws the 16 px desk sprite at 2x; keep the source contract visible.
        Assert.Equal(48, files["desk.png"].GetProperty("width").GetInt32());
        Assert.Equal(32, files["desk.png"].GetProperty("height").GetInt32());
        Assert.Equal(1440, files["room-shell.png"].GetProperty("width").GetInt32());
        Assert.Equal(480, files["characters.png"].GetProperty("width").GetInt32());
    }

    [Fact]
    public void Docs_CreditThePackAndRecordTheLicence()
    {
        var assets = ReadRepoFile("docs/OFFICE_ASSETS.md");
        Assert.Contains("Coppercrumb", assets);
        Assert.Contains("coppercrumb.itch.io/cozy-office-workplace", assets);
        Assert.Contains("not redistributed", assets, StringComparison.OrdinalIgnoreCase);

        var notices = ReadRepoFile("THIRD_PARTY_NOTICES.md");
        Assert.Contains("Coppercrumb", notices);
        Assert.Contains("coppercrumb.itch.io/cozy-office-workplace", notices);

        var registry = ReadRepoFile("docs/ASSET_LICENCES.md");
        Assert.Contains("coppercrumb-office", registry);
        Assert.Contains("LicenseRef-Coppercrumb-Purchased", registry);
    }

    private static (int Width, int Height) ReadPngSize(string path)
    {
        var bytes = File.ReadAllBytes(path);
        Assert.True(bytes.Length >= 24, $"{path} is not a PNG.");
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, bytes[..8]);

        var width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
        var height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
        return (width, height);
    }

    private static string ReadRepoFile(string relativePath) => File.ReadAllText(RepoPath(relativePath));

    private static string RepoPath(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "AgentAtrium.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return Path.Combine(
            directory!.FullName,
            relativePath.Replace('/', Path.DirectorySeparatorChar));
    }
}
