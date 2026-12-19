// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Sidecar.V1;
using BitBook.Core;

namespace BitBook.Net.Sidecar;

/// <summary>How the sidecar is supervised.</summary>
/// <param name="HealthInterval">How often the sidecar is asked for its version as a health check.</param>
/// <param name="HealthTimeout">How long one health check may take.</param>
/// <param name="FailedChecksBeforeRestart">Consecutive failed checks after which a hung sidecar is killed.</param>
/// <param name="InitialBackoff">The first wait before a restart.</param>
/// <param name="MaxBackoff">The longest wait before a restart.</param>
/// <param name="StableAfter">After running this long, the next crash restarts after <see cref="InitialBackoff"/> again.</param>
public sealed record SupervisorOptions(
    TimeSpan HealthInterval, TimeSpan HealthTimeout, int FailedChecksBeforeRestart, TimeSpan InitialBackoff, TimeSpan MaxBackoff, TimeSpan StableAfter)
{
    /// <summary>The defaults: a check every 30 s, restarts after 1 s doubling up to 60 s.</summary>
    public static SupervisorOptions Default { get; } = new(
        TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5), 3, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
}

/// <summary>The supervisor's pure rules, so they're unit-testable.</summary>
public static class Supervision
{
    /// <summary>The API revision this daemon speaks (<c>sidecar.proto</c>).</summary>
    public const uint ApiVersion = 2;

    /// <summary>
    /// The version handshake: the sidecar must speak this API revision, the <c>bitbook/1</c> ALPN and format 1.
    /// Returns <see langword="null"/> if it does, or why not. A mismatch is permanent: restarting won't help.
    /// </summary>
    public static string? CheckVersion(GetVersionResponse version)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (version.ApiVersion != ApiVersion)
        {
            return $"the sidecar speaks API v{version.ApiVersion}, this daemon v{ApiVersion}";
        }

        if (version.Alpn != ProtocolConstants.Alpn || version.FormatVersion != ProtocolConstants.FormatVersion)
        {
            return $"the sidecar speaks {version.Alpn} format {version.FormatVersion}, this daemon {ProtocolConstants.Alpn} format {ProtocolConstants.FormatVersion}";
        }

        return null;
    }

    /// <summary>
    /// The wait before restart attempt <paramref name="failures"/> (0 for the first): doubling from the initial
    /// backoff up to the maximum, with ±20% jitter so many daemons don't retry in lockstep.
    /// </summary>
    public static TimeSpan Backoff(int failures, SupervisorOptions options, Random random)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(random);
        double doubled = options.InitialBackoff.TotalMilliseconds * Math.Pow(2, Math.Clamp(failures, 0, 30));
        double capped = Math.Min(doubled, options.MaxBackoff.TotalMilliseconds);
        double jitter = 0.8 + (random.NextDouble() * 0.4);
        return TimeSpan.FromMilliseconds(capped * jitter);
    }
}
