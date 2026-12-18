using System.IO;
using System.Windows;
using System.Windows.Controls;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Desktop.ViewModels;

namespace ControlTower.Desktop.Tests;

[Collection("Dialogs")]
public sealed class LibraryWindowTests(DialogApplication app)
{
    private static AssetProjectChoice[] Projects() =>
    [
        new(new ProjectDefinition { Id = "missing" }),
        new(new ProjectDefinition { Id = "local", Locations = { LocalPath = Path.GetTempPath() } }),
        new(new ProjectDefinition
        {
            Id = "hybrid", Locations = { LocalPath = Path.GetTempPath(), SshTarget = "host.invalid:/repo" }
        })
    ];

    [Fact]
    public Task PushPreview_FailedRetryAndChangedProjectBothInvalidateThePlan() =>
        app.RunAsync(() =>
        {
            var transfer = new Transfer();
            var push = new PushAssetDialog(new() { Id = "guide" }, new() { DefaultTarget = "docs/{asset_id}" },
                "", transfer, transfer, Projects());
            Assert.Equal(1, push.ProjectComboBox.SelectedIndex);
            Assert.False(((ComboBoxItem)push.ProjectComboBox.Items[0]).IsEnabled);
            Assert.Equal(Path.Combine(Path.GetTempPath(), "docs", "guide"), push.ResolvedTargetText.Text);
            Click(push.PreviewButton);
            Assert.True(push.ApplyButton.IsEnabled);
            transfer.FailPreview = true;
            Click(push.PreviewButton);
            Assert.Contains("Preview failed", push.StatusText.Text);
            Assert.False(push.ApplyButton.IsEnabled);
            Assert.Empty(push.ChangesGrid.Items);
            Click(push.ApplyButton);
            Assert.Empty(transfer.Applied);
            transfer.FailPreview = false;
            Click(push.PreviewButton);
            push.ProjectComboBox.SelectedIndex = 2;
            Assert.Contains("SFTP", push.ResolvedTargetText.Text);
            Assert.Equal(Visibility.Visible, push.EmptyPreview.Visibility);
            Assert.False(push.ApplyButton.IsEnabled);
            Click(push.PreviewButton);
            var modified = Assert.Single(push.ChangesGrid.Items.Cast<AssetChangeRow>(),
                row => row.Source.Kind == FileChangeKind.Modified);
            Assert.Contains("modified", modified.KindLabel);
            modified.Apply = false;
            Click(push.ApplyButton);
            Assert.Equal("host.invalid:/repo", Assert.Single(transfer.Applied).TargetRoot);
            Assert.False(transfer.Applied[0].Changes[1].Apply);
            Assert.Equal("hybrid", Assert.Single(transfer.Audits).TargetProject);
            push.Close();
        });

    [Fact]
    public Task Pull_AfterChangingSource_ReportsSuccessfulCopyEvenWhenMetadataFails() =>
        app.RunAsync(() =>
        {
            var transfer = new Transfer();
            var pull = new PullAssetDialog(new() { Id = "guide", DefaultTargetOverride = "notes" },
                new() { DefaultTarget = "unused" }, "", transfer, new Library(), transfer, Projects());
            Click(pull.PreviewButton);
            pull.ProjectComboBox.SelectedIndex = 2;
            Assert.False(pull.ApplyButton.IsEnabled);
            Assert.Empty(pull.ChangesGrid.Items);
            Assert.Contains("notes", pull.ResolvedSourceText.Text);
            Click(pull.PreviewButton);
            var modified = Assert.Single(pull.ChangesGrid.Items.Cast<AssetChangeRow>(),
                row => row.Source.Kind == FileChangeKind.Modified);
            Assert.Contains("overwrite", modified.KindLabel);
            Click(pull.ApplyButton);
            Assert.True(pull.Pulled);
            Assert.Contains("Metadata was not updated", pull.StatusText.Text);
            Assert.Equal("host.invalid:/repo", Assert.Single(transfer.Applied).TargetRoot);
            Assert.Equal("pull", Assert.Single(transfer.Audits).Action);
            pull.Close();
        });

