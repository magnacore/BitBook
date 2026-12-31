// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BitBook.Plugins.Host;

/// <summary>An installed plugin, as the registry keeps it.</summary>
/// <param name="Id">Its id.</param>
/// <param name="Version">Its version.</param>
/// <param name="Enabled">Whether it runs.</param>
/// <param name="Granted">The permissions the user granted (a subset of what it asks for).</param>
/// <param name="PackageHash">The package's BLAKE3, as the consent dialog showed it.</param>
/// <param name="Signature">Its signature state.</param>
/// <param name="Author">The signing author, if signed.</param>
/// <param name="Disabled">Why the host disabled it (crashes), or null.</param>
public sealed record InstalledPlugin(
    string Id, string Version, bool Enabled, IReadOnlyList<string> Granted, string PackageHash, SignatureState Signature, string? Author, string? Disabled = null);

/// <summary>
/// Where plugins live (docs/design/plugin-api.md §7): their code in <c>.local/plugins/&lt;id&gt;/&lt;version&gt;/</c>,
/// the registry in <c>.local/plugins/plugins.json</c>, and each plugin's own data in
/// <c>.local/plugins-data/&lt;id&gt;/</c>, the only place it may write. All of it is this device's, never synced.
/// </summary>
/// <param name="folder">The BitBook folder.</param>
public sealed class PluginStore(string folder)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private readonly Lock _gate = new();

    /// <summary><c>.local/plugins</c>.</summary>
    public string Root => Path.Combine(folder, ".local", "plugins");

    private string RegistryFile => Path.Combine(Root, "plugins.json");

    /// <summary>The installed plugins.</summary>
    public IReadOnlyList<InstalledPlugin> List()
    {
        lock (_gate)
        {
            return File.Exists(RegistryFile) ? JsonSerializer.Deserialize<List<InstalledPlugin>>(File.ReadAllText(RegistryFile), Json) ?? [] : [];
        }
    }

    /// <summary>One plugin, or null.</summary>
    public InstalledPlugin? Find(string id) => List().FirstOrDefault(p => p.Id == id);

    /// <summary>Adds or replaces a plugin's entry.</summary>
    public void Save(InstalledPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        lock (_gate)
        {
            List<InstalledPlugin> all = [.. List().Where(p => p.Id != plugin.Id), plugin];
            Write(all);
        }
    }

    /// <summary>Removes a plugin's entry.</summary>
    public void Remove(string id)
    {
        lock (_gate)
        {
            Write([.. List().Where(p => p.Id != id)]);
        }
    }

    /// <summary>A plugin version's code directory.</summary>
    public string CodeDirectory(string id, string version) => Path.Combine(Root, id, version);

    /// <summary>A plugin's private data directory (created).</summary>
    public string DataDirectory(string id)
    {
        string path = Path.Combine(folder, ".local", "plugins-data", id);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Writes a version's files (a new directory, then moved into place, never over another version).</summary>
    public void WriteCode(string id, string version, IReadOnlyDictionary<string, byte[]> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        string target = CodeDirectory(id, version);
        string staging = target + ".new-" + Guid.NewGuid().ToString("N")[..8];
        foreach ((string path, byte[] content) in files)
        {
            // Paths were checked when the package was read; the full path is checked again to stay inside.
            string full = Path.GetFullPath(Path.Combine(staging, path));
            if (!full.StartsWith(Path.GetFullPath(staging) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"{path} would land outside the plugin's directory.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, content);
        }

        if (Directory.Exists(target))
        {
            Directory.Delete(target, recursive: true);
        }

        PatientFile.MoveDirectory(staging, target);
    }

    /// <summary>
    /// Removes a plugin's code and data (docs/design/plugin-api.md §7.5). Its data is moved to <c>.local/trash/</c>, as every
    /// removal in BitBook is, never deleted (it may hold what the user imported).
    /// </summary>
    public void RemoveFiles(string id, DateTimeOffset now)
    {
        string code = Path.Combine(Root, id);
        if (Directory.Exists(code))
        {
            Directory.Delete(code, recursive: true);
        }

        string data = Path.Combine(folder, ".local", "plugins-data", id);
        if (Directory.Exists(data))
        {
            string trash = Path.Combine(folder, ".local", "trash", $"plugin-{id}-{now:yyyyMMdd'T'HHmmss'Z'}");
            Directory.CreateDirectory(Path.GetDirectoryName(trash)!);
            PatientFile.MoveDirectory(data, trash);
        }
    }

    private void Write(List<InstalledPlugin> all)
    {
        Directory.CreateDirectory(Root);
        string temporary = RegistryFile + ".new";
        File.WriteAllText(temporary, JsonSerializer.Serialize(all.OrderBy(p => p.Id, StringComparer.Ordinal), Json));
        PatientFile.Move(temporary, RegistryFile, overwrite: true);
    }
}
