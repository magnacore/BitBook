// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Plugins.Abstractions;

/// <summary>
/// Identifiers of the out-of-process plugin API (analysis §9.1). The full contract is designed in TODO D3.
/// </summary>
public static class PluginApi
{
    /// <summary>The versioned gRPC package of the plugin API.</summary>
    public const string Version = "bitbook.plugin.v1";

    /// <summary>The license every plugin built on the SDK must use (TODO D2).</summary>
    public const string RequiredLicense = "GPL-3.0-or-later";
}
