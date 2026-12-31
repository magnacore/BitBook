// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Invites;
using BitBook.Core.Messages;
using BitBook.Net;

namespace BitBook.Daemon.Devices;

/// <summary>A friend a recovered device reached through their invite, before it knows their device list.</summary>
/// <param name="Identity">The friend.</param>
/// <param name="Endpoints">Their device endpoints from the invite.</param>
/// <param name="Hints">Where they could be reached.</param>
public sealed record RecoverySource(IdentityKey Identity, IReadOnlyList<EndpointKey> Endpoints, AddressHints Hints);

/// <summary>
/// The friends a recovered device restores from (SPEC §3.6 step 3–4), from the invites its user scanned: asked for this
/// identity's own feeds back, and for their own <c>main</c>, whose identity-signed <c>devices.json</c> they serve
/// themselves. Kept in <c>.local/recovery.json</c> (a cache: a source is needed only until the friend's contact exists).
/// </summary>
/// <param name="options">Where the folder is.</param>
public sealed class RecoverySources(DaemonOptions options)
{
    private readonly Lock _lock = new();

    private string StorePath => Path.Combine(options.Folder, ".local", "recovery.json");

    /// <summary>Remembers the friend of a scanned invite.</summary>
    public void Add(Invite invite)
    {
        ArgumentNullException.ThrowIfNull(invite);
        Add(new RecoverySource(invite.Identity, invite.Endpoints, new AddressHints(invite.Addresses, invite.Relay)));
    }

    /// <summary>Remembers a friend found otherwise (their devices learned from a mutual friend's copy, TODO 2.16d2).</summary>
    public void Add(RecoverySource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (_lock)
        {
            List<RecoverySource> sources = [.. Read().Where(s => s.Identity != source.Identity)];
            sources.Add(source);
            Write(sources);
        }
    }

    /// <summary>The friend's source, if any.</summary>
    public RecoverySource? Get(IdentityKey identity)
    {
        return List().FirstOrDefault(s => s.Identity == identity);
    }

    /// <summary>Every source.</summary>
    public IReadOnlyList<RecoverySource> List()
    {
        lock (_lock)
        {
            return Read();
        }
    }

    private List<RecoverySource> Read()
    {
        List<RecoverySource> sources = [];
        if (!File.Exists(StorePath) || !StrictJson.TryParse(File.ReadAllBytes(StorePath), out JsonValue? value, out _) || value is not JsonObject o
            || !o.TryGet("sources", out JsonValue? items) || items is not JsonArray array)
        {
            return sources;
        }

        foreach (JsonObject item in array.Items.OfType<JsonObject>())
        {
            if (!IdentityKey.TryParse(item.GetString("identity"), out IdentityKey identity) || !item.TryGet("endpoints", out JsonValue? e) || e is not JsonArray endpointList)
            {
                continue;
            }

            List<EndpointKey> endpoints = [.. endpointList.Items.OfType<JsonString>().Select(s => EndpointKey.TryParse(s.Value, out EndpointKey k) ? k : (EndpointKey?)null).OfType<EndpointKey>()];
            List<string> addresses = item.TryGet("addrs", out JsonValue? a) && a is JsonArray addressList
                ? [.. addressList.Items.OfType<JsonString>().Select(s => s.Value).Where(s => AddressRules.CheckAddress(s) is null)]
                : [];
            Uri? relay = item.GetString("relay") is string r && AddressRules.CheckRelay(r) is null ? new Uri(r) : null;
            sources.Add(new RecoverySource(identity, endpoints, new AddressHints(addresses, relay)));
        }

        return sources;
    }

    private void Write(List<RecoverySource> sources)
    {
        JsonObject document = new([
            new("format", new JsonInt(1)),
            new("type", new JsonString("recovery-sources")),
            new("sources", new JsonArray(sources.Select(s => (JsonValue)new JsonObject([
                new("identity", new JsonString(s.Identity.ToString())),
                new("endpoints", new JsonArray(s.Endpoints.Select(e => (JsonValue)new JsonString(e.ToString())))),
                new("addrs", new JsonArray(s.Hints.Direct.Select(d => (JsonValue)new JsonString(d)))),
                new("relay", s.Hints.Relay is null ? JsonNull.Instance : new JsonString(s.Hints.Relay.OriginalString)),
            ])))),
        ]);
        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        string temporary = StorePath + ".new";
        File.WriteAllBytes(temporary, Jcs.SerializeUtf8(document));
        PatientFile.Move(temporary, StorePath, overwrite: true);
    }
}
