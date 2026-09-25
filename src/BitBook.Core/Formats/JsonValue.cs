// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;

namespace BitBook.Core.Formats;

/// <summary>
/// An immutable value in BitBook's JSON subset (SPEC §2.4): <c>null</c>, booleans, integers within ±(2^53 − 1),
/// strings, arrays and objects. It also models Markdown front-matter (SPEC §2.5), which uses the same subset.
/// </summary>
public abstract class JsonValue
{
    private protected JsonValue()
    {
    }

    /// <summary>The largest integer JCS represents exactly (ECMAScript numbers).</summary>
    public const long MaxSafeInteger = (1L << 53) - 1;
}

/// <summary>JSON <c>null</c>.</summary>
public sealed class JsonNull : JsonValue
{
    private JsonNull()
    {
    }

    /// <summary>The single instance.</summary>
    public static JsonNull Instance { get; } = new();
}

/// <summary>A JSON boolean.</summary>
/// <param name="value">The value.</param>
public sealed class JsonBool(bool value) : JsonValue
{
    /// <summary>The value.</summary>
    public bool Value { get; } = value;
}

/// <summary>A JSON integer within ±(2^53 − 1).</summary>
public sealed class JsonInt : JsonValue
{
    /// <summary>Creates an integer value.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is outside ±(2^53 − 1).</exception>
    public JsonInt(long value)
    {
        if (value > MaxSafeInteger || value < -MaxSafeInteger)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "Integers must be within ±(2^53 − 1) (SPEC §2.4).");
        }

        Value = value;
    }

    /// <summary>The value.</summary>
    public long Value { get; }
}

/// <summary>A JSON string.</summary>
/// <param name="value">The value.</param>
public sealed class JsonString(string value) : JsonValue
{
    /// <summary>The value.</summary>
    public string Value { get; } = value ?? throw new ArgumentNullException(nameof(value));
}

/// <summary>A JSON array.</summary>
public sealed class JsonArray : JsonValue
{
    /// <summary>Creates an array (the items are copied).</summary>
    public JsonArray(IEnumerable<JsonValue> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        Items = [.. items];
    }

    /// <summary>The items.</summary>
    public IReadOnlyList<JsonValue> Items { get; }
}

/// <summary>A JSON object. Member order is kept as written; the canonical form sorts it (SPEC §2.4).</summary>
public sealed class JsonObject : JsonValue
{
    private readonly Dictionary<string, JsonValue> _byName;

    /// <summary>Creates an object.</summary>
    /// <exception cref="ArgumentException">A member name appears twice.</exception>
    public JsonObject(IEnumerable<KeyValuePair<string, JsonValue>> members)
    {
        ArgumentNullException.ThrowIfNull(members);
        Members = [.. members];
        _byName = new Dictionary<string, JsonValue>(Members.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, JsonValue> member in Members)
        {
            if (!_byName.TryAdd(member.Key, member.Value))
            {
                throw new ArgumentException($"Duplicate member '{member.Key}'.", nameof(members));
            }
        }
    }

    /// <summary>The members in their written order.</summary>
    public IReadOnlyList<KeyValuePair<string, JsonValue>> Members { get; }

    /// <summary>Looks up a member.</summary>
    public bool TryGet(string name, [NotNullWhen(true)] out JsonValue? value)
    {
        return _byName.TryGetValue(name, out value);
    }

    /// <summary>A string member, or <see langword="null"/> if it's missing or not a string.</summary>
    public string? GetString(string name)
    {
        return TryGet(name, out JsonValue? value) && value is JsonString s ? s.Value : null;
    }

    /// <summary>An integer member, or <see langword="null"/> if it's missing or not an integer.</summary>
    public long? GetInt(string name)
    {
        return TryGet(name, out JsonValue? value) && value is JsonInt i ? i.Value : null;
    }

    /// <summary>A copy without <paramref name="name"/>.</summary>
    public JsonObject Without(string name)
    {
        return new JsonObject(Members.Where(m => !string.Equals(m.Key, name, StringComparison.Ordinal)));
    }

    /// <summary>A copy with <paramref name="name"/> set to <paramref name="value"/> (appended, or replaced in place).</summary>
    public JsonObject With(string name, JsonValue value)
    {
        bool replaced = false;
        List<KeyValuePair<string, JsonValue>> members = [];
        foreach (KeyValuePair<string, JsonValue> m in Members)
        {
            if (string.Equals(m.Key, name, StringComparison.Ordinal))
            {
                members.Add(new(name, value));
                replaced = true;
            }
            else
            {
                members.Add(m);
            }
        }

        if (!replaced)
        {
            members.Add(new(name, value));
        }

        return new JsonObject(members);
    }
}
