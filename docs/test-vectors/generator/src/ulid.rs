// SPDX-License-Identifier: GPL-3.0-or-later
//! ULIDs (SPEC §2.2) and RFC 3339 timestamps at second precision.

const CROCKFORD: &[u8; 32] = b"0123456789ABCDEFGHJKMNPQRSTVWXYZ";

/// A ULID: 48-bit Unix milliseconds, then 80 random bits, as 26 Crockford base32 characters.
pub fn encode(ms: u64, random: [u8; 10]) -> String {
    assert!(ms < (1 << 48), "ULID time overflow");
    let mut v = u128::from(ms) << 80;
    for (i, b) in random.iter().enumerate() {
        v |= u128::from(*b) << (8 * (9 - i));
    }
    (0..26)
        .map(|i| {
            let idx = usize::try_from((v >> (125 - 5 * i)) & 31).expect("5 bits");
            char::from(CROCKFORD[idx])
        })
        .collect()
}

/// Whether a string is a ULID in canonical form (SPEC §2.2): 26 uppercase Crockford characters, first `0`–`7`.
pub fn is_canonical(text: &str) -> bool {
    text.len() == 26 && text.bytes().all(|c| CROCKFORD.contains(&c)) && text.as_bytes()[0] <= b'7'
}

/// Unix milliseconds of an RFC 3339 `YYYY-MM-DDTHH:MM:SSZ` timestamp (the only form BitBook allows).
pub fn unix_ms(ts: &str) -> u64 {
    let b = ts.as_bytes();
    assert!(
        b.len() == 20 && b[4] == b'-' && b[7] == b'-' && b[10] == b'T' && b[19] == b'Z',
        "bad timestamp {ts}"
    );
    let num = |r: std::ops::Range<usize>| -> i64 { ts[r].parse().expect("digits") };
    let (y, m, d) = (num(0..4), num(5..7), num(8..10));
    let secs = num(11..13) * 3600 + num(14..16) * 60 + num(17..19);
    // Days from civil (Howard Hinnant's algorithm).
    let y = if m <= 2 { y - 1 } else { y };
    let era = y.div_euclid(400);
    let yoe = y - era * 400;
    let mp = (m + 9) % 12;
    let doy = (153 * mp + 2) / 5 + d - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    let days = era * 146_097 + doe - 719_468;
    u64::try_from((days * 86_400 + secs) * 1000).expect("after 1970")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn known_values() {
        // The ULID README's seed-time example: ulid(1469918176385) = "01ARYZ6S41TSV4RRFFQ69G5FAV".
        assert_eq!(&encode(1_469_918_176_385, [0; 10])[..10], "01ARYZ6S41");
        assert_eq!(unix_ms("1970-01-01T00:00:00Z"), 0);
        assert_eq!(unix_ms("2000-03-01T00:00:00Z"), 951_868_800_000);
        assert_eq!(encode(0, [0xff; 10]), "0000000000ZZZZZZZZZZZZZZZZ");
        assert!(is_canonical(&encode(u64::MAX >> 16, [0xff; 10])));
    }
}
