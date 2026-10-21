// SPDX-License-Identifier: GPL-3.0-or-later
//! `keys.json`, `encodings.json`, `derive.json` and `jcs.json`.

use crate::jcs::{self, Value, int, s};
use crate::model::{
    Device, Key, User, b64, feed_id, hash_str, seed, seed_n, six_digits, topic_id, topic_key,
};
use crate::{bech32m, bip39, ulid};

/// Common header of every index file.
fn header(description: &str) -> Vec<(&'static str, Value)> {
    vec![
        ("description", s(description)),
        (
            "warning",
            s("TEST ONLY. Every key here is public. Never use these seeds for real identities."),
        ),
        ("spec", s("SPEC.md 1.0-rc1, format 1, protocol bitbook/1")),
        (
            "generator",
            s("docs/test-vectors/generator (cargo run -- generate docs/test-vectors/v1)"),
        ),
    ]
}

fn key_json(k: &Key, hrp: &str) -> Value {
    Value::obj(vec![
        ("seed_hex", s(hex::encode(k.seed))),
        ("public_hex", s(hex::encode(k.public()))),
        ("bech32m", s(bech32m::encode(hrp, &k.public()))),
    ])
}

fn device_json(d: &Device) -> Value {
    Value::obj(vec![
        ("label", s(d.label)),
        ("name", s(d.name)),
        ("endpoint", key_json(&d.endpoint, "bbe")),
        ("signing", key_json(&d.signing, "bbs")),
        (
            "kem",
            Value::obj(vec![
                ("secret_hex", s(hex::encode(d.kem_secret))),
                ("public_hex", s(hex::encode(d.kem_public()))),
                ("bech32m", s(d.bbk())),
            ]),
        ),
    ])
}

fn user_json(u: &User) -> Value {
    let Value::Obj(mut id) = key_json(&u.identity, "bb") else {
        unreachable!()
    };
    id.insert(
        1,
        ("mnemonic".to_owned(), s(bip39::mnemonic(&u.identity.seed))),
    );
    Value::obj(vec![
        ("label", s(u.label)),
        ("name", s(u.name)),
        ("identity", Value::Obj(id)),
        (
            "devices",
            Value::Arr(u.devices.iter().map(device_json).collect()),
        ),
    ])
}

/// `keys.json`: every key of the test users, plus known-answer checks of the primitives.
pub fn keys(a: &User, b: &User) -> Value {
    let rfc8032 = Key::from_seed(
        hex::decode("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60")
            .unwrap()
            .try_into()
            .unwrap(),
    );
    let mut m = header(
        "Keys of the test users (SPEC §3). Seeds are BLAKE3(\"BitBook TEST VECTOR ONLY: \" || label). \
         The identity seed is also the BIP39 entropy (§3.1). KEM keys are X25519 (clamped).",
    );
    m.push(("users", Value::Arr(vec![user_json(a), user_json(b)])));
    m.push((
        "primitive_checks",
        Value::obj(vec![
            (
                "ed25519_rfc8032_test1",
                Value::obj(vec![
                    ("seed_hex", s(hex::encode(rfc8032.seed))),
                    ("public_hex", s(hex::encode(rfc8032.public()))),
                    ("message_hex", s("")),
                    (
                        "signature_hex",
                        s("e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b"),
                    ),
                ]),
            ),
            (
                "x25519_rfc7748_alice",
                Value::obj(vec![
                    ("secret_hex", s("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a")),
                    ("public_hex", s("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a")),
                ]),
            ),
            ("blake3_empty_hex", s(blake3::hash(b"").to_hex().to_string())),
        ]),
    ));
    Value::obj(m)
}

/// The URI of an invite: `bitbook:invite?d=<base64url(JSON)>` (SPEC §9.2), with the JSON in canonical form.
fn invite_uri(invite: &Value) -> String {
    format!(
        "bitbook:invite?d={}",
        b64(jcs::canonical(invite).as_bytes())
    )
}

