// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.App.Localization;
using System.Collections.ObjectModel;
using BitBook.App.Services;
using BitBook.Contracts.Daemon.V1;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BitBook.App.ViewModels;

/// <summary>Where an attachment stands (DESIGN.md §7.1).</summary>
public enum AttachmentState
{
    /// <summary>Not downloaded: over the automatic limit (tap to download).</summary>
    NotDownloaded,

    /// <summary>Downloading, with progress.</summary>
    Downloading,

    /// <summary>Downloaded, being checked.</summary>
    Verifying,

    /// <summary>Here and verified.</summary>
    Ready,

    /// <summary>The download failed (tap to retry).</summary>
    Failed,
}

/// <summary>One attachment of a post or message: its state machine (DESIGN.md §7.1) and what can be done with it.</summary>
public sealed partial class AttachmentViewModel : ObservableObject, IAsyncDisposable
{
    private readonly PlatformServices _services;
    private readonly IUiThread _ui;
    private MediaViewModel? _media;
    private bool _isPicture;

    /// <summary>Creates it from the daemon's description.</summary>
    public AttachmentViewModel(PlatformServices services, IUiThread ui, string feedOwner, string feed, AttachmentInfo info)
    {
        _services = services;
        _ui = ui;
        ArgumentNullException.ThrowIfNull(info);
        FeedOwner = feedOwner;
        Feed = feed;
        Path = info.Path;
        Mime = info.Mime;
        Size = info.Size;
        State = info.State switch
        {
            MediaState.Present => AttachmentState.Ready,
            MediaState.Downloading => AttachmentState.Downloading,
            MediaState.Failed => AttachmentState.Failed,
            _ => AttachmentState.NotDownloaded,
        };
    }

    /// <summary>The feed's owner (bech32m).</summary>
    public string FeedOwner { get; }

    /// <summary>The feed.</summary>
    public string Feed { get; }

    /// <summary>Its path in the feed.</summary>
    public string Path { get; }

    /// <summary>Its MIME type.</summary>
    public string Mime { get; }

    /// <summary>Its size in bytes.</summary>
    public ulong Size { get; }

    /// <summary>Its file name.</summary>
    public string FileName => System.IO.Path.GetFileName(Path);

    /// <summary>Whether it's an image (shown inline), a video or audio (played in the app, DESIGN.md §7).</summary>
    public bool IsImage => Mime.StartsWith("image/", StringComparison.Ordinal);

    /// <summary>Whether it's a video.</summary>
    public bool IsVideo => Mime.StartsWith("video/", StringComparison.Ordinal);

    /// <summary>Whether it's audio.</summary>
    public bool IsAudio => Mime.StartsWith("audio/", StringComparison.Ordinal);

    /// <summary>The state.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Label), nameof(IsReady), nameof(ShowPicture), nameof(ShowPlayer), nameof(ShowFileRow), nameof(Media), nameof(CanOpen), nameof(CanOnlyShow))]
    public partial AttachmentState State { get; set; }

    /// <summary>How far a download is (0 to 1).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Label))]
    public partial double Progress { get; set; }

    /// <summary>Where it comes from, while downloading ("from Anna, direct").</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Label))]
    public partial string Source { get; set; } = string.Empty;

    /// <summary>Its full path in the folder, once here.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPicture), nameof(ShowPlayer), nameof(ShowFileRow), nameof(Media), nameof(CanOpen), nameof(CanOnlyShow))]
    public partial string LocalPath { get; set; } = string.Empty;

    /// <summary>Whether it's here.</summary>
    public bool IsReady => State == AttachmentState.Ready;

    /// <summary>A picture that's here: shown inline, opened in the viewer when tapped. One that can't be shown gets the file's row.</summary>
    public bool ShowPicture => IsReady && IsImage && _isPicture;

    /// <summary>Whether it's here, and of a kind the system may open (<see cref="OpenRules"/>).</summary>
    public bool CanOpen => IsReady && OpenRules.MayOpen(Path);

