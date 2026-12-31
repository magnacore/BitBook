// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Messages;

namespace BitBook.Daemon.Friends;

/// <summary>A reply this device still owes a person (retried until it's delivered).</summary>
public enum PendingDelivery
{
    /// <summary>Nothing owed.</summary>
    None,

    /// <summary><c>FRIEND_ACCEPT</c>.</summary>
    Accept,

    /// <summary><c>FRIEND_REJECT</c>.</summary>
    Reject,
}

/// <summary>What this device knows about how to reach a person.</summary>
/// <param name="Devices">Their identity-signed device list (the highest <c>seq</c> seen).</param>
/// <param name="Addresses">Their direct addresses, as they last sent them.</param>
/// <param name="Relay">Their relay, if any.</param>
/// <param name="Deliver">A reply still owed to them.</param>
public sealed record Contact(DeviceList Devices, IReadOnlyList<string> Addresses, Uri? Relay, PendingDelivery Deliver)
{
    /// <summary>The person.</summary>
    public IdentityKey Identity => Devices.Identity;

    /// <summary>Their non-revoked devices' endpoints, primary first.</summary>
    public IReadOnlyList<EndpointKey> Endpoints =>
        [.. Devices.Devices.Where(d => !d.IsRevoked).Select(d => d.Endpoint).OrderBy(e => e == Devices.Primary ? 0 : 1)];
}

/// <summary>
/// <c>.local/contacts/&lt;identity&gt;.json</c>: device lists, addresses and owed replies of people met through the
/// friend flow. It's a device-local cache: a friend's <c>devices.json</c> is also in their main feed once fetched
/// (TODO 2.9), and the self feed keeps the decisions. Every device list is verified again on reading. Thread-safe.
/// </summary>
/// <param name="folder">The BitBook folder.</param>
public sealed class ContactStore(string folder)
{
    private readonly Lock _lock = new();
    private readonly string _directory = Path.Combine(folder, ".local", "contacts");

    /// <summary>The contact for <paramref name="identity"/>, if known and readable.</summary>
    public Contact? Get(IdentityKey identity)
    {
        string path = PathOf(identity);
        lock (_lock)
        {
            return File.Exists(path) && TryRead(File.ReadAllBytes(path), out Contact? contact) && contact.Identity == identity ? contact : null;
        }
    }

    /// <summary>Every readable contact.</summary>
    public IReadOnlyList<Contact> List()
    {
        lock (_lock)
        {
            if (!Directory.Exists(_directory))
            {
                return [];
            }

            List<Contact> contacts = [];
            foreach (string file in Directory.EnumerateFiles(_directory, "*.json"))
            {
                if (TryRead(File.ReadAllBytes(file), out Contact? contact) && Path.GetFileNameWithoutExtension(file) == contact.Identity.ToString())
                {
                    contacts.Add(contact);
                }
            }

            return contacts;
        }
    }

    /// <summary>
    /// Saves a contact. Its device list replaces the one held only if it's a valid successor (SPEC §3.2: a higher
    /// <c>seq</c> that drops, changes or un-revokes no entry) or the tie-break winner at the same <c>seq</c>; otherwise the
    /// held list stays (the rest of the contact is still saved).
    /// </summary>
    public Contact Save(Contact contact)
    {
        ArgumentNullException.ThrowIfNull(contact);
        lock (_lock)
        {
            string path = PathOf(contact.Identity);
            if (File.Exists(path) && TryRead(File.ReadAllBytes(path), out Contact? held) && !DeviceListRules.Replaces(held.Devices, contact.Devices))
            {
                contact = contact with { Devices = held.Devices };
            }

            JsonObject document = new([
                new("format", new JsonInt(1)),
                new("type", new JsonString("contact")),
                new("devices", StrictJson.Parse(contact.Devices.StoredBytes.Span)),
                new("addrs", new JsonArray(contact.Addresses.Select(a => (JsonValue)new JsonString(a)))),
                new("relay", contact.Relay is null ? JsonNull.Instance : new JsonString(contact.Relay.OriginalString)),
                new("deliver", contact.Deliver == PendingDelivery.None ? JsonNull.Instance : new JsonString(contact.Deliver == PendingDelivery.Accept ? "accept" : "reject")),
            ]);
            Directory.CreateDirectory(_directory);
            string temporary = path + ".new";
            File.WriteAllBytes(temporary, Jcs.SerializeUtf8(document));
            PatientFile.Move(temporary, path, overwrite: true);
            return contact;
        }
    }

