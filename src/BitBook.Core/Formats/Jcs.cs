// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Text;

namespace BitBook.Core.Formats;

/// <summary>
/// The RFC 8785 (JCS) canonical form for BitBook's JSON subset (SPEC §2.4): members sorted by UTF-16 code units
/// (which is <see cref="string.CompareOrdinal(string, string)"/>), ECMAScript string escaping, integers in decimal,
/// no whitespace.
/// </summary>
public static class Jcs
{
    /// <summary>The canonical form as a string.</summary>
    public static string Serialize(JsonValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        StringBuilder output = new();
        Write(value, output);
        return output.ToString();
    }

    /// <summary>The canonical form as UTF-8 bytes (the stored form of a signed document, SPEC §2.4).</summary>
    public static byte[] SerializeUtf8(JsonValue value)
    {
        return Encoding.UTF8.GetBytes(Serialize(value));
    }

    private static void Write(JsonValue value, StringBuilder output)
    {
        switch (value)
        {
            case JsonNull:
                output.Append("null");
                break;
            case JsonBool b:
                output.Append(b.Value ? "true" : "false");
                break;
            case JsonInt i:
                output.Append(i.Value.ToString(CultureInfo.InvariantCulture));
                break;
            case JsonString s:
                WriteString(s.Value, output);
                break;
            case JsonArray a:
                output.Append('[');
                for (int k = 0; k < a.Items.Count; k++)
                {
                    if (k > 0)
                    {
                        output.Append(',');
                    }

                    Write(a.Items[k], output);
                }

                output.Append(']');
                break;
            case JsonObject o:
                output.Append('{');
                bool first = true;
                foreach (KeyValuePair<string, JsonValue> member in o.Members.OrderBy(m => m.Key, StringComparer.Ordinal))
                {
                    if (!first)
                    {
                        output.Append(',');
                    }

                    first = false;
                    WriteString(member.Key, output);
                    output.Append(':');
                    Write(member.Value, output);
                }

                output.Append('}');
                break;
            default:
                throw new ArgumentException($"Unknown JSON value {value.GetType().Name}.", nameof(value));
        }
    }

    private static void WriteString(string s, StringBuilder output)
    {
        output.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': output.Append("\\\""); break;
                case '\\': output.Append("\\\\"); break;
                case '\b': output.Append("\\b"); break;
                case '\t': output.Append("\\t"); break;
                case '\n': output.Append("\\n"); break;
                case '\f': output.Append("\\f"); break;
                case '\r': output.Append("\\r"); break;
                case < ' ':
                    output.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    break;
                default:
                    output.Append(c);
                    break;
            }
        }

        output.Append('"');
    }
}
