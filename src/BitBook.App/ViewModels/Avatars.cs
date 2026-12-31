// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.App.Services;
using BitBook.Contracts.Daemon.V1;
using CommunityToolkit.Mvvm.ComponentModel;
using Grpc.Core;

namespace BitBook.App.ViewModels;

/// <summary>The six person colours (<c>Person1</c>–<c>Person6</c> in the theme, DESIGN.md §3.1).</summary>
public enum PersonTone
{
    /// <summary><c>Person1</c>.</summary>
    One,

    /// <summary><c>Person2</c>.</summary>
    Two,

    /// <summary><c>Person3</c>.</summary>
    Three,

    /// <summary><c>Person4</c>.</summary>
    Four,

    /// <summary><c>Person5</c>.</summary>
    Five,

    /// <summary><c>Person6</c>.</summary>
    Six,
}

/// <summary>
/// Someone's avatar (DESIGN.md §6, TODO 5.18): their photo when their profile names one and it's in the folder, else
/// their initials. One instance per person (<see cref="Avatars"/>), shared by every place that shows them, so a new photo
/// appears everywhere at once.
/// </summary>
/// <param name="identity">Whose avatar (bb1…).</param>
/// <param name="name">Their name, for the initials.</param>
public sealed partial class AvatarViewModel(string identity, string name) : ObservableObject
{
    /// <summary>Whose avatar.</summary>
    public string Identity { get; } = identity;

    /// <summary>
    /// Which of the six person colours stands behind the initials (DESIGN.md §3.1): from the identity, so someone keeps
    /// theirs on every device and after a change of name.
    /// </summary>
    public PersonTone Tone { get; } = ToneOf(identity);

    /// <summary>Their name (the initials follow it).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Initials))]
    public partial string Name { get; set; } = name;

    /// <summary>The initials shown without a photo.</summary>
    public string Initials => Display.Initials(Name);

    /// <summary>The photo's local path, or <see langword="null"/> while there's none here.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPicture))]
    public partial string? PicturePath { get; set; }

    /// <summary>Whether the photo is shown.</summary>
    public bool HasPicture => PicturePath is not null;

    /// <summary>The same for the same identity everywhere (<see cref="string.GetHashCode()"/> differs per run).</summary>
    private static PersonTone ToneOf(string identity)
    {
        uint sum = 0;
        foreach (char c in identity ?? string.Empty)
        {
            sum = unchecked((sum * 31) + c);
        }

        return (PersonTone)(sum % 6);
    }
}

/// <summary>
/// Everyone's avatars, loaded once from their profile (<c>GetProfile</c>) and loaded again when their <c>main</c> feed
/// changes (<see cref="OnEvent"/>), which is where the profile and its photo live (SPEC §6.5). Used on the UI thread.
/// </summary>
/// <param name="services">The platform services (the daemon and the folder).</param>
public sealed class Avatars(PlatformServices services)
{
    private readonly Dictionary<string, AvatarViewModel> _known = new(StringComparer.Ordinal);

    /// <summary>The avatar of <paramref name="identity"/>, named <paramref name="name"/> (kept current when it's given).</summary>
    public AvatarViewModel For(string identity, string name)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (_known.TryGetValue(identity, out AvatarViewModel? avatar))
        {
            if (!string.IsNullOrEmpty(name))
            {
                avatar.Name = name;
            }

            return avatar;
        }

        avatar = new AvatarViewModel(identity, name ?? string.Empty);
        _known[identity] = avatar;
        _ = LoadAsync(avatar);
        return avatar;
    }

    /// <summary>Loads again the avatars whose profile may have changed: a <c>main</c> feed updated or published.</summary>
    public void OnEvent(DaemonEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        string? owner = item.FeedUpdated is { Feed: "main" } updated ? updated.Owner
            : item.Published is { Feed: "main" } ? services.Daemon.Status?.Identity
            : null;
        if (owner is not null && _known.TryGetValue(owner, out AvatarViewModel? avatar))
        {
            _ = LoadAsync(avatar);
        }
    }

    /// <summary>Loads <paramref name="identity"/>'s avatar again now (after changing one's own photo).</summary>
    public Task RefreshAsync(string identity) => _known.TryGetValue(identity, out AvatarViewModel? avatar) ? LoadAsync(avatar) : Task.CompletedTask;

    private async Task LoadAsync(AvatarViewModel avatar)
    {
        try
        {
            Profile profile = await services.Daemon.Client.GetProfileAsync(new GetProfileRequest { Identity = avatar.Identity });
            if (profile.Name.Length > 0)
            {
                avatar.Name = profile.Name;
            }

            string self = services.Daemon.Status?.Identity ?? string.Empty;
            string? path = profile.Avatar.Length > 0 ? FolderPaths.FileInFeed(services.Folder.Folder, self, avatar.Identity, "main", profile.Avatar) : null;
            avatar.PicturePath = path is not null && File.Exists(path) ? path : null;
        }
        catch (Exception e) when (e is RpcException or InvalidOperationException or ArgumentException)
        {
            // No profile held, or no daemon now: the initials stay, and the next change of their feed tries again.
        }
    }
}
