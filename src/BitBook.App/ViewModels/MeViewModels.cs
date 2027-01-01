// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.App.Localization;
using System.Collections.ObjectModel;
using System.Globalization;
using BitBook.App.Services;
using BitBook.Contracts.Daemon.V1;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BitBook.App.ViewModels;

/// <summary>"Me" (TODO 4.9): your profile, and the ways to your devices, settings and backups.</summary>
/// <param name="services">The platform services.</param>
/// <param name="ui">The UI thread.</param>
/// <param name="navigator">Opens devices and settings.</param>
public sealed partial class MeViewModel(PlatformServices services, IUiThread ui, INavigator navigator) : PageViewModel(services, ui)
{
    /// <inheritdoc />
    public override string Title => Strings.TitleMe;

    /// <summary>Your name.</summary>
    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    /// <summary>Your bio.</summary>
    [ObservableProperty]
    public partial string Bio { get; set; } = string.Empty;

    /// <summary>Your identity (bb1…).</summary>
    [ObservableProperty]
    public partial string Identity { get; set; } = string.Empty;

    /// <summary>The avatar's initials.</summary>
    public string Initials => Display.Initials(Name);

    /// <summary>Your avatar: photo or initials (TODO 5.18).</summary>
    [ObservableProperty]
    public partial AvatarViewModel? Avatar { get; set; }

    /// <inheritdoc />
    public override async Task LoadAsync(CancellationToken cancellationToken)
    {
        Identity = Services.Daemon.Status?.Identity ?? string.Empty;
        Avatar = Identity.Length > 0 ? Services.Avatars.For(Identity, Name) : null;
        Profile? profile = null;
        if (Identity.Length > 0 && await RunLoadAsync(async () => profile = await Daemon.GetProfileAsync(new GetProfileRequest { Identity = Identity }, cancellationToken: cancellationToken)))
        {
            Name = profile!.Name;
            Bio = profile.Bio;
            OnPropertyChanged(nameof(Initials));
        }
    }

    /// <summary>Saves your profile.</summary>
    [RelayCommand]
    public async Task SaveProfileAsync()
    {
        if (await RunAsync(() => Daemon.SetProfileAsync(new SetProfileRequest { Name = Name.Trim(), Bio = Bio.Trim() }).ResponseAsync))
        {
            OnPropertyChanged(nameof(Initials));
            navigator.Notify(Strings.ProfileSaved);
        }
    }

    /// <summary>
    /// Sets your photo from a picture you choose (TODO 5.18): the daemon copies it as a small WebP without its location
    /// data, and friends get it with your profile. The avatar follows when the profile is indexed (<see cref="Avatars"/>).
    /// </summary>
    [RelayCommand]
    public async Task ChangePhotoAsync()
    {
        IReadOnlyList<string> picked = await Services.Files.PickFilesAsync(Strings.ChooseAPhoto, multiple: false, CancellationToken.None);
        if (picked.Count > 0
            && await RunAsync(() => Daemon.SetProfileAsync(new SetProfileRequest { Name = Name.Trim(), Bio = Bio.Trim(), AvatarFile = picked[0] }).ResponseAsync))
        {
            navigator.Notify(Strings.PhotoSaved);
        }
    }

    /// <summary>Removes your photo: your initials show again, here and at your friends.</summary>
    [RelayCommand]
    public async Task RemovePhotoAsync()
    {
        if (await RunAsync(() => Daemon.SetProfileAsync(new SetProfileRequest { Name = Name.Trim(), Bio = Bio.Trim(), RemoveAvatar = true }).ResponseAsync))
        {
            navigator.Notify(Strings.PhotoRemoved);
        }
    }

    /// <summary>Makes an invite and shows it (TODO 5.25): what a friend needs, which the ID on this page isn't.</summary>
    [RelayCommand]
    public void InviteFriend() => navigator.ShowDetail(new InviteViewModel(Services, Ui));

