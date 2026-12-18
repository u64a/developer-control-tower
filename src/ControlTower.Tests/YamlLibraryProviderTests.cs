using System.IO;
using System.Linq;
using ControlTower.Core.Models;
using ControlTower.Infrastructure.Library;
using YamlDotNet.RepresentationModel;

namespace ControlTower.Tests;

public class YamlLibraryProviderTests
{
    private static LibraryAsset ExampleAsset() => new()
    {
        Id = "guide", TypeId = "skill", Path = "skills/guide",
        Description = "A: guide's #1", Tags = ["docs"], Files = ["guide.md"],
    };

    [Fact]
    public void Preview_ReturnsRelativeContentOnlyAndStopsWhenCancelled()
    {
        var lib = MakeLib();
        try
        {
            var provider = new YamlLibraryProvider();
            var asset = ExampleAsset();
            asset.AbsoluteRoot = Path.Combine(lib, asset.Path);
            Assert.Empty(provider.EnumerateAssetFiles(lib, asset, default));
            var nested = Directory.CreateDirectory(Path.Combine(asset.AbsoluteRoot, "notes"));
            File.WriteAllText(Path.Combine(asset.AbsoluteRoot, "asset.yml"), "");
            File.WriteAllText(Path.Combine(asset.AbsoluteRoot, "guide.md"), "");
            File.WriteAllText(Path.Combine(nested.FullName, "ASSET.YML"), "");
            File.WriteAllText(Path.Combine(nested.FullName, "readme.txt"), "");
            Assert.Equal(new[] { "guide.md", Path.Combine("notes", "readme.txt") },
                provider.EnumerateAssetFiles(lib, asset, default).Order(StringComparer.Ordinal));

            using var cancellation = new CancellationTokenSource();
            using var files = provider.EnumerateAssetFiles(lib, asset, cancellation.Token).GetEnumerator();
            Assert.True(files.MoveNext());
            cancellation.Cancel();
            Assert.Throws<OperationCanceledException>(() => files.MoveNext());
        }
        finally { Cleanup(lib); }
    }

    [Fact]
    public void Preview_RefusesAnAssetOutsideTheSelectedLibrary()
    {
        var lib = MakeLib();
        var other = MakeLib();
        try
        {
            var asset = new LibraryAsset { AbsoluteRoot = other };
            Assert.Throws<InvalidDataException>(() =>
                new YamlLibraryProvider().EnumerateAssetFiles(lib, asset, default).ToList());
        }
        finally { Cleanup(lib, other); }
    }

    [Theory]
    [InlineData("assets: [")]
    [InlineData("assets: not-a-list")]
    [InlineData("asset_types: []")]
    [InlineData("assets: []\n---\nother: 1")]
    [InlineData("")]
    public void RegisterAsset_BrokenRegistryLeavesBothFilesUntouched(string yaml)
    {
        var lib = MakeLib();
        try
        {
            var path = Path.Combine(lib, "library.yml");
            File.WriteAllText(path, yaml);
            var original = File.ReadAllBytes(path);
            var asset = ExampleAsset();
            Directory.CreateDirectory(Path.Combine(lib, asset.Path));
            var detail = Path.Combine(lib, asset.Path, "asset.yml");
            File.WriteAllText(detail, "custom: keep");

            Assert.Throws<InvalidDataException>(() => new YamlLibraryProvider().RegisterAsset(lib, asset, "source"));

            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Equal("custom: keep", File.ReadAllText(detail));
        }
        finally { Cleanup(lib); }
    }

    [Theory]
    [InlineData("tags: [")]
    [InlineData("files: {oops: 1}")]
    [InlineData("source_history: unknown")]
    [InlineData("[]")]
    public void TouchAsset_InvalidDetailNeverReplacesTheOriginal(string yaml)
    {
        var lib = MakeLib();
        try
        {
            WriteRegistry(lib, "skills/example");
            var folder = Directory.CreateDirectory(Path.Combine(lib, "skills", "example"));
            var path = Path.Combine(folder.FullName, "asset.yml");
            File.WriteAllText(path, yaml);
            var original = File.ReadAllBytes(path);
            Assert.Throws<InvalidDataException>(() =>
                new YamlLibraryProvider().TouchAsset(lib, "escape", DateTime.UtcNow, "source"));
            Assert.Equal(original, File.ReadAllBytes(path));
        }
        finally { Cleanup(lib); }
    }

