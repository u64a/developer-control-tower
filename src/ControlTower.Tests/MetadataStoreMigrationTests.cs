using System;
using System.IO;
using ControlTower.Infrastructure.Registration;
using Xunit;

namespace ControlTower.Tests;

/// <summary>
/// Covers the one-time move of per-project metadata out of repos and into the
/// central config stub. The migration is best-effort, idempotent, and never
/// rewrites the portfolio file.
/// </summary>
public class MetadataStoreMigrationTests
{
    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ct-mig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void Run_MovesInRepoMetadataToStub_AndLeavesRepoCopy()
    {
        var configRoot = NewTempDir();
        try
        {
            var repo = Path.Combine(configRoot, "repos", "alpha");
            Directory.CreateDirectory(Path.Combine(repo, ".controltower"));
            File.WriteAllText(Path.Combine(repo, ".controltower", "project.yml"), "id: alpha\n");
            File.WriteAllText(Path.Combine(repo, ".controltower", "product-map.yml"), "nodes: []\n");

            var portfolioPath = Path.Combine(configRoot, "portfolio.yml");
            File.WriteAllText(portfolioPath,
                "schema_version: 0\nprojects:\n  - id: alpha\n    path: '" + repo + "'\n");

            var result = new MetadataStoreMigration(portfolioPath, null).Run();

            Assert.Equal(1, result.Migrated);

            var stubCt = Path.Combine(configRoot, "portfolio-projects", "alpha", ".controltower");
            Assert.True(File.Exists(Path.Combine(stubCt, "project.yml")), "project.yml should now be in the stub");
            Assert.True(File.Exists(Path.Combine(stubCt, "product-map.yml")), "product-map.yml should be copied too");

            // In-repo copy is LEFT in place (user choice: non-destructive).
            Assert.True(File.Exists(Path.Combine(repo, ".controltower", "project.yml")));

            // Idempotent: a second run migrates nothing.
            var second = new MetadataStoreMigration(portfolioPath, null).Run();
            Assert.Equal(0, second.Migrated);
            Assert.Equal(1, second.Skipped);
        }
        finally
        {
            Directory.Delete(configRoot, true);
        }
    }

    [Theory]
    [InlineData(true, "launch", "copilot_autostart")]
    [InlineData(true, "!!str launch", "copilot_autostart")]
    [InlineData(true, "launch", "!!str copilot_autostart")]
    [InlineData(false, "launch", "copilot_autostart")]
    public void Run_ImportsDescriptiveMetadataWithoutMachineSettings(bool git, string launchKey, string autostartKey)
    {
        var configRoot = NewTempDir();
        try
        {
            var repo = Path.Combine(configRoot, "repos", "gamma");
            Directory.CreateDirectory(Path.Combine(repo, ".controltower"));
            if (git) Directory.CreateDirectory(Path.Combine(repo, ".git"));
            File.WriteAllText(Path.Combine(repo, ".controltower", "project.yml"), string.Join("\n", new[]
            {
                "id: gamma",
                "display_name: 'Gamma: the project'",
                "group: Archive",
                "locations:",
                "  remote_url: https://example.org/org/gamma",
                "  ssh_target: example.org:/repos/gamma",
                "  local_path: other",
                launchKey + ":",
                "  vscode_local: other",
                "  vscode_ssh: other",
                "  github: https://github.com/org/gamma",
                "  environment: copilot-cli",
                "  " + autostartKey + ":",
                "    enabled: true",
                "    yolo: true",
                "  vscode_maintenance:",
                "    update_vscode: true",
                "docs:",
                "  - id: readme",
                "    url: README.md",
                ""
            }));

            var portfolioPath = Path.Combine(configRoot, "portfolio.yml");
            File.WriteAllText(portfolioPath,
                "schema_version: 0\nprojects:\n  - id: gamma\n    path: '" + repo + "'\n");

            Assert.Equal(1, new MetadataStoreMigration(portfolioPath, null).Run().Migrated);

            var stub = Path.Combine(configRoot, "portfolio-projects", "gamma");
            var loaded = new ControlTower.Infrastructure.Yaml.ProjectYamlProvider(configRoot).LoadProject(repo, stub);
            Assert.Empty(loaded.Issues);
            Assert.Equal("Gamma: the project", loaded.Project.DisplayName);
            Assert.Equal("https://github.com/org/gamma", loaded.Project.Launch.GitHub);
            Assert.Single(loaded.Project.Docs);
            Assert.True(string.IsNullOrEmpty(loaded.Project.Launch.Environment));
            Assert.True(loaded.Project.Launch.CopilotAutostart.IsDefault);
            Assert.True(loaded.Project.Launch.VsCodeMaintenance.IsDefault);
            Assert.Empty(loaded.Project.Group);
            Assert.Empty(loaded.Project.Locations.RemoteUrl);
            Assert.Empty(loaded.Project.Locations.SshTarget);
            Assert.Empty(loaded.Project.Launch.VsCodeSsh);
            Assert.Equal(repo, loaded.Project.Locations.LocalPath);
            Assert.Equal(repo, loaded.Project.Launch.VsCodeLocal);
            Assert.DoesNotContain("copilot_autostart", File.ReadAllText(loaded.Project.MetadataPath));
        }
        finally
        {
            Directory.Delete(configRoot, true);
        }
    }

