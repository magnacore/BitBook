// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Settings;

namespace BitBook.Core.SelfFeed;

/// <summary>An identity's friend status after the fold (SPEC §7.5).</summary>
public enum FriendStatus
{
    /// <summary>Neither friend nor blocked (for example after <c>friend.unblocked</c>).</summary>
    None,

    /// <summary>An accepted friend.</summary>
    Accepted,

    /// <summary>Their request was rejected.</summary>
    Rejected,

    /// <summary>Removed as a friend.</summary>
    Removed,

    /// <summary>Blocked.</summary>
    Blocked,
}

/// <summary>One friend in the folded state.</summary>
/// <param name="Identity">The friend's identity.</param>
/// <param name="Status">The status.</param>
/// <param name="Name">The name from the accepting event, if accepted.</param>
/// <param name="Relay">The relay from the accepting event, if any.</param>
/// <param name="Since">When the deciding event was written.</param>
/// <param name="Audiences">The feeds they may read: <c>main</c> plus the <c>aud-*</c> feeds they're a member of.</param>
public sealed record FriendView(IdentityKey Identity, FriendStatus Status, string? Name, string? Relay, DateTimeOffset Since, IReadOnlyList<string> Audiences);

/// <summary>The folded self state (SPEC §7.5).</summary>
/// <param name="Friends">Every identity with a friend-status event.</param>
/// <param name="PendingIn">Requests received and not yet decided.</param>
/// <param name="PendingOut">Requests sent and not yet decided.</param>
/// <param name="Audiences">The existing <c>aud-*</c> feeds and their members (<c>main</c> is all accepted friends).</param>
/// <param name="ReadMarkers">Per feed ID (hex), the highest read ULID.</param>
/// <param name="Settings">Shared settings by key.</param>
/// <param name="Unknown">Events this version doesn't know, preserved.</param>
public sealed record SelfState(
    IReadOnlyDictionary<IdentityKey, FriendView> Friends,
    IReadOnlyDictionary<IdentityKey, SelfEvent> PendingIn,
    IReadOnlyDictionary<IdentityKey, SelfEvent> PendingOut,
    IReadOnlyDictionary<string, IReadOnlyList<IdentityKey>> Audiences,
    IReadOnlyDictionary<string, Ulid> ReadMarkers,
    IReadOnlyDictionary<string, JsonValue> Settings,
    IReadOnlyList<SelfEvent> Unknown)
{
    /// <summary>Per audience name, the user's mesh choice (E11); an audience not listed is mesh-served (the default).</summary>
    public IReadOnlyDictionary<string, bool> Mesh { get; init; } = new Dictionary<string, bool>(StringComparer.Ordinal);

    /// <summary>Audiences whose latest existence event is <c>audience.deleted</c>: their feeds are closed.</summary>
    public IReadOnlyList<string> DeletedAudiences { get; init; } = [];
}

