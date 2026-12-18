#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using ControlTower.Core.Models;

namespace ControlTower.Infrastructure.Git
{
    internal sealed class PorcelainStatus
    {
        private const string Malformed = "Source status contained a malformed porcelain-v2 record.";
        private readonly List<string> _modified = new();
        private readonly List<string> _staged = new();
        private readonly List<string> _untracked = new();
        private string? _error;
        private string _branch = string.Empty;
        private int? _ahead;
        private int? _behind;

        public string Upstream { get; private set; } = string.Empty;

        public GitStatusBuckets ToBuckets(IReadOnlyList<string> ignored) =>
            new(_modified, _staged, _untracked, ignored, _ahead, _behind);

        public static PorcelainStatus Parse(IEnumerable<string> lines)
        {
            var status = new PorcelainStatus();
            foreach (var line in lines)
            {
                if (line.Length == 0) continue;
                if (line[0] == '#')
                {
                    status.ReadHeader(line);
                    continue;
                }

                // Ordinary scans still show valid records after a bad one.
                var error = status.ReadEntry(line);
                status._error ??= error;
            }
            return status;
        }

        public string? RelocationError(string branch)
        {
            if (_error != null) return _error;
            if (_branch != branch) return "Source status did not confirm the checked-out branch.";
            if (Upstream != "origin/" + branch) return $"Source branch '{branch}' must track 'origin/{branch}'.";
            if (!_ahead.HasValue || !_behind.HasValue)
                return "Source ahead/behind counts relative to origin could not be established.";
            return null;
        }

        private void ReadHeader(string line)
        {
            const string head = "# branch.head ";
            const string upstream = "# branch.upstream ";
            const string counts = "# branch.ab ";
            if (line.StartsWith(head, StringComparison.Ordinal)) _branch = line[head.Length..].Trim();
            else if (line.StartsWith(upstream, StringComparison.Ordinal)) Upstream = line[upstream.Length..].Trim();
            else if (line.StartsWith(counts, StringComparison.Ordinal))
            {
                var parts = line[counts.Length..].Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2 && parts[0].StartsWith('+') && parts[1].StartsWith('-') &&
                    int.TryParse(parts[0].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var ahead) &&
                    int.TryParse(parts[1].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var behind))
                {
                    _ahead = ahead;
                    _behind = behind;
                }
                else
                {
                    _error ??= "Source ahead/behind counts relative to origin could not be established.";
                }
            }
        }

        private string? ReadEntry(string line)
        {
            if (line.Length < 3 || line[1] != ' ') return Malformed;
            switch (line[0])
            {
                case '!': return null;
                case '?': _untracked.Add(line[2..]); return null;
                case '1': return ReadTracked(line, 8);
                case '2': return ReadTracked(line, 9);
                case 'u': return ReadTracked(line, 10);
                default: return "Source status contained an unsupported porcelain-v2 record type.";
            }
        }

        private string? ReadTracked(string line, int pathIndex)
        {
            // Limit splitting to the fixed fields: a path can contain spaces.
            var fields = line.Split(' ', pathIndex + 1);
            if (fields.Length <= pathIndex || fields[1].Length != 2) return Malformed;
            var path = fields[pathIndex];
            var tab = path.IndexOf('\t');
            if (tab >= 0) path = path[..tab]; // Rename: new path, then original.
            if (path.Length == 0) return Malformed;

            var xy = fields[1];
            if (line[0] == 'u' || xy[0] is not ('.' or '?')) _staged.Add(path);
            if (line[0] == 'u' || xy[1] is not ('.' or '?')) _modified.Add(path);
            return null;
        }
    }
}
