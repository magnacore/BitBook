// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.App.ViewModels;
using BitBook.Contracts.Daemon.V1;
using BitBook.Daemon.Tests;

namespace BitBook.Integration.Tests;

/// <summary>Plugins in the GUI (TODO 4.16, 4.17) on a real daemon running a real sample plugin, under bubblewrap where it's installed.</summary>
public sealed partial class GuiFlowTests
{
    private const string Stats = "org.bitbook.samples.ui-example";

    [Fact]
    public Task APluginIsInstalledUsedAndRestrictedFromTheGui() => UiLoop.RunAsync(APluginIsInstalledUsedAndRestrictedFromTheGuiAsync);

    private async Task APluginIsInstalledUsedAndRestrictedFromTheGuiAsync(UiLoop ui)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon ann, _, RunningDaemon ben, Status benStatus) = await _world.BefriendAsync(ct);
        CreatePostResponse posted = await ben.Client.CreatePostAsync(new CreatePostRequest { Body = "One two, three!" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await ann.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == posted.Id), ct, TimeSpan.FromSeconds(30));

        await using Gui gui = new(ann, ui);
        await gui.MainAsync();
        gui.Shell.Navigate(Destination.Me);
        Assert.IsType<MeViewModel>(gui.Shell.Page).ShowPlugins();
        PluginsViewModel plugins = Assert.IsType<PluginsViewModel>(gui.Shell.Detail);
        await World.EventuallyAsync(() => Task.FromResult(plugins.Confinement.Length > 0), ct);
        Assert.Empty(plugins.Plugins);

        // The consent dialog: what it is and asks for; unsigned, so it needs the extra tick.
        gui.Platform.Picked.Add(UiExamplePackage());
        await plugins.InstallAsync();
        ConsentViewModel consent = Assert.IsType<ConsentViewModel>(gui.Shell.Detail);
        await World.EventuallyAsync(() => Task.FromResult(consent.HasPreview), ct);
        Assert.Equal("Writing stats 1.0.0", consent.Heading);
        Assert.Equal(["posts.read:main", "notifications", "ui.contribute", "commands"], consent.Permissions.Select(p => p.Scope));
        Assert.True(consent.NeedsConfirmation);
        Assert.False(consent.CanInstall);
        consent.Permissions.Single(p => p.Scope == "notifications").Granted = false;
        consent.Confirmed = true;
        await consent.InstallAsync();
        Assert.Empty(consent.Error);

        // Its page: running, what it may do, its settings page drawn from its tree.
        PluginDetailViewModel detail = Assert.IsType<PluginDetailViewModel>(gui.Shell.Detail);
        await World.EventuallyAsync(() => Task.FromResult(detail.Info?.State == "running" && detail.SettingsPage?.Root is not null), ct, TimeSpan.FromSeconds(60));
        Assert.False(detail.Permissions.Single(p => p.Scope == "notifications").Granted);
        Assert.IsType<PluginSettingsPageNode>(detail.SettingsPage!.Root);

        // Its panel counts Ben's post (it may read posts shared with Friends).
        detail.Back();
        plugins = Assert.IsType<PluginsViewModel>(gui.Shell.Detail);
        await World.EventuallyAsync(() => Task.FromResult(plugins.Panels.Count == 1 && plugins.Commands.Count == 1), ct);
        plugins.OpenPanel(plugins.Panels[0]);
        ContributionViewModel panel = Assert.IsType<ContributionViewModel>(gui.Shell.Detail);
        await World.EventuallyAsync(() => Task.FromResult(Texts(panel.Root).Any(t => t.Contains("1 posts shared with Friends", StringComparison.Ordinal))), ct);

        // A post action on Ben's post, through the plugin.
        PostDetailViewModel post = new(gui.Services, ui, gui.Shell, benStatus.Identity, posted.Id);
        gui.Shell.ShowDetail(post);
        await World.EventuallyAsync(() => Task.FromResult(post.PluginActions.Count == 1), ct);
        ContributionInfo count = post.PluginActions[0];
        await post.RunPluginActionAsync(count);
        Assert.Equal("3 words, about 1 min to read.", gui.Shell.Snackbar);

        // Revoked, the plugin can't read it any more: the action fails with its reason.
        PluginDetailViewModel again = new(gui.Services, ui, gui.Shell, Stats);
        gui.Shell.ShowDetail(again);
        await World.EventuallyAsync(() => Task.FromResult(again.Permissions.Count == 4), ct);
        again.Permissions.Single(p => p.Scope == "posts.read:main").Granted = false;
        await World.EventuallyAsync(async () => (await ann.Client.ListPluginsAsync(new ListPluginsRequest(), cancellationToken: ct)).Plugins.Single().Permissions.Single(p => p.Scope == "posts.read:main").Granted == false, ct);
        gui.Shell.ShowDetail(post);
        await World.EventuallyAsync(
            async () =>
            {
                // While the plugin restarts with its new grants, the post offers no action: the user would wait; so does this.
                await post.RunPluginActionAsync(count);
                return post.Error == "Writing stats can count only posts shared with Friends.";
            },
            ct,
            TimeSpan.FromSeconds(60));
    }

    private static IEnumerable<string> Texts(PluginNode? node) => node switch
    {
        PluginTextNode text => [text.Text],
        PluginContainerNode container => container.Children.SelectMany(Texts),
        _ => [],
    };

    private static string UiExamplePackage()
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Parent!.Name;
        return Path.Combine(TestHost.RepoRoot(), "plugins", "samples", "UiExample", "bin", configuration, "net10.0", "UiExample.bbplugin");
    }
}
