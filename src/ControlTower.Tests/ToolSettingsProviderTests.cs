using System;
using System.IO;
using System.Linq;
using ControlTower.Infrastructure.Configuration;

namespace ControlTower.Tests;

public class ToolSettingsProviderTests
{
    [Fact]
    public void Layers_ReplaceStoresByIdButMergeLaunchFieldsAndPreserveBuiltIns()
    {
        var temp = Directory.CreateTempSubdirectory("ct-layers-");
        try
        {
            var global = Path.Combine(temp.FullName, "global.yml");
            var local = Path.Combine(temp.FullName, "local.yml");
            File.WriteAllText(global, """
            stores:
              work: {type: ssh, root: /projects, host: old.invalid, user: old, port: 2222}
              tools: {root: tools}
            launch:
              default_environment: custom
              environments:
                custom: {name: Custom, command: tool, args: --global}
                vscode: {args: --reuse-window}
            """);
            File.WriteAllText(local, """
            stores:
              WORK: {root: here}
              tools: {type: unsupported}
              ' ': {type: local}
              remote: {type: SSH, host: new.invalid, port: 2200, root: /src}
            launch:
              environments:
                CUSTOM: {args: --local}
                vscode: {type: invalid}
            """);

            var settings = new ToolSettings();
            ToolSettingsProvider.ApplySettingsFile(settings, global);
            ToolSettingsProvider.ApplySettingsFile(settings, local);
            var catalog = ToolSettingsProvider.BuildLaunchCatalog(settings);

            Assert.Equal(new[] { "WORK", "tools", "remote" }, settings.Stores.Select(s => s.Id));
            var replaced = settings.Stores[0];
            Assert.Equal("local", replaced.Type);
            Assert.Equal("here", replaced.Root);
            Assert.Empty(replaced.Host);
            Assert.Empty(replaced.User);
            Assert.Equal("tools", settings.Stores[1].Root);
            Assert.Equal("new.invalid", settings.Stores[2].Host);
            Assert.Equal(2200, settings.Stores[2].Port);
            Assert.Equal("custom", catalog.DefaultId);
            Assert.Equal("tool", catalog.Resolve(null).Command);
            Assert.Equal("--local", catalog.Resolve(null).Arguments);
            Assert.True(catalog.Find("vscode")!.IsBuiltIn);
            Assert.Empty(catalog.Find("vscode")!.Arguments);
            Assert.Equal("settings/launch/invalid-type", Assert.Single(settings.Issues).Code);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void Load_LibraryPathOutsideAllowedRoots_RaisesIssueAndFallsBack()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ct-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var settingsFile = Path.Combine(tempDir, "settings.yml");
        try
        {
            // C:\NotAUserDir is not under LocalAppData / RoamingAppData /
            // UserProfile / OneDrive, so the provider must refuse it.
            File.WriteAllText(settingsFile, @"library:
  path: C:\NotAUserDir\library
");

            var provider = new ToolSettingsProvider();
            var settings = provider.Load(settingsFile);

            Assert.Equal(string.Empty, settings.LibraryPath);
            Assert.Contains(settings.Issues, i => i.Code == "settings/path/outside-allowed-roots");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void Load_LibraryPathInsideUserProfile_Accepted()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ct-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var settingsFile = Path.Combine(tempDir, "settings.yml");
        try
        {
            // Pick a path that's guaranteed to be inside the user profile.
            var allowed = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DeveloperControlTower",
                "library");

            // Single-quoted YAML treats backslashes literally, so we write
            // the path verbatim without escaping.
            File.WriteAllText(settingsFile, $"library:\n  path: '{allowed}'\n");

            var provider = new ToolSettingsProvider();
            var settings = provider.Load(settingsFile);

            Assert.Equal(allowed, settings.LibraryPath);
            Assert.DoesNotContain(settings.Issues, i => i.Code == "settings/path/outside-allowed-roots");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void Load_SshConfigPathOutsideAllowedRoots_RaisesIssue()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ct-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var settingsFile = Path.Combine(tempDir, "settings.yml");
        try
        {
            File.WriteAllText(settingsFile, @"tooling:
  ssh_config_path: C:\Windows\Temp\config
");
            var provider = new ToolSettingsProvider();
            var settings = provider.Load(settingsFile);

            Assert.Equal(string.Empty, settings.SshConfigPath);
            Assert.Contains(settings.Issues, i => i.Code == "settings/path/outside-allowed-roots");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void Load_ArchiveStorageRootMissing_UsesProfileDefault()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ct-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var settingsFile = Path.Combine(tempDir, "settings.yml");
        try
        {
            File.WriteAllText(settingsFile, "kind: developer-control-tower/settings\nschema_version: 0\n");

            var provider = new ToolSettingsProvider();
            var settings = provider.Load(settingsFile);
            var expectedDefault = Path.GetFullPath(ArchiveStorageRootResolver.GetDefaultRoot());

            Assert.True(settings.ArchiveStorageRootIsValid);
            Assert.Equal(string.Empty, settings.ConfiguredArchiveStorageRootPath);
            Assert.Equal(expectedDefault, settings.ArchiveStorageRootPath);
            Assert.DoesNotContain(settings.Issues, i => i.Code == "settings/path/outside-allowed-roots");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void Load_ArchiveStorageRootWhitespace_UsesProfileDefault()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ct-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var settingsFile = Path.Combine(tempDir, "settings.yml");
        try
        {
            File.WriteAllText(settingsFile, "archive:\n  storage_root: '   '\n");

            var provider = new ToolSettingsProvider();
            var settings = provider.Load(settingsFile);
            var expectedDefault = Path.GetFullPath(ArchiveStorageRootResolver.GetDefaultRoot());

            Assert.True(settings.ArchiveStorageRootIsValid);
            Assert.Equal(string.Empty, settings.ConfiguredArchiveStorageRootPath);
            Assert.Equal(expectedDefault, settings.ArchiveStorageRootPath);
            Assert.DoesNotContain(settings.Issues, i => i.Code == "settings/path/outside-allowed-roots");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void Load_ArchiveStorageRootInsideAllowedRoots_Accepted()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ct-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var settingsFile = Path.Combine(tempDir, "settings.yml");
        try
        {
            var configured = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DeveloperControlTower",
                "archive-custom");
            File.WriteAllText(settingsFile, $"archive:\n  storage_root: '{configured}'\n");

            var provider = new ToolSettingsProvider();
            var settings = provider.Load(settingsFile);
            var expected = Path.GetFullPath(configured);

            Assert.True(settings.ArchiveStorageRootIsValid);
            Assert.Equal(expected, settings.ConfiguredArchiveStorageRootPath);
            Assert.Equal(expected, settings.ArchiveStorageRootPath);
            Assert.DoesNotContain(settings.Issues, i => i.Code == "settings/path/outside-allowed-roots");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void Load_ArchiveStorageRootOutsideUserRoots_Accepted()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ct-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var settingsFile = Path.Combine(tempDir, "settings.yml");
        try
        {
            var configured = @"C:\GitHub\Archive";
            File.WriteAllText(settingsFile, $"archive:\n  storage_root: '{configured}'\n");

            var provider = new ToolSettingsProvider();
            var settings = provider.Load(settingsFile);
            var expected = Path.GetFullPath(configured);

            Assert.True(settings.ArchiveStorageRootIsValid);
            Assert.Equal(expected, settings.ConfiguredArchiveStorageRootPath);
            Assert.Equal(expected, settings.ArchiveStorageRootPath);
            Assert.DoesNotContain(settings.Issues, i => i.Code == "settings/archive/storage-root-invalid");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void Load_ArchiveStorageRootUnsafeNetworkPath_DisablesArchiveSyncUntilFixed()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ct-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var settingsFile = Path.Combine(tempDir, "settings.yml");
        try
        {
            var configured = @"\\server\share\archive";
            File.WriteAllText(settingsFile, $"archive:\n  storage_root: '{configured}'\n");

            var provider = new ToolSettingsProvider();
            var settings = provider.Load(settingsFile);

            Assert.False(settings.ArchiveStorageRootIsValid);
            Assert.Equal(configured, settings.ConfiguredArchiveStorageRootPath);
            Assert.Equal(string.Empty, settings.ArchiveStorageRootPath);
            Assert.Contains(settings.Issues, i => i.Code == "settings/archive/storage-root-invalid");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void Load_MalformedYamlWithEarlierValidArchiveSetting_DisablesArchiveSync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ct-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var settingsFile = Path.Combine(tempDir, "settings.yml");
        try
        {
            var validRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DeveloperControlTower",
                "archive-valid-first");
            File.WriteAllText(
                settingsFile,
                "archive:\n" +
                $"  storage_root: '{validRoot}'\n" +
                "launch:\n" +
                "  default_environment: \"unterminated\n");

            var provider = new ToolSettingsProvider();
            var settings = provider.Load(settingsFile);

            Assert.False(settings.ArchiveStorageRootIsValid);
            Assert.Equal(string.Empty, settings.ArchiveStorageRootPath);
            Assert.Contains(settings.Issues, i => i.Code == "settings/yaml/malformed");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void Load_AfterMalformedConfigIsCorrected_ArchiveSyncRecovers()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ct-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var settingsFile = Path.Combine(tempDir, "settings.yml");
        try
        {
            File.WriteAllText(settingsFile, "archive:\n  storage_root: \"unterminated\n");

            var provider = new ToolSettingsProvider();
            var broken = provider.Load(settingsFile);
            Assert.False(broken.ArchiveStorageRootIsValid);
            Assert.Equal(string.Empty, broken.ArchiveStorageRootPath);
            Assert.Contains(broken.Issues, i => i.Code == "settings/yaml/malformed");

            File.WriteAllText(settingsFile, "kind: developer-control-tower/settings\nschema_version: 0\n");
            var recovered = provider.Load(settingsFile);
            var expectedDefault = Path.GetFullPath(ArchiveStorageRootResolver.GetDefaultRoot());

            Assert.True(recovered.ArchiveStorageRootIsValid);
            Assert.Equal(string.Empty, recovered.ConfiguredArchiveStorageRootPath);
            Assert.Equal(expectedDefault, recovered.ArchiveStorageRootPath);
            Assert.DoesNotContain(recovered.Issues, i => i.Code == "settings/yaml/malformed");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }
}
