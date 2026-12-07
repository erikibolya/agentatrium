using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The office scene is a committed asset contract. These tests keep the v2 manifest, the
/// third-party credit and every composed PNG in sync.
/// </summary>
public sealed class OfficeAssetManifestTests
{
    private static readonly string[] ExpectedFiles =
    {
        "room-shell.png", "characters.png", "desk.png", "chair.png", "sofa.png",
        "bookshelf.png", "plant.png", "coffee-table.png", "coffee-machine.png",
        "counter.png", "fridge.png", "vending-machine.png", "water-cooler.png",
        "whiteboard.png", "meeting-table.png", "table-tennis.png", "window.png",
        "door.png", "copier.png", "server-rack.png", "monitor.png", "monitor-dual.png",
        "keyboard.png", "mouse-pad.png", "mug.png", "pen-cup.png", "phone.png",
        "papers.png", "monitor-typing.png", "monitor-dual-work.png", "coffee-brew.png",
        "water-bubbles.png", "copier-print.png", "server-blink.png", "clock.png"
    };

    [Fact]
    public void Manifest_RecordsThePackCreditAndEveryCommittedAsset()
    {
        var manifestPath = RepoPath("src/AgentAtrium.Web/wwwroot/office/office-assets.json");
        using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var root = document.RootElement;

        Assert.Equal("AgentAtrium Office Pack", root.GetProperty("pack").GetString());
        Assert.Equal("2.1.0", root.GetProperty("version").GetString());
        Assert.Contains("Coppercrumb", root.GetProperty("credit").GetString());
        Assert.Contains("coppercrumb.itch.io/cozy-office-workplace", root.GetProperty("credit").GetString());
        Assert.Contains("Coppercrumb", root.GetProperty("licence").GetString());
        Assert.Equal("web/tools/import-coppercrumb-assets.py", root.GetProperty("source").GetString());
        Assert.Equal(
            "web/tools/generate-office-assets.py --characters-only",
            root.GetProperty("characterSource").GetString());

        var files = root.GetProperty("files").EnumerateArray().ToDictionary(
            file => file.GetProperty("file").GetString()!,
            file => file);

        Assert.Equal(ExpectedFiles.OrderBy(name => name), files.Keys.OrderBy(name => name));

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

        // Every committed PNG is in the manifest: no loose or leftover scene art.
        var committed = Directory
            .GetFiles(RepoPath("src/AgentAtrium.Web/wwwroot/office"), "*.png")
            .Select(Path.GetFileName)
            .OrderBy(name => name)
            .ToArray();
        Assert.Equal(files.Keys.OrderBy(name => name), committed);

        // The live canvas draws the 16 px desk sprite at 2x; keep the source contract visible.
        Assert.Equal(48, files["desk.png"].GetProperty("width").GetInt32());
        Assert.Equal(32, files["desk.png"].GetProperty("height").GetInt32());
        Assert.Equal(1440, files["room-shell.png"].GetProperty("width").GetInt32());
        Assert.Equal(810, files["room-shell.png"].GetProperty("height").GetInt32());
        Assert.Equal(544, files["characters.png"].GetProperty("width").GetInt32());
        Assert.Equal(144, files["characters.png"].GetProperty("height").GetInt32());
    }

    [Fact]
    public void Manifest_RecordsSteppedAnimationFrameMetadata()
    {
        var manifestPath = RepoPath("src/AgentAtrium.Web/wwwroot/office/office-assets.json");
        using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var root = document.RootElement;

        var files = root.GetProperty("files").EnumerateArray().ToDictionary(
            file => file.GetProperty("file").GetString()!,
            file => file);

        var animations = root.GetProperty("animations").EnumerateArray().ToDictionary(
            animation => animation.GetProperty("id").GetString()!,
            animation => animation);

        var expected = new Dictionary<string, (int Width, int Height, int Count, int Fps)>
        {
            ["monitor-typing"] = (32, 16, 4, 6),
            ["monitor-dual-work"] = (48, 16, 4, 6),
            ["coffee-brew"] = (16, 32, 4, 5),
            ["water-bubbles"] = (16, 48, 4, 4),
            ["copier-print"] = (32, 48, 4, 4),
            ["server-blink"] = (32, 48, 4, 4)
        };

        Assert.Equal(expected.Keys.OrderBy(id => id), animations.Keys.OrderBy(id => id));

        foreach (var (id, spec) in expected)
        {
            var animation = animations[id];
            Assert.Equal($"{id}.png", animation.GetProperty("file").GetString());
            Assert.Equal(spec.Width, animation.GetProperty("frameWidth").GetInt32());
            Assert.Equal(spec.Height, animation.GetProperty("frameHeight").GetInt32());
            Assert.Equal(spec.Count, animation.GetProperty("frameCount").GetInt32());
            Assert.Equal(spec.Fps, animation.GetProperty("fps").GetInt32());
            Assert.InRange(animation.GetProperty("fps").GetInt32(), 4, 8);

            var sheet = files[$"{id}.png"];
            Assert.Equal(spec.Width * spec.Count, sheet.GetProperty("width").GetInt32());
            Assert.Equal(spec.Height, sheet.GetProperty("height").GetInt32());
        }
    }