    /// <summary>Whether it's here, but could be a program: BitBook only shows where it is.</summary>
    public bool CanOnlyShow => IsReady && !OpenRules.MayOpen(Path);

    /// <summary>Video or audio that's here, with an engine to play it: the in-app player (DESIGN.md §7).</summary>
    public bool ShowPlayer => Media is not null;

    /// <summary>Everything else: the row with the name, the state and its one action.</summary>
    public bool ShowFileRow => !ShowPicture && !ShowPlayer;

    /// <summary>The in-app player, once a video or audio file is here and an engine can play it; nothing plays until asked.</summary>
    public MediaViewModel? Media
    {
        get
        {
            if (_media is null && IsReady && LocalPath.Length > 0 && (IsVideo || IsAudio) && _services.Media is { IsAvailable: true } engine)
            {
                _media = new MediaViewModel(engine, _services.MediaHub, _ui, LocalPath, FileName, IsVideo);
            }

            return _media;
        }
    }

    /// <summary>A line for the media block: the name and size, or the progress, or what to do.</summary>
    public string Label => State switch
    {
        AttachmentState.NotDownloaded => Loc.Format(Strings.AttachmentNotDownloaded, FileName, Display.Size(Size)),
        AttachmentState.Downloading => Loc.Format(Strings.AttachmentDownloading, Display.Size((ulong)(Size * Progress)), Display.Size(Size)) + (Source.Length > 0 ? $" · {Source}" : string.Empty),
        AttachmentState.Verifying => Loc.Format(Strings.AttachmentChecking, FileName),
        AttachmentState.Failed => Loc.Format(Strings.AttachmentFailed, FileName),
        _ => Loc.Format(Strings.AttachmentReady, FileName, Display.Size(Size)),
    };

    // Before the change is announced: what shows depends on it.
    partial void OnLocalPathChanging(string value) => _isPicture = IsImage && value.Length > 0 && PictureFormat.IsPictureFile(value);

    /// <summary>Downloads it (the media policy left it for the user to ask for).</summary>
    [RelayCommand]
    public async Task DownloadAsync()
    {
        State = AttachmentState.Downloading;
        try
        {
            FetchMediaResponse done = await _services.Daemon.Client.FetchMediaAsync(new FetchMediaRequest { FeedOwner = FeedOwner, Feed = Feed, Path = Path });
            LocalPath = done.Path;
            State = AttachmentState.Ready;
        }
        catch (Grpc.Core.RpcException)
        {
            State = AttachmentState.Failed;
        }
    }

    /// <summary>
    /// Opens it: a picture in the viewer, video or audio in the app's player (when there's an engine), a document with the
    /// system. What could be a program is never opened, only shown in its folder.
    /// </summary>
    [RelayCommand]
    public Task OpenAsync()
    {
        if (LocalPath.Length == 0)
        {
            return Task.CompletedTask;
        }

        if (ShowPicture)
        {
            _services.MediaHub.ShowImage(new ImageViewerViewModel(LocalPath, FileName));
            return Task.CompletedTask;
        }

        if (Media is { } media)
        {
            media.Play();
            return Task.CompletedTask;
        }

        return CanOpen ? _services.Launcher.OpenFileAsync(LocalPath, CancellationToken.None) : _services.Launcher.ShowInFolderAsync(LocalPath, CancellationToken.None);
    }

