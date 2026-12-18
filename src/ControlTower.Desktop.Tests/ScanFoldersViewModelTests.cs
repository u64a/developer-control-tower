using System.IO;
using System.Windows.Threading;
using ControlTower.Core.Composition;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Core.UseCases;
using ControlTower.Desktop.ViewModels;

namespace ControlTower.Desktop.Tests;

public sealed class ScanFoldersViewModelTests
{
    [Fact]
    public Task Scan_OnlyPreselectsNewWorkingTreesAndRetriesFailedRows() =>
        StaDispatcher.RunAsync(async () =>
        {
            var services = new Services(
                Repo("first"), Repo("duplicate") with { DuplicateKind = DuplicateKind.Path },
                Repo("private") with { RemoteState = RemoteState.OriginHasCredentials },
                Repo("retry", "dev.azure.com") with { Kind = RepoKind.BareRepo },
                Repo("local") with { RemoteState = RemoteState.NoRemote, DisplayOriginUrl = "", DedupeIdentity = "" });
            var vm = services.Create();
            vm.AddRoot("  ROOT ");
            Assert.Single(vm.Roots);
            await vm.ScanAsync();
            Assert.Equal("first", Assert.Single(vm.Rows, r => r.IsSelected).SuggestedSlug);
            vm.SelectAllSelectable();
            Assert.Equal(3, vm.Rows.Count(r => r.IsSelected));
            services.OnRegister = request => request.ProjectId switch
            {
                "retry" => throw new IOException("busy"),
                "local" => new ProjectRegistrationResult { Message = "read only" },
                _ => Success(request)
            };
            await vm.RegisterSelectedAsync();
            Assert.Contains("1 registered, 2 failed", vm.StatusText);
            Assert.True(vm.PortfolioMutated);
            Assert.True(vm.CanRegister);
            Assert.Equal(["first", "retry", "local"], services.Requests.Select(r => r.ProjectId));
            Assert.Equal(services.Requests[0].RemoteUrl, services.Requests[0].GitHubUrl);
            Assert.Equal(services.Requests[1].RemoteUrl, services.Requests[1].AdoUrl);
            Assert.Empty(services.Requests[2].RemoteUrl);
            services.OnRegister = Success;
            await vm.RegisterSelectedAsync();
            Assert.Equal("2 registered.", vm.StatusText);
            Assert.False(vm.CanRegister);
            Assert.Single(services.Requests, r => r.ProjectId == "first");
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task Registration_UsesCanonicalIdAndKeepsSuccessWhenProfileWriteFails(bool failProfile, bool failFallback) =>
        StaDispatcher.RunAsync(async () =>
        {
            var services = new Services(Repo("suggested")) { FailProfile = failProfile, FailFallback = failFallback };
            var vm = services.Create(withProfile: true);
            await vm.ScanAsync();
            var uiThread = Environment.CurrentManagedThreadId;
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            services.OnRegister = request =>
            {
                started.SetResult();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                return Success(request);
            };
            var registration = vm.RegisterSelectedAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(vm.CanClose);
            Assert.False(vm.CanSelect);
            vm.RemoveRoot(vm.Roots[0]);
            vm.AddRoot("other");
            vm.SelectNone();
            await vm.RegisterSelectedAsync();
            Assert.Equal("root", Assert.Single(vm.Roots).Path);
            Assert.True(vm.Rows[0].IsSelected);
            release.Set();
            await registration;
            Assert.NotEqual(uiThread, services.ProfileThread);
            Assert.True(vm.PortfolioMutated);
            Assert.Equal(!failFallback, vm.ProfileStateMutated);
            Assert.False(vm.CanRegister);
            Assert.True(vm.CanClose);
            Assert.Single(services.Requests);
            if (failProfile)
            {
                Assert.Contains("1 registered, 1 profile update failed", vm.StatusText);
                Assert.Contains(failFallback ? "Manage profiles" : "All projects will be shown", vm.Rows[0].OutcomeMessage);
                if (!failFallback) Assert.Equal(WorkspaceProfilePolicy.AllProjectsProfileId, services.Selection);
            }
            else
            {
                Assert.Equal("canonical-suggested", Assert.Single(services.SavedMembers));
                Assert.Null(services.Selection);
            }
        });

    [Fact]
    public Task CancelledScan_IgnoresLateRowsAndProgressAfterRetry() =>
        StaDispatcher.RunAsync(async () =>
        {
            var services = new Services(Repo("project"));
            var vm = services.Create();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            services.BeforeScan = () => { started.SetResult(); return finish.Task; };
            var scan = vm.ScanAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var progress = services.Progress!;
            vm.CancelScan();
            finish.SetResult();
            await scan;
            Assert.Empty(vm.Rows);
            Assert.Contains("cancelled", vm.ProgressText);
            services.BeforeScan = null;
            await vm.ScanAsync();
            progress.Report(new ScanProgressUpdate("old", 100, 1, "stale"));
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Single(vm.Rows);
            Assert.Contains("Scan complete", vm.ProgressText);
        });

    private static ScanCandidate Repo(string name, string host = "github.com") => new("root", name, name, name,
        $"https://{host}/org/{name}", "", $"{host}/org/{name}", "main",
        RepoKind.WorkingTree, RemoteState.HasOrigin, DuplicateKind.None, "", "");

    private static ProjectRegistrationResult Success(ProjectRegistrationRequest request) =>
        new() { Success = true, ProjectId = "canonical-" + request.ProjectId };

    private sealed class Services(params ScanCandidate[] candidates) : IRepoScanService,
        IProjectRegistrationService, IWorkspaceProfileProvider, IActiveProfileSelectionStore
    {
        private readonly WorkspaceProfile _profile = new() { Id = Guid.NewGuid(), Name = "Work" };
        public List<ProjectRegistrationRequest> Requests { get; } = [];
        public Func<ProjectRegistrationRequest, ProjectRegistrationResult> OnRegister { get; set; } = Success;
        public Func<Task>? BeforeScan { get; set; }
        public IProgress<ScanProgressUpdate>? Progress { get; private set; }
        public bool FailProfile { get; init; }
        public bool FailFallback { get; init; }
        public int ProfileThread { get; private set; }
        public Guid? Selection { get; private set; }
        public IList<string> SavedMembers { get; private set; } = [];

        public ScanFoldersViewModel Create(bool withProfile = false)
        {
            var vm = withProfile
                ? new ScanFoldersViewModel(this, this, new WorkspaceProfileManager(this, this), _profile)
                : new ScanFoldersViewModel(this, this);
            vm.AddRoot("root");
            return vm;
        }

        public async Task<ScanResult> ScanAsync(IReadOnlyList<string> roots, ScanOptions options,
            IProgress<ScanProgressUpdate>? progress, CancellationToken ct)
        {
            Progress = progress;
            if (BeforeScan != null) await BeforeScan();
            return new(candidates, [], candidates.Length, !ct.IsCancellationRequested);
        }

        public ProjectRegistrationResult RegisterProject(ProjectRegistrationRequest request)
        {
            Requests.Add(request);
            return OnRegister(request);
        }

        public ProjectRegistrationResult RemoveProject(string id) => throw new NotSupportedException();
        public WorkspaceProfileCatalog LoadProfiles() => new() { Profiles = { _profile } };
        public void SaveProfiles(IReadOnlyList<WorkspaceProfile> profiles)
        {
            ProfileThread = Environment.CurrentManagedThreadId;
            if (FailProfile) throw new IOException("read only");
            SavedMembers = profiles.Single().Members;
        }

        public ActiveProfileSelection Load() => throw new NotSupportedException();
        public void Save(Guid profileId)
        {
            if (FailFallback) throw new IOException("read only");
            Selection = profileId;
        }
    }
}
