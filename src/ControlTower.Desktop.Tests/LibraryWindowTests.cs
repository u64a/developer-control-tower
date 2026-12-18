using System.IO;
using System.Windows;
using System.Windows.Controls;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;

namespace ControlTower.Desktop.Tests;

[Collection("Dialogs")]
public sealed class LibraryWindowTests(DialogApplication app)
{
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
