// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.App.Localization;
using BitBook.App.Services;
using BitBook.Contracts.Daemon.V1;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BitBook.App.ViewModels;

/// <summary>The top-level screen, from the daemon's state.</summary>
public enum ShellScreen
{
    /// <summary>Reaching the daemon.</summary>
    Connecting,

    /// <summary>No daemon answers.</summary>
    NoDaemon,

    /// <summary>No identity yet, pairing, or restoring: the onboarding.</summary>
    Onboarding,

    /// <summary>Locked: the passphrase.</summary>
    Unlock,

    /// <summary>Running: the app itself.</summary>
    Main,

    /// <summary>Moved or copied from another computer: the user decides first (SPEC §3.7).</summary>
    MoveOrCopy,

    /// <summary>This device's keys run elsewhere: re-key (SPEC §3.7).</summary>
    Duplicate,

    /// <summary>The daemon failed (an unusable bitbook.toml, a damaged key file…): the reason.</summary>
    Problem,
}

/// <summary>Material window size classes, by width (DESIGN.md §5).</summary>
public enum SizeClass
{
    /// <summary>Under 600: navigation bar, one pane.</summary>
    Compact,

    /// <summary>600 to 839: navigation rail, one pane.</summary>
    Medium,

    /// <summary>840 to 1199: rail, list and detail.</summary>
    Expanded,

    /// <summary>1200 and up: rail, list and detail.</summary>
    Large,
}

/// <summary>The four destinations, the same on every size (DESIGN.md §5).</summary>
public enum Destination
{
    /// <summary>The timeline.</summary>
    Timeline,

    /// <summary>Chats.</summary>
    Chats,

    /// <summary>Friends.</summary>
    Friends,

    /// <summary>Profile, devices, settings.</summary>
    Me,
}

/// <summary>How pages move around: open a detail, go back, tell the user something.</summary>
public interface INavigator
{
    /// <summary>Opens a page as the detail (beside the list on wide layouts, over it on narrow ones).</summary>
    public void ShowDetail(PageViewModel page);

    /// <summary>Closes the detail.</summary>
    public void CloseDetail();

    /// <summary>A short message at the bottom ("Posted").</summary>
    public void Notify(string message);

    /// <summary>Opens the composer.</summary>
    public void Compose();
}