    /// <summary>
    /// Releases its player when the list it's in is replaced, unless it's the one playing (the mini player keeps it until
    /// closed).
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_media is { } media && _services.MediaHub.NowPlaying != media)
        {
            await media.DisposeAsync().ConfigureAwait(true);
        }
    }

    /// <summary>Releases the players of <paramref name="attachments"/> (a list that was replaced).</summary>
    public static async Task ReleaseAsync(IEnumerable<AttachmentViewModel> attachments)
    {
        ArgumentNullException.ThrowIfNull(attachments);
        foreach (AttachmentViewModel a in attachments.ToList())
        {
            await a.DisposeAsync().ConfigureAwait(true);
        }
    }

    /// <summary>Follows a download's progress (TODO 3.7 transfer events).</summary>
    public void OnTransfer(TransferProgress t)
    {
        ArgumentNullException.ThrowIfNull(t);
        _ui.Post(() =>
        {
            Progress = t.BytesTotal == 0 ? 0 : (double)t.BytesDone / t.BytesTotal;
            Source = t.ProviderIdentity.Length > 0 || t.Provider.Length > 0
                ? Loc.Format(Strings.FromSource, Display.Abbreviate(t.ProviderIdentity.Length > 0 ? t.ProviderIdentity : t.Provider)) + (t.Connection == ConnectionKind.Relay ? $", {Strings.Relayed}" : t.Connection == ConnectionKind.Direct ? $", {Strings.Direct}" : string.Empty)
                : string.Empty;
            State = t.State switch
            {
                TransferState.Done => AttachmentState.Ready,
                TransferState.Failed => AttachmentState.Failed,
                _ => Progress >= 1 ? AttachmentState.Verifying : AttachmentState.Downloading,
            };
        });
    }
}

/// <summary>A comment under a post, with its writer's avatar.</summary>
/// <param name="Comment">The comment, as the daemon gives it.</param>
/// <param name="Avatar">The writer's photo or initials.</param>
public sealed record CommentRow(PostComment Comment, AvatarViewModel Avatar)
{
    /// <summary>Who wrote it.</summary>
    public string Author => Comment.AuthorName.Length > 0 ? Comment.AuthorName : Display.Abbreviate(Comment.Author);

    /// <summary>When, relative to now.</summary>
    public string When => Display.Relative(Display.TimeOf(Comment.Id), DateTimeOffset.UtcNow);

    /// <summary>Its text.</summary>
    public string Body => Comment.Body;
}

/// <summary>A post card (DESIGN.md §6): author, time, audience badge, body, media, counts, and what you can do.</summary>
public sealed partial class PostViewModel : ObservableObject
{
    /// <summary>The card's reaction; the post page offers more.</summary>
    private const string Heart = "❤";

    private readonly PlatformServices _services;

