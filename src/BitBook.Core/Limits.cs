// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Core;

/// <summary>
/// The fixed limits and constants of <c>format: 1</c> (SPEC §6.8, §16, §4.1). Senders MUST NOT exceed them, and
/// receivers MUST accept everything within them and reject anything beyond.
/// </summary>
public static class Limits
{
    /// <summary>A record file, in bytes (256 KiB).</summary>
    public const int RecordFileBytes = 256 * 1024;

    /// <summary>A post body, in bytes of UTF-8 (64 KiB).</summary>
    public const int PostBodyBytes = 64 * 1024;

    /// <summary>A profile bio, in bytes of UTF-8 (4 KiB).</summary>
    public const int BioBytes = 4 * 1024;

    /// <summary>A profile display name, in bytes of UTF-8.</summary>
    public const int NameBytes = 64;

    /// <summary>A reaction, in bytes of UTF-8.</summary>
    public const int ReactionBytes = 32;

    /// <summary>Attachments per record.</summary>
    public const int AttachmentsPerRecord = 32;

    /// <summary>A batch file, in bytes (1 MiB).</summary>
    public const int BatchBytes = 1024 * 1024;

    /// <summary>Ops per batch.</summary>
    public const int OpsPerBatch = 4096;

    /// <summary>A <c>bitbook/1</c> message, in bytes (1 MiB).</summary>
    public const int MessageBytes = 1024 * 1024;

    /// <summary>A gossip message, in bytes (4 KiB).</summary>
    public const int GossipMessageBytes = 4 * 1024;

    /// <summary>A path inside a feed, in bytes of UTF-8.</summary>
    public const int PathBytes = 255;

    /// <summary>Files up to this size are raw blobs; larger ones are hash sequences (256 MiB).</summary>
    public const long RawBlobMaxBytes = 256L * 1024 * 1024;

    /// <summary>The part size of hash sequences (32 MiB).</summary>
    public const long PartSizeBytes = 32L * 1024 * 1024;

    /// <summary>A thumbnail, in bytes (256 KiB).</summary>
    public const int ThumbBytes = 256 * 1024;

    /// <summary>A snapshot manifest, in bytes (256 MiB).</summary>
    public const long SnapshotManifestBytes = 256L * 1024 * 1024;

    /// <summary>Entries in a snapshot manifest (files and removals together).</summary>
    public const int SnapshotManifestEntries = 1_000_000;

    /// <summary>Entries in a <c>devices.json</c>, revoked ones included (E15).</summary>
    public const int DevicesPerList = 256;

    /// <summary>Feeds of one owner: <c>main</c>, <c>self</c>, <c>aud-*</c> and chat outboxes together (E15).</summary>
    public const int FeedsPerOwner = 1024;

    /// <summary>Chains of one feed, and so heads in one <c>HEADS</c> entry (E15).</summary>
    public const int ChainsPerFeed = 256;

    /// <summary>Feed names in a friend message's <c>audiences</c> (E15).</summary>
    public const int AudienceNames = 256;

    /// <summary>How far in the future a ULID time may be before it's shown at receipt time, or kept pending (24 h).</summary>
    public static readonly TimeSpan FutureSkew = TimeSpan.FromHours(24);
}
