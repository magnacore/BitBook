// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using System.Text.Json;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.Records;
using BitBook.Core.SelfFeed;
using BitBook.Core.Settings;
using BitBook.Core.State;
using Record = BitBook.Core.Records.Record;

namespace BitBook.Core.Tests.Formats;

/// <summary>
/// Structure-aware fuzzing (TODO 1.13). Byte mutations of signed files almost always stop at the signature, so these
/// tests mutate the parsed document instead (drop, swap, retype or add fields, using values harvested from every
/// vector), <b>re-sign it with the vector keys</b>, and feed it to every typed parser. That reaches the validation
/// behind the signature. Every parser must accept or reject, never throw, and what it accepts must be stable.
/// </summary>
public sealed class StructuredFuzzTests
{
    private static readonly JsonElement Documents = TestVectors.Json("documents.json");
    private static readonly Dictionary<string, byte[]> Seeds = LoadSeeds();
    private static readonly DeviceList AliceDevices = LoadDevices("files/a-devices-2.json");

    [Fact]
    public void ReSignedMutationsOfSignedJsonNeverCrashAnyParser()
    {
        Random random = new(1301);
        List<(JsonObject Doc, string Tag, string Signer)> seeds = [.. Documents.GetProperty("documents").EnumerateArray()
            .Where(d => d.Str("format") == "json")
            .Select(d => (Parse(TestVectors.Bytes(d.Str("file"))).Without("sig"), d.Str("tag"), d.Str("verify_with")))];
        List<JsonValue> pool = Harvest(seeds.Select(s => (JsonValue)s.Doc));
        int accepted = 0;
        for (int i = 0; i < 3000; i++)
        {
            (JsonObject doc, string tag, string signer) = seeds[random.Next(seeds.Count)];
            if (Mutate(doc, random, pool) is not JsonObject mutated)
            {
                continue;
            }

            using Ed25519KeyPair key = Ed25519KeyPair.FromSeed(Seeds[random.Next(10) == 0 ? Seeds.Keys.ElementAt(random.Next(Seeds.Count)) : signer]);
            byte[] stored = SignedJson.Sign(mutated, random.Next(20) == 0 ? DomainTags.Head : tag, key);
            accepted += RunEveryJsonParser(stored) ? 1 : 0;
        }

        // The fuzz must get past the signature and structure checks often, or it proves little.
        Assert.InRange(accepted, 150, 3000);
    }

    [Fact]
    public void ReSignedMutationsOfRecordsNeverCrashTheReaderOrValidator()
    {
        Random random = new(1302);
        List<(JsonObject FrontMatter, string Body, string Signer)> seeds = [.. Documents.GetProperty("documents").EnumerateArray()
            .Where(d => d.Str("format") == "markdown")
            .Select(d => SignedRecord.TryParse(TestVectors.Bytes(d.Str("file")), out SignedRecord? r, out _) ? (r.FrontMatter.Without("sig"), r.Body, d.Str("verify_with")) : throw new InvalidOperationException())];
        List<JsonValue> pool = Harvest(seeds.Select(s => (JsonValue)s.FrontMatter));
        string[] bodies = ["", "hi", new string('x', Limits.PostBodyBytes + 1), "line\nline", "---", "sig: ed25519:x", "é́"];
        int accepted = 0;
        for (int i = 0; i < 3000; i++)
        {
            (JsonObject frontMatter, string body, string signer) = seeds[random.Next(seeds.Count)];
            if (Mutate(frontMatter, random, pool) is not JsonObject mutated)
            {
                continue;
            }

            byte[] file;
            try
            {
                using Ed25519KeyPair key = Ed25519KeyPair.FromSeed(Seeds[signer]);
                file = SignedRecord.Create(mutated, random.Next(5) == 0 ? bodies[random.Next(bodies.Length)] : body, key);
            }
            catch (ArgumentException)
            {
                continue; // the writer refuses values outside the front-matter subset: nothing to parse
            }

            if (RecordReader.TryRead(file, out Record? record, out _))
            {
                accepted++;
                foreach (string feed in new[] { "main", "aud-close", $"chat-{record.Author}", "self" })
                {
                    RecordValidator.Validate(record, new RecordContext(record.Author, feed, RecordValidator.ExpectedPath(record.Kind, record.Id) ?? "x/y"));
                }

                FeedRecords.Build([record, record]);
            }
        }

        Assert.InRange(accepted, 150, 3000);
    }

    [Fact]
    public void MutatedSnapshotManifestsNeverCrashAndRoundTrip()
    {
        Random random = new(1303);
        JsonObject manifest = Parse(TestVectors.Bytes("files/a-main-laptop-snapshot-3.json"));
        List<JsonValue> pool = Harvest([manifest]);
        for (int i = 0; i < 2000; i++)
        {
            byte[] stored = Jcs.SerializeUtf8(Mutate(manifest, random, pool));
            if (SnapshotManifest.TryParse(stored, out SnapshotManifest? parsed, out _))
            {
                // Unknown members are ignored (forward compatibility), so compare meaning, not bytes: the stored bytes are
                // what the snapshot batch's hash covers.
                SnapshotManifest again = SnapshotManifest.Create(parsed.Files, parsed.Removed);
                Assert.Equal(parsed.Files, again.Files);
                Assert.Equal(parsed.Removed, again.Removed);
                parsed.CheckFeed(FeedName.Main);
            }
        }
    }

