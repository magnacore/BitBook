// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Messages;
using BitBook.Net;

namespace BitBook.Daemon.Networking;

/// <summary>
/// The network's relays (SPEC §10.1: the user's own, plus friends' from the friend flow and from presence), merged from
/// every source, so no component overwrites another's. The network gets the union, own relays first, whenever it
/// changes. iroh measures the way to every relay it's given, so friends can't name them without end: each counts with a
/// few, and never with one of n0's (<see cref="AddressRules.IsN0"/>).
/// </summary>
public sealed class RelayRegistry : IDisposable
{
    /// <summary>The most relays one friend's devices add.</summary>
    public const int PerFriend = 4;

    /// <summary>The most relays all friends add.</summary>
    public const int FromFriends = 64;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, IReadOnlyList<Uri>> _sources = new(StringComparer.Ordinal);
    private INetworkTransport? _network;
    private IReadOnlyList<Uri> _applied = [];

    /// <summary>Starts applying to <paramref name="network"/>, with the user's own relays.</summary>
    public async Task AttachAsync(INetworkTransport network, IReadOnlyList<Uri> own, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(own);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _network = network;
            _sources.Clear();
            _sources["own"] = own;
            _applied = [];
            await ApplyAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops applying (the network is going away).</summary>
    public void Detach()
    {
        _network = null;
    }

    /// <summary>Replaces one source's relays (for example <c>friends</c>, or <c>presence:&lt;identity&gt;</c>).</summary>
    public async Task SetAsync(string source, IReadOnlyList<Uri> relays, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentNullException.ThrowIfNull(relays);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _sources[source] = relays;
            await ApplyAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _gate.Dispose();
    }

    private async Task ApplyAsync(CancellationToken cancellationToken)
    {
        if (_network is not INetworkTransport network)
        {
            return;
        }

        // "friends" holds one of each friend, so the first place goes to each friend's own word.
        IEnumerable<Uri> friends = _sources.Where(s => s.Key != "own").OrderBy(s => s.Key, StringComparer.Ordinal)
            .SelectMany(s => s.Value.Where(r => !AddressRules.IsN0(r)).Distinct().Take(s.Key == "friends" ? FromFriends : PerFriend));
        List<Uri> union = [.. _sources.GetValueOrDefault("own", []), .. friends.Distinct().Take(FromFriends)];
        List<Uri> distinct = [.. union.Distinct()];
        if (!distinct.SequenceEqual(_applied))
        {
            await network.SetRelaysAsync(distinct, cancellationToken).ConfigureAwait(false);
            _applied = distinct;
        }
    }
}