/// An invite (SPEC §9.2) from A's laptop, and invites that MUST be rejected. Its token is the one the
/// `friend_code` vector in `derive.json` uses, so the two fit together.
fn invite(a: &User) -> Value {
    let token: [u8; 16] = seed_n("A/invite-token");
    let valid = Value::obj(vec![
        ("format", jcs::int(1)),
        ("type", s("invite")),
        ("identity", s(a.bb())),
        ("name", s(a.name)),
        ("endpoints", Value::Arr(vec![s(a.devices[0].bbe())])),
        (
            "addrs",
            jcs::strs(&["192.168.1.20:41641", "[2001:db8::7]:41641"]),
        ),
        ("relay", s("https://relay.example.org")),
        ("token", s(b64(&token))),
        ("expires", s("2026-09-26T10:00:00Z")),
    ]);
    let uri = invite_uri(&valid);
    let invalid: Vec<(String, &str)> = vec![
        (
            invite_uri(&valid.with("type", s("pair"))),
            "type is not invite",
        ),
        (
            invite_uri(&valid.with("format", jcs::int(2))),
            "format is not 1",
        ),
        (
            invite_uri(&valid.with("token", s(b64(&token[..15])))),
            "the token is not 16 bytes",
        ),
        (
            invite_uri(&valid.with("endpoints", Value::Arr(vec![]))),
            "no endpoints",
        ),
        (
            invite_uri(&valid.with("identity", s(a.devices[0].bbe()))),
            "identity is an endpoint key (wrong HRP)",
        ),
        (
            invite_uri(&valid.with("name", s("x".repeat(65)))),
            "name over 64 bytes (SPEC §6.5)",
        ),
        (
            invite_uri(&valid.with("relay", s("http://relay.example.org"))),
            "the relay is not https",
        ),
        (
            invite_uri(&valid.with("addrs", jcs::strs(&["relay.example.org:443"]))),
            "an address is not ip:port",
        ),
        (
            invite_uri(&valid.with("expires", s("2026-09-26T10:00:00.5Z"))),
            "expires is not second-precision RFC 3339",
        ),
        (invite_uri(&valid.without("token")), "the token is missing"),
        (
            uri.replacen("bitbook:invite?", "bitbook:pair?", 1),
            "not an invite URI",
        ),
        (format!("{uri}="), "base64url with padding (SPEC §2.2)"),
    ];
    Value::obj(vec![
        ("json", s(jcs::canonical(&valid))),
        ("uri", s(uri)),
        (
            "with_unknown_field",
            s(invite_uri(&valid.with("x_later", Value::Bool(true)))),
        ),
        (
            "invalid",
            Value::Arr(
                invalid
                    .into_iter()
                    .map(|(u, why)| Value::obj(vec![("uri", s(u)), ("reason", s(why))]))
                    .collect(),
            ),
        ),
    ])
}

/// The URI of a pairing offer: `bitbook:pair?d=<base64url(JSON)>` (SPEC §3.5), with the JSON in canonical form.
fn pair_uri(offer: &Value) -> String {
    format!("bitbook:pair?d={}", b64(jcs::canonical(offer).as_bytes()))
}

