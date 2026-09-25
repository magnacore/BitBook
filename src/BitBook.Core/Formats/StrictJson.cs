// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace BitBook.Core.Formats;

/// <summary>
/// A strict parser for BitBook's JSON subset (SPEC §2.4). It rejects fractions, exponents, leading zeros, integers
/// outside ±(2^53 − 1), duplicate member names, unpaired surrogates, invalid UTF-8, a byte-order mark, trailing data,
/// and nesting deeper than <see cref="MaxDepth"/>.
/// </summary>
public static class StrictJson
{
    /// <summary>The deepest nesting accepted, so hostile input can't exhaust the stack.</summary>
    public const int MaxDepth = 64;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Parses UTF-8 bytes.</summary>
    /// <exception cref="FormatException">The input isn't valid JSON in the subset.</exception>
    public static JsonValue Parse(ReadOnlySpan<byte> utf8)
    {
        return TryParse(utf8, out JsonValue? value, out string? error) ? value : throw new FormatException(error);
    }

    /// <summary>Parses UTF-8 bytes.</summary>
    public static bool TryParse(ReadOnlySpan<byte> utf8, [NotNullWhen(true)] out JsonValue? value, [NotNullWhen(false)] out string? error)
    {
        value = null;
        if (utf8.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            error = "byte-order mark";
            return false;
        }

        string text;
        try
        {
            text = Utf8.GetString(utf8);
        }
        catch (DecoderFallbackException)
        {
            error = "invalid UTF-8";
            return false;
        }

        return TryParse(text, out value, out error);
    }