    [Fact]
    public void Capture_RegistryChangedSincePreviewReportsPartialResultWithoutReplacingRegistry()
    {
        var lib = MakeLib();
        var source = MakeLib();
        try
        {
            var path = Path.Combine(lib, "library.yml");
            File.WriteAllText(path, "asset_types: {skill: {layout: folder}}");
            var provider = new YamlLibraryProvider();
            var preview = provider.LoadLibrary(lib);
            File.WriteAllText(Path.Combine(source, "guide.md"), "content");
            File.WriteAllText(path, "assets: [");

            var result = new AssetCaptureService(provider)
                .CaptureFromLocal(lib, preview, "guide", "skill", source, "project");

            Assert.False(result.Success);
            Assert.Contains("copied files but registry update failed", result.Message);
            Assert.Equal("assets: [", File.ReadAllText(path));
            Assert.Equal("content", File.ReadAllText(Path.Combine(lib, "skills", "guide", "guide.md")));
        }
        finally { Cleanup(lib, source); }
    }

    [Fact]
    public void TouchAsset_WhenReplacementIsBlockedKeepsOriginalAndCleansStagingFile()
    {
        if (!OperatingSystem.IsWindows()) return;
        var lib = MakeLib();
        try
        {
            var asset = ExampleAsset();
            var provider = new YamlLibraryProvider();
            provider.RegisterAsset(lib, asset, "project");
            var folder = Path.Combine(lib, asset.Path);
            var path = Path.Combine(folder, "asset.yml");
            var original = File.ReadAllBytes(path);
            using var locked = File.OpenRead(path);
            var error = Record.Exception(() => provider.TouchAsset(lib, asset.Id, DateTime.UtcNow, "new"));
            Assert.True(error is IOException or UnauthorizedAccessException);
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
        }
        finally { Cleanup(lib); }
    }

    [Fact]
    public void RegisterAndTouch_PreserveExtensionsAuditAndHistoryAcrossRepeatedUpdates()
    {
        var lib = MakeLib();
        try
        {
            var path = Path.Combine(lib, "library.yml");
            File.WriteAllText(path, """
                asset_types:
                  skill: {layout: folder, custom: keep}
                assets: [{id: previous, path: skills/previous}]
                audit: [first]
                """);
            var asset = ExampleAsset();
            var provider = new YamlLibraryProvider();
            provider.RegisterAsset(lib, asset, "original");
            provider.RegisterAsset(lib, asset, "ignored");
            var registry = ReadYaml(path);
            Assert.Equal("keep", registry["asset_types"]["skill"]["custom"].ToString());
            Assert.Equal("first", registry["audit"][0].ToString());
            Assert.Equal(2, ((YamlSequenceNode)registry["assets"]).Children.Count);
            var detail = Path.Combine(lib, asset.Path, "asset.yml");
            var before = (YamlMappingNode)ReadYaml(detail);
            before.Add("extension", "preserved");
            using (var writer = File.CreateText(detail))
                new YamlStream(new YamlDocument(before)).Save(writer, false);

            var now = new DateTime(2026, 1, 12, 1, 2, 3, DateTimeKind.Utc);
            provider.TouchAsset(lib, asset.Id, now, "second");
            provider.TouchAsset(lib, asset.Id, now.AddDays(1), "");

            var saved = ReadYaml(detail);
            Assert.Equal("preserved", saved["extension"].ToString());
            var history = (YamlSequenceNode)saved["source_history"];
            Assert.Equal(2, history.Children.Count);
            Assert.Equal("original", history[0]["from_project"].ToString());
            Assert.Equal("second", history[1]["from_project"].ToString());
            Assert.Equal("pull", history[1]["action"].ToString());
            var loaded = provider.GetAsset(lib, asset.Id);
            Assert.Equal("2026-01-13", loaded.LastUpdated);
            Assert.Equal(asset.Description, loaded.Description);
            Assert.Equal(asset.Tags, loaded.Tags);
            Assert.Equal(asset.Files, loaded.Files);
        }
        finally { Cleanup(lib); }
    }