/// A pairing offer (SPEC §3.5, E9) shown by A's Pi node, and offers that MUST be rejected. Its token and keys are
/// the ones the `pair_code` vector in `derive.json` uses, so the two fit together.
fn pair(a: &User) -> Value {
    let n = a.device("pi");
    let token: [u8; 16] = seed_n("A/pair-token");
    let valid = Value::obj(vec![
        ("format", jcs::int(1)),
        ("type", s("pair")),
        ("name", s(n.name)),
        ("endpoint", s(n.bbe())),
        ("signing", s(n.bbs())),
        ("kem", s(n.bbk())),
        ("addrs", jcs::strs(&["192.168.1.30:41641"])),
        ("token", s(b64(&token))),
        ("expires", s("2026-09-25T14:42:00Z")),
    ]);
    let uri = pair_uri(&valid);
    let invalid: Vec<(String, &str)> = vec![
        (
            pair_uri(&valid.with("type", s("invite"))),
            "type is not pair",
        ),
        (
            pair_uri(&valid.with("format", jcs::int(2))),
            "format is not 1",
        ),
        (
            pair_uri(&valid.with("token", s(b64(&token[..15])))),
            "the token is not 16 bytes",
        ),
        (
            pair_uri(&valid.with("endpoint", s(n.bbs()))),
            "endpoint is a signing key (wrong HRP)",
        ),
        (
            pair_uri(&valid.with("name", s("x".repeat(65)))),
            "name over 64 bytes",
        ),
        (pair_uri(&valid.with("name", s(""))), "an empty name"),
        (
            pair_uri(&valid.with("addrs", jcs::strs(&["node.local:41641"]))),
            "an address is not ip:port",
        ),
        (
            pair_uri(&valid.with("expires", s("2026-09-25 14:42:00"))),
            "expires is not RFC 3339",
        ),
        (pair_uri(&valid.without("kem")), "the KEM key is missing"),
        (
            uri.replacen("bitbook:pair?", "bitbook:invite?", 1),
            "not a pairing URI",
        ),
        (format!("{uri}="), "base64url with padding (SPEC §2.2)"),
    ];
    Value::obj(vec![
        ("json", s(jcs::canonical(&valid))),
        ("uri", s(uri)),
        (
            "with_unknown_field",
            s(pair_uri(&valid.with("x_later", Value::Bool(true)))),
        ),
        (
            "invalid",
            Value::Arr(
                invalid
                    .into_iter()
                    .map(|(u, why)| Value::obj(vec![("uri", s(u)), ("reason", s(why))]))
                    .collect(),
            ),
        ),
    ])
}

