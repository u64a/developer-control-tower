using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Core.UseCases;
using ControlTower.Desktop.ViewModels;
using ControlTower.Infrastructure.Archive;
using ControlTower.Infrastructure.Cache;

namespace ControlTower.Desktop.Tests;

public sealed class ArchiveSyncDesktopRuntimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExplicitRefresh_ChangingSelectionDiscardsLateResultOrFailure(bool fail) =>
        StaDispatcher.RunAsync(async () =>
        {
            using var release = new ManualResetEventSlim();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var service = CreateControlTowerServiceForReload("first", Path.GetTempPath(), "", _ =>
            {
                started.SetResult();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                if (fail) throw new IOException("offline");
                return new RepoSnapshot { IsAvailable = true, Branch = "late" };
            });
            var vm = new MainViewModel(service);
            vm.Load();
            var first = vm.SelectedProject;
            var second = CreateArchiveProject("second", "", "Pending");
            second.StatusLine = "Second selected";
            SeedProjects(vm, [first, second]);
            vm.SelectedRow = vm.Projects[0];
            var pending = vm.RefreshSelectedAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            vm.SelectedRow = vm.Projects[1];
            release.Set();
            await pending;

            Assert.Same(first, vm.Projects[0].Project);
            Assert.Same(second, vm.SelectedProject);
            Assert.Equal("Second selected", vm.StatusMessage);
        });

    [Fact]
    public Task ExplicitRefresh_NewerResultWinsEvenWhenOlderScanFailsLast() =>
        StaDispatcher.RunAsync(async () =>
        {
            using var release = new ManualResetEventSlim();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var vm = new MainViewModel(CreateControlTowerServiceForReload("repo", Path.GetTempPath(), "", _ =>
            {
                if (!started.TrySetResult()) return new RepoSnapshot { IsAvailable = true, Branch = "fresh" };
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                throw new IOException("late failure");
            }));
            vm.Load();
            var earlier = vm.RefreshSelectedAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await vm.RefreshSelectedAsync();
            var status = vm.StatusMessage;
            release.Set();
            await earlier;
            Assert.Equal("fresh", vm.SelectedProject.Branch);
            Assert.Equal(status, vm.StatusMessage);
        });

    [Theory]
    [InlineData("manual", "manual")]
    [InlineData("seed", "manual")]
    [InlineData("selected", "manual")]
    [InlineData("manual", "seed")]
    [InlineData("manual", "selected")]
    public Task OverlappingScans_NewerDirtyResultSurvivesLateCleanResultAndReload(string first, string second) =>
        StaDispatcher.RunAsync(async () =>
        {
            var root = Directory.CreateTempSubdirectory().FullName;
            using var release = new ManualResetEventSlim();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var service = CreateControlTowerServiceForReload("repo", root, "", _ =>
                {
                    if (!started.TrySetResult())
                        return new RepoSnapshot { IsAvailable = true, IsDirty = true, Branch = "fresh" };
                    if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                    return new RepoSnapshot { IsAvailable = true, Branch = "old" };
                }, new LocalSnapshotStore(Path.Combine(root, "cache")));
                var vm = new MainViewModel(service);
                vm.Load();
                vm.SelectedRow.IsSelected = true;
                Task Scan(string kind) => kind switch
                {
                    "seed" => vm.SeedLocalStatesAsync(),
                    "selected" => vm.RefreshSelectedManyAsync(),
                    "manual" => vm.RefreshSelectedAsync(),
                    _ => throw new ArgumentOutOfRangeException(nameof(kind))
                };

                var pending = Scan(first);
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Scan(second);
                var status = vm.StatusMessage;
                release.Set();
                await pending;

                Assert.Equal(status, vm.StatusMessage);
                Assert.Equal("Dirty", vm.SelectedProject.WorkingTreeStatus);
                Assert.Equal("fresh", Assert.Single(vm.Projects).Project.Branch);
                vm.Load();
                Assert.Equal("Dirty", vm.SelectedProject.WorkingTreeStatus);
                Assert.Equal("fresh", vm.SelectedProject.Branch);
            }
            finally
            {
                release.Set();
                TryDeleteDirectory(root);
            }
        });

    [Fact]
    public Task PortfolioReload_DiscardsPendingScanBeforeItCanPopulateTheCache() =>
        StaDispatcher.RunAsync(async () =>
        {
            var root = Directory.CreateTempSubdirectory().FullName;
            using var release = new ManualResetEventSlim();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var snapshots = new LocalSnapshotStore(Path.Combine(root, "cache"));
                var vm = new MainViewModel(CreateControlTowerServiceForReload("repo", root, "", _ =>
                {
                    started.SetResult();
                    if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                    return new RepoSnapshot { IsAvailable = true, Branch = "stale" };
                }, snapshots));
                vm.Load();
                var pending = vm.SeedLocalStatesAsync();
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await vm.LoadAsync();
                var reloaded = vm.SelectedProject;
                release.Set();
                await pending;

                Assert.Same(reloaded, vm.SelectedProject);
                Assert.Null(snapshots.Load("repo"));
            }
            finally
            {
                release.Set();
                TryDeleteDirectory(root);
            }
        });

    [Fact]
    public Task ExplicitRefresh_RetryKeepsArchiveStatusAndCheckedRowOnDispatcher() =>
        StaDispatcher.RunAsync(async () =>
        {
            var calls = 0;
            var dispatcher = Dispatcher.CurrentDispatcher;
            var vm = new MainViewModel(CreateControlTowerServiceForReload("repo", Path.GetTempPath(), "", _ =>
            {
                Assert.False(dispatcher.CheckAccess());
                if (++calls == 1) throw new IOException("offline");
                return new RepoSnapshot { IsAvailable = true, Branch = "updated" };
            }));
            await vm.RefreshSelectedAsync();
            Assert.Equal("No project selected", vm.StatusMessage);
            vm.Load();
            vm.SelectedRow.IsSelected = true;
            var cached = vm.SelectedProject;
            await vm.RefreshSelectedAsync();
            Assert.Same(cached, vm.SelectedProject);
            Assert.Contains("offline", vm.StatusMessage);

            var updatedOnDispatcher = false;
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(vm.SelectedProject)) updatedOnDispatcher = dispatcher.CheckAccess();
            };
            await vm.RefreshSelectedAsync();
            Assert.True(updatedOnDispatcher);
            Assert.Equal("updated", vm.SelectedProject.Branch);
            Assert.Equal("Pending", vm.SelectedProject.ArchiveStatus);
            Assert.True(vm.SelectedRow.IsSelected);
        });

    [Fact]
    public Task ArchiveBatch_UnreadableStateAndStaleProgressCannotHideLaterResults() =>
        StaDispatcher.RunAsync(async () =>
        {
            var root = Directory.CreateTempSubdirectory("ct-archive-batch-").FullName;
            try
            {
                var projects = new[] { "unreadable", "stale", "complete" }
                    .Select(id => CreateArchiveProject(id, $"https://example.invalid/{id}.git", "Pending")).ToArray();
                var states = new SpyArchiveStateStore { UnreadableId = "unreadable" };
                foreach (var project in projects.Skip(1))
                {
                    var path = Path.Combine(root, project.Id);
                    Directory.CreateDirectory(Path.Combine(path, ".git"));
                    states.States[project.Id] = new ArchiveRepoState
                    {
                        ProjectId = project.Id,
                        ArchivePath = path,
                        UpstreamStatus = project.Id == "stale" ? ArchiveUpstreamStatus.Unavailable : ArchiveUpstreamStatus.Reachable,
                        ReleaseStatus = ArchiveReleaseStatus.NoCurrentRelease
                    };
                }
                var sync = new SpyArchiveSyncService
                {
                    ResultFactory = request => request.ProjectId == "stale"
                        ? new(request.ProjectId, ArchiveSyncStatus.Failed, "current failure", null)
                        : new(request.ProjectId, ArchiveSyncStatus.Succeeded, "ok", null)
                };
                var vm = CreateViewModel(projects, sync, new PassThroughSafetyService(), states,
                    root, ArchiveWorkingSourceInventory.Complete([]));
                await vm.RunArchiveSyncAsync();
                sync.LastProgress!.Report("late progress");
                await Dispatcher.Yield(DispatcherPriority.Background);

                Assert.Equal(3, sync.Requests.Count);
                Assert.Equal(3, states.LoadCalls);
                Assert.Equal(1, vm.LastArchiveSyncOutcome!.SucceededCount);
                Assert.Equal(2, vm.LastArchiveSyncOutcome.FailedCount);
                Assert.Contains("unreadable", projects[0].ArchiveStatusDetail);
                Assert.Equal("current failure", projects[1].ArchiveStatusDetail);
                Assert.Equal("No current release", projects[2].ArchiveStatus);
                Assert.Equal(vm.LastArchiveSyncOutcome.Message, vm.ArchiveSyncStatusText);
                Assert.False(vm.ArchiveSyncActive);
            }
            finally
            {
                TryDeleteDirectory(root);
            }
        });

    [Fact]
    public void ArchiveRows_FilterAndSortPreserveSelectionAndCheckedItems()
    {
        var first = CreateArchiveProject("alpha", "", "Needs sync");
        var second = CreateArchiveProject("beta", "", "Needs sync");
        first.Risk = ProjectRisk.Healthy;
        second.Risk = ProjectRisk.Unavailable;
        var vm = new MainViewModel(null!, null, null, null);
        SeedProjects(vm, [first, second]);
        vm.SelectedRow = vm.Projects[1];
        vm.SelectedSortMode = ProjectSortModes.NeedsAttention;
        Assert.Same(second, vm.SelectedRow.Project);
        Assert.Same(second, vm.Projects[0].Project);
        vm.Projects[1].IsSelected = true;
        vm.ShowAttentionOnly = true;
        Assert.Same(second, Assert.Single(vm.Projects).Project);
        vm.ShowAttentionOnly = false;
        Assert.True(vm.Projects[1].IsSelected);
        vm.SearchText = "no matching project";
        Assert.Empty(vm.Projects);
        Assert.Null(vm.SelectedProject);
    }

    [Theory]
    [InlineData("equal")]
    [InlineData("root-contains-source")]
    [InlineData("root-inside-source")]
    public async Task RunArchiveSyncAsync_ConflictingRoot_BlocksRowsWithoutSyncAndSurfacesModalSignal(string conflictShape)
    {
        var rootBase = Path.Combine(
            Path.GetTempPath(),
            "ct-desktop-archive-blocked-" + Guid.NewGuid().ToString("N"));

        var archiveRoot = Path.Combine(rootBase, "archive-root");
        var sourceRoot = Path.Combine(rootBase, "working-source");

        switch (conflictShape)
        {
            case "equal":
                sourceRoot = archiveRoot;
                break;
            case "root-contains-source":
                sourceRoot = Path.Combine(archiveRoot, "working-source");
                break;
            case "root-inside-source":
                archiveRoot = Path.Combine(sourceRoot, "archive-root");
                break;
            default:
                throw new InvalidOperationException("Unknown conflict shape: " + conflictShape);
        }

        Directory.CreateDirectory(sourceRoot);
        Directory.CreateDirectory(archiveRoot);

        var sourceSentinel = Path.Combine(sourceRoot, "source-sentinel.txt");
        File.WriteAllText(sourceSentinel, "do-not-touch");

        try
        {
            var stateStore = new SpyArchiveStateStore();
            var syncService = new SpyArchiveSyncService();
            var inventory = ArchiveWorkingSourceInventory.Complete(new[]
            {
                new ArchiveWorkingSource("registered-working-source", sourceRoot)
            });

            var projects = new[]
            {
                CreateArchiveProject("archive-main", "https://github.com/org/main.git", "Needs sync"),
                CreateArchiveProject("archive-fork", "https://github.com/fork-owner/fork-repo.git", "Needs sync"),
                new ProjectOverview
                {
                    Id = "non-archive",
                    DisplayName = "Non archive",
                    Group = "Ungrouped",
                    RemoteUrl = "https://github.com/org/non-archive.git",
                    ArchiveStatus = string.Empty
                }
            };

            var viewModel = CreateViewModel(
                projects,
                syncService,
                CreateRealSafetyService(),
                stateStore,
                archiveRoot,
                inventory);
            ArchiveSyncOutcome? completedOutcome = null;
            var completionCount = 0;
            viewModel.ArchiveSyncCompleted += (_, outcome) =>
            {
                completionCount++;
                completedOutcome = outcome;
            };

            using var recorder = new PropertyChangeRecorder(viewModel);

            await viewModel.RunArchiveSyncAsync();

            Assert.Empty(syncService.Requests);
            Assert.Equal(0, stateStore.LoadCalls);
            Assert.Equal(0, stateStore.SaveCalls);
            Assert.False(viewModel.ArchiveSyncActive);
            Assert.Equal(0, viewModel.ArchiveSyncProgressPercent);
            Assert.False(recorder.HasBooleanValue(nameof(MainViewModel.ArchiveSyncActive), true));
            Assert.True(recorder.HasProperty(nameof(MainViewModel.LastArchiveSyncOutcome)));
            Assert.True(recorder.HasProperty(nameof(MainViewModel.ArchiveSyncBlockedMessage)));
            Assert.Contains("Archive sync blocked:", viewModel.ArchiveSyncStatusText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("conflicts with registered working source", viewModel.ArchiveSyncStatusText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Move source/update registered path or choose a separate archive root.", viewModel.ArchiveSyncStatusText, StringComparison.Ordinal);
            Assert.Equal(viewModel.ArchiveSyncStatusText, viewModel.ArchiveSyncBlockedMessage);
            Assert.NotNull(viewModel.LastArchiveSyncOutcome);
            Assert.Equal(ArchiveSyncOutcomeKind.Blocked, viewModel.LastArchiveSyncOutcome!.Kind);
            Assert.Equal(1, completionCount);
            Assert.NotNull(completedOutcome);
            Assert.Equal(ArchiveSyncOutcomeKind.Blocked, completedOutcome!.Kind);
            Assert.Equal(viewModel.ArchiveSyncStatusText, completedOutcome.Message);
            Assert.Equal(2, completedOutcome.BlockedProjectIds.Count);
            Assert.Contains("archive-main", completedOutcome.BlockedProjectIds);
            Assert.Contains("archive-fork", completedOutcome.BlockedProjectIds);

            var archiveRows = viewModel.Projects
                .Where(row => ArchiveGroup.Matches(row.Project.Group))
                .ToList();
            Assert.NotEmpty(archiveRows);
            Assert.All(archiveRows, row =>
            {
                Assert.Equal("Blocked", row.Project.ArchiveStatus);
                Assert.Equal(viewModel.ArchiveSyncStatusText, row.Project.ArchiveStatusDetail);
            });
            Assert.DoesNotContain(viewModel.Projects, row => !ArchiveGroup.Matches(row.Project.Group) && row.Project.ArchiveStatus == "Blocked");

            Assert.Equal("do-not-touch", File.ReadAllText(sourceSentinel));
            Assert.False(Directory.Exists(Path.Combine(Path.GetFullPath(archiveRoot), "archive-main")));
            Assert.False(Directory.Exists(Path.Combine(Path.GetFullPath(archiveRoot), "archive-fork")));
        }
        finally
        {
            TryDeleteDirectory(rootBase);
        }
    }

    [Fact]
    public async Task RunArchiveSyncAsync_RootChange_ClearsStaleBlockedState_AndSyncsForkAndNonFork()
    {
        var rootBase = Path.Combine(
            Path.GetTempPath(),
            "ct-desktop-archive-root-change-" + Guid.NewGuid().ToString("N"));
        var sourceRoot = Path.Combine(rootBase, "working-source");
        var safeArchiveRoot = Path.Combine(rootBase, "archive-root-safe");

        Directory.CreateDirectory(sourceRoot);
        Directory.CreateDirectory(safeArchiveRoot);
        Directory.CreateDirectory(Path.Combine(safeArchiveRoot, "archive-main", ".git"));
        Directory.CreateDirectory(Path.Combine(safeArchiveRoot, "archive-fork", ".git"));

        var sourceSentinel = Path.Combine(sourceRoot, "source-sentinel.txt");
        File.WriteAllText(sourceSentinel, "do-not-touch");

        try
        {
            var stateStore = new SpyArchiveStateStore();
            stateStore.States["archive-main"] = new ArchiveRepoState
            {
                ProjectId = "archive-main",
                ArchivePath = Path.Combine(Path.GetFullPath(safeArchiveRoot), "archive-main"),
                UpstreamStatus = ArchiveUpstreamStatus.Reachable,
                ReleaseStatus = ArchiveReleaseStatus.NoCurrentRelease,
                LastSyncedUtc = DateTime.UtcNow
            };
            stateStore.States["archive-fork"] = new ArchiveRepoState
            {
                ProjectId = "archive-fork",
                ArchivePath = Path.Combine(Path.GetFullPath(safeArchiveRoot), "archive-fork"),
                UpstreamStatus = ArchiveUpstreamStatus.Unavailable,
                LastError = "repository not found"
            };

            var projects = new[]
            {
                CreateArchiveProject("archive-main", "https://github.com/org/main.git", "Needs sync"),
                CreateArchiveProject("archive-fork", "https://github.com/fork-owner/fork-repo.git", "Needs sync")
            };

            var syncService = new SpyArchiveSyncService
            {
                ResultFactory = request =>
                    request.ProjectId == "archive-fork"
                        ? new ArchiveSyncResult(request.ProjectId, ArchiveSyncStatus.UpstreamUnavailable, "fork upstream gone", "sha-fork")
                        : new ArchiveSyncResult(request.ProjectId, ArchiveSyncStatus.Succeeded, "synced", "sha-main")
            };

            var inventory = ArchiveWorkingSourceInventory.Complete(new[]
            {
                new ArchiveWorkingSource("registered-working-source", sourceRoot)
            });

            var viewModel = CreateViewModel(
                projects,
                syncService,
                CreateRealSafetyService(),
                stateStore,
                sourceRoot,
                inventory);
            var outcomes = new List<ArchiveSyncOutcome>();
            viewModel.ArchiveSyncCompleted += (_, outcome) => outcomes.Add(outcome);

            await viewModel.RunArchiveSyncAsync();
            Assert.Contains("Archive sync blocked:", viewModel.ArchiveSyncStatusText, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(viewModel.LastArchiveSyncOutcome);
            Assert.Equal(ArchiveSyncOutcomeKind.Blocked, viewModel.LastArchiveSyncOutcome!.Kind);
            var blockedOutcome = Assert.Single(outcomes);
            Assert.Equal(ArchiveSyncOutcomeKind.Blocked, blockedOutcome.Kind);
            Assert.NotNull(viewModel.ArchiveSyncBlockedMessage);
            Assert.All(
                viewModel.Projects.Where(row => ArchiveGroup.Matches(row.Project.Group)),
                row => Assert.Equal("Blocked", row.Project.ArchiveStatus));

            var rowSignals = new List<(string RowId, string PropertyName)>();
            foreach (var row in viewModel.Projects.Where(row => ArchiveGroup.Matches(row.Project.Group)))
            {
                row.PropertyChanged += (_, args) =>
                    rowSignals.Add((row.Id, args.PropertyName ?? string.Empty));
            }

            viewModel.ArchiveStorageRootPath = safeArchiveRoot;
            await viewModel.RunArchiveSyncAsync();

            Assert.Equal(2, syncService.Requests.Count);
            Assert.Contains(syncService.Requests, request => request.ProjectId == "archive-main");
            Assert.Contains(syncService.Requests, request => request.ProjectId == "archive-fork");
            Assert.All(syncService.Requests, request =>
            {
                Assert.Equal(Path.GetFullPath(safeArchiveRoot), Path.GetFullPath(request.ArchiveStorageRoot));
                Assert.Same(inventory, request.WorkingSourceInventory);
            });

            var mainRow = viewModel.Projects.Single(row => row.Id == "archive-main");
            var forkRow = viewModel.Projects.Single(row => row.Id == "archive-fork");
            Assert.Contains("release", mainRow.Project.ArchiveStatus, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("Upstream unavailable", forkRow.Project.ArchiveStatus);
            Assert.DoesNotContain("Archive sync blocked:", viewModel.ArchiveSyncStatusText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("no current release", mainRow.Project.ArchiveStatusDetail, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("upstream remote could not be reached", forkRow.Project.ArchiveStatusDetail, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(rowSignals, signal => signal.RowId == "archive-main" && signal.PropertyName == "Project");
            Assert.Contains(rowSignals, signal => signal.RowId == "archive-fork" && signal.PropertyName == "Project");
            Assert.NotNull(viewModel.LastArchiveSyncOutcome);
            Assert.Equal(ArchiveSyncOutcomeKind.Completed, viewModel.LastArchiveSyncOutcome!.Kind);
            Assert.Equal(1, viewModel.LastArchiveSyncOutcome.SucceededCount);
            Assert.Equal(1, viewModel.LastArchiveSyncOutcome.FailedCount);
            Assert.Equal("archive-fork", Assert.Single(viewModel.LastArchiveSyncOutcome.Failures).ProjectId);
            Assert.Equal(2, outcomes.Count);
            Assert.Equal(ArchiveSyncOutcomeKind.Completed, outcomes[1].Kind);
            Assert.Equal(1, outcomes[1].SucceededCount);
            Assert.Equal(1, outcomes[1].FailedCount);
            Assert.Null(viewModel.ArchiveSyncBlockedMessage);

            Assert.Equal("do-not-touch", File.ReadAllText(sourceSentinel));
        }
        finally
        {
            TryDeleteDirectory(rootBase);
        }
    }

    [Fact]
    public async Task RunArchiveSyncAsync_FailedResultReason_RemainsVisibleToUi()
    {
        var rootBase = Path.Combine(
            Path.GetTempPath(),
            "ct-desktop-archive-failed-result-" + Guid.NewGuid().ToString("N"));
        var archiveRoot = Path.Combine(rootBase, "archive-root");
        var sourceRoot = Path.Combine(rootBase, "working-source");

        Directory.CreateDirectory(archiveRoot);
        Directory.CreateDirectory(sourceRoot);

        try
        {
            const string failureReason = "simulated archive failure reason";
            var syncService = new SpyArchiveSyncService
            {
                ResultFactory = request =>
                    new ArchiveSyncResult(request.ProjectId, ArchiveSyncStatus.Failed, failureReason, null)
            };
            var viewModel = CreateViewModel(
                new[]
                {
                    CreateArchiveProject("archive-main", "https://github.com/org/main.git", "Needs sync")
                },
                syncService,
                new PassThroughSafetyService(),
                new SpyArchiveStateStore(),
                archiveRoot,
                ArchiveWorkingSourceInventory.Complete(new[]
                {
                    new ArchiveWorkingSource("registered-working-source", sourceRoot)
                }));
            ArchiveSyncOutcome? completedOutcome = null;
            viewModel.ArchiveSyncCompleted += (_, outcome) => completedOutcome = outcome;

            await viewModel.RunArchiveSyncAsync();

            Assert.Single(syncService.Requests);
            Assert.NotNull(completedOutcome);
            Assert.NotNull(viewModel.LastArchiveSyncOutcome);
            Assert.Equal(ArchiveSyncOutcomeKind.Completed, completedOutcome!.Kind);
            Assert.Equal(ArchiveSyncOutcomeKind.Completed, viewModel.LastArchiveSyncOutcome!.Kind);
            Assert.Equal(0, completedOutcome.SucceededCount);
            Assert.Equal(1, completedOutcome.FailedCount);
            var failure = Assert.Single(completedOutcome.Failures);
            Assert.Equal("archive-main", failure.ProjectId);
            Assert.Equal(failureReason, failure.Reason);
            Assert.Contains(failureReason, completedOutcome.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(failureReason, viewModel.ArchiveSyncStatusText, StringComparison.OrdinalIgnoreCase);
            Assert.Null(viewModel.ArchiveSyncBlockedMessage);
            Assert.False(viewModel.ArchiveSyncActive);
        }
        finally
        {
            TryDeleteDirectory(rootBase);
        }
    }

    [Fact]
    public async Task RunArchiveSyncAsync_ServiceException_RemainsVisibleToUi()
    {
        var rootBase = Path.Combine(
            Path.GetTempPath(),
            "ct-desktop-archive-failed-exception-" + Guid.NewGuid().ToString("N"));
        var archiveRoot = Path.Combine(rootBase, "archive-root");
        var sourceRoot = Path.Combine(rootBase, "working-source");

        Directory.CreateDirectory(archiveRoot);
        Directory.CreateDirectory(sourceRoot);

        try
        {
            const string exceptionDetail = "simulated archive sync exception detail";
            var syncService = new SpyArchiveSyncService
            {
                ExceptionFactory = _ => new InvalidOperationException(exceptionDetail)
            };

            var viewModel = CreateViewModel(
                new[]
                {
                    CreateArchiveProject("archive-main", "https://github.com/org/main.git", "Needs sync")
                },
                syncService,
                new PassThroughSafetyService(),
                new SpyArchiveStateStore(),
                archiveRoot,
                ArchiveWorkingSourceInventory.Complete(new[]
                {
                    new ArchiveWorkingSource("registered-working-source", sourceRoot)
                }));
            ArchiveSyncOutcome? completedOutcome = null;
            viewModel.ArchiveSyncCompleted += (_, outcome) => completedOutcome = outcome;

            await viewModel.RunArchiveSyncAsync();

            Assert.Single(syncService.Requests);
            Assert.NotNull(completedOutcome);
            Assert.NotNull(viewModel.LastArchiveSyncOutcome);
            Assert.Equal(ArchiveSyncOutcomeKind.Completed, completedOutcome!.Kind);
            Assert.Equal(ArchiveSyncOutcomeKind.Completed, viewModel.LastArchiveSyncOutcome!.Kind);
            Assert.Equal(0, completedOutcome.SucceededCount);
            Assert.Equal(1, completedOutcome.FailedCount);
            var failure = Assert.Single(completedOutcome.Failures);
            Assert.Equal("archive-main", failure.ProjectId);
            Assert.Equal(exceptionDetail, failure.Reason);
            Assert.Contains(exceptionDetail, completedOutcome.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(exceptionDetail, viewModel.ArchiveSyncStatusText, StringComparison.OrdinalIgnoreCase);
            Assert.Null(viewModel.ArchiveSyncBlockedMessage);
            Assert.False(viewModel.ArchiveSyncActive);
        }
        finally
        {
            TryDeleteDirectory(rootBase);
        }
    }

    [Fact]
    public async Task RunArchiveSyncAsync_FailedResultWithoutStateSave_ShowsErrorRowAndActionableReason()
    {
        var rootBase = Path.Combine(
            Path.GetTempPath(),
            "ct-desktop-archive-failed-row-result-" + Guid.NewGuid().ToString("N"));
        var archiveRoot = Path.Combine(rootBase, "archive-root");
        var sourceRoot = Path.Combine(rootBase, "working-source");

        Directory.CreateDirectory(archiveRoot);
        Directory.CreateDirectory(sourceRoot);

        try
        {
            const string failureReason = "cannot reach upstream for fetch";
            var stateStore = new SpyArchiveStateStore();
            var syncService = new SpyArchiveSyncService
            {
                ResultFactory = request =>
                    new ArchiveSyncResult(request.ProjectId, ArchiveSyncStatus.Failed, failureReason, null)
            };

            var viewModel = CreateViewModel(
                new[]
                {
                    CreateArchiveProject("archive-main", "https://github.com/org/main.git", "Needs sync")
                },
                syncService,
                new PassThroughSafetyService(),
                stateStore,
                archiveRoot,
                ArchiveWorkingSourceInventory.Complete(new[]
                {
                    new ArchiveWorkingSource("registered-working-source", sourceRoot)
                }));

            await viewModel.RunArchiveSyncAsync();

            Assert.Single(syncService.Requests);
            Assert.Equal(0, stateStore.SaveCalls);
            Assert.NotNull(viewModel.LastArchiveSyncOutcome);
            Assert.Equal(ArchiveSyncOutcomeKind.Completed, viewModel.LastArchiveSyncOutcome!.Kind);
            Assert.Equal(1, viewModel.LastArchiveSyncOutcome.FailedCount);
            Assert.Contains(failureReason, viewModel.LastArchiveSyncOutcome.Message, StringComparison.OrdinalIgnoreCase);
            var failure = Assert.Single(viewModel.LastArchiveSyncOutcome.Failures);
            Assert.Equal(failureReason, failure.Reason);

            var archiveRow = Assert.Single(viewModel.Projects, row => row.Id == "archive-main");
            Assert.Equal(
                "Error",
                archiveRow.Project.ArchiveStatus);
            Assert.Contains(
                failureReason,
                archiveRow.Project.ArchiveStatusDetail,
                StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDirectory(rootBase);
        }
    }

    [Fact]
    public async Task RunArchiveSyncAsync_ExceptionWithoutStateSave_ShowsErrorRowAndActionableReason()
    {
        var rootBase = Path.Combine(
            Path.GetTempPath(),
            "ct-desktop-archive-failed-row-exception-" + Guid.NewGuid().ToString("N"));
        var archiveRoot = Path.Combine(rootBase, "archive-root");
        var sourceRoot = Path.Combine(rootBase, "working-source");

        Directory.CreateDirectory(archiveRoot);
        Directory.CreateDirectory(sourceRoot);

        try
        {
            const string failureReason = "fatal simulated failure during sync";
            var stateStore = new SpyArchiveStateStore();
            var syncService = new SpyArchiveSyncService
            {
                ExceptionFactory = _ => new InvalidOperationException(failureReason)
            };

            var viewModel = CreateViewModel(
                new[]
                {
                    CreateArchiveProject("archive-main", "https://github.com/org/main.git", "Needs sync")
                },
                syncService,
                new PassThroughSafetyService(),
                stateStore,
                archiveRoot,
                ArchiveWorkingSourceInventory.Complete(new[]
                {
                    new ArchiveWorkingSource("registered-working-source", sourceRoot)
                }));

            await viewModel.RunArchiveSyncAsync();

            Assert.Single(syncService.Requests);
            Assert.Equal(0, stateStore.SaveCalls);
            Assert.NotNull(viewModel.LastArchiveSyncOutcome);
            Assert.Equal(ArchiveSyncOutcomeKind.Completed, viewModel.LastArchiveSyncOutcome!.Kind);
            Assert.Equal(1, viewModel.LastArchiveSyncOutcome.FailedCount);
            Assert.Contains(failureReason, viewModel.LastArchiveSyncOutcome.Message, StringComparison.OrdinalIgnoreCase);
            var failure = Assert.Single(viewModel.LastArchiveSyncOutcome.Failures);
            Assert.Equal(failureReason, failure.Reason);

            var archiveRow = Assert.Single(viewModel.Projects, row => row.Id == "archive-main");
            Assert.Equal(
                "Error",
                archiveRow.Project.ArchiveStatus);
            Assert.Contains(
                failureReason,
                archiveRow.Project.ArchiveStatusDetail,
                StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDirectory(rootBase);
        }
    }

    [Fact]
    public async Task LoadAsync_SameViewModelRootChange_ClearsBlockedRowAndBlockedSignals()
    {
        var rootBase = Path.Combine(
            Path.GetTempPath(),
            "ct-desktop-archive-reload-clear-" + Guid.NewGuid().ToString("N"));
        var sourceRoot = Path.Combine(rootBase, "working-source");
        var conflictingArchiveRoot = Path.Combine(sourceRoot, "archive-root");
        var safeArchiveRoot = Path.Combine(rootBase, "archive-root-safe");

        Directory.CreateDirectory(sourceRoot);
        Directory.CreateDirectory(conflictingArchiveRoot);
        Directory.CreateDirectory(safeArchiveRoot);

        try
        {
            var service = CreateControlTowerServiceForReload(
                "archive-main",
                sourceRoot,
                "https://github.com/org/main.git");
            var stateStore = new SpyArchiveStateStore();
            var viewModel = new MainViewModel(service, null, null, null)
            {
                ArchiveSyncService = new SpyArchiveSyncService
                {
                    ResultFactory = request =>
                        new ArchiveSyncResult(request.ProjectId, ArchiveSyncStatus.Succeeded, "ok", "sha-main")
                },
                ArchiveSyncSafetyService = CreateRealSafetyService(),
                ArchiveStateStore = stateStore,
                ArchiveStorageRootPath = conflictingArchiveRoot,
                ArchiveWorkingSourceInventoryProvider = () =>
                    ArchiveWorkingSourceInventory.Complete(new[]
                    {
                        new ArchiveWorkingSource("registered-working-source", sourceRoot)
                    })
            };

            await viewModel.LoadAsync();
            await viewModel.RunArchiveSyncAsync();

            var blockedRow = Assert.Single(viewModel.Projects, row => row.Id == "archive-main");
            Assert.Equal("Blocked", blockedRow.Project.ArchiveStatus);
            Assert.NotNull(viewModel.ArchiveSyncBlockedMessage);
            Assert.NotNull(viewModel.LastArchiveSyncOutcome);
            Assert.Equal(ArchiveSyncOutcomeKind.Blocked, viewModel.LastArchiveSyncOutcome!.Kind);

            stateStore.States["archive-main"] = new ArchiveRepoState
            {
                ProjectId = "archive-main",
                ArchivePath = Path.Combine(Path.GetFullPath(safeArchiveRoot), "archive-main"),
                UpstreamStatus = ArchiveUpstreamStatus.Reachable,
                LastSyncedUtc = DateTime.UtcNow
            };

            viewModel.ArchiveStorageRootPath = safeArchiveRoot;
            await viewModel.LoadAsync();

            var reloadedRow = Assert.Single(viewModel.Projects, row => row.Id == "archive-main");
            Assert.NotEqual("Blocked", reloadedRow.Project.ArchiveStatus);
            Assert.DoesNotContain(
                "Archive sync blocked:",
                reloadedRow.Project.ArchiveStatusDetail ?? string.Empty,
                StringComparison.OrdinalIgnoreCase);

            Assert.True(
                string.IsNullOrWhiteSpace(viewModel.ArchiveSyncBlockedMessage),
                "Reload should clear stale blocked modal signal on the same MainViewModel instance.");
            Assert.True(
                viewModel.LastArchiveSyncOutcome == null || viewModel.LastArchiveSyncOutcome.Kind != ArchiveSyncOutcomeKind.Blocked,
                "Reload should not leave LastArchiveSyncOutcome stuck on Blocked after root correction.");
            Assert.DoesNotContain(
                "Archive sync blocked:",
                viewModel.ArchiveSyncStatusText ?? string.Empty,
                StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDirectory(rootBase);
        }
    }

    [Fact]
    public async Task ProjectRow_SameReferenceOverviewMutation_RaisesBindingVisibleChange()
    {
        await StaDispatcher.RunAsync(async () =>
        {
            var overview = CreateArchiveProject(
                "archive-main",
                "https://github.com/org/main.git",
                "Needs sync");
            var row = new ProjectRow(overview, false, _ => { });
            var rowSignals = new List<string>();
            row.PropertyChanged += (_, args) => rowSignals.Add(args.PropertyName ?? string.Empty);

            var archiveStatusText = new TextBlock { DataContext = row };
            archiveStatusText.SetBinding(TextBlock.TextProperty, new Binding("Project.ArchiveStatus"));
            var archiveStatusDetailText = new TextBlock { DataContext = row };
            archiveStatusDetailText.SetBinding(TextBlock.TextProperty, new Binding("Project.ArchiveStatusDetail"));
            await Dispatcher.Yield(DispatcherPriority.Background);

            Assert.Equal("Needs sync", archiveStatusText.Text);
            Assert.Equal(string.Empty, archiveStatusDetailText.Text);

            overview.ArchiveStatus = "Blocked";
            overview.ArchiveStatusDetail = "Archive sync blocked: root conflicts with source.";
            row.Project = overview;
            await Dispatcher.Yield(DispatcherPriority.Background);

            Assert.Contains("Project", rowSignals);
            Assert.Equal("Blocked", archiveStatusText.Text);
            Assert.Equal("Archive sync blocked: root conflicts with source.", archiveStatusDetailText.Text);
        });
    }

    [Theory]
    [InlineData("source-missing")]
    [InlineData("release-missing")]
    [InlineData("asset-missing")]
    [InlineData("captured")]
    [InlineData("unverifiable")]
    [InlineData("no-release")]
    [InlineData("legacy-unknown")]
    [InlineData("incomplete")]
    [InlineData("source-failed")]
    [InlineData("unsupported")]
    public async Task LoadAsync_ArchiveStatus_DistinguishesSourceAndCurrentReleaseAvailability(string scenario)
    {
        var root = Path.Combine(Path.GetTempPath(), "ct-archive-release-status-" + Guid.NewGuid().ToString("N"));
        var archiveRoot = Path.Combine(root, "archive");
        var sourceRoot = Path.Combine(root, "working-source");
        const string projectId = "archive-main";
        var archivePath = Path.Combine(archiveRoot, projectId);
        var releasePath = Path.Combine(archivePath, "releases", "v0.2.1");
        Directory.CreateDirectory(sourceRoot);
        try
        {
            var state = new ArchiveRepoState
            {
                ProjectId = projectId,
                ArchivePath = archivePath,
                LastSyncedUtc = DateTime.UtcNow,
                UpstreamStatus = ArchiveUpstreamStatus.Reachable,
                ReleaseStatus = ArchiveReleaseStatus.Captured,
                LastReleaseTag = "v0.2.1",
                LastReleaseDirectoryName = "v0.2.1",
                LastReleaseCapturedUtc = DateTime.UtcNow,
                LastReleaseIntegrity = scenario == "unverifiable"
                    ? ArchiveReleaseIntegrity.Unverifiable
                    : ArchiveReleaseIntegrity.Verified
            };
            state.LastReleaseAssetNames.Add("Windows.zip");
            state.LastReleaseAssetNames.Add("Android.apk");
            if (scenario != "source-missing")
            {
                Directory.CreateDirectory(Path.Combine(archivePath, ".git"));
            }

            if (scenario != "release-missing")
            {
                Directory.CreateDirectory(releasePath);
                File.WriteAllText(Path.Combine(releasePath, "Windows.zip"), "Windows fixture");
                if (scenario != "asset-missing")
                {
                    File.WriteAllText(Path.Combine(releasePath, "Android.apk"), "Android fixture");
                }
            }

            state.ReleaseStatus = scenario switch
            {
                "no-release" => ArchiveReleaseStatus.NoCurrentRelease,
                "legacy-unknown" => ArchiveReleaseStatus.NotChecked,
                "incomplete" => ArchiveReleaseStatus.Incomplete,
                "source-failed" => ArchiveReleaseStatus.Incomplete,
                "unsupported" => ArchiveReleaseStatus.Unsupported,
                _ => ArchiveReleaseStatus.Captured
            };
            state.LastReleaseError = scenario is "incomplete" or "source-failed" ? "Release asset download failed: HTTP 503."
                : scenario == "unsupported" ? "Unsupported release API." : string.Empty;
            if (scenario == "source-failed")
            {
                state.LastError = "Git fetch failed: permission denied on the current attempt.";
            }
            var stateStore = new SpyArchiveStateStore();
            stateStore.States[projectId] = state;
            var viewModel = new MainViewModel(
                CreateControlTowerServiceForReload(projectId, sourceRoot, "https://forge.example.test/org/repo.git"),
                null, null, null)
            {
                ArchiveStateStore = stateStore,
                ArchiveStorageRootPath = archiveRoot
            };

            await viewModel.LoadAsync();

            var row = Assert.Single(viewModel.Projects, row => row.Id == projectId);
            Assert.NotEqual("Synced", row.Project.ArchiveStatus);
            switch (scenario)
            {
                case "source-missing":
                    Assert.Contains("source clone is missing", row.Project.ArchiveStatusDetail, StringComparison.OrdinalIgnoreCase);
                    break;
                case "release-missing":
                case "asset-missing":
                    Assert.Contains("missing", row.Project.ArchiveStatus, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("missing locally", row.Project.ArchiveStatusDetail, StringComparison.OrdinalIgnoreCase);
                    break;
                case "captured":
                case "unverifiable":
                    Assert.Contains("archived", row.Project.ArchiveStatus, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("release captured", row.Project.ArchiveStatusDetail, StringComparison.OrdinalIgnoreCase);
                    if (scenario == "unverifiable")
                    {
                        Assert.Contains("checksum", row.Project.ArchiveStatusDetail, StringComparison.OrdinalIgnoreCase);
                    }
                    break;
                case "no-release":
                    Assert.Contains("no current release", row.Project.ArchiveStatusDetail, StringComparison.OrdinalIgnoreCase);
                    break;
                case "legacy-unknown":
                    Assert.Contains("not been checked", row.Project.ArchiveStatusDetail, StringComparison.OrdinalIgnoreCase);
                    break;
                case "incomplete":
                    Assert.Contains("incomplete", row.Project.ArchiveStatus, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("503", row.Project.ArchiveStatusDetail);
                    break;
                case "source-failed":
                    Assert.Contains("Git fetch failed", row.Project.ArchiveStatusDetail, StringComparison.Ordinal);
                    Assert.DoesNotContain("release incomplete", row.Project.ArchiveStatus, StringComparison.OrdinalIgnoreCase);
                    break;
                case "unsupported":
                    Assert.Contains("unsupported", row.Project.ArchiveStatus, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("Unsupported release API", row.Project.ArchiveStatusDetail);
                    break;
            }
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task LoadAsync_ArchiveStatusDetail_AppendsPersistedSourceSelectionNote_ForCurrentArchiveRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "ct-archive-source-note-" + Guid.NewGuid().ToString("N"));
        var archiveRoot = Path.Combine(root, "archive");
        var sourceRoot = Path.Combine(root, "working-source");
        const string projectId = "archive-main";
        var archivePath = Path.Combine(archiveRoot, projectId);
        var note = "Original upstream is unavailable; using the reachable configured fork source instead.";
        Directory.CreateDirectory(Path.Combine(archivePath, ".git"));
        Directory.CreateDirectory(sourceRoot);

        try
        {
            var stateStore = new SpyArchiveStateStore();
            stateStore.States[projectId] = new ArchiveRepoState
            {
                ProjectId = projectId,
                ArchivePath = archivePath,
                LastSyncedUtc = DateTime.UtcNow,
                UpstreamStatus = ArchiveUpstreamStatus.Reachable,
                ReleaseStatus = ArchiveReleaseStatus.NoCurrentRelease,
                SourceSelectionNote = note
            };

            var viewModel = new MainViewModel(
                CreateControlTowerServiceForReload(projectId, sourceRoot, "https://github.com/fork-owner/fork-repo.git"),
                null, null, null)
            {
                ArchiveStateStore = stateStore,
                ArchiveStorageRootPath = archiveRoot
            };

            await viewModel.LoadAsync();

            var row = Assert.Single(viewModel.Projects, row => row.Id == projectId);
            Assert.Contains("no current release", row.Project.ArchiveStatusDetail, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(note, row.Project.ArchiveStatusDetail, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task RunArchiveSyncAsync_FailureAfterEarlierReleaseProblem_ShowsCurrentStageAndReason(
        bool sourceFailed,
        bool errorPersisted)
    {
        var root = Path.Combine(Path.GetTempPath(), "ct-archive-release-failure-" + Guid.NewGuid().ToString("N"));
        var archiveRoot = Path.Combine(root, "archive");
        var archivePath = Path.Combine(archiveRoot, "archive-main");
        Directory.CreateDirectory(Path.Combine(archivePath, ".git"));
        try
        {
            const string releaseReason = "Release asset download failed: HTTP 503.";
            var reason = sourceFailed ? "Git fetch failed: permission denied on the current attempt." : releaseReason;
            var stateStore = new SpyArchiveStateStore();
            stateStore.States["archive-main"] = new ArchiveRepoState
            {
                ProjectId = "archive-main",
                ArchivePath = archivePath,
                LastSyncedUtc = DateTime.UtcNow,
                UpstreamStatus = ArchiveUpstreamStatus.Reachable,
                ReleaseStatus = ArchiveReleaseStatus.Incomplete,
                LastError = errorPersisted ? reason : releaseReason,
                LastReleaseError = releaseReason
            };
            var sync = new SpyArchiveSyncService
            {
                ResultFactory = request => new ArchiveSyncResult(request.ProjectId, ArchiveSyncStatus.Failed, reason, "sha")
            };
            var viewModel = CreateViewModel(
                new[] { CreateArchiveProject("archive-main", "https://forge.example.test/org/repo.git", "Pending") },
                sync,
                new PassThroughSafetyService(),
                stateStore,
                archiveRoot,
                ArchiveWorkingSourceInventory.Complete(Array.Empty<ArchiveWorkingSource>()));

            await viewModel.RunArchiveSyncAsync();

            var row = Assert.Single(viewModel.Projects);
            Assert.Contains(reason, row.Project.ArchiveStatusDetail, StringComparison.Ordinal);
            if (sourceFailed)
            {
                Assert.DoesNotContain("release incomplete", row.Project.ArchiveStatus, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                Assert.Contains("incomplete", row.Project.ArchiveStatus, StringComparison.OrdinalIgnoreCase);
            }
            Assert.Equal(0, viewModel.LastArchiveSyncOutcome!.SucceededCount);
            Assert.Equal(1, viewModel.LastArchiveSyncOutcome.FailedCount);
            Assert.DoesNotContain("up to date", viewModel.ArchiveSyncStatusText, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    private static MainViewModel CreateViewModel(
        IReadOnlyList<ProjectOverview> projects,
        IArchiveSyncService syncService,
        IArchiveSyncSafetyService safetyService,
        SpyArchiveStateStore stateStore,
        string archiveRoot,
        ArchiveWorkingSourceInventory inventory)
    {
        var viewModel = new MainViewModel(
            service: null!,
            shellLauncher: null,
            updateService: null,
            updateOptions: null)
        {
            ArchiveSyncService = syncService,
            ArchiveSyncSafetyService = safetyService,
            ArchiveStateStore = stateStore,
            ArchiveStorageRootPath = archiveRoot,
            ArchiveWorkingSourceInventoryProvider = () => inventory
        };

        SeedProjects(viewModel, projects);
        return viewModel;
    }

    private static ProjectOverview CreateArchiveProject(string id, string remoteUrl, string archiveStatus)
    {
        return new ProjectOverview
        {
            Id = id,
            DisplayName = id,
            Group = ArchiveGroup.Name,
            RemoteUrl = remoteUrl,
            ArchiveStatus = archiveStatus
        };
    }

    private static ControlTowerService CreateControlTowerServiceForReload(
        string projectId,
        string localPath,
        string remoteUrl,
        Func<string, RepoSnapshot>? scan = null,
        ISnapshotStore? snapshots = null)
    {
        var projectRoot = Path.Combine(localPath, projectId);
        var portfolio = new FakePortfolioProvider();
        portfolio.Index.Projects.Add(new ProjectRef
        {
            Id = projectId,
            Path = projectRoot
        });

        var definition = new ProjectDefinition
        {
            Id = projectId,
            DisplayName = projectId,
            ProjectRootPath = projectRoot,
            Group = ArchiveGroup.Name
        };
        definition.Locations.LocalPath = localPath;
        definition.Locations.RemoteUrl = remoteUrl;
        definition.Launch.GitHub = remoteUrl;

        var projectProvider = new FakeProjectProvider();
        projectProvider.Map[projectRoot] = new ProjectLoadResult
        {
            Project = definition
        };

        return new ControlTowerService(
            portfolio,
            projectProvider,
            new FakeProductMapProvider(),
            new FakePlanningBoardProvider(),
            new FakeRepoScanner(scan),
            snapshots ?? new FakeSnapshotStore(),
            new FakeLaunchService(),
            new FakeRegistrationService());
    }

    private static void SeedProjects(MainViewModel viewModel, IReadOnlyList<ProjectOverview> projects)
    {
        var allProjectsField = typeof(MainViewModel).GetField(
            "_allProjects",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (allProjectsField?.GetValue(viewModel) is not IList<ProjectOverview> allProjects)
        {
            throw new InvalidOperationException("Could not access MainViewModel._allProjects.");
        }

        allProjects.Clear();
        foreach (var project in projects)
        {
            allProjects.Add(project);
        }

        viewModel.Projects.Clear();
        foreach (var project in projects)
        {
            viewModel.Projects.Add(new ProjectRow(project, false, _ => { }));
        }
    }

    private static IArchiveSyncSafetyService CreateRealSafetyService()
    {
        return new ArchiveSyncService(
            new NoOpGitProcessAdapter(),
            new NoOpCloneService(),
            new NoOpArchiveStateStore(),
            new NoOpArchiveReleaseClient());
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class FakePortfolioProvider : IPortfolioProvider
    {
        public PortfolioIndex Index { get; } = new();

        public PortfolioIndex LoadPortfolio() => Index;

        public void SavePortfolio(PortfolioIndex portfolio)
        {
            Index.Projects.Clear();
            foreach (var project in portfolio.Projects)
            {
                Index.Projects.Add(project);
            }
        }
    }

    private sealed class FakeProjectProvider : IProjectProvider
    {
        public Dictionary<string, ProjectLoadResult> Map { get; } = new(StringComparer.OrdinalIgnoreCase);

        public ProjectLoadResult LoadProject(string projectRootPath)
        {
            if (Map.TryGetValue(projectRootPath, out var result))
            {
                return result;
            }

            return new ProjectLoadResult
            {
                Project = new ProjectDefinition
                {
                    Id = "fallback",
                    DisplayName = "fallback",
                    ProjectRootPath = projectRootPath ?? string.Empty
                }
            };
        }
    }

    private sealed class FakeProductMapProvider : IProductMapProvider
    {
        public ProductMapLoadResult LoadProductMap(string projectRootPath, string sourceRef) => new();
    }

    private sealed class FakePlanningBoardProvider : IPlanningBoardProvider
    {
        public PlanningBoardLoadResult LoadPlanningBoard(string projectRootPath) => new();

        public PlanningBoardLoadResult ParseFromContent(string yamlContent, string sourceLabel) => new();
    }

    private sealed class FakeRepoScanner(Func<string, RepoSnapshot>? scan = null) : IRepoScanner
    {
        public RepoSnapshot Scan(string repoPath) => scan?.Invoke(repoPath) ?? new RepoSnapshot { RepoPath = repoPath ?? string.Empty };
    }

    private sealed class FakeSnapshotStore : ISnapshotStore
    {
        public RepoSnapshot Load(string projectId) => null!;

        public void Save(string projectId, RepoSnapshot snapshot)
        {
        }
    }

    private sealed class FakeLaunchService : ILaunchService
    {
        public LaunchResult Launch(ProjectDefinition project, LaunchTargetKind targetKind) =>
            LaunchResult.Ok("ok");
    }

    private sealed class FakeRegistrationService : IProjectRegistrationService
    {
        public ProjectRegistrationResult RegisterProject(ProjectRegistrationRequest request) =>
            new() { Success = true, ProjectId = request.ProjectId ?? string.Empty };

        public ProjectRegistrationResult RemoveProject(string projectId) =>
            new() { Success = true, ProjectId = projectId ?? string.Empty };
    }

    private sealed class SpyArchiveSyncService : IArchiveSyncService
    {
        public List<ArchiveSyncRequest> Requests { get; } = new();
        public IProgress<string>? LastProgress { get; private set; }
        public Func<ArchiveSyncRequest, Exception>? ExceptionFactory { get; set; }
        public Func<ArchiveSyncRequest, ArchiveSyncResult>? ResultFactory { get; set; }

        public Task<ArchiveSyncResult> SyncAsync(
            ArchiveSyncRequest request,
            IProgress<string>? progress,
            CancellationToken ct)
        {
            Requests.Add(request);
            LastProgress = progress;

            var exception = ExceptionFactory?.Invoke(request);
            if (exception != null)
            {
                throw exception;
            }

            return Task.FromResult(
                ResultFactory?.Invoke(request)
                ?? new ArchiveSyncResult(request.ProjectId, ArchiveSyncStatus.Succeeded, "ok", "sha"));
        }
    }

    private sealed class SpyArchiveStateStore : IArchiveStateStore
    {
        public Dictionary<string, ArchiveRepoState> States { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int LoadCalls { get; private set; }
        public string? UnreadableId { get; init; }
        public int SaveCalls { get; private set; }

        public ArchiveRepoState Load(string projectId)
        {
            LoadCalls++;
            if (projectId == UnreadableId) throw new IOException("unreadable");
            if (States.TryGetValue(projectId, out var state))
            {
                return state;
            }

            var created = new ArchiveRepoState { ProjectId = projectId ?? string.Empty };
            States[created.ProjectId] = created;
            return created;
        }

        public void Save(ArchiveRepoState state)
        {
            SaveCalls++;
            States[state.ProjectId] = state;
        }
    }

    private sealed class PassThroughSafetyService : IArchiveSyncSafetyService
    {
        public ArchiveSyncSafetyResult ValidateSafety(ArchiveSyncSafetyRequest request)
        {
            var root = Path.GetFullPath(request.ArchiveStorageRoot);
            return new ArchiveSyncSafetyResult(true, root, string.Empty);
        }
    }

    private sealed class NoOpGitProcessAdapter : IGitProcessAdapter
    {
        public Task<GitRunResult> RunAsync(
            IEnumerable<string> arguments,
            string workingDirectory,
            TimeSpan timeout,
            IProgress<string>? progress,
            CancellationToken ct)
        {
            return Task.FromResult(
                new GitRunResult(0, string.Empty, string.Empty, TimeSpan.Zero, TimedOut: false, Cancelled: false));
        }
    }

    private sealed class NoOpCloneService : IAsyncCloneService
    {
        public Task<CloneResult> CloneAsync(
            CloneRequest request,
            IProgress<CloneProgress>? progress,
            CancellationToken ct)
        {
            return Task.FromResult(CloneResult.Ok("main", "sha", "ok"));
        }
    }

    private sealed class NoOpArchiveStateStore : IArchiveStateStore
    {
        public ArchiveRepoState Load(string projectId) => new() { ProjectId = projectId ?? string.Empty };

        public void Save(ArchiveRepoState state)
        {
        }
    }

    private sealed class NoOpArchiveReleaseClient : IArchiveReleaseClient
    {
        public Task<ArchiveReleaseInfo?> GetLatestReleaseAsync(
            string remoteUrl,
            CancellationToken ct) => Task.FromResult<ArchiveReleaseInfo?>(null);

        public Task<ArchiveReleaseIntegrity> DownloadAndVerifyAsync(
            ArchiveReleaseAsset asset,
            string destinationPath,
            CancellationToken ct) => Task.FromResult(ArchiveReleaseIntegrity.NotCaptured);

        public Task<ArchiveUpstreamRepo?> ResolveUpstreamAsync(
            string remoteUrl,
            CancellationToken ct) => Task.FromResult<ArchiveUpstreamRepo?>(null);
    }

    private sealed class PropertyChangeRecorder : IDisposable
    {
        private readonly INotifyPropertyChanged _source;
        private readonly List<PropertyChangeEntry> _changes = new();

        public PropertyChangeRecorder(INotifyPropertyChanged source)
        {
            _source = source;
            _source.PropertyChanged += OnPropertyChanged;
        }

        public IEnumerable<PropertyChangeEntry> StringValuesContaining(string token)
        {
            return _changes.Where(change =>
                change.Value is string text &&
                text.Contains(token, StringComparison.OrdinalIgnoreCase));
        }

        public bool HasProperty(string propertyName)
        {
            return _changes.Any(change =>
                string.Equals(change.PropertyName, propertyName, StringComparison.Ordinal));
        }

        public bool HasBooleanValue(string propertyName, bool expected)
        {
            return _changes.Any(change =>
                string.Equals(change.PropertyName, propertyName, StringComparison.Ordinal) &&
                change.Value is bool value &&
                value == expected);
        }

        public void Dispose()
        {
            _source.PropertyChanged -= OnPropertyChanged;
        }

        private void OnPropertyChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (sender == null || string.IsNullOrWhiteSpace(args.PropertyName))
            {
                return;
            }

            var property = sender.GetType().GetProperty(args.PropertyName, BindingFlags.Instance | BindingFlags.Public);
            object? value = null;
            try
            {
                value = property?.CanRead == true ? property.GetValue(sender) : null;
            }
            catch
            {
                value = null;
            }

            _changes.Add(new PropertyChangeEntry(args.PropertyName, value));
        }

        public sealed record PropertyChangeEntry(string PropertyName, object? Value);
    }
}
