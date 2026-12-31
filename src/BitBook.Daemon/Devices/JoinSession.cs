// SPDX-License-Identifier: GPL-3.0-or-later
using System.Security.Cryptography;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Keys;
using BitBook.Core.Messages;
using BitBook.Net;

namespace BitBook.Daemon.Devices;

/// <summary>
/// The new device's side of pairing (SPEC §3.5), while it shows its pairing code: it answers only
/// <c>DEVICE_CLAIM_REQUEST</c> and <c>DEVICE_PAIR</c> carrying the offer's unexpired token. The first claim request
/// binds the token to its identity (at most one per token), and the claim is given only after the user confirmed the
/// code on this device. A <c>DEVICE_PAIR</c> is taken only from a device its own list names, and only if that list
/// names this device with exactly the offered keys and the stated role.
/// </summary>
/// <param name="offer">The offer shown.</param>
/// <param name="secrets">This device's new keys (owned by the caller).</param>
/// <param name="clock">The clock.</param>
/// <param name="complete">Takes a verified pairing (writes the list and the keys); returns why it failed, or <see langword="null"/>.</param>
/// <param name="claimWait">How long a claim request is held (default <see cref="ClaimWait"/>; tests shorten it).</param>
public sealed class JoinSession(PairOffer offer, DeviceSecrets secrets, TimeProvider clock, Func<DevicePair, CancellationToken, Task<string?>> complete, TimeSpan? claimWait = null)
{
    /// <summary>
    /// How long a claim request is held while the user hasn't confirmed yet: below the sidecar's 1-minute reply limit,
    /// so the existing device gets a "waiting" answer and asks again.
    /// </summary>
    public static readonly TimeSpan ClaimWait = TimeSpan.FromSeconds(40);

    private readonly Lock _lock = new();
    private readonly TaskCompletionSource<bool> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IdentityKey? _claimedBy;
    private bool _pairing;
    private bool _closed;

    /// <summary>A device asked to pair this one into an identity: show the code (<see cref="Code"/>) and ask the user.</summary>
    public event EventHandler<IdentityKey>? Claimed;

    /// <summary>The offer shown.</summary>
    public PairOffer Offer => offer;

    /// <summary>The identity whose device scanned the offer, once one did.</summary>
    public IdentityKey? ClaimedBy
    {
        get
        {
            lock (_lock)
            {
                return _claimedBy;
            }
        }
    }

    /// <summary>
    /// The device that paired this one and where it was seen, set before the pairing is completed: a storage device has
    /// no other way to find it again (<see cref="Sync.OwnSightings"/>).
    /// </summary>
    public (EndpointKey Device, string? SeenAt)? PairedBy { get; private set; }

    /// <summary>The 6-digit code to compare, once a device scanned the offer.</summary>
    public string? Code => ClaimedBy is IdentityKey identity ? offer.ConfirmationCodeFor(identity) : null;

    /// <summary>
    /// The user's decision on the code. Returns <see langword="false"/> if no device has scanned the offer yet, or the
    /// decision was already made.
    /// </summary>
    public bool Decide(bool codesMatch)
    {
        lock (_lock)
        {
            return _claimedBy is not null && !_closed && _decision.TrySetResult(codesMatch);
        }
    }

    /// <summary>Withdraws the offer: its token stops working.</summary>
    public void Close()
    {
        lock (_lock)
        {
            _closed = true;
        }

        _decision.TrySetResult(false);
    }

    /// <summary>The network's request handler while pairing.</summary>
    public async Task<byte[]?> HandleAsync(IncomingRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Message.TryParse(request.Message.Span, out JsonObject? message, out string? type, out _))
        {
            return null;
        }

