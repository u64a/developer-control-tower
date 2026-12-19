using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Infrastructure.Configuration;
using ControlTower.Infrastructure.Library;
using ControlTower.Infrastructure.Ssh;

namespace ControlTower.Tests;

public class LibraryPathContainmentTests
{
    [Theory]
    [InlineData("admin@server.invalid:/repo", "No SSH store")]
    [InlineData("User@server.invalid:/repo", "No SSH store")]
    [InlineData("user@@server.invalid:/repo", "recognised SSH path")]
    [InlineData("server.invalid:/repo", "Multiple SSH connections")]
    [InlineData("user@SERVER.invalid:/repo", "host key")]
    public void SshPreviewsAndCapture_RejectInvalidConnectionsBeforeReadingCredentials(string path, string reason)
    {
        var stores = new StoreProvider([
            new RepoStore { Type = "ssh", Host = "server.invalid", User = "user", CredentialTarget = "first" },
            new RepoStore { Type = "ssh", Host = "server.invalid", User = "other", CredentialTarget = "second" }
        ]);
        var credentials = new UnexpectedCredentials();
        var factory = new SshNetClientFactory(hostKeyPolicy: null);
        var transfer = new SshAssetTransferService(stores, credentials, factory);
        var capture = new AssetCaptureService(null!, stores, credentials, factory);
        var asset = new LibraryAsset { Id = "example" };
        var type = new AssetType { Id = "skill", Layout = AssetLayout.Folder };
        var index = new LibraryIndex { AssetTypes = [type] };
        using var root = new TempLibrary();
        var push = transfer.PreparePush(asset, type, root.Path, path);
        var pull = transfer.PreparePull(asset, type, root.Path, path);
        var result = capture.CaptureFromSsh(root.Path, index, asset.Id, type.Id, path, "skills", "project");
        Assert.False(result.Success);
        Assert.Contains(reason, result.Message);
        foreach (var preview in new[] { push, pull })
        {
            Assert.Empty(preview.Changes);
            Assert.Contains(reason, Assert.Single(preview.Warnings));
        }
        Assert.Empty(Directory.EnumerateFileSystemEntries(root.Path));
        Assert.Equal(0, credentials.Reads);
    }

    [Fact]
    public void ApplyPush_RequiresHostKeyPolicyEvenForAValidPreview()
    {
        using var root = new TempLibrary();
        var file = Path.Combine(root.Path, "example.txt");
        File.WriteAllText(file, "content");
        var plan = new AssetPushPlan
        {
            Asset = new LibraryAsset { AbsoluteRoot = root.Path },
            TargetRoot = "server.invalid:/repo",
            ResolvedTargetPath = "server.invalid:/repo/docs",
            RemoteIsWindows = false,
            Changes = [new FileChange
            {
                RelativePath = "example.txt", SourceAbsolutePath = file,
                TargetAbsolutePath = "/repo/docs/example.txt", Apply = true
            }]
        };
        var credentials = new UnexpectedCredentials();
        var stores = new StoreProvider([
            new RepoStore { Type = "ssh", Host = "server.invalid", User = "user", CredentialTarget = "first" }
        ]);
        var service = new SshAssetTransferService(stores, credentials, new SshNetClientFactory(null));
        var result = service.ApplyPush(plan);
        Assert.False(result.Success);
        Assert.Contains("host key", result.Message);
        Assert.Equal(0, credentials.Reads);
        Assert.Equal(0, result.FilesWritten);
    }

    private sealed class UnexpectedCredentials : ICredentialStore
    {
        public int Reads { get; private set; }
        public string GetPassword(string target) { Reads++; throw new InvalidOperationException(); }
        public void SetPassword(string target, string password) => throw new InvalidOperationException();
        public void DeletePassword(string target) => throw new InvalidOperationException();
    }

