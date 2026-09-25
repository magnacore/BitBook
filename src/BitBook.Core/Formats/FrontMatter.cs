// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BitBook.Core.Formats;

/// <summary>
/// The YAML subset of record front-matter (SPEC §2.5, rule 4), read with the YAML 1.2 JSON schema and modelled as a
/// <see cref="JsonObject"/>:
/// block mappings and sequences indented by 2 spaces, keys <c>[a-z_]+</c> without duplicates, single-line scalars
/// (integers, <c>true</c>/<c>false</c>, plain or double-quoted strings), and nothing else.
/// </summary>
public static partial class FrontMatter
{
    private const int Indent = 2;
    private const string Indicators = "-?:,[]{}#&*!|>'\"%@`";

    /// <summary>Parses front-matter lines (without the <c>---</c> fences and without the <c>sig</c> line).</summary>
    public static bool TryParse(IReadOnlyList<string> lines, [NotNullWhen(true)] out JsonObject? value, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(lines);
        Reader reader = new(lines);
        try
        {
            value = reader.ParseMapping(0);
            if (!reader.AtEnd)
            {
                throw new FormatException($"line {reader.Position + 1}: unexpected indentation");
            }

            error = null;
            return true;
        }
        catch (FormatException e)
        {
            value = null;
            error = e.Message;
            return false;
        }
    }

