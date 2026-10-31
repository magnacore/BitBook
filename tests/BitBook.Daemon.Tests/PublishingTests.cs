// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Formats;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.SelfFeed;
using BitBook.Daemon.Friends;
using BitBook.Daemon.Publishing;

namespace BitBook.Daemon.Tests;

/// <summary>The folder's writer, the first batches, the self-feed log and the contact cache (TODO 2.6).</summary>
public sealed class PublishingTests : IDisposable
{
    private static readonly DateTimeOffset Start = Rfc3339.Parse("2026-10-21T08:00:00Z");
    private readonly string _folder = Path.Combine(AppContext.BaseDirectory, "publishing", Guid.NewGuid().ToString("N")[..8]);
    private readonly ManualClock _clock = new(Start);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public async Task ChainsSurviveACrashBeforeTheHeadAndRefuseToOverwriteContent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using FeedWriter writer = new(_folder, _clock);
        (IdentityKey identity, DeviceList devices, Ed25519KeyPair signer) = await GenesisAsync(writer, ct);
        using (signer)
        {
            FolderLayout layout = new(_folder, identity);
            string chain = layout.ManifestDirectory(identity, FeedName.Self, new SigningKey(signer.PublicKey));

            // A crash between the batch and the head: the next batch still follows the highest batch on disk.
            File.Delete(Path.Combine(chain, "head.json"));
            SelfFeedLog log = new(_folder, identity, writer, _clock);
            await log.AppendAsync(SelfEventNames.Blocked, Data(Bob()), signer, ct);
            Assert.True(File.Exists(Path.Combine(chain, "batches", "2.json")));
            Assert.Empty((await FeedLoader.LoadAsync(layout, identity, FeedName.Self, devices, null, ct)).Problems);
            Assert.Empty(Directory.GetFiles(Path.Combine(_folder, ".local", "tmp")));

            // Content is never replaced; state documents are.
            string path = (await FeedLoader.LoadAsync(layout, identity, FeedName.Self, devices, null, ct)).Files.Single(f => f.Path.StartsWith("events/", StringComparison.Ordinal)).Path;
            await Assert.ThrowsAsync<InvalidOperationException>(() => writer.PublishAsync(identity, FeedName.Self, signer, [new FileWrite(path, "event", new byte[] { 1 })], ct));
            byte[] audience = await File.ReadAllBytesAsync(layout.FileInFeed(identity, FeedName.Self, "audience.json"), ct);
            await writer.PublishAsync(identity, FeedName.Self, signer, [new FileWrite("audience.json", "state", audience)], ct);

            // A damaged own chain is never built on.
            await File.WriteAllTextAsync(Path.Combine(chain, "batches", "9.json"), "{}", ct);
            InvalidOperationException damaged = await Assert.ThrowsAsync<InvalidOperationException>(() => writer.PublishAsync(identity, FeedName.Self, signer, [], ct));
            Assert.Contains("damaged at batch 9", damaged.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SelfEventsStayInOrderWhenTheClockGoesBack()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using FeedWriter writer = new(_folder, _clock);
        (IdentityKey identity, DeviceList devices, Ed25519KeyPair signer) = await GenesisAsync(writer, ct);
        using (signer)
        {
            SelfFeedLog log = new(_folder, identity, writer, _clock);
            IdentityKey bob = Bob();
            SelfEvent blocked = await log.AppendAsync(SelfEventNames.Blocked, Data(bob), signer, ct);
            _clock.Now -= TimeSpan.FromHours(1);
            SelfEvent unblocked = await log.AppendAsync(SelfEventNames.Unblocked, Data(bob), signer, ct);
            Assert.True(unblocked.Id > blocked.Id);
            Assert.Equal(FriendStatus.None, log.State.Friends[bob].Status);

            SelfFeedLog reloaded = new(_folder, identity, writer, _clock);
            Assert.Empty(await reloaded.LoadAsync(devices, ct));
            Assert.Equal(FriendStatus.None, reloaded.State.Friends[bob].Status);
            Assert.True(File.Exists(new FolderLayout(_folder, identity).FriendsFile));

            // Only the same merge key moves a new event's ULID (SPEC §7.5): an event from a clock days ahead doesn't hold
            // back changes to anyone else, which take effect now.
            _clock.Now += TimeSpan.FromDays(3);
            await log.AppendAsync(SelfEventNames.Blocked, Data(bob), signer, ct);
            _clock.Now -= TimeSpan.FromDays(3);
            IdentityKey carol = new(new Key32(Enumerable.Repeat((byte)7, 32).ToArray()));
            SelfEvent other = await log.AppendAsync(SelfEventNames.Blocked, Data(carol), signer, ct);
            Assert.Equal(_clock.Now.ToUnixTimeMilliseconds(), other.Id.UnixTimeMilliseconds);
            Assert.Equal(FriendStatus.Blocked, log.State.Friends[carol].Status);
        }
    }

    [Theory]
    [InlineData(null, "This computer")]
    [InlineData("   ", "This computer")]
    [InlineData("  Laptop ", "Laptop")]
    public void DeviceNamesAreTrimmed(string? name, string expected)
    {
        Assert.Equal(expected, Genesis.DeviceName(name));
    }

    [Fact]
    public void LongDeviceNamesAreCutOnACharacterBoundary()
    {
        string name = Genesis.DeviceName(new string('a', 62) + "😀😀");
        Assert.Equal(new string('a', 62), name);
        Assert.True(Encoding.UTF8.GetByteCount(Genesis.DeviceName(new string('é', 40))) <= Genesis.MaxDeviceNameBytes);
    }

    [Fact]
    public void AContactNeverGoesBackToAnOlderDeviceList()
    {
        DeviceList older = VectorDevices("a-devices-1.json");
        DeviceList newer = VectorDevices("a-devices-2.json");
        ContactStore store = new(_folder);
        store.Save(new Contact(newer, ["192.168.1.20:41641"], new Uri("https://relay.example.org"), PendingDelivery.Accept));
        Contact saved = store.Save(new Contact(older, [], null, PendingDelivery.None));
        Assert.Equal(newer.Seq, saved.Devices.Seq);

        Contact read = Assert.Single(store.List());
        Assert.Equal((newer.Seq, PendingDelivery.None, null), (read.Devices.Seq, read.Deliver, read.Relay));
        Assert.Equal(newer.Primary, read.Endpoints[0]);
        Assert.Null(store.Get(Bob()));

        // A damaged or misplaced file is never trusted.
        File.WriteAllText(Path.Combine(_folder, ".local", "contacts", Bob() + ".json"), "{ not json");
        Assert.Null(store.Get(Bob()));
        Assert.Single(store.List());
    }

    private async Task<(IdentityKey Identity, DeviceList Devices, Ed25519KeyPair Signer)> GenesisAsync(FeedWriter writer, CancellationToken ct)
    {
        KeyStore keys = new(new DaemonOptions(_folder, _folder, "bitbook-net", Path.Combine(_folder, "id"), new KdfSettings(2, 65536)));
        using PendingIdentity pending = keys.Prepare("passphrase", identityOffline: false);
        DeviceList devices = await Genesis.PublishAsync(writer, pending, "Laptop", "Alice", Start, ct);
        return (pending.Identity, devices, Ed25519KeyPair.FromSeed(pending.Device.SigningSeed));
    }

    private static JsonObject Data(IdentityKey identity)
    {
        return new JsonObject([new("identity", new JsonString(identity.ToString()))]);
    }

    private static IdentityKey Bob()
    {
        return IdentityKey.Parse("bb10m3x6walthxjextjdzp6hh98wu0kl7fhrs3jtnw0qzsucrd6024se63uf4");
    }

    private static DeviceList VectorDevices(string file)
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(TestHost.RepoRoot(), "docs", "test-vectors", "v1", "files", file));
        Assert.True(DeviceList.TryParse(bytes, out DeviceList? list, out string? error), error);
        return list;
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
