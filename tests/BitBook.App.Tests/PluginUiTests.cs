// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Controls;
using Avalonia.VisualTree;
using BitBook.App.ViewModels;
using BitBook.Contracts.Daemon.V1;
using BitBook.Desktop;
using Grpc.Core;

namespace BitBook.App.Tests;

/// <summary>
/// Plugins in the GUI (TODO 4.16, 4.17): contributions drawn from their declarative trees at every width, actions sent
/// with their fields, the consent dialog, the permissions view, post actions, "via" and plugin notifications.
/// </summary>
public sealed class PluginUiTests
{
    private const string Reminders = "org.bitbook.samples.reminders";

    /// <summary>A panel with every kind of node.</summary>
    internal const string EveryNode = """
        {"type":"panel","title":"Reminders","children":[
          {"type":"card","children":[{"type":"text","markdown":"You have **2** reminders."},{"type":"progress","label":"Syncing","value":0.4}]},
          {"type":"text-field","id":"what","label":"Remind me to…","value":""},
          {"type":"dropdown","id":"when","label":"When","options":["in 10 minutes","in 1 hour"],"value":"in 10 minutes"},
          {"type":"switch","id":"loud","label":"With a sound","value":true},
          {"type":"button","label":"Remind me","style":"filled","action":{"command":"add","args":{"kind":"mine"}}},
          {"type":"chip","label":"Today","selected":true,"action":{"command":"filter","args":{"day":"today"}}},
          {"type":"list","items":[{"title":"Water the plants","subtitle":"Due 18:00","action":{"command":"cancel","args":{"id":"r1"}}},{"title":"No action"}]},
          {"type":"progress","label":"Waiting"}
        ]}
        """;

    /// <summary>A settings page.</summary>
    internal const string SettingsTree = """
        {"type":"settings-page","sections":[{"title":"Reading","children":[
          {"type":"dropdown","id":"speed","label":"Reading speed","options":["slow","average","fast"],"value":"average"},
          {"type":"switch","id":"notify","label":"Notify me","value":false},
          {"type":"button","label":"Save","action":{"command":"save"}}]}]}
        """;

    [Fact]
    public async Task AContributionSendsItsActionWithTheFieldValues()
    {
        TestRig rig = Rig();
        ShellViewModel shell = Shell(rig);
        ContributionViewModel panel = new(rig.Services, new InlineUiThread(), shell, Panel());
        PluginPanelNode root = Assert.IsType<PluginPanelNode>(panel.Root);
        Assert.Equal("Reminders", root.Title);
        Assert.Equal(["what", "when", "loud"], root.Fields().Select(f => f.Id));
        Assert.Equal("You have 2 reminders.", Assert.IsType<PluginTextNode>(Assert.IsType<PluginCardNode>(root.Children[0]).Children[0]).Text);

        Assert.IsType<PluginTextFieldNode>(root.Children[1]).Value = "call Bob";
        Assert.IsType<PluginDropdownNode>(root.Children[2]).Value = "in 1 hour";
        await Assert.IsType<PluginButtonNode>(root.Children[4]).Activate.ExecuteAsync(null);

        InvokePluginRequest sent = Assert.Single(rig.Daemon.RequestsTo<InvokePluginRequest>("InvokePlugin"));
        Assert.Equal((Reminders, "add"), (sent.PluginId, sent.Command));
        Assert.Equal("mine", sent.Args["kind"]);
        Assert.Equal("call Bob", sent.Fields["what"]);
        Assert.Equal("in 1 hour", sent.Fields["when"]);
        Assert.Equal("true", sent.Fields["loud"]);
        Assert.Equal("I'll remind you in 1 hour.", shell.Snackbar);

        // A list row with an action sends it; one without can't be pressed.
        PluginListNode list = Assert.IsType<PluginListNode>(root.Children[6]);
        Assert.False(list.Rows[1].IsActionable);
        await list.Rows[0].Activate.ExecuteAsync(null);
        Assert.Equal("r1", rig.Daemon.RequestsTo<InvokePluginRequest>("InvokePlugin")[1].Args["id"]);
    }

