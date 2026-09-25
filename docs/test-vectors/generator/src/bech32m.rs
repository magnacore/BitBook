// SPDX-License-Identifier: GPL-3.0-or-later
//! bech32m (BIP-350) for BitBook keys (SPEC §2.2): the 32 key bytes regrouped into 5-bit values
//! (big-endian, zero-padded), with no version prefix. Lowercase only.

const CHARSET: &[u8; 32] = b"qpzry9x8gf2tvdw0s3jn54khce6mua7l";
/// The bech32m checksum constant (BIP-350).
pub const BECH32M: u32 = 0x2bc8_30a3;
/// The original bech32 checksum constant (BIP-173), used only to build a negative vector.
pub const BECH32: u32 = 1;

fn polymod(values: &[u8]) -> u32 {
    const GEN: [u32; 5] = [
        0x3b6a_57b2,
        0x2650_8e6d,
        0x1ea1_19fa,
        0x3d42_33dd,
        0x2a14_62b3,
    ];
    let mut chk: u32 = 1;
    for v in values {
        let top = chk >> 25;
        chk = ((chk & 0x01ff_ffff) << 5) ^ u32::from(*v);
        for (i, g) in GEN.iter().enumerate() {
            if (top >> i) & 1 == 1 {
                chk ^= g;
            }
        }
    }
    chk
}

fn hrp_expand(hrp: &str) -> Vec<u8> {
    let b = hrp.as_bytes();
    let mut v: Vec<u8> = b.iter().map(|c| c >> 5).collect();
    v.push(0);
    v.extend(b.iter().map(|c| c & 31));
    v
}

/// Encodes 5-bit groups with the given checksum constant.
pub fn encode_5bit(hrp: &str, data: &[u8], constant: u32) -> String {
    let mut values = hrp_expand(hrp);
    values.extend_from_slice(data);
    values.extend_from_slice(&[0; 6]);
    let pm = polymod(&values) ^ constant;
    let mut out = String::from(hrp);
    out.push('1');
    for d in data {
        out.push(char::from(CHARSET[usize::from(*d)]));
    }
    for i in 0..6 {
        let shift = 5 * (5 - i);
        let idx = usize::try_from((pm >> shift) & 31).expect("5 bits");
        out.push(char::from(CHARSET[idx]));
    }
    out
}

/// Regroups bytes into 5-bit values, zero-padding the last group.
pub fn to_5bit(bytes: &[u8]) -> Vec<u8> {
    let mut out = Vec::new();
    let (mut acc, mut bits) = (0u32, 0u32);
    for b in bytes {
        acc = (acc << 8) | u32::from(*b);
        bits += 8;
        while bits >= 5 {
            bits -= 5;
            out.push(u8::try_from((acc >> bits) & 31).expect("5 bits"));
        }
    }
    if bits > 0 {
        out.push(u8::try_from((acc << (5 - bits)) & 31).expect("5 bits"));
    }
    out
}

/// Encodes a key (or any bytes) as bech32m.
pub fn encode(hrp: &str, bytes: &[u8]) -> String {
    encode_5bit(hrp, &to_5bit(bytes), BECH32M)
}

/// Decodes a BitBook key string: lowercase only, the expected HRP, a valid bech32m checksum,
/// zero padding, and exactly 32 bytes.
pub fn decode(text: &str, expected_hrp: &str) -> Result<[u8; 32], &'static str> {
    if text.len() > 90 {
        return Err("longer than 90 characters");
    }
    if text.bytes().any(|c| c.is_ascii_uppercase()) {
        return Err("uppercase characters (BitBook keys are lowercase only)");
    }
    let sep = text.rfind('1').ok_or("no separator")?;
    let (hrp, rest) = (&text[..sep], &text[sep + 1..]);
    if hrp != expected_hrp {
        return Err("wrong HRP");
    }
    if rest.len() < 6 {
        return Err("too short");
    }
    let mut data = Vec::with_capacity(rest.len());
    for c in rest.bytes() {
        let pos = CHARSET
            .iter()
            .position(|x| *x == c)
            .ok_or("invalid character")?;
        data.push(u8::try_from(pos).expect("< 32"));
    }
    let mut values = hrp_expand(hrp);
    values.extend_from_slice(&data);
    if polymod(&values) != BECH32M {
        return Err("bad checksum");
    }
    let payload = &data[..data.len() - 6];
    let (mut acc, mut bits) = (0u32, 0u32);
    let mut out = Vec::new();
    for v in payload {
        acc = (acc << 5) | u32::from(*v);
        bits += 5;
        if bits >= 8 {
            bits -= 8;
            out.push(u8::try_from((acc >> bits) & 0xff).expect("8 bits"));
        }
    }
    if bits >= 5 || (acc & ((1 << bits) - 1)) != 0 {
        return Err("non-zero or excess padding");
    }
    out.try_into().map_err(|_| "not 32 bytes")
}

/// Checks only the bech32m checksum of any string (for the BIP-350 vectors).
pub fn checksum_ok(text: &str) -> bool {
    let lower = text.to_ascii_lowercase();
    let Some(sep) = lower.rfind('1') else {
        return false;
    };
    let (hrp, rest) = (&lower[..sep], &lower[sep + 1..]);
    let mut values = hrp_expand(hrp);
    for c in rest.bytes() {
        match CHARSET.iter().position(|x| *x == c) {
            Some(p) => values.push(u8::try_from(p).expect("< 32")),
            None => return false,
        }
    }
    rest.len() >= 6 && polymod(&values) == BECH32M
}

/// Valid bech32m strings from BIP-350 (checksum test cases).
pub const BIP350_VALID: [&str; 7] = [
    "A1LQFN3A",
    "a1lqfn3a",
    "an83characterlonghumanreadablepartthatcontainsthetheexcludedcharactersbioandnumber11sg7hg6",
    "abcdef1l7aum6echk45nj3s0wdvt2fg8x9yrzpqzd3ryx",
    "11llllllllllllllllllllllllllllllllllllllllllllllllllllllllllllllllllllllllllllllllllludsr8",
    "split1checkupstagehandshakeupstreamerranterredcaperredlc445v",
    "?1v759aa",
];

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bip350_vectors_pass() {
        for v in BIP350_VALID {
            assert!(checksum_ok(v), "{v}");
        }
    }

    #[test]
    fn round_trip_and_rejections() {
        let key = [7u8; 32];
        let text = encode("bbs", &key);
        assert_eq!(text.len(), 3 + 1 + 52 + 6);
        assert_eq!(decode(&text, "bbs"), Ok(key));
        assert_eq!(decode(&text, "bb"), Err("wrong HRP"));
        assert!(decode(&text.to_ascii_uppercase(), "bbs").is_err());
        assert_eq!(
            decode(&encode("bbs", &[7u8; 31]), "bbs"),
            Err("not 32 bytes")
        );
    }
}
