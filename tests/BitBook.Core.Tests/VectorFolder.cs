// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;

namespace BitBook.Core.Tests;

/// <summary>
/// Lays out the vector chains of <c>documents.json</c> as a real BitBook folder owned by user A (SPEC §4.1): every
/// batch, snapshot manifest and head under <c>.manifest/&lt;signer&gt;/</c>, every file an op adds (found by hash among the
/// vectors), and <c>devices.json</c> as the verified copy. Files are copied from the vectors byte for byte. The folder
/// lives under the test output and is deleted on dispose.
/// </summary>
internal sealed class VectorFolder : IDisposable
{
    public VectorFolder()
    {
        JsonElement users = TestVectors.Json("keys.json").GetProperty("users");
        Owner = IdentityKey.Parse(users[0].GetProperty("identity").Str("bech32m"));
        Bob = IdentityKey.Parse(users[1].GetProperty("identity").Str("bech32m"));
        Root = Path.Combine(AppContext.BaseDirectory, "vector-folders", Guid.NewGuid().ToString("N"));
        Layout = new FolderLayout(Root, Owner);

        JsonElement documents = TestVectors.Json("documents.json");
        Dictionary<string, string> byHash = documents.GetProperty("documents").EnumerateArray()
            .Where(d => d.TryGetProperty("blake3", out _))
            .GroupBy(d => d.Str("blake3"))
            .ToDictionary(g => g.Key, g => g.First().Str("file"), StringComparer.Ordinal);
        foreach (JsonElement chain in documents.GetProperty("chains").EnumerateArray())
        {
            FeedName feed = FeedName.TryParse(chain.Str("feed"), out FeedName? parsed) ? parsed : throw new InvalidOperationException();
            string directory = Layout.FeedDirectory(Owner, feed);
            string manifest = Path.Combine(directory, ".manifest", chain.Str("signer"));
            foreach (JsonElement batchFile in chain.GetProperty("batches").EnumerateArray())
            {
                using JsonDocument batch = JsonDocument.Parse(TestVectors.Bytes(batchFile.GetString()!));
                long seq = batch.RootElement.GetProperty("seq").GetInt64();
                Copy(batchFile.GetString()!, Path.Combine(manifest, "batches", $"{seq}.json"));
                if (batch.RootElement.GetProperty("snapshot").ValueKind == JsonValueKind.Object)
                {
                    Copy(byHash[batch.RootElement.GetProperty("snapshot").Str("manifest")], Path.Combine(manifest, "snapshots", $"{seq}.json"));
                }

                foreach (JsonElement op in batch.RootElement.GetProperty("ops").EnumerateArray().Where(o => o.Str("op") == "add"))
                {
                    Copy(byHash[op.Str("hash")], Layout.FileInFeed(Owner, feed, op.Str("path")));
                }
            }

            Copy(chain.Str("head"), Path.Combine(manifest, "head.json"));
        }

        // The latest devices.json is the file on disk (batch 2 replaced batch 1's).
        Copy("files/a-devices-2.json", Layout.FileInFeed(Owner, FeedName.Main, "devices.json"));
    }

    /// <summary>User A, who owns the folder and the vector feeds.</summary>
    public IdentityKey Owner { get; }

    /// <summary>User B, whose comment A copied.</summary>
    public IdentityKey Bob { get; }

    /// <summary>The folder.</summary>
    public string Root { get; }

    /// <summary>Its layout.</summary>
    public FolderLayout Layout { get; }

    /// <summary>A file of a feed.</summary>
    public string PathOf(FeedName feed, string feedPath)
    {
        return Layout.FileInFeed(Owner, feed, feedPath);
    }

    public void Dispose()
    {
        Directory.Delete(Root, recursive: true);
    }

    private static void Copy(string vector, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllBytes(destination, TestVectors.Bytes(vector));
    }
}