    /// <summary>Creates a card from the daemon's post.</summary>
    public PostViewModel(PlatformServices services, IUiThread ui, TimelinePost post, string self)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(post);
        Avatar = services.Avatars.For(post.Author, post.AuthorName);
        _services = services;
        Post = post;
        ReactionCount = post.Reactions;
        Reacted = post.OwnReactions.Contains(Heart);
        IsOwn = post.Author == self;
        Attachments = [.. post.AttachmentList.Select(a => new AttachmentViewModel(services, ui, post.FeedOwner, post.Feed, a))];
        string folder = services.Folder.Folder;
        foreach (AttachmentViewModel a in Attachments.Where(a => a.IsReady))
        {
            a.LocalPath = FolderPaths.FileInFeed(folder, self, post.FeedOwner, post.Feed, a.Path);
        }
    }

    /// <summary>The post as the daemon gave it.</summary>
    public TimelinePost Post { get; }

    /// <summary>The author's name.</summary>
    public string Author => Post.AuthorName.Length > 0 ? Post.AuthorName : Display.Abbreviate(Post.Author);

    /// <summary>The avatar's initials.</summary>
    public string Initials => Display.Initials(Author);

    /// <summary>The author's avatar: photo or initials (TODO 5.18).</summary>
    public AvatarViewModel Avatar { get; }

    /// <summary>When it was posted, relative to now.</summary>
    public string When => Display.Relative(Display.TimeOf(Post.Id), DateTimeOffset.UtcNow);

    /// <summary>Who can see it (DESIGN.md §1: every post shows its audience).</summary>
    public string Audience => Post.Feed switch
    {
        "main" => Strings.AudienceFriends,
        string f when f.StartsWith("aud-", StringComparison.Ordinal) => f["aud-".Length..],
        string f when f.StartsWith("chat-", StringComparison.Ordinal) => Strings.AudienceMessage,
        string f => f,
    };

    /// <summary>The text.</summary>
    public string Body => Post.Body;

    /// <summary>Whether it was edited.</summary>
    public bool Edited => Post.Edited;

    /// <summary>"via org.example.importer" when a plugin wrote it (SPEC §6.1 <c>generator</c>), else empty.</summary>
    public string Via => Post.Generator.Length > 0 ? Display.Via(Post.Generator) : string.Empty;

    /// <summary>Whether a plugin wrote it.</summary>
    public bool HasVia => Via.Length > 0;

    /// <summary>Whether it's yours (edit and delete).</summary>
    public bool IsOwn { get; }

    /// <summary>How many reactions it has.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReactions))]
    public partial uint ReactionCount { get; set; }

    /// <summary>Whether it has any reaction (no zero is shown).</summary>
    public bool HasReactions => ReactionCount > 0;

    /// <summary>Whether your heart is on it, from any of your devices: it's filled, and the next tap takes it back.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReactLabel))]
    public partial bool Reacted { get; set; }

    /// <summary>What the heart does, for screen readers and its tip.</summary>
    public string ReactLabel => Reacted ? Strings.TakeBackYourHeart : Strings.ReactWithLove;

    /// <summary>How many comments it has.</summary>
    public uint CommentCount => Post.Comments;

    /// <summary>Whether it has any comment.</summary>
    public bool HasComments => Post.Comments > 0;

    /// <summary>"Comments: 3", for screen readers.</summary>
    public string CommentsLabel => Loc.Format(Strings.CommentsCount, Post.Comments);

    /// <summary>
    /// Gives a heart or takes yours back. It shows at once; a daemon that can't take it now puts it back as it was, to
    /// try again. (The command can't run twice at a time.)
    /// </summary>
    [RelayCommand]
    public async Task ReactAsync()
    {
        bool give = !Reacted;
        Show(give);
        ReactRequest request = new() { PostAuthor = Post.Author, PostId = Post.Id, Reaction = Heart };
        try
        {
            if (give)
            {
                await _services.Daemon.Client.ReactAsync(request);
            }
            else
            {
                await _services.Daemon.Client.UnreactAsync(request);
            }
        }
        catch (Grpc.Core.RpcException)
        {
            Show(!give);
        }

        void Show(bool reacted)
        {
            Reacted = reacted;
            ReactionCount = reacted ? ReactionCount + 1 : ReactionCount > 0 ? ReactionCount - 1 : 0;
        }
    }

    /// <summary>Its attachments.</summary>
    public IReadOnlyList<AttachmentViewModel> Attachments { get; }

    /// <summary>Whether it has any.</summary>
    public bool HasAttachments => Attachments.Count > 0;
}

/// <summary>Where files are in the folder (SPEC §4.1), for opening a downloaded attachment.</summary>
public static class FolderPaths
{
    /// <summary>The full path of a file in a feed, as this folder's owner stores it.</summary>
    public static string FileInFeed(string folder, string self, string owner, string feed, string path)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(path);
        string directory = feed.StartsWith("chat-", StringComparison.Ordinal)
            ? owner == self ? Path.Combine("chats", feed["chat-".Length..], "out") : Path.Combine("chats", owner, "in")
            : owner == self ? Path.Combine("feeds", feed) : Path.Combine("feeds", "peers", owner, feed);
        return Path.Combine(folder, directory, path.Replace('/', Path.DirectorySeparatorChar));
    }
}

/// <summary>The timeline (TODO 4.6): newest first, chronological, with a "new posts" pill instead of jumping.</summary>
/// <param name="services">The platform services.</param>
/// <param name="ui">The UI thread.</param>
/// <param name="navigator">Opens a post.</param>
public sealed partial class TimelineViewModel(PlatformServices services, IUiThread ui, INavigator navigator) : PageViewModel(services, ui), IFollowsEvents
{
    /// <inheritdoc />
    public override string Title => Strings.TitleTimeline;

