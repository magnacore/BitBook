// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using BitBook.Core.Formats;
using BitBook.Core.Messages;
using Tomlyn.Parsing;
using Tomlyn.Syntax;

namespace BitBook.Core.Settings;

/// <summary>A problem found in <c>bitbook.toml</c>.</summary>
/// <param name="Key">The dotted key (<c>retention.months</c>), or empty for syntax errors.</param>
/// <param name="Line">The 1-based line.</param>
/// <param name="Message">What's wrong.</param>
public sealed record SettingsProblem(string Key, int Line, string Message)
{
    /// <inheritdoc />
    public override string ToString()
    {
        return Key.Length == 0 ? $"bitbook.toml line {Line}: {Message}" : $"bitbook.toml line {Line}, {Key}: {Message}";
    }
}

/// <summary>One setting as clients show it (SPEC §15).</summary>
/// <param name="Key">The dotted key, for example <c>retention.months</c>.</param>
/// <param name="Shared">Whether it syncs to the user's other devices through the self feed.</param>
/// <param name="Value">Its value, in the shape of a <c>setting.set</c> value.</param>
/// <param name="Rule">Its valid values, in plain words.</param>
public sealed record SettingValue(string Key, bool Shared, JsonValue Value, string Rule);

/// <summary>
/// Reads, validates and writes back <c>bitbook.toml</c> (SPEC §15, E6). Reading is strict: a syntax error, wrong type
/// or out-of-range value makes the whole file unusable, because guessing could delete data. Unknown keys are kept in
/// the file and reported as warnings.
/// </summary>
public static partial class SettingsFile
{
    /// <summary>The text of a new <c>bitbook.toml</c>: every setting at its default, with comments.</summary>
    public const string DefaultText = """
        # BitBook settings (SPEC §15). Shared settings sync to your other devices; the rest stay on this device.

        [retention]
        months = 6                    # shared: how long friends' posts and media are kept
        snapshot_interval_days = 30

        [storage]
        disk_cap_gb = 50
        trash_months = 6              # how long removed files wait in .local/trash/ (0: deleted at the next run)

        [media]
        auto_download_mb = 50
        close_friends_auto_download_mb = 500
        max_attachment_mb = 2048      # shared
        seeding_window_days = 14
        downscale_video_1080p = false # shared

        [network]
        relays = []                   # shared: your own relays, for example "https://relay.example.org"
        dht = true
        dht_publish = true
        dht_public_bootstrap = true   # fall back to public Mainline bootstrap servers
        mdns = "trusted"              # trusted | always | off
        mdns_trusted = []             # networks marked as trusted on this device

        [unlock]
        mode = "passphrase"           # passphrase | keyring | plaintext (headless nodes only)

        [ui]
        theme = "system"              # shared: system | light | dark

        """;

    private static readonly IReadOnlyDictionary<string, Spec> Specs = new Spec[]
    {
        new IntSpec("retention.months", Shared: true, 1, 1200),
        new IntSpec("retention.snapshot_interval_days", Shared: false, 1, 3650),
        new IntSpec("storage.disk_cap_gb", Shared: false, 1, 1_000_000),
        new IntSpec("storage.trash_months", Shared: false, 0, 1200),
        new IntSpec("media.auto_download_mb", Shared: false, 0, 1_048_576),
        new IntSpec("media.close_friends_auto_download_mb", Shared: false, 0, 1_048_576),
        new IntSpec("media.max_attachment_mb", Shared: true, 1, 1_048_576),
        new IntSpec("media.seeding_window_days", Shared: false, 0, 3650),
        new BoolSpec("media.downscale_video_1080p", Shared: true),
        new ListSpec("network.relays", Shared: true, 16, IsRelayUrl, "an absolute https:// URL without user info, query or fragment, and not one of n0's relays (BitBook uses none of their services)"),
        new BoolSpec("network.dht", Shared: false),
        new BoolSpec("network.dht_publish", Shared: false),
        new BoolSpec("network.dht_public_bootstrap", Shared: false),
        new ChoiceSpec("network.mdns", Shared: false, ["trusted", "always", "off"]),
        new ListSpec("network.mdns_trusted", Shared: false, 1024, s => FingerprintPattern().IsMatch(s), "32 lowercase hex characters"),
        new ChoiceSpec("unlock.mode", Shared: false, ["passphrase", "keyring", "plaintext"]),
        new ChoiceSpec("ui.theme", Shared: true, ["system", "light", "dark"]),
    }.ToDictionary(s => s.Key, StringComparer.Ordinal);