        return type switch
        {
            MessageTypes.DeviceClaimRequest => await ClaimAsync(message, cancellationToken).ConfigureAwait(false),
            MessageTypes.DevicePair => await PairAsync(request.From, request.SeenAt, message, cancellationToken).ConfigureAwait(false),
            _ => null,
        };
    }

    private async Task<byte[]> ClaimAsync(JsonObject message, CancellationToken cancellationToken)
    {
        if (!DeviceClaimRequest.TryRead(message, out DeviceClaimRequest? request, out string? error))
        {
            return Message.Error(ErrorCodes.BadRequest, error);
        }

        if (CheckToken(request.Token.Span) is byte[] refused)
        {
            return refused;
        }

        bool first;
        lock (_lock)
        {
            if (_claimedBy is IdentityKey bound && bound != request.Identity)
            {
                return Message.Error(ErrorCodes.InvalidToken, "this pairing code is already being used by another account");
            }

            first = _claimedBy is null;
            _claimedBy = request.Identity;
        }

        if (first)
        {
            Claimed?.Invoke(this, request.Identity);
        }

        Task<bool> decision = _decision.Task;
        if (await Task.WhenAny(decision, Task.Delay(claimWait ?? ClaimWait, clock, cancellationToken)).ConfigureAwait(false) != decision)
        {
            return Message.Error(ErrorCodes.NotAllowed, "waiting for the user to confirm the code on the new device");
        }

        if (!await decision.ConfigureAwait(false))
        {
            return Message.Error(ErrorCodes.InvalidToken, "the code was refused on the new device");
        }

        using Ed25519KeyPair endpoint = Ed25519KeyPair.FromSeed(secrets.EndpointSeed);
        using Ed25519KeyPair signing = Ed25519KeyPair.FromSeed(secrets.SigningSeed);
        return new DeviceClaimReply(DeviceClaim.Create(request.Identity, endpoint, signing, offer.Kem)).ToBytes();
    }

    private async Task<byte[]> PairAsync(EndpointKey from, string? seenAt, JsonObject message, CancellationToken cancellationToken)
    {
        if (!DevicePair.TryRead(message, out DevicePair? pair, out string? error))
        {
            return Message.Error(ErrorCodes.BadRequest, error);
        }

        try
        {
            if (CheckToken(pair.Token.Span) is byte[] refused)
            {
                return refused;
            }

            lock (_lock)
            {
                if (_claimedBy != pair.Identity || !_decision.Task.IsCompletedSuccessfully || !_decision.Task.Result)
                {
                    return Message.Error(ErrorCodes.NotAllowed, "the code wasn't confirmed for this account on the new device");
                }
            }

            // Binding the connection to the document (SPEC §9.3): the sender is a device of this identity.
            if (pair.Devices.FindByEndpoint(from) is not { IsRevoked: false })
            {
                return Message.Error(ErrorCodes.NotAllowed, "the sender isn't a device of this account");
            }

            if (pair.Devices.FindByEndpoint(offer.Endpoint) is not { IsRevoked: false } mine || mine.Signing != offer.Signing || mine.Kem != offer.Kem)
            {
                return Message.Error(ErrorCodes.BadRequest, "the device list doesn't name this device with its keys");
            }

            if (mine.Role != pair.Role)
            {
                return Message.Error(ErrorCodes.BadRequest, "role doesn't match this device's role in the list");
            }

            if (pair.Role == DeviceRole.Storage && pair.IdentitySeed is { Length: > 0 })
            {
                return Message.Error(ErrorCodes.BadRequest, "a storage device never takes the identity key");
            }

            lock (_lock)
            {
                if (_pairing || _closed)
                {
                    return Message.Error(ErrorCodes.InvalidToken, "this device is already being paired");
                }

                _pairing = true;
            }

            PairedBy = (from, seenAt);
            string? failed = await complete(pair, cancellationToken).ConfigureAwait(false);
            if (failed is not null)
            {
                lock (_lock)
                {
                    _pairing = false;
                }

                return Message.Error(ErrorCodes.Internal, failed);
            }

            lock (_lock)
            {
                _closed = true;
            }

            return Message.Write(MessageTypes.PairAck);
        }
        finally
        {
            if (pair.IdentitySeed is not null)
            {
                CryptographicOperations.ZeroMemory(pair.IdentitySeed);
            }
        }
    }

    private byte[]? CheckToken(ReadOnlySpan<byte> token)
    {
        lock (_lock)
        {
            if (_closed || !CryptographicOperations.FixedTimeEquals(token, offer.Token.Span))
            {
                return Message.Error(ErrorCodes.InvalidToken, "not this device's current pairing code");
            }
        }

        return offer.IsExpired(clock.GetUtcNow()) ? Message.Error(ErrorCodes.ExpiredToken, "the pairing code expired") : null;
    }
}