    [Fact]
    public Task PushMany_OnlyPreselectsAvailableMatchingProjectsAndNeverOverwrites() =>
        app.RunAsync(() =>
        {
            var transfer = new Transfer();
            var many = new PushToManyDialog(new(), new(), "", transfer, transfer, Projects(), ["missing", "HYBRID"]);
            Click(many.ApplyButton);
            var plan = Assert.Single(transfer.Applied);
            Assert.Equal("host.invalid:/repo", plan.TargetRoot);
            Assert.Equal(new[] { true, false, false }, plan.Changes.Select(change => change.Apply));
            Assert.Equal("hybrid", Assert.Single(transfer.Audits).TargetProject);
            many.Close();
        });

    [Fact]
    public Task Capture_ChangingFromLocalToSshClearsTheFolderAndRequiresRemoteInput() =>
        app.RunAsync(() =>
        {
            var index = new LibraryIndex { AssetTypes = [new() { Id = "tool" }] };
            var capture = new CaptureAssetDialog(index, null!, Projects(), "");
            Assert.Equal(Path.GetTempPath(), capture.SourceFolderTextBox.Text);
            Assert.True(capture.BrowseButton.IsEnabled);
            Click(capture.CaptureButton);
            Assert.Contains("Asset id", capture.StatusText.Text);
            capture.ProjectComboBox.SelectedIndex = 2;
            Assert.False(capture.BrowseButton.IsEnabled);
            Assert.Empty(capture.SourceFolderTextBox.Text);
            Click(capture.CaptureButton);
            Assert.Contains("remote path", capture.StatusText.Text);
            capture.Close();
        });

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private sealed class Transfer : IAssetTransferService, IAuditLogger
    {
        public bool FailPreview { get; set; }
        public List<AssetPushPlan> Applied { get; } = [];
        public List<AuditEntry> Audits { get; } = [];

        public AssetPushPlan PreparePush(LibraryAsset asset, AssetType type, string libraryRoot, string root,
            IEnumerable<string>? includedFiles = null) =>
            FailPreview ? throw new IOException("Unavailable") : new()
            {
                TargetRoot = root,
                Changes =
                [
                    new() { Kind = FileChangeKind.New, Apply = true },
                    new() { Kind = FileChangeKind.Modified, Apply = true },
                    new() { Kind = FileChangeKind.Identical, Apply = true }
                ]
            };

        public AssetPushPlan PreparePull(LibraryAsset asset, AssetType type, string libraryRoot, string root) =>
            PreparePush(asset, type, libraryRoot, root);

        public AssetPushResult ApplyPush(AssetPushPlan plan)
        {
            Applied.Add(plan);
            return new AssetPushResult { Success = true, FilesWritten = 1 };
        }

        public void RecordPush(string root, AuditEntry entry) => Audits.Add(entry);
    }

    [Fact]
    public Task Reload_ReplacesBlockedEntriesWithSortedGroupsAndClearsOldIssues() =>
        app.RunAsync(async () =>
        {
            var provider = new Library();
            provider.Index.Issues.Add("Cannot read entry");
            var window = CreateWindow(provider);
            await window.LoadLibraryAsync();
            Assert.Equal(Visibility.Visible, window.EmptyState.Visibility);
            Assert.Equal("Cannot read entry", window.EmptyState.Hint);
            Assert.Equal("Cannot read entry", window.LibraryRootText.ToolTip);

            provider.Index.Issues.Clear();
            provider.Index.Assets = [new() { Id = "z", TypeId = "tool" }, new() { Id = "a", TypeId = "Tool" }];
            await window.LoadLibraryAsync();
            Assert.Equal(Visibility.Collapsed, window.EmptyState.Visibility);
            Assert.Null(window.LibraryRootText.ToolTip);
            var group = Assert.IsType<TreeViewItem>(Assert.Single(window.AssetTree.Items.Cast<object>()));
            Assert.Equal(new[] { "a", "z" }, group.Items.Cast<TreeViewItem>().Select(item => item.Header));

            provider.LoadError = new IOException("Unavailable");
            await window.LoadLibraryAsync();
            Assert.Empty(window.AssetTree.Items);
            Assert.Equal("Unavailable", window.AssetDescriptionText.Text);
            Assert.Equal("Library load failed", window.AssetTitleText.Text);
            window.Close();
        });

