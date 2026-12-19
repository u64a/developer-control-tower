using System.IO;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Core.UseCases;
using ControlTower.Core.Validation;
using ControlTower.Desktop.ViewModels;
using ControlTower.Infrastructure.Configuration;

namespace ControlTower.Desktop.Tests;

public sealed class RestoreProjectsViewModelTests
{
    private const string Origin = "https://example.invalid/org/project.git";

    [Fact]
    public Task Scan_AvoidsUpdatingOriginsWhenPortfolioHasLoadErrors() =>
        StaDispatcher.RunAsync(async () =>
        {
            var batch = new Batch(RestoreClassification.Missing) { Source = RestoreUrlSource.LastScan };
            var vm = batch.Create();
            batch.Index.Issues.Add(new ValidationIssue(IssueSeverity.Error, "portfolio/project/id-duplicate", "Duplicate"));
            await vm.ScanAsync();
            Assert.Single(vm.Rows);
            Assert.Empty(batch.Index.Projects[0].RemoteUrl);
            Assert.Equal(0, batch.Saves);
            Assert.False(vm.PortfolioMutated);
            Assert.Contains("Could not save", vm.StatusText);
        });

    [Fact]
    public Task DismissedScan_IgnoresLateResultsEvenIfScannerReturnsNormally() =>
        StaDispatcher.RunAsync(async () =>
        {
            var batch = new Batch(RestoreClassification.Missing) { Source = RestoreUrlSource.LastScan };
            var vm = batch.Create();
            var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            batch.BeforeScan = token => { started.SetResult(token); return finish.Task; };
            var scan = vm.ScanAsync();
            var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            vm.CancelScan();
            finish.SetResult();
            await scan;
            Assert.True(token.IsCancellationRequested);
            Assert.Empty(vm.Rows);
            Assert.Equal(0, batch.Saves);
            Assert.False(vm.PortfolioMutated);
        });

    [Fact]
    public Task FailedScan_CanRetryAndCacheFailureDoesNotDiscardResults() =>
        StaDispatcher.RunAsync(async () =>
        {
            var batch = new Batch(RestoreClassification.Missing)
            {
                BeforeScan = _ => throw new IOException("unavailable"),
                Source = RestoreUrlSource.LastScan,
                FailSave = true
            };
            var vm = batch.Create();
            await vm.ScanAsync();
            Assert.Contains("Scan failed", vm.StatusText);
            Assert.True(vm.CanScan);
            batch.BeforeScan = null;
            await vm.ScanAsync();
            Assert.True(vm.CanRestore);
            Assert.Single(vm.Rows);
            Assert.Contains("Could not save", vm.StatusText);
            Assert.False(vm.PortfolioMutated);
        });

