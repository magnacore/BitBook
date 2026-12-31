// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;

namespace BitBook.Core.Keys;

/// <summary>
/// The machine binding stored in <c>device-key.enc</c> (SPEC §3.4, V11): it detects that a folder was copied to
/// another machine, OS user or container. A mismatch never blocks: it asks "moved or copied?" (SPEC §3.7).
/// </summary>
public static class MachineBinding
{
    /// <summary>The installation ID length in bytes.</summary>
    public const int InstallationIdLength = 16;

    /// <summary>
    /// <c>"blake3:" + hex(BLAKE3.derive_key("bitbook/v1/machine-binding", os_machine_id || installation_id))</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The installation ID isn't 16 bytes long.</exception>
    public static HashValue Compute(string osMachineId, ReadOnlySpan<byte> installationId)
    {
        ArgumentNullException.ThrowIfNull(osMachineId);
        if (installationId.Length != InstallationIdLength)
        {
            throw new ArgumentException($"The installation ID is {InstallationIdLength} bytes.", nameof(installationId));
        }

        byte[] input = [.. Encoding.UTF8.GetBytes(osMachineId), .. installationId];
        return new HashValue(Hashing.DeriveKey(DomainTags.MachineBinding, input));
    }

    /// <summary>
    /// The OS machine ID (SPEC §3.4), or an empty string if it isn't available: <c>/etc/machine-id</c> (then
    /// <c>/var/lib/dbus/machine-id</c>) on Linux, <c>IOPlatformUUID</c> on macOS, <c>MachineGuid</c> on Windows.
    /// </summary>
    public static string ReadOsMachineId()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                foreach (string path in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" })
                {
                    if (File.Exists(path))
                    {
                        return File.ReadAllText(path).Trim();
                    }
                }
            }
            else if (OperatingSystem.IsWindows())
            {
                using Microsoft.Win32.RegistryKey? key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                return key?.GetValue("MachineGuid") as string ?? string.Empty;
            }
            else if (OperatingSystem.IsMacOS())
            {
                return ReadMacPlatformUuid();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return string.Empty;
        }

        return string.Empty;
    }

    /// <summary>The default installation-ID file for this OS user (SPEC §3.4), outside the BitBook folder.</summary>
    public static string DefaultInstallationIdPath()
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BitBook", "installation-id");
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return OperatingSystem.IsMacOS()
            ? Path.Combine(home, "Library", "Application Support", "BitBook", "installation-id")
            : Path.Combine(home, ".config", "bitbook", "installation-id");
    }

    /// <summary>
    /// Reads the installation ID (32 lowercase hex characters, one trailing LF tolerated), or creates it with 16
    /// bytes from the OS CSPRNG if the file doesn't exist (SPEC §3.4, erratum E2).
    /// </summary>
    /// <exception cref="InvalidDataException">The file exists but isn't a valid installation ID.</exception>
    public static byte[] LoadOrCreateInstallationId(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (File.Exists(path))
        {
            string text = File.ReadAllText(path);
            if (text.EndsWith('\n'))
            {
                text = text[..^1];
            }

            if (text.Length != InstallationIdLength * 2 || !text.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
            {
                throw new InvalidDataException($"{path} isn't 32 lowercase hex characters.");
            }

            return Convert.FromHexString(text);
        }

        byte[] id = RandomNumberGenerator.GetBytes(InstallationIdLength);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, Convert.ToHexStringLower(id));
        return id;
    }

    private static string ReadMacPlatformUuid()
    {
        ProcessStartInfo start = new("/usr/sbin/ioreg", "-rd1 -c IOPlatformExpertDevice")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process? process = Process.Start(start);
        if (process is null)
        {
            return string.Empty;
        }

        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(5000);
        foreach (string line in output.Split('\n'))
        {
            int at = line.IndexOf("\"IOPlatformUUID\"", StringComparison.Ordinal);
            if (at >= 0)
            {
                string[] parts = line[at..].Split('"');
                return parts.Length >= 4 ? parts[3] : string.Empty;
            }
        }

        return string.Empty;
    }
}
