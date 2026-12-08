using System;
using System.Text;
using ControlTower.Core.Models;

namespace ControlTower.Infrastructure.Configuration
{
    /// <summary>
    /// Value rules for <c>launch.environments</c> entries, shared by settings
    /// loading and the Settings dialog so both accept exactly the same input.
    /// </summary>
    public static class LaunchEnvironmentRules
    {
        private const int MaxIdLength = 40;

        /// <summary>A command is one line, non-empty, and free of double quotes.</summary>
        public static bool IsValidCommand(string command)
        {
            return !string.IsNullOrWhiteSpace(command) &&
                   IsSingleLine(command) &&
                   command.IndexOf('"') < 0;
        }

        /// <summary>True when the value holds no control characters (so no line breaks).</summary>
        public static bool IsSingleLine(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return true;
            }

            foreach (var c in value)
            {
                if (char.IsControl(c))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Parses a <c>copilot_compatible</c> value; false when it is neither true nor false.</summary>
        public static bool TryParseFlag(string value, out bool flag)
        {
            flag = false;
            if (string.IsNullOrWhiteSpace(value))
            {
                return true;
            }

            return bool.TryParse(value.Trim(), out flag);
        }

        /// <summary>
        /// Derives a valid, unused environment id from a display name:
        /// lower-case letters, digits and hyphens, at most 40 characters.
        /// </summary>
        public static string CreateId(string displayName, Func<string, bool> isTaken)
        {
            var builder = new StringBuilder();
            foreach (var c in (displayName ?? string.Empty).Trim().ToLowerInvariant())
            {
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                {
                    builder.Append(c);
                }
                else if (builder.Length > 0 && builder[builder.Length - 1] != '-')
                {
                    builder.Append('-');
                }
            }

            var stem = builder.ToString().Trim('-');
            if (stem.Length == 0)
            {
                stem = "custom";
            }

            if (stem.Length > MaxIdLength)
            {
                stem = stem.Substring(0, MaxIdLength).TrimEnd('-');
            }

            var candidate = stem;
            for (var suffix = 2; isTaken != null && isTaken(candidate); suffix++)
            {
                var tail = "-" + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var head = stem.Length + tail.Length > MaxIdLength
                    ? stem.Substring(0, MaxIdLength - tail.Length).TrimEnd('-')
                    : stem;
                candidate = head + tail;
            }

            return LaunchEnvironmentCatalog.IsValidId(candidate) ? candidate : string.Empty;
        }
    }
}