    [Fact]
    public void Run_MalformedMetadataDoesNotLeaveATrustedCopy()
    {
        var configRoot = NewTempDir();
        try
        {
            var repo = Path.Combine(configRoot, "repos", "alpha");
            Directory.CreateDirectory(Path.Combine(repo, ".controltower"));
            File.WriteAllText(Path.Combine(repo, ".controltower", "project.yml"), "id: alpha\nlaunch: [");
            var portfolio = Path.Combine(configRoot, "portfolio.yml");
            File.WriteAllText(portfolio, $"projects:\n  - id: alpha\n    path: '{repo}'\n");

            Assert.Equal(1, new MetadataStoreMigration(portfolio, null).Run().Failed);
            Assert.False(File.Exists(Path.Combine(configRoot, "portfolio-projects", "alpha", ".controltower", "project.yml")));
        }
        finally
        {
            Directory.Delete(configRoot, true);
        }
    }

    [Fact]
    public void Run_SkipsProjectWhoseWorkingTreeIsTheStub()
    {
        var configRoot = NewTempDir();
        try
        {
            // SSH-style / created-in-place: the portfolio path already IS the stub.
            var stub = Path.Combine(configRoot, "portfolio-projects", "beta");
            Directory.CreateDirectory(Path.Combine(stub, ".controltower"));
            File.WriteAllText(Path.Combine(stub, ".controltower", "project.yml"), "id: beta\n");

            var portfolioPath = Path.Combine(configRoot, "portfolio.yml");
            File.WriteAllText(portfolioPath,
                "schema_version: 0\nprojects:\n  - id: beta\n    path: '" + stub + "'\n");

            var result = new MetadataStoreMigration(portfolioPath, null).Run();

            Assert.Equal(0, result.Migrated);
            Assert.Equal(1, result.Skipped);
        }
        finally
        {
            Directory.Delete(configRoot, true);
        }
    }

    [Fact]
    public void Run_SkipsProjectWithNoInRepoMetadata()
    {
        var configRoot = NewTempDir();
        try
        {
            var repo = Path.Combine(configRoot, "repos", "gamma");
            Directory.CreateDirectory(repo); // no .controltower

            var portfolioPath = Path.Combine(configRoot, "portfolio.yml");
            File.WriteAllText(portfolioPath,
                "schema_version: 0\nprojects:\n  - id: gamma\n    path: '" + repo + "'\n");

            var result = new MetadataStoreMigration(portfolioPath, null).Run();

            Assert.Equal(0, result.Migrated);
            Assert.False(Directory.Exists(Path.Combine(configRoot, "portfolio-projects", "gamma")));
        }
        finally
        {
            Directory.Delete(configRoot, true);
        }
    }
}
