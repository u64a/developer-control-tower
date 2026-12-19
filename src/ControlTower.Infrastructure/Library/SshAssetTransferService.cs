using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Infrastructure.Diagnostics;
using ControlTower.Infrastructure.Ssh;
using Renci.SshNet;

namespace ControlTower.Infrastructure.Library
{
    /// <summary>
    /// Pushes assets to an SSH-hosted target via SFTP. Same preview-first model
    /// as the local service: hashes both sides, defaults Modified to off,
    /// rejects path-traversal in manifests, no deletes.
    /// </summary>
    public sealed class SshAssetTransferService : IAssetTransferService
    {
        private readonly SshAssetConnection _connection;

        public SshAssetTransferService(
            IStoreProvider storeProvider,
            ICredentialStore credentialStore,
            SshNetClientFactory sshClientFactory)
        {
            _connection = new SshAssetConnection(storeProvider, credentialStore, sshClientFactory);
        }

        public AssetPushPlan PreparePush(
            LibraryAsset asset,
            AssetType assetType,
            string libraryRoot,
            string targetProjectRoot,
            IEnumerable<string> includedFiles = null)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            if (assetType == null) throw new ArgumentNullException(nameof(assetType));

            var plan = new AssetPushPlan { Asset = asset, TargetRoot = targetProjectRoot };

            if (!_connection.TryPrepare(targetProjectRoot, AssetTransferFiles.Target(asset, assetType),
                    out var store, out var hostPart, out var resolvedTarget, out var remoteIsWindows, out var issue))
            {
                plan.Warnings.Add(issue);
                return plan;
            }

            plan.RemoteIsWindows = remoteIsWindows;
            plan.ResolvedTargetPath = $"{hostPart}:{resolvedTarget}";

            if (string.IsNullOrWhiteSpace(asset.AbsoluteRoot) || !Directory.Exists(asset.AbsoluteRoot))
            {
                plan.Warnings.Add($"Asset folder not found on disk: {asset.AbsoluteRoot}");
                return plan;
            }

            var sourceFiles = AssetTransferFiles.PushSources(asset, assetType, includedFiles, plan.Warnings);
            // Open SFTP for diff + later apply.
            try
            {
                using var sftp = _connection.CreateSftp(store);
                sftp.Connect();

                foreach (var rel in sourceFiles)
                {
                    var srcAbs = Path.Combine(asset.AbsoluteRoot, rel);
                    if (!LibraryPathContainment.TryResolveRemoteTarget(
                            resolvedTarget,
                            rel,
                            remoteIsWindows,
                            out var tgtRemote,
                            out var fileTargetIssue))
                    {
                        plan.Warnings.Add(
                            $"File target '{rel}' rejected: {fileTargetIssue}");
                        continue;
                    }

                    FileChangeKind kind;
                    long? targetSize = null;
                    var sftpPath = SshAssetConnection.SftpPath(tgtRemote, remoteIsWindows);
                    if (!sftp.Exists(sftpPath))
                    {
                        kind = FileChangeKind.New;
                    }
                    else
                    {
                        var attrs = sftp.GetAttributes(sftpPath);
                        targetSize = attrs.Size;

                        // Hash both sides.
                        if (HashEqualsRemote(sftp, srcAbs, sftpPath))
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
                        TargetAbsolutePath = tgtRemote,
                        SourceSize = new FileInfo(srcAbs).Length,
                        TargetSize = targetSize,
                        Apply = kind == FileChangeKind.New,
                    });
                }

                sftp.Disconnect();
            }
            catch (Exception ex)
            {
                plan.Warnings.Add(SshAssetConnection.Failure("SFTP preview failed", ex));
            }