/// <summary>
/// The self-feed fold and compaction (SPEC §7.5). Every merge key is last-writer-wins over the total order of
/// <see cref="SelfEvent.Compare"/>, so the result doesn't depend on the order or duplication of events.
/// </summary>
public static class SelfFold
{
    /// <summary>
    /// Folds events into state. Events whose ULID time is more than 24 h after <paramref name="now"/> stay pending and
    /// aren't folded (SPEC §7.5, monotonic ULIDs).
    /// </summary>
    public static SelfState Fold(IEnumerable<SelfEvent> events, DateTimeOffset now)
    {
        Winners w = Collect(events, now);
        Dictionary<IdentityKey, FriendView> friends = [];
        foreach ((IdentityKey identity, SelfEvent decider) in w.FriendStatus)
        {
            FriendStatus status = StatusOf(decider.Name);
            friends[identity] = new FriendView(
                identity,
                status,
                status == FriendStatus.Accepted ? decider.Data.GetString("name") : null,
                status == FriendStatus.Accepted ? decider.Data.GetString("relay") : null,
                decider.Time,
                []);
        }

        Dictionary<string, IReadOnlyList<IdentityKey>> audiences = [];
        foreach ((string name, SelfEvent existence) in w.AudienceExistence)
        {
            if (existence.Name != SelfEventNames.AudienceCreated)
            {
                continue;
            }

            audiences[name] = [.. friends.Values.Where(f => f.Status == FriendStatus.Accepted && IsMember(w, name, f.Identity)).Select(f => f.Identity)
                .OrderBy(i => i.ToString(), StringComparer.Ordinal)];
        }

        foreach (FriendView f in friends.Values.Where(f => f.Status == FriendStatus.Accepted).ToList())
        {
            List<string> feeds = ["main", .. audiences.Where(a => a.Value.Contains(f.Identity)).Select(a => a.Key).Order(StringComparer.Ordinal)];
            friends[f.Identity] = f with { Audiences = feeds };
        }

        return new SelfState(
            friends,
            Pending(w.RequestsIn, w.Deciders),
            Pending(w.RequestsOut, w.Deciders),
            audiences,
            w.ReadMarkers.ToDictionary(kv => kv.Key, kv => Ulid.Parse(kv.Value.Data.GetString("upto")!), StringComparer.Ordinal),
            w.Settings.ToDictionary(kv => kv.Key, kv => (JsonValue)kv.Value.Data.TryGetValue("value"), StringComparer.Ordinal),
            [.. w.Unknown.OrderBy(e => e, Comparer<SelfEvent>.Create(SelfEvent.Compare))])
        {
            Mesh = w.Mesh.ToDictionary(kv => kv.Key, kv => kv.Value.Data.TryGetValue("mesh") is JsonBool { Value: true }, StringComparer.Ordinal),
            DeletedAudiences = [.. w.AudienceExistence.Where(a => a.Value.Name == SelfEventNames.AudienceDeleted).Select(a => a.Key).Order(StringComparer.Ordinal)],
        };
    }

    /// <summary>
    /// The events <c>state.json</c> must keep (SPEC §7.5): the winner of every merge key, each identity's latest deciding
    /// event (a later-arriving earlier request still loses to it, even after an unblock), still-pending requests,
    /// every unknown event, and each identity's latest global removal (<c>friend.removed</c> or
    /// <c>friend.blocked</c>, which applies to every audience, so a later-arriving earlier <c>member_added</c> still
    /// loses to it). Folding the result, plus any later events, gives the same state as folding everything.
    /// </summary>
    public static IReadOnlyList<SelfEvent> Compact(IEnumerable<SelfEvent> events, DateTimeOffset now)
    {
        Winners w = Collect(events, now);
        HashSet<SelfEvent> keep = [.. w.FriendStatus.Values, .. w.Deciders.Values, .. w.AudienceExistence.Values, .. w.Mesh.Values, .. w.ReadMarkers.Values, .. w.Settings.Values, .. w.Unknown, .. w.LatestGlobalRemoval.Values];

        // The winner of every (audience, identity) pair, virtual contributions included.
        HashSet<IdentityKey> identities = [.. w.Membership.Keys.Select(k => k.Item2), .. w.AcceptedByIdentity.Keys, .. w.LatestGlobalRemoval.Keys];
        foreach (string audience in MentionedAudiences(w))
        {
            foreach (IdentityKey identity in identities)
            {
                if (MembershipWinner(w, audience, identity) is SelfEvent winner)
                {
                    keep.Add(winner);
                }
            }
        }

        keep.UnionWith(Pending(w.RequestsIn, w.Deciders).Values);
        keep.UnionWith(Pending(w.RequestsOut, w.Deciders).Values);
        return [.. keep.OrderBy(e => e, Comparer<SelfEvent>.Create(SelfEvent.Compare))];
    }

    private static bool IsMember(Winners w, string audience, IdentityKey identity)
    {
        SelfEvent? best = MembershipWinner(w, audience, identity);
        return best is not null && (best.Name == SelfEventNames.MemberAdded || best.Name == SelfEventNames.Accepted);
    }

    /// <summary>
    /// The latest event deciding membership of one (audience, identity) pair. Explicit member events compete with the
    /// virtual ones of SPEC §7.5: <c>friend.accepted</c> adds to every audience it lists, and <c>friend.removed</c> or
    /// <c>friend.blocked</c> removes from every audience.
    /// </summary>
    private static SelfEvent? MembershipWinner(Winners w, string audience, IdentityKey identity)
    {
        SelfEvent? best = w.Membership.GetValueOrDefault((audience, identity));
        if (w.LatestGlobalRemoval.TryGetValue(identity, out SelfEvent? removal))
        {
            best = Later(best, removal);
        }

        foreach (SelfEvent accepted in w.AcceptedByIdentity.GetValueOrDefault(identity) ?? [])
        {
            if (ListsAudience(accepted, audience))
            {
                best = Later(best, accepted);
            }
        }

        return best;
    }

