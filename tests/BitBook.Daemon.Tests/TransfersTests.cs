// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Daemon.Devices;
using BitBook.Daemon.Friends;
using BitBook.Daemon.Publishing;
using BitBook.Daemon.Sync;
using BitBook.Net;

namespace BitBook.Daemon.Tests;

/// <summary>Download progress (TODO 3.7): per file, with its record's and its owner's totals, the provider and the connection.</summary>
public sealed class TransfersTests : IDisposable
{
    private const string PostId = "01M6FRHXAHBKY1RJZCCA5B519P";
    private readonly string _root = Directory.CreateDirectory(TestHost.NewScratch()).FullName;
    private readonly ManualClock _clock = new(Rfc3339.Parse("2026-11-03T08:00:00Z"));
    private readonly List<TransferProgress> _events = [];
    private readonly IdentityKey _friend = Key(1, k => new IdentityKey(k));
    private readonly EndpointKey _provider = Key(2, k => new EndpointKey(k));
    private readonly EndpointKey _mesh = Key(3, k => new EndpointKey(k));

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void ProgressIsThrottledButEveryStartProviderChangeAndEndIsReported()
    {
        Transfers transfers = New();
        transfers.Observe(new PeerConnected(_provider, ConnectionType.Relay));
        transfers.Observe(new PeerConnected(_mesh, ConnectionType.Direct));
        using Transfer video = transfers.Start(_friend, FeedName.Main, $"media/2026/11/{PostId}/video.mp4", 1000);
        using Transfer photo = transfers.Start(_friend, FeedName.Main, $"media/2026/11/{PostId}/photo.jpg", 100);
        using Transfer other = transfers.Start(_friend, FeedName.AudienceOf("close"), "media/2026/11/01M6FRHXDGMXPKWCWXBDF4DD15/a.jpg", 10);
        Assert.Equal(3, _events.Count);
        Assert.Equal((PostId, TransferState.Active, 0ul, 1000ul), (_events[0].RecordId, _events[0].State, _events[0].BytesDone, _events[0].BytesTotal));

        video.Report(new FetchProgress(100, 1000, _provider)); // a new provider: reported at once
        video.Report(new FetchProgress(200, 1000, _provider)); // within 250 ms: not
        Assert.Equal(4, _events.Count);
        TransferProgress first = _events[^1];
        Assert.Equal((_provider.ToString(), ConnectionKind.Relay, 100ul), (first.Provider, first.Connection, first.BytesDone));
        _clock.Advance(Transfers.ReportEvery);
        video.Report(new FetchProgress(300, 1000, _provider));
        video.Report(new FetchProgress(400, 1000, _mesh)); // another provider, reached directly
        Assert.Equal(6, _events.Count);
        Assert.Equal((_mesh.ToString(), ConnectionKind.Direct), (_events[^1].Provider, _events[^1].Connection));

        // The record's totals are its two files; the owner's, all three.
        Assert.Equal((400ul, 1100ul, 2u), (_events[^1].RecordTotals.BytesDone, _events[^1].RecordTotals.BytesTotal, _events[^1].RecordTotals.Active));
        Assert.Equal((400ul, 1110ul, 3u), (_events[^1].OwnerTotals.BytesDone, _events[^1].OwnerTotals.BytesTotal, _events[^1].OwnerTotals.Active));

        // Done: complete, counted once more in the totals, then gone; a dispose after it changes nothing.
        video.Complete();
        Assert.Equal((TransferState.Done, 1000ul, 1u), (_events[^1].State, _events[^1].BytesDone, _events[^1].RecordTotals.Active));
        Assert.Equal(1100ul, _events[^1].RecordTotals.BytesTotal);
        video.Dispose();
        Assert.Equal(7, _events.Count);
        Assert.Equal([$"media/2026/11/{PostId}/photo.jpg", "media/2026/11/01M6FRHXDGMXPKWCWXBDF4DD15/a.jpg"], transfers.List().Select(t => t.Path));

        // Stopped without being verified: failed, with the reason.
        photo.Fail("no provider has it");
        other.Dispose();
        Assert.Equal((TransferState.Failed, "no provider has it"), (_events[^2].State, _events[^2].Error));
        Assert.Equal(TransferState.Failed, _events[^1].State);
        Assert.Empty(transfers.List());
    }

