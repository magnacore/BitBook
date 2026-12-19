// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Encodings;

namespace BitBook.Daemon.Sync;

/// <summary>
/// Where friends' devices see this device (SPEC 1.3 §9.5, TODO 5.15): the <c>seen</c> each <c>HEADS</c> answer carries.
/// Behind a home router that's the public address, which the device can't learn by itself without a relay; advertised
/// among its own addresses (<see cref="Net.INetworkTransport.SetExternalAddressesAsync"/>), it reaches friends in presence
/// documents and invites, never anyone else. Each device's latest report counts; the <see cref="MaxAdvertised"/> most
/// recent addresses reported within <see cref="Lifetime"/> are advertised. Thread-safe.
/// </summary>
/// <param name="clock">The clock.</param>
public sealed class SeenAddresses(TimeProvider clock)
{
    /// <summary>The most seen addresses advertised (SPEC 1.3 §9.5).</summary>
    public const int MaxAdvertised = 4;

    private readonly Lock _gate = new();
    private readonly Dictionary<EndpointKey, (string Address, DateTimeOffset At)> _reports = [];
    private IReadOnlyList<string> _advertised = [];

    /// <summary>How long a report counts (SPEC 1.3 §9.5: an hour).</summary>
    public static TimeSpan Lifetime { get; } = TimeSpan.FromHours(1);

    /// <summary>The addresses advertised now.</summary>
    public IReadOnlyList<string> Advertised
    {
        get
        {
            lock (_gate)
            {
                return _advertised;
            }
        }
    }

    /// <summary>
    /// Takes <paramref name="reporter"/>'s report that it sees this device at <paramref name="address"/>. Returns the
    /// addresses to advertise when they changed, otherwise <see langword="null"/>.
    /// </summary>
    public IReadOnlyList<string>? Report(EndpointKey reporter, string address)
    {
        ArgumentException.ThrowIfNullOrEmpty(address);
        lock (_gate)
        {
            _reports[reporter] = (address, clock.GetUtcNow());
            return Recompute();
        }
    }

    /// <summary>Drops reports older than <see cref="Lifetime"/>: the addresses to advertise when they changed, otherwise <see langword="null"/>.</summary>
    public IReadOnlyList<string>? Expire()
    {
        lock (_gate)
        {
            return Recompute();
        }
    }

    /// <summary>Forgets every report (the network stopped: a new one advertises nothing it hasn't heard).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _reports.Clear();
            _advertised = [];
        }
    }

    private List<string>? Recompute()
    {
        DateTimeOffset now = clock.GetUtcNow();
        foreach (EndpointKey stale in _reports.Where(r => now - r.Value.At >= Lifetime).Select(r => r.Key).ToList())
        {
            _reports.Remove(stale);
        }

        List<string> wanted = [.. _reports.Values.OrderByDescending(r => r.At).Select(r => r.Address).Distinct(StringComparer.Ordinal).Take(MaxAdvertised)];
        if (wanted.SequenceEqual(_advertised, StringComparer.Ordinal))
        {
            return null;
        }

        _advertised = wanted;
        return wanted;
    }
}
