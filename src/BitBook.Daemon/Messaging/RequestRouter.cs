// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Messages;
using BitBook.Net;

namespace BitBook.Daemon.Messaging;

/// <summary>Handles one parsed <c>bitbook/1</c> message: the reply, or <see langword="null"/> to close the stream unanswered.</summary>
/// <param name="from">The authenticated sender.</param>
/// <param name="fromStranger">Whether the sender isn't a peer.</param>
/// <param name="seenAt">Where the sender was seen (<c>ip:port</c> of a direct path, SPEC 1.3 §9.5), or <see langword="null"/>.</param>
/// <param name="message">The message.</param>
/// <param name="cancellationToken">Cancels the handling.</param>
public delegate Task<byte[]?> MessageHandler(EndpointKey from, bool fromStranger, string? seenAt, JsonObject message, CancellationToken cancellationToken);

/// <summary>
/// The one handler of incoming <c>bitbook/1</c> messages (SPEC §9.3): it parses the envelope, applies the stranger rule
/// (strangers may send only the stranger-allowed messages; anything else closes the stream without a word), and
/// dispatches by type to the service that registered it. Unknown types from peers get <c>bad_request</c>.
/// </summary>
public sealed class RequestRouter
{
    private readonly ConcurrentDictionary<string, MessageHandler> _handlers = new(StringComparer.Ordinal);

    /// <summary>Routes <paramref name="type"/> to <paramref name="handler"/> (replacing any earlier one).</summary>
    public void Register(string type, MessageHandler handler)
    {
        ArgumentException.ThrowIfNullOrEmpty(type);
        _handlers[type] = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    /// <summary>Stops routing <paramref name="type"/>.</summary>
    public void Unregister(string type)
    {
        _handlers.TryRemove(type, out _);
    }

    /// <summary>The transport's request handler.</summary>
    public Task<byte[]?> HandleAsync(IncomingRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Message.TryParse(request.Message.Span, out JsonObject? message, out string? type, out string? error))
        {
            return Task.FromResult(request.FromStranger ? null : Message.Error(ErrorCodes.BadRequest, error));
        }

        if (request.FromStranger && !MessageTypes.StrangerAllowed.Contains(type))
        {
            return Task.FromResult<byte[]?>(null);
        }

        return _handlers.TryGetValue(type, out MessageHandler? handler)
            ? handler(request.From, request.FromStranger, request.SeenAt, message, cancellationToken)
            : Task.FromResult(request.FromStranger ? null : Message.Error(ErrorCodes.BadRequest, $"{type} isn't supported"));
    }
}
