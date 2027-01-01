// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.App.Localization;
using System.Collections.ObjectModel;
using BitBook.App.Services;
using BitBook.Contracts.Daemon.V1;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BitBook.App.ViewModels;

/// <summary>A conversation in the list: the friend, and how many messages are unread.</summary>
/// <param name="Identity">The friend.</param>
/// <param name="Name">Their name.</param>
/// <param name="Unread">Unread messages.</param>
public sealed record ConversationItem(string Identity, string Name, uint Unread)
{
    /// <summary>The friend's avatar: photo or initials (TODO 5.18).</summary>
    public AvatarViewModel? Avatar { get; init; }

    /// <summary>The avatar's initials.</summary>
    public string Initials => Display.Initials(Name);

    /// <summary>Whether anything is unread.</summary>
    public bool HasUnread => Unread > 0;
}

/// <summary>A friend in the friends list, with their avatar (TODO 5.18).</summary>
/// <param name="Friend">The friend, as the daemon lists them.</param>
/// <param name="Avatar">Their photo or initials.</param>
public sealed record FriendRow(Friend Friend, AvatarViewModel Avatar)
{
    /// <summary>Their identity (bb1…).</summary>
    public string Identity => Friend.Identity;

    /// <summary>Their name.</summary>
    public string Name => Friend.Name;

    /// <summary>When they were last synced (RFC 3339), or empty.</summary>
    public string LastSynced => Friend.LastSynced;
}

/// <summary>The conversation list (TODO 4.7): one per friend, unread ones marked.</summary>
/// <param name="services">The platform services.</param>
/// <param name="ui">The UI thread.</param>
/// <param name="navigator">Opens a conversation.</param>
public sealed partial class ChatsViewModel(PlatformServices services, IUiThread ui, INavigator navigator) : PageViewModel(services, ui), IFollowsEvents
{
    /// <inheritdoc />
    public override string Title => Strings.TitleChats;

    /// <summary>The conversations.</summary>
    public ObservableCollection<ConversationItem> Conversations { get; } = [];

    /// <inheritdoc />
    public override async Task LoadAsync(CancellationToken cancellationToken)
    {
        FriendList? friends = null;
        UnreadResponse? unread = null;
        if (await RunLoadAsync(async () =>
        {
            friends = await Daemon.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: cancellationToken);
            unread = await Daemon.UnreadAsync(new UnreadRequest(), cancellationToken: cancellationToken);
        }))
        {
            string self = Services.Daemon.Status?.Identity ?? string.Empty;
            Conversations.Clear();
            foreach (Friend f in friends!.Friends)
            {
                uint count = unread!.Feeds.FirstOrDefault(u => u.FeedOwner == f.Identity && u.Feed == $"chat-{self}")?.Unread ?? 0;
                string name = f.Name.Length > 0 ? f.Name : Display.Abbreviate(f.Identity);
                Conversations.Add(new ConversationItem(f.Identity, name, count) { Avatar = Services.Avatars.For(f.Identity, f.Name) });
            }
        }
    }

    /// <summary>Opens a conversation.</summary>
    [RelayCommand]
    public void Open(ConversationItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        navigator.ShowDetail(new ConversationViewModel(Services, Ui, item.Identity, item.Name));
    }

    /// <inheritdoc />
    public void OnEvent(DaemonEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        // New messages, or read markers (the self feed) clearing a badge.
        if (item.FeedUpdated is { } updated && (updated.Feed.StartsWith("chat-", StringComparison.Ordinal) || updated.Feed == "self"))
        {
            _ = LoadAsync(CancellationToken.None);
        }
    }
}

/// <summary>A message in a conversation.</summary>
/// <param name="Message">The message.</param>
/// <param name="IsOwn">Whether you wrote it.</param>
/// <param name="When">When, relative to now.</param>
/// <param name="Attachments">Its files, each with its download state.</param>
public sealed record MessageItem(ChatMessage Message, bool IsOwn, string When, IReadOnlyList<AttachmentViewModel> Attachments)
{
    /// <summary>Whether it has files.</summary>
    public bool HasAttachments => Attachments.Count > 0;

