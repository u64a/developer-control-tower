using System.Collections.Generic;
using System.IO;
using System.Windows.Controls;
using ControlTower.Core.Models;

namespace ControlTower.Desktop
{
    internal sealed class AssetProjectChoice
    {
        public AssetProjectChoice(ProjectDefinition project)
        {
            Id = project.Id;
            DisplayName = string.IsNullOrWhiteSpace(project.DisplayName) ? Id : project.DisplayName;
            if (string.IsNullOrWhiteSpace(DisplayName)) DisplayName = "Unnamed project";
            IsSsh = !string.IsNullOrWhiteSpace(project.Locations?.SshTarget);
            Root = IsSsh ? project.Locations.SshTarget : project.Locations?.LocalPath;
            Enabled = IsSsh || Directory.Exists(Root);
        }

        public string Id { get; }
        public string DisplayName { get; }
        public string Root { get; }
        public bool IsSsh { get; }
        public bool Enabled { get; }
        public string Detail => IsSsh ? "SSH (SFTP)" : Enabled ? "Local" : "(no local path)";

        public static void Populate(ComboBox combo, IEnumerable<AssetProjectChoice> projects)
        {
            ComboBoxItem first = null;
            foreach (var project in projects)
            {
                var item = new ComboBoxItem
                {
                    Tag = project,
                    Content = project.DisplayName + (project.IsSsh ? "  —  SSH" : project.Enabled ? "" : "  —  (no local path)"),
                    IsEnabled = project.Enabled
                };
                combo.Items.Add(item);
                if (project.Enabled) first ??= item;
            }
            combo.SelectedItem = first;
        }
    }
}
