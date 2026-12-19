using System.Windows.Controls;
using System.Windows.Data;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Desktop.ViewModels;

namespace ControlTower.Desktop.Tests;

public sealed class StoreEntryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstConnection_RetriesOnceAfterConfirmationAndIgnoresAClosedWindow(bool closeDuringRetry)
    {
        var attempts = 0;
        var active = true;
        var saved = new List<string>();
        var result = await SettingsWindow.TestStoreAsync(() =>
        {
            if (++attempts == 1) return SshResult.Fail("ssh/host-key-unconfirmed", "First connection");
            active = !closeDuringRetry;
            return SshResult.Ok();
        }, () => "fingerprint", value => value == "fingerprint",
            value => { saved.Add(value); return null!; }, () => active);

        Assert.Equal("fingerprint", Assert.Single(saved));
        Assert.Equal(2, attempts);
        if (closeDuringRetry) Assert.Null(result);
        else Assert.True(result.Success);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("fingerprint", false)]
    public async Task FirstConnection_NeverPersistsOrRetriesWithoutFingerprintAndConsent(string fingerprint, bool consent)
    {
        var attempts = 0;
        var result = await SettingsWindow.TestStoreAsync(() =>
        {
            attempts++;
            return SshResult.Fail("ssh/host-key-unconfirmed", "First connection");
        }, () => fingerprint, _ => consent, _ => throw new InvalidOperationException(), () => true);
        Assert.Null(result);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public Task SwitchingDrafts_KeepsEditsSeparateUntilSave() =>
        StaDispatcher.RunAsync(() =>
        {
            var original = RepoStoreDefaults.NewLocal("first");
            original.Root = "original";
            var first = new StoreEntry(original);
            var second = new StoreEntry(RepoStoreDefaults.NewSsh("second"))
            {
                Host = " host.invalid ", Root = "/repo", PortText = "2222"
            };
            var field = new TextBox { DataContext = first };
            field.SetBinding(TextBox.TextProperty, new Binding(nameof(StoreEntry.Root))
            {
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            });
            field.Text = " changed ";
            field.DataContext = second;
            Assert.Equal("/repo", field.Text);
            field.Text = "/updated";
            field.DataContext = first;
            Assert.Equal(" changed ", field.Text);
            Assert.Contains("changed", first.DisplayLabel);
            Assert.Equal("original", original.Root);

            Assert.True(StoreEntry.TryCapture([first, second], out var stores, out var error), error);
            Assert.Equal("changed", stores[0].Root);
            Assert.Equal("/updated", stores[1].Root);
            Assert.Equal("host.invalid", stores[1].Host);
            Assert.Equal(2222, stores[1].Port);
            second.Root = "/later";
            Assert.Equal("/updated", stores[1].Root);
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("abc")]
    public void InvalidPortOrDuplicateId_NeverProducesAPartialList(string port)
    {
        var local = new StoreEntry(RepoStoreDefaults.NewLocal("home")) { Root = "root" };
        var ssh = new StoreEntry(RepoStoreDefaults.NewSsh("work")) { Root = "/repo", Host = "host.invalid", PortText = port };
        Assert.False(StoreEntry.TryCapture([local, ssh], out var invalid, out var error));
        Assert.Contains("port", error);
        Assert.Empty(invalid);
        ssh.PortText = "22";
        ssh.Id = " HOME ";
        Assert.False(StoreEntry.TryCapture([local, ssh], out var duplicate, out error));
        Assert.Contains("unique", error);
        Assert.Empty(duplicate);
    }
}
