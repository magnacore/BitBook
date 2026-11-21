// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.Messages;
using BitBook.Daemon.Tests;
using Grpc.Core;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// Revoking a lost device (SPEC §3.2, TODO 2.16g): what it wrote before the user lost it stays valid, what it wrote after
/// disappears for the user's devices and friends alike, and it can't reach anyone any more.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class RevocationTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task ADeviceWithoutTheIdentityKeyRevokesWithTheRecoveryPhrase()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, _, _, _) = await _world.BefriendAsync(ct);
        (RunningDaemon phone, Status phoneStatus) = await _world.PairAsync(desktop, "alice-phone", "Phone");
        (_, Status tabletStatus) = await _world.PairAsync(desktop, "alice-tablet", "Tablet");
        Assert.False(phoneStatus.HoldsIdentityKey);
        Assert.True((await desktop.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).HoldsIdentityKey);

        // The phone keeps no identity key: the passphrase can't open one, and it says what can.
        RpcException noKey = await Assert.ThrowsAsync<RpcException>(async () => await phone.Client.RevokeDeviceAsync(
            new RevokeDeviceRequest { Endpoint = tabletStatus.Endpoint, Passphrase = World.Passphrase }, cancellationToken: ct));
        Assert.Equal(StatusCode.FailedPrecondition, noKey.StatusCode);
        Assert.Contains("recovery phrase", noKey.Status.Detail, StringComparison.Ordinal);

        // Not a phrase, or another account's: refused, nothing signed.
        RpcException malformed = await Assert.ThrowsAsync<RpcException>(async () => await phone.Client.RevokeDeviceAsync(
            new RevokeDeviceRequest { Endpoint = tabletStatus.Endpoint, RecoveryPhrase = "apple banana cherry" }, cancellationToken: ct));
        Assert.Equal(StatusCode.InvalidArgument, malformed.StatusCode);
        RpcException others = await Assert.ThrowsAsync<RpcException>(async () => await phone.Client.RevokeDeviceAsync(
            new RevokeDeviceRequest { Endpoint = tabletStatus.Endpoint, RecoveryPhrase = _world.PhraseOf("bob") }, cancellationToken: ct));
        Assert.Equal(StatusCode.PermissionDenied, others.StatusCode);

        // With Alice's 24 words it signs the revocation, and everyone takes it; the phone still keeps no key afterwards.
        DeviceInfo revoked = await phone.Client.RevokeDeviceAsync(new RevokeDeviceRequest { Endpoint = tabletStatus.Endpoint, RecoveryPhrase = _world.PhraseOf("alice") }, cancellationToken: ct);
        Assert.True(revoked.Revoked);
        await World.EventuallyAsync(
            async () => (await desktop.Client.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: ct)).Devices.Single(d => d.Endpoint == tabletStatus.Endpoint).Revoked, ct, TimeSpan.FromSeconds(60));
        Assert.False((await phone.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).HoldsIdentityKey);
    }

    [Fact]
    public async Task ALostLaptopsLaterPostsDisappearEverywhereAndItsEarlierOnesStay()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon laptop, Status laptopStatus) = await _world.PairAsync(desktop, "alice-laptop", "Laptop");
        await World.EventuallyAsync(async () => (await laptop.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends.Any(f => f.Identity == bobStatus.Identity), ct);
        CreatePostResponse before = await laptop.Client.CreatePostAsync(new CreatePostRequest { Body = "Before I lost it" }, cancellationToken: ct);
        await laptop.Client.SendChatAsync(new SendChatRequest { Friend = bobStatus.Identity, Body = "Mine" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasAsync(desktop, before.Id, ct), ct);
        await World.EventuallyAsync(async () => await HasAsync(bob, before.Id, ct), ct);
        await World.EventuallyAsync(async () => await ChatsAsync(bob, aliceStatus, ct) == "Mine" && await ChatsAsync(desktop, bobStatus, ct) == "Mine", ct);

        // The last time Alice had the laptop, to the second as RFC 3339 times are; then someone else posts with it, and
        // everyone receives that too.
        DateTimeOffset lostAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1);
        await Task.Delay(lostAt - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(100), ct);
        CreatePostResponse after = await laptop.Client.CreatePostAsync(new CreatePostRequest { Body = "Posted by the thief" }, cancellationToken: ct);
        await laptop.Client.SendChatAsync(new SendChatRequest { Friend = bobStatus.Identity, Body = "The thief's" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasAsync(desktop, after.Id, ct) && await HasAsync(bob, after.Id, ct), ct);
        await World.EventuallyAsync(async () => await ChatsAsync(bob, aliceStatus, ct) == "Mine|The thief's" && await ChatsAsync(desktop, bobStatus, ct) == "Mine|The thief's", ct);

        DeviceInfo revoked = await desktop.Client.RevokeDeviceAsync(
            new RevokeDeviceRequest { Endpoint = laptopStatus.Endpoint, LostAt = Rfc3339.Format(lostAt), Passphrase = World.Passphrase }, cancellationToken: ct);
        Assert.True(revoked.Revoked);
        Assert.True(Assert.Single((await desktop.Client.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: ct)).Devices, d => d.Endpoint == laptopStatus.Endpoint).Revoked);

        foreach (RunningDaemon device in new[] { desktop, bob })
        {
            await World.EventuallyAsync(async () => !await HasAsync(device, after.Id, ct), ct);
            Assert.True(await HasAsync(device, before.Id, ct));
        }

        // Chats too: the outbox is another feed, checked again in full when the device list changes.
        await World.EventuallyAsync(async () => await ChatsAsync(bob, aliceStatus, ct) == "Mine" && await ChatsAsync(desktop, bobStatus, ct) == "Mine", ct);

        // Whatever it writes now reaches nobody.
        CreatePostResponse later = await laptop.Client.CreatePostAsync(new CreatePostRequest { Body = "Still trying" }, cancellationToken: ct);
        await desktop.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        Assert.False(await HasAsync(desktop, later.Id, ct) || await HasAsync(bob, later.Id, ct));
    }

    [Fact]
    public async Task RevokingThePrimaryMakesTheRevokingDeviceThePrimary()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status desktopStatus) = await _world.PersonAsync("alice", "Alice");
        (RunningDaemon laptop, Status laptopStatus) = await _world.PairAsync(desktop, "alice-laptop", "Laptop", canAddDevices: true);
        await _world.StopAsync(desktop);

        await laptop.Client.RevokeDeviceAsync(new RevokeDeviceRequest { Endpoint = desktopStatus.Endpoint, Passphrase = World.Passphrase }, cancellationToken: ct);
        DeviceListResponse devices = await laptop.Client.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: ct);
        Assert.True(Assert.Single(devices.Devices, d => d.Endpoint == laptopStatus.Endpoint).Primary);
        Assert.True(Assert.Single(devices.Devices, d => d.Endpoint == desktopStatus.Endpoint).Revoked);
    }

    [Fact]
    public async Task OnlyAnIdentityKeyHolderRevokesAnotherKnownDeviceOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status desktopStatus) = await _world.PersonAsync("alice", "Alice");
        (RunningDaemon laptop, Status laptopStatus) = await _world.PairAsync(desktop, "alice-laptop", "Laptop");

        Assert.Equal(StatusCode.InvalidArgument, await RefusedAsync(desktop, desktopStatus.Endpoint, World.Passphrase, ct));
        Assert.Equal(StatusCode.InvalidArgument, await RefusedAsync(desktop, "bbe1notadevice", World.Passphrase, ct));
        Assert.Equal(StatusCode.PermissionDenied, await RefusedAsync(desktop, laptopStatus.Endpoint, "not it", ct));
        Assert.Equal(StatusCode.FailedPrecondition, await RefusedAsync(laptop, desktopStatus.Endpoint, World.Passphrase, ct));

        await desktop.Client.RevokeDeviceAsync(new RevokeDeviceRequest { Endpoint = laptopStatus.Endpoint, Passphrase = World.Passphrase }, cancellationToken: ct);
        Assert.Equal(StatusCode.AlreadyExists, await RefusedAsync(desktop, laptopStatus.Endpoint, World.Passphrase, ct));
    }

    [Fact]
    public async Task RevocationGoesByWhenBatchesWereReceivedNotByFileDates()
    {
        // SPEC §3.2: last_seq comes from this device's receive times. A copy or restore changes file dates: here they're
        // set a day ahead, and still the laptop's post from before it was lost stays, and the later one goes.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        (RunningDaemon laptop, Status laptopStatus) = await _world.PairAsync(desktop, "alice-laptop", "Laptop");
        CreatePostResponse before = await laptop.Client.CreatePostAsync(new CreatePostRequest { Body = "Before I lost it" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasAsync(desktop, before.Id, ct), ct);

        DateTimeOffset lostAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1);
        await Task.Delay(lostAt - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(100), ct);
        CreatePostResponse after = await laptop.Client.CreatePostAsync(new CreatePostRequest { Body = "Posted by the thief" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasAsync(desktop, after.Id, ct), ct);

        IdentityKey alice = IdentityKey.Parse(aliceStatus.Identity);
        FolderLayout layout = new(desktop.Options.Folder, alice);
        Assert.True(FeedLoader.TryLoadDevices(layout, alice, out DeviceList? devices, out _));
        string batches = Path.Combine(layout.ManifestDirectory(alice, FeedName.Main, devices.FindByEndpoint(EndpointKey.Parse(laptopStatus.Endpoint))!.Signing), "batches");
        foreach (string file in Directory.EnumerateFiles(batches))
        {
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(1));
        }

        await desktop.Client.RevokeDeviceAsync(new RevokeDeviceRequest { Endpoint = laptopStatus.Endpoint, LostAt = Rfc3339.Format(lostAt), Passphrase = World.Passphrase }, cancellationToken: ct);
        await World.EventuallyAsync(async () => !await HasAsync(desktop, after.Id, ct), ct);
        Assert.True(await HasAsync(desktop, before.Id, ct));
    }

    [Fact]
    public async Task ARevokedDeviceCantGetBackOnAFriendsAllowlistWithAnOldList()
    {
        // SPEC §9.3: a stranger's FRIEND_ACCEPT counts only for a pending_out entry. The revoked laptop is a stranger to
        // Bob now; an older devices.json that still lists it live is validly signed, but it changes nothing.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon laptop, Status laptopStatus) = await _world.PairAsync(desktop, "alice-laptop", "Laptop");
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        EndpointKey laptopEndpoint = EndpointKey.Parse(laptopStatus.Endpoint);
        FolderLayout bobLayout = new(bob.Options.Folder, IdentityKey.Parse(bobStatus.Identity));
        await World.EventuallyAsync(() => Task.FromResult(FeedLoader.TryLoadDevices(bobLayout, aliceId, out DeviceList? d, out _) && d.FindByEndpoint(laptopEndpoint) is { IsRevoked: false }), ct);
        Introduction withLaptop = World.Introduce(desktop, aliceStatus); // the list naming the laptop, which the desktop signed

        await desktop.Client.RevokeDeviceAsync(new RevokeDeviceRequest { Endpoint = laptopStatus.Endpoint, LostAt = Rfc3339.Format(DateTimeOffset.UtcNow), Passphrase = World.Passphrase }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(FeedLoader.TryLoadDevices(bobLayout, aliceId, out DeviceList? d, out _) && d.FindByEndpoint(laptopEndpoint) is { IsRevoked: true }), ct);

        // Bob has dropped the laptop from his peers once anything but a stranger message goes unanswered.
        EndpointKey bobEndpoint = EndpointKey.Parse(bobStatus.Endpoint);
        await World.EventuallyAsync(async () =>
        {
            try
            {
                await laptop.Core.Network!.RequestAsync(bobEndpoint, new HeadsQuery(aliceId, null).ToBytes(), null, TimeSpan.FromSeconds(5), ct);
                return false;
            }
            catch (Net.NetworkException)
            {
                return true;
            }
        }, ct);

        byte[] reply = await laptop.Core.Network!.RequestAsync(bobEndpoint, new FriendAccept(withLaptop, ["main"], null).ToBytes(), null, TimeSpan.FromSeconds(5), ct);
        Assert.True(Message.TryParse(reply, out JsonObject? message, out string? type, out _));
        Assert.Equal((MessageTypes.Error, ErrorCodes.NotAllowed), (type, Message.ReadError(message).Code));
        Assert.Equal(withLaptop.Devices.Seq + 1, ContactSeq(bob, aliceId));
    }

    /// <summary>The <c>seq</c> of the device list a device keeps for a friend (<c>.local/contacts/</c>).</summary>
    private static long ContactSeq(RunningDaemon device, IdentityKey friend)
    {
        string path = Path.Combine(device.Options.Folder, ".local", "contacts", friend + ".json");
        Assert.True(StrictJson.TryParse(File.ReadAllBytes(path), out JsonValue? value, out _));
        Assert.True(((JsonObject)value).TryGet("devices", out JsonValue? devices));
        return ((JsonObject)devices).GetInt("seq")!.Value;
    }

    private static async Task<StatusCode> RefusedAsync(RunningDaemon device, string endpoint, string passphrase, CancellationToken ct)
    {
        RpcException refused = await Assert.ThrowsAsync<RpcException>(async () => await device.Client.RevokeDeviceAsync(
            new RevokeDeviceRequest { Endpoint = endpoint, Passphrase = passphrase }, cancellationToken: ct));
        return refused.StatusCode;
    }

    /// <summary>The conversation's bodies, oldest first, joined with <c>|</c>.</summary>
    private static async Task<string> ChatsAsync(RunningDaemon device, Status friend, CancellationToken ct)
    {
        return string.Join('|', (await device.Client.ChatAsync(new ChatRequest { Friend = friend.Identity }, cancellationToken: ct)).Messages.Reverse().Select(m => m.Body));
    }

    private static async Task<bool> HasAsync(RunningDaemon device, string id, CancellationToken ct)
    {
        return (await device.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == id);
    }
}
