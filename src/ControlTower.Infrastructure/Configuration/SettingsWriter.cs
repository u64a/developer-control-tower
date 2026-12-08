using System.Collections.Generic;
using System.IO;
using System.Text;
using ControlTower.Core.Models;
using ControlTower.Infrastructure.Yaml;
using ControlTower.Infrastructure.Yaml.Dto;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace ControlTower.Infrastructure.Configuration
{
    public sealed class SettingsWriter
    {
        /// <summary>
        /// Writes stores and basic settings to the given settings YAML path.
        /// Creates the directory if needed. Performs an atomic write.
        /// </summary>
        public void Write(string settingsPath, IReadOnlyList<RepoStore> stores, string libraryPath = null)
        {
            Write(settingsPath, stores, libraryPath, updateOptions: null);
        }

        public void Write(
            string settingsPath,
            IReadOnlyList<RepoStore> stores,
            string libraryPath,
            UpdateOptions updateOptions)
        {
            Write(settingsPath, stores, libraryPath, updateOptions, defaultLaunchEnvironment: null, archiveStorageRoot: null);
        }

        /// <param name="defaultLaunchEnvironment">
        /// Global default launch environment id. <c>null</c> keeps the value
        /// already in the file. Custom <c>launch.environments</c> entries are
        /// always carried over from the existing file.
        /// </param>
        /// <param name="archiveStorageRoot">
        /// Global archive root. Empty restores the profile-based default;
        /// <c>null</c> preserves the existing setting.
        /// </param>
        /// <param name="launchEnvironments">
        /// The complete <c>launch.environments</c> section to write, keyed by
        /// id. <c>null</c> carries the existing entries over unchanged.
        /// </param>
        public void Write(
            string settingsPath,
            IReadOnlyList<RepoStore> stores,
            string libraryPath,
            UpdateOptions updateOptions,
            string defaultLaunchEnvironment,
            string archiveStorageRoot = null,
            IReadOnlyDictionary<string, LaunchEnvironmentOverride> launchEnvironments = null)
        {
            var existingLaunch = ReadExistingLaunch(settingsPath);
            var existingArchive = ReadExistingArchive(settingsPath);
            var defaultEnvironment = defaultLaunchEnvironment == null
                ? LaunchEnvironmentCatalog.Normalize(existingLaunch?.DefaultEnvironment)
                : LaunchEnvironmentCatalog.Normalize(defaultLaunchEnvironment);
            var archiveRoot = archiveStorageRoot == null
                ? existingArchive?.StorageRoot
                : archiveStorageRoot.Trim();
            var dir = Path.GetDirectoryName(settingsPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var sb = new StringBuilder();
            sb.AppendLine("kind: developer-control-tower/settings");
            sb.AppendLine("schema_version: 0");

            if (!string.IsNullOrWhiteSpace(libraryPath))
            {
                sb.AppendLine();
                sb.AppendLine("library:");
                sb.AppendLine($"  path: {YamlScalar.Quote(libraryPath)}");
            }

            if (archiveRoot != null)
            {
                sb.AppendLine();
                sb.AppendLine("archive:");
                sb.AppendLine($"  storage_root: {YamlScalar.Quote(archiveRoot)}");
            }

            if (updateOptions != null)
            {
                sb.AppendLine();
                sb.AppendLine("updates:");
                sb.AppendLine($"  branch: {YamlScalar.Quote(string.IsNullOrWhiteSpace(updateOptions.Branch) ? "main" : updateOptions.Branch)}");
                sb.AppendLine($"  auto_check_on_launch: {(updateOptions.AutoCheckOnLaunch ? "true" : "false")}");
                sb.AppendLine($"  repo_root_override: {YamlScalar.Quote(updateOptions.RepoRootOverride ?? string.Empty)}");
            }

            if (stores != null && stores.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("stores:");
                foreach (var store in stores)
                {
                    sb.AppendLine($"  {YamlScalar.Quote(store.Id)}:");
                    sb.AppendLine($"    type: {YamlScalar.Quote(store.Type)}");
                    sb.AppendLine($"    root: {YamlScalar.Quote(store.Root)}");

                    if (store.IsSsh)
                    {
                        sb.AppendLine($"    host: {YamlScalar.Quote(store.Host)}");
                        if (!string.IsNullOrWhiteSpace(store.User))
                        {
                            sb.AppendLine($"    user: {YamlScalar.Quote(store.User)}");
                        }
                        if (store.Port > 0 && store.Port != 22)
                        {
                            sb.AppendLine($"    port: {store.Port}");
                        }
                        if (!string.IsNullOrWhiteSpace(store.CredentialTarget))
                        {
                            sb.AppendLine($"    credential_target: {YamlScalar.Quote(store.CredentialTarget)}");
                        }
                    }
                }
            }

            var environments = launchEnvironments ?? ToOverrides(existingLaunch);
            var hasEnvironments = environments.Count > 0;
            if (!string.IsNullOrEmpty(defaultEnvironment) || hasEnvironments)
            {
                sb.AppendLine();
                sb.AppendLine("launch:");
                if (!string.IsNullOrEmpty(defaultEnvironment))
                {
                    sb.AppendLine($"  default_environment: {YamlScalar.Quote(defaultEnvironment)}");
                }

                if (hasEnvironments)
                {
                    sb.AppendLine("  environments:");
                    foreach (var kvp in environments)
                    {
                        if (string.IsNullOrWhiteSpace(kvp.Key))
                        {
                            continue;
                        }

                        var env = kvp.Value ?? new LaunchEnvironmentOverride();
                        sb.AppendLine($"    {YamlScalar.Quote(kvp.Key)}:");
                        var any = false;
                        any |= AppendField(sb, "name", env.Name);
                        any |= AppendField(sb, "type", env.Type);
                        any |= AppendField(sb, "command", env.Command);
                        any |= AppendField(sb, "args", env.Args);
                        any |= AppendField(sb, "remote_command", env.RemoteCommand);
                        any |= AppendField(sb, "icon", env.Icon);
                        if (LaunchEnvironmentRules.TryParseFlag(env.CopilotCompatible, out var copilotCompatible) && copilotCompatible)
                        {
                            sb.AppendLine("      copilot_compatible: true");
                            any = true;
                        }
                        if (!any)
                        {
                            sb.AppendLine("      {}");
                        }
                    }
                }
            }

            // Atomic write
            var tempPath = settingsPath + ".tmp";
            File.WriteAllText(tempPath, sb.ToString(), new UTF8Encoding(false));
            File.Copy(tempPath, settingsPath, true);
            try { File.Delete(tempPath); } catch { }
        }

        private static bool AppendField(StringBuilder sb, string key, string value)
        {
            if (value == null)
            {
                return false;
            }

            sb.AppendLine($"      {key}: {YamlScalar.Quote(value)}");
            return true;
        }

        /// <summary>
        /// The <c>launch.environments</c> entries stored in one settings file,
        /// keyed by normalized id. Empty when the file is missing, malformed,
        /// or defines none.
        /// </summary>
        public static Dictionary<string, LaunchEnvironmentOverride> ReadLaunchEnvironments(string settingsPath)
        {
            return ToOverrides(ReadExistingLaunch(settingsPath));
        }

        private static Dictionary<string, LaunchEnvironmentOverride> ToOverrides(LaunchSettingsDto launch)
        {
            var result = new Dictionary<string, LaunchEnvironmentOverride>(System.StringComparer.Ordinal);
            if (launch?.Environments == null)
            {
                return result;
            }

            foreach (var kvp in launch.Environments)
            {
                var id = LaunchEnvironmentCatalog.Normalize(kvp.Key);
                if (id.Length == 0)
                {
                    continue;
                }

                var dto = kvp.Value ?? new LaunchEnvironmentDto();
                result[id] = new LaunchEnvironmentOverride
                {
                    Name = dto.Name,
                    Type = dto.Type,
                    Command = dto.Command,
                    Args = dto.Args,
                    RemoteCommand = dto.RemoteCommand,
                    Icon = dto.Icon,
                    CopilotCompatible = dto.CopilotCompatible
                };
            }

            return result;
        }

        private static LaunchSettingsDto ReadExistingLaunch(string settingsPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(settingsPath) || !File.Exists(settingsPath))
                {
                    return null;
                }

                var deserializer = new DeserializerBuilder()
                    .WithNamingConvention(UnderscoredNamingConvention.Instance)
                    .IgnoreUnmatchedProperties()
                    .Build();
                return deserializer.Deserialize<SettingsYamlDto>(File.ReadAllText(settingsPath))?.Launch;
            }
            catch
            {
                // Malformed existing file: nothing to preserve.
                return null;
            }
        }

        private static ArchiveDto ReadExistingArchive(string settingsPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(settingsPath) || !File.Exists(settingsPath))
                {
                    return null;
                }

                var deserializer = new DeserializerBuilder()
                    .WithNamingConvention(UnderscoredNamingConvention.Instance)
                    .IgnoreUnmatchedProperties()
                    .Build();
                return deserializer.Deserialize<SettingsYamlDto>(File.ReadAllText(settingsPath))?.Archive;
            }
            catch
            {
                // Malformed existing file: nothing to preserve.
                return null;
            }
        }
    }
}