    /// <summary>Opens your devices.</summary>
    [RelayCommand]
    public void ShowDevices() => navigator.ShowDetail(new DevicesViewModel(Services, Ui, navigator));

    /// <summary>Opens the settings.</summary>
    [RelayCommand]
    public void ShowSettings() => navigator.ShowDetail(new SettingsViewModel(Services, Ui, navigator));

    /// <summary>Opens the plugins.</summary>
    [RelayCommand]
    public void ShowPlugins() => navigator.ShowDetail(new PluginsViewModel(Services, Ui, navigator));
}

/// <summary>Devices (TODO 4.9): the list, pairing a new one, revoking, the primary, merging, and friends' new devices.</summary>
/// <param name="services">The platform services.</param>
/// <param name="ui">The UI thread.</param>
/// <param name="navigator">Tells the user what happened.</param>
public sealed partial class DevicesViewModel(PlatformServices services, IUiThread ui, INavigator navigator) : PageViewModel(services, ui)
{
    /// <inheritdoc />
    public override string Title => Strings.TitleDevices;

    /// <summary>This account's devices.</summary>
    public ObservableCollection<DeviceInfo> Devices { get; } = [];

    /// <summary>Friends' new devices waiting for approval.</summary>
    public ObservableCollection<PendingDeviceList> Requests { get; } = [];

    /// <summary>A pairing code (scanned or pasted) for a new device.</summary>
    [ObservableProperty]
    public partial string PairingCode { get; set; } = string.Empty;

    /// <summary>The new device and the 6-digit code to compare, once previewed.</summary>
    [ObservableProperty]
    public partial DevicePreview? Preview { get; set; }

    /// <summary>The passphrase (adding, revoking, the primary, merging need the identity key).</summary>
    [ObservableProperty]
    public partial string Passphrase { get; set; } = string.Empty;

    /// <summary>
    /// Whether this device keeps the identity key. Without it ("identity offline"), the 24 words sign those changes
    /// instead, used once and forgotten (TODO 5.2).
    /// </summary>
    [ObservableProperty]
    public partial bool HoldsIdentityKey { get; set; } = true;

    /// <summary>The recovery phrase, on a device that doesn't keep the identity key.</summary>
    [ObservableProperty]
    public partial string RecoveryPhrase { get; set; } = string.Empty;

