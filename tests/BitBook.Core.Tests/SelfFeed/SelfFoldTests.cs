// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.SelfFeed;
using BitBook.Core.State;

namespace BitBook.Core.Tests.SelfFeed;

/// <summary>The self-feed fold, compaction and <c>friends.json</c> (SPEC §4.3, §7.5), with property tests.</summary>
public sealed class SelfFoldTests
{
    private static readonly DateTimeOffset Now = Rfc3339.Parse("2026-09-25T12:00:00Z");
    private static readonly IdentityKey[] People = [.. Enumerable.Range(1, 4).Select(i => new IdentityKey(new Key32(Enumerable.Repeat((byte)i, 32).ToArray())))];
    private static readonly SigningKey[] Devices = [.. Enumerable.Range(10, 3).Select(i => new SigningKey(new Key32(Enumerable.Repeat((byte)i, 32).ToArray())))];

    [Fact]
    public void VectorEventParsesAndItsEmbeddedCopyVerifies()
    {
        Assert.True(SelfEvent.TryParse(TestVectors.Bytes("files/a-self-event-1.json"), out SelfEvent? e, out string? error), error);
        Assert.Equal(SelfEventNames.Accepted, e.Name);
        Assert.True(SelfStateDocument.TryParse(TestVectors.Bytes("files/a-self-state-1.json"), out SelfStateDocument? state, out error), error);
        Assert.True(SelfEvent.TryFromDocument(state.Events[0].Event, out SelfEvent? embedded, out error), error);
        Assert.True(embedded.VerifyEmbedded());

        SelfState folded = SelfFold.Fold([e], Now);
        FriendView bob = Assert.Single(folded.Friends.Values);
        Assert.Equal(FriendStatus.Accepted, bob.Status);
        Assert.Equal("Bob", bob.Name);
        Assert.Equal(["main"], bob.Audiences);
    }

    [Fact]
    public void CreatedEventsVerifyAndMalformedDataIsRefused()
    {
        using Ed25519KeyPair key = Ed25519KeyPair.FromSeed(new byte[32]);
        byte[] file = SelfEvent.Create(Id(1), Now, SelfEventNames.Blocked, Data(("identity", People[0].ToString())), key);
        Assert.True(SelfEvent.TryParse(file, out _, out string? error), error);
        Assert.Throws<ArgumentException>(() => SelfEvent.Create(Id(2), Now, SelfEventNames.Blocked, Data(("identity", "nobody")), key));
        Assert.Throws<ArgumentException>(() => SelfEvent.Create(Id(3), Now, SelfEventNames.SettingSet, Data(("key", "k")), key));
    }

    [Fact]
    public void FriendLifecycle()
    {
        IdentityKey b = People[0];
        List<SelfEvent> events =
        [
            Ev(1, SelfEventNames.RequestReceived, ("identity", b), ("request", new JsonObject([]))),
        ];
        Assert.True(SelfFold.Fold(events, Now).PendingIn.ContainsKey(b));

        events.Add(Accept(2, b, "main", "aud-close"));
        events.Add(Ev(3, SelfEventNames.AudienceCreated, ("name", "aud-close")));
        SelfState s = SelfFold.Fold(events, Now);
        Assert.Empty(s.PendingIn);
        Assert.Equal(["main", "aud-close"], s.Friends[b].Audiences);

        events.Add(Ev(4, SelfEventNames.MemberRemoved, ("name", "aud-close"), ("identity", b)));
        Assert.Equal(["main"], SelfFold.Fold(events, Now).Friends[b].Audiences);

        events.Add(Ev(5, SelfEventNames.Blocked, ("identity", b)));
        s = SelfFold.Fold(events, Now);
        Assert.Equal(FriendStatus.Blocked, s.Friends[b].Status);
        Assert.Contains(b.ToString(), FriendsViewText(s), StringComparison.Ordinal);

        events.Add(Ev(6, SelfEventNames.Unblocked, ("identity", b)));
        Assert.Equal(FriendStatus.None, SelfFold.Fold(events, Now).Friends[b].Status);

        events.Add(Accept(7, b, "main"));
        events.Add(Ev(8, SelfEventNames.MemberAdded, ("name", "aud-close"), ("identity", b)));
        Assert.Equal(["main", "aud-close"], SelfFold.Fold(events, Now).Friends[b].Audiences);

        events.Add(Ev(9, SelfEventNames.AudienceDeleted, ("name", "aud-close")));
        Assert.Equal(["main"], SelfFold.Fold(events, Now).Friends[b].Audiences);
    }