/// `encodings.json`: bech32m, BIP39, ULID, base64url, hash and timestamp forms (SPEC §2.2).
#[allow(clippy::too_many_lines)] // one flat list of vectors reads best
pub fn encodings(a: &User) -> Value {
    let pk = a.identity.public();
    let good = bech32m::encode("bb", &pk);
    let mut bad_sum = good.clone().into_bytes();
    let last = bad_sum.len() - 1;
    bad_sum[last] = if bad_sum[last] == b'q' { b'p' } else { b'q' };
    let mut padded = bech32m::to_5bit(&pk);
    *padded.last_mut().expect("52 groups") |= 1; // one of the 4 padding bits set
    let invalid = vec![
        (
            s(bech32m::encode("bbs", &pk)),
            "bb",
            "wrong HRP (a signing key where an identity key is expected)",
        ),
        (
            s(String::from_utf8(bad_sum).expect("ASCII")),
            "bb",
            "bad checksum (last character changed)",
        ),
        (
            s(good.to_ascii_uppercase()),
            "bb",
            "uppercase (BitBook keys are lowercase only)",
        ),
        (
            s(format!("{}{}", &good[..8], good[8..].to_ascii_uppercase())),
            "bb",
            "mixed case",
        ),
        (
            s(bech32m::encode("bb", &pk[..31])),
            "bb",
            "31 bytes instead of 32",
        ),
        (
            s(bech32m::encode("bb", &[pk.as_slice(), &[0]].concat())),
            "bb",
            "33 bytes instead of 32",
        ),
        (
            s(bech32m::encode_5bit("bb", &padded, bech32m::BECH32M)),
            "bb",
            "non-zero padding bits",
        ),
        (
            s(bech32m::encode_5bit(
                "bb",
                &bech32m::to_5bit(&pk),
                bech32m::BECH32,
            )),
            "bb",
            "bech32 (BIP-173) checksum, not bech32m",
        ),
    ];
    for (v, hrp, _) in &invalid {
        let Value::Str(text) = v else { unreachable!() };
        assert!(
            bech32m::decode(text, hrp).is_err(),
            "negative vector decodes: {text}"
        );
    }
    let valid: Vec<Value> = [
        ("bb", pk),
        ("bbs", a.devices[0].signing.public()),
        ("bbe", a.devices[0].endpoint.public()),
        ("bbk", a.devices[0].kem_public()),
    ]
    .iter()
    .map(|(hrp, key)| {
        let text = bech32m::encode(hrp, key);
        assert_eq!(bech32m::decode(&text, hrp).as_ref(), Ok(key));
        Value::obj(vec![
            ("hrp", s(*hrp)),
            ("hex", s(hex::encode(key))),
            ("string", s(text)),
        ])
    })
    .collect();

    let mut bip39_cases: Vec<Value> = bip39::OFFICIAL
        .iter()
        .map(|(e, w)| {
            Value::obj(vec![
                ("source", s("BIP39 reference vectors")),
                ("entropy_hex", s(*e)),
                ("mnemonic", s(*w)),
            ])
        })
        .collect();
    bip39_cases.push(Value::obj(vec![
        ("source", s("user A identity seed")),
        ("entropy_hex", s(hex::encode(a.identity.seed))),
        ("mnemonic", s(bip39::mnemonic(&a.identity.seed))),
    ]));

    let ulids: Vec<Value> = [
        ("2026-09-25T10:05:00Z", "ulid/example-1"),
        ("1970-01-01T00:00:00Z", "ulid/epoch"),
    ]
    .iter()
    .map(|(ts, label)| {
        let ms = ulid::unix_ms(ts);
        let r: [u8; 10] = seed_n(label);
        Value::obj(vec![
            ("time", s(*ts)),
            ("unix_ms", int(i64::try_from(ms).expect("fits"))),
            ("random_hex", s(hex::encode(r))),
            ("ulid", s(ulid::encode(ms, r))),
        ])
    })
    .collect();

    let b64_cases: Vec<Value> = [0usize, 1, 2, 3, 16, 32]
        .iter()
        .map(|n| {
            let bytes = &seed("base64url")[..*n];
            Value::obj(vec![
                ("hex", s(hex::encode(bytes))),
                ("base64url", s(b64(bytes))),
            ])
        })
        .collect();

    let mut m = header(
        "Text encodings (SPEC §2.2): bech32m keys, BIP39, ULID, base64url, hash strings, timestamps.",
    );
    m.push((
        "bech32m",
        Value::obj(vec![
            ("rule", s("data = the 32 key bytes regrouped into 5-bit values (big-endian, zero-padded, no version prefix); lowercase only")),
            ("valid", Value::Arr(valid)),
            (
                "invalid",
                Value::Arr(invalid.into_iter().map(|(v, hrp, why)| Value::obj(vec![("string", v), ("expected_hrp", s(hrp)), ("reason", s(why))])).collect()),
            ),
            ("bip350_valid_checksums", Value::Arr(bech32m::BIP350_VALID.iter().inspect(|x| assert!(bech32m::checksum_ok(x), "{x}")).map(|x| s(*x)).collect())),
        ]),
    ));
    m.push(("bip39", Value::Arr(bip39_cases)));
    m.push(("ulid", Value::Arr(ulids)));
    m.push((
        "ulid_invalid",
        Value::Arr(
            [
                (
                    "01m3c0d070gdc03v0xydpw9hea",
                    "lowercase (the canonical form is uppercase)",
                ),
                (
                    "01M3C0D07OGDC03V0XYDPW9HEA",
                    "contains O (a Crockford alias)",
                ),
                (
                    "01M3C0D07IGDC03V0XYDPW9HEA",
                    "contains I (a Crockford alias)",
                ),
                (
                    "01M3C0D07LGDC03V0XYDPW9HEA",
                    "contains L (a Crockford alias)",
                ),
                (
                    "01M3C0D07UGDC03V0XYDPW9HEA",
                    "contains U (not in the alphabet)",
                ),
                ("01M3C0D070GDC03V0XYDPW9HE", "25 characters"),
                (
                    "81M3C0D070GDC03V0XYDPW9HEA",
                    "first character above 7 (overflows 128 bits)",
                ),
            ]
            .iter()
            .inspect(|(u, _)| assert!(!ulid::is_canonical(u), "{u} must be invalid"))
            .map(|(u, why)| Value::obj(vec![("string", s(*u)), ("reason", s(*why))]))
            .collect(),
        ),
    ));
    m.push(("base64url", Value::Arr(b64_cases)));
    m.push(("invite", invite(a)));
    m.push(("pair", pair(a)));
    m.push((
        "hash_string",
        Value::obj(vec![
            ("input_utf8", s("BitBook")),
            ("value", s(hash_str(b"BitBook"))),
        ]),
    ));
    m.push((
        "timestamps",
        Value::obj(vec![
            (
                "valid",
                jcs::strs(&["2026-09-25T10:00:00Z", "1970-01-01T00:00:00Z"]),
            ),
            (
                "invalid",
                jcs::strs(&[
                    "2026-09-25T10:00:00.5Z",
                    "2026-09-25T10:00:00+00:00",
                    "2026-09-25 10:00:00Z",
                    "2026-09-25T10:00:00z",
                    "2026-09-25T10:00Z",
                    "2026-9-25T10:00:00Z",
                ]),
            ),
        ]),
    ));
    Value::obj(m)
}