    /// <inheritdoc />
    public override async Task LoadAsync(CancellationToken cancellationToken)
    {
        DeviceListResponse? devices = null;
        DeviceRequestList? requests = null;
        Status? status = null;
        if (await RunLoadAsync(async () =>
        {
            devices = await Daemon.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: cancellationToken);
            requests = await Daemon.ListDeviceRequestsAsync(new ListDeviceRequestsRequest(), cancellationToken: cancellationToken);
            status = await Daemon.GetStatusAsync(new GetStatusRequest(), cancellationToken: cancellationToken);
        }))
        {
            // A daemon before API 5 doesn't say: it keeps the key or asks for the passphrase as before.
            HoldsIdentityKey = status!.ApiVersion < 5 || status.HoldsIdentityKey;
            Devices.Clear();
            foreach (DeviceInfo d in devices!.Devices)
            {
                Devices.Add(d);
            }

            Requests.Clear();
            foreach (PendingDeviceList r in requests!.Requests)
            {
                Requests.Add(r);
            }
        }
    }

    /// <summary>
    /// Shown right after a restore: the devices that were lost still hold this account's keys, so the page asks to
    /// revoke each one no longer in hand (SPEC §3.6 step 2).
    /// </summary>
    [ObservableProperty]
    public partial bool AfterRestore { get; set; }

    /// <summary>Whether the new device is one more of your own computers: the usual choice. Exactly one of the three is chosen.</summary>
    [ObservableProperty]
    public partial bool AsOwn { get; set; } = true;

    /// <summary>
    /// Whether the new device is an always-on node (a home server: it serves and stores, doesn't post, and may unlock by
    /// itself, TODO 4.10), not a full device.
    /// </summary>
    [ObservableProperty]
    public partial bool AsNode { get; set; }

    /// <summary>
    /// Whether the new device is a storage device (a rented server or a friend's box, TODO 5.1d): it holds only encrypted
    /// copies of your posts, which it can't read, and keeps them reachable while your devices are off.
    /// </summary>
    [ObservableProperty]
    public partial bool AsStorage { get; set; }

    partial void OnAsOwnChanged(bool value)
    {
        if (value)
        {
            AsNode = AsStorage = false;
        }
    }

    partial void OnAsNodeChanged(bool value)
    {
        if (value)
        {
            AsOwn = AsStorage = false;
        }
    }

    partial void OnAsStorageChanged(bool value)
    {
        if (value)
        {
            AsOwn = AsNode = false;
        }
    }

    /// <summary>Scans the new device's pairing QR code.</summary>
    [RelayCommand]
    public async Task ScanAsync()
    {
        if (await Services.Qr.ScanCameraAsync(CancellationToken.None) is string code)
        {
            PairingCode = code;
            await PreviewAsync();
        }
    }

    /// <summary>Shows which device the code adds, and the code to compare.</summary>
    [RelayCommand]
    public async Task PreviewAsync()
    {
        DevicePreview? preview = null;
        if (await RunAsync(async () => preview = await Daemon.PreviewDeviceAsync(new PreviewDeviceRequest { PairingUri = PairingCode.Trim() })))
        {
            Preview = preview;
        }
    }

    /// <summary>The codes match: adds the device.</summary>
    [RelayCommand]
    public async Task AddAsync()
    {
        if (await RunAsync(() => Daemon.AddDeviceAsync(new AddDeviceRequest
        {
            PairingUri = PairingCode.Trim(),
            Passphrase = UnlockPassphrase,
            RecoveryPhrase = UnlockPhrase,
            Role = AsStorage ? DeviceRole.Storage : AsNode ? DeviceRole.Node : DeviceRole.Full,
        }).ResponseAsync))
        {
            Preview = null;
            PairingCode = Passphrase = RecoveryPhrase = string.Empty;
            AsOwn = true;
            navigator.Notify(Strings.DeviceAdded);
            await LoadAsync(CancellationToken.None);
        }
    }

    /// <summary>Revokes a lost device.</summary>
    [RelayCommand]
    public Task RevokeAsync(DeviceInfo device) => ChangeAsync(() => Daemon.RevokeDeviceAsync(new RevokeDeviceRequest { Endpoint = device.Endpoint, Passphrase = UnlockPassphrase, RecoveryPhrase = UnlockPhrase }).ResponseAsync, Strings.Revoked);

    /// <summary>Makes another device the primary.</summary>
    [RelayCommand]
    public Task MakePrimaryAsync(DeviceInfo device) => ChangeAsync(() => Daemon.MakePrimaryAsync(new MakePrimaryRequest { Endpoint = device.Endpoint, Passphrase = UnlockPassphrase, RecoveryPhrase = UnlockPhrase }).ResponseAsync, Strings.PrimaryChanged);

    /// <summary>Merges two disagreeing versions of the device list (after a DEVICES_DIVERGED warning).</summary>
    [RelayCommand]
    public Task MergeAsync() => ChangeAsync(() => Daemon.MergeDevicesAsync(new MergeDevicesRequest { Passphrase = UnlockPassphrase, RecoveryPhrase = UnlockPhrase }).ResponseAsync, Strings.Merged);

    /// <summary>Approves a friend's new devices.</summary>
    [RelayCommand]
    public Task ApproveAsync(PendingDeviceList request) => ChangeAsync(() => Daemon.DecideDeviceRequestAsync(new DecideDeviceRequestRequest { Identity = request.Identity, Approve = true, List = request.List }).ResponseAsync, Strings.Approved);

    /// <summary>Refuses a friend's new devices.</summary>
    [RelayCommand]
    public Task DenyAsync(PendingDeviceList request) => ChangeAsync(() => Daemon.DecideDeviceRequestAsync(new DecideDeviceRequestRequest { Identity = request.Identity, Approve = false, List = request.List }).ResponseAsync, Strings.Refused);

    /// <summary>What a request carries to open the identity key: the passphrase, or (without the key) the phrase.</summary>
    private string UnlockPassphrase => HoldsIdentityKey ? Passphrase : string.Empty;

    private string UnlockPhrase => HoldsIdentityKey ? string.Empty : RecoveryPhrase.Trim();

    private async Task ChangeAsync<T>(Func<Task<T>> call, string done)
    {
        if (await RunAsync(call))
        {
            Passphrase = RecoveryPhrase = string.Empty;
            navigator.Notify(done);
            await LoadAsync(CancellationToken.None);
        }
    }
}

