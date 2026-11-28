// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.App.Localization;
using System.Security.Cryptography;
using BitBook.App.Services;
using BitBook.Contracts.Daemon.V1;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BitBook.App.ViewModels;

/// <summary>Unlocking this device's keys.</summary>
/// <param name="services">The platform services.</param>
/// <param name="ui">The UI thread.</param>
public sealed partial class UnlockViewModel(PlatformServices services, IUiThread ui) : PageViewModel(services, ui)
{
    /// <inheritdoc />
    public override string Title => Strings.TitleUnlock;

    /// <summary>The passphrase being typed.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UnlockCommand))]
    public partial string Passphrase { get; set; } = string.Empty;

    private bool CanUnlock => Passphrase.Length > 0;

    /// <summary>Unlocks; the shell moves on when the daemon says it's running.</summary>
    [RelayCommand(CanExecute = nameof(CanUnlock))]
    public async Task UnlockAsync()
    {
        if (await RunAsync(() => Daemon.UnlockAsync(new UnlockRequest { Passphrase = Passphrase }).ResponseAsync))
        {
            Passphrase = string.Empty;
        }
    }
}

/// <summary>The SPEC §3.7 prompts: a folder moved or copied from another computer, or keys seen running elsewhere.</summary>
/// <param name="services">The platform services.</param>
/// <param name="ui">The UI thread.</param>
/// <param name="duplicate">Keys seen running elsewhere (re-key), rather than a moved or copied folder.</param>
public sealed partial class MoveOrCopyViewModel(PlatformServices services, IUiThread ui, bool duplicate) : PageViewModel(services, ui)
{
    /// <inheritdoc />
    public override string Title => IsDuplicate ? Strings.TitleDuplicate : Strings.TitleMoveOrCopy;

    /// <summary>Whether this is the duplicate-keys prompt.</summary>
    public bool IsDuplicate { get; } = duplicate;

    /// <summary>The passphrase that opens the keys.</summary>
    [ObservableProperty]
    public partial string Passphrase { get; set; } = string.Empty;

    /// <summary>This device's name, if it pairs again.</summary>
    [ObservableProperty]
    public partial string DeviceName { get; set; } = string.Empty;

    /// <summary>"I moved it here": binds the keys to this computer.</summary>
    [RelayCommand]
    public Task MovedAsync()
    {
        return RunAsync(() => Daemon.ResolveMoveOrCopyAsync(new ResolveMoveOrCopyRequest { Origin = FolderOrigin.Moved, Passphrase = Passphrase }).ResponseAsync);
    }

    /// <summary>"I copied it to add this computer": sets the copied keys aside; the device then pairs.</summary>
    [RelayCommand]
    public Task CopiedAsync()
    {
        return RunAsync(() => Daemon.ResolveMoveOrCopyAsync(new ResolveMoveOrCopyRequest { Origin = FolderOrigin.Copied, Passphrase = Passphrase, DeviceName = DeviceName }).ResponseAsync);
    }

    /// <summary>Re-keys this device after its keys were seen running elsewhere; it then pairs again.</summary>
    [RelayCommand]
    public Task RekeyAsync()
    {
        return RunAsync(() => Daemon.ResolveDuplicateAsync(new ResolveDuplicateRequest { Passphrase = Passphrase, DeviceName = DeviceName }).ResponseAsync);
    }
}

/// <summary>The onboarding's steps (DESIGN.md §9).</summary>
public enum OnboardingStep
{
    /// <summary>Create, add this device, or restore.</summary>
    Choose,

    /// <summary>Name and passphrase for a new identity.</summary>
    Create,

    /// <summary>The recovery phrase, shown once.</summary>
    ShowPhrase,

    /// <summary>Three of its words, to show it was written down.</summary>
    ConfirmPhrase,

    /// <summary>The relay (required, DESIGN.md §9).</summary>
    Relay,

    /// <summary>"Are you at home?": trust this network for local discovery (optional).</summary>
    TrustNetwork,