    private static HashSet<string> MentionedAudiences(Winners w)
    {
        HashSet<string> names = new(w.AudienceExistence.Keys, StringComparer.Ordinal);
        names.UnionWith(w.Membership.Keys.Select(k => k.Item1));
        foreach (SelfEvent accepted in w.AcceptedByIdentity.Values.SelectMany(s => s))
        {
            if (accepted.Data.TryGet("audiences", out JsonValue? list) && list is JsonArray a)
            {
                names.UnionWith(a.Items.OfType<JsonString>().Select(x => x.Value));
            }
        }

        return names;
    }

    private static bool ListsAudience(SelfEvent accepted, string audience)
    {
        return accepted.Data.TryGet("audiences", out JsonValue? list) && list is JsonArray a && a.Items.Any(i => i is JsonString s && s.Value == audience);
    }

    private static Dictionary<IdentityKey, SelfEvent> Pending(Dictionary<IdentityKey, SelfEvent> requests, Dictionary<IdentityKey, SelfEvent> deciders)
    {
        return requests.Where(r => !deciders.TryGetValue(r.Key, out SelfEvent? d) || SelfEvent.Compare(d, r.Value) < 0)
            .ToDictionary(r => r.Key, r => r.Value);
    }

    /// <summary>
    /// Whether an event named <paramref name="name"/> with <paramref name="data"/> shares a merge key with
    /// <paramref name="held"/> (SPEC §7.5, monotonic ULIDs). Friend status events stand for every (audience, identity)
    /// key of their identity too, so they're related to that identity's membership events.
    /// </summary>
    public static bool SharesMergeKey(SelfEvent held, string name, JsonObject data)
    {
        ArgumentNullException.ThrowIfNull(held);
        ArgumentNullException.ThrowIfNull(data);
        return MergeKeys(held.Name, held.Data).Overlaps(MergeKeys(name, data));
    }

    private static HashSet<string> MergeKeys(string name, JsonObject data)
    {
        string? identity = data.GetString("identity");
        return name switch
        {
            SelfEventNames.RequestReceived => [$"in:{identity}"],
            SelfEventNames.RequestSent => [$"out:{identity}"],
            _ when SelfEventNames.FriendStatus.Contains(name) => [$"friend:{identity}", $"member-of:{identity}"],
            SelfEventNames.AudienceCreated or SelfEventNames.AudienceDeleted => [$"audience:{data.GetString("name")}"],
            SelfEventNames.MemberAdded or SelfEventNames.MemberRemoved => [$"member:{data.GetString("name")}:{identity}", $"member-of:{identity}"],
            SelfEventNames.AudienceMesh => [$"mesh:{data.GetString("name")}"],
            SelfEventNames.ReadMarker => [$"read:{data.GetString("feed")}"],
            SelfEventNames.SettingSet => [$"setting:{data.GetString("key")}"],
            _ => [],
        };
    }

    private static FriendStatus StatusOf(string name)
    {
        return name switch
        {
            SelfEventNames.Accepted => FriendStatus.Accepted,
            SelfEventNames.Rejected => FriendStatus.Rejected,
            SelfEventNames.Removed => FriendStatus.Removed,
            SelfEventNames.Blocked => FriendStatus.Blocked,
            _ => FriendStatus.None,
        };
    }

    private static SelfEvent Later(SelfEvent? current, SelfEvent candidate)
    {
        return current is null || SelfEvent.Compare(candidate, current) > 0 ? candidate : current;
    }

