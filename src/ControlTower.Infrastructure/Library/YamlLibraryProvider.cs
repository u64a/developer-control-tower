using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Infrastructure.Diagnostics;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace ControlTower.Infrastructure.Library
{
    public sealed class YamlLibraryProvider : ILibraryProvider
    {
        public IEnumerable<string> EnumerateAssetFiles(string libraryRoot, LibraryAsset asset, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(asset.AbsoluteRoot)) yield break;
            if (!LibraryPathContainment.TryValidateLocalDescendant(libraryRoot, asset.AbsoluteRoot,
                    inspectRootForReparsePoint: false, out var root, out var issue))
                throw new InvalidDataException(issue);
            if (!Directory.Exists(root)) yield break;

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            };
            foreach (var path in Directory.EnumerateFiles(root, "*", options))
            {
                token.ThrowIfCancellationRequested();
                if (!AssetTransferFiles.IsMetadata(path))
                    yield return Path.GetRelativePath(root, path);
            }
        }

        public LibraryIndex LoadLibrary(string libraryRoot)
        {
            var index = new LibraryIndex { LibraryRoot = libraryRoot ?? string.Empty };

            if (string.IsNullOrWhiteSpace(libraryRoot) || !Directory.Exists(libraryRoot))
            {
                return index;
            }

            string canonicalLibraryRoot;
            try
            {
                canonicalLibraryRoot = Path.TrimEndingDirectorySeparator(
                    Path.GetFullPath(libraryRoot));
                index.LibraryRoot = canonicalLibraryRoot;
            }
            catch (Exception ex) when (
                ex is ArgumentException ||
                ex is IOException ||
                ex is NotSupportedException ||
                ex is UnauthorizedAccessException)
            {
                RecordIssue(index, "Library root could not be safely resolved: " + ex.Message);
                return index;
            }

            var libraryYml = Path.Combine(canonicalLibraryRoot, "library.yml");
            if (!File.Exists(libraryYml))
            {
                return index;
            }

            LibraryYamlDto dto = null;
            try
            {
                var deserializer = new DeserializerBuilder()
                    .WithNamingConvention(UnderscoredNamingConvention.Instance)
                    .IgnoreUnmatchedProperties()
                    .Build();
                dto = deserializer.Deserialize<LibraryYamlDto>(File.ReadAllText(libraryYml));
            }
            catch (Exception ex)
            {
                RecordIssue(index, "library.yml could not be read: " + ex.Message);
                return index;
            }

            if (dto?.AssetTypes != null)
            {
                foreach (var kvp in dto.AssetTypes)
                {
                    index.AssetTypes.Add(new AssetType
                    {
                        Id = kvp.Key ?? string.Empty,
                        Layout = ParseLayout(kvp.Value?.Layout),
                        DefaultTarget = kvp.Value?.DefaultTarget ?? string.Empty,
                        Description = kvp.Value?.Description ?? string.Empty,
                    });
                }
            }

            if (dto?.Assets != null)
            {
                foreach (var assetDto in dto.Assets)
                {
                    if (assetDto == null || string.IsNullOrWhiteSpace(assetDto.Id) || string.IsNullOrWhiteSpace(assetDto.Path))
                    {
                        continue;
                    }

                    if (!LibraryPathContainment.TryResolveLocalDescendant(
                            canonicalLibraryRoot,
                            assetDto.Path,
                            inspectRootForReparsePoint: false,
                            out var assetRoot,
                            out var issue))
                    {
                        RecordIssue(
                            index,
                            $"Asset '{SafeLabel(assetDto.Id)}' was not loaded: {issue}");
                        continue;
                    }

                    var asset = LoadAsset(assetRoot, assetDto);
                    if (asset != null)
                    {
                        index.Assets.Add(asset);
                    }
                }
            }

            // Auto-discover: for every declared asset_type, walk the matching
            // type folder (typeId + 's' by convention) and register any
            // sub-folder we don't already know about. Per-asset asset.yml
            // is honoured if present; otherwise sensible defaults apply.
            AutoDiscoverAssets(canonicalLibraryRoot, index);

            return index;
        }

        private static void AutoDiscoverAssets(string libraryRoot, LibraryIndex index)
        {
            var alreadyKnown = new HashSet<string>(
                index.Assets.Select(a => a.TypeId + "::" + a.Id),
                StringComparer.OrdinalIgnoreCase);

            foreach (var type in index.AssetTypes)
            {
                var typeFolder = type.Id + "s";
                if (!LibraryPathContainment.TryResolveLocalDescendant(
                        libraryRoot,
                        typeFolder,
                        inspectRootForReparsePoint: false,
                        out var typeFolderPath,
                        out var typeFolderIssue))
                {
                    RecordIssue(
                        index,
                        $"Asset type '{SafeLabel(type.Id)}' was not auto-discovered: {typeFolderIssue}");
                    continue;
                }

                if (!Directory.Exists(typeFolderPath))
                {
                    continue;
                }

                List<string> assetFolders;
                try
                {
                    assetFolders = Directory.EnumerateDirectories(typeFolderPath).ToList();
                }
                catch (Exception ex) when (
                    ex is IOException ||
                    ex is UnauthorizedAccessException ||
                    ex is DirectoryNotFoundException)
                {
                    RecordIssue(
                        index,
                        $"Asset type '{SafeLabel(type.Id)}' could not be enumerated: {ex.Message}");
                    continue;
                }

                foreach (var assetFolderCandidate in assetFolders)
                {
                    if (!LibraryPathContainment.TryValidateLocalDescendant(
                            libraryRoot,
                            assetFolderCandidate,
                            inspectRootForReparsePoint: false,
                            out var assetFolder,
                            out var assetFolderIssue))
                    {
                        RecordIssue(
                            index,
                            $"An auto-discovered '{SafeLabel(type.Id)}' asset was ignored: {assetFolderIssue}");
                        continue;
                    }

                    var assetId = Path.GetFileName(assetFolder);
                    if (string.IsNullOrWhiteSpace(assetId)) continue;
                    if (alreadyKnown.Contains(type.Id + "::" + assetId)) continue;

                    // Synthetic index entry — LoadAsset will overlay asset.yml
                    // if present, otherwise we fill in sensible defaults below.
                    var synthetic = new LibraryAssetIndexEntry
                    {
                        Id = assetId,
                        Type = type.Id,
                        Path = $"{typeFolder}/{assetId}",
                        Version = "1.0.0",
                        LastUpdated = DateTime.UtcNow.ToString("yyyy-MM-dd"),
                        Description = $"Auto-discovered {type.Id}.",
                    };

                    var asset = LoadAsset(assetFolder, synthetic);
                    if (asset == null) continue;

                    // For FileCollection layout assets without an asset.yml manifest,
                    // populate Files from the folder contents so push/pull include
                    // them automatically.
                    if (type.Layout == AssetLayout.FileCollection &&
                        (asset.Files == null || asset.Files.Count == 0))
                    {
                        try
                        {
                            asset.Files = Directory.EnumerateFiles(assetFolder)
                                .Select(p => Path.GetFileName(p))
                                .Where(n => !string.Equals(n, "asset.yml", StringComparison.OrdinalIgnoreCase))
                                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                                .ToList();
                        }
                        catch
                        {
                            asset.Files = new List<string>();
                        }
                    }

                    index.Assets.Add(asset);
                    alreadyKnown.Add(type.Id + "::" + assetId);
                }
            }
        }

        public LibraryAsset GetAsset(string libraryRoot, string assetId)
        {
            if (string.IsNullOrWhiteSpace(assetId))
            {
                return null;
            }

            var index = LoadLibrary(libraryRoot);
            return index.Assets.FirstOrDefault(
                a => string.Equals(a.Id, assetId, StringComparison.OrdinalIgnoreCase));
        }

        public void RegisterAsset(string libraryRoot, LibraryAsset asset, string fromProjectId)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            if (string.IsNullOrWhiteSpace(libraryRoot) || !Directory.Exists(libraryRoot))
            {
                throw new InvalidOperationException("Library root not found.");
            }

            if (!LibraryPathContainment.TryResolveLocalDescendant(
                    libraryRoot,
                    asset.Path,
                    inspectRootForReparsePoint: false,
                    out var assetRoot,
                    out var issue))
            {
                throw new InvalidOperationException("Asset path rejected: " + issue);
            }

            var path = Path.Combine(Path.GetFullPath(libraryRoot), "library.yml");
            var registry = ReadForUpdate<LibraryYamlDto>(path, out var index);
            if (index?.Assets?.Any(a => string.Equals(a?.Id, asset.Id, StringComparison.OrdinalIgnoreCase)) == true)
            {
                return;
            }

            var now = DateTime.UtcNow;
            var date = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var updated = string.IsNullOrWhiteSpace(asset.LastUpdated) ? date : asset.LastUpdated;
            SetDefault(registry, "schema_version", "1");
            SetDefault(registry, "generated_on", date);
            registry.Children["last_updated"] = Text(date);
            var assets = Sequence(registry, "assets");
            assets.Add(new YamlMappingNode
            {
                { "id", Text(asset.Id) }, { "type", Text(asset.TypeId) }, { "path", Text(asset.Path) },
                { "version", Text(VersionOf(asset)) }, { "last_updated", Text(updated) },
                { "description", Text(asset.Description) },
            });
            if (!registry.Children.ContainsKey("audit")) registry.Add("audit", new YamlSequenceNode());

            Directory.CreateDirectory(assetRoot);
            UpdateDetail(assetRoot, asset, updated, fromProjectId, now, isPull: false);
            WriteYaml(path, registry);
        }

        public void TouchAsset(string libraryRoot, string assetId, DateTime updatedUtc, string fromProjectId)
        {
            if (string.IsNullOrWhiteSpace(libraryRoot) || string.IsNullOrWhiteSpace(assetId))
            {
                return;
            }

            var asset = GetAsset(libraryRoot, assetId);
            if (asset == null || string.IsNullOrWhiteSpace(asset.AbsoluteRoot) || !Directory.Exists(asset.AbsoluteRoot))
            {
                throw new InvalidOperationException("Cannot update metadata: library asset not found.");
            }

            if (!LibraryPathContainment.TryValidateLocalDescendant(
                    libraryRoot,
                    asset.AbsoluteRoot,
                    inspectRootForReparsePoint: false,
                    out var assetRoot,
                    out var issue))
            {
                throw new InvalidOperationException("Asset path rejected: " + issue);
            }

            var utc = updatedUtc.ToUniversalTime();
            UpdateDetail(assetRoot, asset, utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                fromProjectId, utc, isPull: true);
        }

        private static void UpdateDetail(string root, LibraryAsset asset, string updated,
            string projectId, DateTime utc, bool isPull)
        {
            var path = Path.Combine(root, "asset.yml");
            var detail = ReadForUpdate<AssetYamlDto>(path, out _);
            SetDefault(detail, "id", asset.Id);
            SetDefault(detail, "type", asset.TypeId);
            SetDefault(detail, "version", VersionOf(asset));
            detail.Children["last_updated"] = Text(updated);
            SetDefault(detail, "description", asset.Description);
            if (!string.IsNullOrWhiteSpace(asset.DefaultTargetOverride))
                SetDefault(detail, "default_target", asset.DefaultTargetOverride);
            if (asset.Tags?.Count > 0 && !detail.Children.ContainsKey("tags"))
                detail.Add("tags", new YamlSequenceNode(asset.Tags.Select(Text)));
            if (asset.Files?.Count > 0 && !detail.Children.ContainsKey("files"))
                detail.Add("files", new YamlSequenceNode(asset.Files.Select(Text)));

            var history = Sequence(detail, "source_history");
            if (!string.IsNullOrWhiteSpace(projectId))
            {
                var entry = new YamlMappingNode { { "from_project", Text(projectId) } };
                if (isPull) entry.Add("action", "pull");
                entry.Add("on", Text(utc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)));
                history.Add(entry);
            }
            WriteYaml(path, detail);
        }

        private static string VersionOf(LibraryAsset asset) =>
            string.IsNullOrWhiteSpace(asset.Version) ? "1.0.0" : asset.Version;

        private static YamlScalarNode Text(string value) =>
            new(value ?? string.Empty) { Style = ScalarStyle.DoubleQuoted };

        private static void SetDefault(YamlMappingNode map, string key, string value)
        {
            if (!map.Children.TryGetValue(key, out var node) ||
                (node is YamlScalarNode scalar && string.IsNullOrWhiteSpace(scalar.Value)))
                map.Children[key] = Text(value);
        }

        private static YamlSequenceNode Sequence(YamlMappingNode map, string key)
        {
            if (map.Children.TryGetValue(key, out var node))
            {
                if (node is YamlSequenceNode sequence) return sequence;
                // Earlier versions wrote a bare "source_history:" when no project was supplied.
                if (node is not YamlScalarNode { Value: null or "" })
                    throw new InvalidDataException($"Expected a list for '{key}'.");
            }
            var result = new YamlSequenceNode();
            map.Children[key] = result;
            return result;
        }

        private static YamlMappingNode ReadForUpdate<T>(string path, out T value) where T : class
        {
            string content;
            try
            {
                content = File.ReadAllText(path);
            }
            catch (FileNotFoundException)
            {
                value = null;
                return new YamlMappingNode();
            }

            try
            {
                // Validate known fields with the reader's schema, but edit the full tree
                // so that unrecognised fields and earlier history survive a write.
                var yaml = new YamlStream();
                yaml.Load(new StringReader(content));
                if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode root)
                    throw new InvalidDataException($"Expected one mapping in {Path.GetFileName(path)}.");
                value = new DeserializerBuilder()
                    .WithNamingConvention(UnderscoredNamingConvention.Instance)
                    .IgnoreUnmatchedProperties()
                    .Build().Deserialize<T>(content);
                return root;
            }
            catch (YamlException ex)
            {
                throw new InvalidDataException($"Cannot update malformed {Path.GetFileName(path)}.", ex);
            }
        }

        private static void WriteYaml(string path, YamlMappingNode root)
        {
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var writer = new StreamWriter(temp, false, new UTF8Encoding(false)))
                    new YamlStream(new YamlDocument(root)).Save(writer, assignAnchors: false);
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                File.Delete(temp);
            }
        }

        private static LibraryAsset LoadAsset(string assetRoot, LibraryAssetIndexEntry indexEntry)
        {
            var asset = new LibraryAsset
            {
                Id = indexEntry.Id,
                TypeId = indexEntry.Type ?? string.Empty,
                Path = indexEntry.Path,
                Version = indexEntry.Version ?? string.Empty,
                LastUpdated = indexEntry.LastUpdated ?? string.Empty,
                Description = indexEntry.Description ?? string.Empty,
                AbsoluteRoot = assetRoot,
            };

            // Per-asset asset.yml takes precedence.
            var assetYml = Path.Combine(assetRoot, "asset.yml");
            if (File.Exists(assetYml))
            {
                try
                {
                    var deserializer = new DeserializerBuilder()
                        .WithNamingConvention(UnderscoredNamingConvention.Instance)
                        .IgnoreUnmatchedProperties()
                        .Build();
                    var detail = deserializer.Deserialize<AssetYamlDto>(File.ReadAllText(assetYml));

                    if (detail != null)
                    {
                        if (!string.IsNullOrWhiteSpace(detail.Description))
                        {
                            asset.Description = detail.Description;
                        }
                        if (!string.IsNullOrWhiteSpace(detail.Version))
                        {
                            asset.Version = detail.Version;
                        }
                        if (!string.IsNullOrWhiteSpace(detail.LastUpdated))
                        {
                            asset.LastUpdated = detail.LastUpdated;
                        }
                        if (!string.IsNullOrWhiteSpace(detail.DefaultTarget))
                        {
                            asset.DefaultTargetOverride = detail.DefaultTarget;
                        }
                        if (detail.Tags != null)
                        {
                            asset.Tags = detail.Tags;
                        }
                        if (detail.Files != null)
                        {
                            asset.Files = detail.Files;
                        }
                    }
                }
                catch (Exception)
                {
                    // Ignore malformed asset.yml — we still surface the asset from the index.
                }
            }

            return asset;
        }

        private static AssetLayout ParseLayout(string value)
        {
            if (string.Equals(value, "file_collection", StringComparison.OrdinalIgnoreCase))
            {
                return AssetLayout.FileCollection;
            }
            return AssetLayout.Folder;
        }

        private static void RecordIssue(LibraryIndex index, string issue)
        {
            index.Issues.Add(issue);
            AppLogger.Warn("library.load", issue);
        }

        private static string SafeLabel(string value)
        {
            return (value ?? string.Empty)
                .Replace('\r', ' ')
                .Replace('\n', ' ');
        }

        private sealed class LibraryYamlDto
        {
            [YamlMember(Alias = "asset_types")]
            public Dictionary<string, AssetTypeDto> AssetTypes { get; set; }

            public List<LibraryAssetIndexEntry> Assets { get; set; }
        }

        private sealed class AssetTypeDto
        {
            public string Layout { get; set; }

            [YamlMember(Alias = "default_target")]
            public string DefaultTarget { get; set; }

            public string Description { get; set; }
        }

        private sealed class LibraryAssetIndexEntry
        {
            public string Id { get; set; }
            public string Type { get; set; }
            public string Path { get; set; }
            public string Version { get; set; }

            [YamlMember(Alias = "last_updated")]
            public string LastUpdated { get; set; }

            public string Description { get; set; }
        }

        private sealed class AssetYamlDto
        {
            public string Id { get; set; }
            public string Type { get; set; }
            public string Version { get; set; }

            [YamlMember(Alias = "last_updated")]
            public string LastUpdated { get; set; }

            [YamlMember(Alias = "default_target")]
            public string DefaultTarget { get; set; }

            public string Description { get; set; }
            public List<string> Tags { get; set; }
            public List<string> Files { get; set; }
        }
    }
}