fn derive_case(context: &str, input: &[u8], extra: Vec<(&str, Value)>) -> (Value, [u8; 32]) {
    let out = blake3::derive_key(context, input);
    let mut m = vec![
        ("context", s(context)),
        ("input_hex", s(hex::encode(input))),
    ];
    m.extend(extra);
    m.push(("output_hex", s(hex::encode(out))));
    (Value::obj(m), out)
}

/// Deterministic content for the hash-sequence vector: byte `i` is `i mod 251`.
pub fn pattern_bytes(len: usize) -> Vec<u8> {
    (0..len)
        .map(|i| u8::try_from(i % 251).expect("< 251"))
        .collect()
}

fn hash_sequence() -> Value {
    const PART: usize = 32 * 1024 * 1024;
    let len = 2 * PART + 1000;
    let data = pattern_bytes(len);
    let parts: Vec<[u8; 32]> = data
        .chunks(PART)
        .map(|c| *blake3::hash(c).as_bytes())
        .collect();
    let seq: Vec<u8> = parts.concat();
    Value::obj(vec![
        (
            "rule",
            s(
                "CONSTRUCTION ONLY: shows how SPEC §6.8 builds a hash sequence (32 MiB parts, the last shorter; the blob is the concatenation of the 32-byte part hashes). This 64 MiB file is below the 256 MiB threshold, so a real record MUST store it as blob: raw.",
            ),
        ),
        ("content", s("byte i of the file is i mod 251")),
        ("size", int(i64::try_from(len).expect("fits"))),
        ("part_size", int(i64::try_from(PART).expect("fits"))),
        (
            "part_hashes",
            Value::Arr(
                parts
                    .iter()
                    .map(|p| s(format!("blake3:{}", hex::encode(p))))
                    .collect(),
            ),
        ),
        ("hash", s(hash_str(&seq))),
        ("file_hash", s(hash_str(&data))),
    ])
}