    [Fact]
    public void TheMeshChoiceIsTheLatestPerAudienceAndDeletedAudiencesAreListed()
    {
        // E11: the vector turns mesh off for main.
        Assert.True(SelfEvent.TryParse(TestVectors.Bytes("files/a-self-event-2.json"), out SelfEvent? vector, out string? error), error);
        Assert.Equal(SelfEventNames.AudienceMesh, vector.Name);
        Assert.False(SelfFold.Fold([vector], Now).Mesh["main"]);

        List<SelfEvent> events =
        [
            Ev(1, SelfEventNames.AudienceCreated, ("name", "aud-close")),
            Ev(2, SelfEventNames.AudienceMesh, ("name", "aud-close"), ("mesh", new JsonBool(false))),
            Ev(4, SelfEventNames.AudienceMesh, ("name", "aud-close"), ("mesh", new JsonBool(true))),
            Ev(3, SelfEventNames.AudienceMesh, ("name", "main"), ("mesh", new JsonBool(false))),
        ];
        SelfState state = SelfFold.Fold(events, Now);
        Assert.True(state.Mesh["aud-close"]);
        Assert.False(state.Mesh["main"]);
        Assert.Empty(state.DeletedAudiences);

        // Compaction keeps the winners, so the fold of what it keeps is the same.
        SelfState compacted = SelfFold.Fold(SelfFold.Compact(events, Now), Now);
        Assert.Equal(state.Mesh, compacted.Mesh);

        events.Add(Ev(5, SelfEventNames.AudienceDeleted, ("name", "aud-close")));
        state = SelfFold.Fold(events, Now);
        Assert.Equal(["aud-close"], state.DeletedAudiences);
        Assert.False(state.Audiences.ContainsKey("aud-close"));

        // mesh must be a boolean.
        using Ed25519KeyPair key = Ed25519KeyPair.FromSeed(new byte[32]);
        Assert.Throws<ArgumentException>(() => SelfEvent.Create(Id(9), Now, SelfEventNames.AudienceMesh, Data(("name", "main"), ("mesh", "no")), key));
    }

    [Fact]
    public void ReadMarkersTakeTheMaximumAndSettingsTheLatest()
    {
        string feed = new('a', 64);
        SelfState s = SelfFold.Fold(
        [
            Ev(5, SelfEventNames.ReadMarker, ("feed", feed), ("upto", Id(900).ToString())),
            Ev(6, SelfEventNames.ReadMarker, ("feed", feed), ("upto", Id(100).ToString())),
            Ev(1, SelfEventNames.SettingSet, ("key", "retention.months"), ("value", new JsonInt(6))),
            Ev(2, SelfEventNames.SettingSet, ("key", "retention.months"), ("value", new JsonInt(12))),
        ], Now);
        Assert.Equal(Id(900), s.ReadMarkers[feed]);
        Assert.Equal(12, ((JsonInt)s.Settings["retention.months"]).Value);
    }

    [Fact]
    public void InvalidAndDeviceLocalSettingsTakeNoPartSoThePreviousValueStays()
    {
        // SPEC §15: an invalid value or a key that isn't shared is ignored; a key this version doesn't know is kept for
        // the version that does, like an unknown event.
        SelfEvent good = Ev(1, SelfEventNames.SettingSet, ("key", "retention.months"), ("value", new JsonInt(6)));
        SelfEvent outOfRange = Ev(2, SelfEventNames.SettingSet, ("key", "retention.months"), ("value", new JsonInt(0)));
        SelfEvent wrongType = Ev(3, SelfEventNames.SettingSet, ("key", "retention.months"), ("value", new JsonString("12")));
        SelfEvent local = Ev(4, SelfEventNames.SettingSet, ("key", "storage.disk_cap_gb"), ("value", new JsonInt(10)));
        SelfEvent newer = Ev(5, SelfEventNames.SettingSet, ("key", "future.option"), ("value", new JsonInt(1)));
        SelfState s = SelfFold.Fold([good, outOfRange, wrongType, local, newer], Now);
        Assert.Equal(6, ((JsonInt)Assert.Single(s.Settings).Value).Value);
        Assert.Equal([newer], s.Unknown);
        Assert.Equal([good, newer], SelfFold.Compact([good, outOfRange, wrongType, local, newer], Now));
    }

