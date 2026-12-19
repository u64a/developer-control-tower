using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ControlTower.Core.Contracts;
using ControlTower.Infrastructure.FileSystem;

namespace ControlTower.Tests;

/// <summary>
/// Tests for the local→local leg of <see cref="RelocateFileTransfer"/>
/// (the only leg that runs without a real SSH server). They exercise
/// recursive copy, path-traversal rejection, large-file skipping, and
/// the SSH→SSH guard.
/// </summary>
public class RelocateFileTransferTests : IDisposable
{
    private readonly string _root;

    public RelocateFileTransferTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ctrelocate-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { /* best-effort cleanup */ }
    }

    [Fact]
    public async Task CopyDirectory_LocalToLocal_CopiesAllFilesRecursively()
    {
        var src = Path.Combine(_root, "src");
        var dst = Path.Combine(_root, "dst");
        Directory.CreateDirectory(Path.Combine(src, ".controltower", "nested"));
        File.WriteAllText(Path.Combine(src, ".controltower", "project.yml"), "id: sample\n");
        File.WriteAllText(Path.Combine(src, ".controltower", "nested", "child.txt"), "x");

        var sut = new RelocateFileTransfer();
        var result = await sut.CopyDirectoryAsync(
            new RelocateEndpoint { IsSsh = false, LocalPath = src },
            new RelocateEndpoint { IsSsh = false, LocalPath = dst },
            ".controltower",
            long.MaxValue,
            CancellationToken.None);

        Assert.True(result.Success, "Expected copy to succeed: " + result.ErrorMessage);
        Assert.Equal(2, result.FilesCopied);
        Assert.True(File.Exists(Path.Combine(dst, ".controltower", "project.yml")));
        Assert.True(File.Exists(Path.Combine(dst, ".controltower", "nested", "child.txt")));
    }

    [Fact]
    public async Task CopyFiles_SkipsEntriesInsideTheGitDirectory()
    {
        var src = Path.Combine(_root, "src");
        var dst = Path.Combine(_root, "dst");
        Directory.CreateDirectory(Path.Combine(src, ".git", "hooks"));
        Directory.CreateDirectory(dst);
        File.WriteAllText(Path.Combine(src, ".git", "config"), "[core]\n\tfsmonitor = calc\n");
        File.WriteAllText(Path.Combine(src, ".git", "hooks", "post-checkout"), "#!/bin/sh\n");
        File.WriteAllText(Path.Combine(src, ".env"), "KEY=value\n");

        var result = await new RelocateFileTransfer().CopyFilesAsync(
            new RelocateEndpoint { IsSsh = false, LocalPath = src },
            new RelocateEndpoint { IsSsh = false, LocalPath = dst },
            new[] { ".git/config", @".GIT\hooks\post-checkout", ".env" },
            long.MaxValue,
            CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, result.FilesCopied);
        Assert.True(File.Exists(Path.Combine(dst, ".env")));
        Assert.False(Directory.Exists(Path.Combine(dst, ".git")));
    }

    [Fact]
    public async Task CopyDirectory_RefusesSshToSsh()
    {
        var sut = new RelocateFileTransfer();
        var result = await sut.CopyDirectoryAsync(
            new RelocateEndpoint { IsSsh = true, Host = "h1", User = "u", Password = "p", RemotePath = "/a" },
            new RelocateEndpoint { IsSsh = true, Host = "h2", User = "u", Password = "p", RemotePath = "/b" },
            ".controltower",
            long.MaxValue,
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("SSH→SSH", result.ErrorMessage);
    }

    [Fact]
    public async Task CopyDirectory_LocalToSshWithoutPolicy_FailsClosed()
    {
        var src = Path.Combine(_root, "src");
        Directory.CreateDirectory(src);

        var sut = new RelocateFileTransfer();
        var result = await sut.CopyDirectoryAsync(
            new RelocateEndpoint { IsSsh = false, LocalPath = src },
            new RelocateEndpoint
            {
                IsSsh = true,
                Host = "host",
                User = "user",
                Password = "password",
                RemotePath = "/destination",
            },
            string.Empty,
            long.MaxValue,
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("No host-key policy is configured", result.ErrorMessage);
    }

    [Fact]
    public async Task CopyDirectory_LocalToLocal_SkipsFilesOverSizeCap()
    {
        var src = Path.Combine(_root, "src");
        var dst = Path.Combine(_root, "dst");
        Directory.CreateDirectory(Path.Combine(src, "data"));
        File.WriteAllText(Path.Combine(src, "data", "small.txt"), "ok");
        File.WriteAllBytes(Path.Combine(src, "data", "big.bin"), new byte[2 * 1024 * 1024]);

        var sut = new RelocateFileTransfer();
        var result = await sut.CopyDirectoryAsync(
            new RelocateEndpoint { IsSsh = false, LocalPath = src },
            new RelocateEndpoint { IsSsh = false, LocalPath = dst },
            "data",
            maxFileBytes: 1 * 1024 * 1024,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(1, result.FilesCopied);
        Assert.Equal(1, result.FilesSkipped);
        Assert.Single(result.Warnings);
        Assert.True(File.Exists(Path.Combine(dst, "data", "small.txt")));
        Assert.False(File.Exists(Path.Combine(dst, "data", "big.bin")));
    }

    [Fact]
    public async Task CopyFiles_LocalToLocal_CopiesListAndIgnoresPathTraversal()
    {
        var src = Path.Combine(_root, "src");
        var dst = Path.Combine(_root, "dst");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);
        File.WriteAllText(Path.Combine(src, "ok.txt"), "ok");

        var attackTarget = Path.Combine(_root, "ATTACK.txt");
        File.WriteAllText(attackTarget, "should never be written");

        var sut = new RelocateFileTransfer();
        var result = await sut.CopyFilesAsync(
            new RelocateEndpoint { IsSsh = false, LocalPath = src },
            new RelocateEndpoint { IsSsh = false, LocalPath = dst },
            new[] { "ok.txt", "../ATTACK.txt", "/absolute/no.txt" },
            long.MaxValue,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(1, result.FilesCopied);
        Assert.True(File.Exists(Path.Combine(dst, "ok.txt")));
        // The pre-existing attack target must not have been overwritten by
        // the traversal entry (it would have ended up with "ok" content if
        // the guard had been bypassed).
        Assert.Equal("should never be written", File.ReadAllText(attackTarget));
    }

    [Fact]
    public void Download_InterruptedBeforePublishPreservesOriginalAndCanRetry()
    {
        var path = Path.Combine(_root, "existing.txt");
        File.WriteAllText(path, "original");
        Assert.Throws<IOException>(() => RelocateFileTransfer.WriteDownload(path, stream =>
        {
            stream.WriteByte(1);
            throw new IOException("disconnected");
        }, default));
        Assert.Equal("original", File.ReadAllText(path));

        using var cancellation = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => RelocateFileTransfer.WriteDownload(path, stream =>
        {
            stream.WriteByte(2);
            cancellation.Cancel();
        }, cancellation.Token));
        Assert.Equal("original", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(_root));
        RelocateFileTransfer.WriteDownload(path, stream => stream.WriteByte(3), default);
        Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task CopyFiles_LaterFailureKeepsCompletedCountsAndSkipsOversizedAndRootedEntries()
    {
        var src = Directory.CreateDirectory(Path.Combine(_root, "src")).FullName;
        var dst = Directory.CreateDirectory(Path.Combine(_root, "dst")).FullName;
        Directory.CreateDirectory(Path.Combine(src, "nested"));
        File.WriteAllText(Path.Combine(src, "nested", "file"), "ok");
        File.WriteAllText(Path.Combine(src, "large"), "large");
        File.WriteAllText(Path.Combine(src, "first"), "ok");
        File.WriteAllText(Path.Combine(src, "rooted"), "x");
        File.WriteAllText(Path.Combine(dst, "nested"), "existing");
        var result = await new RelocateFileTransfer().CopyFilesAsync(
            new() { LocalPath = src }, new() { LocalPath = dst },
            ["missing", "/rooted", "first", "large", "nested/file"], 2, default);
        Assert.False(result.Success);
        Assert.NotEmpty(result.ErrorMessage);
        Assert.Equal(1, result.FilesCopied);
        Assert.Equal(2, result.BytesCopied);
        Assert.Equal(1, result.FilesSkipped);
        Assert.Single(result.Warnings);
        Assert.Equal("ok", File.ReadAllText(Path.Combine(dst, "first")));
        Assert.Equal("existing", File.ReadAllText(Path.Combine(dst, "nested")));
        Assert.False(File.Exists(Path.Combine(dst, "rooted")));
    }

    [Fact]
    public async Task CopyFiles_OverwritesExistingDestination()
    {
        var src = Path.Combine(_root, "src");
        var dst = Path.Combine(_root, "dst");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);
        File.WriteAllText(Path.Combine(src, "a.txt"), "new content");
        File.WriteAllText(Path.Combine(dst, "a.txt"), "stale content");

        var sut = new RelocateFileTransfer();
        var result = await sut.CopyFilesAsync(
            new RelocateEndpoint { IsSsh = false, LocalPath = src },
            new RelocateEndpoint { IsSsh = false, LocalPath = dst },
            new[] { "a.txt" },
            long.MaxValue,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("new content", File.ReadAllText(Path.Combine(dst, "a.txt")));
    }
}
