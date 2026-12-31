// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using BitBook.App.Services;
using BitBook.Contracts;
using Microsoft.Win32;

namespace BitBook.Desktop;

/// <summary>What the computer runs at sign-in.</summary>
/// <param name="Program">The program's full path.</param>
/// <param name="Arguments">Its arguments.</param>
public sealed record SignInCommand(string Program, IReadOnlyList<string> Arguments);

/// <summary>Where this system keeps what it starts at sign-in, for the current user only.</summary>
public interface ISignInEntry
{
    /// <summary>Whether BitBook's entry is there.</summary>
    public bool Exists { get; }

    /// <summary>Writes the entry, or brings it up to date.</summary>
    public void Write(SignInCommand command);

    /// <summary>Removes the entry, if it's there.</summary>
    public void Remove();
}

/// <summary>
/// Starts the folder's daemon when the user signs in to the computer (TODO 5.7e), so posts come and go before the app is
/// opened. An entry of the user's own on each system, which needs no administrator: a file in <c>~/.config/autostart</c>
/// on Linux, a launch agent on macOS, the <c>Run</c> key on Windows.
/// </summary>
/// <param name="entry">Where this system keeps it.</param>
/// <param name="command">What to run.</param>
public sealed class StartAtSignIn(ISignInEntry entry, SignInCommand command) : IStartAtSignIn
{
    /// <summary>The argument that makes the desktop app only start the daemon and end (Windows).</summary>
    public const string BackgroundArgument = "--background";

    /// <inheritdoc />
    public bool IsOn => entry.Exists;

    /// <summary>This computer's, for <paramref name="folder"/>, or <see langword="null"/> where BitBook can't be found again at the next sign-in.</summary>
    public static StartAtSignIn? ForThisComputer(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        bool usual = full == Path.TrimEndingDirectorySeparator(Path.GetFullPath(DaemonEndpoint.DefaultFolder()));
        string[] which = usual ? [] : ["--folder", full];

        // Another folder has an entry of its own beside the usual one's.
        string suffix = usual ? string.Empty : "-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..8];
        string? daemon = Executables.Find("bitbookd", AppContext.BaseDirectory);
        if (OperatingSystem.IsWindows())
        {
            // Not bitbookd itself: Windows would open a console window for it.
            return Environment.ProcessPath is { } app ? new StartAtSignIn(new RunKeyEntry("BitBook" + suffix), new SignInCommand(app, [BackgroundArgument, .. which])) : null;
        }

        if (OperatingSystem.IsMacOS())
        {
            // An app opened where it was downloaded runs from a copy that's gone at the next sign-in.
            return daemon is null || daemon.Contains("/AppTranslocation/", StringComparison.Ordinal)
                ? null
                : new StartAtSignIn(new LaunchAgentEntry(Home("Library", "LaunchAgents"), "io.github.magnacore.BitBook.daemon" + suffix), new SignInCommand(daemon, which));
        }

        string config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } set && Path.IsPathFullyQualified(set) ? set : Home(".config");
        SignInCommand? command = Environment.GetEnvironmentVariable("APPIMAGE") is { Length: > 0 } image && File.Exists(image)
            ? new SignInCommand(image, ["bitbookd", .. which]) // the mounted copy is gone at the next sign-in: the file itself starts it
            : daemon is not null ? new SignInCommand(daemon, which) : null;
        return command is null ? null : new StartAtSignIn(new AutostartEntry(Path.Combine(config, "autostart"), "bitbook-daemon" + suffix), command);

        static string Home(params string[] parts) => Path.Combine([Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), .. parts]);
    }

    /// <inheritdoc />
    public void Change(bool wanted)
    {
        if (wanted)
        {
            entry.Write(command);
        }
        else
        {
            entry.Remove();
        }
    }

    /// <summary>
    /// Points an entry that's there to the BitBook that runs now: a newer AppImage has another name, an app may have been
    /// moved. Never throws: an entry that can't be written stays as it is.
    /// </summary>
    public void Refresh()
    {
        try
        {
            if (entry.Exists)
            {
                entry.Write(command);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
            // The Settings page says what's wrong when the user changes it there.
        }
    }
}

/// <summary>An entry kept as a file, written only when it changes.</summary>
/// <param name="path">The file.</param>
public abstract class SignInFile(string path) : ISignInEntry
{
    /// <inheritdoc />
    public bool Exists => File.Exists(path);

