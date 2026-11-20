// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using BitBook.App.ViewModels;

namespace BitBook.App.Views;

/// <summary>Finds a page's view by convention: <c>XViewModel</c> shows as <c>XView</c> (TODO 4.3a).</summary>
public sealed class ViewLocator : IDataTemplate
{
    private static readonly Dictionary<Type, Func<Control>> Views = new()
    {
        [typeof(TimelineViewModel)] = () => new TimelineView(),
        [typeof(PostDetailViewModel)] = () => new PostDetailView(),
        [typeof(ComposeViewModel)] = () => new ComposeView(),
        [typeof(ChatsViewModel)] = () => new ChatsView(),
        [typeof(ConversationViewModel)] = () => new ConversationView(),
        [typeof(FriendsViewModel)] = () => new FriendsView(),
        [typeof(InviteViewModel)] = () => new InviteView(),
        [typeof(AddFriendViewModel)] = () => new AddFriendView(),
        [typeof(AudiencesViewModel)] = () => new AudiencesView(),
        [typeof(MeViewModel)] = () => new MeView(),
        [typeof(DevicesViewModel)] = () => new DevicesView(),
        [typeof(SettingsViewModel)] = () => new SettingsView(),
        [typeof(PluginsViewModel)] = () => new PluginsView(),
        [typeof(PluginDetailViewModel)] = () => new PluginDetailView(),
        [typeof(ConsentViewModel)] = () => new ConsentView(),
        [typeof(ContributionViewModel)] = () => new ContributionView(),
        [typeof(SyncViewModel)] = () => new SyncView(),
        [typeof(OnboardingViewModel)] = () => new OnboardingView(),
        [typeof(UnlockViewModel)] = () => new UnlockView(),
        [typeof(MoveOrCopyViewModel)] = () => new MoveOrCopyView(),
    };

    /// <inheritdoc />
    public Control? Build(object? param)
    {
        return param is not null && Views.TryGetValue(param.GetType(), out Func<Control>? make) ? make() : new TextBlock { Text = param?.GetType().Name ?? string.Empty };
    }

    /// <inheritdoc />
    public bool Match(object? data)
    {
        return data is PageViewModel;
    }
}
