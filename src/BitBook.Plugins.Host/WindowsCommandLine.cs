// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;

namespace BitBook.Plugins.Host;

/// <summary>Windows gives a program one line of text, not a list of arguments, and each program splits it again.</summary>
internal static class WindowsCommandLine
{
    /// <summary>
    /// The line that splits back into <paramref name="arguments"/>: each in quotes, where the backslashes before a quote or
    /// the end are doubled, and quotes escaped (the rules of <c>CommandLineToArgvW</c>, which .NET programs follow too).
    /// </summary>
    public static string Of(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        StringBuilder line = new();
        foreach (string argument in arguments)
        {
            line.Append(line.Length == 0 ? "\"" : " \"");
            int backslashes = 0;
            foreach (char c in argument)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }

                line.Append('\\', c == '"' ? (backslashes * 2) + 1 : backslashes).Append(c);
                backslashes = 0;
            }

            line.Append('\\', backslashes * 2).Append('"');
        }

        return line.ToString();
    }
}
