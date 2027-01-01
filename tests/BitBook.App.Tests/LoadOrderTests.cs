// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.App.ViewModels;
using BitBook.Contracts.Daemon.V1;
using Grpc.Core;

namespace BitBook.App.Tests;

/// <summary>
/// A page loads again on every change the daemon reports, and after what the user does, so two loads often overlap. The
/// older one's answer may come last; it must not replace the newer one's (TODO 5.40: an edited post went on showing its old
/// text, found by a full test run that failed once).
/// </summary>
public sealed class LoadOrderTests
{
    private const string Id = "01JC0000000000000000000000";
    private readonly TestRig _rig = new();
    private readonly InlineUiThread _ui = new();

    public LoadOrderTests() => _rig.Connection.Set(DaemonState.Running);

    public static TheoryData<string> Pages => ["post", "timeline", "conversation", "chats", "friends", "plugins"];

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task AnOlderAnswerThatComesLastIsNotShown(string which)
    {
        (PageViewModel page, Action<string, Task?> answer, Func<string> shown) = Page(which);
        TaskCompletionSource late = new();
        answer("old", late.Task);
        Task older = page.LoadAsync(CancellationToken.None);
        answer("new", null);
        await page.LoadAsync(CancellationToken.None);
        Assert.Equal("new", shown());

        late.SetResult();
        await older;

        Assert.Equal("new", shown());
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task AnAnswerIsShownWhileANewerOneIsOnItsWay(string which)
    {
        // With changes coming faster than answers, a page that waited for the newest load would show nothing new for long.
        (PageViewModel page, Action<string, Task?> answer, Func<string> shown) = Page(which);
        TaskCompletionSource late = new();
        TaskCompletionSource later = new();
        answer("old", late.Task);
        Task older = page.LoadAsync(CancellationToken.None);
        answer("new", later.Task);
        Task newer = page.LoadAsync(CancellationToken.None);

        late.SetResult();
        await older;
        Assert.Equal("old", shown());

        later.SetResult();
        await newer;
        Assert.Equal("new", shown());
    }

    [Fact]
    public async Task AFailedLoadDoesntHideAnOlderAnswer()
    {
        (PageViewModel page, Action<string, Task?> answer, Func<string> shown) = Page("post");
        TaskCompletionSource late = new();
        answer("old", late.Task);
        Task older = page.LoadAsync(CancellationToken.None);
        _rig.Daemon.On<GetRecordRequest>("GetRecord", _ => throw new RpcException(new Grpc.Core.Status(StatusCode.Internal, "busy")));
        await page.LoadAsync(CancellationToken.None);

        late.SetResult();
        await older;

        Assert.Equal("old", shown());
    }

    /// <summary>A page, how the daemon answers its next load (at once, or after a task), and the text it shows.</summary>
    private (PageViewModel Page, Action<string, Task?> Answer, Func<string> Shown) Page(string which)
    {
        ShellViewModel shell = new(_rig.Services, _ui);
        switch (which)
        {
            case "post":
                PostDetailViewModel post = new(_rig.Services, _ui, shell, "bb1anna", Id);
                return (post, (text, after) => On("GetRecord", after, new TimelinePost { Author = "bb1anna", Id = Id, Body = text }), () => post.Post?.Body ?? string.Empty);
            case "timeline":
                TimelineViewModel timeline = new(_rig.Services, _ui, shell);
                return (timeline, (text, after) => On("Timeline", after, new TimelineResponse { Posts = { new TimelinePost { Author = "bb1me", FeedOwner = "bb1me", Id = Id, Body = text } } }), () => string.Concat(timeline.Posts.Select(p => p.Body)));
            case "conversation":
                ConversationViewModel conversation = new(_rig.Services, _ui, "bb1anna", "Anna");
                return (conversation, (text, after) => On("Chat", after, new ChatResponse { Messages = { new ChatMessage { Author = "bb1me", Id = Id, Body = text } } }), () => string.Concat(conversation.Messages.Select(m => m.Message.Body)));
            case "chats":
                ChatsViewModel chats = new(_rig.Services, _ui, shell);
                return (chats, (text, after) => On("ListFriends", after, new FriendList { Friends = { new Friend { Identity = "bb1anna", Name = text } } }), () => string.Concat(chats.Conversations.Select(c => c.Name)));
            case "friends":
                FriendsViewModel friends = new(_rig.Services, _ui, shell);
                return (friends, (text, after) => On("ListFriends", after, new FriendList { Friends = { new Friend { Identity = "bb1anna", Name = text } } }), () => string.Concat(friends.Friends.Select(f => f.Name)));
            default:
                PluginsViewModel plugins = new(_rig.Services, _ui, shell);
                return (plugins, (text, after) => On("ListPlugins", after, new PluginList { Confinement = text }), () => plugins.Confinement);
        }
    }

    private void On<TResponse>(string method, Task? after, TResponse answer)
    {
        async Task<TResponse> LaterAsync()
        {
            await after!;
            return answer;
        }

        _rig.Daemon.On<object>(method, _ => after is null ? answer! : LaterAsync());
    }
}
