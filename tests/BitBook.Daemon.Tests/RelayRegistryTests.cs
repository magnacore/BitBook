// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Daemon.Networking;
using BitBook.Net.InMemory;

namespace BitBook.Daemon.Tests;

/// <summary>Whose relays this device uses (SPEC §10.1): its user's, and a few of each friend's (TODO 5.43).</summary>
public sealed class RelayRegistryTests
{
    [Fact]
    public async Task OneFriendsRelaysNeverCrowdOutTheOthers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        InMemoryNetwork network = new();
        await using InMemoryTransport transport = network.CreateTransport(AppContext.BaseDirectory, AppContext.BaseDirectory);
        using RelayRegistry relays = new();
        Uri own = new("https://relay.example.org");
        await relays.AttachAsync(transport, [own], ct);
        await relays.SetAsync("friends", [new Uri("https://anna.example"), new Uri("https://euw1-1.relay.iroh.network")], ct);
        await relays.SetAsync("presence:bb1mallory", [.. Enumerable.Range(0, 500).Select(i => new Uri($"https://victim.example/{i}"))], ct);
        await relays.SetAsync("presence:bb1zoe", [new Uri("https://zoe.example"), new Uri("https://use1-1.relay.n0.iroh.link")], ct);
        Assert.Equal([own, new("https://anna.example"), .. Enumerable.Range(0, RelayRegistry.PerFriend).Select(i => new Uri($"https://victim.example/{i}")), new("https://zoe.example")], transport.Relays);
    }
}