/// <summary>One setting with its editor: a number, a switch, a choice, or a list (TODO 4.9).</summary>
public sealed partial class SettingItem : ObservableObject
{
    /// <summary>Creates it from the daemon's description.</summary>
    public SettingItem(Setting setting)
    {
        ArgumentNullException.ThrowIfNull(setting);
        Setting = setting;
        Text = setting.Value.ValueCase switch
        {
            SettingValue.ValueOneofCase.Integer => setting.Value.Integer.ToString(CultureInfo.InvariantCulture),
            SettingValue.ValueOneofCase.Text => setting.Value.Text,
            SettingValue.ValueOneofCase.List => string.Join(", ", setting.Value.List.Items),
            _ => string.Empty,
        };
        Flag = setting.Value.Flag;
    }

    /// <summary>The setting.</summary>
    public Setting Setting { get; }

    /// <summary>Its key.</summary>
    public string Key => Setting.Key;

    /// <summary>Its label: the key in words ("Retention · Months", "Network · mDNS trusted", "Appearance · Theme").</summary>
    public string Label => string.Join(" · ", Key.Split('.').Select((part, i) => i == 0 && part == "ui" ? Strings.SettingsAppearance : Words(part)));

    private static string Words(string part)
    {
        return string.Join(' ', part.Split('_').Select((w, i) => w switch
        {
            "dht" => "DHT",
            "mdns" => "mDNS",
            "mb" => "MB",
            "gb" => "GB",
            _ when i == 0 && w.Length > 0 => char.ToUpperInvariant(w[0]) + w[1..],
            _ => w,
        }));
    }

    /// <summary>What it takes, and whether it's shared or applies later.</summary>
    public string Hint => $"{Setting.Rule}{(Setting.Shared ? Strings.SettingShared : string.Empty)}{(Setting.Live ? string.Empty : Strings.SettingNextUnlock)}";

    /// <summary>Whether it's a switch.</summary>
    public bool IsFlag => Setting.Value.ValueCase == SettingValue.ValueOneofCase.Flag;

    /// <summary>The values to choose from, for a choice ("one of "a", "b""); empty otherwise.</summary>
    public IReadOnlyList<string> Choices => Setting.Rule.StartsWith("one of ", StringComparison.Ordinal)
        ? [.. Setting.Rule.Split('"').Where((_, i) => i % 2 == 1)]
        : [];

    /// <summary>Whether it's a choice (a pick list).</summary>
    public bool IsChoice => Choices.Count > 0;

    /// <summary>Whether it's edited as text (numbers, lists).</summary>
    public bool IsText => !IsFlag && !IsChoice;

    /// <summary>The value being edited, as text (numbers, choices, comma-separated lists).</summary>
    [ObservableProperty]
    public partial string Text { get; set; }

    /// <summary>The switch's value.</summary>
    [ObservableProperty]
    public partial bool Flag { get; set; }

    /// <summary>The edited value, or <see langword="null"/> if the text isn't one.</summary>
    public SettingValue? Value => Setting.Value.ValueCase switch
    {
        SettingValue.ValueOneofCase.Integer => long.TryParse(Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long i) ? new SettingValue { Integer = i } : null,
        SettingValue.ValueOneofCase.Flag => new SettingValue { Flag = Flag },
        SettingValue.ValueOneofCase.Text => new SettingValue { Text = Text.Trim() },
        SettingValue.ValueOneofCase.List => new SettingValue { List = new StringList { Items = { Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) } } },
        _ => null,
    };
}

