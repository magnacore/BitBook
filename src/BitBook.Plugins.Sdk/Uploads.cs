// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Plugin.V1;
using Google.Protobuf;
using Grpc.Core;

namespace BitBook.Plugins.Sdk;

/// <summary>Uploading media (<c>media.write</c>) to attach to a post or message.</summary>
public static class Uploads
{
    /// <summary>How much of a file goes in one message (the host takes at most 4 MiB).</summary>
    private const int ChunkBytes = 1024 * 1024;

    /// <summary>
    /// Uploads <paramref name="content"/> and returns its handle, for <c>media</c> of a post or message. If the host
    /// refuses it (no permission, a limit, the name), the <see cref="RpcException"/> says why.
    /// </summary>
    /// <remarks>
    /// The host may refuse an upload while it's being written. The write then fails as <c>Cancelled</c>, or waits for room
    /// that never comes; only the call's answer has the reason, so that's what this reads.
    /// </remarks>
    /// <param name="publishing">The client, <c>Context.Publishing</c>.</param>
    /// <param name="name">The file's name: letters, digits, '.', '-' and '_', not starting with '.'.</param>
    /// <param name="content">The file, read from where it stands to its end.</param>
    /// <param name="cancellationToken">Cancels the upload.</param>
    public static async Task<string> UploadAsync(this Publishing.PublishingClient publishing, string name, Stream content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(publishing);
        ArgumentNullException.ThrowIfNull(content);
        using AsyncClientStreamingCall<MediaChunk, MediaHandle> upload = publishing.UploadMedia(cancellationToken: cancellationToken);
        try
        {
            byte[] buffer = new byte[ChunkBytes];
            int read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            for (bool first = true; (first || read > 0) && !upload.ResponseAsync.IsCompleted; first = false)
            {
                MediaChunk chunk = new() { Name = first ? name : string.Empty, Data = ByteString.CopyFrom(buffer, 0, read) };
                await (await Task.WhenAny(upload.RequestStream.WriteAsync(chunk, cancellationToken), upload.ResponseAsync).ConfigureAwait(false)).ConfigureAwait(false);
                read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }

            if (!upload.ResponseAsync.IsCompleted)
            {
                await upload.RequestStream.CompleteAsync().ConfigureAwait(false);
            }
        }
        catch (RpcException)
        {
            // The answer below says why.
        }

        return (await upload.ResponseAsync.ConfigureAwait(false)).Handle;
    }
}
