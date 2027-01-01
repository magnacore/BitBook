// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Crypto;

namespace BitBook.Daemon.Tests;

/// <summary>
/// The daemon API's version (TODO 4.1c): every change to <c>daemon.proto</c>'s RPCs, messages, fields or enums raises
/// <see cref="DaemonCore.ApiVersion"/>, so a client can tell from <c>GetStatus.api_version</c> what the daemon speaks.
/// The shape is the compiled descriptor, which has no comments: documentation changes don't count.
/// </summary>
public sealed class ApiVersionTests
{
    /// <summary>Each version's shape (the BLAKE3 hash of its compiled descriptor). Add a line with every new version.</summary>
    private static readonly Dictionary<uint, string> Shapes = new()
    {
        [2] = "85e77d41f06d293781d222ff82463f0b8ec35b93690cf71c06ff8597ca5eaa23",
        [3] = "5cd8dd947eff2dbb2e0492558487c76bdc46c6750e2d8baf81a2c56d109cfc10",
        [4] = "2dda372ba488c757fe722618efe32a30c0628a72827f9a549f825f92c870813a",
        [5] = "1afa290e1bdca59cc9ca8de22e2f5c2290e56127b60bcc4ba085d9830a3db060",
        [6] = "1fb2d37b0eef590fcf06e583d64b618114c4f58ed8c63d217f6cf38b47e8575f",
        [7] = "d2dc75d93e2c8e04de8e743951ab2eacbf424b2bff3c05b27fc23694c856f1c1",
        [8] = "312dc5c33c2ab86feb66f6949232488d3366b3c85e8858e21044a65ff5f43773",
        [9] = "5b0deeb0d6ecd120aa88ee1e31c454e4235210aeec41cf50c76481c9f578879a",
    };

    [Fact]
    public void TheApiShapeMatchesItsVersion()
    {
        string shape = Hashing.Blake3(DaemonReflection.Descriptor.SerializedData.Span).ToHex();
        Assert.True(Shapes.TryGetValue(DaemonCore.ApiVersion, out string? recorded), $"api_version {DaemonCore.ApiVersion} has no recorded shape: record {shape}.");
        Assert.True(shape == recorded, $"daemon.proto's shape changed: raise DaemonCore.ApiVersion, note the change in daemon.proto's VERSIONS, and record {shape} for it here.");
    }
}
