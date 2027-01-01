// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;

namespace BitBook.Daemon.Sync;

/// <summary>One gate for each key (a feed's owner): what goes through the same gate goes one at a time. Thread-safe.</summary>
/// <typeparam name="TKey">What the gates are for.</typeparam>
internal sealed class Gates<TKey> : IDisposable
    where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, SemaphoreSlim> _gates = new();

    /// <summary>Waits for the gate of <paramref name="key"/>. Disposing what's returned opens it for the next.</summary>
    /// <exception cref="OperationCanceledException">Cancelled, even if the gate is free.</exception>
    public async Task<IDisposable> EnterAsync(TKey key, CancellationToken cancellationToken)
    {
        SemaphoreSlim gate = _gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Passage(gate);
    }

    /// <summary>Waits until everyone is through. Whoever still wants in must have been cancelled before.</summary>
    public async Task EmptyAsync()
    {
        foreach (SemaphoreSlim gate in _gates.Values)
        {
            await gate.WaitAsync().ConfigureAwait(false);
            gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (SemaphoreSlim gate in _gates.Values)
        {
            gate.Dispose();
        }
    }

    private sealed class Passage(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}