    /// <summary>Parses text.</summary>
    public static bool TryParse(string text, [NotNullWhen(true)] out JsonValue? value, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(text);
        Parser parser = new(text);
        try
        {
            value = parser.ParseDocument();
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

    private ref struct Parser(string text)
    {
        private readonly string _text = text;
        private int _pos;
        private int _depth;

        public JsonValue ParseDocument()
        {
            JsonValue value = ParseValue();
            SkipWhitespace();
            if (_pos != _text.Length)
            {
                throw Error("trailing data");
            }

            return value;
        }

        private JsonValue ParseValue()
        {
            SkipWhitespace();
            if (_pos >= _text.Length)
            {
                throw Error("unexpected end of input");
            }

            char c = _text[_pos];
            return c switch
            {
                '{' => ParseObject(),
                '[' => ParseArray(),
                '"' => new JsonString(ParseString()),
                't' => Literal("true", new JsonBool(true)),
                'f' => Literal("false", new JsonBool(false)),
                'n' => Literal("null", JsonNull.Instance),
                '-' or (>= '0' and <= '9') => ParseNumber(),
                _ => throw Error($"unexpected character '{c}'"),
            };
        }

        private JsonValue Literal(string word, JsonValue value)
        {
            if (string.CompareOrdinal(_text, _pos, word, 0, word.Length) != 0)
            {
                throw Error($"expected {word}");
            }

            _pos += word.Length;
            return value;
        }

        private JsonObject ParseObject()
        {
            Enter();
            _pos++;
            List<KeyValuePair<string, JsonValue>> members = [];
            HashSet<string> names = new(StringComparer.Ordinal);
            SkipWhitespace();
            if (Peek() == '}')
            {
                _pos++;
                _depth--;
                return new JsonObject(members);
            }

            while (true)
            {
                SkipWhitespace();
                if (Peek() != '"')
                {
                    throw Error("expected a member name");
                }

                string name = ParseString();
                if (!names.Add(name))
                {
                    throw Error($"duplicate member '{name}'");
                }

                SkipWhitespace();
                Expect(':');
                members.Add(new(name, ParseValue()));
                SkipWhitespace();
                char next = Peek();
                _pos++;
                if (next == '}')
                {
                    _depth--;
                    return new JsonObject(members);
                }

                if (next != ',')
                {
                    throw Error("expected ',' or '}'");
                }
            }
        }

        private JsonArray ParseArray()
        {
            Enter();
            _pos++;
            List<JsonValue> items = [];
            SkipWhitespace();
            if (Peek() == ']')
            {
                _pos++;
                _depth--;
                return new JsonArray(items);
            }

            while (true)
            {
                items.Add(ParseValue());
                SkipWhitespace();
                char next = Peek();
                _pos++;
                if (next == ']')
                {
                    _depth--;
                    return new JsonArray(items);
                }

                if (next != ',')
                {
                    throw Error("expected ',' or ']'");
                }
            }
        }

        private JsonInt ParseNumber()
        {
            int start = _pos;
            if (Peek() == '-')
            {
                _pos++;
            }

            int digits = _pos;
            while (_pos < _text.Length && char.IsAsciiDigit(_text[_pos]))
            {
                _pos++;
            }

            if (_pos == digits)
            {
                throw Error("expected digits");
            }

            if (_text[digits] == '0' && _pos - digits > 1)
            {
                throw Error("leading zero");
            }

            if (_pos < _text.Length && _text[_pos] is '.' or 'e' or 'E')
            {
                throw Error("only integers are allowed (SPEC §2.4)");
            }

            if (!long.TryParse(_text.AsSpan(start, _pos - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long n)
                || n > JsonValue.MaxSafeInteger || n < -JsonValue.MaxSafeInteger)
            {
                throw Error("integer outside ±(2^53 − 1)");
            }

            return new JsonInt(n);
        }

        private string ParseString()
        {
            _pos++;
            StringBuilder result = new();
            while (true)
            {
                if (_pos >= _text.Length)
                {
                    throw Error("unterminated string");
                }

                char c = _text[_pos++];
                if (c == '"')
                {
                    return result.ToString();
                }

                if (c < 0x20)
                {
                    throw Error("raw control character in a string");
                }

                if (char.IsSurrogate(c))
                {
                    if (!char.IsHighSurrogate(c) || _pos >= _text.Length || !char.IsLowSurrogate(_text[_pos]))
                    {
                        throw Error("unpaired surrogate");
                    }

                    result.Append(c).Append(_text[_pos++]);
                    continue;
                }

                if (c != '\\')
                {
                    result.Append(c);
                    continue;
                }

                if (_pos >= _text.Length)
                {
                    throw Error("truncated escape");
                }

                char e = _text[_pos++];
                switch (e)
                {
                    case '"': result.Append('"'); break;
                    case '\\': result.Append('\\'); break;
                    case '/': result.Append('/'); break;
                    case 'b': result.Append('\b'); break;
                    case 'f': result.Append('\f'); break;
                    case 'n': result.Append('\n'); break;
                    case 'r': result.Append('\r'); break;
                    case 't': result.Append('\t'); break;
                    case 'u':
                        char unit = ReadHex4();
                        if (char.IsHighSurrogate(unit))
                        {
                            if (_pos + 6 > _text.Length || _text[_pos] != '\\' || _text[_pos + 1] != 'u')
                            {
                                throw Error("unpaired surrogate");
                            }

                            _pos += 2;
                            char low = ReadHex4();
                            if (!char.IsLowSurrogate(low))
                            {
                                throw Error("unpaired surrogate");
                            }

                            result.Append(unit).Append(low);
                        }
                        else if (char.IsLowSurrogate(unit))
                        {
                            throw Error("unpaired surrogate");
                        }
                        else
                        {
                            result.Append(unit);
                        }

                        break;
                    default:
                        throw Error($"bad escape '\\{e}'");
                }
            }
        }

        private char ReadHex4()
        {
            if (_pos + 4 > _text.Length
                || !ushort.TryParse(_text.AsSpan(_pos, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort unit))
            {
                throw Error("bad \\u escape");
            }

            _pos += 4;
            return (char)unit;
        }

        private void Enter()
        {
            if (++_depth > MaxDepth)
            {
                throw Error($"nesting deeper than {MaxDepth}");
            }
        }

        private readonly char Peek()
        {
            return _pos < _text.Length ? _text[_pos] : '\0';
        }

        private void Expect(char c)
        {
            if (Peek() != c)
            {
                throw Error($"expected '{c}'");
            }

            _pos++;
        }

        private void SkipWhitespace()
        {
            while (_pos < _text.Length && _text[_pos] is ' ' or '\t' or '\n' or '\r')
            {
                _pos++;
            }
        }

        private readonly FormatException Error(string message)
        {
            return new FormatException($"{message} at character {_pos}");
        }
    }
}
