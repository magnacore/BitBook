// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Keys;
using BitBook.Daemon.Sync;

namespace BitBook.Daemon.Tests;

/// <summary>Where own devices were last seen (TODO 5.10a): what a storage device finds its owner with.</summary>
public sealed class OwnSightingsTests : IDisposable
{
    private readonly DaemonOptions _options;

    public OwnSightingsTests()
    {
        string root = Directory.CreateDirectory(TestHost.NewScratch()).FullName;
        _options = new DaemonOptions(root, root, "bitbook-net", Path.Combine(root, "id"), new KdfSettings(2, 65536));
    }

    public void Dispose()
    {
        Directory.Delete(_options.Folder, recursive: true);
    }

    [Fact]
    public void TheLatestAddressComesFirstAndSurvivesARestart()
    {
        EndpointKey laptop = Endpoint(1);
        OwnSightings sightings = new(_options);
        Assert.Empty(sightings.Of(laptop));
        Assert.True(sightings.Note(laptop, "192.0.2.1:4000"));
        Assert.True(sightings.Note(laptop, "[2001:db8::1]:4000"));
        Assert.False(sightings.Note(laptop, "[2001:db8::1]:4000"));
        Assert.False(sightings.Note(laptop, "192.0.2.1:4000")); // known, and the latest again
        Assert.Equal(["192.0.2.1:4000", "[2001:db8::1]:4000"], sightings.Of(laptop));
        Assert.Empty(sightings.Of(Endpoint(2)));
        Assert.Equal(["192.0.2.1:4000", "[2001:db8::1]:4000"], new OwnSightings(_options).Of(laptop));
    }

    [Fact]
    public void OnlyTheLastFewAreKept()
    {
        OwnSightings sightings = new(_options);
        for (int port = 1; port <= 20; port++)
        {
            Assert.True(sightings.Note(Endpoint(1), $"192.0.2.1:{port}"));
        }

        Assert.Equal(Enumerable.Range(0, OwnSightings.MaxPerDevice).Select(i => $"192.0.2.1:{20 - i}"), sightings.Of(Endpoint(1)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("somewhere")]
    [InlineData("192.0.2.1:0")]
    public void ARelayedOrOddAddressIsNoNews(string? address)
    {
        OwnSightings sightings = new(_options);
        Assert.False(sightings.Note(Endpoint(1), address));
        Assert.Empty(sightings.Of(Endpoint(1)));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"bbe1nonsense":["192.0.2.1:1"]}""")]
    [InlineData("""{"x":null}""")]
    public void ADamagedFileIsLearnedAgain(string text)
    {
        string path = Path.Combine(_options.Folder, ".local", "sightings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        OwnSightings sightings = new(_options);
        Assert.Empty(sightings.Of(Endpoint(1)));
        Assert.True(sightings.Note(Endpoint(1), "192.0.2.1:4000"));
        Assert.Equal(["192.0.2.1:4000"], new OwnSightings(_options).Of(Endpoint(1)));
    }

    private static EndpointKey Endpoint(byte seed)
    {
        using Ed25519KeyPair key = Ed25519KeyPair.FromSeed([.. Enumerable.Repeat(seed, 32)]);
        return new EndpointKey(key.PublicKey);
    }
}
