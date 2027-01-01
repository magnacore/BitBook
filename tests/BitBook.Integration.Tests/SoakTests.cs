// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Globalization;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.Records;
using BitBook.Daemon.Encryption;
using BitBook.Daemon.Tests;
using BitBook.Net.Sidecar;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// The Stage 3 soak (TODO 3.8): real daemons with real sidecars on loopback move one large attachment through churn and
/// kills, and every copy must end byte for byte the author's. Opt-in, because it writes about nine times the file to
/// disk: it runs only with <c>BITBOOK_SOAK_MB</c> set (<c>./build.sh soak</c>, 4096 for the exit criterion).
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
[Collection(RealNetworkGroup.Name)]
public sealed class SoakTests : IAsyncLifetime
{
    private readonly World _world = new(realNetwork: true) { KeepPorts = true };

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task ALargeFileReachesEveryFriendFromSeveralProvidersThroughChurnAndKills()
    {
        // Alice posts the file. Bob and Carol fetch it from her; Carol's daemon stops partway and starts again. Then Alice
        // goes offline and Dave, who was offline, fetches it from Bob and Carol at once (mesh, SPEC §11.3; the parts spread
        // over both). His sidecar is killed partway, and Bob leaves and comes back during the rest. Last, Alice comes back
        // and posts a raw file; Dave's daemon stops partway through it and starts again, and continues where it stopped.
        int mb = 0;
        Assert.SkipUnless(
            int.TryParse(Environment.GetEnvironmentVariable("BITBOOK_SOAK_MB"), NumberStyles.None, CultureInfo.InvariantCulture, out mb) && mb >= 300,
            "The soak runs with BITBOOK_SOAK_MB set to at least 300 (./build.sh soak).");
        CancellationToken ct = TestContext.Current.CancellationToken;
        long size = mb * 1024L * 1024;
        TimeSpan within = TimeSpan.FromSeconds(Math.Max(180, mb / 4)); // at least 4 MiB/s per stage
        Stopwatch elapsed = Stopwatch.StartNew();
        string? report = Environment.GetEnvironmentVariable("BITBOOK_SOAK_REPORT");
        void Note(string line)
        {
            // The test's output shows only when it fails; BITBOOK_SOAK_REPORT keeps the timings of a passing run too.
            TestContext.Current.TestOutputHelper?.WriteLine(line);
            if (!string.IsNullOrEmpty(report))
            {
                File.AppendAllText(report, line + "\n");
            }
        }

        (RunningDaemon alice, Status aliceStatus) = await PersonAsync("alice", "\nmax_attachment_mb = 2048", $"\nmax_attachment_mb = {mb + 64}", ct);
        (RunningDaemon bob, Status bobStatus) = await PersonAsync("bob", "\nauto_download_mb = 50\n", $"\nauto_download_mb = {mb + 64}\n", ct);
        (RunningDaemon carol, Status carolStatus) = await PersonAsync("carol", "\nauto_download_mb = 50\n", $"\nauto_download_mb = {mb + 64}\n", ct);
        (RunningDaemon dave, Status daveStatus) = await PersonAsync("dave", "\nauto_download_mb = 50\n", $"\nauto_download_mb = {mb + 64}\n", ct);
        await World.MakeFriendsAsync(alice, bob, bobStatus, ct);
        await World.MakeFriendsAsync(alice, carol, carolStatus, ct);
        await World.MakeFriendsAsync(alice, dave, daveStatus, ct);
        await World.MakeFriendsAsync(bob, carol, carolStatus, ct);
        await World.MakeFriendsAsync(bob, dave, daveStatus, ct);
        await World.MakeFriendsAsync(carol, dave, daveStatus, ct);

        // Restarted sidecars listen on new ports, and here no DHT or relay tells anyone: friends find each other again through
        // the presence documents in their feeds, served by mutual friends. So everyone first holds everyone's feed.
        await SettledAsync([(alice, aliceStatus), (bob, bobStatus), (carol, carolStatus), (dave, daveStatus)], ct);
        await dave.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        Note($"{elapsed.Elapsed:mm\\:ss} {mb} MiB soak: four friends, Dave offline");

        string source = Path.Combine(_world.Root, "big.bin");
        await WriteFileAsync(source, mb, ct);
        await using TransferWatch bobWatch = new(bob, "/big.bin");
        TransferWatch carolWatch = new(carol, "/big.bin");
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "A big one", AttachmentFiles = { source } }, cancellationToken: ct);
        Attachment attachment = await AttachmentAsync(alice, aliceStatus, post.Id, ct);
        Assert.Equal((BlobKind.HashSeq, size), (attachment.Blob, attachment.Size));
        Note($"{elapsed.Elapsed:mm\\:ss} posted {mb} MiB as {size / Limits.PartSizeBytes} parts");

        // Carol leaves at 40% and comes back: she continues from what her store held.
        await carolWatch.WaitAsync(t => t.State == TransferState.Active && (long)t.BytesDone >= size * 4 / 10, within, 0, ct);
        long carolHeld = carolWatch.MaxActive;
        await carolWatch.DisposeAsync();
        await _world.StopAsync(carol);
        carol = await _world.StartAgainAsync("carol");
        await using TransferWatch carolAgain = new(carol, "/big.bin");
        Note($"{elapsed.Elapsed:mm\\:ss} Carol stopped at {carolHeld / (1024 * 1024)} MiB and started again");

        await HasFileAsync(bob, bobStatus, aliceStatus, attachment, within, ct);
        await HasFileAsync(carol, carolStatus, aliceStatus, attachment, within, ct);
        Note($"{elapsed.Elapsed:mm\\:ss} Bob and Carol hold it");
        Assert.Contains(bobWatch.Seen, t => t.Provider == aliceStatus.Endpoint && t.Connection == ConnectionKind.Direct);
        Assert.Equal(TransferState.Done, carolAgain.Seen[^1].State);

        // Alice goes offline; Dave comes online and fetches from Bob and Carol. His sidecar is killed at 40%.
        await _world.StopAsync(alice);
        await using TransferWatch daveWatch = new(dave, "/big.bin");
        await dave.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct);
        await daveWatch.WaitAsync(t => t.State == TransferState.Active && (long)t.BytesDone >= size * 4 / 10, within, 0, ct);
        long daveHeld = daveWatch.MaxActive;
        int killedAt = daveWatch.Seen.Count;
        ((SidecarTransport)dave.Core.Network!).CurrentInstance!.Kill();
        Note($"{elapsed.Elapsed:mm\\:ss} Dave's sidecar killed at {daveHeld / (1024 * 1024)} MiB");

        // Once his download runs again, Bob leaves for a while and comes back.
        await daveWatch.WaitAsync(t => t.State == TransferState.Active && t.Provider.Length > 0, within, killedAt + 1, ct);
        await Task.Delay(TimeSpan.FromSeconds(3), ct);
        await _world.StopAsync(bob);
        await Task.Delay(TimeSpan.FromSeconds(5), ct);
        bob = await _world.StartAgainAsync("bob");
        Note($"{elapsed.Elapsed:mm\\:ss} Bob left and came back");

        await HasFileAsync(dave, daveStatus, aliceStatus, attachment, within * 2, ct);
        HashSet<string> providers = [.. daveWatch.Seen.Where(t => t.State == TransferState.Active).Select(t => t.Provider)];
        Note($"{elapsed.Elapsed:mm\\:ss} Dave holds it; providers {string.Join(", ", providers.Where(p => p.Length > 0).Select(p => Name(p, bobStatus, carolStatus, aliceStatus)))}");
        Assert.Contains(bobStatus.Endpoint, providers);
        Assert.Contains(carolStatus.Endpoint, providers);
        Assert.Contains(daveWatch.Seen, t => t.State == TransferState.Failed);
        Assert.Equal(TransferState.Done, daveWatch.Seen[^1].State);

        // A raw blob reports exactly how much is held, so its resume shows: after a stop and a start, the first report starts
        // near where the last one before the stop was, not at 0 (V5b). A hash sequence's parts run 32 at a time and each
        // reports with what it held, so its reports can't tell (V5 proves its resume at the store level). After a SIGKILL
        // the store keeps what it had written but may not know a partial blob's progress (V5c), so the kill above only has
        // to end byte for byte right.
        alice = await _world.StartAgainAsync("alice");
        const int RawMb = 200;
        string raw = Path.Combine(_world.Root, "raw.bin");
        await WriteFileAsync(raw, RawMb, ct);
        TransferWatch rawWatch = new(dave, "/raw.bin");
        CreatePostResponse rawPost = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "A raw one", AttachmentFiles = { raw } }, cancellationToken: ct);
        Attachment rawAttachment = await AttachmentAsync(alice, aliceStatus, rawPost.Id, ct);
        Assert.Equal(BlobKind.Raw, rawAttachment.Blob);
        await rawWatch.WaitAsync(t => t.State == TransferState.Active && (long)t.BytesDone >= RawMb * 1024L * 1024 * 4 / 10, within, 0, ct);
        long rawHeld = rawWatch.MaxActive;
        await rawWatch.DisposeAsync();
        await _world.StopAsync(dave);
        dave = await _world.StartAgainAsync("dave");
        await using TransferWatch rawAgain = new(dave, "/raw.bin");
        await HasFileAsync(dave, daveStatus, aliceStatus, rawAttachment, within, ct);
        TransferProgress resumed = rawAgain.Seen.First(t => t.State == TransferState.Active && t.Provider.Length > 0);
        Note($"{elapsed.Elapsed:mm\\:ss} raw {RawMb} MiB: Dave stopped at {rawHeld / (1024 * 1024)} MiB, resumed at {resumed.BytesDone / (1024 * 1024)} MiB");
        Assert.True((long)resumed.BytesDone >= rawHeld / 2, $"resumed at {resumed.BytesDone} after holding {rawHeld}");
    }

    /// <summary>Waits until each person holds every other's <c>main</c>, their presence included.</summary>
    private static Task SettledAsync(IReadOnlyList<(RunningDaemon Daemon, Status Status)> people, CancellationToken ct)
    {
        return World.EventuallyAsync(() => Task.FromResult(people.All(reader => people.Where(other => other.Status.Identity != reader.Status.Identity).All(other =>
            File.Exists(new FolderLayout(reader.Daemon.Options.Folder, IdentityKey.Parse(reader.Status.Identity))
                .FileInFeed(IdentityKey.Parse(other.Status.Identity), FeedName.Main, $"presence/{other.Status.Endpoint}.json"))))), ct, TimeSpan.FromSeconds(90));
    }

    private static string Name(string endpoint, Status bob, Status carol, Status alice)
    {
        return endpoint == bob.Endpoint ? "Bob" : endpoint == carol.Endpoint ? "Carol" : endpoint == alice.Endpoint ? "Alice" : endpoint;
    }

    /// <summary>
    /// A film over 256 MiB, whose encrypted copy is a hash sequence too (SPEC §6.8, §12.4), reaches a friend through the
    /// owner's storage device: after that device restarted, and with the owner offline (TODO 5.32).
    /// </summary>
    [Fact]
    public async Task ALargeFileReachesAFriendThroughAStorageDevice()
    {
        const int Mb = 300;
        Assert.SkipUnless(
            int.TryParse(Environment.GetEnvironmentVariable("BITBOOK_SOAK_MB"), NumberStyles.None, CultureInfo.InvariantCulture, out int mb) && mb >= Mb,
            "The soak runs with BITBOOK_SOAK_MB set to at least 300 (./build.sh soak).");
        CancellationToken ct = TestContext.Current.CancellationToken;
        TimeSpan within = TimeSpan.FromSeconds(180);
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        (RunningDaemon storage, _) = await _world.PairAsync(alice, "alice-store", "Home storage", role: Contracts.Daemon.V1.DeviceRole.Storage);
        EndpointKey storageEndpoint = EndpointKey.Parse(storage.Core.GetStatus().Endpoint);
        long epoch = World.MainEpoch(alice, aliceStatus);
        FolderLayout bobs = new(bob.Options.Folder, IdentityKey.Parse(bobStatus.Identity));

        // Bob can read through it once he knows it: from Alice's device list, and where it is from its presence in her main.
        await World.EventuallyAsync(
            () => Task.FromResult(File.Exists(bobs.FileInFeed(a, FeedName.Main, EpochKeys.PathOf(epoch))) && File.Exists(bobs.FileInFeed(a, FeedName.Main, $"presence/{storageEndpoint}.json"))
                && FeedLoader.TryLoadDevices(bobs, a, out DeviceList? devices, out _) && devices.FindByEndpoint(storageEndpoint) is not null),
            ct,
            within);
        await _world.StopAsync(bob);

        string film = Path.Combine(_world.Root, "film.bin");
        await WriteFileAsync(film, Mb, ct);
        CreatePostResponse posted = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "The whole film.", AttachmentFiles = { film } }, cancellationToken: ct);
        string copies = Path.Combine(new FolderLayout(storage.Options.Folder, a).FeedDirectory(a, Mirrors.MirrorOf(FeedName.Main, epoch)), "c");
        StorageNode node = storage.App.Services.GetRequiredService<StorageNode>();
        await World.EventuallyAsync(
            async () =>
            {
                await node.FetchNowAsync(ct);
                return StorageNodeTests.StorageHolds(alice, aliceStatus, storage, posted.Id) && Directory.EnumerateFiles(copies).Any(f => new FileInfo(f).Length > Limits.RawBlobMaxBytes);
            },
            ct,
            within);
        await _world.StopAsync(alice);
        await _world.StopAsync(storage);

        // Only the storage device comes back, and Bob: he reads the post, then asks for the film.
        await _world.StartAgainAsync("alice-store");
        RunningDaemon back = await _world.StartAgainAsync("bob");
        string path = string.Empty;
        await World.EventuallyAsync(
            async () =>
            {
                await back.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
                path = (await back.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Where(p => p.Id == posted.Id).SelectMany(p => p.AttachmentList).Select(x => x.Path).FirstOrDefault() ?? string.Empty;
                return path.Length > 0;
            },
            ct,
            within);
        await back.Client.FetchMediaAsync(new FetchMediaRequest { FeedOwner = a.ToString(), Feed = "main", Path = path }, cancellationToken: ct);
        string received = bobs.FileInFeed(a, FeedName.Main, path);
        await World.EventuallyAsync(() => Task.FromResult(File.Exists(received)), ct, within);
        Assert.Equal(await Hashing.Blake3FileAsync(film, ct), await Hashing.Blake3FileAsync(received, ct));
    }

    private async Task<(RunningDaemon Daemon, Status Status)> PersonAsync(string who, string setting, string value, CancellationToken ct)
    {
        (RunningDaemon daemon, Status status) = await _world.PersonAsync(who, CultureInfo.InvariantCulture.TextInfo.ToTitleCase(who));
        string settings = Path.Combine(daemon.Options.Folder, "bitbook.toml");
        string text = await File.ReadAllTextAsync(settings, ct);
        Assert.Contains(setting, text, StringComparison.Ordinal);
        await File.WriteAllTextAsync(settings, text.Replace(setting, value, StringComparison.Ordinal), ct);
        return (await _world.RestartAsync(daemon, who), status);
    }

    /// <summary>A file of <paramref name="mb"/> MiB whose every MiB differs, so every part is its own blob.</summary>
    private static async Task WriteFileAsync(string path, int mb, CancellationToken ct)
    {
        await using FileStream file = new(path, FileMode.CreateNew);
        byte[] block = new byte[1024 * 1024];
        for (int i = 0; i < mb; i++)
        {
            Array.Fill(block, (byte)((i * 31) + 7));
            BitConverter.TryWriteBytes(block, i);
            await file.WriteAsync(block, ct);
        }
    }

    private static async Task<Attachment> AttachmentAsync(RunningDaemon author, Status status, string postId, CancellationToken ct)
    {
        IdentityKey identity = IdentityKey.Parse(status.Identity);
        FolderLayout layout = new(author.Options.Folder, identity);
        Assert.True(FeedLoader.TryLoadDevices(layout, identity, out DeviceList? devices, out _));
        LoadedFeed main = await FeedLoader.LoadAsync(layout, identity, FeedName.Main, devices, null, ct);
        return Assert.Single(main.Records.Posts.Single(p => p.Record.Id.ToString() == postId).Attachments);
    }

    private static async Task HasFileAsync(RunningDaemon reader, Status readerStatus, Status authorStatus, Attachment attachment, TimeSpan within, CancellationToken ct)
    {
        string copy = new FolderLayout(reader.Options.Folder, IdentityKey.Parse(readerStatus.Identity)).FileInFeed(IdentityKey.Parse(authorStatus.Identity), FeedName.Main, attachment.Path);
        await World.EventuallyAsync(() => Task.FromResult(File.Exists(copy) && new FileInfo(copy).Length == attachment.Size), ct, within);
        Assert.Equal(attachment.FileHash, await Hashing.Blake3FileAsync(copy, ct));
    }

    /// <summary>A daemon's <c>transfer</c> events for one file (by its path's ending), collected in the background.</summary>
    private sealed class TransferWatch : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly List<TransferProgress> _seen = [];
        private readonly Task _reading;

        public TransferWatch(RunningDaemon daemon, string suffix)
        {
            AsyncServerStreamingCall<DaemonEvent> events = daemon.Client.WatchEvents(new WatchEventsRequest(), cancellationToken: _stop.Token);
            _reading = Task.Run(async () =>
            {
                try
                {
                    while (await events.ResponseStream.MoveNext(_stop.Token))
                    {
                        if (events.ResponseStream.Current.Transfer is TransferProgress transfer && transfer.Path.EndsWith(suffix, StringComparison.Ordinal))
                        {
                            lock (_seen)
                            {
                                _seen.Add(transfer);
                            }
                        }
                    }
                }
                catch (Exception e) when (e is OperationCanceledException or RpcException)
                {
                    // Stopped watching, or the daemon stopped.
                }
                finally
                {
                    events.Dispose();
                }
            }, CancellationToken.None);
        }

        public IReadOnlyList<TransferProgress> Seen
        {
            get
            {
                lock (_seen)
                {
                    return [.. _seen];
                }
            }
        }

        /// <summary>The most an active report said was held.</summary>
        public long MaxActive => Seen.Where(t => t.State == TransferState.Active).Select(t => (long)t.BytesDone).DefaultIfEmpty(0).Max();

        public Task WaitAsync(Func<TransferProgress, bool> condition, TimeSpan within, int skip, CancellationToken ct)
        {
            return World.EventuallyAsync(() => Task.FromResult(Seen.Skip(skip).Any(condition)), ct, within);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _reading;
            _stop.Dispose();
        }
    }
}
