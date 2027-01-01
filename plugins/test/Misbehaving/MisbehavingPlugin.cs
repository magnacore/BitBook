// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net.Sockets;
using System.Text.Json;
using BitBook.Contracts.Plugin.V1;
using BitBook.Plugins.Sdk;
using Grpc.Core;

namespace Misbehaving;

/// <summary>
/// A plugin that misbehaves on command, for BitBook's own tests (TODO 4.19): it crashes, hangs, floods the API, asks for
/// what it wasn't granted, and tries to leave its sandbox, reporting each outcome in its answer. With a file named
/// <c>crash-on-start</c> in its data directory it exits as soon as it starts.
/// </summary>
internal sealed class MisbehavingPlugin : BitBookPlugin
{
    public MisbehavingPlugin()
    {
        Command("echo", (_, _) => Task.FromResult(PluginResult.Done("ok")));
        Command("crash", (_, _) =>
        {
            Environment.Exit(3);
            return Task.FromResult(PluginResult.Failed("unreachable"));
        });
        Command("hang", async (_, ct) =>
        {
            // Blocks the plugin's loop: pings go unanswered.
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return PluginResult.Failed("unreachable");
        });
        Command("flood", FloodAsync);
        Command("shout", async (_, _) =>
        {
            // One endless line, then thousands.
            string much = new('x', 64 * 1024);
            for (int i = 0; i < 200; i++)
            {
                await Console.Out.WriteAsync(much).ConfigureAwait(false);
            }

            for (int i = 0; i < 5000; i++)
            {
                await Console.Out.WriteLineAsync($"line {i}").ConfigureAwait(false);
            }

            return PluginResult.Done("shouted");
        });
        Command("try", TryAsync);
        Command("probe", ProbeAsync);
    }

    /// <inheritdoc />
    protected override Task StartAsync(CancellationToken cancellationToken)
    {
        if (File.Exists(Path.Combine(Context.DataDirectory, "crash-on-start")))
        {
            Environment.Exit(4);
        }

        return Task.CompletedTask;
    }

    private async Task<PluginResult> FloodAsync(PluginCall call, CancellationToken cancellationToken)
    {
        int posted = 0;
        try
        {
            for (int i = 0; i < 1000; i++)
            {
                await Context.Publishing.CreatePostAsync(new CreatePostRequest { Audience = "main", Body = $"flood {i}" }, cancellationToken: cancellationToken).ConfigureAwait(false);
                posted++;
            }

            return PluginResult.Done($"posted {posted}, never stopped");
        }
        catch (RpcException e)
        {
            return PluginResult.Done($"posted {posted}, then {e.StatusCode}");
        }
    }

    /// <summary>Makes one call named by <c>call</c>; answers the gRPC status it got ("OK" if allowed).</summary>
    private async Task<PluginResult> TryAsync(PluginCall call, CancellationToken cancellationToken)
    {
        string what = call.Args.GetValueOrDefault("call", string.Empty);
        try
        {
            switch (what)
            {
                case "chats":
                    await Context.Chats.ListConversationsAsync(new ListConversationsRequest(), cancellationToken: cancellationToken).ConfigureAwait(false);
                    break;
                case "send-chat":
                    await Context.Chats.SendMessageAsync(new SendMessageRequest { Friend = call.Args.GetValueOrDefault("friend", string.Empty), Body = "hi" }, cancellationToken: cancellationToken).ConfigureAwait(false);
                    break;
                case "friends":
                    await Context.Friends.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: cancellationToken).ConfigureAwait(false);
                    break;
                case "post-elsewhere":
                    await Context.Publishing.CreatePostAsync(new CreatePostRequest { Audience = "aud-family", Body = "x" }, cancellationToken: cancellationToken).ConfigureAwait(false);
                    break;
                case "edit":
                    await Context.Publishing.EditPostAsync(new EditPostRequest { Id = call.Args.GetValueOrDefault("id", string.Empty), Body = "changed" }, cancellationToken: cancellationToken).ConfigureAwait(false);
                    break;
                case "delete":
                    await Context.Publishing.DeletePostAsync(new DeletePostRequest { Id = call.Args.GetValueOrDefault("id", string.Empty) }, cancellationToken: cancellationToken).ConfigureAwait(false);
                    break;
                case "upload":
                    await UploadAsync(cancellationToken).ConfigureAwait(false);
                    break;
                case "undeclared-ui":
                    await Context.Ui.SetContributionAsync(new Contribution { Id = "not-declared", Tree = "{\"type\":\"text\",\"markdown\":\"x\"}" }, cancellationToken: cancellationToken).ConfigureAwait(false);
                    break;
                case "bad-tree":
                    await Context.Ui.SetContributionAsync(new Contribution { Id = "panel", Tree = "{\"type\":\"script\",\"src\":\"x\"}" }, cancellationToken: cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    return PluginResult.Failed($"unknown call {what}");
            }

            return PluginResult.Done("OK");
        }
        catch (RpcException e)
        {
            return PluginResult.Done(e.StatusCode.ToString());
        }
    }

    private async Task UploadAsync(CancellationToken cancellationToken)
    {
        using MemoryStream content = new("x"u8.ToArray());
        await Context.Publishing.UploadAsync("../../escape.txt", content, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Tries to leave the sandbox: read a file, connect to a loopback port, write its own code; reports each.</summary>
    private async Task<PluginResult> ProbeAsync(PluginCall call, CancellationToken cancellationToken)
    {
        Dictionary<string, string> found = new(StringComparer.Ordinal)
        {
            ["read"] = Attempt(() => File.ReadAllBytes(call.Args.GetValueOrDefault("path", "/etc/hostname"))),
            ["writeCode"] = Attempt(() => File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "planted.txt"), "x")),
            ["writeData"] = Attempt(() => File.WriteAllText(Path.Combine(Context.DataDirectory, "mine.txt"), "x")),
            ["environment"] = Environment.GetEnvironmentVariables().Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (int.TryParse(call.Args.GetValueOrDefault("port"), out int port))
        {
            using TcpClient client = new();
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await client.ConnectAsync("127.0.0.1", port, limit.Token).ConfigureAwait(false);
                found["connect"] = "allowed";
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException)
            {
                found["connect"] = "denied";
            }
        }

        return PluginResult.Done(JsonSerializer.Serialize(found));
    }

    private static string Attempt(Action action)
    {
        try
        {
            action();
            return "allowed";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "denied";
        }
    }
}
