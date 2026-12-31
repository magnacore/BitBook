// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Daemon.Networking;

namespace BitBook.Daemon.Tests;

/// <summary>The port a device asks for again (TODO 5.34).</summary>
public sealed class KeptPortTests : IDisposable
{
    private readonly string _folder = Directory.CreateDirectory(TestHost.NewScratch()).FullName;

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void ThePortIsRememberedAndAnUnknownOneChangesNothing()
    {
        Assert.Equal(0, KeptPort.Read(_folder));
        KeptPort.Write(_folder, 41641);
        Assert.Equal(41641, KeptPort.Read(_folder));
        KeptPort.Write(_folder, 0);
        Assert.Equal(41641, KeptPort.Read(_folder));
        KeptPort.Write(_folder, 50000);
        Assert.Equal(50000, KeptPort.Read(_folder));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a port")]
    [InlineData("-1")]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("99999999999999")]
    public void ADamagedFileMeansAnyPort(string text)
    {
        Directory.CreateDirectory(Path.Combine(_folder, ".local"));
        File.WriteAllText(Path.Combine(_folder, ".local", "port"), text);
        Assert.Equal(0, KeptPort.Read(_folder));
    }
}
