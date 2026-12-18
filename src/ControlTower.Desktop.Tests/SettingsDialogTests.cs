using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;

namespace ControlTower.Desktop.Tests;

[CollectionDefinition("Settings application", DisableParallelization = true)]
public sealed class SettingsApplicationCollection { }

[Collection("Settings application")]
public sealed class SettingsDialogTests
{
    [Fact]
    public Task StoreSelectionAndDismissal_PreserveOriginalsAndInvalidSettingsBlockUpdate() =>
        StaDispatcher.RunAsync(async () =>
        {
            // Use the compiled dialogs without starting the desktop session or showing a window.
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            try
            {
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("/ControlTower.Desktop;component/Themes/Typography.xaml", UriKind.Relative)
                });
                foreach (var key in new[] { "BaseWindowStyle", "CardBorderStyle", "InsetCardBorderStyle",
                    "DestructiveButtonStyle", "PrimaryButtonStyle", "CaptionButtonStyle", "CloseCaptionButtonStyle" })
                    app.Resources[key] = new Style();
                app.Resources["SecondaryTextBrush"] = Brushes.Gray;
                app.Resources["WarningBrush"] = Brushes.Orange;

                var first = RepoStoreDefaults.NewLocal("first");
                first.Root = "one";
                var second = RepoStoreDefaults.NewSsh("second");
                second.Root = "/two";
                second.Host = "server.invalid";
                var updates = new Updates();
                var settings = new SettingsWindow([first, second], new EmptyCredentials(), null!, "", updateService: updates);
                settings.StoreListBox.SelectedIndex = 0;
                await Dispatcher.Yield(DispatcherPriority.Background);
                Assert.Equal("one", settings.StoreRootTextBox.Text);
                settings.StoreRootTextBox.Text = "edited";
                settings.StoreListBox.SelectedIndex = 1;
                await Dispatcher.Yield(DispatcherPriority.Background);
                Assert.Equal("/two", settings.StoreRootTextBox.Text);
                settings.StorePortTextBox.Text = "65536";
                settings.TestConnectionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Contains("Port must be", settings.CredentialStatusText.Text);
                settings.StorePortTextBox.Text = "2222";
                settings.TestConnectionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Contains("No password", settings.CredentialStatusText.Text);
                settings.SshPasswordBox.Password = "unsaved";
                settings.StoreListBox.SelectedIndex = 0;
                await Dispatcher.Yield(DispatcherPriority.Background);
                Assert.Equal("edited", settings.StoreRootTextBox.Text);
                Assert.Empty(settings.SshPasswordBox.Password);
                settings.StoreListBox.SelectedIndex = 1;
                await Dispatcher.Yield(DispatcherPriority.Background);
                Assert.Equal("2222", settings.StorePortTextBox.Text);
                settings.Close();
                Assert.False(settings.Saved);
                Assert.Null(settings.ResultStores);
                Assert.Equal("one", first.Root);
                Assert.Equal("/two", second.Root);
                Assert.NotEqual(2222, second.Port);

                var check = new UpdateCheckResult(UpdateStatus.UpdateAvailable, "", "", "", "", 0, 0,
                    "", "", "", UpdateProviderKind.PackagedRelease, CurrentVersion: "1.0", TargetVersion: "1.1");
                var valid = false;
                var dialog = new UpdateConfirmDialog(updates, check) { BeforeLaunch = () => valid };
                dialog.UpdateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(0, updates.Launches);
                Assert.True(dialog.UpdateButton.IsEnabled);
                valid = true;
                dialog.UpdateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(1, updates.Launches);
                Assert.False(dialog.Confirmed);
                dialog.Close();

                var blocked = new UpdateConfirmDialog(updates, check with
                {
                    Provider = UpdateProviderKind.SourceRepository, Status = UpdateStatus.DirtyTree,
                    CurrentSha = "123456789abcdef"
                });
                Assert.Equal("12345678", blocked.CurrentShaText.Text);
                Assert.False(blocked.UpdateButton.IsEnabled);
                blocked.UpdateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(1, updates.Launches);
                blocked.Close();
            }
            finally
            {
                app.Shutdown();
            }
        });

    private sealed class EmptyCredentials : ICredentialStore
    {
        public string GetPassword(string target) => string.Empty;
        public void SetPassword(string target, string password) => throw new InvalidOperationException();
        public void DeletePassword(string target) => throw new InvalidOperationException();
    }

    private sealed class Updates : IUpdateService
    {
        public int Launches { get; private set; }
        public UpdateProviderKind ProviderKind => UpdateProviderKind.PackagedRelease;
        public Task<UpdateCheckResult> CheckForUpdatesAsync(UpdateOptions options, CancellationToken ct) =>
            throw new InvalidOperationException();

        public Task<UpdateLaunchResult> LaunchUpdateAsync(UpdateCheckResult lastCheck, CancellationToken ct,
            IProgress<int>? progress = null)
        {
            Launches++;
            return Task.FromResult(new UpdateLaunchResult(false, "", "Offline"));
        }
    }
}
