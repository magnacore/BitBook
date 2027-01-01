// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.ObjectModel;
using BitBook.App.Localization;
using BitBook.App.Services;
using BitBook.Contracts.Daemon.V1;
using BitBook.Plugins.Abstractions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BitBook.App.ViewModels;

/// <summary>
/// A plugin's contribution (TODO 4.16, DESIGN.md §11): a panel (its own page, beside the list on wide layouts) or a
/// settings page, drawn from its declarative tree with the app's components. Buttons, chips and list rows send their
/// action to the plugin with the current field values; the plugin answers in plain words (a snackbar) and may update
/// the tree, which follows the daemon's <c>plugin</c> events.
/// </summary>
public sealed partial class ContributionViewModel : PageViewModel, IFollowsEvents, IPluginActions
{
    private readonly INavigator _navigator;
    private Dictionary<string, (string Original, string Current)> _typed = new(StringComparer.Ordinal);

    /// <summary>Shows <paramref name="info"/> as it is now.</summary>
    public ContributionViewModel(PlatformServices services, IUiThread ui, INavigator navigator, ContributionInfo info)
        : base(services, ui)
    {
        _navigator = navigator ?? throw new ArgumentNullException(nameof(navigator));
        Info = info ?? throw new ArgumentNullException(nameof(info));
        Rebuild(info.Tree);
    }

    /// <summary>The contribution as the daemon listed it.</summary>
    public ContributionInfo Info { get; private set; }

    /// <inheritdoc />
    public override string Title => Info.Title;

    /// <summary>Whose it is.</summary>
    public string PluginName => Info.PluginName;

    /// <summary>Its content, once the plugin set it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWaiting))]
    public partial PluginNode? Root { get; set; }

    /// <summary>Whether the plugin hasn't shown anything yet.</summary>
    public bool IsWaiting => Root is null;

    /// <summary>"Waiting for Reminders…".</summary>
    public string WaitingText => Loc.Format(Strings.WaitingForPlugin, Info.PluginName);

    /// <inheritdoc />
    public override async Task LoadAsync(CancellationToken cancellationToken)
    {
        ContributionList? list = null;
        if (await RunLoadAsync(async () => list = await Daemon.ListContributionsAsync(new ListContributionsRequest(), cancellationToken: cancellationToken)))
        {
            if (list!.Contributions.FirstOrDefault(c => c.PluginId == Info.PluginId && c.Id == Info.Id) is { } now)
            {
                Info = now;
                Rebuild(now.Tree);
            }
            else
            {
                Root = null;
                Error = Loc.Format(Strings.PluginNotRunning, Info.PluginName);
            }
        }
    }

    /// <inheritdoc />
    public void OnEvent(DaemonEvent item)
    {
        if (item?.Plugin?.Id == Info.PluginId)
        {
            _ = LoadAsync(CancellationToken.None);
        }
    }

    /// <inheritdoc />
    public async Task ActivateAsync(UiAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        InvokePluginRequest request = new() { PluginId = Info.PluginId, Command = action.Command };
        foreach (KeyValuePair<string, string> arg in action.Args)
        {
            request.Args[arg.Key] = arg.Value;
        }

        foreach (PluginFieldNode field in Root?.Fields() ?? [])
        {
            request.Fields[field.Id] = field.FieldValue;
        }

        InvokePluginReply? reply = null;
        if (await RunAsync(async () => reply = await Daemon.InvokePluginAsync(request)))
        {
            if (reply!.Ok)
            {
                _navigator.Notify(reply.Message.Length > 0 ? reply.Message : Strings.Done);
            }
            else
            {
                Error = reply.Message;
            }
        }
    }

    /// <summary>
    /// Shows a new tree. What the user typed into a field stays, unless the plugin changed that field's value itself
    /// (the tree updates after every action, and a half-typed text mustn't vanish).
    /// </summary>
    private void Rebuild(string tree)
    {
        if (tree.Length == 0)
        {
            Root = null;
            return;
        }

        if (!UiTree.TryParse(tree, out UiNode? node, out string? problem))
        {
            Root = null;
            Error = Loc.Format(Strings.PluginUiInvalid, Info.PluginName, problem);
            return;
        }

        foreach (PluginFieldNode field in Root?.Fields() ?? [])
        {
            if (_typed.TryGetValue(field.Id, out (string Original, string Current) was))
            {
                _typed[field.Id] = (was.Original, field.FieldValue);
            }
        }

        PluginNode root = PluginNode.Build(node, this);
        Dictionary<string, (string Original, string Current)> typed = new(StringComparer.Ordinal);
        foreach (PluginFieldNode field in root.Fields())
        {
            string original = field.FieldValue;
            if (_typed.TryGetValue(field.Id, out (string Original, string Current) before) && before.Original == original)
            {
                field.FieldValue = before.Current;
            }

            typed[field.Id] = (original, field.FieldValue);
        }

        _typed = typed;
        Root = root;
    }
}

