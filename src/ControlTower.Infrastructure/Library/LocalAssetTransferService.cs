using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;

namespace ControlTower.Infrastructure.Library
{
    /// <summary>
    /// Pushes assets to a local target project. Diffs by SHA256, preview-first,
    /// no deletes (Phase 1), strict path-traversal guards.
    /// </summary>
    public sealed class LocalAssetTransferService : IAssetTransferService
    {
        public AssetPushPlan PreparePush(
            LibraryAsset asset,
            AssetType assetType,
            string libraryRoot,
            string targetProjectRoot,
            IEnumerable<string> includedFiles = null)
        {
            if (asset == null)
            {
                throw new ArgumentNullException(nameof(asset));
            }
            if (assetType == null)
            {
                throw new ArgumentNullException(nameof(assetType));
            }
            if (string.IsNullOrWhiteSpace(targetProjectRoot))
            {
                throw new ArgumentException("Target project root is required.", nameof(targetProjectRoot));
            }

            var plan = new AssetPushPlan
            {
                Asset = asset,
                TargetRoot = targetProjectRoot,
            };

            // Resolve target: asset override beats type default. Substitute {asset_id}.
            var targetRel = AssetTransferFiles.Target(asset, assetType).Replace('/', Path.DirectorySeparatorChar);

            var resolvedTarget = Path.GetFullPath(Path.Combine(targetProjectRoot, targetRel));
            var rootFull = Path.GetFullPath(targetProjectRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!AssetTransferFiles.IsUnder(resolvedTarget, rootFull))
            {
                plan.Warnings.Add("Resolved target path falls outside the project root. Aborting plan.");
                return plan;
            }
            plan.ResolvedTargetPath = resolvedTarget;

            if (string.IsNullOrWhiteSpace(asset.AbsoluteRoot) || !Directory.Exists(asset.AbsoluteRoot))
            {
                plan.Warnings.Add($"Asset folder not found on disk: {asset.AbsoluteRoot}");
                return plan;
            }

            foreach (var rel in AssetTransferFiles.PushSources(asset, assetType, includedFiles, plan.Warnings))
            {
                var srcAbs = Path.Combine(asset.AbsoluteRoot, rel);
                var tgtAbs = Path.GetFullPath(Path.Combine(plan.ResolvedTargetPath, rel));

                // Defence in depth: every per-file target must stay inside resolved target root.
                if (!AssetTransferFiles.IsUnder(tgtAbs, plan.ResolvedTargetPath))
                {
                    plan.Warnings.Add($"Skipping '{rel}' (target escapes resolved root).");
                    continue;
                }

                FileChangeKind kind;
                long? targetSize = null;
                if (!File.Exists(tgtAbs))
                {
                    kind = FileChangeKind.New;
                }
                else
                {
                    targetSize = new FileInfo(tgtAbs).Length;
                    if (HashEquals(srcAbs, tgtAbs))
                    {
                        kind = FileChangeKind.Identical;
                    }
                    else
                    {
                        kind = FileChangeKind.Modified;
                    }
                }

                plan.Changes.Add(new FileChange
                {
                    RelativePath = rel,
                    Kind = kind,
                    SourceAbsolutePath = srcAbs,
                    TargetAbsolutePath = tgtAbs,
                    SourceSize = new FileInfo(srcAbs).Length,
                    TargetSize = targetSize,
                    Apply = kind == FileChangeKind.New, // Modified defaults off (safer)
                });
            }

            return plan;
        }