    /// <summary>Writes a mapping as front-matter lines, each ending with LF.</summary>
    /// <exception cref="ArgumentException">The value can't be written in the subset (for example an empty list).</exception>
    public static string Write(JsonObject mapping)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        StringBuilder output = new();
        WriteMapping(mapping, 0, output);
        return output.ToString();
    }

    /// <summary>Whether a string can be written as a plain scalar and read back as the same string.</summary>
    internal static bool IsSafePlain(string s)
    {
        return s.Length > 0 && s[0] != ' ' && s[^1] != ' ' && !Indicators.Contains(s[0], StringComparison.Ordinal)
            && !s.Contains(": ", StringComparison.Ordinal) && !s.Contains(" #", StringComparison.Ordinal) && !s.EndsWith(':')
            && !s.Any(c => c < ' ' || c == '\u007f') && !LooksTyped(s);
    }

    /// <summary>
    /// Whether the writer may emit a string plain. Stricter than the spec's reading rule: it also quotes anything
    /// that YAML 1.1 or core-schema libraries would read as a number, boolean or null (<c>01</c>, <c>True</c>,
    /// <c>0x1F</c>, <c>.inf</c>, <c>yes</c>), so records read the same in every common YAML library.
    /// </summary>
    internal static bool IsSafePlainForWriting(string s)
    {
        return IsSafePlain(s) && !OtherSchemaScalar().IsMatch(s);
    }

    [GeneratedRegex(@"^([-+]?(\.[0-9]+|[0-9][0-9_]*(\.[0-9_]*)?)([eE][-+]?[0-9]+)?|[-+]?\.(inf|Inf|INF)|\.(nan|NaN|NAN)|0x[0-9a-fA-F_]+|0o[0-7_]+|0b[01_]+|[0-9]+(:[0-5]?[0-9])+|(true|True|TRUE|false|False|FALSE|yes|Yes|YES|no|No|NO|on|On|ON|off|Off|OFF|y|Y|n|N|null|Null|NULL|~))$", RegexOptions.CultureInvariant)]
    private static partial Regex OtherSchemaScalar();

    /// <summary>A plain scalar that the YAML 1.2 JSON schema reads as a number, boolean or null.</summary>
    private static bool LooksTyped(string s)
    {
        return s is "true" or "false" or "null" or "~" || NumberPattern().IsMatch(s);
    }

    [GeneratedRegex(@"^-?(0|[1-9][0-9]*)(\.[0-9]*)?([eE][-+]?[0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberPattern();

    [GeneratedRegex(@"^-?(0|[1-9][0-9]*)$", RegexOptions.CultureInvariant)]
    private static partial Regex IntegerPattern();

    [GeneratedRegex(@"^[a-z_]+$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    private static void WriteMapping(JsonObject mapping, int indent, StringBuilder output)
    {
        foreach (KeyValuePair<string, JsonValue> member in mapping.Members)
        {
            if (!KeyPattern().IsMatch(member.Key))
            {
                throw new ArgumentException($"Key '{member.Key}' isn't [a-z_]+.", nameof(mapping));
            }

            output.Append(' ', indent).Append(member.Key).Append(':');
            WriteValueAfterKey(member.Value, indent, output);
        }
    }

    private static void WriteValueAfterKey(JsonValue value, int indent, StringBuilder output)
    {
        switch (value)
        {
            case JsonObject nested:
                output.Append('\n');
                RequireNonEmpty(nested.Members.Count);
                WriteMapping(nested, indent + Indent, output);
                break;
            case JsonArray list:
                output.Append('\n');
                RequireNonEmpty(list.Items.Count);
                WriteSequence(list, indent + Indent, output);
                break;
            default:
                output.Append(' ').Append(Scalar(value)).Append('\n');
                break;
        }
    }

    private static void WriteSequence(JsonArray list, int indent, StringBuilder output)
    {
        foreach (JsonValue item in list.Items)
        {
            output.Append(' ', indent).Append("- ");
            switch (item)
            {
                case JsonObject mapping:
                    RequireNonEmpty(mapping.Members.Count);
                    StringBuilder inner = new();
                    WriteMapping(mapping, indent + Indent, inner);
                    output.Append(inner.ToString(indent + Indent, inner.Length - indent - Indent));
                    break;
                case JsonArray:
                    throw new ArgumentException("Nested sequences aren't in the subset.", nameof(list));
                default:
                    output.Append(Scalar(item)).Append('\n');
                    break;
            }
        }
    }

    private static void RequireNonEmpty(int count)
    {
        if (count == 0)
        {
            throw new ArgumentException("Empty mappings and sequences aren't in the subset; omit the key.");
        }
    }

    private static string Scalar(JsonValue value)
    {
        return value switch
        {
            JsonInt i => i.Value.ToString(CultureInfo.InvariantCulture),
            JsonBool b => b.Value ? "true" : "false",
            JsonString s when IsSafePlainForWriting(s.Value) => s.Value,
            JsonString s => Quote(s.Value),
            _ => throw new ArgumentException("null isn't in the front-matter subset."),
        };
    }

    private static string Quote(string s)
    {
        StringBuilder q = new("\"");
        foreach (char c in s)
        {
            if (c == '"' || c == '\\')
            {
                q.Append('\\').Append(c);
            }
            else if (c < ' ' || c == '\u007f')
            {
                q.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                q.Append(c);
            }
        }

        return q.Append('"').ToString();
    }

    private sealed class Reader(IReadOnlyList<string> lines)
    {
        public int Position { get; private set; }

        public bool AtEnd => Position >= lines.Count;

        public JsonObject ParseMapping(int indent, string? firstContent = null)
        {
            List<KeyValuePair<string, JsonValue>> members = [];
            HashSet<string> keys = new(StringComparer.Ordinal);
            if (firstContent is not null)
            {
                ParseEntry(firstContent, indent, members, keys);
            }

            while (!AtEnd && IndentOf(lines[Position]) == indent && !Content(lines[Position], indent).StartsWith("- ", StringComparison.Ordinal))
            {
                string content = Content(lines[Position], indent);
                Position++;
                ParseEntry(content, indent, members, keys);
            }

            if (members.Count == 0)
            {
                throw Error("expected a mapping");
            }

            return new JsonObject(members);
        }

        private void ParseEntry(string content, int indent, List<KeyValuePair<string, JsonValue>> members, HashSet<string> keys)
        {
            int colon = content.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                throw Error("expected 'key: value'");
            }

            string key = content[..colon];
            if (!KeyPattern().IsMatch(key))
            {
                throw Error($"key '{key}' isn't [a-z_]+");
            }

            if (!keys.Add(key))
            {
                throw Error($"duplicate key '{key}'");
            }

            string rest = content[(colon + 1)..];
            JsonValue value;
            if (rest.Length == 0)
            {
                value = ParseNested(indent + Indent);
            }
            else if (rest[0] == ' ')
            {
                value = ParseScalar(rest[1..]);
            }
            else
            {
                throw Error("expected a space after ':'");
            }

            members.Add(new(key, value));
        }

        private JsonValue ParseNested(int indent)
        {
            if (AtEnd || IndentOf(lines[Position]) != indent)
            {
                throw Error($"expected a nested block indented by {indent} spaces");
            }

            return Content(lines[Position], indent).StartsWith("- ", StringComparison.Ordinal) ? ParseSequence(indent) : ParseMapping(indent);
        }

        private JsonArray ParseSequence(int indent)
        {
            List<JsonValue> items = [];
            while (!AtEnd && IndentOf(lines[Position]) == indent && Content(lines[Position], indent).StartsWith("- ", StringComparison.Ordinal))
            {
                string item = Content(lines[Position], indent)[2..];
                Position++;
                items.Add(LooksLikeEntry(item) ? ParseMapping(indent + Indent, item) : ParseScalar(item));
            }

            return new JsonArray(items);
        }

        private static bool LooksLikeEntry(string item)
        {
            int colon = item.IndexOf(':', StringComparison.Ordinal);
            return colon > 0 && KeyPattern().IsMatch(item[..colon]) && (colon == item.Length - 1 || item[colon + 1] == ' ');
        }

        private JsonValue ParseScalar(string text)
        {
            if (text.StartsWith('"'))
            {
                return new JsonString(Unquote(text));
            }

            if (IntegerPattern().IsMatch(text))
            {
                if (!long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long n)
                    || n > JsonValue.MaxSafeInteger || n < -JsonValue.MaxSafeInteger)
                {
                    throw Error("integer outside ±(2^53 − 1)");
                }

                return new JsonInt(n);
            }

            if (text is "true" or "false")
            {
                return new JsonBool(text == "true");
            }

            if (!IsSafePlain(text))
            {
                throw Error($"'{text}' must be double-quoted (SPEC §2.5)");
            }

            return new JsonString(text);
        }

        private string Unquote(string text)
        {
            if (text.Length < 2 || text[^1] != '"')
            {
                throw Error("unterminated double-quoted string");
            }

            StringBuilder s = new();
            for (int i = 1; i < text.Length - 1; i++)
            {
                char c = text[i];
                if (c == '"')
                {
                    throw Error("unescaped '\"' inside a quoted string");
                }

                if (c != '\\')
                {
                    s.Append(c);
                    continue;
                }

                if (i + 1 >= text.Length - 1)
                {
                    throw Error("truncated escape");
                }

                char e = text[++i];
                if (e is '"' or '\\')
                {
                    s.Append(e);
                }
                else if (e == 'u' && i + 4 < text.Length - 1
                    && ushort.TryParse(text.AsSpan(i + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort unit))
                {
                    s.Append((char)unit);
                    i += 4;
                }
                else
                {
                    throw Error($"escape '\\{e}' isn't allowed (only \\\", \\\\ and \\uXXXX)");
                }
            }

            return s.ToString();
        }

        private int IndentOf(string line)
        {
            int n = 0;
            while (n < line.Length && line[n] == ' ')
            {
                n++;
            }

            if (n == line.Length)
            {
                throw Error("blank line");
            }

            if (line[n] == '\t')
            {
                throw Error("tab");
            }

            if (n % Indent != 0)
            {
                throw Error($"indentation of {n} spaces isn't a multiple of {Indent}");
            }

            return n;
        }

        private static string Content(string line, int indent)
        {
            return line[indent..];
        }

        private FormatException Error(string message)
        {
            return new FormatException($"front-matter line {Position + 1}: {message}");
        }
    }
}
