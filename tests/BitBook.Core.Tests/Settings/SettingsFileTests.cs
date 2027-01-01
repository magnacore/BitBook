// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.RegularExpressions;
using BitBook.Core.Formats;
using BitBook.Core.Settings;

namespace BitBook.Core.Tests.Settings;

/// <summary><c>bitbook.toml</c>: defaults, strict validation, shared overrides and write-back (SPEC §15, E6).</summary>
public sealed partial class SettingsFileTests
{
    [Fact]
    public void TheDefaultFileAndAnEmptyFileGiveTheDefaults()
    {
        Assert.True(SettingsFile.TryParse(SettingsFile.DefaultText, out BitBookSettings? settings, out IReadOnlyList<SettingsProblem> errors, out IReadOnlyList<SettingsProblem> warnings), string.Join("; ", errors));
        Assert.Equal(BitBookSettings.Default, settings);
        Assert.Empty(warnings);
        Assert.Empty(BitBookSettings.Default.Network.Relays); // never a third-party relay by default (invariant 7)

        Assert.True(SettingsFile.TryParse(string.Empty, out BitBookSettings? empty, out _, out _));
        Assert.Equal(BitBookSettings.Default, empty);
    }

    [Fact]
    public void TheTrashKeepsWhatTheMonthsSay()
    {
        // SPEC 1.4: storage.trash_months, device-local, 0 to 1200 (0 empties it at every run).
        Assert.True(SettingsFile.TryParse("[storage]\ntrash_months = 0\n", out BitBookSettings? none, out IReadOnlyList<SettingsProblem> errors, out _), string.Join("; ", errors));
        Assert.Equal(0, none.Storage.TrashMonths);
        Assert.True(SettingsFile.TryParse("[storage]\ntrash_months = 24\n", out BitBookSettings? two, out _, out _));
        Assert.Equal(24, two.Storage.TrashMonths);
        Assert.Equal(6, BitBookSettings.Default.Storage.TrashMonths);
    }

    [Fact]
    public void TheSpecExampleIsValid()
    {
        string spec = File.ReadAllText(TestVectors.RepoPath("SPEC.md"));
        string example = SpecExample().Match(spec).Groups[1].Value;
        Assert.Contains("[unlock]", example, StringComparison.Ordinal);
        Assert.True(SettingsFile.TryParse(example, out BitBookSettings? settings, out IReadOnlyList<SettingsProblem> errors, out _), string.Join("; ", errors));
        Assert.Equal(["https://relay.example.org"], settings.Network.Relays);
        Assert.Equal(MdnsMode.Trusted, settings.Network.Mdns);
        Assert.Equal(BitBookSettings.Default with { Network = settings.Network }, settings);
    }

    [Theory]
    [InlineData("[retention]\nmonths = 0\n", "retention.months", 2)]
    [InlineData("[retention]\nmonths = \"6\"\n", "retention.months", 2)]
    [InlineData("[retention]\nmonths = 6.5\n", "retention.months", 2)]
    [InlineData("\n[storage]\ndisk_cap_gb = 99999999999\n", "storage.disk_cap_gb", 3)]
    [InlineData("\n[storage]\ntrash_months = 1201\n", "storage.trash_months", 3)]
    [InlineData("\n[storage]\ntrash_months = -1\n", "storage.trash_months", 3)]
    [InlineData("[network]\nmdns = \"sometimes\"\n", "network.mdns", 2)]
    [InlineData("[network]\nmdns = \"Trusted\"\n", "network.mdns", 2)]
    [InlineData("[network]\ndht = \"yes\"\n", "network.dht", 2)]
    [InlineData("[network]\nrelays = [\"http://relay.example.org\"]\n", "network.relays", 2)]
    [InlineData("[network]\nrelays = [\"https://user@relay.example.org\"]\n", "network.relays", 2)]
    [InlineData("[network]\nrelays = [\"https://a.example\", \"https://a.example\"]\n", "network.relays", 2)]
    [InlineData("[network]\nrelays = [\"https://a.example\", 3]\n", "network.relays", 2)]
    [InlineData("[network]\nrelays = [\"https://euw1-1.relay.iroh.network/\"]\n", "network.relays", 2)]
    [InlineData("[network]\nmdns_trusted = [\"0123456789ABCDEF0123456789abcdef\"]\n", "network.mdns_trusted", 2)]
    [InlineData("[unlock]\nmode = \"none\"\n", "unlock.mode", 2)]
    [InlineData("[ui]\ntheme = \"blue\"\n", "ui.theme", 2)]
    [InlineData("[ui]\ntheme = \"Dark\"\n", "ui.theme", 2)]
    [InlineData("retention.months = -1\n", "retention.months", 1)]
    public void InvalidValuesMakeTheFileUnusableAndNameTheKey(string text, string key, int line)
    {
        Assert.False(SettingsFile.TryParse(text, out BitBookSettings? settings, out IReadOnlyList<SettingsProblem> errors, out _));
        Assert.Null(settings);
        SettingsProblem problem = Assert.Single(errors);
        Assert.Equal(key, problem.Key);
        Assert.Equal(line, problem.Line);
    }