    [Fact]
    public void UnblockingDoesntDecideARequest()
    {
        // SPEC §7.5: only accepted, rejected, removed and blocked decide a request.
        IdentityKey b = People[0];
        List<SelfEvent> events = [Ev(1, SelfEventNames.Blocked, ("identity", b)), Ev(2, SelfEventNames.RequestReceived, ("identity", b), ("request", new JsonObject([]))),
            Ev(3, SelfEventNames.Unblocked, ("identity", b))];
        Assert.True(SelfFold.Fold(events, Now).PendingIn.ContainsKey(b));
        Assert.Contains(events[1], SelfFold.Compact(events, Now));
        events.Add(Ev(4, SelfEventNames.Rejected, ("identity", b)));
        Assert.Empty(SelfFold.Fold(events, Now).PendingIn);
    }

    [Fact]
    public void MergeKeysTieAFriendsStatusToTheirMemberships()
    {
        IdentityKey b = People[0];
        SelfEvent member = Ev(1, SelfEventNames.MemberAdded, ("name", "aud-a"), ("identity", b));
        Assert.True(SelfFold.SharesMergeKey(member, SelfEventNames.Removed, Data(("identity", b.ToString()))));
        Assert.True(SelfFold.SharesMergeKey(member, SelfEventNames.MemberRemoved, Data(("name", "aud-a"), ("identity", b.ToString()))));
        Assert.False(SelfFold.SharesMergeKey(member, SelfEventNames.Removed, Data(("identity", People[1].ToString()))));
        Assert.False(SelfFold.SharesMergeKey(member, SelfEventNames.AudienceCreated, Data(("name", "aud-a"))));
        SelfEvent setting = Ev(2, SelfEventNames.SettingSet, ("key", "retention.months"), ("value", new JsonInt(6)));
        Assert.True(SelfFold.SharesMergeKey(setting, SelfEventNames.SettingSet, new JsonObject([new("key", new JsonString("retention.months")), new("value", new JsonInt(7))])));
        Assert.False(SelfFold.SharesMergeKey(setting, SelfEventNames.SettingSet, new JsonObject([new("key", new JsonString("media.max_attachment_mb")), new("value", new JsonInt(7))])));
        Assert.False(SelfFold.SharesMergeKey(Ev(3, "poll.voted", ("choice", "x")), "poll.voted", Data(("choice", "x"))));
    }

    [Fact]
    public void UnknownEventsArePreservedAndFarFutureEventsWait()
    {
        SelfEvent unknown = Ev(1, "poll.voted", ("choice", "pizza"));
        SelfEvent future = Ev(2, SelfEventNames.Blocked, ("identity", People[0]));
        SelfEvent farFuture = Make(Ulid.FromParts((Now + TimeSpan.FromDays(3)).ToUnixTimeMilliseconds(), new byte[10]), Devices[0], SelfEventNames.Blocked, Data(("identity", People[1].ToString())));
        SelfState s = SelfFold.Fold([unknown, future, farFuture], Now);
        Assert.Single(s.Unknown);
        Assert.True(s.Friends.ContainsKey(People[0]));
        Assert.False(s.Friends.ContainsKey(People[1]));
        Assert.True(SelfFold.Fold([farFuture], Now + TimeSpan.FromDays(3)).Friends.ContainsKey(People[1]));
    }

    [Fact]
    public void LateEarlierMemberAddLosesToACompactedBlock()
    {
        // The trap found while designing compaction: a block applies to every audience.
        IdentityKey b = People[0];
        List<SelfEvent> e =
        [
            Accept(10, b, "main"),
            Ev(20, SelfEventNames.Blocked, ("identity", b)),
            Ev(30, SelfEventNames.Unblocked, ("identity", b)),
            Accept(40, b, "main"),
            Ev(5, SelfEventNames.AudienceCreated, ("name", "aud-x")),
        ];
        List<SelfEvent> late = [Ev(15, SelfEventNames.MemberAdded, ("name", "aud-x"), ("identity", b))];
        AssertSameFold([.. e, .. late], [.. SelfFold.Compact(e, Now), .. late]);
        Assert.Equal(["main"], SelfFold.Fold([.. e, .. late], Now).Friends[b].Audiences);
    }

