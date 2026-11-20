// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using BitBook.Contracts.Plugin.V1;
using BitBook.Plugins.Sdk;

namespace Reminders;

/// <summary>One reminder: for the user (a notification) or for a friend (a chat message).</summary>
/// <param name="Id">Its id.</param>
/// <param name="Due">When it's due.</param>
/// <param name="Text">What to remind of.</param>
/// <param name="Friend">The friend who asked, or null for the user.</param>
internal sealed record Reminder(string Id, DateTimeOffset Due, string Text, string? Friend);

/// <summary>
/// A reminder bot (TODO 4.18), showing events, chats, a panel, a command and private data together:
/// <list type="bullet">
/// <item>the panel adds reminders for the user, shown as notifications when due;</item>
/// <item>a friend who writes <c>!remind 10m call Anna</c> in a chat gets the reminder back as a message when due
/// (<c>!help</c> explains);</item>
/// <item>reminders survive restarts in the plugin's data directory.</item>
/// </list>
/// </summary>
internal sealed partial class RemindersPlugin : BitBookPlugin
{
    private static readonly string[] Whens = ["in 10 minutes", "in 1 hour", "tomorrow"];
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly TimeProvider _clock;
    private readonly TimeSpan _interval;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _handled = new(StringComparer.Ordinal);
    private List<Reminder> _reminders = [];
    private Task _ticking = Task.CompletedTask;

    /// <summary>Creates it; tests pass their own clock and check interval.</summary>
    public RemindersPlugin(TimeProvider? clock = null, TimeSpan? interval = null)
    {
        _clock = clock ?? TimeProvider.System;
        _interval = interval ?? TimeSpan.FromSeconds(5);
        Command("add", AddAsync);
        Command("cancel", CancelAsync);
        Command("list", (_, _) => Task.FromResult(PluginResult.Done(Summary())));
        On("chat.received", OnChatAsync);
    }

    private string StorePath => Path.Combine(Context.DataDirectory, "reminders.json");

    /// <inheritdoc />
    protected override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (File.Exists(StorePath))
        {
            try
            {
                _reminders = JsonSerializer.Deserialize<List<Reminder>>(await File.ReadAllTextAsync(StorePath, cancellationToken).ConfigureAwait(false), Json) ?? [];
            }
            catch (JsonException)
            {
                // A damaged file: start empty rather than not at all.
                _reminders = [];
            }
        }

