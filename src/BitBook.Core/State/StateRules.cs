// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Devices;
using BitBook.Core.Encodings;

namespace BitBook.Core.State;

/// <summary>The outcome of comparing two versions of a single-writer state document.</summary>
public enum StateComparison
{
    /// <summary>The first version wins.</summary>
    FirstWins,

    /// <summary>The second version wins.</summary>
    SecondWins,

    /// <summary>Same payload: the same document (keep the first seen).</summary>
    Same,

    /// <summary>Same <c>seq</c> and signer, different payloads: a fork (SPEC §7.1). Quarantine both.</summary>
    Fork,
}

/// <summary>Resolution and signing-rights rules for state documents (SPEC §7.1, §3.2.1, §10.3).</summary>
public static class StateRules
{
    /// <summary>
    /// Compares two versions of one state document: higher <c>seq</c> wins; on equal <c>seq</c>, the higher
    /// <c>signer</c> string (byte-wise) wins; equal <c>seq</c> and signer with different payloads is a fork.
    /// </summary>
    public static StateComparison Compare(SignedState first, SignedState second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        if (first.Seq != second.Seq)
        {
            return first.Seq > second.Seq ? StateComparison.FirstWins : StateComparison.SecondWins;
        }

        int bySigner = string.CompareOrdinal(first.Signer.ToString(), second.Signer.ToString());
        if (bySigner != 0)
        {
            return bySigner > 0 ? StateComparison.FirstWins : StateComparison.SecondWins;
        }

        return first.Payload.AsSpan().SequenceEqual(second.Payload) ? StateComparison.Same : StateComparison.Fork;
    }

    /// <summary>
    /// Selects the current version of one shared state path (SPEC §3.2.1): the highest-<c>seq</c> version signed by the
    /// current primary; if the current primary hasn't published it, the highest-<c>seq</c> version signed by the most
    /// recent former primary that did. Versions from any other device are ignored. Returns <see langword="null"/> if
    /// no version is acceptable.
    /// </summary>
    public static SignedState? SelectShared(IEnumerable<SignedState> versions, DeviceList ownerDevices)
    {
        ArgumentNullException.ThrowIfNull(versions);
        ArgumentNullException.ThrowIfNull(ownerDevices);
        List<SignedState> all = [.. versions];
        IEnumerable<EndpointKey> writersNewestFirst = new[] { ownerDevices.Primary }.Concat(ownerDevices.FormerPrimaries.Reverse());
        foreach (EndpointKey writer in writersNewestFirst)
        {
            SigningKey? signing = ownerDevices.FindByEndpoint(writer)?.Signing;
            SignedState? best = all.Where(v => v.Signer == signing).MaxBy(v => v.Seq);
            if (best is not null)
            {
                return best;
            }
        }

        return null;
    }

    /// <summary>Whether a signer may sign shared state now: it's the current primary's signing key.</summary>
    public static bool IsCurrentPrimary(SigningKey signer, DeviceList ownerDevices)
    {
        ArgumentNullException.ThrowIfNull(ownerDevices);
        return ownerDevices.FindByEndpoint(ownerDevices.Primary)?.Signing == signer;
    }

    /// <summary>
    /// The device binding of presence and progress documents (SPEC §10.3, §7.5): one non-revoked entry of the owner's
    /// list has both this endpoint and this signer, the list belongs to the owner, and the path is the expected one.
    /// </summary>
    public static string? CheckDeviceBinding(DeviceList ownerDevices, IdentityKey owner, EndpointKey endpoint, SigningKey signer, string path, string expectedPath)
    {
        ArgumentNullException.ThrowIfNull(ownerDevices);
        if (ownerDevices.Identity != owner)
        {
            return "the document's owner isn't this device list's identity";
        }

        if (!string.Equals(path, expectedPath, StringComparison.Ordinal))
        {
            return $"expected at '{expectedPath}', found at '{path}'";
        }

        DeviceEntry? entry = ownerDevices.FindByEndpoint(endpoint);
        if (entry is null || entry.Signing != signer)
        {
            return "the signer and the endpoint aren't the same device entry (SPEC §10.3)";
        }

        return entry.IsRevoked ? "the device is revoked" : null;
    }
}