    [Fact]
    public void ADisconnectedProviderIsNoLongerKnownAndPathsWithoutARecordHaveNone()
    {
        Transfers transfers = New();
        transfers.Observe(new PeerConnected(_provider, ConnectionType.Direct));
        transfers.Observe(new ConnectionTypeChanged(_provider, ConnectionType.Relay));
        using Transfer file = transfers.Start(_friend, FeedName.Main, "media/not-a-record/x.bin", 10);
        file.Report(new FetchProgress(1, 10, _provider));
        Assert.Equal((string.Empty, ConnectionKind.Relay), (_events[^1].RecordId, _events[^1].Connection));
        Assert.Equal(0u, _events[^1].RecordTotals.Active);

        transfers.Observe(new PeerDisconnected(_provider));
        _clock.Advance(Transfers.ReportEvery);
        file.Report(new FetchProgress(2, 10, _provider));
        Assert.Equal(ConnectionKind.Unspecified, _events[^1].Connection);
    }

    [Fact]
    public async Task AProviderIsNamedAsThisUsersOwnDeviceOrAContactsOrNobodys()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mine = Path.Combine(_root, "me");
        DaemonOptions options = new(mine, _root, "bitbook-net", Path.Combine(_root, "me.id"), new KdfSettings(2, 65536));
        using FeedWriter writer = new(mine, _clock);
        using PendingIdentity me = new KeyStore(options).Prepare("passphrase", identityOffline: false);
        await Genesis.PublishAsync(writer, me, "Laptop", "Me", _clock.GetUtcNow(), ct);
        using PendingIdentity friend = new KeyStore(new DaemonOptions(Path.Combine(_root, "friend"), _root, "bitbook-net", Path.Combine(_root, "f.id"), new KdfSettings(2, 65536)))
            .Prepare("passphrase", identityOffline: false);
        using FeedWriter friendWriter = new(Path.Combine(_root, "friend"), _clock);
        ContactStore contacts = new(mine);
        contacts.Save(new Contact(await Genesis.PublishAsync(friendWriter, friend, "Phone", "Friend", _clock.GetUtcNow(), ct), [], null, PendingDelivery.None));
        OwnDevices own = new(options, writer);
        own.Load(me.Identity);
        Transfers transfers = new(contacts, own, _clock);
        transfers.Changed += (_, progress) => _events.Add(progress);

        using Transfer file = transfers.Start(friend.Identity, FeedName.Main, $"media/2026/11/{PostId}/a.jpg", 10);
        file.Report(new FetchProgress(1, 10, Endpoint(me)));
        Assert.Equal(me.Identity.ToString(), _events[^1].ProviderIdentity);
        file.Report(new FetchProgress(2, 10, Endpoint(friend)));
        Assert.Equal(friend.Identity.ToString(), _events[^1].ProviderIdentity);
        file.Report(new FetchProgress(3, 10, _mesh));
        Assert.Equal(string.Empty, _events[^1].ProviderIdentity);
    }

    private static EndpointKey Endpoint(PendingIdentity identity)
    {
        using Ed25519KeyPair endpoint = Ed25519KeyPair.FromSeed(identity.Device.EndpointSeed);
        return new EndpointKey(endpoint.PublicKey);
    }

    private Transfers New()
    {
        DaemonOptions options = new(_root, _root, "bitbook-net", Path.Combine(_root, "id"), new KdfSettings(2, 65536));
        FeedWriter writer = new(_root, _clock);
        Transfers transfers = new(new ContactStore(_root), new OwnDevices(options, writer), _clock);
        transfers.Changed += (_, progress) => _events.Add(progress);
        return transfers;
    }

    private static T Key<T>(byte seed, Func<Key32, T> make)
    {
        using Ed25519KeyPair key = Ed25519KeyPair.FromSeed(Enumerable.Repeat(seed, 32).ToArray());
        return make(key.PublicKey);
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