/// `derive.json`: every `derive_key` context of SPEC §2.3 with concrete inputs.
#[allow(clippy::too_many_lines)] // one flat list of vectors reads best
pub fn derive(a: &User, b: &User) -> Value {
    let feeds: Vec<(&User, String)> = vec![
        (a, "main".into()),
        (a, "self".into()),
        (a, "aud-close".into()),
        (a, format!("chat-{}", b.bb())),
        (a, "mirror-main-1".into()),
        (b, "main".into()),
    ];
    let mut feed_cases = Vec::new();
    let mut topic_cases = Vec::new();
    for (owner, name) in &feeds {
        let mut input = owner.identity.public().to_vec();
        input.extend_from_slice(name.as_bytes());
        let (case, id) = derive_case(
            "bitbook/v1/feed-id",
            &input,
            vec![("owner", s(owner.bb())), ("feed_name", s(name.clone()))],
        );
        assert_eq!(id, feed_id(owner, name));
        feed_cases.push(case);
        if name.starts_with("mirror-") {
            continue; // mirror feeds have no audience.json and no gossip (SPEC §12.4)
        }
        let key = topic_key(owner, name);
        let (t, tid) = derive_case(
            "bitbook/v1/gossip-topic",
            &[id.as_slice(), &key].concat(),
            vec![
                ("feed_id", s(hex::encode(id))),
                ("topic_key_b64u", s(b64(&key))),
                (
                    "input_layout",
                    s("feed_id (32) || topic_key (32); topic_key from the feed's audience.json"),
                ),
            ],
        );
        assert_eq!(tid, topic_id(&id, &key));
        topic_cases.push(t);
    }

    let n = a.device("pi");
    let pair_token: [u8; 16] = seed_n("A/pair-token");
    let pair_input = [
        a.identity.public(),
        n.endpoint.public(),
        n.signing.public(),
        n.kem_public(),
    ]
    .concat();
    let pair_input = [pair_input.as_slice(), &pair_token].concat();
    let (mut pair, pair_out) = derive_case(
        "bitbook/v1/pair-code",
        &pair_input,
        vec![
            ("identity", s(a.bb())),
            ("new_device", s(format!("{} ({})", n.name, n.bbe()))),
            ("token_b64u", s(b64(&pair_token))),
            (
                "input_layout",
                s(
                    "identity_pub (32) || N.endpoint (32) || N.signing (32) || N.kem (32) || token (16)",
                ),
            ),
        ],
    );
    pair = pair.with("code", s(six_digits(&pair_out)));

    let invite_token: [u8; 16] = seed_n("A/invite-token");
    let friend_input = [
        a.identity.public().as_slice(),
        &b.identity.public(),
        &invite_token,
    ]
    .concat();
    let (mut friend, friend_out) = derive_case(
        "bitbook/v1/friend-code",
        &friend_input,
        vec![
            ("inviter", s(a.bb())),
            ("invitee", s(b.bb())),
            ("token_b64u", s(b64(&invite_token))),
            (
                "input_layout",
                s("inviter_identity (32) || invitee_identity (32) || token (16)"),
            ),
        ],
    );
    friend = friend.with("code", s(six_digits(&friend_out)));

    // A friend code that needs zero padding, found by trying tokens in order.
    let (zero_case, zero_code) = (0u32..100_000)
        .map(|i| {
            let token: [u8; 16] = seed_n(&format!("A/invite-token/zero-pad/{i}"));
            let input = [a.identity.public().as_slice(), &b.identity.public(), &token].concat();
            let (case, out) = derive_case(
                "bitbook/v1/friend-code",
                &input,
                vec![("token_b64u", s(b64(&token)))],
            );
            (case, six_digits(&out))
        })
        .find(|(_, code)| code.starts_with('0'))
        .expect("some code starts with 0");
    let zero_case = zero_case.with("code", s(zero_code));

    let machine_cases: Vec<Value> = [
        ("5f3c1e0b2a4d4e6f8a9b0c1d2e3f4a5b", "A/installation-id"),
        ("", "A/installation-id"),
    ]
    .iter()
    .map(|(machine, label)| {
        let inst: [u8; 16] = seed_n(label);
        let input = [machine.as_bytes(), &inst].concat();
        let (case, out) = derive_case(
            "bitbook/v1/machine-binding",
            &input,
            vec![
                ("os_machine_id", s(*machine)),
                ("installation_id_hex", s(hex::encode(inst))),
            ],
        );
        case.with("machine", s(format!("blake3:{}", hex::encode(out))))
    })
    .collect();

    let ek = seed("A/main/epoch-1/EK");
    let note = crate::documents::NOTE.as_bytes();
    let blob_input = [ek.as_slice(), blake3::hash(note).as_bytes()].concat();
    let (blob_key, _) = derive_case(
        "bitbook/v1/blob-key",
        &blob_input,
        vec![(
            "input_layout",
            s("EK (32) || BLAKE3(plaintext) (32); plaintext = files/a-note.txt"),
        )],
    );
    let (mirror_key, _) = derive_case(
        "bitbook/v1/mirror-index",
        &ek,
        vec![("input_layout", s("EK (32)"))],
    );
    let (wrap, _) = derive_case(
        "bitbook/v1/device-key-wrap",
        &a.identity.seed,
        vec![("input_layout", s("identity seed (32)"))],
    );
    let main_id = feed_id(a, "main");
    let info = [
        b"bitbook/v1/epoch-key".as_slice(),
        &main_id,
        &1u64.to_be_bytes(),
    ]
    .concat();

    let mut m = header(
        "Every derive_key context of SPEC §2.3 with concrete inputs. Keys and tokens enter as raw bytes.",
    );
    m.push(("feed_ids", Value::Arr(feed_cases)));
    m.push(("topic_ids", Value::Arr(topic_cases)));
    m.push(("pair_code", pair));
    m.push(("friend_code", friend));
    m.push(("friend_code_zero_padded", zero_case));
    m.push(("machine_binding", Value::Arr(machine_cases)));
    m.push(("device_key_wrap", wrap));
    m.push(("epoch_key_hex", s(hex::encode(ek))));
    m.push(("blob_key", blob_key));
    m.push(("mirror_index_key", mirror_key));
    m.push((
        "hpke_info",
        Value::obj(vec![
            (
                "layout",
                s("\"bitbook/v1/epoch-key\" || feed_id (32) || uint64_be(epoch) (SPEC §12.2)"),
            ),
            ("feed_id", s(hex::encode(main_id))),
            ("epoch", int(1)),
            ("info_hex", s(hex::encode(info))),
        ]),
    ));
    let gateway_mac: [u8; 6] = [0x02, 0x00, 0x5e, 0x10, 0x20, 0x30];
    let (lan, lan_out) = derive_case(
        "bitbook/v1/lan-fingerprint",
        &gateway_mac,
        vec![(
            "input_layout",
            s("the default gateway's 6-byte MAC address (SPEC §10.1)"),
        )],
    );
    m.push((
        "lan_fingerprint",
        lan.with("fingerprint", s(hex::encode(&lan_out[..16]))),
    ));
    m.push(("hash_sequence", hash_sequence()));
    Value::obj(m)
}

