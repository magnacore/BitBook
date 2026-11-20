// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Plugin.V1;
using BitBook.Plugins.Sdk;

namespace MyPlugin;

/// <summary>
/// The smallest complete plugin: a panel with a text field and a button, and a command that posts to Friends. Start
/// from here; docs/design/plugin-api.md §9 explains the SDK, and BitBook.Plugins.Testing runs it in tests.
/// </summary>
internal sealed class HelloPlugin : BitBookPlugin
{
    public HelloPlugin()
    {
        // The button's action and the [[commands]] entry both run "greet".
        Command("greet", async (call, ct) =>
        {
            string name = call.Fields.GetValueOrDefault("name", string.Empty).Trim();
            string body = name.Length > 0 ? $"Hello, {name}!" : "Hello from my plugin!";
            await Context.Publishing.CreatePostAsync(new CreatePostRequest { Audience = "main", Body = body }, cancellationToken: ct);
            return PluginResult.Done("Posted.");
        });
    }

    /// <inheritdoc />
    protected override Task StartAsync(CancellationToken cancellationToken) =>
        Context.ShowAsync(
            "hello",
            UiKit.Panel(
                "My plugin",
                UiKit.Text("Write a name, and post a greeting to your friends."),
                UiKit.TextField("name", "Name"),
                UiKit.Button("Post a greeting", "greet")),
            cancellationToken);
}