    /// <summary>Whether it has text.</summary>
    public bool HasBody => Message.Body.Trim().Length > 0;

    /// <summary>"When · via org.example.bot" if a plugin wrote it.</summary>
    public string Footer => Message.Generator.Length > 0 ? $"{When} · {Display.Via(Message.Generator)}" : When;
}

/// <summary>One conversation (TODO 4.7): messages oldest to newest, sending with attachments, marked read when shown.</summary>
/// <param name="services">The platform services.</param>
/// <param name="ui">The UI thread.</param>
/// <param name="friend">The friend.</param>
/// <param name="name">Their name.</param>
public sealed partial class ConversationViewModel(PlatformServices services, IUiThread ui, string friend, string name) : PageViewModel(services, ui), IFollowsEvents
{
    /// <inheritdoc />
    public override string Title => name;

    /// <summary>The friend.</summary>
    public string Friend { get; } = friend;

    /// <summary>The messages, oldest first.</summary>
    public ObservableCollection<MessageItem> Messages { get; } = [];

    /// <summary>A message being written.</summary>
    [ObservableProperty]
    public partial string Draft { get; set; } = string.Empty;

    /// <summary>Files to send with it.</summary>
    public ObservableCollection<string> Files { get; } = [];

    /// <inheritdoc />
    public override async Task LoadAsync(CancellationToken cancellationToken)
    {
        ChatResponse? chat = null;
        if (await RunLoadAsync(async () => chat = await Daemon.ChatAsync(new ChatRequest { Friend = Friend, Limit = 200 }, cancellationToken: cancellationToken)))
        {
            string self = Services.Daemon.Status?.Identity ?? string.Empty;
            List<AttachmentViewModel> replaced = [.. Messages.SelectMany(m => m.Attachments)];
            Messages.Clear();
            foreach (ChatMessage m in chat!.Messages.Reverse())
            {
                bool own = m.Author != Friend;

                // Your messages are in your outbox to them (chat-<friend>), theirs in their outbox to you (chat-<you>).
                (string owner, string feed) = own ? (self, $"chat-{Friend}") : (Friend, $"chat-{self}");
                List<AttachmentViewModel> files = [.. m.AttachmentList.Select(a => new AttachmentViewModel(Services, Ui, owner, feed, a))];
                foreach (AttachmentViewModel a in files.Where(a => a.IsReady))
                {
                    a.LocalPath = FolderPaths.FileInFeed(Services.Folder.Folder, self, owner, feed, a.Path);
                }

                Messages.Add(new MessageItem(m, own, Display.Relative(Display.TimeOf(m.Id), DateTimeOffset.UtcNow), files));
            }

            await AttachmentViewModel.ReleaseAsync(replaced);
            if (chat.Messages.FirstOrDefault(m => m.Author == Friend) is { } newest)
            {
                await RunAsync(() => Daemon.MarkReadAsync(new MarkReadRequest { FeedOwner = Friend, Feed = $"chat-{self}", Upto = newest.Id }, cancellationToken: cancellationToken).ResponseAsync);
            }
        }
    }

    /// <summary>Attaches files.</summary>
    [RelayCommand]
    public async Task AttachAsync()
    {
        foreach (string file in await Services.Files.PickFilesAsync(Strings.SendTitle, multiple: true, CancellationToken.None))
        {
            Files.Add(file);
        }
    }

    /// <summary>Sends the message.</summary>
    [RelayCommand]
    public async Task SendAsync()
    {
        if (Draft.Trim().Length == 0 && Files.Count == 0)
        {
            return;
        }

        SendChatRequest request = new() { Friend = Friend, Body = Draft.Trim() };
        request.AttachmentFiles.AddRange(Files);
        if (await RunAsync(() => Daemon.SendChatAsync(request).ResponseAsync))
        {
            Draft = string.Empty;
            Files.Clear();
            await LoadAsync(CancellationToken.None);
        }
    }

