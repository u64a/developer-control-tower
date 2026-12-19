using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Infrastructure.Diagnostics;
using ControlTower.Infrastructure.Ssh;
using Renci.SshNet;

namespace ControlTower.Infrastructure.Library
{
    /// <summary>
    /// Captures an asset from a project (local or SSH-hosted) into the library.
    /// SSH support requires the SSH services to be wired in the constructor.
    /// </summary>
    public sealed class AssetCaptureService : IAssetCaptureService
    {
        private static readonly Regex SafeIdRegex =
            new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$", RegexOptions.Compiled);

        private readonly ILibraryProvider _libraryProvider;
        private readonly SshAssetConnection _connection;

        public AssetCaptureService(ILibraryProvider libraryProvider)
            : this(libraryProvider, null, null, null)
        {
        }

        public AssetCaptureService(
            ILibraryProvider libraryProvider,
            IStoreProvider storeProvider,
            ICredentialStore credentialStore,
            SshNetClientFactory sshClientFactory)
        {
            _libraryProvider = libraryProvider;
            if (storeProvider != null && credentialStore != null && sshClientFactory != null)
                _connection = new SshAssetConnection(storeProvider, credentialStore, sshClientFactory);
        }

        public AssetCaptureResult CaptureFromLocal(
            string libraryRoot,
            LibraryIndex index,
            string assetId,
            string assetTypeId,
            string sourceFolder,
            string fromProjectId)
        {
            var precheck = ValidateCommon(libraryRoot, index, assetId, assetTypeId, out var type, out var destRoot, out var relPath);
            if (precheck != null) return precheck;

            if (string.IsNullOrWhiteSpace(sourceFolder) || !Directory.Exists(sourceFolder))
            {
                return Fail("Source folder not found.");
            }

            int copied;
            try
            {
                Directory.CreateDirectory(destRoot);
                copied = CopyTreeSafe(sourceFolder, destRoot);
            }
            catch (Exception ex)
            {
                return Fail("Copy failed: " + ex.Message);
            }

            return FinishCapture(libraryRoot, type, destRoot, relPath, assetId, fromProjectId, copied,
                "Captured from local project '" + fromProjectId + "'.");
        }

        public AssetCaptureResult CaptureFromSsh(
            string libraryRoot,
            LibraryIndex index,
            string assetId,
            string assetTypeId,
            string sshTarget,
            string remoteRelativePath,
            string fromProjectId)
        {
            if (_connection == null)
            {
                return Fail("SSH services not configured.");
            }

            var precheck = ValidateCommon(libraryRoot, index, assetId, assetTypeId, out var type, out var destRoot, out var relPath);
            if (precheck != null) return precheck;

            if (string.IsNullOrWhiteSpace(sshTarget))
            {
                return Fail("SSH target is required.");
            }
            if (string.IsNullOrWhiteSpace(remoteRelativePath))
            {
                return Fail("Remote relative path is required (e.g. .github/skills/my-skill).");
            }
            if (Path.IsPathRooted(remoteRelativePath) ||
                remoteRelativePath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
                    .Any(s => s == ".."))
            {
                return Fail("Remote relative path must be inside the project root and not escape with '..'.");
            }

            if (!_connection.TryPrepare(sshTarget, remoteRelativePath, out var store, out _,
                    out var remoteAssetFolder, out var remoteIsWindows, out var issue))
            {
                return Fail(issue);
            }
            var remoteSftp = SshAssetConnection.SftpPath(remoteAssetFolder, remoteIsWindows);

            int copied = 0;
            try
            {
                using var sftp = _connection.CreateSftp(store);
                sftp.Connect();

                if (!sftp.Exists(remoteSftp))
                {
                    sftp.Disconnect();
                    return Fail($"Remote source not found at {remoteSftp}.");
                }

                Directory.CreateDirectory(destRoot);
                copied = DownloadTree(sftp, remoteSftp, destRoot);
                sftp.Disconnect();
            }
            catch (Exception ex)
            {
                var message = SshAssetConnection.Failure("SFTP download failed", ex);
                AppLogger.Error("capture.ssh", message);
                return Fail(message);
            }

            return FinishCapture(libraryRoot, type, destRoot, relPath, assetId, fromProjectId, copied,
                "Captured from SSH project '" + fromProjectId + "'.");
        }

        // ---- shared finish + validation helpers ----

