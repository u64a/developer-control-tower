using System;
using System.IO;

namespace ControlTower.Infrastructure.Yaml
{
    internal static class AtomicYamlFile
    {
        public static void Write(string destination, Action<string> write)
        {
            var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                write(temp);
                File.Move(temp, destination, overwrite: true);
            }
            finally
            {
                File.Delete(temp);
            }
        }
    }
}