        public AssetPushResult ApplyPush(AssetPushPlan plan)
        {
            if (plan == null)
            {
                throw new ArgumentNullException(nameof(plan));
            }

            var result = new AssetPushResult();

            if (string.IsNullOrWhiteSpace(plan.ResolvedTargetPath))
            {
                result.Success = false;
                result.Message = "No resolved target path. Push aborted.";
                return result;
            }

            try
            {
                foreach (var change in plan.Changes)
                {
                    // The Apply checkbox is the user's intent — let it win even
                    // when the file is identical (forces a rewrite).
                    if (!change.Apply)
                    {
                        if (change.Kind == FileChangeKind.Identical)
                        {
                            result.FilesIdentical++;
                        }
                        else
                        {
                            result.FilesSkipped++;
                        }
                        continue;
                    }

                    // Defence in depth — reject anything that doesn't stay under the resolved target root.
                    if (!AssetTransferFiles.IsUnder(change.TargetAbsolutePath, plan.ResolvedTargetPath))
                    {
                        result.FilesSkipped++;
                        continue;
                    }

                    var dir = Path.GetDirectoryName(change.TargetAbsolutePath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    File.Copy(change.SourceAbsolutePath, change.TargetAbsolutePath, overwrite: true);
                    result.FilesWritten++;
                }
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Message = "Push failed: " + ex.Message;
                return result;
            }

            result.Success = true;
            result.Message = $"Pushed {result.FilesWritten} file(s); skipped {result.FilesSkipped}; {result.FilesIdentical} identical.";
            return result;
        }

        public AssetPushPlan PreparePull(
            LibraryAsset asset,
            AssetType assetType,
            string libraryRoot,
            string sourceProjectRoot)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            if (assetType == null) throw new ArgumentNullException(nameof(assetType));
            if (string.IsNullOrWhiteSpace(sourceProjectRoot))
            {
                throw new ArgumentException("Source project root is required.", nameof(sourceProjectRoot));
            }

            var plan = new AssetPushPlan
            {
                Asset = asset,
                TargetRoot = sourceProjectRoot,
            };

            // Resolve the project-side asset folder using the same target template
            // we'd use for push. That's the canonical place a deployed asset lives.
            var targetRel = AssetTransferFiles.Target(asset, assetType).Replace('/', Path.DirectorySeparatorChar);

            var projectAssetFolder = Path.GetFullPath(Path.Combine(sourceProjectRoot, targetRel));
            var rootFull = Path.GetFullPath(sourceProjectRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!AssetTransferFiles.IsUnder(projectAssetFolder, rootFull))
            {
                plan.Warnings.Add("Resolved project asset path falls outside the project root. Aborting plan.");
                return plan;
            }

            if (!Directory.Exists(projectAssetFolder))
            {
                plan.Warnings.Add($"No deployed copy of '{asset.Id}' found at {projectAssetFolder}.");
                return plan;
            }

            // Library destination — must stay inside the asset's own folder.
            if (string.IsNullOrWhiteSpace(asset.AbsoluteRoot))
            {
                plan.Warnings.Add("Library asset root not known. Aborting plan.");
                return plan;
            }
            plan.ResolvedTargetPath = asset.AbsoluteRoot;

            // Walk the project-side folder and build a plan whose Source = project,
            // Target = library. ApplyPush will then copy project -> library.
            var manifest = assetType.Layout == AssetLayout.FileCollection ? AssetTransferFiles.Manifest(asset) : null;
            foreach (var rel in AssetTransferFiles.Walk(projectAssetFolder, plan.Warnings))
            {
                if (manifest != null && !manifest.Contains(rel)) continue;
                var srcAbs = Path.Combine(projectAssetFolder, rel);
                var info = new FileInfo(srcAbs);

                var tgtAbs = Path.GetFullPath(Path.Combine(asset.AbsoluteRoot, rel));
                if (!AssetTransferFiles.IsUnder(tgtAbs, asset.AbsoluteRoot))
                {
                    plan.Warnings.Add($"Skipping '{rel}' (target escapes library asset root).");
                    continue;
                }

                FileChangeKind kind;
                long? targetSize = null;
                if (!File.Exists(tgtAbs))
                {
                    kind = FileChangeKind.New;
                }
                else
                {
                    targetSize = new FileInfo(tgtAbs).Length;
                    kind = HashEquals(srcAbs, tgtAbs) ? FileChangeKind.Identical : FileChangeKind.Modified;
                }

                plan.Changes.Add(new FileChange
                {
                    RelativePath = rel,
                    Kind = kind,
                    SourceAbsolutePath = srcAbs,
                    TargetAbsolutePath = tgtAbs,
                    SourceSize = info.Length,
                    TargetSize = targetSize,
                    Apply = kind == FileChangeKind.New, // safer default for pull too
                });
            }

            return plan;
        }

        private static bool HashEquals(string a, string b)
        {
            using var sha = SHA256.Create();
            using var sa = File.OpenRead(a);
            using var sb = File.OpenRead(b);
            var ha = sha.ComputeHash(sa);
            var hb = sha.ComputeHash(sb);
            if (ha.Length != hb.Length) return false;
            for (var i = 0; i < ha.Length; i++)
            {
                if (ha[i] != hb[i]) return false;
            }
            return true;
        }
    }
}
