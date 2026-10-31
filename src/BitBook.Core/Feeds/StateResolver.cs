// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.Records;
using BitBook.Core.State;

namespace BitBook.Core.Feeds;

/// <summary>How one state path picks its current version.</summary>
public enum ResolutionRule
{
    /// <summary>One device writes it (presence, progress) or any full device (<c>profile.md</c>): higher <c>seq</c>, then higher signer (SPEC §7.1).</summary>
    SingleWriter,

    /// <summary><c>devices.json</c> and its <c>authors/</c> copies: higher <c>seq</c>, then higher payload hash (SPEC §3.2).</summary>
    IdentitySigned,

    /// <summary>Shared state: the current primary's highest <c>seq</c>, else the most recent former primary's (SPEC §3.2.1).</summary>
    Shared,
}

/// <summary>One parsed, verified version of a state document, as <see cref="StateResolver"/> compares it.</summary>
/// <typeparam name="T">The parsed document.</typeparam>
/// <param name="Document">The document.</param>
/// <param name="File">The merged file it was read from.</param>
/// <param name="Seq">Its <c>seq</c>.</param>
/// <param name="Signer">Its signing device (<see langword="null"/> for identity-signed documents).</param>
/// <param name="PayloadHash">The hash of its signed payload (SPEC §2.4).</param>
public sealed record StateVersion<T>(T Document, MergedFile File, long Seq, SigningKey? Signer, HashValue PayloadHash);

/// <summary>The result of resolving one state path.</summary>
/// <typeparam name="T">The parsed document.</typeparam>
/// <param name="Current">The current version, or <see langword="null"/> if none is acceptable.</param>
/// <param name="Forked">Versions in a fork (same <c>seq</c> and signer, different payloads): quarantine them and warn (SPEC §7.1).</param>
public sealed record StateResolution<T>(StateVersion<T>? Current, IReadOnlyList<StateVersion<T>> Forked);

/// <summary>
/// Picks the current version of a state path from every version the merged feed carries (SPEC §7.1, §3.2, §3.2.1,
/// §8.3). Like <see cref="FeedMerge"/>, the result depends only on the set of versions, never on arrival order.
/// </summary>
public static class StateResolver
{
    /// <summary>The rule for a state path.</summary>
    public static ResolutionRule RuleFor(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path == "devices.json" || path.StartsWith("authors/", StringComparison.Ordinal))
        {
            return ResolutionRule.IdentitySigned;
        }

        return BatchRules.IsSharedStatePath(path) ? ResolutionRule.Shared : ResolutionRule.SingleWriter;
    }

    /// <summary>
    /// The rule for a state path in <paramref name="feed"/>: as <see cref="RuleFor(string)"/>, except that a chat outbox's
    /// <c>audience.json</c>, which never changes, is signed by whichever full device starts the outbox (SPEC §7.4, E12).
    /// </summary>
    public static ResolutionRule RuleFor(FeedName feed, string path)
    {
        ArgumentNullException.ThrowIfNull(feed);
        return feed.Kind == FeedKind.ChatOutbox && path == "audience.json" ? ResolutionRule.SingleWriter : RuleFor(path);
    }

    /// <summary>A version of a device-signed state document.</summary>
    public static StateVersion<SignedState> Version(SignedState state, MergedFile file)
    {
        ArgumentNullException.ThrowIfNull(state);
        return new StateVersion<SignedState>(state, file, state.Seq, state.Signer, Hashing.Blake3(state.Payload));
    }

    /// <summary>A version of <c>devices.json</c> or an <c>authors/</c> copy.</summary>
    public static StateVersion<DeviceList> Version(DeviceList devices, MergedFile file)
    {
        ArgumentNullException.ThrowIfNull(devices);
        return new StateVersion<DeviceList>(devices, file, devices.Seq, null, devices.PayloadHash);
    }

    /// <summary>A version of <c>profile.md</c>.</summary>
    public static StateVersion<ProfileRecord> Version(ProfileRecord profile, MergedFile file)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return new StateVersion<ProfileRecord>(profile, file, profile.Seq, profile.Signer, Hashing.Blake3(profile.Source.Payload.Span));
    }

    /// <summary>
    /// Resolves one path. Versions at or below <paramref name="removedUpTo"/> are removed (SPEC §8.3). Forked versions
    /// are excluded and returned, so the best remaining version stays in effect (SPEC §7.1). Equal payloads with other
    /// bytes are one version: the lowest file hash is kept, so every node keeps the same bytes.
    /// </summary>
    /// <param name="versions">Every parsed version of the path.</param>
    /// <param name="removedUpTo">From <see cref="FeedMergeResult.StateRemovedUpTo"/>, if listed.</param>
    /// <param name="rule">The path's rule (<see cref="RuleFor(string)"/>).</param>
    /// <param name="ownerDevices">The owner's current device list, for <see cref="ResolutionRule.Shared"/>.</param>
    public static StateResolution<T> Resolve<T>(IEnumerable<StateVersion<T>> versions, long? removedUpTo, ResolutionRule rule, DeviceList ownerDevices)
    {
        ArgumentNullException.ThrowIfNull(versions);
        ArgumentNullException.ThrowIfNull(ownerDevices);
        List<StateVersion<T>> live = [.. versions
            .Where(v => removedUpTo is not long r || v.Seq > r)
            .GroupBy(v => v.PayloadHash)
            .Select(g => g.MinBy(v => v.File.Version.Hash.ToString(), StringComparer.Ordinal)!)];

        List<StateVersion<T>> forked = [];
        if (rule != ResolutionRule.IdentitySigned)
        {
            forked = [.. live.GroupBy(v => (v.Seq, v.Signer)).Where(g => g.Count() > 1).SelectMany(g => g)];
            live.RemoveAll(forked.Contains);
        }

        StateVersion<T>? current = rule switch
        {
            ResolutionRule.Shared => SelectShared(live, ownerDevices),
            ResolutionRule.IdentitySigned => live.OrderByDescending(v => v.Seq).ThenByDescending(v => v.PayloadHash.ToString(), StringComparer.Ordinal).FirstOrDefault(),
            _ => live.OrderByDescending(v => v.Seq).ThenByDescending(v => v.Signer?.ToString(), StringComparer.Ordinal).FirstOrDefault(),
        };
        return new StateResolution<T>(current, forked);
    }

    private static StateVersion<T>? SelectShared<T>(List<StateVersion<T>> live, DeviceList ownerDevices)
    {
        foreach (EndpointKey writer in new[] { ownerDevices.Primary }.Concat(ownerDevices.FormerPrimaries.Reverse()))
        {
            SigningKey? signing = ownerDevices.FindByEndpoint(writer)?.Signing;
            StateVersion<T>? best = live.Where(v => v.Signer is not null && v.Signer == signing).MaxBy(v => v.Seq);
            if (best is not null)
            {
                return best;
            }
        }

        return null;
    }
}
