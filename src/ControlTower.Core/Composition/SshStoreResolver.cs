using System;
using System.Collections.Generic;
using ControlTower.Core.Models;

namespace ControlTower.Core.Composition
{
    /// <summary>
    /// Pure function that resolves a store ID and folder name from an SSH target
    /// string by matching against configured SSH stores. No IO — fully testable.
    /// </summary>
    public static class SshStoreResolver
    {
        /// <summary>
        /// Attempts to match an SSH target string (e.g.
        /// <c>"devuser@192.168.64.10:d:\repos\myproject"</c>) against the
        /// configured SSH stores. Returns <c>true</c> plus the matched
        /// <paramref name="storeId"/> and <paramref name="folder"/> on an exact,
        /// unambiguous match; returns <c>false</c> (and empty out-params) otherwise.
        ///
        /// <para>Match criteria — ALL must hold:</para>
        /// <list type="number">
        ///   <item>The SSH target parses as <c>[user@]host:remotepath</c> with the
        ///   host being at least two characters before the first colon.</item>
        ///   <item>Exactly one SSH store's Host matches the target host
        ///   (case-insensitive). Stores with a trimmed Host shorter than two
        ///   characters are skipped.</item>
        ///   <item>If the target specifies a username, the store must have a non-blank
        ///   <see cref="RepoStore.User"/> that matches exactly (case-sensitive). A
        ///   store with blank/different user is rejected. If the target omits the
        ///   username, any store on that host is eligible.</item>
        ///   <item>The target remote path starts with the store Root (separator-
        ///   boundary checked) and the remainder is exactly one segment.</item>
        ///   <item>No ambiguity — only one store satisfies all above.</item>
        ///   <item>Stores with ambiguous User (contains '@') or Host (contains ':')
        ///   are skipped — they cannot round-trip through SSH target syntax.</item>
        /// </list>
        /// </summary>
        public static bool TryResolve(
            string sshTarget,
            IReadOnlyList<RepoStore> stores,
            out string storeId,
            out string folder)
        {
            storeId = string.Empty;
            folder = string.Empty;

            if (string.IsNullOrWhiteSpace(sshTarget) || stores == null || stores.Count == 0)
                return false;

            // Parse "[user@]host:remotepath".
            // sep <= 1 rejects bare Windows drive letters (e.g. "D:\repos\proj" where sep == 1
            // at the drive colon) and degenerate single-character "hostnames".
            var sep = sshTarget.IndexOf(':');
            if (sep <= 1 || sep >= sshTarget.Length - 1)
                return false;

            var hostWithUser = sshTarget.Substring(0, sep).Trim();
            var remotePath = sshTarget.Substring(sep + 1).Trim();

            // Parse the optional "user@" prefix.
            var atPos = hostWithUser.IndexOf('@');
            string targetUser = atPos >= 0 ? hostWithUser.Substring(0, atPos) : null;
            var targetHost = atPos >= 0 ? hostWithUser.Substring(atPos + 1) : hostWithUser;

            if (string.IsNullOrWhiteSpace(targetHost) || string.IsNullOrWhiteSpace(remotePath))
                return false;

            string matchedStoreId = null;
            string matchedFolder = null;

            foreach (var store in stores)
            {
                if (!MatchesEndpoint(store, targetHost, targetUser) ||
                    !TryGetFolder(store.Root, remotePath, out var remainder))
                    continue;

                // Ambiguity guard: a second matching store → reject entirely.
                if (matchedStoreId != null)
                    return false;

                matchedStoreId = store.Id;
                matchedFolder = remainder;
            }

            if (matchedStoreId == null)
                return false;

            storeId = matchedStoreId;
            folder = matchedFolder;
            return true;
        }

        private static bool MatchesEndpoint(RepoStore store, string host, string user)
        {
            if (store == null || !store.IsSsh || string.IsNullOrWhiteSpace(store.Id) ||
                string.IsNullOrWhiteSpace(store.Host) || store.Host.Trim().Length < 2 ||
                store.Host.Contains(':') || store.User?.Contains('@') == true)
                return false;

            return string.Equals(store.Host, host, StringComparison.OrdinalIgnoreCase) &&
                (user == null || (!string.IsNullOrWhiteSpace(store.User) &&
                                  string.Equals(store.User, user, StringComparison.Ordinal)));
        }

        private static bool TryGetFolder(string root, string path, out string folder)
        {
            folder = string.Empty;
            if (string.IsNullOrWhiteSpace(root)) return false;
            // Relative roots inherit the target's separator style; POSIX never translates backslashes.
            var backslash = path.Contains('\\');
            if (root.StartsWith('/') && backslash) return false;
            var windows = IsWindowsStylePath(root) || backslash;
            if (windows)
            {
                root = root.Replace('\\', '/');
                path = path.Replace('\\', '/');
            }

            var prefix = root.TrimEnd('/') + "/";
            if (!path.StartsWith(prefix, windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return false;
            folder = path.Substring(prefix.Length);
            return folder.Length > 0 && folder != "." && folder != ".." && !folder.Contains('/');
        }

        /// <summary>Windows-style path: second character is ':' after a drive letter.</summary>
        private static bool IsWindowsStylePath(string path) =>
            path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':';

    }
}
