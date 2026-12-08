using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using ControlTower.Core.Models;
using ControlTower.Core.Validation;
using ControlTower.Infrastructure.Configuration;
using ControlTower.Infrastructure.Launch;
using ControlTower.Infrastructure.Library;

namespace ControlTower.Tests;

/// <summary>
/// Values that originate outside this machine (remote file names, remote
/// file lists) or outside the app (folder names) must not be able to redirect
/// a write or end a quoted literal.
/// </summary>
public class UntrustedInputTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ct-untrusted-" + Guid.NewGuid().ToString("N"));

    public UntrustedInputTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    // ------------------------------------------------ SFTP capture file names

    [Theory]
    [InlineData("notes.md")]
    [InlineData(".hidden")]
    [InlineData("name with spaces.txt")]
    public void ResolveCaptureTarget_PlainName_StaysDirectlyInsideTheRoot(string name)
    {
        var target = AssetCaptureService.ResolveCaptureTarget(_root, name);

        Assert.Equal(Path.Combine(Path.GetFullPath(_root), name), target);
    }

    [Theory]
    [InlineData(@"..\..\outside.cmd")]
    [InlineData(@"sub\file.txt")]
    [InlineData("sub/file.txt")]
    [InlineData(@"C:\Windows\Temp\x.cmd")]
    [InlineData("C:x.cmd")]
    [InlineData("file.txt:stream")]
    [InlineData("..")]
    [InlineData(".. ")]
    [InlineData("asset.yml.")]
    [InlineData("trailing ")]
    [InlineData("NUL")]
    [InlineData("")]
    public void ResolveCaptureTarget_NameThatCouldLeaveTheRoot_IsRefused(string name)
    {
        Assert.Throws<InvalidOperationException>(() => AssetCaptureService.ResolveCaptureTarget(_root, name));
    }

    // ------------------------------------------------------ .git path guards

    [Theory]
    [InlineData(".git/config", true)]
    [InlineData(@".git\hooks\post-checkout", true)]
    [InlineData(".GIT/config", true)]
    [InlineData(".git./config", true)]
    [InlineData(".git /config", true)]
    [InlineData(".git::$INDEX_ALLOCATION/config", true)]
    [InlineData("GIT~1/config", true)]
    [InlineData("vendor/lib/.git/config", true)]
    [InlineData(".git", true)]
    [InlineData(".gitignore", false)]
    [InlineData(".github/workflows/ci.yml", false)]
    [InlineData("src/.gitkeep", false)]
    [InlineData("docs/git/notes.md", false)]
    [InlineData(".env", false)]
    public void GitMetadataPath_Contains(string path, bool expected)
    {
        Assert.Equal(expected, GitMetadataPath.Contains(path));
    }

    // ------------------------------------------------- PowerShell quoting

    [Theory]
    [InlineData("plain", "'plain'")]
    [InlineData("it's", "'it''s'")]
    [InlineData("a\u2018b\u2019c\u201Ad\u201Be", "'a\u2018\u2018b\u2019\u2019c\u201A\u201Ad\u201B\u201Be'")]
    [InlineData(null, "''")]
    public void PowerShellQuoting_DoublesEveryCharacterThatEndsALiteral(string? value, string expected)
    {
        Assert.Equal(expected, PowerShellQuoting.SingleQuote(value!));
    }

    [Fact]
    public void TerminalLaunch_FolderNameWithTypographicQuotes_StaysInsideTheLiteral()
    {
        var path = Path.Combine(_root, "x\u2019; Write-Output INJECTED; \u2019");
        Directory.CreateDirectory(path);
        var project = new ProjectDefinition { Id = "p1", DisplayName = "P", ProjectRootPath = path };
        project.Locations.LocalPath = path;
        project.Launch.Environment = LaunchEnvironmentCatalog.CopilotCliId;

        ProcessStartInfo? started = null;
        var result = new WindowsLaunchService(new ToolSettings(), info => started = info)
            .Launch(project, LaunchTargetKind.Code);

        Assert.True(result.Success);
        const string marker = "-EncodedCommand ";
        var arguments = started!.Arguments;
        var script = Encoding.Unicode.GetString(
            Convert.FromBase64String(arguments.Substring(arguments.IndexOf(marker, StringComparison.Ordinal) + marker.Length).Trim()));
        Assert.Contains("x\u2019\u2019; Write-Output INJECTED; \u2019\u2019'; & 'copilot'", script);
    }
}