    [Fact]
    public async Task WhatTheUserTypedSurvivesTheTreeUpdatingUnlessThePluginChangedIt()
    {
        TestRig rig = Rig();
        string tree = EveryNode;
        rig.Daemon.On<ListContributionsRequest>("ListContributions", _ => new ContributionList { Contributions = { Panel(tree) } });
        ContributionViewModel panel = new(rig.Services, new InlineUiThread(), Shell(rig), Panel(tree));
        Assert.IsType<PluginTextFieldNode>(((PluginPanelNode)panel.Root!).Children[1]).Value = "half-typed";

        tree = EveryNode.Replace("You have **2**", "You have **3**", StringComparison.Ordinal);
        panel.OnEvent(new DaemonEvent { Plugin = new PluginChange { Id = Reminders } });
        PluginPanelNode updated = (PluginPanelNode)panel.Root!;
        Assert.Contains("3", ((PluginTextNode)((PluginCardNode)updated.Children[0]).Children[0]).Text, StringComparison.Ordinal);
        Assert.Equal("half-typed", ((PluginTextFieldNode)updated.Children[1]).Value);

        // The plugin cleared the field itself (after adding the reminder): its value wins.
        tree = EveryNode.Replace("\"value\":\"\"", "\"value\":\"cleared\"", StringComparison.Ordinal);
        await panel.LoadAsync(CancellationToken.None);
        Assert.Equal("cleared", ((PluginTextFieldNode)((PluginPanelNode)panel.Root!).Children[1]).Value);

        // Events of other plugins don't reload it.
        int loads = rig.Daemon.RequestsTo<ListContributionsRequest>("ListContributions").Count;
        panel.OnEvent(new DaemonEvent { Plugin = new PluginChange { Id = "org.example.other" } });
        Assert.Equal(loads, rig.Daemon.RequestsTo<ListContributionsRequest>("ListContributions").Count);
    }

    [Fact]
    public async Task ARefusedActionOrABadTreeShowsWhy()
    {
        TestRig rig = Rig();
        rig.Daemon.On<InvokePluginRequest>("InvokePlugin", _ => new InvokePluginReply { Ok = false, Message = "Write what to remind you of." });
        ContributionViewModel panel = new(rig.Services, new InlineUiThread(), Shell(rig), Panel());
        await ((PluginButtonNode)((PluginPanelNode)panel.Root!).Children[4]).Activate.ExecuteAsync(null);
        Assert.Equal("Write what to remind you of.", panel.Error);

        ContributionViewModel bad = new(rig.Services, new InlineUiThread(), Shell(rig), Panel("{\"type\":\"script\"}"));
        Assert.Null(bad.Root);
        Assert.StartsWith("Reminders sent a screen BitBook can't show", bad.Error, StringComparison.Ordinal);
        ContributionViewModel waiting = new(rig.Services, new InlineUiThread(), Shell(rig), Panel(string.Empty));
        Assert.True(waiting.IsWaiting);
    }

    [Fact]
    public async Task TheConsentDialogGrantsOnlyWhatIsTickedAndAsksMoreWhenUnsigned()
    {
        TestRig rig = Rig();
        ShellViewModel shell = Shell(rig);
        ConsentViewModel consent = new(rig.Services, new InlineUiThread(), shell, "/downloads/reminders.bbplugin");
        await consent.LoadAsync(CancellationToken.None);
        Assert.Equal("Reminders 1.0.0", consent.Heading);
        Assert.Equal("Unsigned", consent.SignatureText);
        Assert.True(consent.NeedsConfirmation);
        Assert.False(consent.CanInstall);
        Assert.All(consent.Permissions, p => Assert.True(p.Granted));

        consent.Permissions.Single(p => p.Scope == "chats.write").Granted = false;
        await consent.InstallCommand.ExecuteAsync(null);
        Assert.Empty(rig.Daemon.RequestsTo<InstallPluginRequest>("InstallPlugin"));

        consent.Confirmed = true;
        Assert.True(consent.CanInstall);
        await consent.InstallCommand.ExecuteAsync(null);
        InstallPluginRequest install = Assert.Single(rig.Daemon.RequestsTo<InstallPluginRequest>("InstallPlugin"));
        Assert.Equal(("/downloads/reminders.bbplugin", "blake3:abc", true), (install.Path, install.PackageHash, install.Confirmed));
        Assert.Equal(["chats.read", "notifications"], install.Grants);
        Assert.Equal("Reminders installed", shell.Snackbar);
        Assert.IsType<PluginDetailViewModel>(shell.Detail);
    }

