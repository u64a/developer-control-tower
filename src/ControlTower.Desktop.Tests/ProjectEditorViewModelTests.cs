using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Desktop.ViewModels;

namespace ControlTower.Desktop.Tests;

public sealed class ProjectEditorViewModelTests
{
    [Theory]
    [InlineData("", "user@host:repo")]
    [InlineData("removed", "")]
    public async Task UnmatchedEdit_DoesNotFallBackToFirstStore(string storeId, string hint)
    {
        var service = new Creation();
        var editor = new ProjectEditorViewModel(service, [new RepoStore { Id = "local" }],
            new ProjectCreationRequest { StoreId = storeId }, hint);

        Assert.Equal(-1, editor.InitialStoreIndex);
        Assert.False((await editor.SaveAsync(new ProjectCreationRequest { StoreId = "local" })).Success);
        Assert.Equal(0, service.Calls);
    }

    [Fact]
    public Task Save_OffDispatcherBlocksDuplicateAndRecoversFromFailure() =>
        StaDispatcher.RunAsync(async () =>
        {
            using var release = new ManualResetEventSlim();
            var service = new Creation { Release = release };
            var existing = new ProjectCreationRequest { StoreId = "Remote", ProjectId = "example" };
            var editor = new ProjectEditorViewModel(service,
                [new RepoStore { Id = "local" }, new RepoStore { Id = "remote" }], existing, "");
            Assert.Equal(1, editor.InitialStoreIndex);
            var request = new ProjectCreationRequest
            {
                StoreId = editor.Stores[editor.InitialStoreIndex].Id, DisplayName = " Renamed ",
                LifecycleState = "", Folder = " repo ", Group = " team "
            };
            var save = editor.SaveAsync(request);
            Assert.True(editor.IsSaving);
            Assert.False((await editor.SaveAsync(request)).Success);
            release.Set();
            var failed = await save;
            Assert.Contains("unavailable", failed.Message);
            Assert.Equal("Renamed", request.DisplayName);
            Assert.Equal("active", request.LifecycleState);
            Assert.Equal("remote", request.StoreId);
            Assert.Equal("repo", request.Folder);
            Assert.Equal("team", request.Group);
            Assert.False(editor.IsSaving);
            Assert.NotEqual(Environment.CurrentManagedThreadId, service.Worker);
            Assert.Equal("example", (await editor.SaveAsync(request)).ProjectId);
            Assert.Equal(2, service.Calls);
        });

    private sealed class Creation : IProjectCreationService
    {
        public int Calls { get; private set; }
        public int Worker { get; private set; }
        public ManualResetEventSlim? Release { get; init; }

        public ProjectCreationResult CreateProject(ProjectCreationRequest request)
        {
            Worker = Environment.CurrentManagedThreadId;
            Release?.Wait(TimeSpan.FromSeconds(5));
            if (++Calls == 1) throw new InvalidOperationException("unavailable");
            return ProjectCreationResult.Ok(request.ProjectId, "", "Saved");
        }
    }
}
