// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;

namespace BitBook.Daemon;

/// <summary>
/// The OS keyring, for <c>unlock.mode = "keyring"</c> (SPEC §3.4): it holds a device's 32-byte wrapping key under
/// <c>bitbook-device-key-&lt;installation id&gt;</c>, so an unattended device unlocks without a passphrase and without
/// its key file alone being enough.
/// </summary>
public interface IKeyring
{
    /// <summary>Whether a keyring can be used here (and why not, in plain words, if not).</summary>
    public bool IsAvailable(out string? why);

    /// <summary>The secret stored under <paramref name="name"/>, or <see langword="null"/>.</summary>
    public byte[]? Read(string name);

    /// <summary>Stores <paramref name="secret"/> under <paramref name="name"/>, replacing any; whether it worked.</summary>
    public bool Store(string name, ReadOnlySpan<byte> secret);
}

/// <summary>
/// The freedesktop Secret Service (GNOME Keyring, KWallet) through <c>secret-tool</c> (libsecret). The secret goes
/// through standard input, never the command line (other users can read a process's arguments). macOS and Windows
/// keyrings come with their own implementations; until then <c>keyring</c> is refused there and <c>plaintext</c>
/// (a 0600 file) is the unattended choice.
/// </summary>
public sealed class SecretToolKeyring : IKeyring
{
    private const string Service = "bitbook";
    private readonly string? _tool = OperatingSystem.IsLinux() ? Find("secret-tool") : null;

    /// <inheritdoc />
    public bool IsAvailable(out string? why)
    {
        why = !OperatingSystem.IsLinux() ? "The OS keyring is supported on Linux for now; use unlock.mode = \"plaintext\" here."
            : _tool is null ? "secret-tool isn't installed (package libsecret-tools), so the keyring can't be used."
            : null;
        return why is null;
    }

    /// <inheritdoc />
    public byte[]? Read(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (_tool is null)
        {
            return null;
        }

        (int exit, string output) = Run(["lookup", "service", Service, "account", name], input: null);
        if (exit != 0)
        {
            return null;
        }

        try
        {
            byte[] secret = Convert.FromBase64String(output.Trim());
            return secret.Length == 32 ? secret : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public bool Store(string name, ReadOnlySpan<byte> secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _tool is not null && Run(["store", "--label", $"BitBook device key ({name})", "service", Service, "account", name], Convert.ToBase64String(secret)).Exit == 0;
    }

    private (int Exit, string Output) Run(IReadOnlyList<string> args, string? input)
    {
        ProcessStartInfo start = new(_tool!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        try
        {
            using Process process = Process.Start(start) ?? throw new InvalidOperationException("secret-tool didn't start");
            if (input is not null)
            {
                process.StandardInput.Write(input);
            }

            process.StandardInput.Close();
            string output = process.StandardOutput.ReadToEnd();
            _ = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(TimeSpan.FromSeconds(30)))
            {
                process.Kill(entireProcessTree: true);
                return (-1, string.Empty);
            }

            return (process.ExitCode, output);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return (-1, string.Empty);
        }
    }

    private static string? Find(string name)
    {
        return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(Path.IsPathFullyQualified).Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
    }
}