    [Theory]
    [InlineData("[retention]\nmonths = \n")]
    [InlineData("[retention]\nmonths = 6\nmonths = 7\n")]
    [InlineData("[retention]\nmonths = 6\n[retention]\nsnapshot_interval_days = 3\n")]
    [InlineData("[retention\n")]
    public void SyntaxErrorsAndDuplicatesAreRejected(string text)
    {
        Assert.False(SettingsFile.TryParse(text, out _, out IReadOnlyList<SettingsProblem> errors, out _));
        Assert.NotEmpty(errors);
    }

    [Fact]
    public void UnknownKeysAreWarningsAndDottedKeysWork()
    {
        const string text = "future = 1\nretention.months = 3\n[media]\nav1 = true\n[[plugins]]\nid = \"x\"\n[network]\nmdns = \"off\"\nmdns_trusted = [\"0123456789abcdef0123456789abcdef\"]\n";
        Assert.True(SettingsFile.TryParse(text, out BitBookSettings? settings, out IReadOnlyList<SettingsProblem> errors, out IReadOnlyList<SettingsProblem> warnings), string.Join("; ", errors));
        Assert.Equal(3, settings.Retention.Months);
        Assert.Equal(MdnsMode.Off, settings.Network.Mdns);
        Assert.Single(settings.Network.MdnsTrusted);
        Assert.Equal(["future", "media.av1", "plugins"], warnings.Select(w => w.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void SharedValuesFromTheSelfFeedOverrideOnlySharedKeysWithValidValues()
    {
        Dictionary<string, JsonValue> shared = new(StringComparer.Ordinal)
        {
            ["retention.months"] = new JsonInt(12),
            ["media.downscale_video_1080p"] = new JsonBool(true),
            ["network.relays"] = new JsonArray([new JsonString("https://relay.mine.example")]),
            ["ui.theme"] = new JsonString("dark"),
            ["media.max_attachment_mb"] = new JsonInt(0), // invalid: ignored
            ["storage.disk_cap_gb"] = new JsonInt(10), // device-local: ignored
            ["unknown.key"] = new JsonBool(true),
        };
        BitBookSettings effective = SettingsFile.ApplyShared(BitBookSettings.Default, shared, out IReadOnlyList<string> ignored);
        Assert.Equal(12, effective.Retention.Months);
        Assert.True(effective.Media.DownscaleVideo1080p);
        Assert.Equal(["https://relay.mine.example"], effective.Network.Relays);
        Assert.Equal(ThemeMode.Dark, effective.Ui.Theme);
        Assert.Equal(2048, effective.Media.MaxAttachmentMb);
        Assert.Equal(50, effective.Storage.DiskCapGb);
        Assert.Equal(["media.max_attachment_mb", "storage.disk_cap_gb", "unknown.key"], ignored);
        Assert.Equal(["media.downscale_video_1080p", "media.max_attachment_mb", "network.relays", "retention.months", "ui.theme"], SettingsFile.SharedKeys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void WriteBackChangesOnlyTheSharedValuesAndKeepsComments()
    {
        BitBookSettings effective = BitBookSettings.Default with
        {
            Retention = new RetentionSettings(Months: 12),
            Network = BitBookSettings.Default.Network with { Relays = ["https://relay.mine.example"] },
        };
        Assert.Same(SettingsFile.DefaultText, SettingsFile.WriteShared(SettingsFile.DefaultText, BitBookSettings.Default));

        string written = SettingsFile.WriteShared(SettingsFile.DefaultText, effective);
        string[] before = SettingsFile.DefaultText.Split('\n');
        string[] after = written.Split('\n');
        Assert.Equal(before.Length, after.Length);
        List<string> changed = [.. before.Zip(after).Where(p => p.First != p.Second).Select(p => p.Second)];
        Assert.Equal(2, changed.Count);
        Assert.StartsWith("months = 12 ", changed[0], StringComparison.Ordinal);
        Assert.EndsWith("# shared: how long friends' posts and media are kept", changed[0], StringComparison.Ordinal);
        Assert.StartsWith("relays = [\"https://relay.mine.example\"]", changed[1], StringComparison.Ordinal);
        Assert.Contains("# shared: your own relays", changed[1], StringComparison.Ordinal);

        Assert.True(SettingsFile.TryParse(written, out BitBookSettings? reread, out _, out _));
        Assert.Equal(effective, reread);
        Assert.Same(written, SettingsFile.WriteShared(written, effective));
    }

    [Fact]
    public void WriteBackAddsMissingKeysAndLeavesBrokenFilesAlone()
    {
        BitBookSettings effective = BitBookSettings.Default with { Media = new MediaSettings(MaxAttachmentMb: 4096) };
        string written = SettingsFile.WriteShared("# mine\n[retention]\nmonths = 6\n", effective);
        Assert.StartsWith("# mine\n[retention]\nmonths = 6\n", written, StringComparison.Ordinal);
        Assert.True(SettingsFile.TryParse(written, out BitBookSettings? reread, out IReadOnlyList<SettingsProblem> errors, out _), written + string.Join("; ", errors));
        Assert.Equal(effective, reread);

        const string broken = "[retention\nmonths = 6\n";
        Assert.Same(broken, SettingsFile.WriteShared(broken, effective));
    }

    [Fact]
    public void EverySettingIsDescribedWithItsValueAndRule()
    {
        IReadOnlyList<SettingValue> all = SettingsFile.Describe(BitBookSettings.Default with { Network = BitBookSettings.Default.Network with { Mdns = MdnsMode.Off } });
        Assert.Equal(17, all.Count);
        Assert.Equal(all.Select(s => s.Key).Order(StringComparer.Ordinal), all.Select(s => s.Key));
        Assert.All(all, s => Assert.True(SettingsFile.IsKnown(s.Key)));
        Assert.Equal(SettingsFile.SharedKeys.Order(StringComparer.Ordinal), all.Where(s => s.Shared).Select(s => s.Key));
        Assert.Equal(6, Assert.IsType<JsonInt>(all.Single(s => s.Key == "retention.months").Value).Value);
        Assert.Equal("an integer from 1 to 1200", all.Single(s => s.Key == "retention.months").Rule);
        Assert.Equal(6, Assert.IsType<JsonInt>(all.Single(s => s.Key == "storage.trash_months").Value).Value);
        Assert.Equal("an integer from 0 to 1200", all.Single(s => s.Key == "storage.trash_months").Rule);
        Assert.Equal("off", Assert.IsType<JsonString>(all.Single(s => s.Key == "network.mdns").Value).Value);
        Assert.Equal("passphrase", Assert.IsType<JsonString>(all.Single(s => s.Key == "unlock.mode").Value).Value);
        Assert.Equal("system", Assert.IsType<JsonString>(all.Single(s => s.Key == "ui.theme").Value).Value);
        Assert.Equal("one of \"system\", \"light\", \"dark\"", all.Single(s => s.Key == "ui.theme").Rule);
        Assert.False(Assert.IsType<JsonBool>(all.Single(s => s.Key == "media.downscale_video_1080p").Value).Value);
        Assert.IsType<JsonArray>(all.Single(s => s.Key == "network.relays").Value);
    }

    [Fact]
    public void OneSettingIsSetKeepingTheRestOfTheFileAndBadOnesAreRefused()
    {
        Assert.Null(SettingsFile.TrySet(SettingsFile.DefaultText, "media.auto_download_mb", new JsonInt(200), out string written));
        string[] changed = [.. SettingsFile.DefaultText.Split('\n').Zip(written.Split('\n')).Where(p => p.First != p.Second).Select(p => p.Second)];
        Assert.Equal(["auto_download_mb = 200"], changed);
        Assert.True(SettingsFile.TryParse(written, out BitBookSettings? reread, out _, out _));
        Assert.Equal(200, reread.Media.AutoDownloadMb);

        Assert.Null(SettingsFile.TrySet(written, "network.mdns", new JsonString("off"), out written));
        Assert.Contains("mdns = \"off\"              # trusted | always | off", written, StringComparison.Ordinal);
        Assert.Null(SettingsFile.TrySet("# mine\n", "network.relays", new JsonArray([new JsonString("https://relay.mine.example")]), out string added));
        Assert.True(SettingsFile.TryParse(added, out BitBookSettings? fromEmpty, out _, out _));
        Assert.Equal(["https://relay.mine.example"], fromEmpty.Network.Relays);

        Assert.Contains("from 1 to 1200", SettingsFile.TrySet(written, "retention.months", new JsonInt(0), out string unchanged), StringComparison.Ordinal);
        Assert.Same(written, unchanged);
        Assert.Contains("unknown", SettingsFile.TrySet(written, "retention.forever", new JsonInt(1), out _), StringComparison.Ordinal);
        Assert.Contains("one of", SettingsFile.TrySet(written, "unlock.mode", new JsonString("telepathy"), out _), StringComparison.Ordinal);
        Assert.Contains("TOML", SettingsFile.TrySet("[retention\nmonths = 6\n", "retention.months", new JsonInt(7), out _), StringComparison.Ordinal);
    }

    [GeneratedRegex("## 15\\. `bitbook\\.toml`\\s+```toml\\n(.*?)```", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex SpecExample();
}
