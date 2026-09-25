// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;

namespace BitBook.Core.Manifests;

/// <summary>
/// Who may write what (SPEC §3.2 role table, E4): a batch's signer must be a device of the feed owner, within its
/// revocation limit, and every op (or snapshot manifest file) must be within its role's rights.
/// </summary>
public static class BatchRules
{
    /// <summary>The shared state documents only the primary signs (SPEC §3.2.1); any role may carry them in a batch.</summary>
    public static bool IsSharedStatePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path is "audience.json" or "state.json" or "readers.json"
            || (path.StartsWith("keys/", StringComparison.Ordinal) && path.EndsWith(".json", StringComparison.Ordinal));
    }

    /// <summary>
    /// Checks a verified batch against the owner's device list and the feed it's synced as (SPEC §8.4 step 1). For
    /// snapshot batches, also pass the manifest, whose files are held to the same rights (E4). Returns
    /// <see langword="null"/> if it's allowed, or the reason to reject it.
    /// </summary>
    public static string? Check(Batch batch, FeedName feed, DeviceList ownerDevices, SnapshotManifest? manifest = null)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(ownerDevices);
        if (ownerDevices.Identity != batch.Owner)
        {
            return "the device list isn't the feed owner's";
        }

        string? error = batch.CheckFeed(batch.Owner, feed);
        if (error is not null)
        {
            return error;
        }

        DeviceEntry? device = ownerDevices.FindBySigning(batch.Signer);
        if (device is null)
        {
            return "the signer isn't a device of the feed owner (SPEC §3.2)";
        }

        if (!ownerDevices.IsChainSeqValid(batch.Signer, batch.Feed, batch.Seq))
        {
            return "the signer was revoked before this batch (SPEC §3.2)";
        }

        if (batch.Snapshot is not null)
        {
            if (manifest is null)
            {
                return "a snapshot batch is checked together with its manifest";
            }

            if (manifest.Hash != batch.Snapshot.Manifest || manifest.StoredBytes.Length != batch.Snapshot.Size || manifest.Files.Count != batch.Snapshot.Count)
            {
                return "the manifest doesn't match the snapshot batch's reference (SPEC §8.1)";
            }

            error = manifest.CheckFeed(feed);
            if (error is not null)
            {
                return error;
            }
        }

        if (feed.Kind == FeedKind.Mirror)
        {
            // Only the primary writes mirror feeds; a former primary's mirror chains stay valid (E4).
            return device.Endpoint == ownerDevices.Primary || ownerDevices.FormerPrimaries.Contains(device.Endpoint)
                ? CheckOps(device, feed, batch, manifest)
                : "only the primary writes mirror feeds (SPEC §3.2.1, §12.4)";
        }

        return CheckOps(device, feed, batch, manifest);
    }

    private static string? CheckOps(DeviceEntry device, FeedName feed, Batch batch, SnapshotManifest? manifest)
    {
        if (manifest is not null)
        {
            foreach (AddOp file in manifest.Files)
            {
                string? error = CheckOp(device, feed, file);
                if (error is not null)
                {
                    return $"snapshot file {file.Path}: {error}";
                }
            }

            if (device.Role != DeviceRole.Full && manifest.Removed.Count != 0)
            {
                return $"a {Name(device.Role)} device's snapshot lists no removals (SPEC §3.2)";
            }
        }

        foreach (BatchOp op in batch.Ops)
        {
            string? error = CheckOp(device, feed, op);
            if (error is not null)
            {
                return $"{op.Path}: {error}";
            }
        }

        return null;
    }

    private static string? CheckOp(DeviceEntry device, FeedName feed, BatchOp op)
    {
        switch (device.Role)
        {
            case DeviceRole.Full:
                return null;
            case DeviceRole.Node:
                if (feed.Kind == FeedKind.Mirror || IsSharedStatePath(op.Path) || op.Path == "devices.json")
                {
                    return null;
                }

                return OwnDocumentOnly(device, feed, op, allowProgress: true);
            case DeviceRole.Storage:
                return OwnDocumentOnly(device, feed, op, allowProgress: false);
            default:
                return "unknown role";
        }
    }

    /// <summary>A presence-only chain in <c>main</c>, or (for nodes) a progress-only chain in <c>self</c>.</summary>
    private static string? OwnDocumentOnly(DeviceEntry device, FeedName feed, BatchOp op, bool allowProgress)
    {
        EndpointKey endpoint = device.Endpoint;
        bool allowed = op is AddOp
            && ((feed.Kind == FeedKind.Main && op.Path == $"presence/{endpoint}.json")
                || (allowProgress && feed.Kind == FeedKind.Self && op.Path == $"progress/{endpoint}.json"));
        return allowed ? null : $"a {Name(device.Role)} device may only add its own {(allowProgress ? "presence or progress" : "presence")} document (SPEC §3.2)";
    }

    private static string Name(DeviceRole role)
    {
        return role.ToString().ToLowerInvariant();
    }
}