    /// <summary>The keys synced through the self feed (SPEC §15).</summary>
    public static IReadOnlySet<string> SharedKeys { get; } = Specs.Values.Where(s => s.Shared).Select(s => s.Key).ToHashSet(StringComparer.Ordinal);

    /// <summary>Parses and validates the file. Missing keys take their defaults.</summary>
    /// <param name="text">The file's text.</param>
    /// <param name="settings">The settings, when there are no errors.</param>
    /// <param name="errors">Everything that makes the file unusable.</param>
    /// <param name="warnings">Unknown keys and tables, kept but ignored.</param>
    public static bool TryParse(string text, [NotNullWhen(true)] out BitBookSettings? settings, out IReadOnlyList<SettingsProblem> errors, out IReadOnlyList<SettingsProblem> warnings)
    {
        ArgumentNullException.ThrowIfNull(text);
        settings = null;
        List<SettingsProblem> errorList = [];
        List<SettingsProblem> warningList = [];
        errors = errorList;
        warnings = warningList;

        DocumentSyntax document = SyntaxParser.Parse(text, "bitbook.toml", validate: true);
        if (document.HasErrors)
        {
            errorList.AddRange(document.Diagnostics.Where(d => d.Kind == DiagnosticMessageKind.Error).Select(d => new SettingsProblem(string.Empty, d.Span.Start.Line + 1, d.Message)));
            return false;
        }

        Dictionary<string, object> values = new(StringComparer.Ordinal);
        foreach ((string key, KeyValueSyntax entry) in Entries(document, warningList))
        {
            if (!Specs.TryGetValue(key, out Spec? spec))
            {
                warningList.Add(new SettingsProblem(key, Line(entry), "unknown setting, ignored"));
                continue;
            }

            string? error = spec.TryRead(ToJson(entry.Value), out object? value);
            if (error is not null)
            {
                errorList.Add(new SettingsProblem(key, Line(entry), error));
            }
            else
            {
                values[key] = value!;
            }
        }

        if (errorList.Count != 0)
        {
            return false;
        }

        settings = Build(values, BitBookSettings.Default);
        return true;
    }

    /// <summary>Whether <paramref name="key"/> is a setting this version knows (SPEC §15), shared or not.</summary>
    public static bool IsKnown(string key)
    {
        return Specs.ContainsKey(key);
    }

    /// <summary>Whether a <c>setting.set</c> takes part in the fold (SPEC §7.5, §15): a shared key with a valid value.</summary>
    public static bool IsValidShared(string key, JsonValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Specs.TryGetValue(key, out Spec? spec) && spec.Shared && spec.TryRead(value, out _) is null;
    }

    /// <summary>
    /// Applies shared values from the self feed (<c>setting.set</c>, folded by <c>SelfFold</c>) over the file's settings
    /// (SPEC §15). Keys that aren't shared, and invalid values, are ignored and returned.
    /// </summary>
    public static BitBookSettings ApplyShared(BitBookSettings settings, IReadOnlyDictionary<string, JsonValue> shared, out IReadOnlyList<string> ignored)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(shared);
        Dictionary<string, object> values = new(StringComparer.Ordinal);
        List<string> skipped = [];
        foreach ((string key, JsonValue value) in shared.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (Specs.TryGetValue(key, out Spec? spec) && spec.Shared && spec.TryRead(value, out object? parsed) is null)
            {
                values[key] = parsed!;
            }
            else
            {
                skipped.Add(key);
            }
        }

