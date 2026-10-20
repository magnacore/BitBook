// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace BitBook.Net;

/// <summary>
/// Fans network events out to every subscriber (observer pattern). Each subscriber has its own bounded buffer; a
/// subscriber that falls behind loses its oldest events rather than slowing the network down. Anti-entropy
/// (SPEC §9.4) covers anything missed.
/// </summary>
public sealed class EventHub
{
    /// <summary>Events one subscriber may fall behind by.</summary>
    public const int BufferPerSubscriber = 1024;

    private readonly Lock _lock = new();
    private readonly List<Channel<NetworkEvent>> _subscribers = [];

    /// <summary>Delivers an event to every current subscriber.</summary>
    public void Publish(NetworkEvent networkEvent)
    {
        ArgumentNullException.ThrowIfNull(networkEvent);
        lock (_lock)
        {
            foreach (Channel<NetworkEvent> subscriber in _subscribers)
            {
                subscriber.Writer.TryWrite(networkEvent);
            }
        }
    }

    /// <summary>
    /// Events from the moment of this call (not of the first iteration), until cancelled. Iterate the result: a
    /// subscription that's never iterated stays registered.
    /// </summary>
    public IAsyncEnumerable<NetworkEvent> SubscribeAsync(CancellationToken cancellationToken)
    {
        Channel<NetworkEvent> channel = Channel.CreateBounded<NetworkEvent>(new BoundedChannelOptions(BufferPerSubscriber)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        lock (_lock)
        {
            _subscribers.Add(channel);
        }

        return ReadAsync(channel, cancellationToken);
    }

    private async IAsyncEnumerable<NetworkEvent> ReadAsync(Channel<NetworkEvent> channel, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        try
        {
            while (await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (channel.Reader.TryRead(out NetworkEvent? item))
                {
                    yield return item;
                }
            }
        }
        finally
        {
            lock (_lock)
            {
                _subscribers.Remove(channel);
            }
        }
    }
}
