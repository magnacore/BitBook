// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Core.Crypto;

/// <summary>
/// Every signing tag, <c>derive_key</c> context and fixed label of SPEC §2.3. Using one of these constants is the
/// only way to sign or derive, so no label is ever reused for two purposes.
/// </summary>
public static class DomainTags
{
    /// <summary>Signing tag: Markdown records (SPEC §6).</summary>
    public const string Record = "bitbook/v1/record";

    /// <summary>Signing tag: <c>devices.json</c> (SPEC §3.2).</summary>
    public const string Devices = "bitbook/v1/devices";

    /// <summary>Signing tag: <c>audience.json</c> (SPEC §7.3).</summary>
    public const string Audience = "bitbook/v1/audience";

    /// <summary>Signing tag: presence documents (SPEC §10.3).</summary>
    public const string Presence = "bitbook/v1/presence";

    /// <summary>Signing tag: batches (SPEC §8.1).</summary>
    public const string Batch = "bitbook/v1/batch";

    /// <summary>Signing tag: heads (SPEC §8.2).</summary>
    public const string Head = "bitbook/v1/head";

    /// <summary>Signing tag: self events, <c>state.json</c> and progress documents (SPEC §7.5).</summary>
    public const string Self = "bitbook/v1/self";

    /// <summary>Signing tag: epoch-key documents (SPEC §12.2).</summary>
    public const string EpochKeys = "bitbook/v1/epoch-keys";

    /// <summary>Signing tag: plugin package signatures (docs/design/plugin-api.md §2.1).</summary>
    public const string Plugin = "bitbook/v1/plugin";

    /// <summary>Signing tag: a device's claim to belong to an identity (SPEC §3.2).</summary>
    public const string DeviceClaim = "bitbook/v1/device-claim";

    /// <summary>Signing tag: mirror feeds' <c>readers.json</c> (SPEC §12.4, erratum E1).</summary>
    public const string Readers = "bitbook/v1/readers";

    /// <summary><c>derive_key</c> context: feed IDs (SPEC §5.1).</summary>
    public const string FeedId = "bitbook/v1/feed-id";

    /// <summary><c>derive_key</c> context: gossip topic IDs (SPEC §9.4).</summary>
    public const string GossipTopic = "bitbook/v1/gossip-topic";

    /// <summary><c>derive_key</c> context: the device-key wrapping key (SPEC §3.4).</summary>
    public const string DeviceKeyWrap = "bitbook/v1/device-key-wrap";

    /// <summary><c>derive_key</c> context: the machine binding (SPEC §3.4).</summary>
    public const string MachineBinding = "bitbook/v1/machine-binding";

    /// <summary><c>derive_key</c> context: the pairing confirmation code (SPEC §3.5).</summary>
    public const string PairCode = "bitbook/v1/pair-code";

    /// <summary><c>derive_key</c> context: the friend confirmation code (SPEC §9.3).</summary>
    public const string FriendCode = "bitbook/v1/friend-code";

    /// <summary><c>derive_key</c> context: per-blob keys for storage-node encryption (SPEC §12.3).</summary>
    public const string BlobKey = "bitbook/v1/blob-key";

    /// <summary><c>derive_key</c> context: the mirror index key (SPEC §12.4).</summary>
    public const string MirrorIndex = "bitbook/v1/mirror-index";

    /// <summary><c>derive_key</c> context: trusted-network fingerprints (SPEC §10.1).</summary>
    public const string LanFingerprint = "bitbook/v1/lan-fingerprint";

    /// <summary>AEAD associated data of <c>identity.key.enc</c> (SPEC §3.4).</summary>
    public const string IdentityKeyAad = "bitbook/v1/identity-key";

    /// <summary>AEAD associated data of <c>device-key.enc</c> (SPEC §3.4).</summary>
    public const string DeviceKeyAad = "bitbook/v1/device-key";

    /// <summary>Prefix of the HPKE <c>info</c> (SPEC §12.2). Not the signing tag <see cref="EpochKeys"/>.</summary>
    public const string EpochKeyInfo = "bitbook/v1/epoch-key";

    /// <summary>Every signing tag.</summary>
    public static IReadOnlySet<string> SigningTags { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Record, Devices, Audience, Presence, Batch, Head, Self, EpochKeys, Plugin, DeviceClaim, Readers,
    };

    /// <summary>Every <c>derive_key</c> context.</summary>
    public static IReadOnlySet<string> DeriveContexts { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        FeedId, GossipTopic, DeviceKeyWrap, MachineBinding, PairCode, FriendCode, BlobKey, MirrorIndex, LanFingerprint,
    };
}