    /// <summary>The posts shown.</summary>
    public ObservableCollection<PostViewModel> Posts { get; } = [];

    /// <summary>Your avatar, in the "What's new?" bar.</summary>
    [ObservableProperty]
    public partial AvatarViewModel? Me { get; set; }

    /// <summary>Opens the composer (the "What's new?" bar).</summary>
    [RelayCommand]
    public void Compose() => navigator.Compose();

    /// <summary>New posts arrived since the list was loaded (the pill; tap to show them).</summary>
    [ObservableProperty]
    public partial bool HasNewPosts { get; set; }

    /// <summary>Whether the timeline is empty (the empty state).</summary>
    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    /// <summary>Whether older posts may follow (the last page was full): "Older posts" shows only then (DESIGN.md §5.1).</summary>
    [ObservableProperty]
    public partial bool HasOlder { get; set; }

    /// <summary>How many posts one page asks for.</summary>
    public const int PageSize = 50;

    /// <inheritdoc />
    public override async Task LoadAsync(CancellationToken cancellationToken)
    {
        string self = Services.Daemon.Status?.Identity ?? string.Empty;
        TimelineResponse? timeline = null;
        if (await RunLoadAsync(async () => timeline = await Daemon.TimelineAsync(new TimelineRequest { Limit = PageSize }, cancellationToken: cancellationToken)))
        {
            Me = self.Length > 0 ? Services.Avatars.For(self, string.Empty) : null;
            List<AttachmentViewModel> replaced = [.. Posts.SelectMany(p => p.Attachments)];
            Posts.Clear();
            foreach (TimelinePost post in timeline!.Posts)
            {
                Posts.Add(new PostViewModel(Services, Ui, post, self));
            }

            HasNewPosts = false;
            IsEmpty = Posts.Count == 0;
            HasOlder = timeline.Posts.Count >= PageSize;
            await AttachmentViewModel.ReleaseAsync(replaced);
            await MarkReadAsync(cancellationToken);
        }
    }

    /// <summary>Loads older posts below the last one shown.</summary>
    [RelayCommand]
    public async Task LoadMoreAsync()
    {
        if (Posts.Count == 0)
        {
            return;
        }

        string self = Services.Daemon.Status?.Identity ?? string.Empty;
        TimelineResponse? older = null;
        if (await RunAsync(async () => older = await Daemon.TimelineAsync(new TimelineRequest { Limit = PageSize, Before = Posts[^1].Post.Id })))
        {
            foreach (TimelinePost post in older!.Posts)
            {
                Posts.Add(new PostViewModel(Services, Ui, post, self));
            }

            HasOlder = older.Posts.Count >= PageSize;
        }
    }

    /// <summary>Shows the new posts (the pill).</summary>
    [RelayCommand]
    public Task RefreshAsync()
    {
        return LoadAsync(CancellationToken.None);
    }

    /// <summary>Opens a post with its comments.</summary>
    [RelayCommand]
    public void Open(PostViewModel post)
    {
        ArgumentNullException.ThrowIfNull(post);
        navigator.ShowDetail(new PostDetailViewModel(Services, Ui, navigator, post.Post.Author, post.Post.Id));
    }

    /// <inheritdoc />
    public void OnEvent(DaemonEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.FeedUpdated is { } updated && updated.Feed != "self" && !updated.Feed.StartsWith("chat-", StringComparison.Ordinal))
        {
            HasNewPosts = true;
        }

