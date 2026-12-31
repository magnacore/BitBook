// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Invites;

namespace BitBook.Daemon.Invites;

/// <summary>What became of a presented invite token.</summary>
public enum TokenCheck
{
    /// <summary>Valid: it's now used up.</summary>
    Accepted,

    /// <summary>Not issued here, already used, or revoked.</summary>
    Unknown,

    /// <summary>Issued here, but expired.</summary>
    Expired,
}

/// <summary>An outstanding invite.</summary>
/// <param name="Token">The token (base64url).</param>
/// <param name="Uri">The invite URI, to show its QR code again.</param>
/// <param name="Created">When it was made.</param>
/// <param name="Expires">When it expires.</param>
public sealed record OutstandingInvite(string Token, string Uri, DateTimeOffset Created, DateTimeOffset Expires);

/// <summary>
/// The outstanding invites in <c>.local/invites.json</c> (SPEC §9.2): each token is single-use and expires. Like all of
/// <c>.local/</c> it's a cache: if it's lost, outstanding invites simply stop working. Expired entries are dropped on
/// every change. Thread-safe; writes replace the file atomically.
/// </summary>
public sealed class InviteStore
{
    private readonly Lock _lock = new();
    private readonly string _path;
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, OutstandingInvite> _invites;

    /// <summary>Loads the store of <paramref name="folder"/>. A damaged file is set aside and starts empty.</summary>
    public InviteStore(string folder, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(folder);
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _path = Path.Combine(folder, ".local", "invites.json");
        _invites = Load(_path);
    }

    /// <summary>Adds a new invite.</summary>
    public OutstandingInvite Add(Invite invite)
    {
        ArgumentNullException.ThrowIfNull(invite);
        OutstandingInvite entry = new(invite.TokenText, invite.ToUri(), _clock.GetUtcNow(), invite.Expires);
        lock (_lock)
        {
            _invites[entry.Token] = entry;
            Save();
        }

        return entry;
    }

    /// <summary>Checks a presented token and, if it's valid, uses it up (single use, SPEC §9.2).</summary>
    public TokenCheck TryConsume(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        lock (_lock)
        {
            if (!_invites.TryGetValue(token, out OutstandingInvite? entry))
            {
                return TokenCheck.Unknown;
            }

            _invites.Remove(token);
            Save();
            return _clock.GetUtcNow() >= entry.Expires ? TokenCheck.Expired : TokenCheck.Accepted;
        }
    }

    /// <summary>
    /// Forgets every outstanding invite, moving the file to <paramref name="aside"/> (never deleted): a copied folder's
    /// tokens would otherwise be accepted on both machines (SPEC §3.7).
    /// </summary>
    public void SetAside(string aside)
    {
        ArgumentException.ThrowIfNullOrEmpty(aside);
        lock (_lock)
        {
            _invites.Clear();
            if (File.Exists(_path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
                PatientFile.Move(_path, aside);
            }
        }
    }

    /// <summary>Withdraws an invite. Returns whether it was outstanding.</summary>
    public bool Revoke(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        lock (_lock)
        {
            bool removed = _invites.Remove(token);
            if (removed)
            {
                Save();
            }

            return removed;
        }
    }

    /// <summary>The outstanding, unexpired invites, newest first.</summary>
    public IReadOnlyList<OutstandingInvite> List()
    {
        DateTimeOffset now = _clock.GetUtcNow();
        lock (_lock)
        {
            return [.. _invites.Values.Where(i => i.Expires > now).OrderByDescending(i => i.Created)];
        }
    }

    /// <summary>Writes the unexpired invites to a temporary file and moves it over the old one. Holds the lock.</summary>
    private void Save()
    {
        DateTimeOffset now = _clock.GetUtcNow();
        foreach (string expired in _invites.Values.Where(i => i.Expires <= now).Select(i => i.Token).ToList())
        {
            _invites.Remove(expired);
        }

        JsonObject document = new([
            new("format", new JsonInt(1)),
            new("type", new JsonString("invites")),
            new("outstanding", new JsonArray(_invites.Values.OrderBy(i => i.Token, StringComparer.Ordinal).Select(i => (JsonValue)new JsonObject([
                new("token", new JsonString(i.Token)),
                new("uri", new JsonString(i.Uri)),
                new("created", new JsonString(Rfc3339.Format(i.Created))),
                new("expires", new JsonString(Rfc3339.Format(i.Expires))),
            ])))),
        ]);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temporary = _path + ".new";
        FileStreamOptions create = new() { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (FileStream file = new(temporary, create))
        {
            file.Write(Jcs.SerializeUtf8(document));
            file.Flush(flushToDisk: true);
        }

        PatientFile.Move(temporary, _path, overwrite: true);
    }

    private static Dictionary<string, OutstandingInvite> Load(string path)
    {
        Dictionary<string, OutstandingInvite> invites = new(StringComparer.Ordinal);
        if (!File.Exists(path))
        {
            return invites;
        }

        if (StrictJson.TryParse(File.ReadAllBytes(path), out JsonValue? value, out _) && value is JsonObject o
            && o.TryGet("outstanding", out JsonValue? list) && list is JsonArray items)
        {
            foreach (JsonObject item in items.Items.OfType<JsonObject>())
            {
                if (item.GetString("token") is string token && item.GetString("uri") is string uri
                    && Rfc3339.TryParse(item.GetString("created"), out DateTimeOffset created) && Rfc3339.TryParse(item.GetString("expires"), out DateTimeOffset expires))
                {
                    invites[token] = new OutstandingInvite(token, uri, created, expires);
                }
            }

            return invites;
        }

        // A damaged cache is kept aside for diagnosis, never silently deleted, and the store starts empty.
        PatientFile.Move(path, path + ".damaged", overwrite: true);
        return invites;
    }
}