    [Fact]
    public void Manifest_KeepsAllCharacterPosesIncludingOfflineAndError()
    {
        var manifestPath = RepoPath("src/AgentAtrium.Web/wwwroot/office/office-assets.json");
        using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var root = document.RootElement;
        var cell = root.GetProperty("characterCell");

        Assert.Equal(32, cell.GetProperty("width").GetInt32());
        Assert.Equal(48, cell.GetProperty("height").GetInt32());

        var poses = cell.GetProperty("poses").EnumerateArray()
            .Select(pose => pose.GetString()!)
            .ToArray();

        Assert.Equal(17, poses.Length);
        Assert.Contains("offline", poses);
        Assert.Contains("error", poses);
        foreach (var pose in new[]
                 {
                     "idle", "working-a", "working-b", "thinking", "waiting", "done",
                     "coffee", "newspaper-a", "newspaper-b", "table-tennis", "fridge",
                     "water-cooler", "window-gaze", "walk-a", "walk-b"
                 })
        {
            Assert.Contains(pose, poses);
        }
    }

    [Fact]
    public void SceneSource_ReferencesOnlyAssetsThatExistInTheManifest()
    {
        var manifestPath = RepoPath("src/AgentAtrium.Web/wwwroot/office/office-assets.json");
        using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var root = document.RootElement;

        var files = root.GetProperty("files").EnumerateArray()
            .Select(file => file.GetProperty("file").GetString()!)
            .ToHashSet(StringComparer.Ordinal);
        var animations = root.GetProperty("animations").EnumerateArray()
            .Select(animation => animation.GetProperty("id").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        var source = ReadRepoFile("web/src/office-pixel.ts");
        var referenced = new HashSet<string>(StringComparer.Ordinal);

        // addSprite(scene, current, "desk", ...)
        foreach (Match match in Regex.Matches(
                     source,
                     "addSprite\\(\\s*scene,\\s*current,\\s*\"([^\"]+)\""))
        {
            referenced.Add(match.Groups[1].Value);
        }

        // FURNITURE, DOORS and AMBIENT_MACHINES entries: { name: "door", ... }
        foreach (Match match in Regex.Matches(source, "\\{\\s*name:\\s*\"([^\"]+)\""))
        {
            referenced.Add(match.Groups[1].Value);
        }

        // current.textures.get("room-shell")
        foreach (Match match in Regex.Matches(source, "textures\\.get\\(\"([^\"]+)\"\\)"))
        {
            referenced.Add(match.Groups[1].Value);
        }

        Assert.NotEmpty(referenced);
        foreach (var name in referenced)
        {
            Assert.True(
                files.Contains($"{name}.png") || animations.Contains(name),
                $"office-pixel.ts references {name}, but the manifest cannot resolve it.");
        }

        // AMBIENT_MACHINES and TRIGGERED_MACHINES name their animation strips.
        var referencedAnimations = Regex.Matches(source, "animation:\\s*\"([^\"]+)\"")
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(referencedAnimations);
        foreach (var animation in referencedAnimations)
        {
            Assert.Contains(animation, animations);
        }

        // The loader must take both lists, otherwise a referenced sheet or sprite can be skipped.
        Assert.Contains("SPRITE_FILES", source);
        Assert.Contains("ANIMATION_SHEETS.map", source);
    }

    [Fact]
    public void StateAndIdleMapping_CoversAllSevenStatesAndSixActivities()
    {
        var source = ReadRepoFile("web/src/office-idle.ts");

        var states = new[]
        {
            "Offline", "Idle", "Thinking", "Working", "WaitingForApproval", "Error", "Done"
        };

        foreach (var state in states)
        {
            Assert.Matches($@"\b{state}:\s*\{{\s*frames:\s*\[[^\]]+\]", source);
        }

        Assert.Matches(@"Offline:\s*\{\s*frames:\s*\[\s*CHARACTER_POSES\.offline\s*\]", source);
        Assert.Matches(@"Error:\s*\{\s*frames:\s*\[\s*CHARACTER_POSES\.error\s*\]", source);
        Assert.Matches(@"WaitingForApproval:\s*\{\s*frames:\s*\[\s*CHARACTER_POSES\.waiting\s*\]", source);

        var activities = new[]
        {
            "coffee", "lounge", "fridge", "tableTennis", "waterCooler", "windowGaze"
        };

        var activityList = Regex.Match(
            source,
            "IDLE_ACTIVITY_IDS\\s*=\\s*\\[(?<body>[^\\]]+)\\]",
            RegexOptions.Singleline);
        Assert.True(activityList.Success, "office-idle.ts declares IDLE_ACTIVITY_IDS.");

        var frameMap = Regex.Match(
            source,
            "IDLE_ACTIVITY_FRAMES[^=]*=\\s*\\{(?<body>[^}]+)\\}",
            RegexOptions.Singleline);
        Assert.True(frameMap.Success, "office-idle.ts declares IDLE_ACTIVITY_FRAMES.");

        foreach (var activity in activities)
        {
            Assert.Contains($"\"{activity}\"", activityList.Groups["body"].Value);
            Assert.Matches($@"\b{activity}:\s*CHARACTER_POSES\.", frameMap.Groups["body"].Value);
        }

        // All six idle activities keep a distinct character column.
        Assert.Contains("coffee: CHARACTER_POSES.coffee", frameMap.Groups["body"].Value);
        Assert.Contains("lounge: CHARACTER_POSES.newspaperA", frameMap.Groups["body"].Value);
        Assert.Contains("fridge: CHARACTER_POSES.fridge", frameMap.Groups["body"].Value);
        Assert.Contains("tableTennis: CHARACTER_POSES.tableTennis", frameMap.Groups["body"].Value);
        Assert.Contains("waterCooler: CHARACTER_POSES.waterCooler", frameMap.Groups["body"].Value);
        Assert.Contains("windowGaze: CHARACTER_POSES.windowGaze", frameMap.Groups["body"].Value);
    }

    [Fact]
    public void Docs_CreditThePackAndRecordEverySourceCategory()
    {
        var assets = ReadRepoFile("docs/OFFICE_ASSETS.md");
        Assert.Contains("Coppercrumb", assets);
        Assert.Contains("coppercrumb.itch.io/cozy-office-workplace", assets);
        Assert.Contains("not redistributed", assets, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--characters-only", assets);
        Assert.Contains("offline", assets, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("error", assets, StringComparison.OrdinalIgnoreCase);

        foreach (var source in new[]
                 {
                     "wall_cap_cream", "wall_paint_cream", "wall_base_cream",
                     "floor_wood_oak_a", "rug_persian", "window_city", "door_office",
                     "desk_wood", "copier", "server_rack", "monitor.png", "monitor_dual",
                     "keyboard", "mouse_pad", "mug_desk", "pen_cup", "phone_desk",
                     "desk_papers", "monitor_typing", "monitor_dual_work",
                     "coffee_machine_brew", "water_cooler_bubbles", "copier_print",
                     "server_rack_blink"
                 })
        {
            Assert.Contains(source, assets);
        }

        // Every committed runtime PNG has an explicit source entry and the same hash as the
        // runtime manifest in the asset document.
        using var document = JsonDocument.Parse(
            ReadRepoFile("src/AgentAtrium.Web/wwwroot/office/office-assets.json"));
        foreach (var file in document.RootElement.GetProperty("files").EnumerateArray())
        {
            var name = file.GetProperty("file").GetString()!;
            Assert.Contains(name, assets);
            Assert.Contains(file.GetProperty("sha256").GetString()!, assets);
        }

        foreach (var file in ExpectedFiles)
        {
            Assert.Contains(file, assets);
        }

        foreach (var category in new[]
                 {
                     "Walls", "Floors", "Rugs", "Windows", "Doors", "Furniture",
                     "Machines", "Desk props"
                 })
        {
            Assert.Contains($"| {category} |", assets);
        }

        var notices = ReadRepoFile("THIRD_PARTY_NOTICES.md");
        Assert.Contains("Coppercrumb", notices);
        Assert.Contains("coppercrumb.itch.io/cozy-office-workplace", notices);

        var registry = ReadRepoFile("docs/ASSET_LICENCES.md");
        Assert.Contains("coppercrumb-office", registry);
        Assert.Contains("LicenseRef-Coppercrumb-Purchased", registry);
        Assert.Contains("doors", registry, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("desk props", registry, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("animation strips", registry, StringComparison.OrdinalIgnoreCase);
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
