// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Net;

/// <summary>Why a network call failed.</summary>
public enum NetworkErrorKind
{
    /// <summary>A malformed request (a bug in the caller).</summary>
    InvalidArgument,

    /// <summary>No provider had the blob, or the download didn't complete.</summary>
    NotFound,

    /// <summary>The destination file exists: the network never overwrites.</summary>
    AlreadyExists,

    /// <summary>More data arrived than expected or allowed.</summary>
    TooLarge,

    /// <summary>The peer is unreachable, refused, or closed without a reply.</summary>
    Unavailable,

    /// <summary>It took too long.</summary>
    Timeout,

    /// <summary>The network isn't started, is restarting, or stopped for good.</summary>
    NotRunning,

    /// <summary>A gossip topic isn't joined.</summary>
    NotJoined,

    /// <summary>Something unexpected inside the network layer.</summary>
    Internal,
}

/// <summary>A network call failed.</summary>
public sealed class NetworkException : Exception
{
    /// <summary>Creates the exception.</summary>
    public NetworkException(NetworkErrorKind kind, string message, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
    }

    /// <summary>Creates an <see cref="NetworkErrorKind.Internal"/> exception.</summary>
    public NetworkException()
        : this(NetworkErrorKind.Internal, "network error")
    {
    }

    /// <summary>Creates an <see cref="NetworkErrorKind.Internal"/> exception.</summary>
    public NetworkException(string message)
        : this(NetworkErrorKind.Internal, message)
    {
    }

    /// <summary>Creates an <see cref="NetworkErrorKind.Internal"/> exception.</summary>
    public NetworkException(string message, Exception innerException)
        : this(NetworkErrorKind.Internal, message, innerException)
    {
    }

    /// <summary>Why it failed.</summary>
    public NetworkErrorKind Kind { get; }
}
