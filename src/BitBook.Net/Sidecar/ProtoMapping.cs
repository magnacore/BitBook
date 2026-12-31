// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Encodings;
using BitBook.Core.Records;
using BitBook.Core.Settings;
using Google.Protobuf;
using Grpc.Core;
using V1 = BitBook.Contracts.Sidecar.V1;

namespace BitBook.Net.Sidecar;

/// <summary>Converts between BitBook's types and the sidecar API's messages. Nothing else sees the generated types.</summary>
internal static class ProtoMapping
{
    public static ByteString Bytes(Key32 key)
    {
        return ByteString.CopyFrom(key.Span);
    }

    public static ByteString Bytes(EndpointKey endpoint)
    {
        return Bytes(endpoint.Key);
    }

    public static ByteString Bytes(HashValue hash)
    {
        return Bytes(hash.Bytes);
    }

    public static Key32 Key(ByteString bytes)
    {
        return bytes.Length == Key32.Length ? new Key32(bytes.Span) : throw new NetworkException(NetworkErrorKind.Internal, "the sidecar sent a malformed key");
    }

    public static EndpointKey Endpoint(ByteString bytes)
    {
        return new EndpointKey(Key(bytes));
    }

    public static V1.MdnsMode Mdns(MdnsMode mode)
    {
        return mode switch
        {
            MdnsMode.Always => V1.MdnsMode.Always,
            MdnsMode.Off => V1.MdnsMode.Off,
            _ => V1.MdnsMode.Trusted,
        };
    }

    public static V1.StartRequest Start(NetworkOptions options)
    {
        V1.StartRequest request = new()
        {
            Dht = options.Dht,
            DhtPublish = options.DhtPublish,
            DhtPublicBootstrap = options.DhtPublicBootstrap,
            Mdns = Mdns(options.Mdns),
            PreferredPort = (uint)options.PreferredPort,
        };
        request.Relays.AddRange(options.Relays.Select(RelayText));
        request.DhtBootstrap.AddRange(options.DhtBootstrap);
        request.MdnsTrusted.AddRange(options.MdnsTrusted);
        request.BindAddrs.AddRange(options.BindAddresses);
        return request;
    }

    /// <summary>A relay URL as the sidecar expects it (no trailing slash added by <see cref="Uri"/>).</summary>
    public static string RelayText(Uri relay)
    {
        ArgumentNullException.ThrowIfNull(relay);
        return relay.OriginalString;
    }

    public static NetworkAddresses Addresses(V1.Addresses? addresses)
    {
        if (addresses is null)
        {
            return new NetworkAddresses([], null);
        }

        return new NetworkAddresses([.. addresses.Direct], addresses.Relay.Length == 0 ? null : new Uri(addresses.Relay)) { DhtPort = (int)addresses.DhtPort, Port = (int)addresses.Port };
    }

    public static ConnectionType Connection(V1.ConnectionType type)
    {
        return type switch
        {
            V1.ConnectionType.Direct => ConnectionType.Direct,
            V1.ConnectionType.Relay => ConnectionType.Relay,
            V1.ConnectionType.Mixed => ConnectionType.Mixed,
            _ => ConnectionType.Unknown,
        };
    }

    public static V1.BlobFormat Format(BlobKind kind)
    {
        return kind == BlobKind.HashSeq ? V1.BlobFormat.HashSeq : V1.BlobFormat.Raw;
    }

    public static AddedBlob Added(V1.AddedBlob blob)
    {
        return new AddedBlob(
            new HashValue(Key(blob.Hash)),
            blob.Format == V1.BlobFormat.HashSeq ? BlobKind.HashSeq : BlobKind.Raw,
            checked((long)blob.Size),
            new HashValue(Key(blob.FileHash)));
    }

    public static V1.FetchRequest Fetch(FetchRequest request)
    {
        V1.FetchRequest message = new()
        {
            Hash = Bytes(request.Hash),
            Format = Format(request.Format),
            Split = request.Split,
            ExpectedSize = checked((ulong)request.ExpectedSize),
        };
        message.Providers.AddRange(request.Providers.Select(Bytes));
        if (request.Format == BlobKind.HashSeq)
        {
            message.StagingName = request.Destination;
        }
        else
        {
            message.FolderPath = request.Destination;
        }

        return message;
    }

    /// <summary>A sidecar event in BitBook's terms, or <see langword="null"/> for an unknown kind (a newer sidecar).</summary>
    public static NetworkEvent? Event(V1.Event value)
    {
        return value.KindCase switch
        {
            V1.Event.KindOneofCase.PeerConnected => new PeerConnected(Endpoint(value.PeerConnected.EndpointId), Connection(value.PeerConnected.Type)),
            V1.Event.KindOneofCase.PeerDisconnected => new PeerDisconnected(Endpoint(value.PeerDisconnected.EndpointId)),
            V1.Event.KindOneofCase.ConnectionTypeChanged => new ConnectionTypeChanged(Endpoint(value.ConnectionTypeChanged.EndpointId), Connection(value.ConnectionTypeChanged.Type)),
            V1.Event.KindOneofCase.AddressesChanged => new AddressesChanged(Addresses(value.AddressesChanged.Addresses)),
            V1.Event.KindOneofCase.NetworkChanged => new LocalNetworkChanged(
                value.NetworkChanged.Fingerprint.Length == 0 ? null : value.NetworkChanged.Fingerprint, value.NetworkChanged.MdnsAnnouncing),
            V1.Event.KindOneofCase.GossipReceived => new GossipReceived(
                Key(value.GossipReceived.TopicId), Endpoint(value.GossipReceived.DeliveredBy), value.GossipReceived.Message.ToByteArray()),
            V1.Event.KindOneofCase.GossipNeighbor => new GossipNeighbor(Key(value.GossipNeighbor.TopicId), Endpoint(value.GossipNeighbor.EndpointId), value.GossipNeighbor.Up),
            _ => null,
        };
    }

    /// <summary>A gRPC failure in BitBook's terms.</summary>
    public static NetworkException Error(RpcException error)
    {
        ArgumentNullException.ThrowIfNull(error);
        NetworkErrorKind kind = error.StatusCode switch
        {
            StatusCode.InvalidArgument => NetworkErrorKind.InvalidArgument,
            StatusCode.NotFound => NetworkErrorKind.NotFound,
            StatusCode.AlreadyExists => NetworkErrorKind.AlreadyExists,
            StatusCode.ResourceExhausted => NetworkErrorKind.TooLarge,
            StatusCode.Unavailable or StatusCode.PermissionDenied or StatusCode.Cancelled => NetworkErrorKind.Unavailable,
            StatusCode.DeadlineExceeded => NetworkErrorKind.Timeout,
            StatusCode.FailedPrecondition when error.Status.Detail.Contains("topic", StringComparison.Ordinal) => NetworkErrorKind.NotJoined,
            StatusCode.FailedPrecondition or StatusCode.Unauthenticated => NetworkErrorKind.NotRunning,
            _ => NetworkErrorKind.Internal,
        };
        return new NetworkException(kind, error.Status.Detail.Length == 0 ? error.StatusCode.ToString() : error.Status.Detail, error);
    }
}
