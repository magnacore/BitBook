// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Encodings;
using BitBook.Core.Formats;

namespace BitBook.Core.SelfFeed;

/// <summary>
/// <c>.local/friends.json</c> (SPEC §4.3): a materialized, disposable view of the folded self feed. It's written in
/// canonical form, sorted by identity, so rebuilding it from the self feed always gives the same bytes.
/// </summary>
public static class FriendsView
{
    /// <summary>The view of a folded state.</summary>
    public static JsonObject ToJson(SelfState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        IEnumerable<FriendView> accepted = state.Friends.Values.Where(f => f.Status == FriendStatus.Accepted).OrderBy(f => f.Identity.ToString(), StringComparer.Ordinal);
        return new JsonObject([
            new("format", new JsonInt(ProtocolConstants.FormatVersion)),
            new("friends", new JsonArray(accepted.Select(f => (JsonValue)new JsonObject([
                new("identity", new JsonString(f.Identity.ToString())),
                new("name", new JsonString(f.Name ?? string.Empty)),
                new("since", new JsonString(Rfc3339.Format(f.Since))),
                new("audiences", new JsonArray(f.Audiences.Select(a => new JsonString(a)))),
                new("relay", f.Relay is null ? JsonNull.Instance : new JsonString(f.Relay)),
                new("status", new JsonString("accepted")),
            ])))),
            new("pending_in", new JsonArray(state.PendingIn.OrderBy(p => p.Key.ToString(), StringComparer.Ordinal).Select(p => (JsonValue)new JsonObject([
                new("identity", new JsonString(p.Key.ToString())),
                new("received", new JsonString(Rfc3339.Format(p.Value.Time))),
                new("request", p.Value.Data.TryGet("request", out JsonValue? r) ? r : JsonNull.Instance),
            ])))),
            new("pending_out", new JsonArray(state.PendingOut.OrderBy(p => p.Key.ToString(), StringComparer.Ordinal).Select(p => (JsonValue)new JsonObject([
                new("identity", new JsonString(p.Key.ToString())),
                new("sent", new JsonString(Rfc3339.Format(p.Value.Time))),
            ])))),
            new("blocked", new JsonArray(state.Friends.Values.Where(f => f.Status == FriendStatus.Blocked)
                .Select(f => f.Identity.ToString()).Order(StringComparer.Ordinal).Select(i => new JsonString(i)))),
        ]);
    }

    /// <summary>The canonical bytes of the view.</summary>
    public static byte[] ToBytes(SelfState state)
    {
        return Jcs.SerializeUtf8(ToJson(state));
    }
}