/// <summary>Plugins (TODO 4.17, DESIGN.md §9): what's installed and how it runs, installing one, their panels and commands.</summary>
/// <param name="services">The platform services.</param>
/// <param name="ui">The UI thread.</param>
/// <param name="navigator">Opens a plugin, the consent dialog, a panel.</param>
public sealed partial class PluginsViewModel(PlatformServices services, IUiThread ui, INavigator navigator) : PageViewModel(services, ui), IFollowsEvents
{
    /// <inheritdoc />
    public override string Title => Strings.TitlePlugins;

    /// <summary>The installed plugins.</summary>
    public ObservableCollection<PluginRow> Plugins { get; } = [];

    /// <summary>The running plugins' panels.</summary>
    public ObservableCollection<ContributionInfo> Panels { get; } = [];

    /// <summary>The running plugins' commands (the command palette).</summary>
    public ObservableCollection<PluginCommandInfo> Commands { get; } = [];

    /// <summary>How plugins are confined on this computer.</summary>
    [ObservableProperty]
    public partial string Confinement { get; set; } = string.Empty;

    /// <summary>Whether the OS confines them.</summary>
    [ObservableProperty]
    public partial bool Sandboxed { get; set; } = true;

    /// <inheritdoc />
    public override async Task LoadAsync(CancellationToken cancellationToken)
    {
        PluginList? plugins = null;
        ContributionList? contributions = null;
        if (await RunLoadAsync(async () =>
        {
            plugins = await Daemon.ListPluginsAsync(new ListPluginsRequest(), cancellationToken: cancellationToken);
            contributions = await Daemon.ListContributionsAsync(new ListContributionsRequest(), cancellationToken: cancellationToken);
        }))
        {
            Confinement = plugins!.Confinement;
            Sandboxed = plugins.Sandboxed;
            Replace(Plugins, plugins.Plugins.Select(p => new PluginRow(p)));
            Replace(Panels, contributions!.Contributions.Where(c => c.Placement == "panel"));
            Replace(Commands, contributions.Commands.Concat(contributions.Contributions.Where(c => c.Placement == "command-palette")
                .Select(c => new PluginCommandInfo { PluginId = c.PluginId, PluginName = c.PluginName, Id = c.Id, Title = c.Title })));
        }
    }

    /// <inheritdoc />
    public void OnEvent(DaemonEvent item)
    {
        if (item?.Plugin is not null)
        {
            _ = LoadAsync(CancellationToken.None);
        }
    }

    /// <summary>Picks a package and shows what it is and asks for, before anything is installed.</summary>
    [RelayCommand]
    public async Task InstallAsync()
    {
        IReadOnlyList<string> picked = await Services.Files.PickFilesAsync(Strings.ChooseAPlugin, multiple: false, CancellationToken.None);
        if (picked.Count == 1)
        {
            navigator.ShowDetail(new ConsentViewModel(Services, Ui, navigator, picked[0]));
        }
    }

    /// <summary>Opens a plugin's details.</summary>
    [RelayCommand]
    public void Open(PluginRow plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        navigator.ShowDetail(new PluginDetailViewModel(Services, Ui, navigator, plugin.Info.Id));
    }

    /// <summary>Opens a plugin's panel.</summary>
    [RelayCommand]
    public void OpenPanel(ContributionInfo panel) => navigator.ShowDetail(new ContributionViewModel(Services, Ui, navigator, panel));

    /// <summary>Runs a plugin's command.</summary>
    [RelayCommand]
    public async Task RunAsync(PluginCommandInfo command)
    {
        ArgumentNullException.ThrowIfNull(command);
        InvokePluginReply? reply = null;
        if (await RunAsync(async () => reply = await Daemon.InvokePluginAsync(new InvokePluginRequest { PluginId = command.PluginId, Command = command.Id })))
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

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (T item in items)
        {
            target.Add(item);
        }
    }
}