        if (item.Transfer is { } transfer)
        {
            foreach (AttachmentViewModel a in Posts.SelectMany(p => p.Attachments).Where(a => a.FeedOwner == transfer.FeedOwner && a.Feed == transfer.Feed && a.Path == transfer.Path))
            {
                a.OnTransfer(transfer);
            }
        }
    }

    /// <summary>What's shown is read: each friend's feed is marked read up to its newest post shown (SPEC §7.5).</summary>
    private async Task MarkReadAsync(CancellationToken cancellationToken)
    {
        string self = Services.Daemon.Status?.Identity ?? string.Empty;
        foreach (IGrouping<(string Owner, string Feed), PostViewModel> feed in Posts.Where(p => p.Post.FeedOwner != self).GroupBy(p => (p.Post.FeedOwner, p.Post.Feed)))
        {
            string newest = feed.Select(p => p.Post.Id).Order(StringComparer.Ordinal).Last();
            await RunAsync(() => Daemon.MarkReadAsync(new MarkReadRequest { FeedOwner = feed.Key.Owner, Feed = feed.Key.Feed, Upto = newest }, cancellationToken: cancellationToken).ResponseAsync);
        }
    }
}

/// <summary>A post with its comments and reactions (the detail), where you comment, react, edit or delete.</summary>
/// <param name="services">The platform services.</param>
/// <param name="ui">The UI thread.</param>
/// <param name="navigator">Closes the detail after a delete.</param>
/// <param name="author">The post's author.</param>
/// <param name="id">The post's ULID.</param>
public sealed partial class PostDetailViewModel(PlatformServices services, IUiThread ui, INavigator navigator, string author, string id) : PageViewModel(services, ui), IFollowsEvents
{
    /// <inheritdoc />
    public override string Title => Strings.TitlePost;

    /// <summary>The post.</summary>
    [ObservableProperty]
    public partial PostViewModel? Post { get; set; }

    /// <summary>Its comments, oldest first.</summary>
    public ObservableCollection<CommentRow> Comments { get; } = [];

    /// <summary>Its reactions: "👍 3".</summary>
    [ObservableProperty]
    public partial string Reactions { get; set; } = string.Empty;

    /// <summary>Whether your 👍 is on it: the button is on, and the next tap takes it back.</summary>
    [ObservableProperty]
    public partial bool Liked { get; set; }

    /// <summary>Whether your 😂 is on it.</summary>
    [ObservableProperty]
    public partial bool Laughed { get; set; }

    /// <summary>A comment being written.</summary>
    [ObservableProperty]
    public partial string NewComment { get; set; } = string.Empty;

    /// <summary>The post's text while editing it.</summary>
    [ObservableProperty]
    public partial string EditText { get; set; } = string.Empty;

    /// <summary>Whether the post is being edited.</summary>
    [ObservableProperty]
    public partial bool IsEditing { get; set; }

    /// <summary>What running plugins offer to do with a post (DESIGN.md §11: post actions).</summary>
    public ObservableCollection<ContributionInfo> PluginActions { get; } = [];

    /// <summary>Whether any plugin offers something.</summary>
    public bool HasPluginActions => PluginActions.Count > 0;

    /// <summary>Runs a plugin's action on this post; the plugin answers in plain words.</summary>
    [RelayCommand]
    public async Task RunPluginActionAsync(ContributionInfo action)
    {
        ArgumentNullException.ThrowIfNull(action);
        InvokePluginReply? reply = null;
        if (await RunAsync(async () => reply = await Daemon.InvokePluginAsync(new InvokePluginRequest { PluginId = action.PluginId, Command = action.Id, PostAuthor = author, PostId = id })))
        {
            if (reply!.Ok)
            {
                navigator.Notify(reply.Message.Length > 0 ? reply.Message : Strings.Done);
            }
            else
            {
                Error = reply.Message;
            }
        }
    }

    private async Task LoadPluginActionsAsync(CancellationToken cancellationToken)
    {
        try
        {
            ContributionList list = await Daemon.ListContributionsAsync(new ListContributionsRequest(), cancellationToken: cancellationToken);
            PluginActions.Clear();
            foreach (ContributionInfo action in list.Contributions.Where(c => c.Placement == "post-action"))
            {
                PluginActions.Add(action);
            }

            OnPropertyChanged(nameof(HasPluginActions));
        }
        catch (Grpc.Core.RpcException)
        {
            // No plugin actions: the post shows without them.
        }
    }