    /// <summary>The first invite.</summary>
    FirstInvite,

    /// <summary>Adding this device to an account: device name and passphrase.</summary>
    Join,

    /// <summary>The pairing QR, then comparing the 6-digit codes.</summary>
    Pairing,

    /// <summary>The recovery phrase and a new passphrase.</summary>
    Restore,

    /// <summary>Restored without a backup: a friend's invite brings the account back.</summary>
    Recover,
}

/// <summary>
/// The onboarding (TODO 4.4, DESIGN.md §9): create an identity (the phrase shown once and confirmed, a passphrase, a
/// relay, a trusted network, the first invite), add this device to an account (pairing with the confirmation code), or
/// restore from the recovery phrase.
/// </summary>
public sealed partial class OnboardingViewModel : PageViewModel
{
    private readonly INavigator _navigator;
    private string[] _phrase = [];

    /// <summary>Creates the onboarding, starting where the daemon stands (a pairing or a restore in progress).</summary>
    public OnboardingViewModel(PlatformServices services, IUiThread ui, INavigator navigator)
        : base(services, ui)
    {
        _navigator = navigator;
        Step = services.Daemon.Status?.State switch
        {
            DaemonState.Pairing => OnboardingStep.Pairing,
            DaemonState.Restoring => OnboardingStep.Recover,
            _ => OnboardingStep.Choose,
        };
        services.Daemon.Changed += (_, _) => ui.Post(FollowDaemon);
    }

    /// <inheritdoc />
    public override string Title => Strings.WelcomeToBitBook;

    /// <summary>The current step.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeepsScreen))]
    public partial OnboardingStep Step { get; set; }

    /// <summary>
    /// Whether the onboarding holds the screen though the daemon already runs: after creating an identity, the phrase,
    /// the relay, the network and the first invite come before the app. That starts while the identity is being created,
    /// because the daemon reports running before the call that unlocked it returns.
    /// </summary>
    public bool KeepsScreen => (Step == OnboardingStep.Create && IsBusy)
        || Step is OnboardingStep.ShowPhrase or OnboardingStep.ConfirmPhrase or OnboardingStep.Relay or OnboardingStep.TrustNetwork or OnboardingStep.FirstInvite;

    /// <summary>The recovery phrase as numbered words ("1. abandon"), to copy onto paper in order.</summary>
    public IReadOnlyList<string> PhraseWords => [.. RecoveryPhrase.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select((w, i) => Loc.Format(Strings.PhraseWord, i + 1, w))];

    /// <summary>The onboarding is done; the shell shows the app.</summary>
    public event EventHandler? Finished;

    /// <summary>Your name, as friends will see it.</summary>
    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    /// <summary>This device's name.</summary>
    [ObservableProperty]
    public partial string DeviceName { get; set; } = string.Empty;

    /// <summary>The passphrase.</summary>
    [ObservableProperty]
    public partial string Passphrase { get; set; } = string.Empty;

    /// <summary>The passphrase again.</summary>
    [ObservableProperty]
    public partial string PassphraseAgain { get; set; } = string.Empty;

    /// <summary>The recovery phrase: shown once (create), or typed (restore).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PhraseWords))]
    public partial string RecoveryPhrase { get; set; } = string.Empty;

    /// <summary>Which words to confirm (their 1-based positions).</summary>
    [ObservableProperty]
    public partial string ConfirmPrompt { get; set; } = string.Empty;

    /// <summary>The confirmed words, as typed.</summary>
    [ObservableProperty]
    public partial string ConfirmWords { get; set; } = string.Empty;

    /// <summary>The relay's address (https://…).</summary>
    [ObservableProperty]
    public partial string Relay { get; set; } = string.Empty;

    /// <summary>The pairing code to scan (PAIRING), and the confirmation code once a device scanned it.</summary>
    [ObservableProperty]
    public partial string PairingUri { get; set; } = string.Empty;

    /// <summary>The 6-digit code to compare.</summary>
    [ObservableProperty]
    public partial string PairingCode { get; set; } = string.Empty;

