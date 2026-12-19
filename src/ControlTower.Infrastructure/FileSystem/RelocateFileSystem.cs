using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ControlTower.Core.Contracts;

namespace ControlTower.Infrastructure.FileSystem
{
    public sealed class RelocateFileSystem : IRelocateFileSystem
    {
        public bool DirectoryExists(string path) => Directory.Exists(path);

        public bool DestinationOccupied(string storeRoot, string destination)
        {
            if (File.Exists(storeRoot)) throw new IOException("The store root is a file.");
            return File.Exists(destination) ||
                (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any());
        }

        public void CreateDestination(string path) => Directory.CreateDirectory(path);

        public bool UsesGitLfs(string source)
        {
            try
            {
                var path = Path.Combine(source, ".gitattributes");
                return File.Exists(path) && File.ReadAllText(path).Contains("filter=lfs", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        public long EstimateBytes(string source, IEnumerable<string> relativePaths)
        {
            long bytes = 0;
            foreach (var path in relativePaths)
            {
                try
                {
                    var file = new FileInfo(Path.Combine(source, path));
                    if (file.Exists) bytes += file.Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    // The displayed estimate is best effort; copy verification is separate.
                }
            }
            return bytes;
        }
    }
}
