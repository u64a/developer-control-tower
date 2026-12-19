using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Core.Ssh;
using ControlTower.Infrastructure.Configuration;

namespace ControlTower.Infrastructure.Git
{
    public sealed class GitRepoScanner : IRepoScanner
    {
        private readonly ToolSettings _settings;
        private readonly ISshService _sshService;
        private readonly ICredentialStore _credentialStore;
        private readonly IStoreProvider _storeProvider;
        internal readonly record struct Probe(bool Success, string Output, string Error);
        private readonly Func<string, string, Probe> _runProcess = RunProcess;

        internal GitRepoScanner(ToolSettings settings, Func<string, string, Probe> runProcess)
            : this(settings)
        {
            _runProcess = runProcess;
        }

        public GitRepoScanner()
            : this(new ToolSettings(), null, null, null)
        {
        }

        public GitRepoScanner(ToolSettings settings)
            : this(settings, null, null, null)
        {
        }

        public GitRepoScanner(
            ToolSettings settings,
            ISshService sshService,
            ICredentialStore credentialStore,
            IStoreProvider storeProvider)
        {
            _settings = settings ?? new ToolSettings();
            _sshService = sshService;
            _credentialStore = credentialStore;
            _storeProvider = storeProvider;
        }

        public RepoSnapshot Scan(string repoPath)
        {
            var snapshot = new RepoSnapshot();
            snapshot.RepoPath = repoPath;

            if (IsSshPath(repoPath))
            {
                return ScanSsh(repoPath, snapshot);
            }

            if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            {
                snapshot.IsAvailable = false;
                snapshot.StatusMessage = "Local repo path is missing or unavailable";
                return snapshot;
            }

            var prefix = "-C \"" + EscapeQuotes(repoPath) + "\" ";
            return ScanRepository(snapshot, args => _runProcess(_settings.GitCommand, prefix + args), remote: false);
        }

        private RepoSnapshot ScanSsh(string sshPath, RepoSnapshot snapshot)
        {
            string host;
            string remotePath;
            if (!TryParseSshPath(sshPath, out host, out remotePath))
            {
                snapshot.IsAvailable = false;
                snapshot.StatusMessage = "SSH target is not valid";
                return snapshot;
            }

            snapshot.RepoPath = host + ":" + remotePath;

            // Use SSH.NET when available (supports password auth)
            if (_sshService != null && _credentialStore != null && _storeProvider != null)
            {
                return ScanSshViaService(host, remotePath, snapshot);
            }

            // Fallback: shell out to ssh.exe (only works with key-based auth)
            if (!IsInertUnderOtherShell(remotePath, false))
            {
                snapshot.StatusMessage = "SSH target is not valid";
                return snapshot;
            }
            var escapedPath = remotePath.Replace("'", "'\\''");
            var prefix = "-o BatchMode=yes -o ConnectTimeout=5 " + host + " \"git -C '" + escapedPath + "' ";
            return ScanRepository(snapshot, args => _runProcess(_settings.SshCommand, prefix + args + "\""), remote: true);
        }

        private RepoSnapshot ScanSshViaService(string hostPart, string remotePath, RepoSnapshot snapshot)
        {
            // Parse user@host
            string user = null;
            string hostname = hostPart;
            var atIndex = hostPart.IndexOf('@');
            if (atIndex > 0)
            {
                user = hostPart.Substring(0, atIndex);
                hostname = hostPart.Substring(atIndex + 1);
            }

            // Find matching store by host and user
            var store = FindMatchingStore(hostname, user);
            if (store == null)
            {
                snapshot.IsAvailable = false;
                snapshot.StatusMessage = $"No SSH store configured for host '{hostname}'";
                return snapshot;
            }

            var password = string.Empty;
            if (!string.IsNullOrWhiteSpace(store.CredentialTarget))
            {
                password = _credentialStore.GetPassword(store.CredentialTarget);
            }

            var sshUser = user ?? store.User;
            int port = store.Port > 0 ? store.Port : 22;

            // Detect the remote OS from the path shape so we can quote correctly.
            // POSIX absolute paths start with '/'; Windows absolute paths start with a
            // drive letter. The store Root is used as a fallback hint for relative paths.
            bool isWindowsRemote = RemotePathIsWindows(remotePath, store);

            string quotedPath;
            try
            {
                quotedPath = isWindowsRemote
                    ? SshCommandQuoter.QuoteWindows(remotePath)
                    : SshCommandQuoter.QuotePosix(remotePath);
            }
            catch (ArgumentException)
            {
                snapshot.IsAvailable = false;
                snapshot.StatusMessage = "SSH path contains unsafe characters";
                return snapshot;
            }

            // The quoting style was chosen from the path's shape, not from the
            // host, so the path must also be inert if the other kind of shell
            // ends up reading the line.
            if (!IsInertUnderOtherShell(remotePath, isWindowsRemote))
            {
                snapshot.IsAvailable = false;
                snapshot.StatusMessage = "SSH path contains unsafe characters";
                return snapshot;
            }

            return ScanRepository(snapshot, args =>
            {
                var result = _sshService.RunCommand(hostname, port, sshUser, password, "git -C " + quotedPath + " " + args);
                return new Probe(result.Success, result.Output, result.Error);
            }, remote: true);
        }

