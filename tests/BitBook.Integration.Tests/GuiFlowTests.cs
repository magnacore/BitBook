// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.App.Services;
using BitBook.App.Tests;
using BitBook.App.ViewModels;
using BitBook.Contracts;
using BitBook.Contracts.Daemon.V1;
using BitBook.Daemon.Tests;

namespace BitBook.Integration.Tests;

/// <summary>
/// The GUI's flows end to end (TODO 4.4–4.9): the real view models and the real <see cref="DaemonConnection"/> on real
/// daemons, doing what a person does on each screen. Only the platform (camera, pickers, clipboard) is faked.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed partial class GuiFlowTests : IAsyncLifetime
{
    private const string Relay = "https://relay.example.org";
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public Task ANewPersonIsWalkedFromNothingToTheirTimeline() => UiLoop.RunAsync(ANewPersonIsWalkedFromNothingToTheirTimelineAsync);

    private async Task ANewPersonIsWalkedFromNothingToTheirTimelineAsync(UiLoop ui)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using Gui ann = new(await _world.StartAsync("ann"), ui);
        OnboardingViewModel onboarding = await ann.GateAsync<OnboardingViewModel>();

        onboarding.Choose(OnboardingStep.Create);
        (onboarding.Name, onboarding.DeviceName, onboarding.Passphrase, onboarding.PassphraseAgain) = ("Ann", "Laptop", "my pass", "my pas");
        await onboarding.CreateAsync();
        Assert.Equal("The two passphrases differ.", onboarding.Error);
        onboarding.PassphraseAgain = "my pass";
        await onboarding.CreateAsync();
        Assert.Equal(OnboardingStep.ShowPhrase, onboarding.Step);
        string[] phrase = onboarding.RecoveryPhrase.Split(' ');
        Assert.Equal(24, phrase.Length);
        Assert.Empty(onboarding.Passphrase);

        // The daemon runs already, but the phrase, the relay and the first invite come first.
        await World.EventuallyAsync(() => Task.FromResult(ann.Connection.Status?.State == DaemonState.Running), ct);
        Assert.True(ann.Shell.IsGate);

        // Three random words prove it was written down; wrong ones show the phrase again.
        onboarding.PhraseWritten();
        Assert.Empty(onboarding.RecoveryPhrase);
        onboarding.ConfirmWords = "not the words";
        onboarding.ConfirmPhrase();
        Assert.Equal((OnboardingStep.ShowPhrase, string.Join(' ', phrase)), (onboarding.Step, onboarding.RecoveryPhrase));
        onboarding.PhraseWritten();
        onboarding.ConfirmWords = string.Join(' ', Positions(onboarding.ConfirmPrompt).Select(p => phrase[p - 1].ToUpperInvariant()));
        onboarding.ConfirmPhrase();
        Assert.Equal(OnboardingStep.Relay, onboarding.Step);

        // The relay is required, https only, and shared with every own device.
        onboarding.Relay = "http://relay.example.org";
        await onboarding.SaveRelayAsync();
        Assert.Contains("https://", onboarding.Error, StringComparison.Ordinal);
        onboarding.Relay = Relay;
        await onboarding.SaveRelayAsync();
        Assert.Equal(OnboardingStep.TrustNetwork, onboarding.Step);
        await onboarding.TrustNetworkAsync(true);
        Assert.Equal(OnboardingStep.FirstInvite, onboarding.Step);
        SettingsResponse settings = await ann.Daemon.Client.GetSettingsAsync(new GetSettingsRequest(), cancellationToken: ct);
        Assert.Equal([Relay], settings.Settings.Single(s => s.Key == "network.relays").Value.List.Items);
        Assert.Equal("always", settings.Settings.Single(s => s.Key == "network.mdns").Value.Text);

        await onboarding.MakeInviteAsync();
        Assert.StartsWith("bitbook:invite?", onboarding.FirstInviteUri, StringComparison.Ordinal);
        onboarding.Finish();
        await World.EventuallyAsync(() => Task.FromResult(ann.Shell.IsMain && ann.Shell.Page is TimelineViewModel), ct);
        Assert.Equal("Welcome to BitBook", ann.Shell.Snackbar);
    }

    [Fact]
    public Task ASecondDeviceJoinsThroughThePairingCodeAndAFriendBringsARestoreBack() => UiLoop.RunAsync(ASecondDeviceJoinsThroughThePairingCodeAndAFriendBringsARestoreBackAsync);

    private async Task ASecondDeviceJoinsThroughThePairingCodeAndAFriendBringsARestoreBackAsync(UiLoop ui)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, _) = await _world.PersonAsync("ann", "Ann");
        await using Gui annDesktop = new(desktop, ui);
        await annDesktop.MainAsync();

        // The new laptop shows its pairing code; the desktop's Devices page adds it once both show the same code.
        await using Gui laptop = new(await _world.StartAsync("ann-laptop"), ui);
        OnboardingViewModel joining = await laptop.GateAsync<OnboardingViewModel>();
        joining.Choose(OnboardingStep.Join);
        (joining.DeviceName, joining.Passphrase, joining.PassphraseAgain) = ("Laptop", "laptop pass", "laptop pass");
        await joining.StartJoinAsync();
        Assert.Equal(OnboardingStep.Pairing, joining.Step);
        Assert.StartsWith("bitbook:pair?", joining.PairingUri, StringComparison.Ordinal);

        DevicesViewModel devices = new(annDesktop.Services, annDesktop.Ui, annDesktop.Shell);
        await devices.LoadAsync(ct);
        Assert.Single(devices.Devices);
        annDesktop.Platform.Camera = joining.PairingUri;
        await devices.ScanAsync();
        Assert.Equal("Laptop", devices.Preview?.Name);
        devices.Passphrase = World.Passphrase;
        Task adding = devices.AddAsync();
        await World.EventuallyAsync(() => Task.FromResult(joining.PairingCode.Length > 0), ct);
        Assert.Equal(devices.Preview?.Code, joining.PairingCode);
        await joining.ConfirmPairingAsync(true);
        await adding;
        Assert.Empty(devices.Error);
        Assert.Equal(2, devices.Devices.Count);
        await laptop.MainAsync();

        // A lost laptop's replacement: restored from the phrase, then brought back by a friend's invite.
        (RunningDaemon bob, _) = await _world.PersonAsync("bob", "Bob");
        await World.MakeFriendsAsync(desktop, bob, await bob.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct), ct);
        await using Gui fresh = new(await _world.StartAsync("ann-new"), ui);
        OnboardingViewModel restoring = await fresh.GateAsync<OnboardingViewModel>();
        restoring.Choose(OnboardingStep.Restore);
        (restoring.RecoveryPhrase, restoring.DeviceName, restoring.Passphrase, restoring.PassphraseAgain) = (_world.PhraseOf("ann"), "New laptop", "new pass", "new pass");
        await restoring.RestoreAsync();
        Assert.Empty(restoring.Error);

        // The same onboarding stays on screen through the daemon's states, and moves to its last step.
        await World.EventuallyAsync(() => Task.FromResult(restoring.Step == OnboardingStep.Recover), ct, TimeSpan.FromSeconds(30));
        Assert.Same(restoring, fresh.Shell.Gate);
        fresh.Platform.Camera = (await bob.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct)).Uri;
        await restoring.ScanInviteAsync();
        restoring.Passphrase = "new pass";
        await restoring.RecoverAsync();
        Assert.Empty(restoring.Error);
        await fresh.MainAsync(TimeSpan.FromSeconds(60));

        // The restored account offers to revoke the devices that were lost (SPEC §3.6 step 2): here, the laptop.
        DevicesViewModel afterRestore = Assert.IsType<DevicesViewModel>(fresh.Shell.Detail);
        Assert.True(afterRestore.AfterRestore);
        await World.EventuallyAsync(() => Task.FromResult(afterRestore.Devices.Count == 3), ct);
        afterRestore.Passphrase = "new pass";
        await afterRestore.RevokeAsync(afterRestore.Devices.Single(d => d.Name == "Laptop"));
        Assert.Empty(afterRestore.Error);
        Assert.True(afterRestore.Devices.Single(d => d.Name == "Laptop").Revoked);
    }

    [Fact]
    public Task FriendsMeetPostCommentReactEditDeleteAndChat() => UiLoop.RunAsync(FriendsMeetPostCommentReactEditDeleteAndChatAsync);

    private async Task FriendsMeetPostCommentReactEditDeleteAndChatAsync(UiLoop ui)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon annDaemon, _) = await _world.PersonAsync("ann", "Ann");
        (RunningDaemon bobDaemon, _) = await _world.PersonAsync("bob", "Bob");
        await using Gui ann = new(annDaemon, ui);
        await using Gui bob = new(bobDaemon, ui);
        await ann.MainAsync();
        await bob.MainAsync();

        // Friends (4.5): Ann shows her code, Bob pastes it, Ann approves the request once the codes match.
        ann.Shell.Navigate(Destination.Friends);
        FriendsViewModel annFriends = Assert.IsType<FriendsViewModel>(ann.Shell.Page);
        annFriends.ShowInvite();
        InviteViewModel invite = Assert.IsType<InviteViewModel>(ann.Shell.Detail);
        await World.EventuallyAsync(() => Task.FromResult(invite.Uri.Length > 0), ct);
        await invite.CopyAsync();
        bob.Platform.Clip = ann.Platform.Clip;
        bob.Shell.Navigate(Destination.Friends);
        FriendsViewModel bobFriends = Assert.IsType<FriendsViewModel>(bob.Shell.Page);
        bobFriends.AddFriend();
        AddFriendViewModel adding = Assert.IsType<AddFriendViewModel>(bob.Shell.Detail);
        await adding.PasteAsync();
        await adding.SendAsync();
        Assert.Matches("^[0-9]{3} ?[0-9]{3}$", adding.Code);
        await World.EventuallyAsync(() => Task.FromResult(annFriends.Requests.Count == 1), ct);
        Assert.Equal(adding.Code, annFriends.Requests[0].Code);
        await annFriends.ApproveAsync(annFriends.Requests[0]);
        await World.EventuallyAsync(() => Task.FromResult(bobFriends.Friends.Any(f => f.Name == "Ann")), ct, TimeSpan.FromSeconds(30));
        Assert.Contains(annFriends.Friends, f => f.Name == "Bob");

        // An audience with Bob in it.
        annFriends.ShowAudiences();
        AudiencesViewModel audiences = Assert.IsType<AudiencesViewModel>(ann.Shell.Detail);
        await World.EventuallyAsync(() => Task.FromResult(audiences.Friends.Count == 1), ct);
        audiences.NewName = "Close";
        await audiences.CreateAsync();
        Assert.Contains(audiences.Audiences, a => a.Name == "aud-close");
        // Bob's switch in "close", as the page shows it.
        audiences.Audiences.Single(a => a.Name == "aud-close").Members.Single().IsMember = true;
        await World.EventuallyAsync(() => Task.FromResult(audiences.Audiences.Single(a => a.Name == "aud-close").Info.Members.Count == 1), ct);
        Assert.True(audiences.Audiences.Single(a => a.Name == "aud-close").Members.Single().IsMember);
        Assert.False(audiences.Audiences.Single(a => a.Name == "main").CanEdit);

        // Posts (4.6): the composer remembers no audience it wasn't told; Ann posts a photo to "close".
        ann.Shell.Compose();
        ComposeViewModel compose = Assert.IsType<ComposeViewModel>(ann.Shell.Detail);
        await World.EventuallyAsync(() => Task.FromResult(compose.Audiences.Count == 2), ct);
        await compose.PostAsync();
        Assert.Equal("Write something, or attach a file.", compose.Error);
        string photo = Path.Combine(_world.Root, "lake.jpg");
        await File.WriteAllBytesAsync(photo, [0xFF, 0xD8, 0xFF, 0xE0, .. new byte[4096]], ct);
        ann.Platform.Picked.Add(photo);
        await compose.AttachAsync();
        compose.Body = "Back from the lake.";
        compose.Audience = compose.Audiences.Single(a => a.Label == "close");
        await compose.PostAsync();
        Assert.Empty(compose.Error);
        Assert.Null(ann.Shell.Detail);

        // Bob sees it arrive, opens it, fetches the photo, comments and reacts.
        bob.Shell.Navigate(Destination.Timeline);
        TimelineViewModel bobTimeline = Assert.IsType<TimelineViewModel>(bob.Shell.Page);
        await World.EventuallyAsync(
            async () =>
            {
                await bobTimeline.RefreshAsync();
                return bobTimeline.Posts.Any(p => p.Body == "Back from the lake.");
            },
            ct,
            TimeSpan.FromSeconds(30));
        PostViewModel card = bobTimeline.Posts.Single(p => p.Body == "Back from the lake.");
        Assert.Equal(("Ann", "close", false), (card.Author, card.Audience, card.IsOwn));
        AttachmentViewModel attachment = Assert.Single(card.Attachments);
        await attachment.DownloadAsync();
        Assert.Equal(AttachmentState.Ready, attachment.State);
        Assert.True(File.Exists(attachment.LocalPath));

        bobTimeline.Open(card);
        PostDetailViewModel bobDetail = Assert.IsType<PostDetailViewModel>(bob.Shell.Detail);
        await World.EventuallyAsync(() => Task.FromResult(bobDetail.Post is not null), ct);
        bobDetail.NewComment = "Brr!";
        await bobDetail.CommentAsync();
        Assert.Equal("Comment sent", bob.Shell.Snackbar);
        await bobDetail.ReactAsync("❤");

        // They show once Ann's device has copied them under her post (SPEC §6.4); the open detail follows.
        await World.EventuallyAsync(() => Task.FromResult(bobDetail.Comments.Count == 1 && bobDetail.Reactions.Contains("❤ 1", StringComparison.Ordinal)), ct, TimeSpan.FromSeconds(30));
        Assert.Equal("Brr!", bobDetail.Comments[0].Body.TrimEnd('\n'));

        // Ann sees the comment on her post, edits it, then deletes it; Bob's copy goes too.
        ann.Shell.Navigate(Destination.Timeline);
        TimelineViewModel annTimeline = Assert.IsType<TimelineViewModel>(ann.Shell.Page);
        await annTimeline.RefreshAsync();
        annTimeline.Open(annTimeline.Posts.Single(p => p.IsOwn && p.Body == "Back from the lake."));
        PostDetailViewModel annDetail = Assert.IsType<PostDetailViewModel>(ann.Shell.Detail);
        await World.EventuallyAsync(
            async () =>
            {
                await annDetail.LoadAsync(ct);
                return annDetail.Comments.Count == 1;
            },
            ct,
            TimeSpan.FromSeconds(30));
        annDetail.StartEdit();
        annDetail.EditText = "Back from the lake. Freezing!";
        await annDetail.SaveEditAsync();
        Assert.Empty(annDetail.Error);
        Assert.False(annDetail.IsEditing);

        // The index follows the folder a moment later, and the open detail with it.
        await World.EventuallyAsync(() => Task.FromResult(annDetail.Post?.Body == "Back from the lake. Freezing!" && annDetail.Post.Edited), ct);
        Assert.Single(annDetail.Post!.Attachments);
        await annDetail.DeleteAsync();
        Assert.Null(ann.Shell.Detail);
        await World.EventuallyAsync(
            async () =>
            {
                await bobTimeline.RefreshAsync();
                return bobTimeline.Posts.All(p => !p.Body.StartsWith("Back from the lake", StringComparison.Ordinal));
            },
            ct,
            TimeSpan.FromSeconds(30));

        // Chats (4.7): Ann writes; Bob's list shows it unread until he opens the conversation.
        ann.Shell.Navigate(Destination.Chats);
        ChatsViewModel annChats = Assert.IsType<ChatsViewModel>(ann.Shell.Page);
        await World.EventuallyAsync(() => Task.FromResult(annChats.Conversations.Count == 1), ct);
        annChats.Open(annChats.Conversations[0]);
        ConversationViewModel annConversation = Assert.IsType<ConversationViewModel>(ann.Shell.Detail);
        string menu = Path.Combine(_world.Root, "menu.jpg");
        await File.WriteAllBytesAsync(menu, [0xFF, 0xD8, 0xFF, 0xE1, .. new byte[2048]], ct);
        ann.Platform.Picked.Clear();
        ann.Platform.Picked.Add(menu);
        await annConversation.AttachAsync();
        annConversation.Draft = "Coffee tomorrow?";
        await annConversation.SendAsync();
        Assert.Empty(annConversation.Draft);
        Assert.Empty(annConversation.Files);
        await World.EventuallyAsync(() => Task.FromResult(annConversation.Messages.Count == 1 && annConversation.Messages[0].IsOwn), ct);
        Assert.Equal(AttachmentState.Ready, Assert.Single(annConversation.Messages[0].Attachments).State);

        bob.Shell.Navigate(Destination.Chats);
        ChatsViewModel bobChats = Assert.IsType<ChatsViewModel>(bob.Shell.Page);
        await World.EventuallyAsync(
            async () =>
            {
                await bobChats.LoadAsync(ct);
                return bobChats.Conversations.SingleOrDefault()?.Unread == 1;
            },
            ct,
            TimeSpan.FromSeconds(30));
        bobChats.Open(bobChats.Conversations[0]);
        ConversationViewModel bobConversation = Assert.IsType<ConversationViewModel>(bob.Shell.Detail);
        await World.EventuallyAsync(() => Task.FromResult(bobConversation.Messages.Count == 1), ct);
        Assert.Equal(("Coffee tomorrow?", false), (bobConversation.Messages[0].Message.Body.TrimEnd('\n'), bobConversation.Messages[0].IsOwn));
        AttachmentViewModel menuAtBob = Assert.Single(bobConversation.Messages[0].Attachments);
        if (menuAtBob.State != AttachmentState.Ready)
        {
            await menuAtBob.DownloadAsync();
        }

        Assert.Equal(AttachmentState.Ready, menuAtBob.State);
        await World.EventuallyAsync(() => Task.FromResult(bobChats.Conversations.Count == 1 && bobChats.Conversations[0].Unread == 0), ct);

        // Sync (4.8): when each friend was last synced, and the missing relay.
        await bob.Shell.Sync.LoadAsync(ct);
        Assert.Contains(bob.Shell.Sync.Friends, f => f.Name == "Ann" && f.LastSynced.Length > 0);
        Assert.True(bob.Shell.Sync.NoRelay);
        Assert.True(bob.Shell.Sync.HasWarnings);
        await bob.Shell.Sync.SyncNowAsync();
        Assert.Empty(bob.Shell.Sync.Error);

        // Unfriend and block, then unblock.
        await bobFriends.LoadAsync(ct);
        await bobFriends.BlockAsync(bobFriends.Friends.Single(f => f.Name == "Ann"));
        Assert.Single(bobFriends.Blocked);
        await bobFriends.UnblockAsync(bobFriends.Blocked[0]);
        Assert.Empty(bobFriends.Blocked);
    }

    [Fact]
    public Task SettingsProfileBackupAndPassphraseChangeFromTheMePage() => UiLoop.RunAsync(SettingsProfileBackupAndPassphraseChangeFromTheMePageAsync);

    private async Task SettingsProfileBackupAndPassphraseChangeFromTheMePageAsync(UiLoop ui)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon daemon, _) = await _world.PersonAsync("ann", "Ann");
        await using Gui ann = new(daemon, ui);
        await ann.MainAsync();
        ann.Shell.Navigate(Destination.Me);
        MeViewModel me = Assert.IsType<MeViewModel>(ann.Shell.Page);
        await World.EventuallyAsync(
            async () =>
            {
                await me.LoadAsync(ct);
                return me.Name == "Ann";
            },
            ct);
        me.Bio = "Lakes and coffee.";
        await me.SaveProfileAsync();
        await World.EventuallyAsync(async () => (await daemon.Client.GetProfileAsync(new GetProfileRequest { Identity = me.Identity }, cancellationToken: ct)).Bio == "Lakes and coffee.", ct);

        me.ShowSettings();
        SettingsViewModel settings = Assert.IsType<SettingsViewModel>(ann.Shell.Detail);
        await World.EventuallyAsync(() => Task.FromResult(settings.Settings.Count == 17), ct);
        SettingItem months = settings.Settings.Single(s => s.Key == "retention.months");
        months.Text = "0";
        await settings.SaveAsync(months);
        Assert.Contains("1 to 1200", settings.Error, StringComparison.Ordinal);
        months.Text = "12";
        await settings.SaveAsync(months);
        Assert.Equal("Saved", ann.Shell.Snackbar);

        // The theme: a choice, shared, applied by the shell at once.
        SettingItem theme = settings.Settings.Single(s => s.Key == "ui.theme");
        Assert.Equal(["system", "light", "dark"], theme.Choices);
        theme.Text = "dark";
        await settings.SaveAsync(theme);
        await World.EventuallyAsync(() => Task.FromResult(ann.Shell.ThemeSetting == "dark"), ct);

        string backup = Path.Combine(_world.Root, "backup");
        ann.Platform.Picked.Add(backup);
        await settings.ExportAsync();
        Assert.Empty(settings.Error);
        Assert.True(File.Exists(Path.Combine(backup, "bitbook.toml")));
        Assert.False(Directory.Exists(Path.Combine(backup, "identity")));

        (settings.CurrentPassphrase, settings.NewPassphrase) = ("wrong", "a new one");
        await settings.ChangePassphraseAsync();
        Assert.NotEmpty(settings.Error);
        (settings.CurrentPassphrase, settings.NewPassphrase) = (World.Passphrase, "a new one");
        await settings.ChangePassphraseAsync();
        Assert.Empty(settings.Error);

        // Locked, the unlock screen takes the new passphrase.
        await daemon.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        UnlockViewModel unlock = await ann.GateAsync<UnlockViewModel>();
        unlock.Passphrase = World.Passphrase;
        await unlock.UnlockAsync();
        Assert.NotEmpty(unlock.Error);
        unlock.Passphrase = "a new one";
        await unlock.UnlockAsync();
        await ann.MainAsync();
    }

    [Fact]
    public Task AMovedFolderIsConfirmedFromThePrompt() => UiLoop.RunAsync(AMovedFolderIsConfirmedFromThePromptAsync);

    private async Task AMovedFolderIsConfirmedFromThePromptAsync(UiLoop ui)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon daemon, _) = await _world.PersonAsync("ann", "Ann");
        await _world.StopAsync(daemon);
        await using Gui ann = new(await _world.StartAsync("ann", machine: "another-computer"), ui);

        // Unlocking finds the folder on another computer, and the prompt replaces the unlock screen (SPEC §3.7).
        UnlockViewModel unlock = await ann.GateAsync<UnlockViewModel>();
        unlock.Passphrase = World.Passphrase;
        await unlock.UnlockAsync();
        MoveOrCopyViewModel prompt = await ann.GateAsync<MoveOrCopyViewModel>();
        Assert.False(prompt.IsDuplicate);
        prompt.Passphrase = World.Passphrase;
        await prompt.MovedAsync();
        Assert.Empty(prompt.Error);
        await World.EventuallyAsync(async () => (await ann.Daemon.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State is DaemonState.Locked or DaemonState.Running, ct);
    }

    private static IEnumerable<int> Positions(string prompt)
    {
        return prompt["Words ".Length..].Split(", ").Select(int.Parse);
    }

    /// <summary>A person's GUI on a daemon: the real connection and shell, a fake platform.</summary>
    private sealed class Gui : IAsyncDisposable
    {
        public Gui(RunningDaemon daemon, UiLoop ui)
        {
            Ui = ui;
            Daemon = daemon;
            Connection = new DaemonConnection(DaemonChannel.Create(daemon.Options.SocketPath), startDaemon: null);
            Platform.Folder = daemon.Options.Folder;
            Services = new PlatformServices(Connection, Platform, Platform, Platform, Platform, Platform, Platform, Platform);
            Shell = new ShellViewModel(Services, Ui);
            Connection.Start();
        }

        public RunningDaemon Daemon { get; }

        public DaemonConnection Connection { get; }

        public FakePlatform Platform { get; } = new();

        public UiLoop Ui { get; }

        public PlatformServices Services { get; }

        public ShellViewModel Shell { get; }

        /// <summary>Waits for the shell to show a gate of type <typeparamref name="T"/>.</summary>
        public async Task<T> GateAsync<T>()
            where T : PageViewModel
        {
            await World.EventuallyAsync(() => Task.FromResult(Shell.Gate is T), TestContext.Current.CancellationToken, TimeSpan.FromSeconds(30));
            return (T)Shell.Gate!;
        }

        /// <summary>Waits for the app itself (the daemon runs, no gate).</summary>
        public Task MainAsync(TimeSpan? within = null)
        {
            return World.EventuallyAsync(() => Task.FromResult(Shell.IsMain && Shell.Page is not null), TestContext.Current.CancellationToken, within);
        }

        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }

    /// <summary>
    /// A UI thread, as the app has one: a single thread running posted work in order, installed as the test's
    /// synchronization context, so the test and every view-model continuation run on it, never two at once.
    /// </summary>
    private sealed class UiLoop : SynchronizationContext, IUiThread, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Work, object? State)> _queue = [];
        private readonly Thread _thread;
        private readonly Lock _closing = new();
        private bool _closed;

        private UiLoop()
        {
            _thread = new Thread(() =>
            {
                SetSynchronizationContext(this);
                // The loop ends once no more work can come (Dispose), after the work already queued.
                foreach ((SendOrPostCallback work, object? state) in _queue.GetConsumingEnumerable())
                {
                    work(state);
                }
            })
            {
                IsBackground = true,
                Name = "ui",
            };
            _thread.Start();
        }

        /// <summary>Runs a test body on a new loop (the test's UI thread), and stops the loop when it ends.</summary>
        public static async Task RunAsync(Func<UiLoop, Task> body)
        {
            using UiLoop loop = new();
            TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            loop.Post(() => _ = RunBodyAsync());
            await done.Task.ConfigureAwait(false);

            async Task RunBodyAsync()
            {
                try
                {
                    await body(loop);
                    done.SetResult();
                }
                catch (Exception e)
                {
                    done.SetException(e);
                }
            }
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_closing)
            {
                // Work posted after the test ended (a late daemon event) is dropped, as a closed window would.
                if (!_closed)
                {
                    _queue.Add((d, state));
                }
            }
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            if (Environment.CurrentManagedThreadId == _thread.ManagedThreadId)
            {
                d(state);
                return;
            }

            using ManualResetEventSlim done = new();
            Post(
                _ =>
                {
                    d(state);
                    done.Set();
                },
                null);
            done.Wait();
        }

        public void Post(Action action) => Post(_ => action(), null);

        public void Dispose()
        {
            lock (_closing)
            {
                _closed = true;
                _queue.CompleteAdding();
            }

            _thread.Join();
            _queue.Dispose();
        }
    }
}
