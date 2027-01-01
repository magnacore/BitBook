// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.Messages;
using BitBook.Daemon.Messaging;
using BitBook.Net;

namespace BitBook.Daemon.Friends;

/// <summary>
/// A friend's device this device doesn't know yet, waiting for the user's decision (SPEC §3.6 step 3).
/// </summary>
/// <param name="Devices">The announced, identity-signed list.</param>
/// <param name="Held">The friend's list held here before, if any.</param>
public sealed record DeviceRequest(DeviceList Devices, DeviceList? Held)
{
    /// <summary>The entries the announced list adds.</summary>
    public IReadOnlyList<DeviceEntry> NewDevices => [.. Devices.Devices.Where(d => Held?.FindByEndpoint(d.Endpoint) is null)];
}

/// <summary>
/// The friend's side of recovery (SPEC §3.6, §9.3 <c>DEVICE_ANNOUNCE</c>): a friend's identity-signed device list sent
/// by a device it names. One that isn't newer than the held list gets <c>DEVICES_CURRENT</c> back; a newer one that
/// keeps every entry waits for the user, because a recovery phrase can be stolen. Approving it updates the contact,
/// the peers and the grants, so the friend's new device can reach this one and fetch its own feeds back from here.
/// Pending requests live in <c>.local/device-requests.json</c> (a device-local cache: the friend announces again).
/// </summary>
public sealed partial class DeviceRequests(DaemonOptions options, ContactStore contacts, FriendService friends, RequestRouter router, Sync.AccessControl access, ILogger<DeviceRequests> logger)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<IdentityKey, DeviceList> _pending = [];
    private (INetworkTransport Network, IdentityKey Self)? _running;

    /// <summary>A request arrived, or was decided.</summary>
    public event EventHandler<IdentityKey>? Changed;

    private string StorePath => Path.Combine(options.Folder, ".local", "device-requests.json");

    /// <summary>Starts answering <c>DEVICE_ANNOUNCE</c>, with the pending requests read back.</summary>
    public void Start(INetworkTransport network, IdentityKey self)
    {
        friends.DevicesOffered -= OnOffered;
        friends.DevicesOffered += OnOffered;
        lock (_lock)
        {
            _pending.Clear();
            foreach (DeviceList list in Load())
            {
                _pending[list.Identity] = list;
            }

            _running = (network, self);
        }

        router.Register(MessageTypes.DeviceAnnounce, (from, fromStranger, _, message, ct) => HandleAsync(from, fromStranger, message, ct));
    }

    /// <summary>Stops answering.</summary>
    public void Stop()
    {
        router.Unregister(MessageTypes.DeviceAnnounce);
        lock (_lock)
        {
            _running = null;
        }
    }

    /// <summary>The requests waiting for a decision.</summary>
    public IReadOnlyList<DeviceRequest> List()
    {
        lock (_lock)
        {
            return [.. _pending.Values.Select(d => new DeviceRequest(d, Held(d.Identity)))];
        }
    }

    /// <summary>
    /// Approves <paramref name="identity"/>'s announced devices: those of <paramref name="list"/>, the one the user saw
    /// (its payload hash; empty for whichever waits). Another list may have come meanwhile, from someone who holds the
    /// friend's recovery phrase. Returns whether that request was waiting.
    /// </summary>
    public async Task<bool> ApproveAsync(IdentityKey identity, string list, CancellationToken cancellationToken)
    {
        DeviceList? devices;
        (INetworkTransport Network, IdentityKey Self)? running;
        lock (_lock)
        {
            running = _running;
            if (!_pending.TryGetValue(identity, out devices) || !IsThat(devices, list))
            {
                return false;
            }
        }

        await friends.UpdateDevicesAsync(devices, cancellationToken).ConfigureAwait(false);
        if (running is { } r)
        {
            await access.GrantAsync(r.Network, r.Self, null, cancellationToken).ConfigureAwait(false);

            // Every held feed: their own back to them, and others' that the mesh lets them fetch through this device.
            foreach ((IdentityKey owner, FeedName feed) in FolderFeeds.Received(new FolderLayout(options.Folder, r.Self)).ToList())
            {
                await access.GrantReceivedAsync(r.Network, r.Self, owner, feed, cancellationToken).ConfigureAwait(false);
            }
        }

        Remove(identity, devices);
        LogApproved(logger, identity, devices.Seq);
        return true;
    }

    /// <summary>Declines the request. Returns whether one was waiting.</summary>
    public bool Reject(IdentityKey identity, string list)
    {
        DeviceList? devices;
        lock (_lock)
        {
            if (!_pending.TryGetValue(identity, out devices) || !IsThat(devices, list))
            {
                return false;
            }
        }

        Remove(identity, devices);
        return true;
    }

    private static bool IsThat(DeviceList waiting, string list) => string.IsNullOrEmpty(list) || waiting.PayloadHash.ToString() == list;

    private Task<byte[]?> HandleAsync(EndpointKey from, bool fromStranger, JsonObject message, CancellationToken cancellationToken)
    {
        if (!DeviceAnnounce.TryRead(message, out DeviceAnnounce? announce, out string? error))
        {
            return Task.FromResult<byte[]?>(Message.Error(ErrorCodes.BadRequest, error));
        }

        DeviceList devices = announce.Devices;
        if (!friends.AcceptedFriends().Contains(devices.Identity))
        {
            return Task.FromResult<byte[]?>(Message.Error(ErrorCodes.NotAllowed, "not a friend"));
        }

        // Binding the connection to the document (SPEC §9.3).
        if (devices.FindByEndpoint(from) is not { IsRevoked: false })
        {
            return Task.FromResult<byte[]?>(Message.Error(ErrorCodes.NotAllowed, "the sender isn't in the announced list"));
        }

        if (friends.KeyClash(devices) is string clash)
        {
            return Task.FromResult<byte[]?>(Message.Error(ErrorCodes.NotAllowed, clash));
        }

        DeviceList? held = Held(devices.Identity);
        if (held is not null && held.Seq >= devices.Seq)
        {
            return Task.FromResult<byte[]?>(new DevicesCurrent(held).ToBytes());
        }

        if (held is not null && !DeviceListRules.IsValidSuccessor(held, devices, out string? invalid))
        {
            return Task.FromResult<byte[]?>(Message.Error(ErrorCodes.BadRequest, $"the list can't follow the held one: {invalid}"));
        }

        Ask(devices);
        return Task.FromResult<byte[]?>(Message.Write(MessageTypes.Ok));
    }

    /// <summary>A friend's new device came with an invite instead of an announcement: the user decides all the same.</summary>
    private void OnOffered(object? sender, DeviceList devices) => Ask(devices);

    /// <summary>Puts a checked list before the user.</summary>
    private void Ask(DeviceList devices)
    {
        lock (_lock)
        {
            if (_pending.TryGetValue(devices.Identity, out DeviceList? waiting) && waiting.PayloadHash == devices.PayloadHash)
            {
                return;
            }

            _pending[devices.Identity] = devices;
            Save();
        }

        LogRequested(logger, devices.Identity, devices.Seq);
        Changed?.Invoke(this, devices.Identity);
    }

    /// <summary>The friend's newest list known here: their contact's or the one in their main feed.</summary>
    private DeviceList? Held(IdentityKey identity)
    {
        DeviceList? contact = contacts.Get(identity)?.Devices;
        IdentityKey self = _running?.Self ?? identity;
        DeviceList? folder = FeedLoader.TryLoadDevices(new FolderLayout(options.Folder, self), identity, out DeviceList? held, out _) && identity != self ? held : null;
        return contact is null ? folder : folder is null ? contact : DeviceListRules.Winner(contact, folder);
    }

    private void Remove(IdentityKey identity, DeviceList devices)
    {
        lock (_lock)
        {
            if (_pending.TryGetValue(identity, out DeviceList? waiting) && waiting.PayloadHash == devices.PayloadHash)
            {
                _pending.Remove(identity);
                Save();
            }
        }

        Changed?.Invoke(this, identity);
    }

    private List<DeviceList> Load()
    {
        List<DeviceList> lists = [];
        if (File.Exists(StorePath) && StrictJson.TryParse(File.ReadAllBytes(StorePath), out JsonValue? value, out _) && value is JsonObject o
            && o.TryGet("requests", out JsonValue? items) && items is JsonArray array)
        {
            foreach (JsonObject item in array.Items.OfType<JsonObject>())
            {
                if (DeviceList.TryParse(Jcs.SerializeUtf8(item), out DeviceList? list, out _))
                {
                    lists.Add(list);
                }
            }
        }

        return lists;
    }

    /// <summary>Writes the pending requests (the caller holds the lock).</summary>
    private void Save()
    {
        JsonObject document = new([
            new("format", new JsonInt(1)),
            new("type", new JsonString("device-requests")),
            new("requests", new JsonArray(_pending.Values.Select(d => StrictJson.Parse(d.StoredBytes.Span)))),
        ]);
        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        string temporary = StorePath + ".new";
        File.WriteAllBytes(temporary, Jcs.SerializeUtf8(document));
        PatientFile.Move(temporary, StorePath, overwrite: true);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Identity} announced a new device list (version {Seq}): waiting for approval.")]
    private static partial void LogRequested(ILogger logger, IdentityKey identity, long seq);

    [LoggerMessage(Level = LogLevel.Information, Message = "Approved {Identity}'s device list (version {Seq}).")]
    private static partial void LogApproved(ILogger logger, IdentityKey identity, long seq);
}
