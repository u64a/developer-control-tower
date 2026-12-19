using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ControlTower.Core.Configuration;
using ControlTower.Core.Models;
using ControlTower.Desktop.Bootstrap;
using ControlTower.Desktop.ViewModels;
using ControlTower.Infrastructure.Ssh;

namespace ControlTower.Desktop.Tests;

[Collection("Dialogs")]
public sealed class DesktopSessionTests(DialogApplication app) : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ct-shell-");

    public void Dispose() => _root.Delete(recursive: true);

    private string FileInRoot(string name) => Path.Combine(_root.FullName, name);

    private CompositionRoot CreateRoot()
    {
        var paths = new AppPaths(_root.FullName, FileInRoot("portfolio.yml"), FileInRoot("settings.yml"),
            FileInRoot("profiles.yml"), FileInRoot("active-profile.txt"), FileInRoot("library"),
            FileInRoot("state"), FileInRoot("settings.local.yml"), FileInRoot("legacy.txt"));
        File.WriteAllText(paths.GlobalSettingsPath, "updates:\n  auto_check_on_launch: false\n");
        File.WriteAllText(paths.LocalSettingsOverridePath, $"archive:\n  storage_root: '{FileInRoot("archive")}'\n");
        return new CompositionRoot(paths, new SshConfigManager(FileInRoot("ssh-config")));
    }

    private void Register(DesktopSession session, string id, string group)
    {
        var result = session.ProjectRegistrationService.RegisterProject(new ProjectRegistrationRequest
        {
            ProjectId = id,
            DisplayName = id,
            Group = group,
            LocalPath = _root.CreateSubdirectory(id).FullName
        });
        Assert.True(result.Success, result.Message);
    }

    [Fact]
    public Task ProfileRebuild_RetainsHiddenSourcesInFreshArchiveInventory() =>
        app.RunAsync(() =>
        {
            var root = CreateRoot();
            var session = root.BuildSession();
            Register(session, "shown", "Tools");
            Register(session, "hidden", "Archive");
            var profile = new WorkspaceProfile { Id = Guid.NewGuid(), Name = "Work", Members = { "shown", "stale" } };
            session.ProfileManager.SaveProfiles([profile], profile.Id);
            var filtered = root.BuildSession();
            Assert.Equal("shown", Assert.Single(filtered.ControlTowerService.LoadPortfolio()).Id);
            var inventory = filtered.ArchiveWorkingSourceInventoryProvider();
            Assert.True(inventory.IsComplete, inventory.FailureMessage);
            Assert.Contains(inventory.WorkingSources!, s => s.ProjectId == "hidden");
            var all = root.BuildSession(forceAllProjects: true);
            Assert.Equal(2, all.ControlTowerService.LoadPortfolio().Count);
            Assert.Equal(profile.Id, all.ProfileManager.LoadState().ActiveProfile.Id);
            Assert.Same(filtered.GitOperationLock, all.GitOperationLock);

            var dialog = new ManageProfilesDialog(filtered.ProfileManager, filtered.ProfileState,
                filtered.PortfolioProvider.LoadPortfolio(), filtered.ControlTowerService);
            Assert.Contains("1 stale member", dialog.StaleMembersText.Text);
            Assert.Equal(2, dialog.MembershipList.Items.Count);
            dialog.Close();
            Assert.Contains("stale", Assert.Single(filtered.ProfileManager.LoadState().PersistedProfiles).Members);

            var metadata = filtered.ProjectMetadataLocator.ResolveMetadataRoot("hidden");
            File.WriteAllText(Path.Combine(metadata, ".controltower", "project.yml"), "project: [");
            var blocked = filtered.ArchiveWorkingSourceInventoryProvider();
            Assert.False(blocked.IsComplete);
            Assert.NotEmpty(blocked.FailureMessage);
        });

    [Fact]
    public Task SettingsDismissal_OnlyReloadsMutationsAndRebuildsWhenRequired() =>
        app.RunAsync(async () =>
        {
            var root = CreateRoot();
            var session = root.BuildSession();
            Register(session, "one", "Tools");
            var window = new MainWindow(root);
            try
            {
                window.ApplySession(session);
                var initial = Assert.IsType<MainViewModel>(window.DataContext);
                await initial.LoadAsync();
                Register(session, "two", "Tools");
                await window.RefreshAfterSettingsAsync(saved: false, profileChanged: false, portfolioChanged: false);
                Assert.Single(initial.Projects);
                await window.RefreshAfterSettingsAsync(saved: false, profileChanged: false, portfolioChanged: true);
                Assert.Same(initial, window.DataContext);
                Assert.Equal(2, initial.Projects.Count);
                initial.SelectedRow = initial.Projects.Single(row => row.Id == "two");

                var profile = new WorkspaceProfile { Id = Guid.NewGuid(), Name = "Only two", Members = { "two" } };
                session.ProfileManager.SaveProfiles([profile], profile.Id);
                await window.RefreshAfterSettingsAsync(saved: false, profileChanged: true, portfolioChanged: false);
                var rebuilt = Assert.IsType<MainViewModel>(window.DataContext);
                Assert.NotSame(initial, rebuilt);
                Assert.Equal("two", Assert.Single(rebuilt.Projects).Id);
                Assert.Equal("Only two", window.ActiveProfileNameText.Text);
                Assert.True(window.IsEnabled);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task SettingsRebuildFailure_PreservesTheWorkingSessionAndAllowsRetry() =>
        app.RunAsync(async () =>
        {
            var root = CreateRoot();
            var session = root.BuildSession();
            var window = new MainWindow(root);
            try
            {
                window.ApplySession(session);
                var initial = Assert.IsType<MainViewModel>(window.DataContext);
                var config = FileInRoot("ssh-config");
                File.Delete(config);
                Directory.CreateDirectory(config);
                await window.RefreshAfterSettingsAsync(saved: true, profileChanged: false, portfolioChanged: false);
                Assert.Same(initial, window.DataContext);
                Assert.StartsWith("Could not reload settings:", initial.StatusMessage);
                Assert.True(window.IsEnabled);

                Directory.Delete(config);
                await window.RefreshAfterSettingsAsync(saved: true, profileChanged: false, portfolioChanged: false);
                Assert.NotSame(initial, window.DataContext);
                Assert.True(File.Exists(config));
                Assert.True(window.IsEnabled);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task RowMenu_RebuildsForCurrentRowAndReflectsArchiveSettingsWithoutSyncing() =>
        app.RunAsync(async () =>
        {
            var root = CreateRoot();
            var session = root.BuildSession();
            Register(session, "archived", "Archive");
            Register(session, "tool", "Tools");
            var window = new MainWindow(root);
            try
            {
                window.ApplySession(session);
                var vm = Assert.IsType<MainViewModel>(window.DataContext);
                await vm.LoadAsync();
                var target = new Border { DataContext = vm.Projects.Single(r => r.Id == "archived") };
                var menu = new ContextMenu { PlacementTarget = target };
                MenuItem Item(string header) => menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, header));
                window.RowMenuOpened(menu, new RoutedEventArgs());
                Assert.True(Item("Sync all archives now").IsEnabled);
                Assert.False(Directory.Exists(FileInRoot("archive")));

                target.DataContext = vm.Projects.Single(r => r.Id == "tool");
                window.RowMenuOpened(menu, new RoutedEventArgs());
                Assert.DoesNotContain(menu.Items.OfType<MenuItem>(), i => Equals(i.Header, "Sync all archives now"));
                Assert.Equal("Tools", Assert.Single(Item("Move to group").Items.OfType<MenuItem>(), i => i.IsChecked).Header);
                Assert.StartsWith("Default (", Assert.Single(Item("Launch environment").Items.OfType<MenuItem>(), i => i.IsChecked).Header.ToString());
                Assert.NotEmpty(Item("Open with").Items);
                Item("Move to group").Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Ungrouped"))
                    .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Equal("tool", vm.SelectedProject.Id);
                Assert.Equal("Ungrouped", vm.SelectedProject.Group);
                Assert.Equal("Archive", vm.Projects.Single(r => r.Id == "archived").Project.Group);
                target.DataContext = null;
                window.RowMenuOpened(menu, new RoutedEventArgs());
                Assert.Empty(menu.Items);

                File.WriteAllText(FileInRoot("settings.local.yml"), "archive:\n  storage_root: relative\n");
                await window.RefreshAfterSettingsAsync(saved: true, profileChanged: false, portfolioChanged: false);
                var rebuilt = Assert.IsType<MainViewModel>(window.DataContext);
                Assert.Null(rebuilt.ArchiveSyncService);
                Assert.StartsWith("Settings:", rebuilt.StatusMessage);
                target.DataContext = rebuilt.Projects.Single(r => r.Id == "archived");
                window.RowMenuOpened(menu, new RoutedEventArgs());
                Assert.False(Item("Sync all archives now").IsEnabled);
                Assert.NotNull(Item("Sync all archives now").ToolTip);
                Assert.False(Directory.Exists(FileInRoot("archive")));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task StatePill_UsesDistinctWordsAndGlyphsWithoutRelyingOnColour() =>
        app.RunAsync(async () =>
        {
            var template = (DataTemplate)Application.Current.FindResource("StatePillTemplate");
            var pill = Assert.IsType<Border>(template.LoadContent());
            var labels = Assert.IsType<StackPanel>(pill.Child).Children.OfType<TextBlock>().ToArray();
            var glyphs = new HashSet<string>();
            foreach (var state in Enum.GetValues<RepoState>())
            {
                pill.DataContext = new ProjectOverview { RepoState = state };
                await Dispatcher.Yield(DispatcherPriority.Background);
                Assert.Equal(state == RepoState.HostedOnly ? "Hosted-only" : state.ToString(), labels[1].Text);
                Assert.False(string.IsNullOrWhiteSpace(labels[0].Text));
                Assert.True(glyphs.Add(labels[0].Text), $"Duplicate glyph for {state}");
            }

            pill.DataContext = new { RepoState = "Clean" };
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Equal("Unknown", labels[1].Text);
        });
}
