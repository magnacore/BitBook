// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core;

namespace BitBook.Daemon;

/// <summary>
/// The daemon's root background service. In this skeleton it only announces itself.
/// Stage 2 adds the sidecar supervisor, the sync engine and the gRPC API (TODO 2.3–2.4).
/// </summary>
/// <param name="logger">The logger for daemon lifecycle messages.</param>
internal sealed partial class DaemonService(ILogger<DaemonService> logger) : BackgroundService
{
    private readonly ILogger<DaemonService> _logger = logger;

    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogStarted(_logger, ProtocolConstants.Alpn, ProtocolConstants.FormatVersion);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "bitbookd started (pre-release skeleton, protocol {Alpn}, format {FormatVersion}).")]
    private static partial void LogStarted(ILogger logger, string alpn, int formatVersion);
}
