#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Core.Ssh;
using SshCredentials = (string host, int port, string user, string password);

namespace ControlTower.Core.UseCases
{
    /// <summary>
    /// Drives Phase B Relocate. Walks a project from one store to another
    /// by cloning origin into the new destination, optionally copying ignored files,
    /// rebinding the portfolio entry, and optionally Recycle-Bin-ing the
    /// source. Preflight is read-only and surfaces every blocker so the
    /// user can fix them in one pass.
    /// </summary>
    /// <remarks>
    /// SSH→SSH is intentionally refused. Move via a local store first.
    /// </remarks>
    public sealed class RelocateProjectService : IRelocateProjectService
    {
        private const long MaxIgnoredFileBytes = 100L * 1024 * 1024;
        private const int MaxIgnoredFilesToCopy = 500;

        private readonly IRelocateFileSystem _fileSystem;
        private readonly IGitProcessAdapter _gitAdapter;
        private readonly IGitWorkspaceInspector _workspaceInspector;
        private readonly ISshGitInspector _sshGitInspector;
        private readonly IAsyncCloneService _cloneService;
        private readonly ISshService _sshService;
        private readonly ICredentialStore _credentialStore;
        private readonly IRelocateFileTransfer _fileTransfer;
        private readonly IProjectRegistrationService _registrationService;
        private readonly IStoreProvider _storeProvider;
        private readonly ILongRunningGitOperationLock _gitOperationLock;
        private readonly Func<string, string, bool>? _deleteToRecycleBin;

        public RelocateProjectService(
            IGitProcessAdapter gitAdapter,
            IGitWorkspaceInspector workspaceInspector,
            ISshGitInspector sshGitInspector,
            IAsyncCloneService cloneService,
            ISshService sshService,
            ICredentialStore credentialStore,
            IRelocateFileTransfer fileTransfer,
            IProjectRegistrationService registrationService,
            IStoreProvider storeProvider,
            ILongRunningGitOperationLock gitOperationLock,
            IRelocateFileSystem fileSystem,
            Func<string, string, bool>? deleteToRecycleBin = null)
        {
            _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
            _gitAdapter = gitAdapter ?? throw new ArgumentNullException(nameof(gitAdapter));
            _workspaceInspector = workspaceInspector ?? throw new ArgumentNullException(nameof(workspaceInspector));
            _sshGitInspector = sshGitInspector ?? throw new ArgumentNullException(nameof(sshGitInspector));
            _cloneService = cloneService ?? throw new ArgumentNullException(nameof(cloneService));
            _sshService = sshService ?? throw new ArgumentNullException(nameof(sshService));
            _credentialStore = credentialStore ?? throw new ArgumentNullException(nameof(credentialStore));
            _fileTransfer = fileTransfer ?? throw new ArgumentNullException(nameof(fileTransfer));
            _registrationService = registrationService ?? throw new ArgumentNullException(nameof(registrationService));
            _storeProvider = storeProvider ?? throw new ArgumentNullException(nameof(storeProvider));
            _gitOperationLock = gitOperationLock ?? throw new ArgumentNullException(nameof(gitOperationLock));
            _deleteToRecycleBin = deleteToRecycleBin;
        }

        public async Task<RelocatePreflightResult> PreflightAsync(RelocateRequest request, CancellationToken ct)
        {
            var result = new RelocatePreflightResult { OkToRelocate = false };
            if (request == null)
            {
                result.Issues.Add("No request supplied.");
                return result;
            }

            // ---- Target store resolution ----
            var targetStore = _storeProvider.GetStore(request.TargetStoreId);
            if (targetStore == null)
            {
                result.Issues.Add("Target store '" + (request.TargetStoreId ?? string.Empty) + "' not found.");
                return result;
            }

            // Folder name validation (defence in depth even before path math).
            string folder = (request.TargetFolder ?? string.Empty).Trim();
            if (!ProjectIdentity.IsValidFolderName(folder))
            {
                result.Issues.Add(
                    "Folder name must start with a letter or digit and contain only letters, digits, '.', '_' or '-' (max 100 chars).");
                return result;
            }

            bool sourceIsSsh = ComputeSourceIsSsh(request.SourceSshTarget);
            bool targetIsSsh = targetStore.IsSsh;
            result.SourceIsSsh = sourceIsSsh;
            result.TargetIsSsh = targetIsSsh;
            SshCredentials? targetCreds = null;
            bool targetIsWindows = false;

            // ---- SSH→SSH refusal (step 2) ----
            if (sourceIsSsh && targetIsSsh)
            {
                result.Issues.Add(
                    "SSH→SSH relocation isn't supported. Move to a local store first, then to the new SSH target.");
                return result;
            }

            if (targetIsSsh)
            {
                targetCreds = ResolveStoreCredentials(targetStore);
                if (targetCreds == null)
                {
                    result.Issues.Add("No credentials available for target SSH store.");
                    return result;
                }

                var targetConnection = _sshService.TestConnection(
                    targetCreds.Value.host,
                    targetCreds.Value.port,
                    targetCreds.Value.user,
                    targetCreds.Value.password);
                if (!targetConnection.Success)
                {
                    result.Issues.Add(
                        "Target SSH unreachable: "
                        + (string.IsNullOrEmpty(targetConnection.Code)
                            ? targetConnection.Error
                            : targetConnection.Code + " — " + targetConnection.Error));
                    return result;
                }

                if (!TryDetectRemoteIsWindows(
                    targetCreds.Value,
                    out targetIsWindows,
                    out var targetOsError))
                {
                    result.Issues.Add(targetOsError);
                    return result;
                }
                result.TargetIsWindows = targetIsWindows;
            }

            // ---- Resolve source and destination paths ----
            string sourcePath;
            if (sourceIsSsh)
            {
                if (!TryParseSshTarget(request.SourceSshTarget, out _, out var sshRemotePath))
                {
                    result.Issues.Add("Source SSH target is not in 'user@host:path' form.");
                    return result;
                }
                sourcePath = sshRemotePath;
            }
            else
            {
                sourcePath = (request.SourceLocalPath ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(sourcePath))
                {
                    result.Issues.Add("Source local path is empty.");
                    return result;
                }
            }

            string targetPath = ComputeTargetPath(targetStore, folder, targetIsWindows);
            result.ResolvedSourcePath = sourceIsSsh ? request.SourceSshTarget : sourcePath;
            result.ResolvedTargetPath = targetIsSsh
                ? FormatSshTarget(targetStore, folder, targetIsWindows)
                : targetPath;

            // ---- No-op guard (step 1) ----
            if (PathsLookIdentical(sourcePath, targetPath, sourceIsSsh: sourceIsSsh, targetIsSsh: targetIsSsh,
                request.SourceSshTarget, result.ResolvedTargetPath))
            {
                result.Issues.Add("Source and destination are identical.");
                return result;
            }

            ct.ThrowIfCancellationRequested();
            var sourceState = await InspectSourceAsync(request, result, sourcePath, ct).ConfigureAwait(false);
            if (sourceState == null || !ValidateSourceState(request, result, sourcePath, sourceState))
                return result;
            if (!CheckDestination(result, targetStore, targetPath, targetCreds))
                return result;

            AddPreflightWarnings(request, result, sourceState, sourcePath, targetPath);
            result.OkToRelocate = result.Issues.Count == 0;
            return result;
        }

