# SPDX-License-Identifier: GPL-3.0-or-later
"""Independent reference for SPEC §12 (TODO 5.1a): computes, outside .NET, what EncryptionTests check.

- HPKE base mode, DHKEM(X25519, HKDF-SHA256) / HKDF-SHA256 / ChaCha20-Poly1305, written here from RFC 9180 on the
  `cryptography` package's X25519, HMAC-SHA256 and ChaCha20-Poly1305, and first checked against RFC 9180 A.2.1.
- An epoch key wrapped for the test vectors' Alice laptop KEM key (SPEC §12.2).
- Encrypted blobs (SPEC §12.3) made with libsodium's own secretstream through PyNaCl, independent of Geralt.

Run it from the repository root (python3 -I tests/BitBook.Core.Tests/Encryption/reference.py): it writes
reference.json and the bbe1-*.bin files beside itself. secretstream draws a random header, so each run writes new
ciphertexts; the tests decrypt whatever is there. Every key is TEST ONLY.
"""
import hashlib
import hmac
import json
import os
import sys

from cryptography.hazmat.primitives.asymmetric.x25519 import X25519PrivateKey, X25519PublicKey
from cryptography.hazmat.primitives.ciphers.aead import ChaCha20Poly1305
import nacl.bindings as sodium

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, "..", "..", ".."))
KEM_SUITE = b"KEM" + (0x0020).to_bytes(2, "big")
HPKE_SUITE = b"HPKE" + (0x0020).to_bytes(2, "big") + (0x0001).to_bytes(2, "big") + (0x0003).to_bytes(2, "big")


def extract(salt, ikm):
    return hmac.new(salt, ikm, hashlib.sha256).digest()


def expand(prk, info, length):
    out, block, counter = b"", b"", 1
    while len(out) < length:
        block = hmac.new(prk, block + info + bytes([counter]), hashlib.sha256).digest()
        out += block
        counter += 1
    return out[:length]


def labeled_extract(suite, salt, label, ikm):
    return extract(salt, b"HPKE-v1" + suite + label + ikm)


def labeled_expand(suite, prk, label, info, length):
    return expand(prk, length.to_bytes(2, "big") + b"HPKE-v1" + suite + label + info, length)


def hpke_seal(pk_r, info, aad, pt, sk_e):
    """RFC 9180 SetupBaseS + Seal (sequence 0). Returns enc, ct and the intermediate values."""
    eph = X25519PrivateKey.from_private_bytes(sk_e)
    enc = eph.public_key().public_bytes_raw()
    dh = eph.exchange(X25519PublicKey.from_public_bytes(pk_r))
    eae_prk = labeled_extract(KEM_SUITE, b"", b"eae_prk", dh)
    shared = labeled_expand(KEM_SUITE, eae_prk, b"shared_secret", enc + pk_r, 32)
    context = b"\x00" + labeled_extract(HPKE_SUITE, b"", b"psk_id_hash", b"") + labeled_extract(HPKE_SUITE, b"", b"info_hash", info)
    secret = labeled_extract(HPKE_SUITE, shared, b"secret", b"")
    key = labeled_expand(HPKE_SUITE, secret, b"key", context, 32)
    nonce = labeled_expand(HPKE_SUITE, secret, b"base_nonce", context, 12)
    return enc, ChaCha20Poly1305(key).encrypt(nonce, pt, aad), shared, key, nonce


def check_rfc9180():
    """RFC 9180 A.2.1 (base mode, this suite), sequence 0."""
    h = bytes.fromhex
    enc, ct, shared, key, nonce = hpke_seal(
        h("4310ee97d88cc1f088a5576c77ab0cf5c3ac797f3d95139c6c84b5429c59662a"),
        h("4f6465206f6e2061204772656369616e2055726e"),
        h("436f756e742d30"),
        h("4265617574792069732074727574682c20747275746820626561757479"),
        h("f4ec9b33b792c372c1d2c2063507b684ef925b8c75a42dbcbf57d63ccd381600"))
    assert enc.hex() == "1afa08d3dec047a643885163f1180476fa7ddb54c6a8029ea33f95796bf2ac4a"
    assert shared.hex() == "0bbe78490412b4bbea4812666f7916932b828bba79942424abb65244930d69a7"
    assert key.hex() == "ad2744de8e17f4ebba575b3f5f5a8fa1f69c2a07f6e7500bc60ca6e3e3ec1c91"
    assert nonce.hex() == "5c4d98150661b848853b547f"
    assert ct.hex() == "1c5250d8034ec2b784ba2cfd69dbdb8af406cfe3ff938e131f0def8c8b60b4db21993c62ce81883d2dd1b51a28"