    /// <inheritdoc />
    public void OnEvent(DaemonEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        // Their outbox to you, or yours to them (a message you sent shows once indexed, from any of your devices).
        string self = Services.Daemon.Status?.Identity ?? string.Empty;
        if (item.FeedUpdated is { } updated
            && ((updated.Owner == Friend && updated.Feed.StartsWith("chat-", StringComparison.Ordinal)) || (updated.Owner == self && updated.Feed == $"chat-{Friend}")))
        {
            _ = LoadAsync(CancellationToken.None);
        }

        if (item.Transfer is { } transfer)
        {
            foreach (AttachmentViewModel a in Messages.SelectMany(m => m.Attachments).Where(a => a.FeedOwner == transfer.FeedOwner && a.Feed == transfer.Feed && a.Path == transfer.Path))
            {
                a.OnTransfer(transfer);
            }
        }
    }
}

/// <summary>Friends (TODO 4.5): the list with when each was last synced, requests to approve, blocks, and adding friends.</summary>
/// <param name="services">The platform services.</param>
/// <param name="ui">The UI thread.</param>
/// <param name="navigator">Opens the invite and the audiences.</param>
public sealed partial class FriendsViewModel(PlatformServices services, IUiThread ui, INavigator navigator) : PageViewModel(services, ui), IFollowsEvents
{
    /// <inheritdoc />
    public override string Title => Strings.TitleFriends;

    /// <summary>Friends, each with their avatar.</summary>
    public ObservableCollection<FriendRow> Friends { get; } = [];

    /// <summary>Requests waiting for you.</summary>
    public ObservableCollection<ReceivedFriendRequest> Requests { get; } = [];

    /// <summary>Requests you sent.</summary>
    public ObservableCollection<SentFriendRequest> Sent { get; } = [];

    /// <summary>Blocked identities.</summary>
    public ObservableCollection<string> Blocked { get; } = [];

    /// <summary>Whether there's nobody yet (the empty state).</summary>
    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    /// <inheritdoc />
    public override async Task LoadAsync(CancellationToken cancellationToken)
    {
        FriendList? list = null;
        if (await RunLoadAsync(async () => list = await Daemon.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: cancellationToken)))
        {
            Replace(Friends, list!.Friends.Select(f => new FriendRow(f, Services.Avatars.For(f.Identity, f.Name))));
            Replace(Requests, list.PendingIn);
            Replace(Sent, list.PendingOut);
            Replace(Blocked, list.Blocked);
            IsEmpty = Friends.Count + Requests.Count + Sent.Count == 0;
        }
    }

    /// <summary>Shows your invite QR code (face to face).</summary>
    [RelayCommand]
    public void ShowInvite()
    {
        navigator.ShowDetail(new InviteViewModel(Services, Ui));
    }

    /// <summary>Uses a friend's invite: scan it, paste the link, or open a picture of it.</summary>
    [RelayCommand]
    public void AddFriend()
    {
        navigator.ShowDetail(new AddFriendViewModel(Services, Ui, navigator));
    }

    /// <summary>Manages audiences.</summary>
    [RelayCommand]
    public void ShowAudiences()
    {
        navigator.ShowDetail(new AudiencesViewModel(Services, Ui));
    }

    /// <summary>Approves a request.</summary>
    [RelayCommand]
    public Task ApproveAsync(ReceivedFriendRequest request) => ActAsync(() => Daemon.AcceptFriendAsync(new AcceptFriendRequest { Identity = request.Identity }).ResponseAsync, Strings.Approved);

    /// <summary>Rejects a request.</summary>
    [RelayCommand]
    public Task RejectAsync(ReceivedFriendRequest request) => ActAsync(() => Daemon.RejectFriendAsync(new FriendActionRequest { Identity = request.Identity }).ResponseAsync, Strings.Rejected);

    /// <summary>Ends a friendship.</summary>
    [RelayCommand]
    public Task UnfriendAsync(FriendRow friend) => ActAsync(() => Daemon.RemoveFriendAsync(new FriendActionRequest { Identity = friend.Identity }).ResponseAsync, Strings.Unfriended);

    /// <summary>Blocks someone.</summary>
    [RelayCommand]
    public Task BlockAsync(FriendRow friend) => ActAsync(() => Daemon.BlockIdentityAsync(new FriendActionRequest { Identity = friend.Identity }).ResponseAsync, Strings.BlockedDone);

    /// <summary>Unblocks someone.</summary>
    [RelayCommand]
    public Task UnblockAsync(string identity) => ActAsync(() => Daemon.UnblockIdentityAsync(new FriendActionRequest { Identity = identity }).ResponseAsync, Strings.Unblocked);

    /// <inheritdoc />
    public void OnEvent(DaemonEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Friend is not null)
        {
            _ = LoadAsync(CancellationToken.None);
        }
    }

    private async Task ActAsync(Func<Task<FriendActionResponse>> call, string done)
    {
        if (await RunAsync(call))
        {
            navigator.Notify(done);
            await LoadAsync(CancellationToken.None);
        }
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (T item in items)
        {
            target.Add(item);
        }
    }
}