    private sealed class TempLibrary : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("dct-library-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    [Fact]
    public void MissingSshStore_BlocksBothPreviewDirectionsWithoutConnecting()
    {
        var service = new SshAssetTransferService(new StoreProvider([]), null!,
            new SshNetClientFactory(hostKeyPolicy: null));
        var asset = new LibraryAsset { Id = "example" };
        var type = new AssetType { Layout = AssetLayout.Folder };
        const string remote = "user@unconfigured.invalid:/repo";
        var push = service.PreparePush(asset, type, "", remote);
        var pull = service.PreparePull(asset, type, "", remote);
        foreach (var preview in new[] { push, pull })
        {
            Assert.Empty(preview.Changes);
            Assert.Contains("No SSH store configured", Assert.Single(preview.Warnings));
            Assert.False(service.ApplyPush(preview).Success);
        }
    }

    [Fact]
    public void ResolveRemoteTarget_PosixParentEscapeIsRejected()
    {
        var success = LibraryPathContainment.TryResolveRemoteTarget(
            "/srv/projects/demo",
            "../../.ssh",
            remoteIsWindows: false,
            out _,
            out var issue);

        Assert.False(success);
        Assert.Contains("escapes", issue, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResolveRemoteTarget_WindowsParentEscapeIsRejected()
    {
        var success = LibraryPathContainment.TryResolveRemoteTarget(
            @"D:\Projects\Demo",
            @"..\..",
            remoteIsWindows: true,
            out _,
            out var issue);

        Assert.False(success);
        Assert.Contains("escapes", issue, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false, "/etc")]
    [InlineData(false, @"\etc")]
    [InlineData(false, @"C:\Temp")]
    [InlineData(false, @"\\server\share")]
    [InlineData(true, "/Windows")]
    [InlineData(true, @"\Windows")]
    [InlineData(true, @"C:Temp")]
    [InlineData(true, @"C:\Temp")]
    [InlineData(true, @"\\server\share")]
    public void ResolveRemoteTarget_RootedDriveAndUncTargetsAreRejected(
        bool remoteIsWindows,
        string target)
    {
        var projectRoot = remoteIsWindows
            ? @"D:\Projects\Demo"
            : "/srv/projects/demo";

        var success = LibraryPathContainment.TryResolveRemoteTarget(
            projectRoot,
            target,
            remoteIsWindows,
            out _,
            out var issue);

        Assert.False(success);
        Assert.Contains("relative", issue, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(
        false,
        "/srv/work items/demo",
        "docs with spaces/./guides/../api",
        "/srv/work items/demo/docs with spaces/api")]
    [InlineData(
        true,
        @"D:\Work Items\Demo",
        @"docs with spaces\.\guides\..\api",
        @"D:\Work Items\Demo\docs with spaces\api")]
    public void ResolveRemoteTarget_ValidNestedTargetsAreNormalized(
        bool remoteIsWindows,
        string projectRoot,
        string target,
        string expected)
    {
        var success = LibraryPathContainment.TryResolveRemoteTarget(
            projectRoot,
            target,
            remoteIsWindows,
            out var resolved,
            out var issue);

        Assert.True(success, issue);
        Assert.Equal(expected, resolved);
    }

    [Fact]
    public void ValidateRemotePath_UsesDetectedOperatingSystemCaseRules()
    {
        Assert.True(LibraryPathContainment.TryValidateRemotePathWithinRoot(
            @"D:\Projects\Demo",
            @"d:\projects\demo\docs",
            remoteIsWindows: true,
            allowEqual: false,
            out _,
            out _));

        Assert.False(LibraryPathContainment.TryValidateRemotePathWithinRoot(
            "/srv/Projects/Demo",
            "/srv/projects/demo/docs",
            remoteIsWindows: false,
            allowEqual: false,
            out _,
            out _));
    }

    [Fact]
    public void ValidateRemotePath_RelativeRootDoesNotContainParentEscape()
    {
        Assert.False(LibraryPathContainment.TryValidateRemotePathWithinRoot(
            ".",
            "../.ssh",
            remoteIsWindows: false,
            allowEqual: false,
            out _,
            out _));
    }

    [Theory]
    [InlineData(@"docs\.. \outside")]
    [InlineData(@"docs\. \outside")]
    [InlineData(@"docs\folder.\file.txt")]
    [InlineData(@"docs\folder \file.txt")]
    [InlineData(@"docs\file.txt:stream")]
    [InlineData(@"docs\NUL.txt")]
    public void ResolveRemoteTarget_WindowsWin32AmbiguousSegmentsAreRejected(
        string target)
    {
        var success = LibraryPathContainment.TryResolveRemoteTarget(
            @"D:\Projects\Demo",
            target,
            remoteIsWindows: true,
            out _,
            out _);

        Assert.False(success);
    }

    [Fact]
    public void ResolveRemoteTarget_PosixDoesNotApplyWin32SegmentRules()
    {
        var success = LibraryPathContainment.TryResolveRemoteTarget(
            "/srv/projects/demo",
            "docs./file:stream",
            remoteIsWindows: false,
            out var resolved,
            out var issue);

        Assert.True(success, issue);
        Assert.Equal("/srv/projects/demo/docs./file:stream", resolved);
    }

    [Theory]
    [InlineData(@"D:\Projects\Demo\docs\.. \outside")]
    [InlineData(@"D:\Projects\Demo\docs\folder.\file.txt")]
    [InlineData(@"D:\Projects\Demo\docs\file.txt:stream")]
    [InlineData(@"\\?\D:\Projects\Demo\docs\file.txt")]
    [InlineData(@"\\.\D:\Projects\Demo\docs\file.txt")]
    [InlineData(@"\??\D:\Projects\Demo\docs\file.txt")]
    [InlineData(@"\Device\HarddiskVolume1\Projects\Demo\docs\file.txt")]
    public void ValidateRemotePath_WindowsUnsafeCanonicalFormsAreRejected(
        string candidate)
    {
        var success = LibraryPathContainment.TryValidateRemotePathWithinRoot(
            @"D:\Projects\Demo",
            candidate,
            remoteIsWindows: true,
            allowEqual: false,
            out _,
            out _);

        Assert.False(success);
    }

    [Fact]
    public void ApplyPush_RevalidatesRemoteContainmentBeforeConnecting()
    {
        var service = new SshAssetTransferService(
            storeProvider: null,
            credentialStore: null,
            sshClientFactory: new SshNetClientFactory(hostKeyPolicy: null));
        var plan = new AssetPushPlan
        {
            Asset = new LibraryAsset { AbsoluteRoot = @"C:\library\skills\demo" },
            TargetRoot = "host.example:/srv/projects/demo",
            ResolvedTargetPath = "host.example:/srv/projects/demo/assets",
            RemoteIsWindows = false,
        };
        plan.Changes.Add(new FileChange
        {
            RelativePath = "README.md",
            SourceAbsolutePath = @"C:\library\skills\demo\README.md",
            TargetAbsolutePath =
                "/srv/projects/demo/assets/../../.ssh/authorized_keys",
            Kind = FileChangeKind.New,
            Apply = true,
        });

        var result = service.ApplyPush(plan);

        Assert.False(result.Success);
        Assert.Contains("containment", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("outside", result.Message, StringComparison.OrdinalIgnoreCase);
    }
}