    [Fact]
    public void BlockAlsoCoversAudiencesThatAppearOnlyAfterCompaction()
    {
        // Only the retained latest global removal can decide this: aud-y is unknown when compacting.
        IdentityKey b = People[0];
        List<SelfEvent> e = [Accept(10, b, "main"), Ev(20, SelfEventNames.Blocked, ("identity", b)), Ev(30, SelfEventNames.Unblocked, ("identity", b)), Accept(40, b, "main")];
        List<SelfEvent> late = [Ev(1, SelfEventNames.AudienceCreated, ("name", "aud-y")), Ev(15, SelfEventNames.MemberAdded, ("name", "aud-y"), ("identity", b))];
        Assert.Equal(["main"], SelfFold.Fold([.. e, .. late], Now).Friends[b].Audiences);
        AssertSameFold([.. e, .. late], [.. SelfFold.Compact(e, Now), .. late]);
    }

    [Fact]
    public void OldAcceptListingAnAudienceSurvivesCompaction()
    {
        // The second trap: an older accept still adds to the audiences it lists.
        IdentityKey b = People[0];
        List<SelfEvent> e =
        [
            Ev(1, SelfEventNames.AudienceCreated, ("name", "aud-close")),
            Accept(2, b, "main", "aud-close"),
            Accept(3, b, "main"),
        ];
        Assert.Equal(["main", "aud-close"], SelfFold.Fold(e, Now).Friends[b].Audiences);
        AssertSameFold(e, SelfFold.Compact(e, Now));
    }

    [Fact]
    public void FoldIsIndependentOfOrderAndDuplicates()
    {
        Random random = new(7);
        for (int round = 0; round < 200; round++)
        {
            List<SelfEvent> events = RandomEvents(random, random.Next(1, 40));
            List<SelfEvent> shuffled = [.. events.OrderBy(_ => random.Next())];
            List<SelfEvent> duplicated = [.. shuffled, .. shuffled.Where(_ => random.Next(3) == 0)];
            AssertSameFold(events, duplicated);
        }
    }

    [Fact]
    public void CompactionThenLaterEventsEqualsFoldingEverything()
    {
        Random random = new(11);
        for (int round = 0; round < 300; round++)
        {
            List<SelfEvent> all = RandomEvents(random, random.Next(2, 60));

            // Later events may carry earlier ULIDs (an offline device), so split at random, not by time.
            List<SelfEvent> earlier = [.. all.Where(_ => random.Next(2) == 0)];
            List<SelfEvent> later = [.. all.Except(earlier)];
            IReadOnlyList<SelfEvent> compacted = SelfFold.Compact(earlier, Now);
            AssertSameFold(all, [.. compacted, .. later]);
            AssertSameFold(earlier, SelfFold.Compact(compacted, Now));
        }
    }

    private static List<SelfEvent> RandomEvents(Random random, int count)
    {
        string[] names = [SelfEventNames.RequestReceived, SelfEventNames.RequestSent, SelfEventNames.Accepted, SelfEventNames.Rejected, SelfEventNames.Removed,
            SelfEventNames.Blocked, SelfEventNames.Unblocked, SelfEventNames.AudienceCreated, SelfEventNames.AudienceDeleted, SelfEventNames.MemberAdded,
            SelfEventNames.MemberRemoved, SelfEventNames.ReadMarker, SelfEventNames.SettingSet, "poll.voted"];
        string[] audiences = ["aud-a", "aud-b"];
        List<SelfEvent> events = [];
        for (int i = 0; i < count; i++)
        {
            string name = names[random.Next(names.Length)];
            string person = People[random.Next(People.Length)].ToString();
            string audience = audiences[random.Next(audiences.Length)];
            JsonObject data = name switch
            {
                SelfEventNames.RequestReceived => Data(("identity", person), ("request", new JsonObject([]))),
                SelfEventNames.Accepted => new JsonObject([new("identity", new JsonString(person)), new("name", new JsonString("P")), new("relay", JsonNull.Instance),
                    new("audiences", new JsonArray(new[] { "main", audience }.Take(random.Next(1, 3)).Select(a => new JsonString(a))))]),
                SelfEventNames.AudienceCreated or SelfEventNames.AudienceDeleted => Data(("name", audience)),
                SelfEventNames.MemberAdded or SelfEventNames.MemberRemoved => Data(("name", audience), ("identity", person)),
                SelfEventNames.ReadMarker => Data(("feed", new string('f', 64)), ("upto", Id(random.Next(1000)).ToString())),
                SelfEventNames.SettingSet => new JsonObject([new("key", new JsonString(random.Next(2) == 0 ? "retention.months" : "k" + random.Next(2))), new("value", new JsonInt(random.Next(1300)))]),
                "poll.voted" => Data(("choice", "x" + random.Next(3))),
                _ => Data(("identity", person)),
            };
            byte[] rnd = new byte[10];
            random.NextBytes(rnd);
            events.Add(Make(Ulid.FromParts(Now.ToUnixTimeMilliseconds() - random.Next(1_000_000), rnd), Devices[random.Next(Devices.Length)], name, data));
        }

        return events;
    }