        private async Task<RelocationGitState?> InspectSourceAsync(
            RelocateRequest request, RelocatePreflightResult result, string sourcePath, CancellationToken ct)
        {
            // ---- Source shape (steps 5, 6) ----
            GitWorkspaceClassification sourceClass;
            SshCredentials? sshCreds = null;
            try
            {
                if (result.SourceIsSsh)
                {
                    sshCreds = ResolveSshCredentials(request.SourceStoreId, request.SourceSshTarget);
                    if (sshCreds == null)
                    {
                        result.Issues.Add("No SSH store/credentials match the source target.");
                        return null;
                    }
                    sourceClass = await _sshGitInspector.ClassifyAsync(
                        sshCreds.Value.host, sshCreds.Value.port, sshCreds.Value.user, sshCreds.Value.password,
                        sourcePath, ct).ConfigureAwait(false);
                }
                else
                {
                    sourceClass = await _workspaceInspector.ClassifyAsync(sourcePath, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.Issues.Add("Could not inspect source: " + ex.Message);
                return null;
            }

            switch (sourceClass)
            {
                case NotARepo:
                    result.Issues.Add("Source is not a git repository.");
                    return null;
                case BareRepo:
                    result.Issues.Add("Source is a bare repo. Relocate only supports working-tree repos.");
                    return null;
            }

            var working = (WorkingTreeRepo)sourceClass;

            // Origin URL must be present (step 3).
            var originUrl = (working.OriginUrl ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(originUrl))
            {
                result.Issues.Add("Project has no origin URL. Set origin in the source repo first.");
                return null;
            }

            // Origin must not embed credentials (step 4).
            if (UrlSanitizer.HasCredentials(originUrl))
            {
                result.Issues.Add("Origin URL contains embedded credentials. Strip them before relocating.");
                return null;
            }
            result.OriginUrl = originUrl;

            // Shape rejects.
            if (working.HasSubmodules) result.Issues.Add("Source has submodules — not supported.");
            if (working.HasWorktrees) result.Issues.Add("Source has additional worktrees — not supported.");
            if (working.IsShallow) result.Issues.Add("Source is a shallow clone — not supported.");
            if (working.IsSparse) result.Issues.Add("Source uses sparse-checkout — not supported.");
            if (working.IsPartialClone) result.Issues.Add("Source is a partial clone — not supported.");
            if (working.IsDetached) result.Issues.Add("Source is in detached HEAD — check out a branch first.");

            // ---- Source clean (step 7) ----
            try
            {
                return await ReadSourceStateAsync(result.SourceIsSsh, sshCreds, sourcePath, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.Issues.Add("Could not establish relocation-safe source state: " + ex.Message);
                return null;
            }
        }

        private static bool ValidateSourceState(
            RelocateRequest request, RelocatePreflightResult result, string sourcePath, RelocationGitState sourceState)
        {
            if (!sourceState.Success)
            {
                result.Issues.Add(sourceState.ErrorMessage);
                return false;
            }

            if (string.IsNullOrWhiteSpace(sourceState.Branch))
            {
                result.Issues.Add("Source must be on a named branch.");
                return false;
            }

            if (!IsFullObjectId(sourceState.HeadSha))
            {
                result.Issues.Add("Source HEAD SHA is missing or is not a full Git object ID.");
                return false;
            }
            if (!IsFullObjectId(sourceState.OriginHeadSha))
            {
                result.Issues.Add("Origin branch HEAD SHA is missing or is not a full Git object ID.");
                return false;
            }

            result.SourceBranch = sourceState.Branch;
            result.SourceHeadSha = sourceState.HeadSha.ToLowerInvariant();
            result.SourceIsWindows = sourceState.RemoteIsWindows ?? false;
            var status = sourceState.Status;

            if (request.DeleteSourceAfterSuccess
                && !IsSafeSourceDeletionPath(
                    sourcePath,
                    result.SourceIsSsh,
                    result.SourceIsWindows))
            {
                result.Issues.Add(
                    "Source deletion is not allowed for a root, relative, or ambiguous path.");
            }

            int dirty = status.Modified.Count + status.Staged.Count + status.UntrackedNotIgnored.Count;
            if (dirty > 0)
            {
                result.Issues.Add(
                    $"Source has uncommitted changes (M:{status.Modified.Count} S:{status.Staged.Count} U:{status.UntrackedNotIgnored.Count}). " +
                    "Commit them in VS Code, then re-preflight.");
            }

            if (!status.AheadOfOrigin.HasValue || !status.BehindOrigin.HasValue)
            {
                result.Issues.Add("Source ahead/behind counts relative to origin could not be established.");
                return false;
            }

            int ahead = status.AheadOfOrigin.Value;
            int behind = status.BehindOrigin.Value;
            result.AheadOfOrigin = ahead;
            result.BehindOfOrigin = behind;

            if (ahead > 0 && dirty == 0)
            {
                result.NeedsPush = true;
                result.Issues.Add($"Source is {ahead} commit(s) ahead of origin. Push first (or use the Push button).");
            }

            if (behind > 0 && dirty == 0 && ahead == 0)
            {
                result.Warnings.Add($"Source is {behind} commit(s) behind origin. Origin will be the source of truth on the new clone.");
            }

            if (ahead == 0
                && !string.Equals(
                    sourceState.OriginHeadSha,
                    result.SourceHeadSha,
                    StringComparison.OrdinalIgnoreCase))
            {
                result.Issues.Add(
                    $"Source HEAD does not match the current origin/{result.SourceBranch}. Update the source first.");
            }
            return true;
        }

        private bool CheckDestination(
            RelocatePreflightResult result, RepoStore targetStore, string targetPath, SshCredentials? targetCreds)
        {
            // Preflight must not create a store or a destination.
            if (!result.TargetIsSsh)
            {
                try
                {
                    if (_fileSystem.DestinationOccupied(targetStore.Root, targetPath))
                    {
                        result.Issues.Add("Destination already exists and is non-empty. Choose a different folder name.");
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    result.Issues.Add("Cannot inspect target store: " + ex.Message);
                    return false;
                }
            }
            else
            {
                if (!TryRemoteDirectoryNonEmpty(
                    targetCreds!.Value,
                    targetPath,
                    result.TargetIsWindows,
                    out var targetNonEmpty,
                    out var collisionError))
                {
                    result.Issues.Add(collisionError);
                    return false;
                }
                if (targetNonEmpty)
                {
                    result.Issues.Add("Destination already exists and is non-empty on the SSH target. Choose a different folder name.");
                    return false;
                }
            }

            // ---- Remote-clone capability (step 10, SSH target only) ----
            if (result.TargetIsSsh)
            {
                var tgtCreds = targetCreds!.Value;
                var ver = _sshService.RunCommand(tgtCreds.host, tgtCreds.port, tgtCreds.user, tgtCreds.password, "git --version");
                if (!ver.Success || string.IsNullOrWhiteSpace(ver.Output) || ver.Output.IndexOf("git", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    result.Issues.Add("Target host has no usable git on PATH. Install git on the remote first.");
                    return false;
                }

                var branchRef = "refs/heads/" + result.SourceBranch;
                var probe = _sshService.RunCommand(
                    tgtCreds.host, tgtCreds.port, tgtCreds.user, tgtCreds.password,
                    "git ls-remote --heads -- "
                    + ShellQuoteForRemote(result.OriginUrl, result.TargetIsWindows)
                    + " "
                    + ShellQuoteForRemote(branchRef, result.TargetIsWindows));
                if (!probe.Success
                    || !TryReadLsRemoteSha(probe.Output, branchRef, out var targetOriginSha)
                    || (result.AheadOfOrigin == 0
                        && !string.Equals(
                            targetOriginSha,
                            result.SourceHeadSha,
                            StringComparison.OrdinalIgnoreCase)))
                {
                    result.Issues.Add(
                        "Target host cannot prove that cloning the selected origin branch reproduces source HEAD.");
                    return false;
                }
            }
            return true;
        }

        private void AddPreflightWarnings(
            RelocateRequest request, RelocatePreflightResult result, RelocationGitState sourceState,
            string sourcePath, string targetPath)
        {
            // ---- LFS warning (step 11) ----
            if (!result.SourceIsSsh && _fileSystem.UsesGitLfs(sourcePath))
            {
                result.Warnings.Add("Repo uses Git LFS. The relocated clone may not pull LFS objects automatically.");
            }

            // ---- Long-path warning (step 12) ----
            if (targetPath.Length > 240)
            {
                result.Warnings.Add($"Resolved target path is long ({targetPath.Length} chars); Windows long-path support may be required.");
            }

            // ---- Ignored inventory (step 13) ----
            result.IgnoredFilesCount = sourceState.Status.IgnoredFiles.Count;
            var transferableIgnored = GetTransferableIgnoredFiles(sourceState.Status.IgnoredFiles);
            if (!result.SourceIsSsh)
            {
                result.IgnoredFilesBytes = _fileSystem.EstimateBytes(sourcePath, transferableIgnored.Take(MaxIgnoredFilesToCopy));
            }
            if (!sourceState.IgnoredFilesInventoryComplete)
            {
                result.Warnings.Add(
                    "The ignored-file inventory exceeds the 1,000-entry safety limit and is incomplete. "
                    + "Relocation can continue, but source deletion is not permitted.");
            }
            else if (request.CopyIgnoredFiles
                && transferableIgnored.Count > MaxIgnoredFilesToCopy)
            {
                result.Warnings.Add(
                    $"Source has {transferableIgnored.Count} ignored files, exceeding the "
                    + $"{MaxIgnoredFilesToCopy}-file copy safety limit. They will not be copied "
                    + "and the source must be retained.");
            }
        }

        public async Task<RelocateResult> RelocateAsync(
            RelocateRequest request,
            IProgress<RelocateStepUpdate>? progress,
            CancellationToken ct)
        {
            var result = new RelocateResult();
            if (request == null)
            {
                result.ErrorMessage = "No request supplied.";
                result.FailedStep = RelocateStep.Preflight;
                return result;
            }

            using var lockHandle = await _gitOperationLock.AcquireAsync(ct).ConfigureAwait(false);

            // Re-run preflight to make sure the world hasn't changed while
            // the user was reading the dialog.
            progress?.Report(new RelocateStepUpdate(RelocateStep.Preflight, RelocateStepState.Running, "Re-checking preflight…", null));
            var pre = await PreflightAsync(request, ct).ConfigureAwait(false);
            if (!pre.OkToRelocate)
            {
                var combined = string.Join("; ", pre.Issues);
                progress?.Report(new RelocateStepUpdate(RelocateStep.Preflight, RelocateStepState.Failed, combined, null));
                result.FailedStep = RelocateStep.Preflight;
                result.ErrorMessage = combined;
                return result;
            }
            progress?.Report(new RelocateStepUpdate(RelocateStep.Preflight, RelocateStepState.Done, "Preflight passed.", null));

            var targetStore = _storeProvider.GetStore(request.TargetStoreId)!;
            string folder = request.TargetFolder.Trim();
            string targetPath = ComputeTargetPath(targetStore, folder, pre.TargetIsWindows);
            string sourcePath;
            if (pre.SourceIsSsh)
            {
                TryParseSshTarget(request.SourceSshTarget, out _, out sourcePath);
            }
            else
            {
                sourcePath = request.SourceLocalPath.Trim();
            }

            SshCredentials? tgtCreds = null;
            SshCredentials? srcCreds = null;
            if (pre.TargetIsSsh) tgtCreds = ResolveStoreCredentials(targetStore);
            if (pre.SourceIsSsh) srcCreds = ResolveSshCredentials(request.SourceStoreId, request.SourceSshTarget);

            var step = RelocateStep.CreateDestFolder;
            try
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new(step, RelocateStepState.Running, targetPath, null));
                CreateDestination(pre, targetPath, tgtCreds);
                progress?.Report(new(step, RelocateStepState.Done, "Created.", null));

                step = RelocateStep.CloneOrigin;
                progress?.Report(new(step, RelocateStepState.Running, "Cloning " + pre.OriginUrl, null));
                await CloneOriginAsync(pre, targetPath, tgtCreds, progress, ct).ConfigureAwait(false);
                progress?.Report(new(step, RelocateStepState.Done, "Clone complete.", null));
                progress?.Report(new(RelocateStep.MigrateMetadata, RelocateStepState.Done,
                    "Metadata is centralized — no repo copy needed.", null));

                step = RelocateStep.CopyIgnoredFiles;
                ct.ThrowIfCancellationRequested();
                var inventory = await CopyIgnoredFilesAsync(request, pre, sourcePath, srcCreds,
                    targetPath, tgtCreds, progress, ct).ConfigureAwait(false);

                step = RelocateStep.VerifyDestination;
                progress?.Report(new(step, RelocateStepState.Running, targetPath, null));
                await VerifyDestinationAsync(pre, sourcePath, srcCreds, targetPath, tgtCreds, ct).ConfigureAwait(false);
                progress?.Report(new(step, RelocateStepState.Done,
                    "Source and destination origin, branch, and HEAD match.", null));

                step = RelocateStep.RebindPortfolio;
                progress?.Report(new(step, RelocateStepState.Running, "Updating portfolio entry…", null));
                RebindPortfolio(request, pre, targetStore, folder, targetPath, ct);
                progress?.Report(new(step, RelocateStepState.Done, "Portfolio updated.", null));

                step = RelocateStep.DeleteSource;
                await RemoveSourceAsync(request, pre, sourcePath, srcCreds, inventory, progress, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                var detail = step == RelocateStep.CloneOrigin
                    ? $"Relocate cancelled. Partial clone at {targetPath}. Source untouched."
                    : "Relocate cancelled.";
                progress?.Report(new(step, RelocateStepState.Cancelled, detail, null));
                result.Cancelled = true;
                result.FailedStep = step;
                result.ErrorMessage = "Relocate cancelled.";
                return result;
            }
            catch (Exception ex)
            {
                progress?.Report(new(step, RelocateStepState.Failed, ex.Message, null));
                result.FailedStep = step;
                result.ErrorMessage = ex.Message;
                return result;
            }

            result.Success = true;
            result.FinalTargetPath = pre.TargetIsSsh
                ? FormatSshTarget(targetStore, folder, pre.TargetIsWindows)
                : targetPath;
            return result;
        }

        private void CreateDestination(RelocatePreflightResult pre, string targetPath, SshCredentials? tgtCreds)
        {
            if (!pre.TargetIsSsh)
            {
                _fileSystem.CreateDestination(targetPath);
            }
            else
            {
                var c = tgtCreds!.Value;
                var quotedTarget = ShellQuoteForRemote(targetPath, pre.TargetIsWindows);
                var mkdirCommand = pre.TargetIsWindows
                    ? "if not exist " + quotedTarget + " mkdir " + quotedTarget
                    : "mkdir -p " + quotedTarget;
                var mk = _sshService.RunCommand(
                    c.host, c.port, c.user, c.password, mkdirCommand);
                if (!mk.Success) throw new InvalidOperationException("Create remote directory failed: " + mk.Error);
            }
        }

        private async Task CloneOriginAsync(
            RelocatePreflightResult pre, string targetPath, SshCredentials? tgtCreds,
            IProgress<RelocateStepUpdate>? progress, CancellationToken ct)
        {
            if (!pre.TargetIsSsh)
            {
                var cloneReq = new CloneRequest(
                    RemoteUrl: pre.OriginUrl,
                    DestinationPath: targetPath,
                    Branch: pre.SourceBranch,
                    SingleBranch: true);
                var cloneProgress = progress == null
                    ? null
                    : new Progress<CloneProgress>(cp =>
                        progress.Report(new RelocateStepUpdate(
                            RelocateStep.CloneOrigin, RelocateStepState.Running,
                            cp.Stage + ": " + cp.Message, cp.PercentComplete)));
                var cloneResult = await _cloneService.CloneAsync(cloneReq, cloneProgress, ct).ConfigureAwait(false);
                if (cloneResult.Status == CloneStatus.Cancelled)
                {
                    throw new OperationCanceledException(ct);
                }
                if (!cloneResult.Success)
                {
                    throw new InvalidOperationException(cloneResult.Message);
                }
            }
            else
            {
                var c = tgtCreds!.Value;
                string cmd = "git clone --branch "
                    + ShellQuoteForRemote(pre.SourceBranch, pre.TargetIsWindows)
                    + " --single-branch "
                    + "-- "
                    + ShellQuoteForRemote(pre.OriginUrl, pre.TargetIsWindows)
                    + " "
                    + ShellQuoteForRemote(targetPath, pre.TargetIsWindows);
                var run = _sshService.RunCommand(c.host, c.port, c.user, c.password, cmd);
                if (!run.Success)
                {
                    throw new InvalidOperationException("Remote clone failed: " + (string.IsNullOrEmpty(run.Error) ? run.Output : run.Error));
                }
            }
        }

        private async Task<IReadOnlyList<string>?> CopyIgnoredFilesAsync(
            RelocateRequest request, RelocatePreflightResult pre,
            string sourcePath, SshCredentials? srcCreds, string targetPath, SshCredentials? tgtCreds,
            IProgress<RelocateStepUpdate>? progress, CancellationToken ct)
        {
            IReadOnlyList<string>? copiedIgnoredInventory = null;
            if (request.CopyIgnoredFiles)
            {
                progress?.Report(new RelocateStepUpdate(RelocateStep.CopyIgnoredFiles, RelocateStepState.Running,
                    pre.IgnoredFilesCount + " ignored entries", null));
                try
                {
                    // Re-read ignored to avoid races. The inspector keeps a
                    // bounded inventory and reports whether it is complete.
                    var sourceStateForIgnored = await ReadSourceStateAsync(
                        pre.SourceIsSsh,
                        srcCreds,
                        sourcePath,
                        ct).ConfigureAwait(false);
                    if (!TryValidateUnchangedSource(
                        sourceStateForIgnored,
                        pre,
                        out var sourceChangeError))
                    {
                        throw new InvalidOperationException(
                            sourceChangeError);
                    }

                    var ignored = GetTransferableIgnoredFiles(
                        sourceStateForIgnored.Status.IgnoredFiles);

                    var srcEndpoint = pre.SourceIsSsh
                        ? new RelocateEndpoint { IsSsh = true, Host = srcCreds!.Value.host, Port = srcCreds.Value.port, User = srcCreds.Value.user, Password = srcCreds.Value.password, RemotePath = sourcePath }
                        : new RelocateEndpoint { IsSsh = false, LocalPath = sourcePath };
                    var dstEndpoint = pre.TargetIsSsh
                        ? new RelocateEndpoint { IsSsh = true, Host = tgtCreds!.Value.host, Port = tgtCreds.Value.port, User = tgtCreds.Value.user, Password = tgtCreds.Value.password, RemotePath = targetPath }
                        : new RelocateEndpoint { IsSsh = false, LocalPath = targetPath };

                    if (!sourceStateForIgnored.IgnoredFilesInventoryComplete)
                    {
                        progress?.Report(new RelocateStepUpdate(RelocateStep.CopyIgnoredFiles, RelocateStepState.Warning,
                            "Ignored files were not copied because the inventory exceeds the 1,000-entry safety limit. Source will be retained.", null));
                    }
                    else if (ignored.Count > MaxIgnoredFilesToCopy)
                    {
                        progress?.Report(new RelocateStepUpdate(RelocateStep.CopyIgnoredFiles, RelocateStepState.Warning,
                            $"Ignored files were not copied because {ignored.Count} entries exceed the {MaxIgnoredFilesToCopy}-file safety limit. Source will be retained.", null));
                    }
                    else
                    {
                        var copy = await _fileTransfer.CopyFilesAsync(
                            srcEndpoint, dstEndpoint, ignored, MaxIgnoredFileBytes, ct).ConfigureAwait(false);
                        long accountedFiles = (long)copy.FilesCopied + copy.FilesSkipped;

                        if (!copy.Success)
                        {
                            var detail = string.IsNullOrWhiteSpace(copy.ErrorMessage)
                                ? "Ignored-file copy did not complete."
                                : "Some ignored files were not copied: " + copy.ErrorMessage;
                            progress?.Report(new RelocateStepUpdate(
                                RelocateStep.CopyIgnoredFiles,
                                RelocateStepState.Warning,
                                detail,
                                null));
                        }
                        else if (copy.FilesCopied < 0
                            || copy.FilesSkipped < 0
                            || accountedFiles != ignored.Count)
                        {
                            progress?.Report(new RelocateStepUpdate(
                                RelocateStep.CopyIgnoredFiles,
                                RelocateStepState.Warning,
                                $"Ignored-file copy could account for {accountedFiles} of {ignored.Count} file(s). Source will be retained.",
                                null));
                        }
                        else if (copy.Warnings.Count > 0 || copy.FilesSkipped > 0)
                        {
                            var warningDetail = copy.Warnings.Count == 0
                                ? string.Empty
                                : " (" + string.Join("; ", copy.Warnings.Take(3)) + ")";
                            var detail = $"Copied {copy.FilesCopied}, skipped {copy.FilesSkipped}{warningDetail}";
                            progress?.Report(new RelocateStepUpdate(RelocateStep.CopyIgnoredFiles, RelocateStepState.Warning, detail, null));
                        }
                        else
                        {
                            copiedIgnoredInventory = ignored;
                            progress?.Report(new RelocateStepUpdate(RelocateStep.CopyIgnoredFiles, RelocateStepState.Done,
                                $"Copied {copy.FilesCopied} file(s) ({FormatBytes(copy.BytesCopied)})", null));
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    progress?.Report(new RelocateStepUpdate(RelocateStep.CopyIgnoredFiles, RelocateStepState.Warning,
                        "Ignored copy failed: " + ex.Message, null));
                }
            }
            else
            {
                progress?.Report(new RelocateStepUpdate(RelocateStep.CopyIgnoredFiles, RelocateStepState.Skipped, "Not requested.", null));
            }
            return copiedIgnoredInventory;
        }

        private async Task VerifyDestinationAsync(
            RelocatePreflightResult pre, string sourcePath, SshCredentials? srcCreds,
            string targetPath, SshCredentials? tgtCreds, CancellationToken ct)
        {
            GitWorkspaceClassification destClass;
            if (!pre.TargetIsSsh)
            {
                destClass = await _workspaceInspector.ClassifyAsync(targetPath, ct).ConfigureAwait(false);
            }
            else
            {
                var c = tgtCreds!.Value;
                destClass = await _sshGitInspector.ClassifyAsync(
                    c.host, c.port, c.user, c.password, targetPath, ct).ConfigureAwait(false);
            }

            if (destClass is not WorkingTreeRepo destWorking)
            {
                throw new InvalidOperationException("Destination is not a working-tree repo after clone.");
            }

            // Compare origin via identity — handles scp vs https equivalence.
            var sourceIdentity = _workspaceInspector.GetRemoteIdentity(pre.OriginUrl);
            var destIdentity = _workspaceInspector.GetRemoteIdentity(destWorking.OriginUrl ?? string.Empty);
            if (!string.Equals(sourceIdentity, destIdentity, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Destination origin '{destWorking.OriginUrl}' does not match source origin '{pre.OriginUrl}'.");
            }

            RelocationGitState destinationState;
            if (!pre.TargetIsSsh)
            {
                destinationState = await _workspaceInspector.ReadRelocationStateAsync(
                    targetPath,
                    ct).ConfigureAwait(false);
            }
            else
            {
                var c = tgtCreds!.Value;
                destinationState = await _sshGitInspector.ReadRelocationStateAsync(
                    c.host,
                    c.port,
                    c.user,
                    c.password,
                    targetPath,
                    ct).ConfigureAwait(false);
            }

            if (!destinationState.Success)
            {
                throw new InvalidOperationException(
                    "Destination Git state could not be verified: " + destinationState.ErrorMessage);
            }
            if (!string.Equals(
                destinationState.Branch,
                pre.SourceBranch,
                StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Destination branch '{destinationState.Branch}' does not match source branch '{pre.SourceBranch}'.");
            }
            if (!string.Equals(
                destinationState.HeadSha,
                pre.SourceHeadSha,
                StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Destination HEAD '{destinationState.HeadSha}' does not match source HEAD '{pre.SourceHeadSha}'.");
            }

            var currentSourceState = await ReadSourceStateAsync(
                pre.SourceIsSsh,
                srcCreds,
                sourcePath,
                ct).ConfigureAwait(false);
            if (!TryValidateUnchangedSource(
                currentSourceState,
                pre,
                out var sourceChangeError))
            {
                throw new InvalidOperationException(
                    sourceChangeError + " The portfolio was not rebound.");
            }
        }

        private void RebindPortfolio(
            RelocateRequest request, RelocatePreflightResult pre, RepoStore targetStore,
            string folder, string targetPath, CancellationToken ct)
        {
            var regRequest = new ProjectRegistrationRequest
            {
                ProjectId = request.ProjectId,
                DisplayName = request.DisplayName,
                Summary = request.Summary,
                LifecycleState = string.IsNullOrWhiteSpace(request.LifecycleState) ? "active" : request.LifecycleState,
                LocalPath = pre.TargetIsSsh ? string.Empty : targetPath,
                SshTarget = pre.TargetIsSsh
                    ? FormatSshTarget(targetStore, folder, pre.TargetIsWindows)
                    : string.Empty,
                GitHubUrl = request.GitHubUrl,
                AdoUrl = request.AdoUrl,
                RemoteUrl = request.RemoteUrl,
                AllowOverwrite = true,
                // Metadata is central (keyed by project id); RegisterProject
                // reads the existing stub to preserve docs / external_refs and
                // rewrites the working-tree pointer to the new location.
                SourcePath = string.Empty
            };
            ct.ThrowIfCancellationRequested();
            var reg = _registrationService.RegisterProject(regRequest);
            if (!reg.Success)
            {
                throw new InvalidOperationException(reg.Message);
            }
        }

        private async Task RemoveSourceAsync(
            RelocateRequest request, RelocatePreflightResult pre, string sourcePath, SshCredentials? srcCreds,
            IReadOnlyList<string>? copiedIgnoredInventory, IProgress<RelocateStepUpdate>? progress, CancellationToken ct)
        {
            // ---- Step 7: Delete source (optional) ----
            if (request.DeleteSourceAfterSuccess)
            {
                if (request.CopyIgnoredFiles && copiedIgnoredInventory == null)
                {
                    progress?.Report(new RelocateStepUpdate(RelocateStep.DeleteSource, RelocateStepState.Skipped,
                        "Source not deleted — ignored-file transfer was not proven complete.", null));
                }
                else
                {
                    progress?.Report(new RelocateStepUpdate(RelocateStep.DeleteSource, RelocateStepState.Running, sourcePath, null));
                    try
                    {
                        var currentSourceState = await ReadSourceStateAsync(
                            pre.SourceIsSsh,
                            srcCreds,
                            sourcePath,
                            ct).ConfigureAwait(false);
                        if (!TryValidateUnchangedSource(
                            currentSourceState,
                            pre,
                            out var sourceChangeError))
                        {
                            throw new InvalidOperationException(
                                sourceChangeError + " It was not deleted.");
                        }

                        if (!currentSourceState.IgnoredFilesInventoryComplete)
                        {
                            throw new InvalidOperationException(
                                "The ignored-file inventory is incomplete. Source deletion was refused.");
                        }

                        if (request.CopyIgnoredFiles)
                        {
                            var currentIgnoredInventory = GetTransferableIgnoredFiles(
                                currentSourceState.Status.IgnoredFiles);
                            if (currentIgnoredInventory.Count > MaxIgnoredFilesToCopy
                                || !currentIgnoredInventory.SequenceEqual(
                                    copiedIgnoredInventory!,
                                    StringComparer.Ordinal))
                            {
                                throw new InvalidOperationException(
                                    "The ignored-file inventory changed after copy. Source deletion was refused.");
                            }
                        }

                        ct.ThrowIfCancellationRequested();
                        if (!pre.SourceIsSsh)
                        {
                            bool deleted = _deleteToRecycleBin?.Invoke(sourcePath, request.ProjectId) == true;
                            if (!deleted) throw new InvalidOperationException("Recycle bin deletion failed.");
                        }
                        else
                        {
                            var s = srcCreds!.Value;
                            string cmd = pre.SourceIsWindows
                                ? "rmdir /s /q " + ShellQuoteForRemote(sourcePath, isWindowsHost: true)
                                : "rm -rf " + ShellQuoteForRemote(sourcePath, isWindowsHost: false);
                            var del = _sshService.RunCommand(s.host, s.port, s.user, s.password, cmd);
                            if (!del.Success) throw new InvalidOperationException("Remote delete failed: " + del.Error);
                        }
                        progress?.Report(new RelocateStepUpdate(RelocateStep.DeleteSource, RelocateStepState.Done, "Source removed.", null));
                    }
                    catch (Exception ex)
                    {
                        progress?.Report(new RelocateStepUpdate(RelocateStep.DeleteSource, RelocateStepState.Warning,
                            "Could not remove source: " + ex.Message, null));
                    }
                }
            }
            else
            {
                progress?.Report(new RelocateStepUpdate(RelocateStep.DeleteSource, RelocateStepState.Skipped, "Source preserved.", null));
            }
        }

        public async Task<RelocateStepUpdate> PushSourceAsync(RelocateRequest request, CancellationToken ct)
        {
            if (request == null)
            {
                return new RelocateStepUpdate(RelocateStep.Preflight, RelocateStepState.Failed, "No request.", null);
            }

            bool sourceIsSsh = ComputeSourceIsSsh(request.SourceSshTarget);
            if (sourceIsSsh)
            {
                var sshCreds = ResolveSshCredentials(request.SourceStoreId, request.SourceSshTarget);
                if (sshCreds == null)
                {
                    return new RelocateStepUpdate(RelocateStep.Preflight, RelocateStepState.Failed,
                        "No SSH credentials for source.", null);
                }
                if (!TryParseSshTarget(request.SourceSshTarget, out _, out var remotePath))
                {
                    return new RelocateStepUpdate(RelocateStep.Preflight, RelocateStepState.Failed,
                        "SSH target malformed.", null);
                }
                var c = sshCreds.Value;
                if (!TryDetectRemoteIsWindows(c, out var remoteIsWindows, out var osError))
                {
                    return new RelocateStepUpdate(
                        RelocateStep.Preflight,
                        RelocateStepState.Failed,
                        osError,
                        null);
                }
                string cmd = "git -C " + ShellQuoteForRemote(remotePath, remoteIsWindows) + " push";
                var run = _sshService.RunCommand(c.host, c.port, c.user, c.password, cmd);
                if (!run.Success)
                {
                    return new RelocateStepUpdate(RelocateStep.Preflight, RelocateStepState.Failed,
                        "Push failed: " + (string.IsNullOrEmpty(run.Error) ? run.Output : run.Error), null);
                }
                return new RelocateStepUpdate(RelocateStep.Preflight, RelocateStepState.Done, "Push succeeded.", null);
            }
            else
            {
                var path = (request.SourceLocalPath ?? string.Empty).Trim();
                if (!_fileSystem.DirectoryExists(path))
                {
                    return new RelocateStepUpdate(RelocateStep.Preflight, RelocateStepState.Failed, "Source path missing.", null);
                }
                var run = await _gitAdapter.RunAsync(
                    new[] { "push" }, path, TimeSpan.FromMinutes(5), progress: null, ct).ConfigureAwait(false);
                if (run.ExitCode != 0)
                {
                    return new RelocateStepUpdate(RelocateStep.Preflight, RelocateStepState.Failed,
                        "Push failed: " + (string.IsNullOrEmpty(run.Stderr) ? run.Stdout : run.Stderr), null);
                }
                return new RelocateStepUpdate(RelocateStep.Preflight, RelocateStepState.Done, "Push succeeded.", null);
            }
        }

        // ---- Helpers ----

        private static string ComputeTargetPath(
            RepoStore targetStore,
            string folder,
            bool remoteIsWindows)
        {
            if (targetStore.IsSsh)
            {
                return JoinRemotePath(targetStore.Root, folder, remoteIsWindows);
            }
            return Path.GetFullPath(Path.Combine(targetStore.Root, folder));
        }

        private static string FormatSshTarget(
            RepoStore store,
            string folder,
            bool remoteIsWindows)
        {
            var userPrefix = string.IsNullOrWhiteSpace(store.User) ? string.Empty : store.User + "@";
            var remotePath = JoinRemotePath(store.Root, folder, remoteIsWindows);
            return userPrefix + store.Host + ":" + remotePath;
        }

        private static bool TryParseSshTarget(string sshTarget, out string host, out string remotePath)
        {
            host = string.Empty;
            remotePath = string.Empty;
            if (string.IsNullOrWhiteSpace(sshTarget)) return false;
            var sep = sshTarget.IndexOf(':');
            if (sep <= 1 || sep >= sshTarget.Length - 1) return false;
            host = sshTarget.Substring(0, sep).Trim();
            remotePath = sshTarget.Substring(sep + 1).Trim();
            return true;
        }

        // Defense in depth: treat the source as SSH only when SourceSshTarget
        // is both non-empty AND parses as a user@host:path tuple. This
        // prevents display-layer sentinels ("Not configured") from being
        // misinterpreted as a real SSH target.
        private static bool ComputeSourceIsSsh(string sshTarget)
        {
            return !string.IsNullOrWhiteSpace(sshTarget)
                && TryParseSshTarget(sshTarget, out _, out _);
        }

        private static bool PathsLookIdentical(
            string sourcePath, string targetPath,
            bool sourceIsSsh, bool targetIsSsh,
            string sourceSshTarget, string resolvedTargetPath)
        {
            if (sourceIsSsh != targetIsSsh) return false;
            if (!sourceIsSsh)
            {
                try
                {
                    var s = Path.GetFullPath(sourcePath).TrimEnd(Path.DirectorySeparatorChar);
                    var t = Path.GetFullPath(targetPath).TrimEnd(Path.DirectorySeparatorChar);
                    return string.Equals(s, t, StringComparison.OrdinalIgnoreCase);
                }
                catch
                {
                    return false;
                }
            }
            return string.Equals((sourceSshTarget ?? string.Empty).Trim(),
                (resolvedTargetPath ?? string.Empty).Trim(),
                StringComparison.OrdinalIgnoreCase);
        }

        private SshCredentials? ResolveStoreCredentials(RepoStore store)
        {
            if (store == null || !store.IsSsh) return null;
            int port = store.Port > 0 ? store.Port : 22;
            string password = string.Empty;
            if (!string.IsNullOrWhiteSpace(store.CredentialTarget))
            {
                password = _credentialStore.GetPassword(store.CredentialTarget) ?? string.Empty;
            }
            return (store.Host, port, store.User, password);
        }

        private SshCredentials? ResolveSshCredentials(string storeId, string sshTarget)
        {
            if (!TryParseSshTarget(sshTarget, out var hostPart, out _)) return null;
            var atIdx = hostPart.LastIndexOf('@');
            string targetUser = atIdx >= 0 ? hostPart.Substring(0, atIdx) : string.Empty;
            string targetHost = atIdx >= 0 ? hostPart.Substring(atIdx + 1) : hostPart;
            if (string.IsNullOrWhiteSpace(targetHost)) return null;

            // Prefer the explicit store id, but never use its credentials for
            // a different host or user than the project target describes.
            var store = !string.IsNullOrWhiteSpace(storeId) ? _storeProvider.GetStore(storeId) : null;
            if (store != null && store.IsSsh)
            {
                if (!string.Equals(store.Host, targetHost, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(targetUser)
                        && !string.Equals(
                            store.User,
                            targetUser,
                            StringComparison.OrdinalIgnoreCase)))
                {
                    return null;
                }
                return ResolveStoreCredentials(store);
            }

            var match = _storeProvider.GetStores().FirstOrDefault(
                s => s.IsSsh
                     && string.Equals(s.Host, targetHost, StringComparison.OrdinalIgnoreCase)
                     && (string.IsNullOrEmpty(targetUser)
                         || string.Equals(
                             s.User,
                             targetUser,
                             StringComparison.OrdinalIgnoreCase)));
            return ResolveStoreCredentials(match!);
        }

        private async Task<RelocationGitState> ReadSourceStateAsync(
            bool sourceIsSsh,
            SshCredentials? sourceCredentials,
            string sourcePath,
            CancellationToken ct)
        {
            if (!sourceIsSsh)
            {
                return await _workspaceInspector.ReadRelocationStateAsync(
                    sourcePath,
                    ct).ConfigureAwait(false);
            }

            if (!sourceCredentials.HasValue)
            {
                return RelocationGitState.Failure(
                    "Source SSH credentials are no longer available.");
            }

            var credentials = sourceCredentials.Value;
            return await _sshGitInspector.ReadRelocationStateAsync(
                credentials.host,
                credentials.port,
                credentials.user,
                credentials.password,
                sourcePath,
                ct).ConfigureAwait(false);
        }

        private static bool TryValidateUnchangedSource(
            RelocationGitState state,
            RelocatePreflightResult preflight,
            out string error)
        {
            error = string.Empty;
            if (!state.Success
                || !string.Equals(
                    state.Branch,
                    preflight.SourceBranch,
                    StringComparison.Ordinal)
                || !string.Equals(
                    state.HeadSha,
                    preflight.SourceHeadSha,
                    StringComparison.OrdinalIgnoreCase)
                || !string.Equals(
                    state.OriginHeadSha,
                    preflight.SourceHeadSha,
                    StringComparison.OrdinalIgnoreCase)
                || !string.Equals(
                    state.Upstream,
                    "origin/" + preflight.SourceBranch,
                    StringComparison.Ordinal)
                || state.Status.AheadOfOrigin != 0
                || state.Status.BehindOrigin != 0
                || state.Status.Modified.Count > 0
                || state.Status.Staged.Count > 0
                || state.Status.UntrackedNotIgnored.Count > 0)
            {
                error =
                    "Source changed or could not be reproduced exactly after cloning.";
                return false;
            }

            return true;
        }

        private static List<string> GetTransferableIgnoredFiles(
            IEnumerable<string> ignoredFiles)
        {
            return (ignoredFiles ?? Enumerable.Empty<string>())
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Where(path => !path.StartsWith(
                                   ".controltower/",
                                   StringComparison.OrdinalIgnoreCase)
                               && !path.StartsWith(
                                   ".controltower\\",
                                   StringComparison.OrdinalIgnoreCase))
                // The list is reported by the source, which for SSH is another
                // machine. Git never lists its own directory as ignored, so an
                // entry there is not a file to copy.
                .Where(path => !Validation.GitMetadataPath.Contains(path))
                .ToList();
        }

        private static bool IsSafeSourceDeletionPath(
            string path,
            bool isSsh,
            bool remoteIsWindows)
        {
            if (string.IsNullOrWhiteSpace(path)
                || path.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0)
            {
                return false;
            }

            if (isSsh && !remoteIsWindows)
            {
                if (!path.StartsWith("/", StringComparison.Ordinal)
                    || string.Equals(path.TrimEnd('/'), string.Empty, StringComparison.Ordinal))
                {
                    return false;
                }

                return !path.Split(
                        new[] { '/' },
                        StringSplitOptions.RemoveEmptyEntries)
                    .Any(segment =>
                        string.Equals(segment, ".", StringComparison.Ordinal)
                        || string.Equals(segment, "..", StringComparison.Ordinal));
            }

            var segments = path.Split(
                new[] { '\\', '/' },
                StringSplitOptions.RemoveEmptyEntries);
            if (segments.Any(segment =>
                string.Equals(segment, ".", StringComparison.Ordinal)
                || string.Equals(segment, "..", StringComparison.Ordinal)))
            {
                return false;
            }

            try
            {
                if (!Path.IsPathFullyQualified(path)) return false;
                var fullPath = Path.GetFullPath(path);
                var root = Path.GetPathRoot(fullPath);
                return !string.IsNullOrWhiteSpace(root)
                    && !string.Equals(
                        fullPath.TrimEnd('\\', '/'),
                        root.TrimEnd('\\', '/'),
                        StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private bool TryRemoteDirectoryNonEmpty(
            SshCredentials creds,
            string remotePath,
            bool remoteIsWindows,
            out bool nonEmpty,
            out string error)
        {
            nonEmpty = false;
            error = string.Empty;
            string quoted = ShellQuoteForRemote(remotePath, remoteIsWindows);
            string cmd = remoteIsWindows
                ? "if exist " + quoted + " (dir /b " + quoted + ") else (echo NOTFOUND)"
                : "test -d " + quoted + " && ls -1A " + quoted + " || echo NOTFOUND";
            var run = _sshService.RunCommand(creds.host, creds.port, creds.user, creds.password, cmd);
            if (!run.Success)
            {
                error = "Could not inspect the SSH destination safely: "
                    + (string.IsNullOrWhiteSpace(run.Error) ? run.Output : run.Error);
                return false;
            }
            var outp = (run.Output ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(outp) || outp.Equals("NOTFOUND", StringComparison.Ordinal))
            {
                return true;
            }
            nonEmpty = true;
            return true;
        }

        private bool TryDetectRemoteIsWindows(
            SshCredentials creds,
            out bool remoteIsWindows,
            out string error)
        {
            remoteIsWindows = false;
            error = string.Empty;
            var windowsProbe = _sshService.RunCommand(
                creds.host,
                creds.port,
                creds.user,
                creds.password,
                "echo %OS%");
            if (!windowsProbe.Success)
            {
                error = "Remote OS probe failed: "
                    + (string.IsNullOrWhiteSpace(windowsProbe.Error)
                        ? windowsProbe.Output
                        : windowsProbe.Error);
                return false;
            }

            if (windowsProbe.Output.IndexOf("Windows_NT", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                remoteIsWindows = true;
                return true;
            }

            var posixProbe = _sshService.RunCommand(
                creds.host,
                creds.port,
                creds.user,
                creds.password,
                "uname -s");
            if (posixProbe.Success && IsKnownPosixOs(posixProbe.Output.Trim()))
            {
                return true;
            }

            error = $"Cannot determine remote OS on '{creds.host}' safely.";
            return false;
        }

        private static bool IsKnownPosixOs(string value)
        {
            return value.StartsWith("Linux", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("Darwin", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("FreeBSD", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("OpenBSD", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("NetBSD", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("SunOS", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("CYGWIN", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("MINGW", StringComparison.OrdinalIgnoreCase);
        }

        private static string JoinRemotePath(
            string root,
            string folder,
            bool remoteIsWindows)
        {
            var separator = remoteIsWindows ? '\\' : '/';
            return (root ?? string.Empty).TrimEnd('/', '\\')
                + separator
                + (folder ?? string.Empty).TrimStart('/', '\\');
        }

        private static bool TryReadLsRemoteSha(
            string output,
            string expectedRef,
            out string sha)
        {
            sha = string.Empty;
            using var reader = new StringReader(output ?? string.Empty);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                var parts = line.Split(
                    new[] { ' ', '\t' },
                    StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2
                    && string.Equals(parts[1], expectedRef, StringComparison.Ordinal)
                    && IsFullObjectId(parts[0]))
                {
                    if (!string.IsNullOrEmpty(sha)) return false;
                    sha = parts[0].ToLowerInvariant();
                }
            }
            return !string.IsNullOrEmpty(sha);
        }

        private static bool IsFullObjectId(string value)
        {
            if (value == null || (value.Length != 40 && value.Length != 64))
            {
                return false;
            }
            return value.All(ch =>
                (ch >= '0' && ch <= '9')
                || (ch >= 'a' && ch <= 'f')
                || (ch >= 'A' && ch <= 'F'));
        }

        /// <summary>
        /// Quotes a single value for embedding in a remote SSH command. The
        /// concrete implementation lives in
        /// Delegates to <see cref="SshCommandQuoter"/> which is the single
        /// authoritative implementation for remote-shell quoting.
        /// </summary>
        private static string ShellQuoteForRemote(string value, bool isWindowsHost)
        {
            return isWindowsHost
                ? SshCommandQuoter.QuoteWindows(value)
                : SshCommandQuoter.QuotePosix(value);
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("F1") + " KB";
            if (bytes < 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024)).ToString("F1") + " MB";
            return (bytes / (1024.0 * 1024 * 1024)).ToString("F2") + " GB";
        }
    }
}
