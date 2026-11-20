// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Plugins.Abstractions;

namespace BitBook.Plugins.Host;

/// <summary>A package's signature state, as the consent dialog shows it.</summary>
public enum SignatureState
{
    /// <summary>No signature: installed only after an extra warning.</summary>
    None,

    /// <summary>Signed by the author's device, verified through their identity-signed device list.</summary>
    Verified,

    /// <summary>A signature that doesn't verify: the package is refused.</summary>
    Invalid,
}

/// <summary>What the signature says.</summary>
/// <param name="State">Its state.</param>
/// <param name="Author">The author's identity (bech32m), when signed.</param>
/// <param name="Problem">Why it's invalid, in plain words.</param>
public sealed record SignatureCheck(SignatureState State, string? Author, string? Problem);

/// <summary>
/// The author signature (docs/design/plugin-api.md §2.1): <c>signature.json</c>, signed JSON (tag
/// <c>bitbook/v1/plugin</c>) by a device of the author's identity-signed <c>devices.json</c>, naming every other file of
/// the package with its BLAKE3 hash and no more.
/// </summary>
public static class PluginSignature
{
    /// <summary>Checks <paramref name="package"/>'s signature.</summary>
    public static SignatureCheck Check(PluginPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (package.Signature is not { } stored)
        {
            return new SignatureCheck(SignatureState.None, null, null);
        }

        if (!SignedJson.TryParseCanonical(stored, out JsonValue? value, out string? error) || value is not JsonObject doc)
        {
            return Invalid(error ?? "not a JSON object");
        }

        if (doc.GetInt("format") != 1 || doc.GetString("type") != "plugin-signature" || doc.GetString("plugin") != package.Manifest.Id
            || doc.GetString("version") != package.Manifest.Version.ToString(3))
        {
            return Invalid("it isn't a signature of this plugin and version");
        }

        if (!doc.TryGet("author_devices", out JsonValue? devicesValue) || devicesValue is not JsonObject devicesObject
            || !DeviceList.TryParse(Jcs.SerializeUtf8(devicesObject), out DeviceList? devices, out error))
        {
            return Invalid($"the author's device list doesn't verify: {error}");
        }

        if (!IdentityKey.TryParse(doc.GetString("author"), out IdentityKey author) || author != devices.Identity)
        {
            return Invalid("the author isn't the device list's identity");
        }

        if (!SigningKey.TryParse(doc.GetString("signer"), out SigningKey signer) || devices.FindBySigning(signer) is not { IsRevoked: false })
        {
            return Invalid("the signer isn't one of the author's current devices");
        }

        if (!SignedJson.TryVerify(stored, DomainTags.Plugin, signer.Key, out _, out error))
        {
            return Invalid($"the signature doesn't verify: {error}");
        }

        if (!doc.TryGet("files", out JsonValue? filesValue) || filesValue is not JsonObject files)
        {
            return Invalid("it lists no files");
        }

        HashSet<string> listed = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, JsonValue> f in files.Members)
        {
            if (!package.Files.TryGetValue(f.Key, out byte[]? bytes) || f.Value is not JsonString hash || hash.Value != Hashing.Blake3(bytes).ToString())
            {
                return Invalid($"{f.Key} isn't the file the author signed");
            }

            listed.Add(f.Key);
        }

        string? unlisted = package.Files.Keys.FirstOrDefault(p => p != "signature.json" && !listed.Contains(p));
        return unlisted is not null ? Invalid($"{unlisted} isn't signed by the author") : new SignatureCheck(SignatureState.Verified, author.ToString(), null);
    }

    private static SignatureCheck Invalid(string problem) => new(SignatureState.Invalid, null, problem);
}
