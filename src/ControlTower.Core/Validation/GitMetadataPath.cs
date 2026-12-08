using System;

namespace ControlTower.Core.Validation
{
    /// <summary>
    /// Recognises relative paths that point into a repository's <c>.git</c>
    /// directory. File lists that originate on another machine must never be
    /// allowed to write there: a planted <c>.git/config</c> or hook runs
    /// commands the next time Git is used in that folder.
    /// </summary>
    public static class GitMetadataPath
    {
        private static readonly char[] Separators = { '/', '\\' };

        /// <summary>
        /// True when any segment of <paramref name="relativePath"/> names the
        /// Git directory, including the spellings Windows resolves to it
        /// (trailing dots or spaces, an alternate data stream, the 8.3 name).
        /// </summary>
        public static bool Contains(string relativePath)
        {
            if (string.IsNullOrEmpty(relativePath))
            {
                return false;
            }

            foreach (var rawSegment in relativePath.Split(Separators))
            {
                var segment = rawSegment;
                var stream = segment.IndexOf(':');
                if (stream >= 0)
                {
                    segment = segment.Substring(0, stream);
                }

                segment = segment.TrimEnd('.', ' ');
                if (string.Equals(segment, ".git", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(segment, "git~1", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