        ignored = skipped;
        return Build(values, settings);
    }

    /// <summary>Every known setting with its value in <paramref name="settings"/>, sorted by key.</summary>
    public static IReadOnlyList<SettingValue> Describe(BitBookSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return [.. Specs.Values.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => new SettingValue(s.Key, s.Shared, ToJsonValue(Current(settings, s.Key)), s.Rule))];
    }

    /// <summary>
    /// Sets one key in the file's text, keeping comments, layout and unknown keys, and adding the key if it's missing.
    /// Returns why it can't be set (an unknown key, an invalid value, a file that isn't valid TOML or wouldn't be valid
    /// afterwards), with <paramref name="updated"/> the text unchanged; or <see langword="null"/>.
    /// </summary>
    public static string? TrySet(string text, string key, JsonValue value, out string updated)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        updated = text;
        if (!Specs.TryGetValue(key, out Spec? spec))
        {
            return $"{key} is an unknown setting";
        }

        if (spec.TryRead(value, out object? parsed) is string invalid)
        {
            return $"{key} {invalid}";
        }

        DocumentSyntax document = SyntaxParser.Parse(text, "bitbook.toml", validate: true);
        if (document.HasErrors)
        {
            return "bitbook.toml isn't valid TOML; fix it first";
        }

        if (Entries(document, []).FirstOrDefault(e => e.Key == key).Entry is KeyValueSyntax entry)
        {
            Replace(entry, parsed!);
        }
        else
        {
            Append(document, key, parsed!);
        }

        string written = document.ToString();
        if (!TryParse(written, out _, out IReadOnlyList<SettingsProblem> errors, out _))
        {
            return $"bitbook.toml wouldn't be valid: {string.Join("; ", errors)}";
        }

        updated = written;
        return null;
    }

    /// <summary>
    /// Writes the effective shared values back into the file's text "for readability" (SPEC §15), keeping comments,
    /// layout and unknown keys. Returns the text unchanged if nothing differs, or if the text isn't valid TOML.
    /// </summary>
    public static string WriteShared(string text, BitBookSettings effective)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(effective);
        DocumentSyntax document = SyntaxParser.Parse(text, "bitbook.toml", validate: true);
        if (document.HasErrors)
        {
            return text;
        }

        Dictionary<string, KeyValueSyntax> entries = Entries(document, []).ToDictionary(e => e.Key, e => e.Entry, StringComparer.Ordinal);
        bool changed = false;
        foreach (string key in SharedKeys.Order(StringComparer.Ordinal))
        {
            object wanted = Current(effective, key);
            if (entries.TryGetValue(key, out KeyValueSyntax? entry))
            {
                if (Specs[key].TryRead(ToJson(entry.Value), out object? now) is null && SameValue(now!, wanted))
                {
                    continue;
                }

                Replace(entry, wanted);
            }
            else
            {
                Append(document, key, wanted);
            }

            changed = true;
        }

        return changed ? document.ToString() : text;
    }

    private static IEnumerable<(string Key, KeyValueSyntax Entry)> Entries(DocumentSyntax document, List<SettingsProblem> warnings)
    {
        foreach (KeyValueSyntax entry in document.KeyValues)
        {
            yield return (KeyText(entry.Key!), entry);
        }

        foreach (TableSyntaxBase table in document.Tables)
        {
            string name = KeyText(table.Name!);
            if (table is TableArraySyntax)
            {
                warnings.Add(new SettingsProblem(name, table.Span.Start.Line + 1, "unknown table array, ignored"));
                continue;
            }

            foreach (KeyValueSyntax entry in table.Items)
            {
                yield return ($"{name}.{KeyText(entry.Key!)}", entry);
            }
        }
    }

    private static string KeyText(KeySyntax key)
    {
        IEnumerable<string> parts = new[] { Part(key.Key!) }.Concat(key.DotKeys.Select(d => Part(d.Key!)));
        return string.Join('.', parts);

        static string Part(BareKeyOrStringValueSyntax part)
        {
            return part switch
            {
                BareKeySyntax bare => bare.Key!.Text!,
                StringValueSyntax quoted => quoted.Value!,
                _ => part.ToString()!,
            };
        }
    }

    private static int Line(SyntaxNode node)
    {
        return node.Span.Start.Line + 1;
    }

    /// <summary>A TOML value as the JSON model (the same shape as <c>setting.set</c> values), or null for other types.</summary>
    private static JsonValue? ToJson(ValueSyntax? value)
    {
        return value switch
        {
            IntegerValueSyntax i when i.Value is >= -JsonValue.MaxSafeInteger and <= JsonValue.MaxSafeInteger => new JsonInt(i.Value),
            BooleanValueSyntax b => new JsonBool(b.Value),
            StringValueSyntax s => new JsonString(s.Value!),
            ArraySyntax a => a.Items.Select(item => ToJson(item.Value)).ToList() is List<JsonValue?> items && items.All(x => x is not null)
                ? new JsonArray(items!)
                : null,
            _ => null,
        };
    }

    private static BitBookSettings Build(Dictionary<string, object> v, BitBookSettings b)
    {
        return new BitBookSettings(
            new RetentionSettings(Int(v, "retention.months", b.Retention.Months), Int(v, "retention.snapshot_interval_days", b.Retention.SnapshotIntervalDays)),
            new StorageSettings(Int(v, "storage.disk_cap_gb", b.Storage.DiskCapGb), Int(v, "storage.trash_months", b.Storage.TrashMonths)),
            new MediaSettings(
                Int(v, "media.auto_download_mb", b.Media.AutoDownloadMb),
                Int(v, "media.close_friends_auto_download_mb", b.Media.CloseFriendsAutoDownloadMb),
                Int(v, "media.max_attachment_mb", b.Media.MaxAttachmentMb),
                Int(v, "media.seeding_window_days", b.Media.SeedingWindowDays),
                Bool(v, "media.downscale_video_1080p", b.Media.DownscaleVideo1080p)),
            new NetworkSettings(
                List(v, "network.relays", b.Network.Relays),
                Bool(v, "network.dht", b.Network.Dht),
                Bool(v, "network.dht_publish", b.Network.DhtPublish),
                Bool(v, "network.dht_public_bootstrap", b.Network.DhtPublicBootstrap),
                v.TryGetValue("network.mdns", out object? mdns) ? Enum.Parse<MdnsMode>((string)mdns, ignoreCase: true) : b.Network.Mdns,
                List(v, "network.mdns_trusted", b.Network.MdnsTrusted)),
            new UnlockSettings(v.TryGetValue("unlock.mode", out object? mode) ? Enum.Parse<UnlockMode>((string)mode, ignoreCase: true) : b.Unlock.Mode),
            new UiSettings(v.TryGetValue("ui.theme", out object? theme) ? Enum.Parse<ThemeMode>((string)theme, ignoreCase: true) : b.Ui.Theme));

        static int Int(Dictionary<string, object> v, string key, int fallback) => v.TryGetValue(key, out object? x) ? checked((int)(long)x) : fallback;
        static bool Bool(Dictionary<string, object> v, string key, bool fallback) => v.TryGetValue(key, out object? x) ? (bool)x : fallback;
        static IReadOnlyList<string> List(Dictionary<string, object> v, string key, IReadOnlyList<string> fallback) => v.TryGetValue(key, out object? x) ? (IReadOnlyList<string>)x : fallback;
    }

    private static object Current(BitBookSettings s, string key)
    {
        return key switch
        {
            "retention.months" => (long)s.Retention.Months,
            "retention.snapshot_interval_days" => (long)s.Retention.SnapshotIntervalDays,
            "storage.disk_cap_gb" => (long)s.Storage.DiskCapGb,
            "storage.trash_months" => (long)s.Storage.TrashMonths,
            "media.auto_download_mb" => (long)s.Media.AutoDownloadMb,
            "media.close_friends_auto_download_mb" => (long)s.Media.CloseFriendsAutoDownloadMb,
            "media.max_attachment_mb" => (long)s.Media.MaxAttachmentMb,
            "media.seeding_window_days" => (long)s.Media.SeedingWindowDays,
            "media.downscale_video_1080p" => s.Media.DownscaleVideo1080p,
            "network.relays" => s.Network.Relays,
            "network.dht" => s.Network.Dht,
            "network.dht_publish" => s.Network.DhtPublish,
            "network.dht_public_bootstrap" => s.Network.DhtPublicBootstrap,
            "network.mdns" => s.Network.Mdns.ToString().ToLowerInvariant(),
            "network.mdns_trusted" => s.Network.MdnsTrusted,
            "unlock.mode" => s.Unlock.Mode.ToString().ToLowerInvariant(),
            "ui.theme" => s.Ui.Theme.ToString().ToLowerInvariant(),
            _ => throw new ArgumentException($"{key} is an unknown setting", nameof(key)),
        };
    }

    private static JsonValue ToJsonValue(object value)
    {
        return value switch
        {
            long l => new JsonInt(l),
            bool b => new JsonBool(b),
            string s => new JsonString(s),
            IReadOnlyList<string> list => new JsonArray([.. list.Select(i => (JsonValue)new JsonString(i))]),
            _ => throw new ArgumentException("unsupported setting value", nameof(value)),
        };
    }

    private static bool SameValue(object a, object b)
    {
        return a is IReadOnlyList<string> x && b is IReadOnlyList<string> y ? x.SequenceEqual(y, StringComparer.Ordinal) : a.Equals(b);
    }

    private static ValueSyntax ToSyntax(object value)
    {
        return value switch
        {
            long l => new IntegerValueSyntax(l),
            bool b => new BooleanValueSyntax(b),
            string s => new StringValueSyntax(s),
            IReadOnlyList<string> list => new ArraySyntax([.. list]),
            _ => throw new ArgumentException("unsupported setting value", nameof(value)),
        };
    }

    /// <summary>Replaces a value, moving the old value's trailing trivia (a comment) to the new one.</summary>
    private static void Replace(KeyValueSyntax entry, object value)
    {
        ValueSyntax replacement = ToSyntax(value);
        SyntaxToken? oldLast = LastToken(entry.Value);
        SyntaxToken? newLast = LastToken(replacement);
        if (oldLast is not null && newLast is not null)
        {
            newLast.TrailingTrivia = oldLast.TrailingTrivia;
        }

        entry.Value = replacement;
    }

    private static SyntaxToken? LastToken(ValueSyntax? value)
    {
        return value switch
        {
            IntegerValueSyntax i => i.Token,
            BooleanValueSyntax b => b.Token,
            StringValueSyntax s => s.Token,
            ArraySyntax a => a.CloseBracket,
            _ => null,
        };
    }

    private static void Append(DocumentSyntax document, string key, object value)
    {
        int dot = key.IndexOf('.', StringComparison.Ordinal);
        string tableName = key[..dot];
        KeyValueSyntax entry = new(key[(dot + 1)..], ToSyntax(value));
        TableSyntaxBase? table = document.Tables.FirstOrDefault(t => t is TableSyntax && KeyText(t.Name!) == tableName);
        if (table is null)
        {
            table = new TableSyntax(tableName);
            document.Tables.Add(table);
        }

        table.Items.Add(entry);
    }

    private static bool IsRelayUrl(string text)
    {
        return Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0
            && uri.Query.Length == 0 && uri.Fragment.Length == 0 && !text.Contains(' ', StringComparison.Ordinal) && !AddressRules.IsN0(uri);
    }

    [GeneratedRegex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex FingerprintPattern();

    /// <summary>One known key and how to read and check its value.</summary>
    private abstract record Spec(string Key, bool Shared)
    {
        /// <summary>The valid values, in plain words.</summary>
        public abstract string Rule { get; }

        /// <summary>Reads a value, or returns why it's invalid.</summary>
        public abstract string? TryRead(JsonValue? value, out object? parsed);
    }

    private sealed record IntSpec(string Key, bool Shared, long Min, long Max) : Spec(Key, Shared)
    {
        public override string Rule => $"an integer from {Min} to {Max}";

        public override string? TryRead(JsonValue? value, out object? parsed)
        {
            parsed = null;
            if (value is not JsonInt i || i.Value < Min || i.Value > Max)
            {
                return $"must be an integer from {Min} to {Max}";
            }

            parsed = i.Value;
            return null;
        }
    }

    private sealed record BoolSpec(string Key, bool Shared) : Spec(Key, Shared)
    {
        public override string Rule => "true or false";

        public override string? TryRead(JsonValue? value, out object? parsed)
        {
            parsed = (value as JsonBool)?.Value;
            return parsed is null ? "must be true or false" : null;
        }
    }

    private sealed record ChoiceSpec(string Key, bool Shared, string[] Choices) : Spec(Key, Shared)
    {
        public override string Rule => $"one of {string.Join(", ", Choices.Select(c => $"\"{c}\""))}";

        public override string? TryRead(JsonValue? value, out object? parsed)
        {
            parsed = value is JsonString s && Choices.Contains(s.Value, StringComparer.Ordinal) ? s.Value : null;
            return parsed is null ? $"must be one of {string.Join(", ", Choices.Select(c => $"\"{c}\""))}" : null;
        }
    }

    private sealed record ListSpec(string Key, bool Shared, int MaxItems, Func<string, bool> IsValid, string ItemRule) : Spec(Key, Shared)
    {
        public override string Rule => $"up to {MaxItems} distinct values, each {ItemRule}";

        public override string? TryRead(JsonValue? value, out object? parsed)
        {
            parsed = null;
            if (value is not JsonArray array || array.Items.Any(i => i is not JsonString))
            {
                return "must be a list of strings";
            }

            List<string> items = [.. array.Items.Cast<JsonString>().Select(s => s.Value)];
            if (items.Count > MaxItems || items.Distinct(StringComparer.Ordinal).Count() != items.Count)
            {
                return $"must list at most {MaxItems} distinct values";
            }

            string? bad = items.FirstOrDefault(i => !IsValid(i));
            if (bad is not null)
            {
                return $"'{bad}' isn't {ItemRule}";
            }

            parsed = items;
            return null;
        }
    }
}