/// <summary>One permission a plugin asks for, granted or not; changing it asks the daemon (the plugin restarts with it).</summary>
public sealed partial class PermissionItem : ObservableObject
{
    private readonly Func<PermissionItem, Task>? _changed;
    private bool _quiet;

    /// <summary>Creates it; <paramref name="changed"/> runs when the user flips it (none in the consent dialog).</summary>
    public PermissionItem(PluginPermission permission, Func<PermissionItem, Task>? changed)
    {
        ArgumentNullException.ThrowIfNull(permission);
        Permission = permission;
        _changed = changed;
        _quiet = true;
        Granted = permission.Granted;
        _quiet = false;
    }

    /// <summary>The permission.</summary>
    public PluginPermission Permission { get; }

    /// <summary>In plain words.</summary>
    public string Consent => Permission.Consent;

    /// <summary>As plugin.toml writes it.</summary>
    public string Scope => Permission.Scope;

    /// <summary>Whether this version asks for it and the installed one didn't.</summary>
    public bool IsNew => Permission.New;

    /// <summary>Whether it's granted (or, in the consent dialog, will be).</summary>
    [ObservableProperty]
    public partial bool Granted { get; set; }

    /// <summary>Sets it without telling the daemon (the daemon refused the change).</summary>
    public void Reset(bool granted)
    {
        _quiet = true;
        Granted = granted;
        _quiet = false;
    }

    partial void OnGrantedChanged(bool value)
    {
        if (!_quiet && _changed is not null)
        {
            _ = _changed(this);
        }
    }
}

/// <summary>One plugin (TODO 4.17): what it is, how it runs, its permissions (grant or revoke), its settings page, on and off, removing it.</summary>
/// <param name="services">The platform services.</param>
/// <param name="ui">The UI thread.</param>
/// <param name="navigator">Back to the list.</param>
/// <param name="id">The plugin.</param>
public sealed partial class PluginDetailViewModel(PlatformServices services, IUiThread ui, INavigator navigator, string id) : PageViewModel(services, ui), IFollowsEvents
{
    private bool _quiet;

    /// <inheritdoc />
    public override string Title => Info?.Name ?? Strings.TitlePlugins;

    /// <summary>The plugin.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(StateText), nameof(SignatureText), nameof(HasProblem))]
    public partial PluginInfo? Info { get; set; }

    /// <summary>Its permissions.</summary>
    public ObservableCollection<PermissionItem> Permissions { get; } = [];

    /// <summary>Whether it's on.</summary>
    [ObservableProperty]
    public partial bool Enabled { get; set; }

    /// <summary>Its settings page, if it has one and runs.</summary>
    [ObservableProperty]
    public partial ContributionViewModel? SettingsPage { get; set; }

    /// <summary>Whether removing it waits for a confirmation.</summary>
    [ObservableProperty]
    public partial bool ConfirmingRemove { get; set; }

    /// <summary>"Running", "Turned off"…</summary>
    public string StateText => Info is null ? string.Empty : PluginTexts.State(Info.State);

    /// <summary>Who signed it.</summary>
    public string SignatureText => Info is null ? string.Empty : PluginTexts.Signature(Info.Signature, Info.Author, string.Empty);

    /// <summary>Whether something went wrong last.</summary>
    public bool HasProblem => Info is { LastError.Length: > 0 };

    /// <inheritdoc />
    public override async Task LoadAsync(CancellationToken cancellationToken)
    {
        PluginList? list = null;
        ContributionList? contributions = null;
        if (!await RunLoadAsync(async () =>
        {
            list = await Daemon.ListPluginsAsync(new ListPluginsRequest(), cancellationToken: cancellationToken);
            contributions = await Daemon.ListContributionsAsync(new ListContributionsRequest(), cancellationToken: cancellationToken);
        }))
        {
            return;
        }

        if (list!.Plugins.FirstOrDefault(p => p.Id == id) is not { } info)
        {
            navigator.ShowDetail(new PluginsViewModel(Services, Ui, navigator));
            return;
        }

        Info = info;
        _quiet = true;
        Enabled = info.Enabled;
        _quiet = false;
        Permissions.Clear();
        foreach (PluginPermission permission in info.Permissions)
        {
            Permissions.Add(new PermissionItem(permission, GrantAsync));
        }

        ContributionInfo? page = contributions!.Contributions.FirstOrDefault(c => c.PluginId == id && c.Placement == "settings-page");
        if (page is null)
        {
            SettingsPage = null;
        }
        else if (SettingsPage is { } shown && shown.Info.Id == page.Id)
        {
            await shown.LoadAsync(cancellationToken);
        }
        else
        {
            SettingsPage = new ContributionViewModel(Services, Ui, navigator, page);
        }
    }

