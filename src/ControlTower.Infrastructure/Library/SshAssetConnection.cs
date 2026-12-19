using System;
using System.Linq;
using System.Text.RegularExpressions;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Infrastructure.Ssh;
using Renci.SshNet;

namespace ControlTower.Infrastructure.Library
{
    internal sealed class SshAssetConnection
    {
        private readonly IStoreProvider _stores;
        private readonly ICredentialStore _credentials;
        private readonly SshNetClientFactory _factory;
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        public SshAssetConnection(IStoreProvider stores, ICredentialStore credentials, SshNetClientFactory factory)
        {
            _stores = stores;
            _credentials = credentials;
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        }

        public static bool TryParse(string path, out string hostPart, out string root)
        {
            hostPart = root = string.Empty;
            if (string.IsNullOrWhiteSpace(path)) return false;
            var sep = path.IndexOf(':');
            if (sep <= 1 || sep >= path.Length - 1) return false;
            hostPart = path.Substring(0, sep).Trim();
            root = path.Substring(sep + 1);
            return Regex.IsMatch(hostPart, @"\A(?:[A-Za-z0-9][A-Za-z0-9._-]*@)?[A-Za-z0-9][A-Za-z0-9._-]*\z") &&
                   !string.IsNullOrWhiteSpace(root) && root.IndexOfAny(new[] { '\r', '\n', '"', '\0' }) < 0;
        }

        public bool TryResolve(string hostPart, out RepoStore store, out string issue)
        {
            var at = hostPart.IndexOf('@');
            var host = hostPart.Substring(at + 1);
            var user = at < 0 ? null : hostPart.Substring(0, at);
            var matches = _stores?.GetStores()?.Where(s => s.IsSsh &&
                string.Equals(s.Host, host, StringComparison.OrdinalIgnoreCase) &&
                (user == null || string.Equals(s.User, user, StringComparison.Ordinal)))
                .DistinctBy(s => (s.User, Port(s), s.CredentialTarget)).Take(2).ToList();
            store = null;
            if (matches == null || matches.Count == 0)
                issue = $"No SSH store configured for host '{host}' and the requested account.";
            else if (matches.Count > 1)
                issue = "Multiple SSH connections match this target. Select an unambiguous SSH store.";
            else if (Port(matches[0]) > 65535)
                issue = "The SSH store port must be between 1 and 65535.";
            else
            {
                store = matches[0];
                issue = string.Empty;
                return true;
            }
            return false;
        }

        public bool TryPrepare(string path, string relativePath, out RepoStore store,
            out string hostPart, out string folder, out bool windows, out string issue)
        {
            store = null;
            folder = string.Empty;
            windows = false;
            if (!TryParse(path, out hostPart, out var root))
            {
                issue = "Not a recognised SSH path.";
                return false;
            }
            if (!TryResolve(hostPart, out store, out issue)) return false;
            try
            {
                _factory.EnsureHostKeyPolicyConfigured();
                using var probe = _factory.CreateSshClient(store.Host, Port(store), store.User, Password(store), Timeout);
                probe.Connect();
                using var cmd = probe.RunCommand("echo %OS%");
                windows = cmd.Result?.IndexOf("Windows", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch (Exception ex)
            {
                issue = Failure("Could not connect to SSH host", ex);
                return false;
            }
            return LibraryPathContainment.TryResolveRemoteTarget(root, relativePath, windows, out folder, out issue);
        }

        public SftpClient CreateSftp(RepoStore store)
        {
            _factory.EnsureHostKeyPolicyConfigured();
            return _factory.CreateSftpClient(store.Host, Port(store), store.User, Password(store), Timeout);
        }

        private static int Port(RepoStore store) => store.Port > 0 ? store.Port : 22;

        private string Password(RepoStore store) => string.IsNullOrWhiteSpace(store.CredentialTarget)
            ? string.Empty : _credentials.GetPassword(store.CredentialTarget);

        public static string Failure(string operation, Exception error) => error switch
        {
            HostKeyUnconfirmedException => operation + ": confirm the host key in Settings first.",
            HostKeyMismatchException => operation + ": the host key does not match the trusted key.",
            _ => operation + ". Check the SSH store, connection and permissions."
        };

        public static string SftpPath(string path, bool windows)
        {
            var normalized = path.Replace('\\', '/');
            return windows && Regex.IsMatch(normalized, @"^[A-Za-z]:/") ? "/" + normalized : normalized;
        }
    }
}