/// <summary>Your invite as a QR code (the QR panel, DESIGN.md §6): the code, the link to copy, and when it expires.</summary>
/// <param name="services">The platform services.</param>
/// <param name="ui">The UI thread.</param>
public sealed partial class InviteViewModel(PlatformServices services, IUiThread ui) : PageViewModel(services, ui)
{
    /// <inheritdoc />
    public override string Title => Strings.TitleInvite;

    /// <summary>The invite link.</summary>
    [ObservableProperty]
    public partial string Uri { get; set; } = string.Empty;

    /// <summary>When it stops working.</summary>
    [ObservableProperty]
    public partial string Expires { get; set; } = string.Empty;

    /// <inheritdoc />
    public override async Task LoadAsync(CancellationToken cancellationToken)
    {
        InviteInfo? invite = null;
        if (await RunLoadAsync(async () => invite = await Daemon.CreateInviteAsync(new CreateInviteRequest { ValidSeconds = 15 * 60 }, cancellationToken: cancellationToken)))
        {
            Uri = invite!.Uri;
            Expires = DateTimeOffset.TryParse(invite.Expires, System.Globalization.CultureInfo.InvariantCulture, out DateTimeOffset at) ? at.ToLocalTime().ToString(Strings.TimeFormat, System.Globalization.CultureInfo.CurrentCulture) : invite.Expires;
        }
    }

    /// <summary>Copies the link.</summary>
    [RelayCommand]
    public Task CopyAsync() => Services.Clipboard.SetTextAsync(Uri, CancellationToken.None);
}

/// <summary>Using a friend's invite (TODO 4.5): scanned with the camera, pasted, or read from a picture; then the code to compare.</summary>
/// <param name="services">The platform services.</param>
/// <param name="ui">The UI thread.</param>
/// <param name="navigator">Says when it's sent.</param>
public sealed partial class AddFriendViewModel(PlatformServices services, IUiThread ui, INavigator navigator) : PageViewModel(services, ui)
{
    /// <inheritdoc />
    public override string Title => Strings.TitleAddFriend;

    /// <summary>The invite link.</summary>
    [ObservableProperty]
    public partial string Link { get; set; } = string.Empty;

    /// <summary>The code their device must show, once the request is sent.</summary>
    [ObservableProperty]
    public partial string Code { get; set; } = string.Empty;

    /// <summary>Whether a camera can be used.</summary>
    public bool CanScan => Services.Qr.CanScanCamera;