    /// <inheritdoc />
    public override async Task LoadAsync(CancellationToken cancellationToken)
    {
        string self = Services.Daemon.Status?.Identity ?? string.Empty;
        TimelinePost? post = null;
        CommentsResponse? comments = null;
        if (await RunLoadAsync(async () =>
        {
            post = await Daemon.GetRecordAsync(new GetRecordRequest { Author = author, Id = id }, cancellationToken: cancellationToken);
            comments = await Daemon.CommentsAsync(new CommentsRequest { PostAuthor = author, PostId = id }, cancellationToken: cancellationToken);
        }))
        {
            Post = new PostViewModel(Services, Ui, post!, self);
            Comments.Clear();
            foreach (PostComment comment in comments!.Comments)
            {
                Comments.Add(new CommentRow(comment, Services.Avatars.For(comment.Author, comment.AuthorName)));
            }

            Reactions = string.Join("   ", comments.Reactions.Select(r => $"{r.Reaction} {r.Count}"));
            _own = [.. comments.Reactions.Where(r => r.Own).Select(r => r.Reaction)];
            Liked = _own.Contains("👍");
            Laughed = _own.Contains("😂");
            await LoadPluginActionsAsync(cancellationToken);
        }
    }

    /// <summary>Sends the comment.</summary>
    [RelayCommand]
    public async Task CommentAsync()
    {
        string text = NewComment.Trim();
        if (text.Length > 0 && await RunAsync(() => Daemon.CommentAsync(new CommentRequest { PostAuthor = author, PostId = id, Body = text }).ResponseAsync))
        {
            // A comment shows once the post's author has copied it under the post (SPEC §6.4): at once on your own post,
            // otherwise when their device next syncs. The detail reloads when it arrives (OnEvent).
            NewComment = string.Empty;
            navigator.Notify(Strings.CommentSent);
            await LoadAsync(CancellationToken.None);
        }
    }

    private HashSet<string> _own = [];

    /// <summary>Reacts, or takes that reaction of yours back.</summary>
    [RelayCommand]
    public async Task ReactAsync(string reaction)
    {
        ReactRequest request = new() { PostAuthor = author, PostId = id, Reaction = reaction };
        if (await RunAsync(async () =>
        {
            if (_own.Contains(reaction))
            {
                await Daemon.UnreactAsync(request);
            }
            else
            {
                await Daemon.ReactAsync(request);
            }
        }))
        {
            await LoadAsync(CancellationToken.None);
        }
    }

    /// <summary>Starts editing your post.</summary>
    [RelayCommand]
    public void StartEdit()
    {
        EditText = Post?.Body ?? string.Empty;
        IsEditing = true;
    }

    /// <summary>Saves the edit (attachments kept).</summary>
    [RelayCommand]
    public async Task SaveEditAsync()
    {
        EditRecordRequest request = new() { Id = id, Body = EditText };
        request.KeepAttachments.AddRange(Post?.Attachments.Select(a => a.Path) ?? []);
        if (await RunAsync(() => Daemon.EditRecordAsync(request).ResponseAsync))
        {
            IsEditing = false;
            await LoadAsync(CancellationToken.None);
        }
    }

    /// <summary>Deletes your post (friends remove it too).</summary>
    [RelayCommand]
    public async Task DeleteAsync()
    {
        if (await RunAsync(() => Daemon.DeleteRecordAsync(new DeleteRecordRequest { Id = id }).ResponseAsync))
        {
            navigator.CloseDetail();
            navigator.Notify(Strings.Deleted);
        }
    }

    /// <inheritdoc />
    public void OnEvent(DaemonEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.FeedUpdated is { } updated
            && ((updated.Owner == author && !updated.Feed.StartsWith("chat-", StringComparison.Ordinal)) || updated.Feed == $"chat-{author}"))
        {
            // New comments, reactions or an edit under this post; or your own to a friend's, which start in your outbox.
            _ = LoadAsync(CancellationToken.None);
        }