    private static void AssertSameFold(IEnumerable<SelfEvent> a, IEnumerable<SelfEvent> b)
    {
        Assert.Equal(Describe(SelfFold.Fold(a, Now)), Describe(SelfFold.Fold(b, Now)));
    }

    private static string Describe(SelfState s)
    {
        string audiences = string.Join(";", s.Audiences.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => a.Key + "=" + string.Join(",", a.Value)));
        string friends = string.Join(";", s.Friends.Values.OrderBy(f => f.Identity.ToString(), StringComparer.Ordinal).Select(f => $"{f.Identity}:{f.Status}"));
        string reads = string.Join(";", s.ReadMarkers.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => r.Key + "=" + r.Value));
        string settings = string.Join(";", s.Settings.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => r.Key + "=" + Jcs.Serialize(r.Value)));
        string unknown = string.Join(";", s.Unknown.Select(u => u.Id.ToString()));
        return string.Join("|", FriendsViewText(s), audiences, friends, reads, settings, unknown);
    }

    private static string FriendsViewText(SelfState s)
    {
        return System.Text.Encoding.UTF8.GetString(FriendsView.ToBytes(s));
    }

    private static SelfEvent Accept(int n, IdentityKey who, params string[] audiences)
    {
        return Make(Id(n), Devices[0], SelfEventNames.Accepted, new JsonObject([
            new("identity", new JsonString(who.ToString())), new("name", new JsonString("Bob")), new("relay", JsonNull.Instance),
            new("audiences", new JsonArray(audiences.Select(a => new JsonString(a)))),
        ]));
    }

    private static SelfEvent Ev(int n, string name, params (string Key, object Value)[] fields)
    {
        return Make(Id(n), Devices[n % Devices.Length], name, new JsonObject(fields.Select(f => new KeyValuePair<string, JsonValue>(f.Key, f.Value switch
        {
            JsonValue v => v,
            IdentityKey k => new JsonString(k.ToString()),
            _ => new JsonString((string)f.Value),
        }))));
    }

    private static SelfEvent Make(Ulid id, SigningKey signer, string name, JsonObject data)
    {
        JsonObject doc = new([
            new("format", new JsonInt(1)), new("type", new JsonString("self-event")), new("id", new JsonString(id.ToString())),
            new("signer", new JsonString(signer.ToString())), new("time", new JsonString(Rfc3339.Format(id.Time))),
            new("event", new JsonString(name)), new("data", data),
        ]);
        Assert.True(SelfEvent.TryFromDocument(doc, out SelfEvent? e, out string? error), error);
        return e;
    }

    private static JsonObject Data(params (string Key, string Value)[] fields)
    {
        return new JsonObject(fields.Select(f => new KeyValuePair<string, JsonValue>(f.Key, new JsonString(f.Value))));
    }

    private static JsonObject Data(params (string Key, JsonValue Value)[] fields)
    {
        return new JsonObject(fields.Select(f => new KeyValuePair<string, JsonValue>(f.Key, f.Value)));
    }

    private static JsonObject Data((string Key, string Value) a, (string Key, JsonValue Value) b)
    {
        return new JsonObject([new(a.Key, new JsonString(a.Value)), new(b.Key, b.Value)]);
    }

    private static Ulid Id(int n)
    {
        return Ulid.FromParts(Now.ToUnixTimeMilliseconds() - 1_000_000 + (n * 1000), new byte[10]);
    }
}