    /// <summary>Scans their QR code with the camera.</summary>
    [RelayCommand]
    public async Task ScanAsync()
    {
        IsBusy = true;
        try
        {
            if (await Services.Qr.ScanCameraAsync(CancellationToken.None) is string link)
            {
                Link = link;
                await SendAsync();
            }
            else
            {
                Error = Strings.NoQrFound;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Pastes the link.</summary>
    [RelayCommand]
    public async Task PasteAsync()
    {
        Link = (await Services.Clipboard.GetTextAsync(CancellationToken.None))?.Trim() ?? string.Empty;
    }

    /// <summary>Reads the QR code from a picture.</summary>
    [RelayCommand]
    public async Task OpenImageAsync()
    {
        IReadOnlyList<string> files = await Services.Files.PickFilesAsync(Strings.PictureOfQr, multiple: false, CancellationToken.None);
        if (files.Count == 1)
        {
            string? link = Services.Qr.Decode(await File.ReadAllBytesAsync(files[0]));
            if (link is null)
            {
                Error = Strings.NoQrInPicture;
                return;
            }

            Link = link;
        }
    }

    /// <summary>Sends the friend request.</summary>
    [RelayCommand]
    public async Task SendAsync()
    {
        SendFriendRequestResponse? sent = null;
        if (await RunAsync(async () => sent = await Daemon.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = Link.Trim() })))
        {
            Code = sent!.Code;
            navigator.Notify(Loc.Format(Strings.RequestSentTo, sent.Name.Length > 0 ? sent.Name : Display.Abbreviate(sent.Identity)));
        }
    }
}

/// <summary>Audiences (TODO 4.5): groups of friends you post to; create, delete, members, mesh.</summary>
/// <param name="services">The platform services.</param>
/// <param name="ui">The UI thread.</param>
public sealed partial class AudiencesViewModel(PlatformServices services, IUiThread ui) : PageViewModel(services, ui)
{
    /// <inheritdoc />
    public override string Title => Strings.TitleAudiences;

    /// <summary>The audiences, each with its members to switch on or off.</summary>
    public ObservableCollection<AudienceItem> Audiences { get; } = [];

    /// <summary>Friends, to add to an audience.</summary>
    public ObservableCollection<Friend> Friends { get; } = [];

    /// <summary>A new audience's name.</summary>
    [ObservableProperty]
    public partial string NewName { get; set; } = string.Empty;

    /// <inheritdoc />
    public override async Task LoadAsync(CancellationToken cancellationToken)
    {
        AudienceList? list = null;
        FriendList? friends = null;
        if (await RunLoadAsync(async () =>
        {
            list = await Daemon.ListAudiencesAsync(new ListAudiencesRequest(), cancellationToken: cancellationToken);
            friends = await Daemon.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: cancellationToken);
        }))
        {
            // Friends first: each audience lists them with their switches.
            Friends.Clear();
            foreach (Friend f in friends!.Friends)
            {
                Friends.Add(f);
            }

            Show(list!);
        }
    }

    /// <summary>Creates an audience.</summary>
    [RelayCommand]
    public async Task CreateAsync()
    {
        string name = NewName.Trim().ToLowerInvariant();
        if (name.Length > 0 && await RunAsync(() => Daemon.CreateAudienceAsync(new CreateAudienceRequest { Name = name, Mesh = true }).ResponseAsync))
        {
            NewName = string.Empty;
            await LoadAsync(CancellationToken.None);
        }
    }

    /// <summary>Deletes an audience.</summary>
    [RelayCommand]
    public async Task DeleteAsync(AudienceItem audience)
    {
        ArgumentNullException.ThrowIfNull(audience);
        AudienceList? list = null;
        if (await RunAsync(async () => list = await Daemon.DeleteAudienceAsync(new AudienceRequest { Name = audience.Name })))
        {
            Show(list!);
        }
    }

    /// <summary>Adds a friend to an audience, or removes them.</summary>
    public async Task SetMemberAsync(string audience, string identity, bool member)
    {
        AudienceList? list = null;
        if (await RunAsync(async () => list = await Daemon.SetAudienceMemberAsync(new SetAudienceMemberRequest { Name = audience, Identity = identity, Member = member })))
        {
            Show(list!);
        }
    }

    /// <summary>Whether members pass the audience's posts on to each other.</summary>
    public async Task SetMeshAsync(string audience, bool mesh)
    {
        AudienceList? list = null;
        if (await RunAsync(async () => list = await Daemon.SetAudienceMeshAsync(new SetAudienceMeshRequest { Name = audience, Mesh = mesh })))
        {
            Show(list!);
        }
    }