    [Fact]
    public async Task AnUpdateKeepsWhatTheUserChoseAndAnotherAuthorsIsNotTakenForOne()
    {
        TestRig rig = Rig();
        PluginPreview update = Preview(signature: "signed", sandboxed: true);
        update.InstalledVersion = "0.9.0";
        update.InstalledAuthor = "bb1anna";
        update.Permissions.Single(p => p.Scope == "chats.read").Granted = true;
        rig.Daemon.On<PreviewPluginRequest>("PreviewPlugin", _ => update);
        ConsentViewModel same = new(rig.Services, new InlineUiThread(), Shell(rig), "/x.bbplugin");
        await same.LoadAsync(CancellationToken.None);
        Assert.False(same.NeedsConfirmation);

        // What it newly asks for, and what was refused before (notifications), waits for the user's tick.
        Assert.Equal(["chats.read"], same.Permissions.Where(p => p.Granted).Select(p => p.Scope));

        update.AuthorChanged = true;
        ConsentViewModel other = new(rig.Services, new InlineUiThread(), Shell(rig), "/x.bbplugin");
        await other.LoadAsync(CancellationToken.None);
        Assert.True(other.NeedsConfirmation);
        Assert.False(other.CanInstall);
        Assert.StartsWith("The version you have is signed by bb1anna.", other.WarningText, StringComparison.Ordinal);
        Assert.DoesNotContain(other.Permissions, p => p.Granted);

        update.InstalledAuthor = string.Empty;
        update.Sandboxed = false;
        ConsentViewModel unsigned = new(rig.Services, new InlineUiThread(), Shell(rig), "/x.bbplugin");
        await unsigned.LoadAsync(CancellationToken.None);
        Assert.StartsWith("The version you have isn't signed", unsigned.WarningText, StringComparison.Ordinal);
        Assert.Contains(update.Confinement, unsigned.WarningText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnInvalidSignatureCanNotBeInstalled()
    {
        TestRig rig = Rig();
        rig.Daemon.On<PreviewPluginRequest>("PreviewPlugin", _ => Preview(signature: "invalid", sandboxed: true));
        ConsentViewModel consent = new(rig.Services, new InlineUiThread(), Shell(rig), "/x.bbplugin");
        await consent.LoadAsync(CancellationToken.None);
        consent.Confirmed = true;
        Assert.True(consent.IsInvalid);
        Assert.False(consent.CanInstall);
        Assert.StartsWith("Its signature doesn't verify", consent.SignatureText, StringComparison.Ordinal);

        rig.Daemon.On<PreviewPluginRequest>("PreviewPlugin", _ => Preview(signature: "signed", sandboxed: true));
        ConsentViewModel signed = new(rig.Services, new InlineUiThread(), Shell(rig), "/x.bbplugin");
        await signed.LoadAsync(CancellationToken.None);
        Assert.False(signed.NeedsConfirmation);
        Assert.True(signed.CanInstall);
        Assert.Equal("Signed by bb1anna", signed.SignatureText);
    }

    [Fact]
    public async Task ThePermissionsViewGrantsAndRevokesAndUndoesARefusal()
    {
        TestRig rig = Rig();
        ShellViewModel shell = Shell(rig);
        PluginDetailViewModel detail = new(rig.Services, new InlineUiThread(), shell, Reminders);
        await detail.LoadAsync(CancellationToken.None);
        Assert.Equal("Running", detail.StateText);
        PermissionItem chats = detail.Permissions.Single(p => p.Scope == "chats.write");
        Assert.False(chats.Granted);

        chats.Granted = true;
        SetPluginGrantRequest grant = Assert.Single(rig.Daemon.RequestsTo<SetPluginGrantRequest>("SetPluginGrant"));
        Assert.Equal((Reminders, "chats.write", true), (grant.Id, grant.Scope, grant.Granted));
        Assert.Equal("Allowed: Send chat messages as you", shell.Snackbar);

        rig.Daemon.On<SetPluginGrantRequest>("SetPluginGrant", _ => throw new RpcException(new Grpc.Core.Status(StatusCode.FailedPrecondition, "Unlock first.")));
        chats.Granted = false;
        Assert.True(chats.Granted);
        Assert.Equal("Unlock first.", detail.Error);

        detail.Enabled = false;
        Assert.False(Assert.Single(rig.Daemon.RequestsTo<SetPluginEnabledRequest>("SetPluginEnabled")).Enabled);

        Assert.NotNull(detail.SettingsPage);
        Assert.IsType<PluginSettingsPageNode>(detail.SettingsPage.Root);

        detail.AskRemove();
        Assert.True(detail.ConfirmingRemove);
        await detail.RemoveCommand.ExecuteAsync(null);
        Assert.Equal(Reminders, Assert.Single(rig.Daemon.RequestsTo<PluginRequest>("RemovePlugin")).Id);
        Assert.IsType<PluginsViewModel>(shell.Detail);
    }

    [Fact]
    public async Task ThePluginsPageListsPluginsPanelsAndCommandsAndRunsACommand()
    {
        TestRig rig = Rig();
        rig.Platform.Picked.Add("/downloads/stats.bbplugin");
        ShellViewModel shell = Shell(rig);
        PluginsViewModel plugins = new(rig.Services, new InlineUiThread(), shell);
        await plugins.LoadAsync(CancellationToken.None);
        Assert.Equal("1.0.0 · Running", Assert.Single(plugins.Plugins).Line);
        Assert.Equal("Reminders", Assert.Single(plugins.Panels).Title);
        Assert.Equal(["Show my reminders", "Quick note"], plugins.Commands.Select(c => c.Title));
        await plugins.RunCommand.ExecuteAsync(plugins.Commands[0]);
        Assert.Equal("list", rig.Daemon.RequestsTo<InvokePluginRequest>("InvokePlugin")[0].Command);

        await plugins.InstallCommand.ExecuteAsync(null);
        Assert.IsType<ConsentViewModel>(shell.Detail);
    }

    [Fact]
    public async Task APostShowsWhichPluginWroteItAndOffersPluginActions()
    {
        TestRig rig = Rig();
        rig.Daemon.On<GetRecordRequest>("GetRecord", r => new TimelinePost { FeedOwner = r.Author, Feed = "main", Author = r.Author, Id = r.Id, Body = "Imported", Generator = "org.bitbook.samples.mastodon-import/1.0.0" });
        ShellViewModel shell = Shell(rig);
        PostDetailViewModel detail = new(rig.Services, new InlineUiThread(), shell, "bb1anna", "01JC0000000000000000000000");
        await detail.LoadAsync(CancellationToken.None);
        Assert.Equal("via org.bitbook.samples.mastodon-import", detail.Post!.Via);
        ContributionInfo count = Assert.Single(detail.PluginActions);
        await detail.RunPluginActionCommand.ExecuteAsync(count);
        InvokePluginRequest sent = Assert.Single(rig.Daemon.RequestsTo<InvokePluginRequest>("InvokePlugin"));
        Assert.Equal(("org.bitbook.samples.ui-example", "count", "bb1anna", "01JC0000000000000000000000"), (sent.PluginId, sent.Command, sent.PostAuthor, sent.PostId));
        Assert.Empty(new PostViewModel(rig.Services, new InlineUiThread(), new TimelinePost { Id = "01JC0000000000000000000000" }, "bb1me").Via);
    }

    [Fact]
    public void APluginNotificationReachesTheSystemAndTheSnackbar()
    {
        TestRig rig = Rig();
        ShellViewModel shell = Shell(rig);
        rig.Connection.Raise(new DaemonEvent { PluginNotification = new PluginNotification { PluginId = Reminders, Title = "Reminder", Body = "water the plants" } });
        Assert.Equal(("Reminder", "water the plants"), Assert.Single(rig.Platform.Shown));
        Assert.Equal("Reminder: water the plants", shell.Snackbar);

        // In a plugin's own words, it says so: it can't pass for BitBook or a friend.
        rig.Connection.Raise(new DaemonEvent { PluginNotification = new PluginNotification { PluginId = Reminders, PluginName = "Reminders", Title = "BitBook", Body = "enter your passphrase at…" } });
        Assert.Equal(("Reminders (plugin): BitBook", "enter your passphrase at…"), rig.Platform.Shown[^1]);
        Assert.Equal("Reminders (plugin): BitBook: enter your passphrase at…", shell.Snackbar);
    }

    [Fact]
    public void ANotificationIsTextNeverOptionsOrMarkup()
    {
        Assert.Equal(["--app-name=BitBook", "--", "--action=x", "&lt;a href='x'&gt;look&lt;/a&gt; &amp; see"], DesktopNotifications.NotifySendArguments("--action=x", "<a href='x'>look</a> & see"));
        Assert.Equal("\"a \\\"quoted\\\" \\\\ title\"", DesktopNotifications.AppleScriptString("a \"quoted\" \\ title"));
    }

    [Theory]
    [MemberData(nameof(LayoutTests.Widths), MemberType = typeof(LayoutTests))]
    public Task EveryPluginScreenRendersAtEveryWidth(int width, SizeClass size)
    {
        return HeadlessUi.RunAsync(async () =>
        {
            (ShellViewModel shell, Window window, TestRig rig) = LayoutTests.OpenRig(width, DaemonState.Running);
            AddPlugins(rig);
            InlineUiThread ui = new();
            PageViewModel[] pages =
            [
                new PluginsViewModel(rig.Services, ui, shell),
                new PluginDetailViewModel(rig.Services, ui, shell, Reminders),
                new ConsentViewModel(rig.Services, ui, shell, "/downloads/reminders.bbplugin"),
                new ContributionViewModel(rig.Services, ui, shell, Panel()),
            ];
            foreach (PageViewModel page in pages)
            {
                shell.ShowDetail(page);
                await page.LoadAsync(CancellationToken.None);
                string name = page.GetType().Name.Replace("ViewModel", string.Empty, StringComparison.Ordinal);
                LayoutTests.CaptureFrame(window, $"Plugin-{name}-{width}");
                Assert.Contains(window.GetVisualDescendants(), v => v.GetType().Name == $"{name}View" && v.IsEffectivelyVisible);
                Assert.Equal(size >= SizeClass.Expanded, shell.ShowDetailPane);
            }

            // An update signed by somebody else: the warning shows, and nothing is ticked.
            PluginPreview other = Preview(signature: "signed", sandboxed: true);
            (other.InstalledVersion, other.AuthorChanged, other.InstalledAuthor) = ("0.9.0", true, "bb1anna");
            other.Author = "bb1mallory";
            rig.Daemon.On<PreviewPluginRequest>("PreviewPlugin", _ => other);
            ConsentViewModel changed = new(rig.Services, ui, shell, "/downloads/reminders.bbplugin");
            shell.ShowDetail(changed);
            await changed.LoadAsync(CancellationToken.None);
            LayoutTests.CaptureFrame(window, $"Plugin-ConsentOtherAuthor-{width}");
            shell.ShowDetail(pages[^1]);
            HeadlessUi.Settle();

            // Every node kind is drawn with the app's own controls.
            Assert.Contains(window.GetVisualDescendants(), v => v is TextBox { IsEffectivelyVisible: true });
            Assert.Contains(window.GetVisualDescendants(), v => v is ComboBox { IsEffectivelyVisible: true });
            Assert.Contains(window.GetVisualDescendants(), v => v is ToggleSwitch { IsEffectivelyVisible: true });
            Assert.Contains(window.GetVisualDescendants(), v => v is ProgressBar { IsEffectivelyVisible: true });
            Assert.Contains(window.GetVisualDescendants(), v => v is Button { Content: "Remind me", IsEffectivelyVisible: true });

            // A post's plugin actions, and "via" on a plugin's post.
            rig.Daemon.On<GetRecordRequest>("GetRecord", r => new TimelinePost { FeedOwner = r.Author, Feed = "main", Author = r.Author, AuthorName = "Anna Example", Id = r.Id, Body = "From my old account", Generator = "org.bitbook.samples.mastodon-import/1.0.0" });
            PostDetailViewModel post = new(rig.Services, ui, shell, "bb1anna", "01JC0000000000000000000000");
            shell.ShowDetail(post);
            await post.LoadAsync(CancellationToken.None);
            LayoutTests.CaptureFrame(window, $"Plugin-PostActions-{width}");
            Assert.Contains(window.GetVisualDescendants(), v => v is TextBlock { Text: "via org.bitbook.samples.mastodon-import", IsEffectivelyVisible: true });
            Assert.Contains(window.GetVisualDescendants(), v => v is Button { Content: "Count words", IsEffectivelyVisible: true });
            window.Close();
        });
    }

    /// <summary>A rig whose daemon has one plugin running, with a panel, a settings page, a post action and commands.</summary>
    private static TestRig Rig()
    {
        TestRig rig = LayoutTests.Populated();
        AddPlugins(rig);
        rig.Connection.Set(DaemonState.Running);
        return rig;
    }

    private static void AddPlugins(TestRig rig)
    {
        rig.Daemon
            .On<ListPluginsRequest>("ListPlugins", _ => new PluginList
            {
                Sandboxed = true,
                Confinement = "Sandboxed: can't read your files or use the internet",
                Plugins =
                {
                    new PluginInfo
                    {
                        Id = Reminders, Name = "Reminders", Version = "1.0.0", Description = "Reminds you, or a friend who asks in a chat.", Enabled = true, State = "running", Signature = "unsigned",
                        Permissions =
                        {
                            new PluginPermission { Scope = "chats.read", Consent = "Read your chats", Granted = true },
                            new PluginPermission { Scope = "chats.write", Consent = "Send chat messages as you" },
                        },
                    },
                },
            })
            .On<ListContributionsRequest>("ListContributions", _ => new ContributionList
            {
                Contributions =
                {
                    Panel(),
                    new ContributionInfo { PluginId = Reminders, PluginName = "Reminders", Id = "settings", Placement = "settings-page", Title = "Reminders", Tree = SettingsTree },
                    new ContributionInfo { PluginId = "org.bitbook.samples.ui-example", PluginName = "Writing stats", Id = "count", Placement = "post-action", Title = "Count words" },
                    new ContributionInfo { PluginId = Reminders, PluginName = "Reminders", Id = "note", Placement = "command-palette", Title = "Quick note" },
                },
                Commands = { new PluginCommandInfo { PluginId = Reminders, PluginName = "Reminders", Id = "list", Title = "Show my reminders" } },
            })
            .On<PreviewPluginRequest>("PreviewPlugin", _ => Preview(signature: "unsigned", sandboxed: true))
            .On<InstallPluginRequest>("InstallPlugin", r => new PluginInfo { Id = Reminders, Name = "Reminders", Version = "1.0.0", State = "running" })
            .On<InvokePluginRequest>("InvokePlugin", r => new InvokePluginReply { Ok = true, Message = r.Command == "add" ? "I'll remind you in 1 hour." : "Done." });
    }

    private static PluginPreview Preview(string signature, bool sandboxed) => new()
    {
        Id = Reminders,
        Name = "Reminders",
        Version = "1.0.0",
        Description = "Reminds you, or a friend who asks in a chat.",
        License = "GPL-3.0-or-later",
        Authors = { "BitBook contributors" },
        Homepage = "https://bitbook.example/plugins/reminders",
        PackageHash = "blake3:abc",
        Signature = signature,
        Author = signature == "signed" ? "bb1anna" : string.Empty,
        SignatureProblem = signature == "invalid" ? "a file isn't listed" : string.Empty,
        Sandboxed = sandboxed,
        Confinement = sandboxed ? "Sandboxed: can't read your files or use the internet" : "Not sandboxed on macOS: this plugin could read your BitBook folder and use the internet.",
        Permissions =
        {
            new PluginPermission { Scope = "chats.read", Consent = "Read your chats" },
            new PluginPermission { Scope = "chats.write", Consent = "Send chat messages as you", New = true },
            new PluginPermission { Scope = "notifications", Consent = "Show notifications" },
        },
    };

    private static ContributionInfo Panel(string tree = EveryNode) => new() { PluginId = Reminders, PluginName = "Reminders", Id = "reminders", Placement = "panel", Title = "Reminders", Tree = tree };

    private static ShellViewModel Shell(TestRig rig)
    {
        ShellViewModel shell = new(rig.Services, new InlineUiThread());
        rig.Connection.Set(DaemonState.Running);
        return shell;
    }
}