/// <summary>Settings (TODO 4.9): every setting, a backup, and the passphrase.</summary>
/// <param name="services">The platform services.</param>
/// <param name="ui">The UI thread.</param>
/// <param name="navigator">Tells the user what happened.</param>
public sealed partial class SettingsViewModel(PlatformServices services, IUiThread ui, INavigator navigator) : PageViewModel(services, ui)
{
    /// <inheritdoc />
    public override string Title => Strings.TitleSettings;

    /// <summary>Whether BitBook can start by itself on this computer.</summary>
    public bool CanStartAtSignIn => Services.SignIn is not null;

    /// <summary>Whether BitBook's background service starts when the user signs in to this computer. Changing it applies at once.</summary>
    [ObservableProperty]
    public partial bool StartsAtSignIn { get; set; } = services.SignIn?.IsOn ?? false;

    /// <summary>The settings.</summary>
    public ObservableCollection<SettingItem> Settings { get; } = [];

    /// <summary>The current passphrase (changing it).</summary>
    [ObservableProperty]
    public partial string CurrentPassphrase { get; set; } = string.Empty;

    /// <summary>The new passphrase.</summary>
    [ObservableProperty]
    public partial string NewPassphrase { get; set; } = string.Empty;

    /// <inheritdoc />
    public override async Task LoadAsync(CancellationToken cancellationToken)
    {
        SettingsResponse? all = null;
        if (await RunLoadAsync(async () => all = await Daemon.GetSettingsAsync(new GetSettingsRequest(), cancellationToken: cancellationToken)))
        {
            Settings.Clear();
            foreach (Setting s in all!.Settings)
            {
                Settings.Add(new SettingItem(s));
            }

            Error = all.Problem;
        }
    }

    partial void OnStartsAtSignInChanged(bool value)
    {
        if (Services.SignIn is not { } signIn || signIn.IsOn == value)
        {
            return;
        }

        try
        {
            signIn.Change(value);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Error = Loc.Format(Strings.StartAtSignInFailed, e.Message);
            StartsAtSignIn = signIn.IsOn;
        }
    }

    /// <summary>Saves one setting.</summary>
    [RelayCommand]
    public async Task SaveAsync(SettingItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Value is not SettingValue value)
        {
            Error = Loc.Format(Strings.SettingInvalid, item.Label, item.Setting.Rule);
            return;
        }

        SetSettingResponse? saved = null;
        if (await RunAsync(async () => saved = await Daemon.SetSettingAsync(new SetSettingRequest { Key = item.Key, Value = value })))
        {
            navigator.Notify(saved!.AppliesNow ? Strings.Saved : Strings.SavedNextUnlock);
            await LoadAsync(CancellationToken.None);
        }
    }

    /// <summary>Backs up the folder to a folder the user picks.</summary>
    [RelayCommand]
    public async Task ExportAsync()
    {
        string? folder = await Services.Files.PickFolderAsync(Strings.BackUpTo, CancellationToken.None);
        ExportBackupResponse? done = null;
        if (folder is not null && await RunAsync(async () => done = await Daemon.ExportBackupAsync(new ExportBackupRequest { Destination = folder })))
        {
            navigator.Notify(Loc.Format(Strings.BackedUp, done!.Files, Display.Size(done.Bytes)));
        }
    }

    /// <summary>Changes the passphrase.</summary>
    [RelayCommand]
    public async Task ChangePassphraseAsync()
    {
        if (await RunAsync(() => Daemon.ChangePassphraseAsync(new ChangePassphraseRequest { Current = CurrentPassphrase, Next = NewPassphrase }).ResponseAsync))
        {
            CurrentPassphrase = NewPassphrase = string.Empty;
            navigator.Notify(Strings.PassphraseChanged);
        }
    }
}
