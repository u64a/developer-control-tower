using System.Text;

namespace ControlTower.Infrastructure.Launch
{
    /// <summary>Builds PowerShell literals from values that are not trusted.</summary>
    internal static class PowerShellQuoting
    {
        /// <summary>
        /// Wraps <paramref name="value"/> in a single-quoted PowerShell string.
        /// PowerShell ends such a string at the ASCII apostrophe and equally
        /// at the typographic quotes U+2018, U+2019, U+201A and U+201B, so
        /// each of them is doubled, not only the apostrophe.
        /// </summary>
        public static string SingleQuote(string value)
        {
            var builder = new StringBuilder((value?.Length ?? 0) + 2);
            builder.Append('\'');
            foreach (var c in value ?? string.Empty)
            {
                if (c == '\'' || c == '\u2018' || c == '\u2019' || c == '\u201A' || c == '\u201B')
                {
                    builder.Append(c);
                }

                builder.Append(c);
            }

            return builder.Append('\'').ToString();
        }
    }
}
