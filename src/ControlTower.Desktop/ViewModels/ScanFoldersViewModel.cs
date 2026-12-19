using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Core.UseCases;
using ControlTower.Infrastructure.Diagnostics;

namespace ControlTower.Desktop.ViewModels
{
    /// <summary>
    /// View-model for the Scan Folders dialog. Coordinates root selection,
    /// the <see cref="IRepoScanService"/> on a background task, and the
    /// per-row registration sequence. Marshals scan progress onto the UI
    /// dispatcher.
    /// </summary>
    public sealed class ScanFoldersViewModel : ObservableObject
    {
        private static readonly ScanOptions Options = new();

        private readonly IRepoScanService _scanService;
        private readonly IProjectRegistrationService _registrationService;
        private readonly WorkspaceProfileManager _profileManager;
        private readonly WorkspaceProfile _activeProfile;

        private CancellationTokenSource _scanCts;

        /// <summary>
        /// True if at least one row was successfully registered into the
        /// portfolio during this dialog's lifetime. Used by the host
        /// (Settings → Main) to decide whether to reload the project list
        /// after the dialog closes.
        /// </summary>
        public bool PortfolioMutated { get; private set; }

        /// <summary>
        /// True when registration changed the synced profile definitions or
        /// selected the machine-local All projects fallback. The host must
        /// rebuild its session because profile membership is captured when the
        /// service graph is constructed.
        /// </summary>
        public bool ProfileStateMutated { get; private set; }

        public ScanFoldersViewModel(
            IRepoScanService scanService,
            IProjectRegistrationService registrationService,
            WorkspaceProfileManager profileManager = null,
            WorkspaceProfile activeProfile = null)
        {
            _scanService = scanService ?? throw new ArgumentNullException(nameof(scanService));
            _registrationService = registrationService ?? throw new ArgumentNullException(nameof(registrationService));
            _profileManager = profileManager;
            _activeProfile = activeProfile;

            Roots = new ObservableCollection<ScanFolderRootViewModel>();
            Roots.CollectionChanged += (_, __) =>
            {
                OnPropertyChanged(nameof(CanAddRoot));
                OnPropertyChanged(nameof(CanRemoveRoot));
                OnPropertyChanged(nameof(CanScan));
            };

            Rows = new ObservableCollection<ScanRowViewModel>();
            Rows.CollectionChanged += (_, __) =>
            {
                OnPropertyChanged(nameof(HasRows));
                OnPropertyChanged(nameof(CanSelect));
                OnPropertyChanged(nameof(HasNoRows));
                OnPropertyChanged(nameof(CanRegister));
            };
        }

        public ObservableCollection<ScanFolderRootViewModel> Roots { get; }

        public ObservableCollection<ScanRowViewModel> Rows { get; }

        public bool HasRows => Rows.Count > 0;
        public bool HasNoRows => Rows.Count == 0 && !IsScanning;

        private bool _isScanning;
        public bool IsScanning
        {
            get => _isScanning;
            private set
            {
                if (!Set(ref _isScanning, value)) return;
                NotifyBusyChanged();
                OnPropertyChanged(nameof(CanCancel));
                OnPropertyChanged(nameof(HasNoRows));
            }
        }

        private bool _isRegistering;
        public bool IsRegistering
        {
            get => _isRegistering;
            private set { if (Set(ref _isRegistering, value)) NotifyBusyChanged(); }
        }

        private void NotifyBusyChanged()
        {
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(CanScan));
            OnPropertyChanged(nameof(CanClose));
            OnPropertyChanged(nameof(CanRegister));
            OnPropertyChanged(nameof(CanAddRoot));
            OnPropertyChanged(nameof(CanRemoveRoot));
            OnPropertyChanged(nameof(CanSelect));
        }

        public bool IsBusy => IsScanning || IsRegistering;

        public bool CanSelect => !IsBusy && HasRows;
        public bool CanAddRoot => !IsBusy && Roots.Count < Options.MaxRoots;
        public bool CanRemoveRoot => !IsBusy && Roots.Count > 0;
        public bool CanScan => !IsBusy && Roots.Count > 0;
        public bool CanCancel => IsScanning;
        public bool CanClose => !IsBusy;
        public bool CanRegister => !IsBusy && Rows.Any(r => r.IsSelected && r.IsSelectable);

        private string _progressText = string.Empty;
        public string ProgressText
        {
            get => _progressText;
            private set { _progressText = value ?? string.Empty; OnPropertyChanged(); }
        }

        private string _statusText = string.Empty;
        public string StatusText
        {
            get => _statusText;
            private set { _statusText = value ?? string.Empty; OnPropertyChanged(); }
        }