    /// <summary>A friend's invite link (recovery).</summary>
    [ObservableProperty]
    public partial string InviteLink { get; set; } = string.Empty;

    /// <summary>The first invite, once made.</summary>
    [ObservableProperty]
    public partial string FirstInviteUri { get; set; } = string.Empty;

    private int[] _positions = [];

    /// <summary>Goes to a path from the first step.</summary>
    [RelayCommand]
    public void Choose(OnboardingStep step)
    {
        Error = string.Empty;
        Step = step;
    }

    /// <summary>Back to the first step.</summary>
    [RelayCommand]
    public void Back()
    {
        Error = string.Empty;
        Step = OnboardingStep.Choose;
    }

    /// <summary>Creates the identity and unlocks; then shows the recovery phrase.</summary>
    [RelayCommand]
    public async Task CreateAsync()
    {
        if (!PassphraseOk())
        {
            return;
        }

        InitResponse? created = null;
        if (await RunAsync(async () =>
        {
            created = await Daemon.InitAsync(new InitRequest { Passphrase = Passphrase, Name = Name.Trim(), DeviceName = DeviceName.Trim() });
            await Daemon.UnlockAsync(new UnlockRequest { Passphrase = Passphrase });
        }))
        {
            RecoveryPhrase = created!.RecoveryPhrase;
            _phrase = RecoveryPhrase.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Passphrase = PassphraseAgain = string.Empty;
            Step = OnboardingStep.ShowPhrase;
        }
    }

