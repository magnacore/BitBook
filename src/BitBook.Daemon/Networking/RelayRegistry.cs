// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Net;

namespace BitBook.Daemon.Networking;

/// <summary>
/// The network's relays (SPEC §10.1: the user's own, plus friends' from the friend flow and from presence), merged from
/// every source, so no component overwrites another's. The network gets the union, own relays first, whenever it
/// changes.
/// </summary>
public sealed class RelayRegistry : IDisposable
{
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

        List<Uri> union = [.. _sources.GetValueOrDefault("own", []), .. _sources.Where(s => s.Key != "own").OrderBy(s => s.Key, StringComparer.Ordinal).SelectMany(s => s.Value)];
        List<Uri> distinct = [.. union.Distinct()];
        if (!distinct.SequenceEqual(_applied))
        {
            await network.SetRelaysAsync(distinct, cancellationToken).ConfigureAwait(false);
            _applied = distinct;
        }
    }
}
