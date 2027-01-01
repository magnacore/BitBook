// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace BitBook.Daemon.Media;

/// <summary>
/// Tells the system that a file came from someone else, as browsers do (TODO 5.43): Windows warns before it runs such a
/// program and opens such a document protected ("mark of the web"); macOS checks a program before its first start
/// (quarantine). The file's bytes stay as they are. Linux has nothing like it.
/// </summary>
internal static class DownloadMark
{
    /// <summary>The Windows stream that holds the mark.</summary>
    internal const string WindowsStream = ":Zone.Identifier";

    /// <summary>The macOS attribute that holds the mark.</summary>
    internal const string MacAttribute = "com.apple.quarantine";

    /// <summary>Marks the file at <paramref name="path"/>, where the system and the disk know such marks.</summary>
    public static void Set(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Zone 3: the internet.
                File.WriteAllText(path + WindowsStream, "[ZoneTransfer]\r\nZoneId=3\r\n");
            }
            else if (OperatingSystem.IsMacOS())
            {
                string time = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString("x8", CultureInfo.InvariantCulture);
                byte[] value = Encoding.ASCII.GetBytes($"0081;{time};BitBook;");
                _ = SetAttribute(Encoding.UTF8.GetBytes(path + '\0'), Encoding.UTF8.GetBytes(MacAttribute + '\0'), value, (nuint)value.Length, 0, 0);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // A disk that keeps no marks (FAT, a network share): the app's own rule about opening files still holds.
        }
    }

    [DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
    private static extern int SetAttribute(byte[] path, byte[] name, byte[] value, nuint size, uint position, int options);
}
