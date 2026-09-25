// SPDX-License-Identifier: GPL-3.0-or-later
//! BIP39 mnemonics for 256-bit entropy (SPEC §2.1, §3.1): the identity seed *is* the entropy, so
//! only entropy ↔ words is needed (no PBKDF2 seed derivation).

use sha2::{Digest, Sha256};

/// The official English word list, kept once in the repository for BitBook.Core and this generator.
const WORDLIST: &str = include_str!("../../../../src/BitBook.Core/Resources/Bip39/english.txt");

/// The 2048 words.
pub fn words() -> Vec<&'static str> {
    let w: Vec<&str> = WORDLIST.lines().collect();
    assert_eq!(w.len(), 2048, "BIP39 word list must have 2048 words");
    w
}

/// The 24-word mnemonic for 32 bytes of entropy: 256 bits plus the first 8 bits of SHA-256.
pub fn mnemonic(entropy: &[u8; 32]) -> String {
    let words = words();
    let checksum = Sha256::digest(entropy)[0];
    let mut bits: Vec<bool> = Vec::with_capacity(264);
    for byte in entropy.iter().chain(std::iter::once(&checksum)) {
        for i in (0..8).rev() {
            bits.push((byte >> i) & 1 == 1);
        }
    }
    bits.chunks(11)
        .map(|chunk| {
            words[chunk
                .iter()
                .fold(0usize, |acc, b| (acc << 1) | usize::from(*b))]
        })
        .collect::<Vec<_>>()
        .join(" ")
}

/// The official BIP39 vectors for 256-bit entropy (from the reference implementation's test data).
pub const OFFICIAL: [(&str, &str); 4] = [
    (
        "0000000000000000000000000000000000000000000000000000000000000000",
        "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon art",
    ),
    (
        "7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f",
        "legal winner thank year wave sausage worth useful legal winner thank year wave sausage worth useful legal winner thank year wave sausage worth title",
    ),
    (
        "8080808080808080808080808080808080808080808080808080808080808080",
        "letter advice cage absurd amount doctor acoustic avoid letter advice cage absurd amount doctor acoustic avoid letter advice cage absurd amount doctor acoustic bless",
    ),
    (
        "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
        "zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo vote",
    ),
];

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn official_vectors() {
        for (hex_entropy, words) in OFFICIAL {
            let e: [u8; 32] = hex::decode(hex_entropy).unwrap().try_into().unwrap();
            assert_eq!(mnemonic(&e), words);
        }
    }
}