    /// <inheritdoc />
    public void Write(SignInCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        string text = Text(command);
        if (Exists && File.ReadAllText(path) == text)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".new";
        File.WriteAllText(temporary, text);
        File.Move(temporary, path, overwrite: true);
    }

    /// <inheritdoc />
    public void Remove()
    {
        if (Exists)
        {
            File.Delete(path);
        }
    }

    /// <summary>The file's content for <paramref name="command"/>.</summary>
    protected abstract string Text(SignInCommand command);
}

/// <summary>Linux: a desktop entry in the autostart folder (freedesktop's Desktop Application Autostart Specification).</summary>
/// <param name="folder">The autostart folder.</param>
/// <param name="name">The entry's name.</param>
public sealed class AutostartEntry(string folder, string name) : SignInFile(Path.Combine(folder, name + ".desktop"))
{
    /// <inheritdoc />
    protected override string Text(SignInCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        // TryExec: a BitBook that's gone (an old AppImage, deleted) isn't started, and nothing complains.
        return $"""
            [Desktop Entry]
            Type=Application
            Name=BitBook (background)
            Comment=Syncs your BitBook folder with your friends
            Exec={string.Join(' ', new[] { command.Program }.Concat(command.Arguments).Select(Argument))}
            TryExec={Value(command.Program)}
            Terminal=false
            NoDisplay=true

            """.ReplaceLineEndings("\n");
    }

    /// <summary>One argument of <c>Exec</c>: quoted, with the characters escaped that keep a meaning in quotes, and <c>%</c> doubled.</summary>
    private static string Argument(string argument)
    {
        StringBuilder quoted = new("\"");
        foreach (char c in argument)
        {
            quoted.Append(c switch { '"' or '`' or '$' or '\\' => "\\" + c, '%' => "%%", _ => c.ToString() });
        }

        return Value(quoted.Append('"').ToString());
    }

    /// <summary>A value of the file, in which a backslash and a line break are written escaped.</summary>
    private static string Value(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
}

/// <summary>macOS: a launch agent of the user's.</summary>
/// <param name="folder">The launch agents' folder.</param>
/// <param name="label">The agent's label.</param>
public sealed class LaunchAgentEntry(string folder, string label) : SignInFile(Path.Combine(folder, label + ".plist"))
{
    /// <inheritdoc />
    protected override string Text(SignInCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        XElement agent = new("plist", new XAttribute("version", "1.0"), new XElement(
            "dict",
            new XElement("key", "Label"), new XElement("string", label),
            new XElement("key", "ProgramArguments"), new XElement("array", new[] { command.Program }.Concat(command.Arguments).Select(a => new XElement("string", a))),
            new XElement("key", "RunAtLoad"), new XElement("true"),
            new XElement("key", "ProcessType"), new XElement("string", "Background")));
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            {agent}

            """.ReplaceLineEndings("\n");
    }
}

/// <summary>Windows: a value of the user's <c>Run</c> key.</summary>
/// <param name="name">The value's name.</param>
/// <param name="key">The key (only tests use another).</param>
[SupportedOSPlatform("windows")]
public sealed class RunKeyEntry(string name, string key = @"Software\Microsoft\Windows\CurrentVersion\Run") : ISignInEntry
{
    /// <inheritdoc />
    public bool Exists
    {
        get
        {
            using RegistryKey? run = Registry.CurrentUser.OpenSubKey(key);
            return run?.GetValue(name) is string;
        }
    }

    /// <inheritdoc />
    public void Write(SignInCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        using RegistryKey run = Registry.CurrentUser.CreateSubKey(key);
        run.SetValue(name, string.Join(' ', new[] { command.Program }.Concat(command.Arguments).Select(Quoted)), RegistryValueKind.String);
    }

    /// <inheritdoc />
    public void Remove()
    {
        using RegistryKey? run = Registry.CurrentUser.OpenSubKey(key, writable: true);
        run?.DeleteValue(name, throwOnMissingValue: false);
    }

    /// <summary>An argument in quotes. Paths hold none; backslashes before the closing one are doubled (<c>D:\</c>).</summary>
    private static string Quoted(string argument)
    {
        int slashes = argument.Length - argument.TrimEnd('\\').Length;
        return $"\"{argument}{new string('\\', slashes)}\"";
    }
}