    private void Show(AudienceList list)
    {
        Audiences.Clear();
        foreach (AudienceInfo a in list.Audiences)
        {
            Audiences.Add(new AudienceItem(a, Friends, this));
        }
    }
}

/// <summary>
/// One audience on the audiences page: its friends, each with a switch, and whether members pass its posts on to each
/// other (mesh). <c>main</c> is every friend, so it has no switches.
/// </summary>
public sealed partial class AudienceItem : ObservableObject
{
    private readonly AudiencesViewModel _page;
    private bool _loading = true;

    /// <summary>Creates the item.</summary>
    public AudienceItem(AudienceInfo info, IEnumerable<Friend> friends, AudiencesViewModel page)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(friends);
        Info = info;
        _page = page;
        Members = [.. friends.Select(f => new MemberChoice(this, f.Identity, f.Name.Length > 0 ? f.Name : Display.Abbreviate(f.Identity), info.Members.Contains(f.Identity)))];
        Mesh = info.Mesh;
        _loading = false;
    }

    /// <summary>The audience as the daemon gave it.</summary>
    public AudienceInfo Info { get; }

    /// <summary>Its feed name (<c>main</c>, <c>aud-…</c>).</summary>
    public string Name => Info.Name;

    /// <summary>How it reads: "Friends (everyone)", "close".</summary>
    public string Label => Info.Name == "main" ? Strings.FriendsEveryone : Info.Name.StartsWith("aud-", StringComparison.Ordinal) ? Info.Name["aud-".Length..] : Info.Name;

    /// <summary>"3 friends".</summary>
    public string Count => Info.Members.Count == 1 ? Strings.OneFriend : Loc.Format(Strings.NFriends, Info.Members.Count);

    /// <summary>Whether its members can be chosen (every audience but <c>main</c>).</summary>
    public bool CanEdit => Info.Name != "main";

    /// <summary>Every friend, with whether they're in it.</summary>
    public IReadOnlyList<MemberChoice> Members { get; }

    /// <summary>Whether members pass its posts on to each other (SPEC §11.3).</summary>
    [ObservableProperty]
    public partial bool Mesh { get; set; }

    partial void OnMeshChanged(bool value)
    {
        if (!_loading)
        {
            _ = _page.SetMeshAsync(Name, value);
        }
    }

    /// <summary>A member switched on or off.</summary>
    internal void Toggle(MemberChoice member)
    {
        if (!_loading)
        {
            _ = _page.SetMemberAsync(Name, member.Identity, member.IsMember);
        }
    }
}

/// <summary>A friend in an audience's member list, with the switch.</summary>
public sealed partial class MemberChoice : ObservableObject
{
    private readonly AudienceItem _audience;

    /// <summary>Creates the choice.</summary>
    public MemberChoice(AudienceItem audience, string identity, string name, bool isMember)
    {
        _audience = audience;
        Identity = identity;
        Name = name;
        IsMember = isMember;
    }

    /// <summary>The friend.</summary>
    public string Identity { get; }

    /// <summary>Their name.</summary>
    public string Name { get; }

    /// <summary>Whether they're in the audience.</summary>
    [ObservableProperty]
    public partial bool IsMember { get; set; }

    partial void OnIsMemberChanged(bool value)
    {
        _audience?.Toggle(this);
    }
}

/// <summary>The sync sheet (TODO 4.8): connection, last synced per friend, downloads, and warnings.</summary>
public sealed partial class SyncViewModel(PlatformServices services, IUiThread ui) : PageViewModel(services, ui)
{
    /// <inheritdoc />
    public override string Title => Strings.TitleSync;

    /// <summary>The overall state in a few words: "Synced", "Syncing", "Offline", "No relay".</summary>
    [ObservableProperty]
    public partial string Summary { get; set; } = Strings.Connecting;

    /// <summary>Friends and when each was last synced.</summary>
    public ObservableCollection<Friend> Friends { get; } = [];