/// <summary>
/// The app shell (TODO 4.3a): which screen shows (from the daemon's state), the size class, navigation between the
/// four destinations, the detail pane, the sync sheet and the snackbar.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject, INavigator
{
    private readonly PlatformServices _services;
    private readonly IUiThread _ui;
    private readonly Dictionary<Destination, PageViewModel> _pages = [];
    private int _snack;
    private bool _restored;

    /// <summary>Creates the shell and starts following the daemon.</summary>
    public ShellViewModel(PlatformServices services, IUiThread ui)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        Sync = new SyncViewModel(services, ui);
        services.MediaHub.ImageRequested += (_, image) => Image = image;
        services.Daemon.Changed += (_, _) => _ui.Post(Follow);
        services.Daemon.EventReceived += (_, e) => _ui.Post(() => OnEvent(e));
        Follow();
    }

    /// <summary>What plays, the mini player and fullscreen (DESIGN.md §7).</summary>
    public MediaHub Media => _services.MediaHub;

    /// <summary>The picture shown over everything, if any (DESIGN.md §7.2).</summary>
    [ObservableProperty]
    public partial ImageViewerViewModel? Image { get; set; }

    /// <summary>Closes the picture.</summary>
    [RelayCommand]
    public void CloseImage()
    {
        Image = null;
    }

    /// <summary>The <c>ui.theme</c> setting ("system", "light" or "dark"); the app applies it (TODO 4.3f).</summary>
    [ObservableProperty]
    public partial string ThemeSetting { get; set; } = "system";

    /// <summary>The top-level screen.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMain), nameof(IsGate), nameof(IsWaiting), nameof(IsNoDaemon), nameof(IsProblem))]
    public partial ShellScreen Screen { get; set; } = ShellScreen.Connecting;

    /// <summary>The window's size class.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCompact), nameof(HasTwoPanes), nameof(ShowDetailPane), nameof(ShowDetailOverlay), nameof(ShowFab), nameof(ShowRail), nameof(IsLarge))]
    public partial SizeClass SizeClass { get; set; } = SizeClass.Expanded;

    /// <summary>The selected destination.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavIndex), nameof(ShowFab))]
    public partial Destination Destination { get; set; } = Destination.Timeline;

    /// <summary>The selected destination as the navigation's index (two-way, for the bar and the rail).</summary>
    public int NavIndex
    {
        get => (int)Destination;
        set
        {
            if (value >= 0 && value != (int)Destination)
            {
                Navigate((Destination)value);
            }
        }
    }

    /// <summary>Whether the app itself shows.</summary>
    public bool IsMain => Screen == ShellScreen.Main;

    /// <summary>Whether a gate page shows (onboarding, unlock, a prompt).</summary>
    public bool IsGate => Screen is ShellScreen.Onboarding or ShellScreen.Unlock or ShellScreen.MoveOrCopy or ShellScreen.Duplicate;

    /// <summary>Whether the app waits for the daemon.</summary>
    public bool IsWaiting => Screen == ShellScreen.Connecting;

    /// <summary>Whether no daemon answers.</summary>
    public bool IsNoDaemon => Screen == ShellScreen.NoDaemon;

    /// <summary>Whether the daemon failed.</summary>
    public bool IsProblem => Screen == ShellScreen.Problem;

    /// <summary>The navigation rail (medium and up).</summary>
    public bool ShowRail => !IsCompact;

    /// <summary>The detail beside the list (expanded and large).</summary>
    public bool ShowDetailPane => HasTwoPanes && HasDetail;

    /// <summary>The detail over the list (compact and medium).</summary>
    public bool ShowDetailOverlay => !HasTwoPanes && HasDetail;

    /// <summary>The floating compose button: on the timeline when compact (elsewhere it would cover rows, and the rail has it on wider layouts).</summary>
    public bool ShowFab => IsCompact && !HasDetail && Destination == Destination.Timeline;

    /// <summary>The page of the selected destination.</summary>
    [ObservableProperty]
    public partial PageViewModel? Page { get; set; }

    /// <summary>The detail: a post, a conversation, the composer…</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetail), nameof(ShowDetailPane), nameof(ShowDetailOverlay), nameof(ShowFab))]
    public partial PageViewModel? Detail { get; set; }

    /// <summary>The page of a screen other than the main app (onboarding, unlock, the prompts).</summary>
    [ObservableProperty]
    public partial PageViewModel? Gate { get; set; }

    /// <summary>The snackbar's message; empty when hidden.</summary>
    [ObservableProperty]
    public partial string Snackbar { get; set; } = string.Empty;

    /// <summary>What a failed daemon says, for <see cref="ShellScreen.Problem"/>.</summary>
    [ObservableProperty]
    public partial string Problem { get; set; } = string.Empty;

    /// <summary>The sync and connection status (the sync sheet).</summary>
    public SyncViewModel Sync { get; }

    /// <summary>Whether navigation is a bottom bar (compact) rather than a rail.</summary>
    public bool IsCompact => SizeClass == SizeClass.Compact;

    /// <summary>Whether there's room for the sidebar with its labels (DESIGN.md §5.1).</summary>
    public bool IsLarge => SizeClass == SizeClass.Large;

    /// <summary>Whether the list and the detail show side by side.</summary>
    public bool HasTwoPanes => SizeClass >= SizeClass.Expanded;

    /// <summary>Whether a detail is open.</summary>
    public bool HasDetail => Detail is not null;

    /// <summary>The window's width changed: picks the size class (DESIGN.md §5).</summary>
    public void UpdateWidth(double width)
    {
        SizeClass = width switch
        {
            < 600 => SizeClass.Compact,
            < 840 => SizeClass.Medium,
            < 1200 => SizeClass.Expanded,
            _ => SizeClass.Large,
        };
    }

    /// <summary>Goes to a destination (its page is kept, so going back finds it as it was).</summary>
    [RelayCommand]
    public void Navigate(Destination destination)
    {
        if (!IsMain)
        {
            return;
        }

        Destination = destination;
        Detail = null;
        if (!_pages.TryGetValue(destination, out PageViewModel? page))
        {
            page = destination switch
            {
                Destination.Chats => new ChatsViewModel(_services, _ui, this),
                Destination.Friends => new FriendsViewModel(_services, _ui, this),
                Destination.Me => new MeViewModel(_services, _ui, this),
                _ => new TimelineViewModel(_services, _ui, this),
            };
            _pages[destination] = page;
        }

        Page = page;
        _ = page.LoadAsync(CancellationToken.None);
    }

    /// <summary>Opens the composer.</summary>
    [RelayCommand]
    public void Compose()
    {
        if (!IsMain)
        {
            return;
        }

        ShowDetail(new ComposeViewModel(_services, _ui, this));
    }

    /// <summary>Opens the sync sheet.</summary>
    [RelayCommand]
    public void ShowSync()
    {
        ShowDetail(Sync);
    }

    /// <inheritdoc />
    public void ShowDetail(PageViewModel page)
    {
        ArgumentNullException.ThrowIfNull(page);
        Detail = page;
        _ = page.LoadAsync(CancellationToken.None);
    }

    /// <inheritdoc />
    [RelayCommand]
    public void CloseDetail()
    {
        // Escape closes what's on top first: the picture, then fullscreen, then the detail.
        if (Image is not null)
        {
            Image = null;
            return;
        }

        if (Media.Fullscreen is { } fullscreen)
        {
            fullscreen.ToggleFullscreen();
            return;
        }

        Detail = null;
    }

    /// <inheritdoc />
    public void Notify(string message)
    {
        Snackbar = message;
        int mine = Interlocked.Increment(ref _snack);
        _ = Task.Delay(TimeSpan.FromSeconds(4)).ContinueWith(_ => _ui.Post(() =>
        {
            if (_snack == mine)
            {
                Snackbar = string.Empty;
            }
        }), TaskScheduler.Default);
    }

    /// <summary>Follows the connection and the daemon's state to the right screen.</summary>
    private void Follow()
    {
        IDaemonConnection daemon = _services.Daemon;
        ShellScreen screen = daemon.State switch
        {
            ConnectionState.NoDaemon => ShellScreen.NoDaemon,
            ConnectionState.Connecting when daemon.Status is null => ShellScreen.Connecting,
            _ => daemon.Status?.State switch
            {
                DaemonState.NoIdentity or DaemonState.Pairing or DaemonState.Restoring => ShellScreen.Onboarding,
                DaemonState.Locked => ShellScreen.Unlock,
                DaemonState.Running => ShellScreen.Main,
                DaemonState.MovedOrCopied => ShellScreen.MoveOrCopy,
                DaemonState.DuplicateDevice => ShellScreen.Duplicate,
                DaemonState.Failed => ShellScreen.Problem,

                // Starting after a restore or a pairing: the onboarding stays (its place and input with it).
                DaemonState.Starting when Screen == ShellScreen.Onboarding => ShellScreen.Onboarding,
                _ => ShellScreen.Connecting,
            },
        };
        Problem = daemon.Status?.Problem ?? string.Empty;

        // A restore was seen: once the app shows, it offers to revoke the lost devices.
        _restored |= daemon.Status?.State == DaemonState.Restoring;
        if (Gate is OnboardingViewModel { KeepsScreen: true })
        {
            // A new identity runs already, but its first steps come before the app.
            return;
        }

        if (screen == Screen && (screen != ShellScreen.Onboarding || Gate is not null))
        {
            return;
        }

        Screen = screen;
        Gate = screen switch
        {
            ShellScreen.Onboarding => Gate as OnboardingViewModel ?? NewOnboarding(),
            ShellScreen.Unlock => new UnlockViewModel(_services, _ui),
            ShellScreen.MoveOrCopy => new MoveOrCopyViewModel(_services, _ui, duplicate: false),
            ShellScreen.Duplicate => new MoveOrCopyViewModel(_services, _ui, duplicate: true),
            _ => null,
        };
        if (screen == ShellScreen.Main)
        {
            _pages.Clear();
            Navigate(Destination);
            _ = Sync.LoadAsync(CancellationToken.None);
            _ = LoadThemeAsync();
            if (_restored)
            {
                _restored = false;
                // The lost devices still hold keys: offer to revoke them, once friends' copies are back (SPEC §3.6).
                ShowDetail(new DevicesViewModel(_services, _ui, this) { AfterRestore = true });
            }
        }
    }

    private async Task LoadThemeAsync()
    {
        try
        {
            SettingsResponse settings = await _services.Daemon.Client.GetSettingsAsync(new GetSettingsRequest());
            string theme = settings.Settings.FirstOrDefault(s => s.Key == "ui.theme")?.Value.Text ?? "system";
            _ui.Post(() => ThemeSetting = theme.Length > 0 ? theme : "system");
        }
        catch (Grpc.Core.RpcException)
        {
            // The theme stays as it is; the next settings event tries again.
        }
    }

    private OnboardingViewModel NewOnboarding()
    {
        OnboardingViewModel onboarding = new(_services, _ui, this);
        onboarding.Finished += (_, _) =>
        {
            Gate = null;
            Screen = ShellScreen.Connecting;
            Follow();
        };
        return onboarding;
    }

    private void OnEvent(DaemonEvent item)
    {
        Sync.OnEvent(item);
        _services.Avatars.OnEvent(item);
        if (item.Settings is { } changed && changed.Keys.Contains("ui.theme"))
        {
            _ = LoadThemeAsync();
        }

        if (Screen != ShellScreen.Main)
        {
            return;
        }

        foreach (PageViewModel page in _pages.Values.Append(Detail).OfType<IFollowsEvents>().Cast<PageViewModel>().Distinct())
        {
            ((IFollowsEvents)page).OnEvent(item);
        }

        if (item.Published is { } published && published.Feed == "main")
        {
            Notify(Strings.Posted);
        }

        if (item.PluginNotification is { } shown)
        {
            // A plugin's notification (with the notifications permission): the system's, and the snackbar. It always says
            // that a plugin is speaking, so none can pass for BitBook or a friend.
            string title = shown.PluginName.Length > 0 ? Loc.Format(Strings.PluginSays, shown.PluginName, shown.Title) : shown.Title;
            _services.Notifications.Show(title, shown.Body);
            Notify(shown.Body.Length > 0 ? $"{title}: {shown.Body}" : title);
        }
    }
}

/// <summary>A page that updates itself from daemon events (new posts, a friend request, a download's progress).</summary>
public interface IFollowsEvents
{
    /// <summary>A daemon event, on the UI thread.</summary>
    public void OnEvent(DaemonEvent item);
}