/// `jcs.json`: canonicalization cases (SPEC §2.4) parsed from non-canonical input text.
pub fn jcs_cases() -> Value {
    let cases: [(&str, &str); 7] = [
        (
            "member order and whitespace",
            "{ \"seq\": 7,\n  \"format\": 1, \"type\": \"devices\" }",
        ),
        (
            "nested objects and arrays",
            "{\"b\":[{\"z\":1,\"y\":[3,2,1]},{}],\"a\":{\"d\":null,\"c\":false}}",
        ),
        (
            "escapes are normalized",
            "{\"s\":\"\\u0041\\u00e9\\/\\ud83d\\ude00\\u2028\"}",
        ),
        (
            "control characters",
            "{\"c\":\"\\u0000\\u0008\\u0009\\u000a\\u000c\\u000d\\u001f\\u007f\\\"\\\\\"}",
        ),
        (
            "non-ASCII keys sort by UTF-16 code units",
            "{\"\\ufffd\":1,\"\\ud83d\\ude00\":2,\"\\u00e9\":3,\"z\":4,\"Z\":5,\"\":6}",
        ),
        (
            "integers",
            "{\"n\":[0,-0,1,-1,9007199254740991,-9007199254740991]}",
        ),
        (
            "unicode text is kept as UTF-8",
            "{\"name\":\"Zoë 😀 日本\"}",
        ),
    ];
    let rejects: [(&str, &str); 7] = [
        ("fraction", "{\"n\":1.5}"),
        ("exponent", "{\"n\":1e3}"),
        ("leading zero", "{\"n\":01}"),
        ("integer above 2^53 - 1", "{\"n\":9007199254740992}"),
        ("duplicate key", "{\"a\":1,\"a\":2}"),
        ("unpaired surrogate", "{\"s\":\"\\ud800\"}"),
        ("trailing comma", "{\"a\":[1,]}"),
    ];
    let mut m = header(
        "RFC 8785 canonicalization for BitBook's subset (SPEC §2.4): parse `input`, then canonicalize; the result MUST equal `canonical` byte for byte. `reject` inputs MUST fail.",
    );
    m.push((
        "cases",
        Value::Arr(
            cases
                .iter()
                .map(|(name, input)| {
                    let v = jcs::parse(input).unwrap_or_else(|e| panic!("{name}: {e}"));
                    Value::obj(vec![
                        ("name", s(*name)),
                        ("input", s(*input)),
                        ("canonical", s(jcs::canonical(&v))),
                    ])
                })
                .collect(),
        ),
    ));
    m.push((
        "reject",
        Value::Arr(
            rejects
                .iter()
                .map(|(name, input)| {
                    assert!(jcs::parse(input).is_err(), "{name} must be rejected");
                    Value::obj(vec![("name", s(*name)), ("input", s(*input))])
                })
                .collect(),
        ),
    ));
    Value::obj(m)
}