    /// <inheritdoc />
    public void OnEvent(DaemonEvent item)
    {
        if (item?.Plugin?.Id == id)
        {
            _ = LoadAsync(CancellationToken.None);
        }
    }

    /// <summary>Back to the list of plugins.</summary>
    [RelayCommand]
    public void Back() => navigator.ShowDetail(new PluginsViewModel(Services, Ui, navigator));

    /// <summary>Asks to confirm removing it.</summary>
    [RelayCommand]
    public void AskRemove() => ConfirmingRemove = true;

    /// <summary>Keeps it.</summary>
    [RelayCommand]
    public void KeepIt() => ConfirmingRemove = false;

    /// <summary>Removes it (its data goes to the trash in the folder).</summary>
    [RelayCommand]
    public async Task RemoveAsync()
    {
        string name = Info?.Name ?? id;
        if (await RunAsync(() => Daemon.RemovePluginAsync(new PluginRequest { Id = id }).ResponseAsync))
        {
            navigator.Notify(Loc.Format(Strings.PluginRemoved, name));
            Back();
        }
    }

    partial void OnEnabledChanged(bool value)
    {
        if (!_quiet)
        {
            _ = SetEnabledAsync(value);
        }
    }

    private async Task SetEnabledAsync(bool value)
    {
        PluginInfo? info = null;
        if (await RunAsync(async () => info = await Daemon.SetPluginEnabledAsync(new SetPluginEnabledRequest { Id = id, Enabled = value })))
        {
            Info = info;
        }
        else
        {
            _quiet = true;
            Enabled = !value;
            _quiet = false;
        }
    }

    private async Task GrantAsync(PermissionItem item)
    {
        bool wanted = item.Granted;
        if (await RunAsync(() => Daemon.SetPluginGrantAsync(new SetPluginGrantRequest { Id = id, Scope = item.Scope, Granted = wanted }).ResponseAsync))
        {
            navigator.Notify(Loc.Format(wanted ? Strings.PermissionGranted : Strings.PermissionRevoked, item.Consent));
        }
        else
        {
            item.Reset(!wanted);
        }
    }
}

/// <summary>
/// The consent dialog (TODO 4.17, DESIGN.md §9, docs/design/plugin-api.md §7.1): before anything is installed, who made
/// the plugin and whether that's signed, its license and package hash, how it's confined here, and each permission in
/// plain words, each one the user may leave unticked. Where the OS can't confine it, or it's unsigned, installing needs
/// one more tick, as it does when an update may be another author's.
/// </summary>
/// <param name="services">The platform services.</param>
/// <param name="ui">The UI thread.</param>
/// <param name="navigator">Opens the plugin once installed.</param>
/// <param name="path">The package file.</param>
public sealed partial class ConsentViewModel(PlatformServices services, IUiThread ui, INavigator navigator, string path) : PageViewModel(services, ui)
{
    /// <inheritdoc />
    public override string Title => Strings.TitleInstallPlugin;

    /// <summary>The package, once read.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview), nameof(Heading), nameof(Authors), nameof(SignatureText), nameof(IsInvalid), nameof(NeedsConfirmation), nameof(CanInstall), nameof(UpdateText), nameof(IsUpdate), nameof(WarningText))]
    public partial PluginPreview? Preview { get; set; }

    /// <summary>What it asks for, each ticked to grant.</summary>
    public ObservableCollection<PermissionItem> Permissions { get; } = [];

    /// <summary>The extra confirmation (not sandboxed here, or unsigned).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstall))]
    public partial bool Confirmed { get; set; }

    /// <summary>Whether the package was read.</summary>
    public bool HasPreview => Preview is not null;

    /// <summary>"Reminders 1.0.0".</summary>
    public string Heading => Preview is null ? string.Empty : $"{Preview.Name} {Preview.Version}";

    /// <summary>Its authors.</summary>
    public string Authors => Preview is null ? string.Empty : Loc.Format(Strings.ByAuthors, string.Join(", ", Preview.Authors));

    /// <summary>Who signed it.</summary>
    public string SignatureText => Preview is null ? string.Empty : PluginTexts.Signature(Preview.Signature, Preview.Author, Preview.SignatureProblem);

