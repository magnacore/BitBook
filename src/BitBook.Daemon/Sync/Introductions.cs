// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Messages;
using BitBook.Daemon.Friends;
using BitBook.Daemon.Messaging;
using BitBook.Net;

namespace BitBook.Daemon.Sync;

/// <summary>A friend's device that accepted an introduction (SPEC 1.3 §9.5): dial it at <paramref name="Address"/> now.</summary>
/// <param name="Friend">The friend.</param>
/// <param name="Endpoint">The friend's device.</param>
/// <param name="Address">Where the introducer sees it.</param>
public sealed record IntroductionAccepted(IdentityKey Friend, EndpointKey Endpoint, string Address);

/// <summary>
/// Friends introduce friends (SPEC 1.3 §9.5, TODO 5.15): two devices behind home routers, which can't reach each other,
/// are put in touch by a device of a mutual friend that both can reach, so that both dial at once and their routers let
/// the other in. This service answers <c>INTRODUCE</c> (as the introducer) and <c>INTRODUCTION</c> (as the one asked for),
/// and asks for introductions (<see cref="AskAsync"/>); <see cref="SyncService"/> does the dialing, so whatever is
/// reached is synced as usual. Addresses go only between friends who chose it: the asker's to the friend it asked for,
/// the friend's to the asker only after the friend accepted.
/// </summary>
/// <param name="friends">Who's a friend.</param>
/// <param name="contacts">Friends' device lists and addresses.</param>
/// <param name="router">The <c>bitbook/1</c> router.</param>
/// <param name="clock">The clock (rate limits).</param>
/// <param name="logger">The log.</param>
public sealed partial class Introductions(FriendService friends, ContactStore contacts, RequestRouter router, TimeProvider clock, ILogger<Introductions> logger)
{
    /// <summary>How many introductions a friend may ask for, or send, per minute (SPEC 1.3 §9.5).</summary>
    public const int PerMinute = 6;

    /// <summary>How long one side of an introduction keeps dialing (SPEC 1.3 §9.5).</summary>
    public static TimeSpan DialFor { get; } = TimeSpan.FromSeconds(20);

    /// <summary>The pause between two dials.</summary>
    public static TimeSpan DialEvery { get; } = TimeSpan.FromSeconds(1);

    /// <summary>How long the introducer waits for each of the friend's devices.</summary>
    private static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<(string Kind, IdentityKey Friend), Queue<DateTimeOffset>> _recent = new();
    private INetworkTransport? _network;

    /// <summary>A friend's device accepted an introduction this device was asked to make (as the one asked for).</summary>
    public event EventHandler<IntroductionAccepted>? Accepted;

    /// <summary>Answers introductions on <paramref name="network"/> from now on.</summary>
    public void Start(INetworkTransport network)
    {
        _network = network ?? throw new ArgumentNullException(nameof(network));
        router.Register(IntroduceRequest.Type, (from, _, seenAt, message, ct) => IntroduceAsync(from, seenAt, message, ct));
        router.Register(IntroductionNotice.Type, (from, _, _, message, _) => Task.FromResult<byte[]?>(AcceptIntroduction(from, message)));
    }

    /// <summary>Stops answering.</summary>
    public void Stop()
    {
        router.Unregister(IntroduceRequest.Type);
        router.Unregister(IntroductionNotice.Type);
        _network = null;
        _recent.Clear();
    }

    /// <summary>
    /// Asks <paramref name="introducers"/>' devices, one after another, to introduce this device to <paramref name="friend"/>:
    /// the addresses at which the first one that could sees the friend's accepting devices, or none.
    /// </summary>
    public async Task<IReadOnlyList<string>> AskAsync(IdentityKey friend, IEnumerable<IdentityKey> introducers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(introducers);
        if (_network is not { } network)
        {
            return [];
        }

        byte[] ask = new IntroduceRequest(friend).ToBytes();
        foreach (IdentityKey introducer in introducers.Where(i => i != friend))
        {
            if (contacts.Get(introducer) is not { } contact)
            {
                continue;
            }

            foreach (EndpointKey endpoint in ReadingDevices(contact.Devices))
            {
                try
                {
                    NetworkReply reply = await network.ExchangeAsync(endpoint, ask, new AddressHints(contact.Addresses, contact.Relay), AskTimeout, cancellationToken).ConfigureAwait(false);
                    if (Message.TryParse(reply.Message, out JsonObject? message, out string? type, out _) && type == IntroducedReply.Type
                        && IntroducedReply.TryRead(message, out IntroducedReply? introduced, out _) && introduced.Addresses.Count > 0)
                    {
                        LogIntroduced(logger, friend, introducer, introduced.Addresses.Count);
                        return introduced.Addresses;
                    }
                }
                catch (NetworkException)
                {
                    // That device of the introducer is out of reach too: the next one.
                }
            }
        }

        return [];
    }

