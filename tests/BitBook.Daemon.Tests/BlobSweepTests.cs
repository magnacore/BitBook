// SPDX-License-Identifier: GPL-3.0-or-later
using System.Threading.Channels;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Daemon.Sync;
using BitBook.Net;
using BitBook.Net.InMemory;
using Microsoft.Extensions.Logging.Abstractions;

namespace BitBook.Daemon.Tests;

/// <summary>
/// When the blob store is swept (TODO 5.42). What a sweep lets go of is shown on real feeds in
/// <c>BitBook.Integration.Tests.SpaceTests</c>.
/// </summary>
public sealed class BlobSweepTests : IAsyncLifetime
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    private readonly string _root = TestHost.NewScratch();
    private readonly Ed25519KeyPair _identity = Ed25519KeyPair.Generate();
    private readonly InMemoryTransport _store;

    public BlobSweepTests()
    {
        Directory.CreateDirectory(_root);
        _store = new InMemoryNetwork().CreateTransport(_root, Path.Combine(_root, "staging"));
    }

    public async ValueTask InitializeAsync() => await _store.StartAsync(NetworkOptions.LoopbackOnly, TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _identity.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task TheFirstSweepComesTenMinutesAfterTheStartTheSecondAnHourLaterAndOnlyThatOneLetsGo()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        IdentityKey owner = new(_identity.PublicKey);
        HashValue kept = await AddAsync(Path.Combine(new FolderLayout(_root, owner).FeedDirectory(owner, FeedName.Main), "note.md"), ct);
        HashValue leftover = await AddAsync(Path.Combine(_root, "leftover.md"), ct);
        StepClock clock = new();
        await using BlobSweep sweep = new(new DaemonOptions(_root, _root, "bitbook-net", Path.Combine(_root, "id"), new KdfSettings(2, 65536)), clock, NullLogger<BlobSweep>.Instance);

        sweep.Start(_store, owner, Interval);
        Assert.Equal(TimeSpan.FromMinutes(10), await clock.NextWaitAsync(ct));
        Assert.True(_store.Holds(leftover));

        clock.Pass();
        Assert.Equal(TimeSpan.FromHours(1), await clock.NextWaitAsync(ct));
        Assert.True(_store.Holds(leftover));

        clock.Pass();
        Assert.Equal(Interval, await clock.NextWaitAsync(ct));
        Assert.Equal((false, true), (_store.Holds(leftover), _store.Holds(kept)));

        clock.Pass();
        Assert.Equal(Interval, await clock.NextWaitAsync(ct));
        await sweep.StopAsync();
        Assert.True(_store.Holds(kept));
    }

    private async Task<HashValue> AddAsync(string path, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, Path.GetFileName(path), ct);
        return (await _store.AddFileAsync(path, null, ct)).Hash;
    }

    /// <summary>A clock whose waits end when the test says so.</summary>
    private sealed class StepClock : TimeProvider
    {
        private readonly Channel<TimeSpan> _waits = Channel.CreateUnbounded<TimeSpan>();
        private Action? _end;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _end = () => callback(state);
            _waits.Writer.TryWrite(dueTime);
            return new Nothing();
        }

        public Task<TimeSpan> NextWaitAsync(CancellationToken ct) => _waits.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), ct);

        public void Pass() => _end!();

        private sealed class Nothing : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