    /// <summary>
    /// Keeps the direct addresses of an invite this device answered (<c>.local/contacts/invites/</c>) until the inviter
    /// accepts: <c>FRIEND_ACCEPT</c> carries no addresses (SPEC §9.3), so without them a restart before the first sync
    /// could leave the inviter unreachable where there's no DHT or relay.
    /// </summary>
    public void KeepInviteAddresses(IdentityKey inviter, IReadOnlyList<string> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        string path = Path.Combine(_directory, "invites", inviter + ".json");
        JsonObject document = new([
            new("format", new JsonInt(1)),
            new("type", new JsonString("invite-addresses")),
            new("addrs", new JsonArray(addresses.Where(a => AddressRules.CheckAddress(a) is null).Take(AddressRules.MaxAddresses).Select(a => (JsonValue)new JsonString(a)))),
        ]);
        lock (_lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path + ".new", Jcs.SerializeUtf8(document));
            PatientFile.Move(path + ".new", path, overwrite: true);
        }
    }

    /// <summary>The kept invite addresses of <paramref name="inviter"/>, removed as they're taken; none if there are none.</summary>
    public IReadOnlyList<string> TakeInviteAddresses(IdentityKey inviter)
    {
        string path = Path.Combine(_directory, "invites", inviter + ".json");
        lock (_lock)
        {
            if (!File.Exists(path))
            {
                return [];
            }

            IReadOnlyList<string> addresses = StrictJson.TryParse(File.ReadAllBytes(path), out JsonValue? value, out _) && value is JsonObject o
                && o.GetString("type") == "invite-addresses" && o.TryGet("addrs", out JsonValue? a) && a is JsonArray list
                ? [.. list.Items.OfType<JsonString>().Select(s => s.Value).Where(s => AddressRules.CheckAddress(s) is null).Take(AddressRules.MaxAddresses)]
                : [];
            PatientFile.Delete(path);
            return addresses;
        }
    }

    private string PathOf(IdentityKey identity)
    {
        return Path.Combine(_directory, identity + ".json");
    }

    private static bool TryRead(byte[] bytes, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Contact? contact)
    {
        contact = null;
        if (!StrictJson.TryParse(bytes, out JsonValue? value, out _) || value is not JsonObject o || o.GetString("type") != "contact"
            || !o.TryGet("devices", out JsonValue? devicesValue) || devicesValue is not JsonObject devicesObject
            || !DeviceList.TryParse(Jcs.SerializeUtf8(devicesObject), out DeviceList? devices, out _))
        {
            return false;
        }

        List<string> addresses = o.TryGet("addrs", out JsonValue? a) && a is JsonArray list
            ? [.. list.Items.OfType<JsonString>().Select(s => s.Value).Where(s => AddressRules.CheckAddress(s) is null).Take(AddressRules.MaxAddresses)]
            : [];
        Uri? relay = o.GetString("relay") is string r && AddressRules.CheckRelay(r) is null ? new Uri(r) : null;
        PendingDelivery deliver = o.GetString("deliver") switch
        {
            "accept" => PendingDelivery.Accept,
            "reject" => PendingDelivery.Reject,
            _ => PendingDelivery.None,
        };
        contact = new Contact(devices, addresses, relay, deliver);
        return true;
    }
}