            return plan;
        }

        public AssetPushResult ApplyPush(AssetPushPlan plan)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));

            var result = new AssetPushResult();

            if (string.IsNullOrWhiteSpace(plan.ResolvedTargetPath) ||
                plan.Changes == null ||
                plan.Changes.Count == 0)
            {
                result.Success = false;
                result.Message = "No resolved target or no changes. Push aborted.";
                return result;
            }

            if (!TryValidateApplyPlan(
                    plan,
                    out var hostPart,
                    out var projectRoot,
                    out var resolvedTarget,
                    out var remoteIsWindows,
                    out var validationIssue))
            {
                result.Success = false;
                result.Message = "Remote target containment check failed: " + validationIssue;
                return result;
            }

            if (!_connection.TryResolve(hostPart, out var store, out var issue))
            {
                result.Message = issue;
                return result;
            }

            try
            {
                using var sftp = _connection.CreateSftp(store);
                sftp.Connect();
                var pathAccessor = new SshNetSftpPathAccessor(sftp);

                foreach (var change in plan.Changes)
                {
                    if (change == null)
                    {
                        result.Success = false;
                        result.Message = "Remote target containment check failed: the plan contains a missing change.";
                        return result;
                    }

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

                    if (!TryValidateChangeForApply(
                            plan,
                            change,
                            resolvedTarget,
                            remoteIsWindows,
                            out var normalizedTarget,
                            out var changeIssue))
                    {
                        result.Success = false;
                        result.Message =
                            $"Remote target containment check failed for '{change.RelativePath}': {changeIssue}";
                        return result;
                    }

                    using var fs = File.OpenRead(change.SourceAbsolutePath);

                    if (!LibraryPathContainment.TryGetRemoteDescendantSegments(
                            projectRoot,
                            normalizedTarget,
                            remoteIsWindows,
                            allowEqual: false,
                            out var normalizedProjectRoot,
                            out _,
                            out var descendantSegments,
                            out var descendantIssue))
                    {
                        result.Success = false;
                        result.Message =
                            $"Remote target containment check failed for '{change.RelativePath}': {descendantIssue}";
                        return result;
                    }

                    if (!SftpUploadPathGuard.TryPrepareUpload(
                            pathAccessor,
                            SshAssetConnection.SftpPath(normalizedProjectRoot, remoteIsWindows),
                            descendantSegments,
                            caseInsensitiveNames: remoteIsWindows,
                            out var sftpPath,
                            out var linkIssue))
                    {
                        result.Success = false;
                        result.Message =
                            $"SFTP upload path rejected for '{change.RelativePath}': {linkIssue}";
                        return result;
                    }

                    var expectedSftpPath = SshAssetConnection.SftpPath(
                        normalizedTarget,
                        remoteIsWindows);
                    if (!string.Equals(
                            sftpPath,
                            expectedSftpPath,
                            remoteIsWindows
                                ? StringComparison.OrdinalIgnoreCase
                                : StringComparison.Ordinal))
                    {
                        result.Success = false;
                        result.Message =
                            $"SFTP upload path rejected for '{change.RelativePath}': validated path mismatch.";
                        return result;
                    }

                    sftp.UploadFile(fs, sftpPath, canOverride: true);
                    result.FilesWritten++;
                }

                sftp.Disconnect();
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Message = SshAssetConnection.Failure("SFTP upload failed", ex);
                AppLogger.Error("sftp.apply", result.Message);
                return result;
            }

            result.Success = true;
            result.Message = $"Pushed {result.FilesWritten} file(s) over SFTP; skipped {result.FilesSkipped}; {result.FilesIdentical} identical.";
            return result;
        }

        // ---- helpers ----

        public AssetPushPlan PreparePull(
            LibraryAsset asset,
            AssetType assetType,
            string libraryRoot,
            string sourceProjectRoot)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            if (assetType == null) throw new ArgumentNullException(nameof(assetType));

            var plan = new AssetPushPlan { Asset = asset, TargetRoot = sourceProjectRoot };

            if (!_connection.TryPrepare(sourceProjectRoot, AssetTransferFiles.Target(asset, assetType),
                    out var store, out _, out var remoteAssetFolder, out var remoteIsWindows, out var issue))
            {
                plan.Warnings.Add(issue);
                return plan;
            }

            plan.RemoteIsWindows = remoteIsWindows;
            plan.ResolvedTargetPath = asset.AbsoluteRoot;

            try
            {
                using var sftp = _connection.CreateSftp(store);
                sftp.Connect();

                var remoteDirSftp = SshAssetConnection.SftpPath(remoteAssetFolder, remoteIsWindows);
                if (!sftp.Exists(remoteDirSftp))
                {
                    plan.Warnings.Add($"No deployed copy of '{asset.Id}' found at {remoteDirSftp}.");
                    sftp.Disconnect();
                    return plan;
                }

                // Recursively list remote files.
                var manifest = AssetTransferFiles.Manifest(asset);

                foreach (var remoteFile in EnumerateRemoteFiles(sftp, remoteDirSftp))
                {
                    var relSftp = remoteFile.Substring(remoteDirSftp.Length).TrimStart('/');
                    var rel = relSftp.Replace('/', Path.DirectorySeparatorChar);

                    if (AssetTransferFiles.IsMetadata(rel))
                    {
                        continue;
                    }

                    if (assetType.Layout == AssetLayout.FileCollection && !manifest.Contains(rel))
                    {
                        continue;
                    }

                    if (!LibraryPathContainment.TryResolveLocalDescendant(asset.AbsoluteRoot, rel,
                            true, out var tgtAbs, out var targetIssue))
                    {
                        plan.Warnings.Add($"Skipping '{rel}': {targetIssue}");
                        continue;
                    }

                    // Download remote file to a temp location so we can hash + later copy.
                    var tempPath = Path.Combine(Path.GetTempPath(),
                        "dct_pull_" + Guid.NewGuid().ToString("N"));
                    long remoteSize;
                    try
                    {
                        using (var fs = File.Create(tempPath))
                        {
                            sftp.DownloadFile(remoteFile, fs);
                        }
                        remoteSize = new FileInfo(tempPath).Length;
                    }
                    catch (Exception ex)
                    {
                        plan.Warnings.Add(SshAssetConnection.Failure($"Failed to download '{rel}'", ex));
                        try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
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
                        kind = HashEqualsLocal(tempPath, tgtAbs) ? FileChangeKind.Identical : FileChangeKind.Modified;
                    }

                    plan.Changes.Add(new FileChange
                    {
                        RelativePath = rel,
                        Kind = kind,
                        SourceAbsolutePath = tempPath, // points at the downloaded copy
                        TargetAbsolutePath = tgtAbs,
                        SourceSize = remoteSize,
                        TargetSize = targetSize,
                        Apply = kind == FileChangeKind.New,
                    });
                }

                sftp.Disconnect();
            }
            catch (Exception ex)
            {
                plan.Warnings.Add(SshAssetConnection.Failure("SFTP pull preview failed", ex));
            }

            return plan;
        }

        private static IEnumerable<string> EnumerateRemoteFiles(SftpClient sftp, string remoteDir)
        {
            foreach (var entry in sftp.ListDirectory(remoteDir))
            {
                if (entry.Name == "." || entry.Name == ".." || entry.IsSymbolicLink) continue;
                if (entry.IsDirectory)
                {
                    foreach (var sub in EnumerateRemoteFiles(sftp, entry.FullName))
                    {
                        yield return sub;
                    }
                }
                else if (entry.IsRegularFile)
                {
                    yield return entry.FullName;
                }
            }
        }

        private static bool HashEqualsLocal(string a, string b)
        {
            using var sha = SHA256.Create();
            byte[] ha, hb;
            using (var s = File.OpenRead(a)) ha = sha.ComputeHash(s);
            using (var s = File.OpenRead(b)) hb = sha.ComputeHash(s);
            if (ha.Length != hb.Length) return false;
            for (var i = 0; i < ha.Length; i++)
            {
                if (ha[i] != hb[i]) return false;
            }
            return true;
        }

        private static bool TryValidateApplyPlan(
            AssetPushPlan plan,
            out string hostPart,
            out string projectRoot,
            out string resolvedTarget,
            out bool remoteIsWindows,
            out string issue)
        {
            hostPart = string.Empty;
            projectRoot = string.Empty;
            resolvedTarget = string.Empty;
            remoteIsWindows = false;
            issue = string.Empty;

            if (!plan.RemoteIsWindows.HasValue)
            {
                issue = "The preview did not record the detected remote operating system.";
                return false;
            }

            remoteIsWindows = plan.RemoteIsWindows.Value;
            if (!SshAssetConnection.TryParse(
                    plan.TargetRoot,
                    out var projectHostPart,
                    out var candidateProjectRoot))
            {
                issue = "The original project root is not a recognised SSH path.";
                return false;
            }

            if (!SshAssetConnection.TryParse(
                    plan.ResolvedTargetPath,
                    out hostPart,
                    out var candidateTarget))
            {
                issue = "The resolved target is not a recognised SSH path.";
                return false;
            }

            if (!string.Equals(
                    projectHostPart,
                    hostPart,
                    StringComparison.Ordinal))
            {
                issue = "The resolved target host differs from the original project host.";
                return false;
            }

            if (!LibraryPathContainment.TryGetRemoteDescendantSegments(
                    candidateProjectRoot,
                    candidateTarget,
                    remoteIsWindows,
                    allowEqual: true,
                    out projectRoot,
                    out resolvedTarget,
                    out _,
                    out issue))
            {
                return false;
            }

            foreach (var change in plan.Changes)
            {
                if (change == null)
                {
                    issue = "The plan contains a missing change entry.";
                    return false;
                }
                if (!change.Apply)
                {
                    continue;
                }

                if (!TryValidateChangeForApply(
                        plan,
                        change,
                        resolvedTarget,
                        remoteIsWindows,
                        out _,
                        out var changeIssue))
                {
                    issue = $"File '{change.RelativePath}' is unsafe: {changeIssue}";
                    return false;
                }
            }

            return true;
        }

        private static bool TryValidateChangeForApply(
            AssetPushPlan plan,
            FileChange change,
            string resolvedTarget,
            bool remoteIsWindows,
            out string normalizedTarget,
            out string issue)
        {
            normalizedTarget = string.Empty;
            issue = string.Empty;

            if (change == null)
            {
                issue = "The change entry is missing.";
                return false;
            }

            if (!LibraryPathContainment.TryResolveRemoteTarget(
                    resolvedTarget,
                    change.RelativePath,
                    remoteIsWindows,
                    out var expectedTarget,
                    out issue))
            {
                return false;
            }

            if (!LibraryPathContainment.TryValidateRemotePathWithinRoot(
                    resolvedTarget,
                    change.TargetAbsolutePath,
                    remoteIsWindows,
                    allowEqual: false,
                    out normalizedTarget,
                    out issue))
            {
                return false;
            }

            if (!LibraryPathContainment.RemotePathsEqual(
                    expectedTarget,
                    normalizedTarget,
                    remoteIsWindows))
            {
                issue = "The target no longer matches the previewed relative file path.";
                return false;
            }

            if (plan.Asset == null || string.IsNullOrWhiteSpace(plan.Asset.AbsoluteRoot))
            {
                issue = "The local asset root is missing.";
                return false;
            }

            if (!LibraryPathContainment.TryResolveLocalDescendant(
                    plan.Asset.AbsoluteRoot,
                    change.RelativePath,
                    inspectRootForReparsePoint: true,
                    out var expectedSource,
                    out issue))
            {
                issue = "The local source is unsafe: " + issue;
                return false;
            }

            if (!LibraryPathContainment.LocalPathsEqual(
                    expectedSource,
                    change.SourceAbsolutePath))
            {
                issue = "The local source no longer matches the asset-relative file path.";
                return false;
            }

            if (!File.Exists(expectedSource))
            {
                issue = "The local source file no longer exists.";
                return false;
            }

            return true;
        }

        private static bool HashEqualsRemote(SftpClient sftp, string localPath, string remoteSftpPath)
        {
            using var sha = SHA256.Create();
            byte[] localHash;
            using (var s = File.OpenRead(localPath))
            {
                localHash = sha.ComputeHash(s);
            }

            byte[] remoteHash;
            using (var ms = new MemoryStream())
            {
                sftp.DownloadFile(remoteSftpPath, ms);
                ms.Position = 0;
                using var sha2 = SHA256.Create();
                remoteHash = sha2.ComputeHash(ms);
            }

            if (localHash.Length != remoteHash.Length) return false;
            for (var i = 0; i < localHash.Length; i++)
            {
                if (localHash[i] != remoteHash[i]) return false;
            }
            return true;
        }

    }
}