        public void AddRoot(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (!CanAddRoot) return;
            var trimmed = path.Trim();
            // De-dup the root list itself — adding the same folder twice
            // just confuses the scan.
            foreach (var existing in Roots)
            {
                if (string.Equals(existing.Path, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            Roots.Add(new ScanFolderRootViewModel(trimmed));
        }

        public void RemoveRoot(ScanFolderRootViewModel root)
        {
            if (!CanRemoveRoot || root == null) return;
            Roots.Remove(root);
        }

        public async Task ScanAsync()
        {
            if (IsBusy || Roots.Count == 0) return;

            using var scan = new CancellationTokenSource();
            _scanCts = scan;
            IsScanning = true;
            StatusText = string.Empty;
            ProgressText = "Starting scan…";
            // Clear stale rows on rescan.
            foreach (var row in Rows) row.PropertyChanged -= OnRowPropertyChanged;
            Rows.Clear();

            var rootPaths = Roots.Select(r => r.Path).ToList();
            var progress = new Progress<ScanProgressUpdate>(u =>
            {
                if (_scanCts != scan || scan.IsCancellationRequested) return;
                ProgressText = "Scanning " + u.RootPath + " — walked " + u.FoldersWalked
                    + " folders, found " + u.ReposFound + " repos."
                    + (string.IsNullOrEmpty(u.CurrentPath) ? string.Empty : "  At: " + u.CurrentPath);
            });

            try
            {
                AppLogger.Info("ScanFolders", $"Scan starting for {rootPaths.Count} root(s).");
                ScanResult result = await Task.Run(
                    () => _scanService.ScanAsync(rootPaths, Options, progress, scan.Token),
                    scan.Token).ConfigureAwait(true);
                scan.Token.ThrowIfCancellationRequested();

                foreach (var candidate in result.Candidates)
                {
                    var row = ScanRowViewModel.FromCandidate(candidate);
                    row.IsSelected = row.IsSelectable && candidate.Kind == RepoKind.WorkingTree
                        && candidate.RemoteState == RemoteState.HasOrigin;
                    row.PropertyChanged += OnRowPropertyChanged;
                    Rows.Add(row);
                }

                ProgressText = "Scan complete: walked " + result.TotalFoldersWalked
                    + " folder(s), found " + result.Candidates.Count + " repo(s).";
                UpdateStatus(result);
                AppLogger.Info("ScanFolders", $"Scan complete: {result.Candidates.Count} candidate(s), {result.Issues.Count} issue(s).");
            }
            catch (OperationCanceledException)
            {
                ProgressText = "Scan cancelled.";
                StatusText = "Scan cancelled by user.";
                AppLogger.Info("ScanFolders", "Scan cancelled by user.");
            }
            catch (Exception ex)
            {
                ProgressText = "Scan failed: " + ex.Message;
                StatusText = ex.Message;
                AppLogger.Error("ScanFolders", "Scan failed: " + ex.Message);
            }
            finally
            {
                _scanCts = null;
                IsScanning = false;
            }
        }

        public void CancelScan()
        {
            if (_scanCts == null) return;
            ProgressText = "Cancelling…";
            _scanCts.Cancel();
        }

        public void SelectAllSelectable()
        {
            if (!CanSelect) return;
            foreach (var row in Rows.Where(r => r.IsSelectable))
            {
                row.IsSelected = true;
            }
            OnPropertyChanged(nameof(CanRegister));
        }

        public void SelectNone()
        {
            if (!CanSelect) return;
            foreach (var row in Rows)
            {
                row.IsSelected = false;
            }
            OnPropertyChanged(nameof(CanRegister));
        }

        public async Task RegisterSelectedAsync()
        {
            if (IsBusy) return;
            var selected = Rows.Where(r => r.IsSelected && r.IsSelectable).ToList();
            if (selected.Count == 0)
            {
                StatusText = "Select at least one row to register.";
                return;
            }

            IsRegistering = true;
            StatusText = "Registering…";
            int succeeded = 0;
            int failed = 0;
            int profileFailures = 0;

            try
            {
                // Sequential — we want stable per-row error reporting and
                // portfolio.yml writes are not concurrency-safe anyway.
                foreach (var row in selected)
                {
                    row.MarkPending();
                    var candidate = row.Candidate;
                    try
                    {
                        var (result, membership) = await Task.Run(() => Register(candidate));
                        if (!result.Success)
                        {
                            row.MarkFailed(result.Message);
                            failed++;
                            continue;
                        }

                        succeeded++;
                        PortfolioMutated = true;
                        if (membership?.Changed == true) ProfileStateMutated = true;
                        if (membership?.MembershipError != null) profileFailures++;
                        row.MarkRegistered(RegistrationDetail(result, membership));
                    }
                    catch (Exception ex)
                    {
                        row.MarkFailed(ex.Message);
                        failed++;
                        AppLogger.Error("ScanFolders", "Registration threw for '" + candidate.SuggestedSlug + "': " + ex.Message);
                    }
                }

                StatusText = succeeded + " registered" +
                    (failed > 0 ? ", " + failed + " failed" : string.Empty) +
                    (profileFailures > 0
                        ? ", " + profileFailures + " profile update" +
                          (profileFailures == 1 ? string.Empty : "s") +
                          " failed"
                        : string.Empty) +
                    ((failed > 0 || profileFailures > 0)
                        ? " (see Detail column)."
                        : ".");
                AppLogger.Info("ScanFolders", "Registration complete. " + StatusText);
            }
            finally
            {
                IsRegistering = false;
            }
        }

        private (ProjectRegistrationResult, ProfileMembershipUpdate) Register(ScanCandidate candidate)
        {
            var result = _registrationService.RegisterProject(candidate.CreateRegistrationRequest());
            var membership = result.Success && _activeProfile != null
                ? _profileManager?.IncludeRegisteredProject(_activeProfile, result.ProjectId)
                : null;
            return (result, membership);
        }

        private static string RegistrationDetail(ProjectRegistrationResult result, ProfileMembershipUpdate membership)
        {
            if (membership?.MembershipError == null) return result.Message;

            AppLogger.Warn("ScanFolders", "Registered '" + result.ProjectId + "' but profile membership failed.");
            var fallback = membership.FallbackError == null
                ? " All projects will be shown after this dialog closes."
                : " The project remains in the canonical portfolio and can be added through Manage profiles. " +
                  "The All projects fallback also failed: " + membership.FallbackError;
            return result.Message + " Profile membership could not be saved: " + membership.MembershipError + fallback;
        }

        private void OnRowPropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ScanRowViewModel.IsSelected))
            {
                OnPropertyChanged(nameof(CanRegister));
            }
        }