    [Fact]
    public void RegisterAsset_CreatesMissingRegistryAndTouchRebuildsMissingDetail()
    {
        var lib = MakeLib();
        try
        {
            var asset = ExampleAsset();
            var provider = new YamlLibraryProvider();
            provider.RegisterAsset(lib, asset, "");
            var detail = Path.Combine(lib, asset.Path, "asset.yml");
            File.Delete(detail);
            provider.TouchAsset(lib, asset.Id, DateTime.UtcNow, "second");
            Assert.Equal(asset.Description, ReadYaml(detail)["description"].ToString());
            Assert.Equal("second", ReadYaml(detail)["source_history"][0]["from_project"].ToString());
        }
        finally { Cleanup(lib); }
    }

    private static YamlNode ReadYaml(string path)
    {
        var yaml = new YamlStream();
        using var reader = File.OpenText(path);
        yaml.Load(reader);
        return yaml.Documents.Single().RootNode;
    }

    [Fact]
    public void LoadLibrary_AutoDiscover_FindsFolderNotInRegistry()
    {
        var lib = MakeLib();
        try
        {
            // Registry declares the type only.
            File.WriteAllText(Path.Combine(lib, "library.yml"),
                "schema_version: \"1\"\n" +
                "asset_types:\n" +
                "  skill:\n" +
                "    layout: folder\n" +
                "    default_target: \".github/skills/{asset_id}/\"\n");

            // Drop a skill folder without registering it.
            var skillFolder = Path.Combine(lib, "skills", "drop-and-go");
            Directory.CreateDirectory(skillFolder);
            File.WriteAllText(Path.Combine(skillFolder, "README.md"), "hi");

            var provider = new YamlLibraryProvider();
            var index = provider.LoadLibrary(lib);

            Assert.Single(index.Assets);
            var asset = index.Assets[0];
            Assert.Equal("drop-and-go", asset.Id);
            Assert.Equal("skill", asset.TypeId);
            Assert.True(Directory.Exists(asset.AbsoluteRoot));
        }
        finally { Cleanup(lib); }
    }

    [Fact]
    public void LoadLibrary_AutoDiscover_FileCollectionPopulatesFilesFromFolder()
    {
        var lib = MakeLib();
        try
        {
            File.WriteAllText(Path.Combine(lib, "library.yml"),
                "schema_version: \"1\"\n" +
                "asset_types:\n" +
                "  md-file:\n" +
                "    layout: file_collection\n" +
                "    default_target: \"docs/\"\n");

            var folder = Path.Combine(lib, "md-files", "guides");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "a.md"), "a");
            File.WriteAllText(Path.Combine(folder, "b.md"), "b");

