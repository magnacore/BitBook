// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Text;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;

namespace BitBook.Core.Formats;

/// <summary>
/// A signed Markdown record (SPEC §2.5): <c>---</c>, front-matter lines, a final <c>sig:</c> line, <c>---</c>, then the
/// body. The payload is the exact file bytes without the <c>sig</c> line.
/// </summary>
public sealed class SignedRecord
{
    private const string Fence = "---";
    private const string SigPrefix = "sig: ";
    private const int SigLineLength = 5 + 8 + 86;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private SignedRecord(JsonObject frontMatter, string body, SignatureValue signature, byte[] payload, byte[] fileBytes)
    {
        FrontMatter = frontMatter;
        Body = body;
        Signature = signature;
        Payload = payload;
        FileBytes = fileBytes;
    }

    /// <summary>The front-matter fields, in written order, without <c>sig</c>.</summary>
    public JsonObject FrontMatter { get; }

    /// <summary>The Markdown body (possibly empty).</summary>
    public string Body { get; }

    /// <summary>The signature from the <c>sig</c> line.</summary>
    public SignatureValue Signature { get; }

    /// <summary>The signed payload: the file bytes without the <c>sig</c> line.</summary>
    public ReadOnlyMemory<byte> Payload { get; }

    /// <summary>The exact file bytes.</summary>
    public ReadOnlyMemory<byte> FileBytes { get; }

    /// <summary>Verifies the signature with tag <c>bitbook/v1/record</c>.</summary>
    public bool Verify(Key32 signer)
    {
        return Ed25519Verifier.Verify(signer, DomainTags.Record, Payload.Span, Signature);
    }

    /// <summary>Writes and signs a record: returns its exact file bytes.</summary>
    /// <exception cref="ArgumentException">The front matter can't be written in the subset, or contains <c>sig</c>.</exception>
    public static byte[] Create(JsonObject frontMatter, string body, Ed25519KeyPair key)
    {
        ArgumentNullException.ThrowIfNull(frontMatter);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(key);
        if (frontMatter.TryGet("sig", out _))
        {
            throw new ArgumentException("The front matter must not contain sig; it's added when signing.", nameof(frontMatter));
        }

        if (body.Contains('\r', StringComparison.Ordinal))
        {
            throw new ArgumentException("Records use LF line endings only (SPEC §2.5).", nameof(body));
        }

        string front = Formats.FrontMatter.Write(frontMatter);
        string payload = $"{Fence}\n{front}{Fence}\n{body}";
        SignatureValue signature = key.Sign(DomainTags.Record, Encoding.UTF8.GetBytes(payload));
        return Encoding.UTF8.GetBytes($"{Fence}\n{front}{SigPrefix}{signature}\n{Fence}\n{body}");
    }

    /// <summary>Parses a record file strictly. It doesn't verify the signature (see <see cref="Verify"/>).</summary>
    public static bool TryParse(ReadOnlySpan<byte> file, [NotNullWhen(true)] out SignedRecord? record, [NotNullWhen(false)] out string? error)
    {
        record = null;
        string text;
        try
        {
            text = Utf8.GetString(file);
        }
        catch (DecoderFallbackException)
        {
            error = "invalid UTF-8";
            return false;
        }

        if (text.Length > 0 && text[0] == '﻿')
        {
            error = "byte-order mark";
            return false;
        }

        if (text.Contains('\r', StringComparison.Ordinal))
        {
            error = "CR characters (records use LF only)";
            return false;
        }

        if (!text.StartsWith(Fence + "\n", StringComparison.Ordinal))
        {
            error = "the file must start with ---";
            return false;
        }

        int close = text.IndexOf("\n" + Fence + "\n", Fence.Length, StringComparison.Ordinal);
        if (close < 0)
        {
            error = "no closing --- line";
            return false;
        }

        if (close <= Fence.Length)
        {
            error = "empty front matter";
            return false;
        }

        string[] lines = text[(Fence.Length + 1)..close].Split('\n');
        string sigLine = lines[^1];
        if (!sigLine.StartsWith(SigPrefix, StringComparison.Ordinal) || sigLine.Length != SigLineLength
            || !SignatureValue.TryParse(sigLine[SigPrefix.Length..], out SignatureValue signature))
        {
            error = "the sig line must be the last front-matter line, exactly 'sig: ed25519:' + 86 characters";
            return false;
        }

        string[] fields = lines[..^1];
        if (fields.Any(l => l.StartsWith("sig:", StringComparison.Ordinal)))
        {
            error = "more than one sig line";
            return false;
        }

        if (!Formats.FrontMatter.TryParse(fields, out JsonObject? frontMatter, out error))
        {
            return false;
        }

        string body = text[(close + Fence.Length + 2)..];
        byte[] fileBytes = file.ToArray();
        // The sig line and its LF occupy [close - length, close], just before the closing fence.
        byte[] payload = Encoding.UTF8.GetBytes(text.Remove(close - sigLine.Length, sigLine.Length + 1));
        record = new SignedRecord(frontMatter, body, signature, payload, fileBytes);
        return true;
    }

    /// <summary>Writes this record again from its parsed parts (for round-trip checks).</summary>
    public byte[] Reserialize()
    {
        return Encoding.UTF8.GetBytes($"{Fence}\n{Formats.FrontMatter.Write(FrontMatter)}{SigPrefix}{Signature}\n{Fence}\n{Body}");
    }
}
