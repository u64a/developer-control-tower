using System;
using System.Collections.Generic;
using System.IO;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Core.UseCases;
using ControlTower.Core.Validation;
using ControlTower.Infrastructure.Yaml.Dto;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace ControlTower.Infrastructure.Yaml
{
    public sealed class ProjectYamlProvider : IProjectProvider
    {
        private readonly string _managedRoot;

        public ProjectYamlProvider(string configRoot = null)
        {
            if (!string.IsNullOrWhiteSpace(configRoot))
            {
                _managedRoot = Path.GetFullPath(Path.Combine(configRoot, ProjectMetadataLocator.ManagedProjectsFolder));
            }
        }

        public ProjectLoadResult LoadProject(string projectRootPath)
        {
            return LoadProject(projectRootPath, projectRootPath);
        }

        public ProjectLoadResult LoadProject(string workingRootPath, string metadataRootPath)
        {
            var result = new ProjectLoadResult();
            var project = result.Project;
            var metadataPath = Path.Combine(metadataRootPath, ".controltower", "project.yml");
            var central = _managedRoot != null && string.Equals(
                Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(metadataRootPath))),
                _managedRoot, StringComparison.OrdinalIgnoreCase);

            // Robustness/transition: if the central stub has no metadata yet
            // (never migrated, or a migration that failed for this project),
            // fall back to any legacy in-repo .controltower so the project
            // still resolves. New projects only ever have the stub copy.
            if (!File.Exists(metadataPath))
            {
                var legacyPath = Path.Combine(workingRootPath, ".controltower", "project.yml");
                if (File.Exists(legacyPath))
                {
                    metadataPath = legacyPath;
                    central = false;
                }
            }

            project.ProjectRootPath = workingRootPath;
            project.MetadataPath = metadataPath;
            project.Locations.LocalPath = workingRootPath;
            project.Launch.VsCodeLocal = workingRootPath;

            if (!File.Exists(metadataPath))
            {
                result.Issues.Add(new ValidationIssue(IssueSeverity.Error, "Missing .controltower\\project.yml"));
                project.Id = ProjectIdentity.CreateFallback(ProjectIdentity.MissingPrefix, workingRootPath);
                project.DisplayName = Path.GetFileName(workingRootPath);
                return result;
            }

            ProjectYamlDto dto = null;
            try
            {
                dto = central ? ReadMetadata(metadataPath) : ReadFolderMetadata(metadataPath, result.Issues);
            }
            catch (Exception ex)
            {
                // M1: include a structured code so callers can distinguish
                // "missing file" from "broken file" rather than treating
                // malformed YAML as a silent default.
                result.Issues.Add(new ValidationIssue(
                    IssueSeverity.Error,
                    "project/yaml/malformed",
                    "project.yml contains malformed YAML: " + ex.Message));
            }

            if (dto != null)
            {
                project.Id = dto.Id ?? string.Empty;
                project.DisplayName = dto.DisplayName ?? string.Empty;
                project.Summary = dto.Summary ?? string.Empty;

                if (!string.IsNullOrWhiteSpace(dto.LifecycleState))
                {
                    project.LifecycleState = dto.LifecycleState;
                }

                if (!string.IsNullOrWhiteSpace(dto.Group))
                {
                    project.Group = dto.Group.Trim();
                }

                if (dto.Archive != null && !string.IsNullOrWhiteSpace(dto.Archive.Path))
                {
                    result.Issues.Add(new ValidationIssue(
                        IssueSeverity.Warning,
                        "project/archive/path-ignored",
                        "Ignored legacy project archive.path — configure the single archive storage root in Settings instead."));
                }

                if (dto.Planning != null)
                {
                    if (!string.IsNullOrWhiteSpace(dto.Planning.Authority))
                    {
                        project.Planning.Authority = dto.Planning.Authority;
                    }

                    if (!string.IsNullOrWhiteSpace(dto.Planning.SourceRef))
                    {
                        project.Planning.SourceRef = dto.Planning.SourceRef;
                    }
                }

                if (dto.Locations != null)
                {
                    if (!string.IsNullOrWhiteSpace(dto.Locations.LocalPath))
                    {
                        project.Locations.LocalPath = dto.Locations.LocalPath;
                    }

                    if (!string.IsNullOrWhiteSpace(dto.Locations.SshTarget))
                    {
                        project.Locations.SshTarget = dto.Locations.SshTarget;
                    }

                    if (!string.IsNullOrWhiteSpace(dto.Locations.RemoteUrl))
                    {
                        project.Locations.RemoteUrl = dto.Locations.RemoteUrl;
                    }
                }

                if (dto.Launch != null)
                {
                    if (!string.IsNullOrWhiteSpace(dto.Launch.VsCodeLocal))
                    {
                        project.Launch.VsCodeLocal = dto.Launch.VsCodeLocal;
                    }

                    if (!string.IsNullOrWhiteSpace(dto.Launch.VsCodeSsh))
                    {
                        project.Launch.VsCodeSsh = dto.Launch.VsCodeSsh;
                    }

                    if (!string.IsNullOrWhiteSpace(dto.Launch.GitHub))
                    {
                        project.Launch.GitHub = dto.Launch.GitHub;
                    }

                    if (!string.IsNullOrWhiteSpace(dto.Launch.Ado))
                    {
                        project.Launch.Ado = dto.Launch.Ado;
                    }

                    // Only well-formed ids are kept; unknown-but-valid ids are
                    // resolved (to the default) at launch time.
                    var environmentId = LaunchEnvironmentCatalog.Normalize(dto.Launch.Environment);
                    if (LaunchEnvironmentCatalog.IsValidId(environmentId))
                    {
                        project.Launch.Environment = environmentId;
                    }

                    if (dto.Launch.CopilotAutostart != null)
                    {
                        var autostart = dto.Launch.CopilotAutostart;

                        // Names come from a file on disk and are placed on a
                        // command line, so anything outside the allowlist is
                        // dropped rather than trusted.
                        var sessionName = (autostart.SessionName ?? string.Empty).Trim();
                        var agentName = (autostart.Agent ?? string.Empty).Trim();
                        if (sessionName.Length > 0 && !CopilotAutostart.IsValidName(sessionName))
                        {
                            result.Issues.Add(new ValidationIssue(
                                IssueSeverity.Warning,
                                "project/copilot-autostart/session-name",
                                "launch.copilot_autostart.session_name contains unsupported characters and was ignored."));
                            sessionName = string.Empty;
                        }

                        if (agentName.Length > 0 && !CopilotAutostart.IsValidName(agentName))
                        {
                            result.Issues.Add(new ValidationIssue(
                                IssueSeverity.Warning,
                                "project/copilot-autostart/agent",
                                "launch.copilot_autostart.agent contains unsupported characters and was ignored."));
                            agentName = string.Empty;
                        }

                        var updateChannel = CopilotAutostart.ParseUpdateChannel(autostart.UpdateChannel);

                        project.Launch.CopilotAutostart = new CopilotAutostart
                        {
                            Enabled = autostart.Enabled,
                            SessionMode = CopilotAutostart.ParseSessionMode(autostart.SessionMode),
                            SessionName = sessionName,
                            AgentName = agentName,
                            Yolo = autostart.Yolo,
                            CheckForUpdates = autostart.CheckUpdates,
                            UpdateChannel = updateChannel,
                            UseIntegratedTerminal = autostart.IntegratedTerminal
                        };
                    }

                    if (dto.Launch.VsCodeMaintenance != null)
                    {
                        project.Launch.VsCodeMaintenance = new VsCodeMaintenance
                        {
                            UpdateVsCode = dto.Launch.VsCodeMaintenance.UpdateVsCode,
                            UpdateExtensions = dto.Launch.VsCodeMaintenance.UpdateExtensions
                        };
                    }
                }

                if (dto.Docs != null)
                {
                    foreach (var docDto in dto.Docs)
                    {
                        project.Docs.Add(new DocLink
                        {
                            Id = docDto.Id ?? string.Empty,
                            Title = docDto.Title ?? string.Empty,
                            Kind = docDto.Kind ?? string.Empty,
                            Url = docDto.Url ?? string.Empty
                        });
                    }
                }

                if (dto.ExternalRefs != null)
                {
                    if (dto.ExternalRefs.GitHub != null)
                    {
                        if (!string.IsNullOrWhiteSpace(dto.ExternalRefs.GitHub.Repo))
                        {
                            project.ExternalRefs.GitHubRepo = dto.ExternalRefs.GitHub.Repo;
                        }

                        if (!string.IsNullOrWhiteSpace(dto.ExternalRefs.GitHub.DefaultBranch))
                        {
                            project.ExternalRefs.GitHubDefaultBranch = dto.ExternalRefs.GitHub.DefaultBranch;
                        }
                    }

                    if (dto.ExternalRefs.Ado != null)
                    {
                        if (!string.IsNullOrWhiteSpace(dto.ExternalRefs.Ado.Organization))
                        {
                            project.ExternalRefs.AdoOrganization = dto.ExternalRefs.Ado.Organization;
                        }

                        if (!string.IsNullOrWhiteSpace(dto.ExternalRefs.Ado.Project))
                        {
                            project.ExternalRefs.AdoProject = dto.ExternalRefs.Ado.Project;
                        }

                        if (!string.IsNullOrWhiteSpace(dto.ExternalRefs.Ado.AreaPath))
                        {
                            project.ExternalRefs.AdoAreaPath = dto.ExternalRefs.Ado.AreaPath;
                        }

                        if (!string.IsNullOrWhiteSpace(dto.ExternalRefs.Ado.WorkItemRootId))
                        {
                            project.ExternalRefs.AdoWorkItemRootId = dto.ExternalRefs.Ado.WorkItemRootId;
                        }
                    }
                }
            }

            // An SSH/remote-only project must not inherit the .controltower
            // config root (typically under OneDrive) as a fake local clone.
            // Lines 22-23 default LocalPath/VsCodeLocal to the config root for
            // genuinely config-local projects; clear that default when the
            // project has a remote working copy (SSH/remote URL) and no
            // explicit local clone, so it classifies as Remote SSH and its
            // actions/scan/display point at the remote, not the OneDrive folder.
            var hasExplicitLocalPath = dto != null && dto.Locations != null
                && !string.IsNullOrWhiteSpace(dto.Locations.LocalPath);
            var hasRemoteWorkingCopy = !string.IsNullOrWhiteSpace(project.Locations.SshTarget)
                || !string.IsNullOrWhiteSpace(project.Locations.RemoteUrl);
            if (!hasExplicitLocalPath && hasRemoteWorkingCopy)
            {
                project.Locations.LocalPath = string.Empty;
                project.Launch.VsCodeLocal = string.Empty;
            }

            if (string.IsNullOrWhiteSpace(project.Id))
            {
                result.Issues.Add(new ValidationIssue(IssueSeverity.Error, "project.yml is missing id"));
                project.Id = ProjectIdentity.CreateFallback(ProjectIdentity.InvalidPrefix, workingRootPath);
            }
            if (string.IsNullOrWhiteSpace(project.DisplayName))
            {
                result.Issues.Add(new ValidationIssue(IssueSeverity.Warning, "project.yml is missing display_name"));
                project.DisplayName = Path.GetFileName(workingRootPath);
            }

            if (string.IsNullOrWhiteSpace(project.Planning.Authority))
            {
                project.Planning.Authority = "repo";
            }

            return result;
        }

        private static ProjectYamlDto ReadMetadata(string path)
        {
            return new DeserializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .IgnoreUnmatchedProperties()
                .Build()
                .Deserialize<ProjectYamlDto>(File.ReadAllText(path));
        }

        // Registration, legacy fallback and migration must import the same
        // subset, regardless of Git layout or how the YAML keys were spelled.
        internal static ProjectYamlDto ReadFolderMetadata(string path, IList<ValidationIssue> issues = null)
        {
            var source = ReadMetadata(path);
            if (source == null) return null;

            var launch = source.Launch;
            if (!string.IsNullOrWhiteSpace(launch?.Environment))
            {
                issues?.Add(new ValidationIssue(IssueSeverity.Warning, "project/launch-environment/untrusted",
                    "Ignored launch.environment from the project folder. Choose the launch environment in the app."));
            }
            if (launch?.CopilotAutostart != null)
            {
                issues?.Add(new ValidationIssue(IssueSeverity.Warning, "project/copilot-autostart/untrusted",
                    "Ignored launch.copilot_autostart from the project folder. Configure Copilot autostart in the app."));
            }
            if (launch?.VsCodeMaintenance != null)
            {
                issues?.Add(new ValidationIssue(IssueSeverity.Warning, "project/vscode-maintenance/untrusted",
                    "Ignored launch.vscode_maintenance from the project folder. Configure editor updates in the app."));
            }

            return new ProjectYamlDto
            {
                Kind = source.Kind,
                SchemaVersion = source.SchemaVersion,
                Id = source.Id,
                DisplayName = source.DisplayName,
                Summary = source.Summary,
                LifecycleState = source.LifecycleState,
                Planning = source.Planning,
                Archive = source.Archive,
                Docs = source.Docs,
                ExternalRefs = source.ExternalRefs,
                Launch = launch == null ? null : new LaunchDto
                {
                    GitHub = UrlSanitizer.HasCredentials(launch.GitHub) ? null : launch.GitHub,
                    Ado = UrlSanitizer.HasCredentials(launch.Ado) ? null : launch.Ado
                }
            };
        }
    }
}