            var index = new YamlLibraryProvider().LoadLibrary(lib);
            Assert.Single(index.Assets);
            var asset = index.Assets[0];
            Assert.Equal(2, asset.Files.Count);
            Assert.Contains("a.md", asset.Files);
            Assert.Contains("b.md", asset.Files);
        }
        finally { Cleanup(lib); }
    }

    [Fact]
    public void LoadLibrary_AutoDiscover_HonoursAssetYmlOverrides()
    {
        var lib = MakeLib();
        try
        {
            File.WriteAllText(Path.Combine(lib, "library.yml"),
                "schema_version: \"1\"\n" +
                "asset_types:\n" +
                "  skill:\n" +
                "    layout: folder\n" +
                "    default_target: \".github/skills/{asset_id}/\"\n");

            var folder = Path.Combine(lib, "skills", "fancy");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "skill.md"), "x");
            File.WriteAllText(Path.Combine(folder, "asset.yml"),
                "id: fancy\n" +
                "type: skill\n" +
                "version: \"2.5.0\"\n" +
                "description: Custom description\n" +
                "default_target: custom/path/\n");

            var index = new YamlLibraryProvider().LoadLibrary(lib);
            var asset = index.Assets.First(a => a.Id == "fancy");
            Assert.Equal("2.5.0", asset.Version);
            Assert.Equal("Custom description", asset.Description);
            Assert.Equal("custom/path/", asset.DefaultTargetOverride);
        }
        finally { Cleanup(lib); }
    }

    [Fact]
    public void LoadLibrary_AutoDiscover_DoesNotDuplicateRegistryEntries()
    {
        var lib = MakeLib();
        try
        {
            File.WriteAllText(Path.Combine(lib, "library.yml"),
                "schema_version: \"1\"\n" +
                "asset_types:\n" +
                "  skill:\n" +
                "    layout: folder\n" +
                "    default_target: \".github/skills/{asset_id}/\"\n" +
                "assets:\n" +
                "  - id: declared\n" +
                "    type: skill\n" +
                "    path: skills/declared\n" +
                "    description: From registry\n");

            var folder = Path.Combine(lib, "skills", "declared");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "README.md"), "x");

            var index = new YamlLibraryProvider().LoadLibrary(lib);
            Assert.Single(index.Assets);
            Assert.Equal("From registry", index.Assets[0].Description);
        }
        finally { Cleanup(lib); }
    }

    [Fact]
    public void LoadLibrary_RegistryParentTraversalIsRejected()
    {
        var lib = MakeLib();
        var outside = Path.Combine(
            Path.GetDirectoryName(lib)!,
            "dct_outside_" + Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "asset.yml"), "description: outside\n");
            WriteRegistry(
                lib,
                Path.GetRelativePath(lib, outside).Replace('\\', '/'));

            var index = new YamlLibraryProvider().LoadLibrary(lib);

            Assert.Empty(index.Assets);
            Assert.Contains(
                index.Issues,
                issue => issue.Contains("outside", StringComparison.OrdinalIgnoreCase));
        }
        finally { Cleanup(lib, outside); }
    }

    [Fact]
    public void LoadLibrary_RegistryRootedPathIsRejected()
    {
        var lib = MakeLib();
        var outside = Path.Combine(
            Path.GetDirectoryName(lib)!,
            "dct_rooted_" + Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "asset.yml"), "description: rooted\n");
            WriteRegistry(lib, outside);

            var index = new YamlLibraryProvider().LoadLibrary(lib);

            Assert.Empty(index.Assets);
            Assert.Contains(
                index.Issues,
                issue => issue.Contains("relative", StringComparison.OrdinalIgnoreCase));
        }
        finally { Cleanup(lib, outside); }
    }

    [Fact]
    public void LoadLibrary_RegistrySiblingPrefixEscapeIsRejected()
    {
        var lib = MakeLib();
        var sibling = lib + "-archive";
        try
        {
            Directory.CreateDirectory(sibling);
            File.WriteAllText(Path.Combine(sibling, "asset.yml"), "description: sibling\n");
            WriteRegistry(
                lib,
                Path.GetRelativePath(lib, sibling).Replace('\\', '/'));

            var index = new YamlLibraryProvider().LoadLibrary(lib);

            Assert.Empty(index.Assets);
            Assert.Contains(
                index.Issues,
                issue => issue.Contains("outside", StringComparison.OrdinalIgnoreCase));
        }
        finally { Cleanup(lib, sibling); }
    }

    private static string MakeLib()
    {
        var lib = Path.Combine(Path.GetTempPath(), "dct_libtest_" + Path.GetRandomFileName());
        Directory.CreateDirectory(lib);
        return lib;
    }

    private static void WriteRegistry(string libraryRoot, string assetPath)
    {
        var yamlPath = "'" + assetPath.Replace("'", "''") + "'";
        File.WriteAllText(
            Path.Combine(libraryRoot, "library.yml"),
            "schema_version: \"1\"\n" +
            "assets:\n" +
            "  - id: escape\n" +
            "    type: skill\n" +
            "    path: " + yamlPath + "\n");
    }

    private static void Cleanup(params string[] paths)
    {
        foreach (var path in paths)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
        }
    }
}
