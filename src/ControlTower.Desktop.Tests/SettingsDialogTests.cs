using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Infrastructure.Configuration;

namespace ControlTower.Desktop.Tests;

[Collection("Dialogs")]
public sealed class SettingsDialogTests(DialogApplication app)
{
    [Fact]
    public Task StoreSelectionAndDismissal_PreserveOriginals() =>
        app.RunAsync(async () =>
        {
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
        });

    [Fact]
    public Task InvalidSettingsBlockUpdate_AndQueuedProgressCannotHideFailedLaunch() =>
        app.RunAsync(async () =>
        {
            var updates = new Updates();
            var check = new UpdateCheckResult(UpdateStatus.UpdateAvailable, "", "", "", "", 0, 0,
                "", "", "", UpdateProviderKind.PackagedRelease, CurrentVersion: "1.0", TargetVersion: "1.1");
            var valid = false;
            var dialog = new UpdateConfirmDialog(updates, check) { BeforeLaunch = () => valid };
            dialog.UpdateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(0, updates.Launches);
            Assert.True(dialog.UpdateButton.IsEnabled);
            valid = true;
            dialog.UpdateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Equal(1, updates.Launches);
            Assert.False(dialog.Confirmed);
            Assert.Equal("Offline", dialog.StatusText.Text);
            Assert.True(dialog.UpdateButton.IsEnabled);
            dialog.Close();
        });

    [Theory]
    [InlineData(UpdateStatus.DirtyTree, "stash")]
    [InlineData(UpdateStatus.NoUpstream, "upstream")]
    [InlineData(UpdateStatus.WrongBranch, "main")]
    [InlineData(UpdateStatus.Diverged, "diverged")]
    [InlineData(UpdateStatus.AheadOfOrigin, "2 local")]
    [InlineData(UpdateStatus.FetchFailed, "offline")]
    [InlineData(UpdateStatus.NotEligible, "unsupported")]
    [InlineData(UpdateStatus.UpToDate, "nothing to pull")]
    public Task BlockedSourceUpdates_ExplainWhyAndCannotLaunch(UpdateStatus status, string message) =>
        app.RunAsync(() =>
        {
            var updates = new Updates();
            var check = new UpdateCheckResult(status, "123456789abcdef", "", "", "main", 0, 2,
                "", "", "unsupported");
            var blocked = new UpdateConfirmDialog(updates, check);
            Assert.Equal("12345678", blocked.CurrentShaText.Text);
            Assert.Contains(message, blocked.StatusText.Text);
            Assert.False(blocked.UpdateButton.IsEnabled);
            blocked.UpdateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(0, updates.Launches);
            blocked.Close();
        });

    [Fact]
    public Task ClosingDuringUpdate_CancelsAndDiscardsLateResults() =>
        app.RunAsync(async () =>
        {
            var pending = new TaskCompletionSource<UpdateLaunchResult>();
            var updates = new Updates { Pending = pending.Task };
            var check = new UpdateCheckResult(UpdateStatus.UpdateAvailable, "", "", "", "", 0, 0,
                "", "", "", UpdateProviderKind.PackagedRelease);
            var dialog = new UpdateConfirmDialog(updates, check);
            dialog.UpdateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            dialog.UpdateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, updates.Launches);
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Contains("75%", dialog.StatusText.Text);
            dialog.Close();
            Assert.True(updates.Token.IsCancellationRequested);
            pending.SetResult(new UpdateLaunchResult(true, "", ""));
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.False(dialog.Confirmed);
        });

    [Fact]
    public Task LaunchEnvironment_RejectsInvalidFieldsAndAcceptsCorrectedTerminalDraft() =>
        app.RunAsync(() =>
        {
            var dialog = new LaunchEnvironmentDialog();
            void Reject(string reason)
            {
                dialog.OkButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Null(dialog.Result);
                Assert.Equal(Visibility.Visible, dialog.ErrorText.Visibility);
                Assert.Contains(reason, dialog.ErrorText.Text);
            }

            Reject("name");
            dialog.NameTextBox.Text = " Shell ";
            dialog.CommandTextBox.Text = "\"shell\"";
            Reject("double quotes");
            dialog.CommandTextBox.Text = " shell ";
            dialog.ArgumentsTextBox.Text = "one\ttwo";
            Reject("Arguments");
            dialog.ArgumentsTextBox.Text = " --option ";
            dialog.RemoteCommandTextBox.Text = "one\ttwo";
            Reject("Remote command");
            dialog.RemoteCommandTextBox.Text = " remote ";
            dialog.CopilotCompatibleCheckBox.IsChecked = true;

            var draft = dialog.BuildValidatedEntry();
            Assert.Equal("Shell", draft.Name);
            Assert.Equal("terminal", draft.Type);
            Assert.Equal("shell", draft.Command);
            Assert.Equal("--option", draft.Args);
            Assert.Equal("remote", draft.RemoteCommand);
            Assert.Equal("true", draft.CopilotCompatible);
            dialog.Close();
            Assert.Null(dialog.Result);
        });

    [Fact]
    public Task EditingAsEditor_DropsTerminalOptionsButPreservesIconAndOriginalSettings() =>
        app.RunAsync(() =>
        {
            var original = new LaunchEnvironmentOverride
            {
                Name = "Shell",
                Type = "terminal",
                Command = "shell",
                Icon = "custom.ico",
                RemoteCommand = "remote",
                CopilotCompatible = "true"
            };
            var dialog = new LaunchEnvironmentDialog(original);
            Assert.True(dialog.CopilotCompatibleCheckBox.IsChecked);
            dialog.TypeCombo.SelectedIndex = 1;
            Assert.Equal(Visibility.Collapsed, dialog.TerminalOptionsPanel.Visibility);
            var draft = dialog.BuildValidatedEntry();
            Assert.Equal("editor", draft.Type);
            Assert.Equal("custom.ico", draft.Icon);
            Assert.Null(draft.RemoteCommand);
            Assert.Null(draft.CopilotCompatible);
            Assert.Equal("terminal", original.Type);
            Assert.Equal("remote", original.RemoteCommand);
            Assert.Equal("true", original.CopilotCompatible);
            dialog.Close();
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
        public CancellationToken Token { get; private set; }
        public Task<UpdateLaunchResult>? Pending { get; init; }
        public UpdateProviderKind ProviderKind => UpdateProviderKind.PackagedRelease;
        public Task<UpdateCheckResult> CheckForUpdatesAsync(UpdateOptions options, CancellationToken ct) =>
            throw new InvalidOperationException();

        public Task<UpdateLaunchResult> LaunchUpdateAsync(UpdateCheckResult lastCheck, CancellationToken ct,
            IProgress<int>? progress = null)
        {
            Launches++;
            Token = ct;
            progress?.Report(75);
            return Pending ?? Task.FromResult(new UpdateLaunchResult(false, "", "Offline"));
        }
    }
}