def encrypt_blob(key, epoch, plaintext):
    """SPEC §12.3: "BBE1" || uint64_be(epoch) || header || chunks of 64 KiB, only the last one FINAL."""
    state = sodium.crypto_secretstream_xchacha20poly1305_state()
    header = sodium.crypto_secretstream_xchacha20poly1305_init_push(state, key)
    out = bytearray(b"BBE1" + epoch.to_bytes(8, "big") + header)
    chunk = 64 * 1024
    starts = list(range(0, len(plaintext), chunk)) or [0]
    for i, start in enumerate(starts):
        tag = sodium.crypto_secretstream_xchacha20poly1305_TAG_FINAL if i == len(starts) - 1 else sodium.crypto_secretstream_xchacha20poly1305_TAG_MESSAGE
        out += sodium.crypto_secretstream_xchacha20poly1305_push(state, plaintext[start:start + chunk], None, tag)
    return bytes(out)


def pattern(n):
    return bytes(i % 251 for i in range(n))


def main():
    check_rfc9180()
    keys = json.load(open(os.path.join(ROOT, "docs/test-vectors/v1/keys.json")))
    derive = json.load(open(os.path.join(ROOT, "docs/test-vectors/v1/derive.json")))
    laptop = keys["users"][0]["devices"][0]["kem"]
    epoch_key = bytes.fromhex(derive["epoch_key_hex"])
    info = bytes.fromhex(derive["hpke_info"]["info_hex"])
    ephemeral = hashlib.sha256(b"BitBook TEST VECTOR ONLY: hpke-ephemeral").digest()
    enc, ct, _, _, _ = hpke_seal(bytes.fromhex(laptop["public_hex"]), info, b"", epoch_key, ephemeral)
    assert len(enc) == 32 and len(ct) == 48

    format_key = hashlib.sha256(b"BitBook TEST VECTOR ONLY: blob-format-key").digest()
    blobs = {
        # The test vectors' note, under the blob key derive.json gives for it (epoch 1).
        "bbe1-note.bin": (bytes.fromhex(derive["blob_key"]["output_hex"]), 1, open(os.path.join(ROOT, "docs/test-vectors/v1/files/a-note.txt"), "rb").read()),
        "bbe1-empty.bin": (format_key, 7, b""),
        "bbe1-64k.bin": (format_key, 7, pattern(65536)),
        "bbe1-64k1.bin": (format_key, 7, pattern(65537)),
    }
    for name, (key, epoch, plaintext) in blobs.items():
        with open(os.path.join(HERE, name), "wb") as f:
            f.write(encrypt_blob(key, epoch, plaintext))

    reference = {
        "warning": "TEST ONLY. Every key here is public.",
        "source": "tests/BitBook.Core.Tests/Encryption/reference.py: Python " + sys.version.split()[0] + ", cryptography, PyNaCl " + __import__("nacl").__version__ + " (libsodium secretstream)",
        "epoch_key_wrap": {
            "recipient_kem_public_hex": laptop["public_hex"],
            "recipient_kem_secret_hex": laptop["secret_hex"],
            "ephemeral_secret_hex": ephemeral.hex(),
            "info_hex": info.hex(),
            "epoch_key_hex": epoch_key.hex(),
            "enc_hex": enc.hex(),
            "ct_hex": ct.hex(),
        },
        "blobs": {
            "bbe1-note.bin": {"key_hex": blobs["bbe1-note.bin"][0].hex(), "epoch": 1, "plaintext": "docs/test-vectors/v1/files/a-note.txt"},
            "bbe1-empty.bin": {"key_hex": format_key.hex(), "epoch": 7, "plaintext_length": 0},
            "bbe1-64k.bin": {"key_hex": format_key.hex(), "epoch": 7, "plaintext_length": 65536},
            "bbe1-64k1.bin": {"key_hex": format_key.hex(), "epoch": 7, "plaintext_length": 65537},
        },
        "pattern": "plaintext byte i = i mod 251",
    }
    with open(os.path.join(HERE, "reference.json"), "w", newline="\n") as f:
        json.dump(reference, f, indent=2)
        f.write("\n")
    print("RFC 9180 A.2.1 ok; wrote reference.json and", ", ".join(blobs))


if __name__ == "__main__":
    main()