        await ShowAsync(cancellationToken).ConfigureAwait(false);
        _ticking = Task.Run(() => TickAsync(Stopping), CancellationToken.None);
    }

    /// <inheritdoc />
    protected override Task StopAsync(CancellationToken cancellationToken) => _ticking;

    /// <summary>Reads <c>!remind 10m text</c> (m, h or d); null if it isn't one.</summary>
    internal static (TimeSpan After, string Text)? ParseRemind(string body)
    {
        Match match = RemindCommand().Match(body.Trim());
        if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int amount) || amount is < 1 or > 1000)
        {
            return null;
        }

        TimeSpan after = match.Groups[2].Value switch
        {
            "m" => TimeSpan.FromMinutes(amount),
            "h" => TimeSpan.FromHours(amount),
            _ => TimeSpan.FromDays(amount),
        };
        return after > TimeSpan.FromDays(366) ? null : (after, match.Groups[3].Value.Trim());
    }

    private async Task<PluginResult> AddAsync(PluginCall call, CancellationToken cancellationToken)
    {
        string text = call.Fields.GetValueOrDefault("what", string.Empty).Trim();
        if (text.Length is 0 or > 200)
        {
            return PluginResult.Failed("Write what to remind you of (up to 200 characters).");
        }

        DateTimeOffset now = _clock.GetUtcNow();
        DateTimeOffset due = call.Fields.GetValueOrDefault("when", Whens[0]) switch
        {
            "in 1 hour" => now.AddHours(1),
            "tomorrow" => now.AddDays(1),
            _ => now.AddMinutes(10),
        };
        await AddAsync(new Reminder(Guid.NewGuid().ToString("N"), due, text, null), cancellationToken).ConfigureAwait(false);
        return PluginResult.Done($"I'll remind you {call.Fields.GetValueOrDefault("when", Whens[0])}.");
    }

    private async Task<PluginResult> CancelAsync(PluginCall call, CancellationToken cancellationToken)
    {
        string id = call.Args.GetValueOrDefault("id", string.Empty);
        int removed;
        lock (_gate)
        {
            removed = _reminders.RemoveAll(r => r.Id == id);
        }

        await SaveAndShowAsync(cancellationToken).ConfigureAwait(false);
        return removed > 0 ? PluginResult.Done("Reminder cancelled.") : PluginResult.Failed("That reminder is gone.");
    }

    private async Task OnChatAsync(Event happened, CancellationToken cancellationToken)
    {
        string friend = happened.Identity;
        ListMessagesReply reply = await Context.Chats.ListMessagesAsync(new ListMessagesRequest { Friend = friend, Limit = 10 }, cancellationToken: cancellationToken).ConfigureAwait(false);

        // Newest first: answer what arrived since the last message handled (only the newest, the first time).
        List<ChatMessage> fresh = [];
        string? last;
        lock (_gate)
        {
            last = _handled.GetValueOrDefault(friend);
        }

        foreach (ChatMessage message in reply.Messages)
        {
            if (message.Id == last || (last is null && fresh.Count == 1))
            {
                break;
            }

            fresh.Add(message);
        }

        if (reply.Messages.Count > 0)
        {
            lock (_gate)
            {
                _handled[friend] = reply.Messages[0].Id;
            }
        }

        foreach (ChatMessage message in Enumerable.Reverse(fresh).Where(m => m.Author == friend))
        {
            string body = message.Body.Trim();
            if (body.Equals("!help", StringComparison.OrdinalIgnoreCase))
            {
                await SendAsync(friend, "Write \"!remind 10m call Anna\" (m, h or d) and I'll send it back to you when the time comes.", cancellationToken).ConfigureAwait(false);
            }
            else if (body.StartsWith("!remind", StringComparison.OrdinalIgnoreCase))
            {
                if (ParseRemind(body) is { } remind && remind.Text.Length is > 0 and <= 500)
                {
                    await AddAsync(new Reminder(Guid.NewGuid().ToString("N"), _clock.GetUtcNow() + remind.After, remind.Text, friend), cancellationToken).ConfigureAwait(false);
                    await SendAsync(friend, $"OK, I'll remind you in {Describe(remind.After)}.", cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await SendAsync(friend, "I didn't get that. Try \"!remind 10m call Anna\".", cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(_interval, _clock, cancellationToken).ConfigureAwait(false);
                List<Reminder> due;
                lock (_gate)
                {
                    DateTimeOffset now = _clock.GetUtcNow();
                    due = [.. _reminders.Where(r => r.Due <= now)];
                }

                foreach (Reminder reminder in due)
                {
                    try
                    {
                        if (reminder.Friend is { } friend)
                        {
                            await SendAsync(friend, $"⏰ Reminder: {reminder.Text}", cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            await Context.Notifications.NotifyAsync(new NotifyRequest { Title = "Reminder", Body = reminder.Text }, cancellationToken: cancellationToken).ConfigureAwait(false);
                        }

                        lock (_gate)
                        {
                            _reminders.Remove(reminder);
                        }
                    }
                    catch (Grpc.Core.RpcException e) when (e.StatusCode is not (Grpc.Core.StatusCode.Cancelled or Grpc.Core.StatusCode.Unavailable))
                    {
                        // Refused (a limit, an unfriended friend): try again at the next tick, unless it's a day late.
                        if (_clock.GetUtcNow() - reminder.Due > TimeSpan.FromDays(1))
                        {
                            lock (_gate)
                            {
                                _reminders.Remove(reminder);
                            }
                        }
                    }
                }

                if (due.Count > 0)
                {
                    await SaveAndShowAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException || (e is Grpc.Core.RpcException r && r.StatusCode is Grpc.Core.StatusCode.Cancelled or Grpc.Core.StatusCode.Unavailable))
        {
            // Stopping.
        }
    }

    private async Task AddAsync(Reminder reminder, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_reminders.Count >= 200)
            {
                _reminders.RemoveAt(0);
            }

            _reminders.Add(reminder);
        }

        await SaveAndShowAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task<SendMessageReply> SendAsync(string friend, string body, CancellationToken cancellationToken) =>
        Context.Chats.SendMessageAsync(new SendMessageRequest { Friend = friend, Body = body }, cancellationToken: cancellationToken).ResponseAsync;

    private async Task SaveAndShowAsync(CancellationToken cancellationToken)
    {
        // A command and the timer may save at once: one save at a time, each a whole file put in place by a move, so a
        // crash never leaves a half-written list. A failed save is reported and retried with the next change.
        lock (_gate)
        {
            try
            {
                string temporary = StorePath + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(_reminders, Json));
                File.Move(temporary, StorePath, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Couldn't save the reminders: {e.Message}");
            }
        }

        await ShowAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task ShowAsync(CancellationToken cancellationToken)
    {
        List<Reminder> mine;
        lock (_gate)
        {
            mine = [.. _reminders.Where(r => r.Friend is null).OrderBy(r => r.Due).Take(50)];
        }

        List<UiElement> children =
        [
            UiKit.TextField("what", "Remind me to…"),
            UiKit.Dropdown("when", "When", Whens, Whens[0]),
            UiKit.Button("Remind me", "add"),
        ];
        children.Add(mine.Count == 0
            ? UiKit.Text("No reminders.")
            : UiKit.List([.. mine.Select(r => new UiItem(r.Text, $"Due {r.Due.ToLocalTime():g}", "alarm", "cancel", new Dictionary<string, string> { ["id"] = r.Id }))]));
        children.Add(UiKit.Text("Friends can ask too: \"!remind 10m call Anna\" in a chat with you."));
        return Context.ShowAsync("reminders", UiKit.Panel("Reminders", [.. children]), cancellationToken);
    }

    private string Summary()
    {
        lock (_gate)
        {
            int mine = _reminders.Count(r => r.Friend is null);
            return mine == 0 ? "You have no reminders." : $"You have {mine} reminder{(mine == 1 ? string.Empty : "s")}; the next is {_reminders.Where(r => r.Friend is null).Min(r => r.Due).ToLocalTime():g}.";
        }
    }

    private static string Describe(TimeSpan after) => after.TotalDays >= 1
        ? $"{after.TotalDays:0} day{(after.TotalDays >= 2 ? "s" : string.Empty)}"
        : after.TotalHours >= 1 ? $"{after.TotalHours:0} hour{(after.TotalHours >= 2 ? "s" : string.Empty)}" : $"{after.TotalMinutes:0} minute{(after.TotalMinutes >= 2 ? "s" : string.Empty)}";

    [GeneratedRegex(@"^!remind\s+(\d{1,4})([mhd])\s+(.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex RemindCommand();
}
