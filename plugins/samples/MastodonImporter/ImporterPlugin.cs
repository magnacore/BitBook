// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BitBook.Contracts.Plugin.V1;
using BitBook.Plugins.Sdk;
using Google.Protobuf;
using Grpc.Core;

namespace MastodonImporter;

/// <summary>
/// Imports a Mastodon archive (TODO 4.18): the user unpacks it into the plugin's <c>import</c> folder (the only folder
/// it can see), then runs Import. Each public or followers-only post becomes a post to Friends, with its photos and
/// videos and a line saying when it was first posted; each is imported once, even across runs. BitBook allows a plugin
/// 60 posts an hour, so a large archive takes several runs.
/// </summary>
internal sealed partial class ImporterPlugin : BitBookPlugin
{
    /// <summary>The largest post body BitBook takes is 64 KiB; the footer needs some of it.</summary>
    private const int MaxTextBytes = 60 * 1024;

    private const int ChunkBytes = 1024 * 1024;

    private string _status = "Nothing imported yet.";

    public ImporterPlugin()
    {
        Command("import", ImportAsync);
    }

    private string Archive => Path.Combine(Context.DataDirectory, "import");

    /// <inheritdoc />
    protected override async Task StartAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Archive);
        await ShowAsync(includeMedia: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PluginResult> ImportAsync(PluginCall call, CancellationToken cancellationToken)
    {
        bool includeMedia = !call.Fields.TryGetValue("media", out string? media) || media != "false";
        IReadOnlyList<ArchivedPost> posts = MastodonArchive.Read(Archive);
        if (posts.Count == 0)
        {
            return PluginResult.Failed("No archive found: unpack your Mastodon archive into this plugin's import folder first.");
        }

        ImportedLog imported = new(Path.Combine(Context.DataDirectory, "imported.txt"));
        List<ArchivedPost> waiting = [.. posts.Where(p => !imported.Contains(p.Id))];
        int done = 0;
        DateTimeOffset shown = DateTimeOffset.MinValue;
        try
        {
            foreach (ArchivedPost post in waiting)
            {
                CreatePostRequest request = new() { Audience = "main", Body = Body(post) };
                if (includeMedia)
                {
                    foreach (string file in post.Media.Take(32))
                    {
                        request.Media.Add(await UploadAsync(file, cancellationToken).ConfigureAwait(false));
                    }
                }

                await Context.Publishing.CreatePostAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);
                imported.Add(post.Id);
                done++;
                if (DateTimeOffset.UtcNow - shown > TimeSpan.FromSeconds(1))
                {
                    _status = $"Importing: {done} of {waiting.Count}…";
                    await ShowAsync(includeMedia, cancellationToken).ConfigureAwait(false);
                    shown = DateTimeOffset.UtcNow;
                }
            }
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.ResourceExhausted)
        {
            _status = $"Imported {done}; {waiting.Count - done} wait. {e.Status.Detail} Run Import again later.";
            await ShowAsync(includeMedia, cancellationToken).ConfigureAwait(false);
            return PluginResult.Done(_status);
        }

        int skipped = posts.Count - waiting.Count;
        _status = skipped > 0 ? $"Imported {done} posts ({skipped} were imported before)." : $"Imported {done} posts.";
        await ShowAsync(includeMedia, cancellationToken).ConfigureAwait(false);
        return PluginResult.Done(_status);
    }

    /// <summary>The post's text, cut to fit, and when it was first posted.</summary>
    internal static string Body(ArchivedPost post)
    {
        string text = post.Text;
        if (Encoding.UTF8.GetByteCount(text) > MaxTextBytes)
        {
            text = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text), 0, MaxTextBytes).TrimEnd('�') + "…";
        }

        string footer = $"*First posted on Mastodon on {post.Published.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.*";
        return text.Length == 0 ? footer : $"{text}\n\n{footer}";
    }

    private async Task<string> UploadAsync(string file, CancellationToken cancellationToken)
    {
        using AsyncClientStreamingCall<MediaChunk, MediaHandle> upload = Context.Publishing.UploadMedia(cancellationToken: cancellationToken);
        await using FileStream stream = File.OpenRead(file);
        byte[] buffer = new byte[ChunkBytes];
        string name = SafeName(Path.GetFileName(file));
        bool first = true;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0 || first)
        {
            await upload.RequestStream.WriteAsync(new MediaChunk { Name = first ? name : string.Empty, Data = ByteString.CopyFrom(buffer, 0, read) }, cancellationToken).ConfigureAwait(false);
            first = false;
        }

        await upload.RequestStream.CompleteAsync().ConfigureAwait(false);
        return (await upload.ResponseAsync.ConfigureAwait(false)).Handle;
    }

    /// <summary>A file name BitBook takes: letters, digits, '.', '-' and '_'.</summary>
    internal static string SafeName(string name)
    {
        string safe = Unsafe().Replace(name, "_").TrimStart('.');
        return safe.Length == 0 ? "file" : safe[..Math.Min(safe.Length, 100)];
    }

    private Task ShowAsync(bool includeMedia, CancellationToken cancellationToken)
    {
        return Context.ShowAsync(
            "importer",
            UiKit.SettingsPage(
                ("Your archive",
                [
                    UiKit.Text(
                        "Request your archive in Mastodon (Preferences → Import and export → Request your archive), unpack it, and put "
                        + "`outbox.json` and `media_attachments/` into this plugin's import folder: "
                        + "`.local/plugins-data/org.bitbook.samples.mastodon-import/import` in your BitBook folder."),
                    UiKit.Text("Public and followers-only posts become posts to **Friends**. Direct messages and boosts aren't imported."),
                ]),
                ("Import",
                [
                    UiKit.Switch("media", "Include photos and videos", includeMedia),
                    UiKit.Button("Import now", "import"),
                    UiKit.Text(_status),
                ])),
            cancellationToken);
    }

    [GeneratedRegex("[^A-Za-z0-9._-]", RegexOptions.CultureInvariant)]
    private static partial Regex Unsafe();
}
