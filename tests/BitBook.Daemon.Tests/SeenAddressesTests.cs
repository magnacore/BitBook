// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Daemon.Sync;

namespace BitBook.Daemon.Tests;

/// <summary>Where friends see this device (SPEC 1.3 §9.5): the latest report per device, the four newest, for an hour.</summary>
public sealed class SeenAddressesTests
{
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero));

    [Fact]
    public void ReportsAreAdvertisedNewestFirstOnlyWhenTheyChange()
    {
        SeenAddresses seen = new(_clock);
        EndpointKey bob = Endpoint();
        EndpointKey carol = Endpoint();

        Assert.Equal(["203.0.113.7:41641"], seen.Report(bob, "203.0.113.7:41641"));
        _clock.Now += TimeSpan.FromMinutes(1);
        Assert.Null(seen.Report(carol, "203.0.113.7:41641")); // the same address: nothing changes
        _clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(["203.0.113.9:5000", "203.0.113.7:41641"], seen.Report(bob, "203.0.113.9:5000"));
        Assert.Equal(["203.0.113.9:5000", "203.0.113.7:41641"], seen.Advertised);
    }

    [Fact]
    public void AtMostFourAreAdvertisedAndReportsExpireAfterAnHour()
    {
        SeenAddresses seen = new(_clock);
        for (int i = 1; i <= 6; i++)
        {
            _clock.Now += TimeSpan.FromMinutes(1);
            seen.Report(Endpoint(), $"203.0.113.{i}:4000");
        }

        Assert.Equal(["203.0.113.6:4000", "203.0.113.5:4000", "203.0.113.4:4000", "203.0.113.3:4000"], seen.Advertised);

        // An hour after the last report, nothing counts any more: a friend's word ages.
        _clock.Now += SeenAddresses.Lifetime;
        Assert.Empty(seen.Expire()!);
        Assert.Null(seen.Expire());
    }

    private static EndpointKey Endpoint()
    {
        using Ed25519KeyPair key = Ed25519KeyPair.Generate();
        return new EndpointKey(new Key32(key.PublicKey.ToArray()));
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