    [Fact]
    public void MutatedSettingsNeverCrashAndWhatParsesWritesBackStably()
    {
        Random random = new(1304);
        const string alphabet = "[]=\"#\n .,0123456789abcdefghijklmnopqrstuvwxyz_-'{}";
        byte[] seed = Encoding.UTF8.GetBytes(SettingsFile.DefaultText);
        int accepted = 0;
        for (int i = 0; i < 2000; i++)
        {
            byte[] data = [.. seed];
            for (int e = random.Next(1, 4); e > 0; e--)
            {
                int at = random.Next(data.Length);
                data[at] = random.Next(3) == 0 ? (byte)random.Next(256) : (byte)alphabet[random.Next(alphabet.Length)];
            }

            string text = Encoding.UTF8.GetString(data);
            if (SettingsFile.TryParse(text, out BitBookSettings? settings, out _, out _))
            {
                accepted++;
                string written = SettingsFile.WriteShared(text, settings with { Retention = settings.Retention with { Months = 7 } });
                Assert.True(SettingsFile.TryParse(written, out BitBookSettings? again, out IReadOnlyList<SettingsProblem> errors, out _), string.Join("; ", errors));
                Assert.Equal(7, again.Retention.Months);
            }
        }

        Assert.InRange(accepted, 100, 2000);
    }

    [Fact]
    public void RandomNamesAndPathsNeverEscapeTheFolder()
    {
        Random random = new(1305);
        const string alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789/._-\\: ~é\0";
        string root = Path.Combine(Path.GetTempPath(), "bitbook-fuzz-root");
        IdentityKey owner = AliceDevices.Identity;
        FolderLayout layout = new(root, owner);
        string prefix = layout.Root + Path.DirectorySeparatorChar;
        string[] kinds = ["post", "comment", "media", "thumb", "state", "profile", "chat", "event", "cipher", "x", "poll"];
        FeedName[] feeds = [FeedName.Main, FeedName.Self, FeedName.AudienceOf("close"), FeedName.ChatTo(owner)];
        for (int i = 0; i < 20_000; i++)
        {
            string text = new([.. Enumerable.Range(0, random.Next(0, 40)).Select(_ => alphabet[random.Next(alphabet.Length)])]);
            if (FeedName.TryParse(text, out FeedName? parsed))
            {
                Assert.Equal(text, parsed.Name);
            }

            FeedName feed = feeds[random.Next(feeds.Length)];
            FeedPaths.CheckKind(kinds[random.Next(kinds.Length)], text, feed);
            Assert.Null(FeedPaths.CheckSyntax(FeedPaths.SanitizeFileName(text)));
            try
            {
                Assert.StartsWith(prefix, layout.FileInFeed(owner, feed, text), StringComparison.Ordinal);
            }
            catch (ArgumentException)
            {
                // refused, which is the other allowed outcome
            }
        }
    }

    /// <summary>Runs every signed-JSON parser; returns whether any accepted the bytes. Accepted values must be stable.</summary>
    private static bool RunEveryJsonParser(byte[] stored)
    {
        bool any = false;
        if (Batch.TryParse(stored, out Batch? batch, out _))
        {
            any = true;
            Assert.True(Batch.TryParse(batch.StoredBytes.Span, out Batch? again, out _));
            Assert.Equal(batch.PayloadHash, again.PayloadHash);
            foreach (FeedName feed in new[] { FeedName.Main, FeedName.Self, FeedName.ChatTo(batch.Owner) })
            {
                BatchRules.Check(batch, feed, AliceDevices);
                if (batch.Owner == AliceDevices.Identity && batch.Feed == feed.FeedId(batch.Owner) && batch.Snapshot is null)
                {
                    FeedMerge merge = new(batch.Owner, feed);
                    merge.Add(batch);
                    merge.Build(_ => true);
                }
            }

            new ChainState(batch.Feed, batch.Owner, batch.Signer).Offer(batch);
        }

        if (Head.TryParse(stored, out Head? head, out _))
        {
            any = true;
            new ChainState(head.Feed, head.Owner, head.Signer).Check(head, out _);
        }

        if (DeviceList.TryParse(stored, out DeviceList? list, out _))
        {
            any = true;
            DeviceListRules.IsValidSuccessor(AliceDevices, list, out _);
            DeviceListRules.Merge([AliceDevices, list]);
            new DeviceKeyRegistry().TryRegister(list, out _);
        }

        any |= AudienceDocument.TryParse(stored, out _, out _);
        if (PresenceDocument.TryParse(stored, out PresenceDocument? presence, out _))
        {
            any = true;
            presence.CheckBinding(AliceDevices, $"presence/{presence.Endpoint}.json");
        }

        any |= ProgressDocument.TryParse(stored, out _, out _);
        any |= SelfStateDocument.TryParse(stored, out _, out _);
        any |= EpochKeysDocument.TryParse(stored, out _, out _);
        any |= ReadersDocument.TryParse(stored, out _, out _);
        if (SelfEvent.TryParse(stored, out SelfEvent? selfEvent, out _))
        {
            any = true;
            SelfFold.Fold([selfEvent, selfEvent], selfEvent.Id.Time);
            SelfFold.Compact([selfEvent], selfEvent.Id.Time);
        }

        return any;
    }