    /// <summary>"I wrote it down": asks for three of its words.</summary>
    [RelayCommand]
    public void PhraseWritten()
    {
        _positions = [.. Enumerable.Range(0, _phrase.Length).OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue)).Take(3).Order()];
        ConfirmPrompt = Loc.Format(Strings.ConfirmWordsPrompt, string.Join(", ", _positions.Select(p => p + 1)));
        ConfirmWords = string.Empty;
        RecoveryPhrase = string.Empty;
        Step = OnboardingStep.ConfirmPhrase;
    }

    /// <summary>Checks the three words; shows the phrase again if they're wrong.</summary>
    [RelayCommand]
    public void ConfirmPhrase()
    {
        string[] typed = ConfirmWords.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (typed.Length == _positions.Length && typed.Select((w, i) => string.Equals(w, _phrase[_positions[i]], StringComparison.OrdinalIgnoreCase)).All(x => x))
        {
            _phrase = [];
            Error = string.Empty;
            Step = OnboardingStep.Relay;
            return;
        }

        Error = Strings.WordsDontMatch;
        RecoveryPhrase = string.Join(' ', _phrase);
        Step = OnboardingStep.ShowPhrase;
    }

    /// <summary>Saves the relay (a shared setting, so every own device uses it).</summary>
    [RelayCommand]
    public async Task SaveRelayAsync()
    {
        string relay = Relay.Trim();
        if (!Uri.TryCreate(relay, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            Error = Strings.RelayNeedsHttps;
            return;
        }

        if (await RunAsync(() => Daemon.SetSettingAsync(new SetSettingRequest { Key = "network.relays", Value = new SettingValue { List = new StringList { Items = { relay } } } }).ResponseAsync))
        {
            Step = OnboardingStep.TrustNetwork;
        }
    }

    /// <summary>
    /// "Not now": no relay yet (TODO 5.13, the owner's choice). Nothing is saved; the shell's "No relay" warning stays
    /// until one is added in Settings, since friends behind strict networks may not reach this device without it.
    /// </summary>
    [RelayCommand]
    public void SkipRelay()
    {
        Error = string.Empty;
        Step = OnboardingStep.TrustNetwork;
    }

    /// <summary>"Yes, I'm at home": local discovery on this network (SPEC §10.1); otherwise skipped.</summary>
    [RelayCommand]
    public async Task TrustNetworkAsync(bool trust)
    {
        if (trust && !await RunAsync(() => Daemon.SetSettingAsync(new SetSettingRequest { Key = "network.mdns", Value = new SettingValue { Text = "always" } }).ResponseAsync))
        {
            return;
        }

        Step = OnboardingStep.FirstInvite;
    }

    /// <summary>Makes the first invite.</summary>
    [RelayCommand]
    public async Task MakeInviteAsync()
    {
        InviteInfo? invite = null;
        if (await RunAsync(async () => invite = await Daemon.CreateInviteAsync(new CreateInviteRequest { ValidSeconds = 15 * 60 })))
        {
            FirstInviteUri = invite!.Uri;
        }
    }

    /// <summary>Finishes the onboarding (the shell shows the app, which it already would).</summary>
    [RelayCommand]
    public void Finish()
    {
        Step = OnboardingStep.Choose;
        Finished?.Invoke(this, EventArgs.Empty);
        _navigator.Notify(Strings.WelcomeToBitBook);
    }

    /// <summary>Adding this device: makes its keys and shows the pairing code.</summary>
    [RelayCommand]
    public async Task StartJoinAsync()
    {
        if (!PassphraseOk())
        {
            return;
        }

        Status? status = null;
        if (await RunAsync(async () => status = await Daemon.StartJoinAsync(new StartJoinRequest { Passphrase = Passphrase, DeviceName = DeviceName.Trim() })))
        {
            Passphrase = PassphraseAgain = string.Empty;
            PairingUri = status!.Pairing?.Uri ?? string.Empty;
            Step = OnboardingStep.Pairing;
        }
    }

    /// <summary>The codes match (or not): the existing device may add this one.</summary>
    [RelayCommand]
    public Task ConfirmPairingAsync(bool match)
    {
        return RunAsync(() => Daemon.ConfirmJoinAsync(new ConfirmJoinRequest { CodesMatch = match }).ResponseAsync);
    }

    /// <summary>Withdraws the pairing code.</summary>
    [RelayCommand]
    public async Task CancelPairingAsync()
    {
        if (await RunAsync(() => Daemon.CancelJoinAsync(new CancelJoinRequest()).ResponseAsync))
        {
            Step = OnboardingStep.Choose;
        }
    }

    /// <summary>Restores from the recovery phrase.</summary>
    [RelayCommand]
    public async Task RestoreAsync()
    {
        if (!PassphraseOk())
        {
            return;
        }

        if (await RunAsync(() => Daemon.RestoreAsync(new RestoreRequest { RecoveryPhrase = RecoveryPhrase.Trim(), Passphrase = Passphrase, DeviceName = DeviceName.Trim() }).ResponseAsync))
        {
            RecoveryPhrase = string.Empty;
        }
    }

    /// <summary>After a restore without a backup: a friend met again brings the account back.</summary>
    [RelayCommand]
    public Task RecoverAsync()
    {
        return RunAsync(() => Daemon.RecoverWithFriendAsync(new RecoverWithFriendRequest { InviteUri = InviteLink.Trim(), Passphrase = Passphrase }).ResponseAsync);
    }

    /// <summary>Scans a QR code (an invite for recovery) with the camera.</summary>
    [RelayCommand]
    public async Task ScanInviteAsync()
    {
        if (await Services.Qr.ScanCameraAsync(CancellationToken.None) is string link)
        {
            InviteLink = link;
        }
    }

    private bool PassphraseOk()
    {
        if (Passphrase.Length == 0 || Passphrase != PassphraseAgain)
        {
            Error = Passphrase.Length == 0 ? Strings.ChooseAPassphrase : Strings.PassphrasesDiffer;
            return false;
        }

        return true;
    }

    private void FollowDaemon()
    {
        Status? status = Services.Daemon.Status;
        if (status?.State == DaemonState.Pairing)
        {
            PairingUri = status.Pairing?.Uri ?? PairingUri;
            PairingCode = status.Pairing?.Code ?? string.Empty;
            Step = OnboardingStep.Pairing;
        }
        else if (status?.State == DaemonState.Restoring)
        {
            Step = OnboardingStep.Recover;
        }
    }
}