    /// <summary>Whether its signature doesn't verify (it can't be installed).</summary>
    public bool IsInvalid => Preview?.Signature == "invalid";

    /// <summary>Whether it updates an installed version.</summary>
    public bool IsUpdate => Preview is { InstalledVersion.Length: > 0 };

    /// <summary>"Updates version 0.9.0".</summary>
    public string UpdateText => IsUpdate ? Loc.Format(Strings.UpdatesVersion, Preview!.InstalledVersion) : string.Empty;

    /// <summary>Whether installing needs the extra confirmation.</summary>
    public bool NeedsConfirmation => Preview is { } p && (!p.Sandboxed || p.Signature == "unsigned" || p.AuthorChanged);

    /// <summary>What the extra confirmation is about.</summary>
    public string WarningText => Preview is not { } p ? string.Empty
        : p.AuthorChanged ? string.Join("\n\n", new[] { p.InstalledAuthor.Length > 0 ? Loc.Format(Strings.PluginOtherAuthorWarning, p.InstalledAuthor) : Strings.PluginOtherAuthorUnsignedWarning, p.Sandboxed ? string.Empty : p.Confinement }.Where(t => t.Length > 0))
        : !p.Sandboxed ? p.Confinement
        : Strings.PluginUnsignedWarning;

    /// <summary>Whether Install may be pressed.</summary>
    public bool CanInstall => Preview is not null && !IsInvalid && (!NeedsConfirmation || Confirmed);

    /// <inheritdoc />
    public override async Task LoadAsync(CancellationToken cancellationToken)
    {
        PluginPreview? preview = null;
        if (await RunLoadAsync(async () => preview = await Daemon.PreviewPluginAsync(new PreviewPluginRequest { Path = path }, cancellationToken: cancellationToken)))
        {
            Permissions.Clear();
            foreach (PluginPermission permission in preview!.Permissions)
            {
                // For a first install, ticked: the user reviews each one, and may untick any; nothing unticked is granted.
                // An update keeps what they chose (what it newly asks for is theirs to tick), and another author starts at nothing.
                bool ticked = preview.InstalledVersion.Length == 0 || (permission.Granted && !preview.AuthorChanged);
                Permissions.Add(new PermissionItem(new PluginPermission(permission) { Granted = ticked }, null));
            }

            Preview = preview;
        }
    }

    /// <summary>Installs it with the ticked permissions.</summary>
    [RelayCommand]
    public async Task InstallAsync()
    {
        if (Preview is not { } preview || !CanInstall)
        {
            return;
        }

        InstallPluginRequest request = new() { Path = path, PackageHash = preview.PackageHash, Confirmed = NeedsConfirmation && Confirmed };
        request.Grants.AddRange(Permissions.Where(p => p.Granted).Select(p => p.Scope));
        if (await RunAsync(() => Daemon.InstallPluginAsync(request).ResponseAsync))
        {
            navigator.Notify(Loc.Format(Strings.PluginInstalled, preview.Name));
            navigator.ShowDetail(new PluginDetailViewModel(Services, Ui, navigator, preview.Id));
        }
    }

    /// <summary>Doesn't install it.</summary>
    [RelayCommand]
    public void Cancel() => navigator.ShowDetail(new PluginsViewModel(Services, Ui, navigator));
}

/// <summary>A plugin in the list: its name, version and how it runs.</summary>
/// <param name="Info">The plugin.</param>
public sealed record PluginRow(PluginInfo Info)
{
    /// <summary>Its name.</summary>
    public string Name => Info.Name;

    /// <summary>"1.0.0 · Running".</summary>
    public string Line => $"{Info.Version} · {PluginTexts.State(Info.State)}";

    /// <summary>What it does.</summary>
    public string Description => Info.Description;
}

/// <summary>Plugin texts shared by the screens.</summary>
public static class PluginTexts
{
    /// <summary>A plugin's state in words.</summary>
    public static string State(string state) => state switch
    {
        "running" => Strings.PluginRunning,
        "starting" or "restarting" => Strings.PluginStarting,
        "disabled" => Strings.PluginTurnedOff,
        _ => Strings.PluginStopped,
    };

    /// <summary>"Signed by bb1…", "Unsigned", or why the signature doesn't verify.</summary>
    public static string Signature(string signature, string author, string problem) => signature switch
    {
        "signed" => Loc.Format(Strings.SignedBy, author),
        "invalid" => Loc.Format(Strings.SignatureInvalid, problem),
        _ => Strings.NotSigned,
    };
}