    private static Winners Collect(IEnumerable<SelfEvent> events, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(events);
        Winners w = new();
        long horizon = (now + Limits.FutureSkew).ToUnixTimeMilliseconds();
        foreach (SelfEvent e in events.Where(e => e.Id.UnixTimeMilliseconds <= horizon))
        {
            IdentityKey identity = IdentityKey.TryParse(e.Data.GetString("identity"), out IdentityKey id) ? id : default;
            switch (e.Name)
            {
                case SelfEventNames.RequestReceived:
                    w.RequestsIn[identity] = Later(w.RequestsIn.GetValueOrDefault(identity), e);
                    break;
                case SelfEventNames.RequestSent:
                    w.RequestsOut[identity] = Later(w.RequestsOut.GetValueOrDefault(identity), e);
                    break;
                case var n when SelfEventNames.FriendStatus.Contains(n):
                    w.FriendStatus[identity] = Later(w.FriendStatus.GetValueOrDefault(identity), e);
                    if (n != SelfEventNames.Unblocked)
                    {
                        // Only accepted, rejected, removed and blocked decide a request (SPEC §7.5).
                        w.Deciders[identity] = Later(w.Deciders.GetValueOrDefault(identity), e);
                    }

                    if (n is SelfEventNames.Removed or SelfEventNames.Blocked)
                    {
                        w.LatestGlobalRemoval[identity] = Later(w.LatestGlobalRemoval.GetValueOrDefault(identity), e);
                    }
                    else if (n == SelfEventNames.Accepted)
                    {
                        if (!w.AcceptedByIdentity.TryGetValue(identity, out HashSet<SelfEvent>? set))
                        {
                            set = [];
                            w.AcceptedByIdentity[identity] = set;
                        }

                        set.Add(e);
                    }

                    break;
                case SelfEventNames.AudienceCreated or SelfEventNames.AudienceDeleted:
                    string name = e.Data.GetString("name")!;
                    w.AudienceExistence[name] = Later(w.AudienceExistence.GetValueOrDefault(name), e);
                    break;
                case SelfEventNames.MemberAdded or SelfEventNames.MemberRemoved:
                    (string, IdentityKey) key = (e.Data.GetString("name")!, identity);
                    w.Membership[key] = Later(w.Membership.GetValueOrDefault(key), e);
                    break;
                case SelfEventNames.AudienceMesh:
                    string meshOf = e.Data.GetString("name")!;
                    w.Mesh[meshOf] = Later(w.Mesh.GetValueOrDefault(meshOf), e);
                    break;
                case SelfEventNames.ReadMarker:
                    string feed = e.Data.GetString("feed")!;
                    // The maximum upto wins (monotonic), not the latest event.
                    if (!w.ReadMarkers.TryGetValue(feed, out SelfEvent? current)
                        || Ulid.Parse(e.Data.GetString("upto")!).CompareTo(Ulid.Parse(current.Data.GetString("upto")!)) > 0)
                    {
                        w.ReadMarkers[feed] = e;
                    }

                    break;
                case SelfEventNames.SettingSet:
                    string setting = e.Data.GetString("key")!;
                    if (!SettingsFile.IsKnown(setting))
                    {
                        // A newer version's setting: kept for it, like an unknown event.
                        w.Unknown.Add(e);
                    }
                    else if (SettingsFile.IsValidShared(setting, e.Data.TryGetValue("value")))
                    {
                        // A device-local key or an invalid value takes no part, so the previous value stays (SPEC §15).
                        w.Settings[setting] = Later(w.Settings.GetValueOrDefault(setting), e);
                    }

                    break;
                default:
                    w.Unknown.Add(e);
                    break;
            }
        }

        return w;
    }

    private sealed class Winners
    {
        public Dictionary<IdentityKey, SelfEvent> RequestsIn { get; } = [];

        public Dictionary<IdentityKey, SelfEvent> RequestsOut { get; } = [];

        public Dictionary<IdentityKey, SelfEvent> FriendStatus { get; } = [];

        public Dictionary<IdentityKey, SelfEvent> Deciders { get; } = [];

        public Dictionary<IdentityKey, SelfEvent> LatestGlobalRemoval { get; } = [];

        public Dictionary<IdentityKey, HashSet<SelfEvent>> AcceptedByIdentity { get; } = [];

        public Dictionary<string, SelfEvent> AudienceExistence { get; } = new(StringComparer.Ordinal);

        public Dictionary<(string, IdentityKey), SelfEvent> Membership { get; } = [];

        public Dictionary<string, SelfEvent> Mesh { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, SelfEvent> ReadMarkers { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, SelfEvent> Settings { get; } = new(StringComparer.Ordinal);

        public HashSet<SelfEvent> Unknown { get; } = [];
    }
}

/// <summary>Small JSON helpers for the fold.</summary>
internal static class SelfJson
{
    public static JsonValue TryGetValue(this JsonObject o, string name)
    {
        return o.TryGet(name, out JsonValue? v) ? v : JsonNull.Instance;
    }
}
