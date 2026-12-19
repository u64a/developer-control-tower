using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Desktop.ViewModels;

namespace ControlTower.Desktop.Tests;

[Collection("Dialogs")]
public sealed class ProjectEditorViewModelTests(DialogApplication app)
{
    [Fact]
    public Task Edit_RenamePreservesImplicitFolderAndRetryPublishesOnlyTheSavedRequest() =>
        app.RunAsync(async () =>
        {
            var (request, hint) = ProjectEditorViewModel.ForEdit(new ProjectOverview
            {
                Id = "stable", DisplayName = "Original", StoreId = "Remote", SshTarget = "host.invalid:/src/stable",
                LifecycleState = "parked", Group = "Ungrouped", GitHubUrl = "https://github.com/example/project"
            });
            Assert.Null(hint);
            var dialog = new AddProjectWindow(new Creation(),
                [new() { Id = "local" }, new() { Id = "remote", Type = "ssh", Host = "host.invalid", Root = "/src/" }],
                request, ["Group"], hint);
            Assert.Equal(1, dialog.StoreComboBox.SelectedIndex);
            dialog.DisplayNameTextBox.Text = " Renamed ";
            Assert.EndsWith("host.invalid:/src/stable", dialog.ResolvedPathText.Text);
            await dialog.SaveAsync();
            Assert.Null(dialog.CreationRequest);
            Assert.False(dialog.Created);
            Assert.Contains("unavailable", dialog.StatusText.Text);
            Assert.True(dialog.IsEnabled);
            await dialog.SaveAsync();
            Assert.True(dialog.Created);
            Assert.NotNull(dialog.CreationRequest);
            Assert.Equal("stable", dialog.CreationRequest.ProjectId);
            Assert.Equal("Renamed", dialog.CreationRequest.DisplayName);
            Assert.Equal("parked", dialog.CreationRequest.LifecycleState);
            Assert.Empty(dialog.CreationRequest.Group);
            Assert.Equal(request.GitHubUrl, dialog.CreationRequest.GitHubUrl);
            Assert.Equal("Original", request.DisplayName);
            dialog.Close();
        });

    [Theory]
    [InlineData("", "Not configured", true)]
    [InlineData("", "host.invalid:/src/repo", false)]
    [InlineData("gone", "Not configured", false)]
    public Task Edit_OnlyLocalProjectWithoutStoreFallsBackToLocal(string store, string target, bool enabled) =>
        app.RunAsync(() =>
        {
            var (request, hint) = ProjectEditorViewModel.ForEdit(new ProjectOverview
                { Id = "repo", StoreId = store, SshTarget = target, DisplayName = "Repo" });
            var dialog = new AddProjectWindow(new Creation(), [new() { Id = "local", Root = "repo-root" }],
                request, sshTargetHint: hint);
            Assert.Equal(enabled, dialog.StoreComboBox.IsEnabled);
            Assert.Equal(enabled ? 0 : -1, dialog.StoreComboBox.SelectedIndex);
            dialog.Close();
        });

    [Fact]
    public Task Add_PreviewsDerivedAndExplicitFolders() =>
        app.RunAsync(() =>
        {
            var dialog = new AddProjectWindow(new Creation(), [new() { Id = "local", Root = "repo-root" }]);
            dialog.DisplayNameTextBox.Text = "New project";
            Assert.EndsWith(@"repo-root\new-project", dialog.ResolvedPathText.Text);
            dialog.FolderNameTextBox.Text = "custom";
            Assert.EndsWith(@"repo-root\custom", dialog.ResolvedPathText.Text);
            dialog.Close();
        });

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
        app.RunAsync(async () =>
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
