// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using BitBook.Contracts;
using BitBook.Core.Formats;
using BitBook.Core.Settings;

namespace BitBook.Daemon.Box;

/// <summary>
/// A box's folder (docs/design/friend-group-node.md §2): <c>bitbook.toml</c>, the settings every new place starts with;
/// <c>places/&lt;name&gt;/</c>, a BitBook folder each; and <c>removed/&lt;name&gt;-&lt;time&gt;/</c>. The places are the folders
/// that are there: no second list says otherwise. Nothing is ever deleted here.
/// </summary>
/// <param name="path">The folder.</param>
/// <param name="clock">Dates a removed place.</param>
internal sealed class BoxFolder(string path, TimeProvider clock)
{
    private const int LongestName = 40;

    /// <summary>The settings new places start with.</summary>
    public string SettingsPath { get; } = Path.Combine(path, "bitbook.toml");

    private string PlacesPath { get; } = Path.Combine(path, "places");

    /// <summary>Makes what's missing: private directories, and settings with <c>unlock.mode = "plaintext"</c> (nobody is there to type a passphrase).</summary>
    public void Prepare()
    {
        MakePrivate(path);
        MakePrivate(PlacesPath);
        if (File.Exists(SettingsPath))
        {
            return;
        }

        string? refused = SettingsFile.TrySet(SettingsFile.DefaultText, "unlock.mode", new JsonString("plaintext"), out string text);
        File.WriteAllText(SettingsPath, refused is null ? text : throw new InvalidOperationException(refused));
    }

    /// <summary>The names of the places, in order.</summary>
    public IReadOnlyList<string> Names()
    {
        return [.. Directory.EnumerateDirectories(PlacesPath).Select(d => Path.GetFileName(d)).Where(n => NameProblem(n) is null).Order(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>A place's folder.</summary>
    public string FolderOf(string name) => Path.Combine(PlacesPath, name);

    /// <summary>Why <paramref name="name"/> can't be a place's name, or <see langword="null"/>. It becomes a folder's name, so it holds nothing a path could be made of.</summary>
    public static string? NameProblem(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.Length is 0 or > LongestName ? $"A place's name has 1 to {LongestName} characters."
            : name != name.Trim() ? "A place's name doesn't begin or end with a space."
            : name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_') ? null
            : "A place's name has only letters, digits, spaces, - and _.";
    }

    /// <summary>Whether a setting is the box's: what every device on it uses. The others belong to the account a device is on, and how a box unlocks isn't a choice.</summary>
    public static bool HasSetting(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return key == "storage.disk_cap_gb" || key.StartsWith("network.", StringComparison.Ordinal);
    }

    /// <summary>The box's settings.</summary>
    /// <exception cref="InvalidOperationException">The file can't be used.</exception>
    public IReadOnlyList<SettingValue> Settings()
    {
        return SettingsFile.TryParse(File.ReadAllText(SettingsPath), out BitBookSettings? settings, out IReadOnlyList<SettingsProblem> errors, out _)
            ? [.. SettingsFile.Describe(settings).Where(s => HasSetting(s.Key))]
            : throw Unusable(errors);
    }

    /// <summary>Changes a setting for the places that are still to come. Returns why it can't be, or <see langword="null"/>.</summary>
    public string? Set(string key, JsonValue value)
    {
        string? refused = SettingsFile.TrySet(File.ReadAllText(SettingsPath), key, value, out string updated);
        if (refused is null)
        {
            string making = Path.Combine(path, $".settings-{Guid.NewGuid():N}");
            File.WriteAllText(making, updated);
            PatientFile.Move(making, SettingsPath, overwrite: true);
        }

        return refused;
    }

    /// <summary>Makes a place with the box's settings.</summary>
    /// <exception cref="InvalidOperationException">The box's settings can't be used.</exception>
    public void Add(string name)
    {
        string settings = File.ReadAllText(SettingsPath);
        if (!SettingsFile.TryParse(settings, out _, out IReadOnlyList<SettingsProblem> errors, out _))
        {
            throw Unusable(errors);
        }

        // The settings are there before the folder has its name: a place never starts with others.
        string making = Path.Combine(path, $".adding-{Guid.NewGuid():N}");
        MakePrivate(making);
        File.WriteAllText(Path.Combine(making, "bitbook.toml"), settings);
        PatientFile.MoveDirectory(making, FolderOf(name));
    }

    /// <summary>Moves a stopped place to <c>removed/</c>; where it is now.</summary>
    public string Remove(string name)
    {
        string removed = Path.Combine(path, "removed");
        MakePrivate(removed);
        string target = Path.Combine(removed, $"{name}-{clock.GetUtcNow().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}");
        for (int i = 2; Directory.Exists(target); i++)
        {
            target = Path.Combine(removed, $"{name}-{clock.GetUtcNow().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}-{i}");
        }

        PatientFile.MoveDirectory(FolderOf(name), target);
        return target;
    }

    /// <summary>What a place takes on the disk, in bytes (files that go away meanwhile don't count).</summary>
    public long SizeOf(string name)
    {
        long total = 0;
        foreach (FileInfo file in new DirectoryInfo(FolderOf(name)).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            try
            {
                total += file.Length;
            }
            catch (FileNotFoundException)
            {
                // Its daemon replaced or removed it just now.
            }
        }

        return total;
    }

    private InvalidOperationException Unusable(IReadOnlyList<SettingsProblem> errors) => new($"{SettingsPath} can't be used: {string.Join("; ", errors)}");

    private static void MakePrivate(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
        }
        else
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