    /// <summary>Rebuilds the tree with one randomly chosen node mutated.</summary>
    private static JsonValue Mutate(JsonValue root, Random random, List<JsonValue> pool)
    {
        int count = CountNodes(root);
        int target = random.Next(count);
        int index = 0;
        return Rebuild(root);

        JsonValue Rebuild(JsonValue node)
        {
            if (index++ == target)
            {
                return MutateNode(node, random, pool);
            }

            return node switch
            {
                JsonObject o => new JsonObject(o.Members.Select(m => new KeyValuePair<string, JsonValue>(m.Key, Rebuild(m.Value))).ToList()),
                JsonArray a => new JsonArray(a.Items.Select(Rebuild).ToList()),
                _ => node,
            };
        }
    }

    private static JsonValue MutateNode(JsonValue node, Random random, List<JsonValue> pool)
    {
        switch (random.Next(6))
        {
            case 0:
                return pool[random.Next(pool.Count)];
            case 1:
                JsonValue[] extremes = [JsonNull.Instance, new JsonBool(true), new JsonInt(0), new JsonInt(-1), new JsonInt(JsonValue.MaxSafeInteger), new JsonInt(-JsonValue.MaxSafeInteger), new JsonString(""), new JsonString(new string('a', 300)), new JsonArray([]), new JsonObject([])];
                return extremes[random.Next(extremes.Length)];
        }

        return node switch
        {
            JsonObject o when o.Members.Count > 0 && random.Next(2) == 0 => o.Without(o.Members[random.Next(o.Members.Count)].Key),
            JsonObject o => o.With($"x{random.Next(3)}", pool[random.Next(pool.Count)]),
            JsonArray a when a.Items.Count > 0 => random.Next(3) switch
            {
                0 => new JsonArray(a.Items.Where((_, i) => i != random.Next(a.Items.Count)).ToList()),
                1 => new JsonArray([.. a.Items, a.Items[random.Next(a.Items.Count)]]),
                _ => new JsonArray(a.Items.Reverse().ToList()),
            },
            JsonString s when s.Value.Length > 0 => random.Next(3) switch
            {
                0 => new JsonString(s.Value[..^1]),
                1 => new JsonString(s.Value.ToUpperInvariant()),
                _ => new JsonString(s.Value + s.Value[random.Next(s.Value.Length)]),
            },
            JsonInt n => new JsonInt(Math.Clamp(n.Value + random.Next(-2, 3), -JsonValue.MaxSafeInteger, JsonValue.MaxSafeInteger)),
            _ => pool[random.Next(pool.Count)],
        };
    }

    private static int CountNodes(JsonValue node)
    {
        return 1 + node switch
        {
            JsonObject o => o.Members.Sum(m => CountNodes(m.Value)),
            JsonArray a => a.Items.Sum(CountNodes),
            _ => 0,
        };
    }

    /// <summary>Every scalar and small container in the seeds: realistic values to swap into other fields.</summary>
    private static List<JsonValue> Harvest(IEnumerable<JsonValue> roots)
    {
        List<JsonValue> pool = [];
        foreach (JsonValue root in roots)
        {
            Visit(root);
        }

        return pool;

        void Visit(JsonValue node)
        {
            if (node is not JsonObject || CountNodes(node) < 8)
            {
                pool.Add(node);
            }

            switch (node)
            {
                case JsonObject o:
                    foreach (KeyValuePair<string, JsonValue> m in o.Members)
                    {
                        Visit(m.Value);
                    }

                    break;
                case JsonArray a:
                    foreach (JsonValue item in a.Items)
                    {
                        Visit(item);
                    }

                    break;
            }
        }
    }

    private static JsonObject Parse(byte[] bytes)
    {
        Assert.True(StrictJson.TryParse(bytes, out JsonValue? value, out string? error), error);
        return (JsonObject)value;
    }

    private static Dictionary<string, byte[]> LoadSeeds()
    {
        Dictionary<string, byte[]> seeds = new(StringComparer.Ordinal);
        foreach (JsonElement user in TestVectors.Json("keys.json").GetProperty("users").EnumerateArray())
        {
            seeds[user.GetProperty("identity").Str("bech32m")] = user.GetProperty("identity").Hex("seed_hex");
            foreach (JsonElement device in user.GetProperty("devices").EnumerateArray())
            {
                seeds[device.GetProperty("signing").Str("bech32m")] = device.GetProperty("signing").Hex("seed_hex");
            }
        }

        return seeds;
    }

    private static DeviceList LoadDevices(string file)
    {
        Assert.True(DeviceList.TryParse(TestVectors.Bytes(file), out DeviceList? list, out string? error), error);
        return list;
    }
}