        private void UpdateStatus(ScanResult result)
        {
            int newRows = Rows.Count(r => r.Candidate.DuplicateKind == DuplicateKind.None);
            int duplicates = Rows.Count - newRows;
            int issues = result.Issues?.Count ?? 0;
            StatusText = newRows + " new, " + duplicates + " duplicates, " + issues + " issues.";
        }
    }

    /// <summary>Single scan root path.</summary>
    public sealed class ScanFolderRootViewModel
    {
        public ScanFolderRootViewModel(string path)
        {
            Path = path ?? string.Empty;
        }

        public string Path { get; }
        public override string ToString() => Path;
    }

    /// <summary>
    /// Row-level view-model for a single <see cref="ScanCandidate"/>.
    /// </summary>
    public sealed class ScanRowViewModel : ObservableObject
    {
        private ScanRowViewModel(ScanCandidate candidate)
        {
            Candidate = candidate;
            _detail = candidate.Detail ?? string.Empty;
        }

        public static ScanRowViewModel FromCandidate(ScanCandidate candidate)
            => new ScanRowViewModel(candidate);

        public ScanCandidate Candidate { get; }

        public string FolderName => Candidate.FolderName;
        public string FolderPath => Candidate.FolderPath;
        public string SuggestedSlug => Candidate.SuggestedSlug;
        public string DisplayOriginUrl => Candidate.DisplayOriginUrl;
        public string Branch => Candidate.Branch;

        public string StateLabel => BuildStateLabel(Candidate);

        public bool IsDuplicate => Candidate.DuplicateKind != DuplicateKind.None;

        public bool IsSelectable => _outcome != RegistrationOutcomeKind.Succeeded && Candidate.CanRegister;

        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    OnPropertyChanged();
                }
            }
        }

        private string _detail;
        public string Detail
        {
            get => _detail;
            private set { _detail = value ?? string.Empty; OnPropertyChanged(); }
        }

        private RegistrationOutcomeKind _outcome = RegistrationOutcomeKind.None;
        private string _outcomeMessage = string.Empty;
        public string OutcomeMessage
        {
            get => _outcomeMessage;
            private set
            {
                _outcomeMessage = value ?? string.Empty;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasOutcome));
            }
        }
        public bool HasOutcome => !string.IsNullOrEmpty(_outcomeMessage);

        public void MarkPending()
        {
            _outcome = RegistrationOutcomeKind.Pending;
            OutcomeMessage = "Registering…";
        }

        public void MarkRegistered(string message)
        {
            _outcome = RegistrationOutcomeKind.Succeeded;
            IsSelected = false;
            OutcomeMessage = string.IsNullOrWhiteSpace(message) ? "Registered." : "Registered: " + message;
            OnPropertyChanged(nameof(IsSelectable));
        }

        public void MarkFailed(string message)
        {
            _outcome = RegistrationOutcomeKind.Failed;
            OutcomeMessage = "Failed: " + (message ?? "unknown error");
        }

        private static string BuildStateLabel(ScanCandidate c)
        {
            string kindLabel;
            switch (c.Kind)
            {
                case RepoKind.WorkingTree: kindLabel = "Working tree"; break;
                case RepoKind.BareRepo: kindLabel = "Bare"; break;
                case RepoKind.WorktreePointer: kindLabel = "Worktree"; break;
                case RepoKind.Submodule: kindLabel = "Submodule"; break;
                default: kindLabel = "Other"; break;
            }

            switch (c.RemoteState)
            {
                case RemoteState.NoRemote: return kindLabel + " · no remote";
                case RemoteState.OriginHasCredentials: return kindLabel + " · creds in URL";
                default: return kindLabel;
            }
        }

        private enum RegistrationOutcomeKind
        {
            None,
            Pending,
            Succeeded,
            Failed
        }
    }
}
