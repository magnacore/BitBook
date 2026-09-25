// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;

namespace BitBook.Core.Formats;

/// <summary>
/// Signed JSON documents (SPEC §2.4). The payload is the JCS canonical form without <c>sig</c>. The stored and
/// transmitted form is the JCS canonical form of the whole object, and receivers reject anything else.
/// </summary>
public static class SignedJson
{
    /// <summary>The member that holds the signature.</summary>
    public const string SignatureMember = "sig";

    /// <summary>The canonical payload that is signed: the document without <c>sig</c>.</summary>
    public static byte[] Payload(JsonObject document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Jcs.SerializeUtf8(document.Without(SignatureMember));
    }

    /// <summary>Signs a document and returns its stored bytes (canonical, including <c>sig</c>).</summary>
    public static byte[] Sign(JsonObject document, string tag, Ed25519KeyPair key)
    {
        ArgumentNullException.ThrowIfNull(key);
        SignatureValue signature = key.Sign(tag, Payload(document));
        return Jcs.SerializeUtf8(document.Without(SignatureMember).With(SignatureMember, new JsonString(signature.ToString())));
    }

    /// <summary>
    /// Parses stored bytes and checks that they are exactly the canonical form. It doesn't check a signature, so
    /// it also suits unsigned canonical files such as snapshot manifests (SPEC §8.1).
    /// </summary>
    public static bool TryParseCanonical(ReadOnlySpan<byte> stored, [NotNullWhen(true)] out JsonValue? value, [NotNullWhen(false)] out string? error)
    {
        if (!StrictJson.TryParse(stored, out value, out error))
        {
            return false;
        }

        if (!stored.SequenceEqual(Jcs.SerializeUtf8(value)))
        {
            value = null;
            error = "not stored in JCS canonical form (SPEC §2.4)";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Verifies a stored signed document: strict parsing, canonical storage, a well-formed <c>sig</c>, and a strict
    /// Ed25519 signature over the payload with <paramref name="tag"/>.
    /// </summary>
    public static bool TryVerify(ReadOnlySpan<byte> stored, string tag, Key32 publicKey, [NotNullWhen(true)] out JsonObject? document, [NotNullWhen(false)] out string? error)
    {
        document = null;
        if (!TryParseCanonical(stored, out JsonValue? value, out error))
        {
            return false;
        }

        if (value is not JsonObject obj)
        {
            error = "not a JSON object";
            return false;
        }

        if (!SignatureValue.TryParse(obj.GetString(SignatureMember), out SignatureValue signature))
        {
            error = "missing or malformed sig";
            return false;
        }

        if (!Ed25519Verifier.Verify(publicKey, tag, Payload(obj), signature))
        {
            error = "signature does not verify";
            return false;
        }

        document = obj;
        return true;
    }
}
