using System.Collections.Generic;

namespace ControlTower.Core.Contracts
{
    public interface IRelocateFileSystem
    {
        bool DirectoryExists(string path);
        bool DestinationOccupied(string storeRoot, string destination);
        bool UsesGitLfs(string source);
        long EstimateBytes(string source, IEnumerable<string> relativePaths);
        void CreateDestination(string path);
    }
}