    [Fact]
    public Task Scan_FiltersClonedRowsAndRequiresConfirmationForConflicts() =>
        StaDispatcher.RunAsync(async () =>
        {
            var batch = new Batch(RestoreClassification.AlreadyCloned, RestoreClassification.ConflictNonEmpty,
                RestoreClassification.MissingNeedsUrl, RestoreClassification.Missing, RestoreClassification.UnsafeExisting);
            var vm = batch.Create();
            await vm.ScanAsync();
            Assert.Equal(4, vm.RowsView.Cast<RestoreRowViewModel>().Count());
            Assert.Equal(RestoreClassification.Missing, vm.Rows[0].Classification);
            Assert.True(vm.Rows[0].IsSelected);
            Assert.False(vm.Rows[1].IsSelectable);
            Assert.False(vm.Rows[2].IsSelected);
            Assert.Null(vm.AreAllSelected);
            vm.ShowAlreadyCloned = true;
            Assert.Equal(5, vm.RowsView.Cast<RestoreRowViewModel>().Count());
            vm.AreAllSelected = true;
            Assert.Equal(2, vm.Rows.Count(row => row.IsSelected));
            string? prompt = null;
            vm.ConfirmQuarantine = message => { prompt = message; return false; };
            await vm.RestoreSelectedAsync();
            Assert.Contains("quarantine", prompt);
            Assert.Equal(0, batch.Runs);
            Assert.True(vm.CanRestore);
            Assert.False(vm.PortfolioMutated);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task InterruptedBatch_KeepsCompletedRowsAndUnlocksRemainingWork(bool cancel) =>
        StaDispatcher.RunAsync(async () =>
        {
            var batch = new Batch(RestoreClassification.Missing, RestoreClassification.EmptyFolder, RestoreClassification.Missing);
            var vm = batch.Create();
            await vm.ScanAsync();
            const string edited = "https://example.invalid/org/renamed.git";
            vm.Rows[0].OriginUrl = edited;
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            batch.Restore = async (rows, progress, ct) =>
            {
                progress.Report(new(rows[0].Candidate.ProjectId, RestoreRowState.Done, null, "Cloned", null, null, null));
                progress.Report(new(rows[1].Candidate.ProjectId, RestoreRowState.Cloning, 50, "Cloning", null, null, null));
                started.SetResult();
                await finish.Task.WaitAsync(ct);
                throw new IOException("interrupted");
            };
            var run = vm.RestoreSelectedAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(vm.CanCancel);
            Assert.False(vm.CanClose);
            Assert.All(vm.Rows, row => Assert.True(row.IsLocked));
            await vm.RestoreSelectedAsync();
            Assert.Equal(1, batch.Runs);
            if (cancel) vm.CancelRestore();
            else finish.SetResult();
            await run;

            Assert.Contains(cancel ? "cancelled" : "interrupted", vm.StatusText);
            Assert.True(vm.PortfolioMutated);
            Assert.Equal(1, batch.Saves);
            Assert.Equal(edited, batch.Index.Projects[0].RemoteUrl);
            Assert.Empty(batch.Index.Projects[1].RemoteUrl);
            Assert.Equal(RestoreRowState.Done, vm.Rows[0].State);
            Assert.Equal(RestoreRowState.Failed, vm.Rows[1].State);
            Assert.Equal(RestoreRowState.Idle, vm.Rows[2].State);
            Assert.All(vm.Rows, row => Assert.False(row.IsLocked));
            Assert.True(vm.CanRestore);
            Assert.True(vm.CanClose);
            batch.Restore = (rows, progress, _) =>
            {
                foreach (var row in rows)
                    progress.Report(new(row.Candidate.ProjectId, RestoreRowState.Done, null, "Cloned", null, null, null));
                return Task.CompletedTask;
            };
            await vm.RestoreSelectedAsync();
            Assert.Contains("Restored 2 of 2", vm.StatusText);
            Assert.All(vm.Rows, row => Assert.Equal(RestoreRowState.Done, row.State));
            Assert.Equal(edited, batch.Index.Projects[0].RemoteUrl);
        });

    [Fact]
    public Task Restore_CachesOnlySuccessfulClonesAndReportsMixedOutcome() =>
        StaDispatcher.RunAsync(async () =>
        {
            var batch = new Batch(RestoreClassification.Missing, RestoreClassification.Missing);
            var vm = batch.Create();
            await vm.ScanAsync();
            Assert.Equal(0, batch.Saves);
            batch.Restore = (rows, progress, _) =>
            {
                progress.Report(new(rows[0].Candidate.ProjectId, RestoreRowState.Done, null, "Cloned", null, null, null));
                progress.Report(new(rows[1].Candidate.ProjectId, RestoreRowState.Failed, null, null, null, "failed", "offline"));
                return Task.CompletedTask;
            };
            await vm.RestoreSelectedAsync();
            Assert.Equal(100, vm.OverallProgress);
            Assert.Contains("Restored 1 of 2", vm.StatusText);
            Assert.Equal("offline", vm.Rows[1].ErrorMessage);
            Assert.Equal(Origin, batch.Index.Projects[0].RemoteUrl);
            Assert.Empty(batch.Index.Projects[1].RemoteUrl);
        });

    private sealed class Batch(params RestoreClassification[] classifications) :
        IPortfolioProvider, IProjectProvider, IMissingProjectScanner, IRestoreOrchestrator
    {
        public PortfolioIndex Index { get; } = new();
        public int Runs { get; private set; }
        public int Saves { get; private set; }
        public bool FailSave { get; init; }
        public RestoreUrlSource Source { get; init; } = RestoreUrlSource.LaunchLink;
        public Func<CancellationToken, Task>? BeforeScan { get; set; }
        public Func<IReadOnlyList<RestoreSelection>, IProgress<RestoreRowUpdate>, CancellationToken, Task>? Restore { get; set; }

        public RestoreProjectsViewModel Create()
        {
            for (var i = 0; i < classifications.Length; i++)
                Index.Projects.Add(new ProjectRef { Id = $"p{i}", Path = Path.Combine(Path.GetTempPath(), $"p{i}") });
            return new(this, new RestoreInputBuilder(this, this, new StoreProvider([])), this, this);
        }

        public PortfolioIndex LoadPortfolio() => Index;
        public void SavePortfolio(PortfolioIndex portfolio)
        {
            if (FailSave) throw new IOException("read only");
            Saves++;
        }
        public ProjectLoadResult LoadProject(string path) => new();

        public async Task<IReadOnlyList<RestoreCandidate>> ScanAsync(IReadOnlyList<ProjectRestoreInput> projects, CancellationToken ct)
        {
            if (BeforeScan != null) await BeforeScan(ct);
            return projects.Select((p, i) =>
                new RestoreCandidate(p.ProjectId, p.ProjectName, p.Slug, p.ExpectedPath,
                    classifications[i] == RestoreClassification.MissingNeedsUrl ? "" : Origin, "",
                    classifications[i], "", Source)).ToList();
        }

        public Task RestoreAsync(IReadOnlyList<RestoreSelection> selections, IProgress<RestoreRowUpdate>? progress, CancellationToken ct)
        {
            Runs++;
            return Restore!(selections, progress!, ct);
        }
    }
}