    [Fact]
    public Task Preview_ShowsBatchesAndResetsErrorsAndActionsOnSelectionChanges() =>
        app.RunAsync(async () =>
        {
            var provider = new Library
            {
                Files = asset => asset.Id switch
                {
                    "full" => Enumerable.Range(1, 65).Reverse().Select(i => $"{i:D2}.txt"),
                    "error" => throw new IOException("Read failed"),
                    _ => []
                }
            };
            var window = CreateWindow(provider);
            await window.ShowAssetAsync(new() { Id = "full", TypeId = "tool", Version = "3" });
            Assert.True(window.PushButton.IsEnabled);
            Assert.Contains("v3", window.AssetMetaText.Text);
            Assert.Equal(65, window.AssetFilesList.Items.Count);
            Assert.Equal("02.txt", window.AssetFilesList.Items[0]);
            Assert.Equal("01.txt", window.AssetFilesList.Items[64]);

            await window.ShowAssetAsync(new() { Id = "error" });
            Assert.Equal("Error: Read failed", Assert.Single(window.AssetFilesList.Items.Cast<string>()));
            await window.ShowAssetAsync(new() { Id = "empty" });
            Assert.Equal("(no files)", Assert.Single(window.AssetFilesList.Items.Cast<string>()));
            await window.ShowAssetAsync(null!);
            Assert.Empty(window.AssetFilesList.Items);
            Assert.False(window.PushButton.IsEnabled);
            Assert.False(window.PushManyButton.IsEnabled);
            Assert.False(window.PullButton.IsEnabled);
            window.Close();
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task LatePreview_CannotAppendAfterCloseOrReselection(bool close) =>
        app.RunAsync(async () =>
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            var provider = new Library
            {
                Files = asset =>
                {
                    if (asset.Id == "new") return ["new.txt"];
                    started.SetResult();
                    if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                    return ["old.txt"];
                }
            };
            var window = CreateWindow(provider);
            var old = window.ShowAssetAsync(new() { Id = "old" });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var oldToken = provider.Token;
            if (close) window.Close();
            else await window.ShowAssetAsync(new() { Id = "new" });
            release.Set();
            await old;
            Assert.True(oldToken.IsCancellationRequested);
            if (close) Assert.Empty(window.AssetFilesList.Items);
            else
            {
                Assert.Equal("new.txt", Assert.Single(window.AssetFilesList.Items.Cast<string>()));
                window.Close();
            }
        });

    private static LibraryWindow CreateWindow(Library provider) =>
        new(provider, null!, null!, null!, null!, Path.GetTempPath());

    private sealed class Library : ILibraryProvider
    {
        public LibraryIndex Index { get; } = new();
        public IOException? LoadError { get; set; }
        public Func<LibraryAsset, IEnumerable<string>> Files { get; init; } = _ => [];
        public CancellationToken Token { get; private set; }
        public LibraryIndex LoadLibrary(string root) => LoadError == null ? Index : throw LoadError;
        public IEnumerable<string> EnumerateAssetFiles(string root, LibraryAsset asset, CancellationToken token)
        {
            Token = token;
            return Files(asset);
        }
        public LibraryAsset GetAsset(string root, string id) => throw new NotSupportedException();
        public void RegisterAsset(string root, LibraryAsset asset, string project) => throw new NotSupportedException();
        public void TouchAsset(string root, string id, DateTime updated, string project) => throw new NotSupportedException();
    }
}