        if (item.Transfer is { } transfer && Post is { } post)
        {
            foreach (AttachmentViewModel a in post.Attachments.Where(a => a.Path == transfer.Path && a.FeedOwner == transfer.FeedOwner))
            {
                a.OnTransfer(transfer);
            }
        }
    }
}

/// <summary>An audience to post to (the audience selector's chips, DESIGN.md §6).</summary>
/// <param name="Name">The feed name: main or aud-….</param>
/// <param name="Label">How it reads: "Friends", "close".</param>
/// <param name="Members">How many friends are in it.</param>
public sealed record AudienceChoice(string Name, string Label, int Members);

/// <summary>The composer (DESIGN.md §6): text, attachments, and the audience, which is required.</summary>
/// <param name="services">The platform services.</param>
/// <param name="ui">The UI thread.</param>
/// <param name="navigator">Closes the composer when posted.</param>
public sealed partial class ComposeViewModel(PlatformServices services, IUiThread ui, INavigator navigator) : PageViewModel(services, ui)
{
    /// <summary>The audience last posted to: the composer starts with it (DESIGN.md §6).</summary>
    private static string _lastAudience = "main";

    /// <inheritdoc />
    public override string Title => Strings.TitleNewPost;

    /// <summary>The text.</summary>
    [ObservableProperty]
    public partial string Body { get; set; } = string.Empty;

    /// <summary>Files to attach (local paths).</summary>
    public ObservableCollection<string> Files { get; } = [];

    /// <summary>The audiences to choose from.</summary>
    public ObservableCollection<AudienceChoice> Audiences { get; } = [];

    /// <summary>The chosen audience.</summary>
    [ObservableProperty]
    public partial AudienceChoice? Audience { get; set; }

    /// <inheritdoc />
    public override async Task LoadAsync(CancellationToken cancellationToken)
    {
        AudienceList? list = null;
        if (await RunLoadAsync(async () => list = await Daemon.ListAudiencesAsync(new ListAudiencesRequest(), cancellationToken: cancellationToken)))
        {
            Audiences.Clear();
            foreach (AudienceInfo a in list!.Audiences)
            {
                Audiences.Add(new AudienceChoice(a.Name, a.Name == "main" ? Strings.AudienceFriends : a.Name.StartsWith("aud-", StringComparison.Ordinal) ? a.Name["aud-".Length..] : a.Name, a.Members.Count));
            }

            if (Audiences.All(a => a.Name != "main"))
            {
                Audiences.Insert(0, new AudienceChoice("main", Strings.AudienceFriends, 0));
            }

            Audience = Audiences.FirstOrDefault(a => a.Name == _lastAudience) ?? Audiences[0];
        }
    }

    /// <summary>Adds files.</summary>
    [RelayCommand]
    public async Task AttachAsync()
    {
        foreach (string file in await Services.Files.PickFilesAsync(Strings.AttachTitle, multiple: true, CancellationToken.None))
        {
            Files.Add(file);
        }
    }

    /// <summary>Removes a file.</summary>
    [RelayCommand]
    public void Remove(string file)
    {
        Files.Remove(file);
    }

    /// <summary>Posts.</summary>
    [RelayCommand]
    public async Task PostAsync()
    {
        if (Body.Trim().Length == 0 && Files.Count == 0)
        {
            Error = Strings.WriteOrAttach;
            return;
        }

        string audience = Audience?.Name ?? "main";
        CreatePostRequest request = new() { Body = Body.Trim(), Audience = audience };
        request.AttachmentFiles.AddRange(Files);
        if (await RunAsync(() => Daemon.CreatePostAsync(request).ResponseAsync))
        {
            _lastAudience = audience;
            navigator.CloseDetail();
            navigator.Notify(Strings.Posted);
        }
    }
}
