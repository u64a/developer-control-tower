using System;
using System.Collections.Generic;
using ControlTower.Core.Models;

namespace ControlTower.Desktop.ViewModels
{
    public sealed class StoreEntry : ObservableObject
    {
        private string _id;
        private string _root;
        private readonly int _originalPort;

        public StoreEntry(RepoStore store)
        {
            _id = store.Id;
            _root = store.Root;
            Type = store.Type;
            Host = store.Host;
            User = store.User;
            _originalPort = store.Port;
            PortText = (store.Port > 0 ? store.Port : 22).ToString();
            CredentialTarget = store.CredentialTarget;
        }

        public string Id
        {
            get => _id;
            set { if (Set(ref _id, value)) OnPropertyChanged(nameof(DisplayLabel)); }
        }

        public string Root
        {
            get => _root;
            set { if (Set(ref _root, value)) OnPropertyChanged(nameof(DisplayLabel)); }
        }

        public string Type { get; }
        public string Host { get; set; }
        public string User { get; set; }
        public string PortText { get; set; }
        public string CredentialTarget { get; set; }
        public bool IsSsh => string.Equals(Type, "ssh", StringComparison.OrdinalIgnoreCase);
        public string DisplayLabel => $"[{Type}] {Id}  —  {Root}";
        public string EffectiveCredentialTarget => IsSsh && string.IsNullOrWhiteSpace(CredentialTarget)
            ? $"DCT-SSH-{Id?.Trim()}" : CredentialTarget;

        public bool TryGetPort(out int port) =>
            int.TryParse(PortText, out port) && port is >= 1 and <= 65535;

        public static bool TryCapture(IEnumerable<StoreEntry> entries, out IReadOnlyList<RepoStore> stores, out string error)
        {
            stores = Array.Empty<RepoStore>();
            var result = new List<RepoStore>();
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                var id = entry.Id?.Trim();
                var port = entry._originalPort;
                if (string.IsNullOrEmpty(id)) error = "All stores must have an ID.";
                else if (!ids.Add(id)) error = "Store IDs must be unique.";
                else if (string.IsNullOrWhiteSpace(entry.Root)) error = $"Store '{id}' must have a root path.";
                else if (entry.IsSsh && string.IsNullOrWhiteSpace(entry.Host)) error = $"SSH store '{id}' must have a host.";
                else if (entry.IsSsh && !entry.TryGetPort(out port)) error = $"SSH store '{id}' must have a port between 1 and 65535.";
                else
                {
                    result.Add(new RepoStore
                    {
                        Id = id, Type = entry.Type, Root = entry.Root.Trim(),
                        Host = entry.Host?.Trim(), User = entry.User?.Trim(),
                        Port = port, CredentialTarget = entry.EffectiveCredentialTarget
                    });
                    continue;
                }
                return false;
            }
            error = string.Empty;
            stores = result;
            return true;
        }
    }
}
