// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Text.Json;
using BitBook.Contracts.Plugin.V1;
using BitBook.Plugins.Sdk;

namespace UiExample;

/// <summary>The settings page's choices.</summary>
/// <param name="Speed">The reading speed's label.</param>
/// <param name="Notify">Whether a word count also shows as a notification.</param>
internal sealed record StatsSettings(string Speed, bool Notify);

/// <summary>
/// Every kind of UI contribution in one plugin (TODO 4.18): a panel (cards, text, chips, a list, progress, a button),
/// a post action (it receives the post and reads it with <c>posts.read:main</c>), a settings page (a switch, a dropdown,
/// a button) and a command for the command palette.
/// </summary>
internal sealed class StatsPlugin : BitBookPlugin
{
    private static readonly string[] Speeds = ["slow (150 words a minute)", "average (200 words a minute)", "fast (300 words a minute)"];
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private StatsSettings _settings = new(Speeds[1], false);
    private int _window = 50;

    public StatsPlugin()
    {
        Command("refresh", async (_, ct) =>
        {
            await RefreshAsync(ct).ConfigureAwait(false);
            return PluginResult.Done("Stats refreshed.");
        });
        Command("window", async (call, ct) =>
        {
            _window = call.Args.GetValueOrDefault("posts") == "200" ? 200 : 50;
            await RefreshAsync(ct).ConfigureAwait(false);
            return PluginResult.Done();
        });
        Command("count", CountAsync);
        Command("save", SaveAsync);
    }

    private string SettingsPath => Path.Combine(Context.DataDirectory, "settings.json");

    /// <summary>Words in a text: runs of letters or digits.</summary>
    internal static int Words(string text)
    {
        int words = 0;
        bool inWord = false;
        foreach (char c in text)
        {
            bool letter = char.IsLetterOrDigit(c);
            if (letter && !inWord)
            {
                words++;
            }

            inWord = letter;
        }

        return words;
    }

    /// <summary>Minutes to read <paramref name="words"/> at <paramref name="speed"/> (at least one).</summary>
    internal static int Minutes(int words, string speed)
    {
        int perMinute = speed.StartsWith("slow", StringComparison.Ordinal) ? 150 : speed.StartsWith("fast", StringComparison.Ordinal) ? 300 : 200;
        return Math.Max(1, (int)Math.Ceiling(words / (double)perMinute));
    }

    /// <inheritdoc />
    protected override async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                _settings = JsonSerializer.Deserialize<StatsSettings>(await File.ReadAllTextAsync(SettingsPath, cancellationToken).ConfigureAwait(false), Json) ?? _settings;
            }
        }
        catch (JsonException)
        {
            // Damaged: the defaults.
        }

        await ShowSettingsAsync(cancellationToken).ConfigureAwait(false);
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<PluginResult> CountAsync(PluginCall call, CancellationToken cancellationToken)
    {
        if (call.PostAuthor is null || call.PostId is null)
        {
            return PluginResult.Failed("Choose Count words on a post.");
        }

        Post post;
        try
        {
            post = await Context.Timeline.GetPostAsync(new GetPostRequest { Author = call.PostAuthor, Id = call.PostId }, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Grpc.Core.RpcException e) when (e.StatusCode == Grpc.Core.StatusCode.NotFound)
        {
            // Posts outside Friends (another audience) look the same as missing ones: this plugin may read only those.
            return PluginResult.Failed("Writing stats can count only posts shared with Friends.");
        }

        int words = Words(post.Body);
        string message = $"{words} word{(words == 1 ? string.Empty : "s")}, about {Minutes(words, _settings.Speed)} min to read.";
        if (_settings.Notify)
        {
            await Context.Notifications.NotifyAsync(new NotifyRequest { Title = "Word count", Body = message }, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        return PluginResult.Done(message);
    }

    private async Task<PluginResult> SaveAsync(PluginCall call, CancellationToken cancellationToken)
    {
        string speed = call.Fields.GetValueOrDefault("speed", _settings.Speed);
        _settings = new StatsSettings(Speeds.Contains(speed) ? speed : Speeds[1], call.Fields.GetValueOrDefault("notify") == "true");
        await File.WriteAllTextAsync(SettingsPath, JsonSerializer.Serialize(_settings, Json), cancellationToken).ConfigureAwait(false);
        await ShowSettingsAsync(cancellationToken).ConfigureAwait(false);
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        return PluginResult.Done("Settings saved.");
    }

    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        await Context.ShowAsync("stats", UiKit.Panel("Writing stats", UiKit.Progress("Counting…")), cancellationToken).ConfigureAwait(false);
        ListPostsReply reply;
        try
        {
            reply = await Context.Timeline.ListPostsAsync(new ListPostsRequest { Audience = "main", Limit = (uint)_window }, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Grpc.Core.RpcException e) when (e.StatusCode == Grpc.Core.StatusCode.PermissionDenied)
        {
            await Context.ShowAsync("stats", UiKit.Panel("Writing stats", UiKit.Text("Writing stats needs to read posts shared with Friends: allow it in its permissions.")), cancellationToken).ConfigureAwait(false);
            return;
        }

        List<(Post Post, int Words)> counted = [.. reply.Posts.Select(p => (p, Words(p.Body)))];
        int total = counted.Sum(c => c.Words);
        string average = counted.Count == 0 ? "0" : (total / (double)counted.Count).ToString("0", CultureInfo.InvariantCulture);
        UiElement[] longest = counted.Count == 0
            ? [UiKit.Text("No posts to Friends yet.")]
            : [UiKit.List([.. counted.OrderByDescending(c => c.Words).Take(5).Select(c => new UiItem(
                Preview(c.Post.Body),
                $"{(c.Post.AuthorName.Length > 0 ? c.Post.AuthorName : "Someone")} · {c.Words} words · {Minutes(c.Words, _settings.Speed)} min",
                "article"))])];
        await Context.ShowAsync(
            "stats",
            UiKit.Panel(
                "Writing stats",
                [
                    UiKit.Card(
                        UiKit.Text($"**{counted.Count}** posts shared with Friends, **{average}** words on average."),
                        UiKit.Progress($"{Minutes(total, _settings.Speed)} min to read them all at a {_settings.Speed.Split(' ')[0]} pace", Math.Min(1.0, total / 10000.0))),
                    UiKit.Chip("Last 50", _window == 50, "window", new Dictionary<string, string> { ["posts"] = "50" }),
                    UiKit.Chip("Last 200", _window == 200, "window", new Dictionary<string, string> { ["posts"] = "200" }),
                    UiKit.Text("Longest posts"),
                    .. longest,
                    UiKit.Button("Refresh", "refresh", "tonal"),
                ]),
            cancellationToken).ConfigureAwait(false);
    }

    private Task ShowSettingsAsync(CancellationToken cancellationToken)
    {
        return Context.ShowAsync(
            "settings",
            UiKit.SettingsPage(
                ("Reading",
                [
                    UiKit.Dropdown("speed", "Reading speed", Speeds, _settings.Speed),
                    UiKit.Switch("notify", "Also show word counts as a notification", _settings.Notify),
                    UiKit.Button("Save", "save"),
                ])),
            cancellationToken);
    }

    private static string Preview(string body)
    {
        string line = body.ReplaceLineEndings(" ").Trim();
        return line.Length <= 60 ? (line.Length == 0 ? "(no text)" : line) : line[..57] + "…";
    }
}
