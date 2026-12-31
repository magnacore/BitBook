// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using BitBook.Core.Formats;
using BitBook.Core.Settings;

namespace BitBook.Daemon;

/// <summary>
/// The folder's <c>bitbook.toml</c> (SPEC §15): read strictly, changed one key at a time keeping its comments
/// (<see cref="SettingsFile.TrySet"/>), and rewritten with the effective shared values from the self feed "for
/// readability". Every write goes to a temporary file in <c>.local/tmp/</c> and is moved into place. Thread-safe.
/// </summary>
/// <param name="folder">The BitBook folder.</param>
public sealed class SettingsStore(string folder)
{
    private readonly Lock _lock = new();

    /// <summary>The file's path.</summary>
    public string FilePath { get; } = Path.Combine(folder, "bitbook.toml");

    /// <summary>
    /// The file's settings (the defaults when there's no file), or why it can't be used (E7: a wrong value is never
    /// guessed at), and the unknown keys it keeps.
    /// </summary>
    public (BitBookSettings? Settings, string? Problem, IReadOnlyList<SettingsProblem> Warnings) Load()
    {
        lock (_lock)
        {
            if (!File.Exists(FilePath))
            {
                return (BitBookSettings.Default, null, []);
            }

            return SettingsFile.TryParse(File.ReadAllText(FilePath), out BitBookSettings? settings, out IReadOnlyList<SettingsProblem> errors, out IReadOnlyList<SettingsProblem> warnings)
                ? (settings, null, warnings)
                : (null, $"bitbook.toml can't be used: {string.Join("; ", errors)}", warnings);
        }
    }

    /// <summary>Sets one key in the file (creating it from the defaults if needed). Returns why it can't be, or null.</summary>
    public string? Set(string key, JsonValue value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        lock (_lock)
        {
            string text = File.Exists(FilePath) ? File.ReadAllText(FilePath) : SettingsFile.DefaultText;
            string? refused = SettingsFile.TrySet(text, key, value, out string updated);
            if (refused is null)
            {
                Write(updated);
            }

            return refused;
        }
    }

    /// <summary>
    /// The effective settings: the file's, with the self feed's shared values over them (SPEC §15), which are written
    /// back to the file when they differ. <see langword="null"/> when the file can't be used.
    /// </summary>
    /// <param name="shared">The folded <c>setting.set</c> values.</param>
    /// <param name="ignored">Keys that aren't shared, or values that aren't valid: ignored (SPEC §15).</param>
    public BitBookSettings? ApplyShared(IReadOnlyDictionary<string, JsonValue> shared, out IReadOnlyList<string> ignored)
    {
        ArgumentNullException.ThrowIfNull(shared);
        lock (_lock)
        {
            ignored = [];
            string text = File.Exists(FilePath) ? File.ReadAllText(FilePath) : SettingsFile.DefaultText;
            if (!SettingsFile.TryParse(text, out BitBookSettings? file, out _, out _))
            {
                return null;
            }

            BitBookSettings effective = SettingsFile.ApplyShared(file, shared, out ignored);
            string written = SettingsFile.WriteShared(text, effective);
            if (!ReferenceEquals(written, text) || !File.Exists(FilePath))
            {
                Write(written);
            }

            return effective;
        }
    }

    private void Write(string text)
    {
        string temporary = Path.Combine(folder, ".local", "tmp", $"{Guid.NewGuid():N}.toml");
        Directory.CreateDirectory(Path.GetDirectoryName(temporary)!);
        File.WriteAllText(temporary, text);
        PatientFile.Move(temporary, FilePath, overwrite: true);
    }
}
