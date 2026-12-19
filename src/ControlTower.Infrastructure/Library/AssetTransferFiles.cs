using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ControlTower.Core.Models;

namespace ControlTower.Infrastructure.Library
{
    internal static class AssetTransferFiles
    {
        public static string Target(LibraryAsset asset, AssetType type)
        {
            var template = string.IsNullOrWhiteSpace(asset.DefaultTargetOverride)
                ? type.DefaultTarget : asset.DefaultTargetOverride;
            return (template ?? string.Empty).Replace("{asset_id}", asset.Id);
        }

        public static HashSet<string> Manifest(LibraryAsset asset) =>
            (asset.Files ?? new List<string>()).Where(f => !string.IsNullOrWhiteSpace(f))
                .Select(Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);

        private static string Normalize(string path) => path.Replace('/', Path.DirectorySeparatorChar);

        public static bool IsMetadata(string path) =>
            string.Equals(Path.GetFileName(path), "asset.yml", StringComparison.OrdinalIgnoreCase);

        public static List<string> PushSources(LibraryAsset asset, AssetType type,
            IEnumerable<string> includedFiles, IList<string> warnings)
        {
            if (type.Layout != AssetLayout.FileCollection)
                return Walk(asset.AbsoluteRoot, warnings);

            var files = Manifest(asset);
            if (includedFiles != null)
                files.IntersectWith(includedFiles.Where(f => !string.IsNullOrWhiteSpace(f)).Select(Normalize));

            var sources = new List<string>();
            foreach (var rel in files)
            {
                if (IsMetadata(rel)) continue;
                if (rel.Split(Path.DirectorySeparatorChar).Any(s => s == ".." || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
                    !LibraryPathContainment.TryResolveLocalDescendant(asset.AbsoluteRoot, rel, true, out var path, out _))
                {
                    warnings.Add($"Skipping unsafe file path '{rel}'.");
                    continue;
                }
                if (!File.Exists(path))
                {
                    warnings.Add($"Manifest file '{rel}' missing on disk.");
                    continue;
                }
                sources.Add(rel);
            }
            return sources;
        }

        public static List<string> Walk(string root, IList<string> warnings)
        {
            var files = new List<string>();
            Visit(new DirectoryInfo(root));
            return files;

            void Visit(DirectoryInfo dir)
            {
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    warnings.Add($"Skipping reparse point '{dir.FullName}'.");
                    return;
                }
                foreach (var file in dir.EnumerateFiles())
                {
                    if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                        warnings.Add($"Skipping reparse point file '{file.FullName}'.");
                    else if (!IsMetadata(file.Name))
                        files.Add(Path.GetRelativePath(root, file.FullName));
                }
                foreach (var sub in dir.EnumerateDirectories()) Visit(sub);
            }
        }

        public static bool IsUnder(string path, string root)
        {
            var p = Path.GetFullPath(path);
            var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(p, r, StringComparison.OrdinalIgnoreCase);
        }
    }
}
