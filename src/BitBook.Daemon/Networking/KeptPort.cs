// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using BitBook.Contracts;

namespace BitBook.Daemon.Networking;

/// <summary>
/// The UDP port this device listened on last (TODO 5.34), in <c>.local/port</c>: it asks for the same one at the next
/// start. Friends know a device by the addresses it told them; with a new port at every start, two devices that were both
/// restarted never found each other again without a relay or the DHT. Only a cache: without it, any free port.
/// </summary>
public static class KeptPort
{
    /// <summary>The port to ask for, or 0 for any.</summary>
    /// <param name="folder">The BitBook folder.</param>
    public static int Read(string folder)
    {
        try
        {
            string path = PathIn(folder);
            return File.Exists(path) && int.TryParse(File.ReadAllText(path).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is > 0 and <= ushort.MaxValue ? port : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>Remembers <paramref name="port"/> for the next start (0, unknown, changes nothing).</summary>
    /// <param name="folder">The BitBook folder.</param>
    /// <param name="port">The port the network listens on.</param>
    public static void Write(string folder, int port)
    {
        if (port == 0 || port == Read(folder))
        {
            return;
        }

        try
        {
            string path = PathIn(folder);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + ".new";
            File.WriteAllText(temporary, port.ToString(CultureInfo.InvariantCulture) + "\n");
            PatientFile.Move(temporary, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The next start takes any port, as before.
        }
    }

    private static string PathIn(string folder) => Path.Combine(folder, ".local", "port");
}