    /// <summary>As the introducer: passes the asker's address on to the friend asked for, and the friend's back.</summary>
    private async Task<byte[]?> IntroduceAsync(EndpointKey from, string? seenAt, JsonObject message, CancellationToken cancellationToken)
    {
        if (!IntroduceRequest.TryRead(message, out IntroduceRequest? request, out string? error))
        {
            return Message.Error(ErrorCodes.BadRequest, error);
        }

        // Both must be this user's friends, and the asker must be seen over a direct path: there's an address to pass on.
        if (friends.FriendOf(from) is not IdentityKey asker || seenAt is null || request.Identity == asker || !friends.AcceptedFriends().Contains(request.Identity)
            || contacts.Get(request.Identity) is not { } contact || _network is not { } network)
        {
            return Message.Error(ErrorCodes.NotAllowed, "no introduction to give");
        }

        if (!Allow("introduce", asker))
        {
            return Message.Error(ErrorCodes.RateLimited, "too many introductions");
        }

        byte[] notice = new IntroductionNotice(asker, from, seenAt).ToBytes();
        List<string> addresses = [];
        foreach (EndpointKey endpoint in ReadingDevices(contact.Devices))
        {
            try
            {
                NetworkReply reply = await network.ExchangeAsync(endpoint, notice, new AddressHints(contact.Addresses, contact.Relay), AskTimeout, cancellationToken).ConfigureAwait(false);
                if (Message.TryParse(reply.Message, out _, out string? type, out _) && type == MessageTypes.Ok && reply.SeenAt is { } seen)
                {
                    addresses.Add(seen);
                }
            }
            catch (NetworkException)
            {
                // That device is out of reach for this one too.
            }
        }

        LogIntroducing(logger, asker, request.Identity, addresses.Count);
        return new IntroducedReply([.. addresses.Distinct(StringComparer.Ordinal).Take(AddressRules.MaxAddresses)]).ToBytes();
    }

    /// <summary>As the one asked for: accepts an introduction to a friend's device, which this device then dials.</summary>
    private byte[] AcceptIntroduction(EndpointKey from, JsonObject message)
    {
        if (!IntroductionNotice.TryRead(message, out IntroductionNotice? notice, out string? error))
        {
            return Message.Error(ErrorCodes.BadRequest, error);
        }

        // From a friend, about a friend's own reading device: nobody else's address is dialed.
        if (friends.FriendOf(from) is not IdentityKey introducer || !friends.AcceptedFriends().Contains(notice.Identity)
            || contacts.Get(notice.Identity)?.Devices.FindByEndpoint(notice.Endpoint) is not { IsRevoked: false, Role: DeviceRole.Full or DeviceRole.Node })
        {
            return Message.Error(ErrorCodes.NotAllowed, "not an introduction to a friend's device");
        }

        if (!Allow("introduction", introducer))
        {
            return Message.Error(ErrorCodes.RateLimited, "too many introductions");
        }

        LogAccepted(logger, notice.Identity, introducer);
        Accepted?.Invoke(this, new IntroductionAccepted(notice.Identity, notice.Endpoint, notice.Address));
        return Message.Write(MessageTypes.Ok);
    }

    private static IEnumerable<EndpointKey> ReadingDevices(DeviceList devices) =>
        devices.Devices.Where(d => !d.IsRevoked && d.Role is DeviceRole.Full or DeviceRole.Node).Select(d => d.Endpoint);

    /// <summary>Whether <paramref name="friend"/> may have one more of <paramref name="kind"/> this minute (SPEC 1.3 §9.5).</summary>
    private bool Allow(string kind, IdentityKey friend)
    {
        Queue<DateTimeOffset> times = _recent.GetOrAdd((kind, friend), _ => new Queue<DateTimeOffset>());
        lock (times)
        {
            DateTimeOffset now = clock.GetUtcNow();
            while (times.Count > 0 && now - times.Peek() >= TimeSpan.FromMinutes(1))
            {
                times.Dequeue();
            }

            if (times.Count >= PerMinute)
            {
                return false;
            }

            times.Enqueue(now);
            return true;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Introduced to {Friend} by {Introducer}: {Count} addresses to dial.")]
    private static partial void LogIntroduced(ILogger logger, IdentityKey friend, IdentityKey introducer, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Introducing {Asker} to {Friend}: {Count} of the friend's devices accepted.")]
    private static partial void LogIntroducing(ILogger logger, IdentityKey asker, IdentityKey friend, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Accepted an introduction to {Friend} from {Introducer}: dialing.")]
    private static partial void LogAccepted(ILogger logger, IdentityKey friend, IdentityKey introducer);
}