        private static RepoSnapshot ScanRepository(RepoSnapshot snapshot, Func<string, Probe> run, bool remote)
        {
            var head = run("rev-parse --abbrev-ref HEAD");
            var branch = (head.Output ?? string.Empty).Trim();
            if (!head.Success || branch.Length == 0 || branch.StartsWith("fatal:", StringComparison.OrdinalIgnoreCase))
            {
                snapshot.StatusMessage = BranchFailure(head.Success ? branch : head.Error, remote);
                return snapshot;
            }

            var status = run("status --porcelain");
            if (!status.Success)
            {
                snapshot.StatusMessage = "Git working tree status unavailable";
                return snapshot;
            }

            snapshot.Branch = branch;
            snapshot.IsAvailable = true;
            snapshot.IsDirty = !string.IsNullOrWhiteSpace(status.Output);
            ReadUpstream(snapshot, run("rev-list --left-right --count HEAD...@{upstream}"));
            var log = run("log -1 --format=%ci");
            if (log.Success && DateTime.TryParse(log.Output, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed))
                snapshot.LastCommitUtc = parsed.ToUniversalTime();

            var origin = run("remote get-url origin");
            var url = origin.Output?.Trim();
            if (origin.Success && !string.IsNullOrWhiteSpace(url) &&
                !url.StartsWith("fatal:", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("error:", StringComparison.OrdinalIgnoreCase))
                snapshot.OriginUrl = url;
            snapshot.StatusMessage = remote ? "Remote SSH repo scan complete" : "Repo scan complete";
            return snapshot;
        }

        private static string BranchFailure(string error, bool remote)
        {
            var line = (error ?? string.Empty).Split('\n')[0].Trim();
            if (line.Contains("ambiguous argument", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("unknown revision", StringComparison.OrdinalIgnoreCase))
                return "Empty repository (no commits yet)";
            if (!remote) return "Git repo not available";
            return line.Length == 0 ? "SSH repo unavailable" : "SSH: " + line;
        }

        private static void ReadUpstream(RepoSnapshot snapshot, Probe upstream)
        {
            if (!upstream.Success) return;
            var pieces = upstream.Output.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (pieces.Length != 2 ||
                !int.TryParse(pieces[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ahead) ||
                !int.TryParse(pieces[1], NumberStyles.None, CultureInfo.InvariantCulture, out var behind))
                return;
            snapshot.HasUpstream = true;
            snapshot.AheadBy = ahead;
            snapshot.BehindBy = behind;
        }

        private RepoStore FindMatchingStore(string hostname, string user)
        {
            var stores = _storeProvider.GetStores();
            if (stores == null || stores.Count == 0)
            {
                return null;
            }

            // Prefer exact match on host + user
            var match = stores.FirstOrDefault(s =>
                s.IsSsh &&
                string.Equals(s.Host, hostname, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(user) &&
                string.Equals(s.User, user, StringComparison.OrdinalIgnoreCase));

            if (match != null)
            {
                return match;
            }

            // Fall back to host-only match
            return stores.FirstOrDefault(s =>
                s.IsSsh &&
                string.Equals(s.Host, hostname, StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsSshPath(string repoPath)
        {
            if (string.IsNullOrWhiteSpace(repoPath))
            {
                return false;
            }

            // Detect scp-style SSH paths (host:path) but not Windows drive letters (C:\)
            var colonIndex = repoPath.IndexOf(':');
            return colonIndex > 1 && colonIndex < repoPath.Length - 1;
        }

        private static bool TryParseSshPath(string sshPath, out string host, out string remotePath)
        {
            host = string.Empty;
            remotePath = string.Empty;

            if (string.IsNullOrWhiteSpace(sshPath))
            {
                return false;
            }

            var separator = sshPath.IndexOf(':');
            if (separator <= 1 || separator >= sshPath.Length - 1)
            {
                return false;
            }

            host = sshPath.Substring(0, separator).Trim();
            remotePath = sshPath.Substring(separator + 1).Trim();
            return IsSafeHost(host) && IsSafeRemotePath(remotePath);
        }

        /// <summary>
        /// Infers whether the remote path resides on a Windows host.
        /// POSIX absolute paths start with '/'; Windows absolute paths start with
        /// a drive letter followed by ':'. If the remotePath is relative or ambiguous,
        /// the store Root is used as a secondary hint. Defaults to POSIX (false).
        /// </summary>
        private static bool RemotePathIsWindows(string remotePath, RepoStore store)
        {
            if (!string.IsNullOrEmpty(remotePath))
            {
                if (remotePath[0] == '/') return false;
                if (remotePath.Length >= 2 && char.IsLetter(remotePath[0]) && remotePath[1] == ':') return true;
            }
            var root = store?.Root;
            if (!string.IsNullOrEmpty(root))
            {
                if (root[0] == '/') return false;
                if (root.Length >= 2 && char.IsLetter(root[0]) && root[1] == ':') return true;
            }
            return false;
        }

        private static bool IsSafeHost(string host)
        {
            // A leading '-' would reach ssh.exe as an option, not a host.
            return !string.IsNullOrWhiteSpace(host) &&
                   Regex.IsMatch(host, @"^[A-Za-z0-9][A-Za-z0-9._@-]*$");
        }

        /// <summary>
        /// A path quoted for one shell must not become live if the remote
        /// turns out to run the other. Double quotes (the cmd form) still let
        /// a POSIX shell expand <c>$</c> and backticks; single quotes (the
        /// POSIX form) mean nothing to cmd, which would then act on its own
        /// operators.
        /// </summary>
        private static bool IsInertUnderOtherShell(string remotePath, bool quotedForWindows)
        {
            var active = quotedForWindows
                ? new[] { '$', '`' }
                : new[] { '&', '|', '<', '>', '^', '%' };
            return (remotePath ?? string.Empty).IndexOfAny(active) < 0;
        }

        private static bool IsSafeRemotePath(string remotePath)
        {
            return !string.IsNullOrWhiteSpace(remotePath) &&
                   remotePath.IndexOfAny(new[] { '\r', '\n', '"' }) < 0;
        }

        private static string EscapeQuotes(string value)
        {
            return (value ?? string.Empty).Replace("\"", "\\\"");
        }

        private static Probe RunProcess(string fileName, string arguments)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return new Probe(false, "", "");
            }

            var psi = new ProcessStartInfo();
            psi.FileName = fileName;
            psi.Arguments = arguments;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;

            try
            {
                using (var process = Process.Start(psi))
                {
                    if (process == null)
                    {
                        return new Probe(false, "", "");
                    }

                    var output = process.StandardOutput.ReadToEndAsync();
                    var error = process.StandardError.ReadToEndAsync();
                    try
                    {
                        Task.WhenAll(output, error, process.WaitForExitAsync())
                            .WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
                    }
                    catch (TimeoutException)
                    {
                        try { process.Kill(entireProcessTree: true); } catch { }
                        return new Probe(false, "", "Command timed out");
                    }

                    return new Probe(process.ExitCode == 0, output.Result, error.Result);
                }
            }
            catch (Exception)
            {
                return new Probe(false, "", "Could not run Git command");
            }
        }
    }
}