    /// <summary>Downloads running now.</summary>
    public ObservableCollection<TransferProgress> Transfers { get; } = [];

    /// <summary>What sync set aside, and the paused friends.</summary>
    public ObservableCollection<SyncWarning> Warnings { get; } = [];

    /// <summary>Whether no relay is set (a warning, DESIGN.md §8).</summary>
    [ObservableProperty]
    public partial bool NoRelay { get; set; }

    /// <summary>Whether the folder's disk is nearly full (downloads will soon stop, SPEC §14).</summary>
    [ObservableProperty]
    public partial bool DiskLow { get; set; }

    /// <summary>The free space, in plain units ("3.2 GB free").</summary>
    [ObservableProperty]
    public partial string FreeSpace { get; set; } = string.Empty;

    /// <summary>Whether there are warnings (the indicator shows ⚠).</summary>
    [ObservableProperty]
    public partial bool HasWarnings { get; set; }

    /// <inheritdoc />
    public override async Task LoadAsync(CancellationToken cancellationToken)
    {
        FriendList? friends = null;
        TransferList? transfers = null;
        SyncWarningList? warnings = null;
        SettingsResponse? settings = null;
        Status? status = null;
        if (await RunLoadAsync(async () =>
        {
            status = await Daemon.GetStatusAsync(new GetStatusRequest(), cancellationToken: cancellationToken);
            friends = await Daemon.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: cancellationToken);
            transfers = await Daemon.ListTransfersAsync(new ListTransfersRequest(), cancellationToken: cancellationToken);
            warnings = await Daemon.ListSyncWarningsAsync(new ListSyncWarningsRequest(), cancellationToken: cancellationToken);
            settings = await Daemon.GetSettingsAsync(new GetSettingsRequest(), cancellationToken: cancellationToken);
        }))
        {
            Friends.Clear();
            foreach (Friend f in friends!.Friends)
            {
                Friends.Add(f);
            }

            Transfers.Clear();
            foreach (TransferProgress t in transfers!.Transfers)
            {
                Transfers.Add(t);
            }

            Warnings.Clear();
            foreach (SyncWarning w in warnings!.Warnings)
            {
                Warnings.Add(w);
            }

            NoRelay = settings!.Settings.FirstOrDefault(s => s.Key == "network.relays")?.Value.List?.Items.Count is null or 0;
            DiskLow = status!.DiskLow;
            FreeSpace = status.DiskFreeBytes > 0 ? Loc.Format(Strings.SpaceFree, Display.Size(status.DiskFreeBytes)) : string.Empty;
            HasWarnings = Warnings.Count > 0 || NoRelay || DiskLow;
            Summarize();
        }
    }

    /// <summary>Syncs now.</summary>
    [RelayCommand]
    public async Task SyncNowAsync()
    {
        if (await RunAsync(() => Daemon.SyncNowAsync(new SyncNowRequest()).ResponseAsync))
        {
            await LoadAsync(CancellationToken.None);
        }
    }

    /// <summary>Follows downloads and warnings from the event stream.</summary>
    public void OnEvent(DaemonEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Transfer is { } t)
        {
            TransferProgress? shown = Transfers.FirstOrDefault(x => x.Path == t.Path && x.FeedOwner == t.FeedOwner);
            if (shown is not null)
            {
                Transfers.Remove(shown);
            }

            if (t.State == TransferState.Active)
            {
                Transfers.Add(t);
            }

            Summarize();
        }
        else if (item.SyncWarning is { } w)
        {
            Warnings.Insert(0, w);
            HasWarnings = true;
        }
    }

    private void Summarize()
    {
        Summary = Services.Daemon.State != ConnectionState.Connected ? Strings.Offline
            : DiskLow ? Strings.DiskNearlyFull
            : NoRelay ? Strings.NoRelay
            : Transfers.Count == 1 ? Strings.SyncingOneFile
            : Transfers.Count > 1 ? Loc.Format(Strings.SyncingFiles, Transfers.Count)
            : Strings.Synced;
    }
}