        private AssetCaptureResult ValidateCommon(
            string libraryRoot,
            LibraryIndex index,
            string assetId,
            string assetTypeId,
            out AssetType type,
            out string destRoot,
            out string relPath)
        {
            type = null; destRoot = null; relPath = null;

            if (string.IsNullOrWhiteSpace(libraryRoot) || !Directory.Exists(libraryRoot))
            {
                return Fail("Library root not found.");
            }
            if (!SafeIdRegex.IsMatch(assetId ?? string.Empty))
            {
                return Fail("Asset id must start with a letter or digit and contain only letters, digits, '.', '_' or '-'.");
            }
            if (string.IsNullOrWhiteSpace(assetTypeId))
            {
                return Fail("Asset type is required.");
            }

            type = index.AssetTypes.FirstOrDefault(t =>
                string.Equals(t.Id, assetTypeId, StringComparison.OrdinalIgnoreCase));
            if (type == null)
            {
                return Fail($"Unknown asset type '{assetTypeId}'. Update library.yml asset_types first.");
            }
            if (index.Assets.Any(a => string.Equals(a.Id, assetId, StringComparison.OrdinalIgnoreCase)))
            {
                return Fail($"An asset with id '{assetId}' already exists. Use Pull update instead.");
            }

            var typeFolder = type.Id + "s";
            relPath = $"{typeFolder}/{assetId}";
            destRoot = Path.GetFullPath(Path.Combine(libraryRoot, typeFolder, assetId));

            var libRootFull = Path.GetFullPath(libraryRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!destRoot.StartsWith(libRootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return Fail("Resolved destination falls outside library root.");
            }

            return null;
        }

        private AssetCaptureResult FinishCapture(
            string libraryRoot,
            AssetType type,
            string destRoot,
            string relPath,
            string assetId,
            string fromProjectId,
            int filesCopied,
            string description)
        {
            var asset = new LibraryAsset
            {
                Id = assetId,
                TypeId = type.Id,
                Path = relPath,
                Version = "1.0.0",
                LastUpdated = DateTime.UtcNow.ToString("yyyy-MM-dd"),
                Description = description,
                AbsoluteRoot = destRoot,
            };

            if (type.Layout == AssetLayout.FileCollection)
            {
                asset.Files = Directory.EnumerateFiles(destRoot)
                    .Select(p => Path.GetFileName(p))
                    .Where(n => !string.Equals(n, "asset.yml", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            try
            {
                _libraryProvider.RegisterAsset(libraryRoot, asset, fromProjectId);
            }
            catch (Exception ex)
            {
                return Fail("Capture copied files but registry update failed: " + ex.Message);
            }

            return new AssetCaptureResult
            {
                Success = true,
                AssetId = assetId,
                FilesCopied = filesCopied,
                Message = $"Captured '{assetId}' ({filesCopied} file(s)) into the library.",
            };
        }

        // ---- local helpers ----

        private static int CopyTreeSafe(string sourceRoot, string destRoot)
        {
            int count = 0;
            CopyInto(new DirectoryInfo(sourceRoot), sourceRoot, destRoot, ref count);
            return count;
        }

        private static void CopyInto(DirectoryInfo dir, string sourceRoot, string destRoot, ref int count)
        {
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return;
            foreach (var file in dir.EnumerateFiles())
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (string.Equals(file.Name, "asset.yml", StringComparison.OrdinalIgnoreCase)) continue;
                var rel = Path.GetRelativePath(sourceRoot, file.FullName);
                var dest = Path.Combine(destRoot, rel);
                var destDir = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);
                File.Copy(file.FullName, dest, overwrite: true);
                count++;
            }
            foreach (var sub in dir.EnumerateDirectories())
            {
                CopyInto(sub, sourceRoot, destRoot, ref count);
            }
        }

        // ---- SFTP helpers ----

        private static int DownloadTree(SftpClient sftp, string remoteDir, string localRoot)
        {
            int count = 0;
            foreach (var entry in sftp.ListDirectory(remoteDir))
            {
                if (entry.Name == "." || entry.Name == "..") continue;
                if (string.Equals(entry.Name, "asset.yml", StringComparison.OrdinalIgnoreCase)) continue;

                // A link could lead anywhere on the host; only real files and
                // folders inside the captured tree are copied.
                if (entry.IsSymbolicLink) continue;

                if (entry.IsDirectory)
                {
                    var subLocal = ResolveCaptureTarget(localRoot, entry.Name);
                    Directory.CreateDirectory(subLocal);
                    count += DownloadTree(sftp, entry.FullName, subLocal);
                }
                else if (entry.IsRegularFile)
                {
                    var localPath = ResolveCaptureTarget(localRoot, entry.Name);
                    using var fs = File.Create(localPath);
                    sftp.DownloadFile(entry.FullName, fs);
                    count++;
                }
            }
            return count;
        }

        /// <summary>
        /// Maps one remote entry name to a path directly inside
        /// <paramref name="localRoot"/>. The name comes from the remote host,
        /// where a backslash, colon or leading <c>..</c> is an ordinary
        /// filename character but would redirect the write on Windows, so
        /// anything that is not a plain Windows file name stops the capture.
        /// </summary>
        internal static string ResolveCaptureTarget(string localRoot, string remoteName)
        {
            var name = remoteName ?? string.Empty;
            var rootFull = Path.GetFullPath(localRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            var plain = name.Length > 0 &&
                        name != "." &&
                        name != ".." &&
                        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                        name[name.Length - 1] != '.' &&
                        name[name.Length - 1] != ' ';
            if (plain)
            {
                var full = Path.GetFullPath(Path.Combine(rootFull, name));
                if (string.Equals(Path.GetDirectoryName(full), rootFull, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(Path.GetFileName(full), name, StringComparison.Ordinal))
                {
                    return full;
                }
            }

            throw new InvalidOperationException(
                "The remote folder contains an entry whose name cannot be stored safely on this machine. Nothing further was copied.");
        }

        private static AssetCaptureResult Fail(string message)
            => new() { Success = false, Message = message };
    }
}
