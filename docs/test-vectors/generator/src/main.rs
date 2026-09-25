// SPDX-License-Identifier: GPL-3.0-or-later
//! BitBook test-vector generator (TODO S0.9).
//!
//! It computes every vector from fixed, test-only seeds with iroh's own crypto crates (BLAKE3,
//! ed25519-dalek, curve25519-dalek), so the vectors are independent of the C# implementation that
//! Stage 1 tests against them.
//!
//! ```text
//! cargo run --locked -- generate ../v1   # (re)write the vector files
//! cargo run --locked -- check ../v1      # exit 1 if the committed files differ from a fresh run
//! ```

mod bech32m;
mod bip39;
mod documents;
mod jcs;
mod model;
mod ulid;
mod vectors;

use std::collections::BTreeSet;
use std::path::{Path, PathBuf};
use std::process::ExitCode;

/// Every output file, as (path relative to the output directory, bytes).
fn build() -> Vec<(String, Vec<u8>)> {
    let (a, b) = model::users();
    let (docs, index) = documents::build(&a, &b);
    let mut files = vec![
        (
            "keys.json".to_owned(),
            jcs::pretty(&vectors::keys(&a, &b)).into_bytes(),
        ),
        (
            "encodings.json".to_owned(),
            jcs::pretty(&vectors::encodings(&a)).into_bytes(),
        ),
        (
            "derive.json".to_owned(),
            jcs::pretty(&vectors::derive(&a, &b)).into_bytes(),
        ),
        (
            "jcs.json".to_owned(),
            jcs::pretty(&vectors::jcs_cases()).into_bytes(),
        ),
        (
            "documents.json".to_owned(),
            jcs::pretty(&index).into_bytes(),
        ),
    ];
    files.extend(
        docs.into_iter()
            .map(|d| (format!("files/{}", d.name), d.bytes)),
    );
    files
}

fn existing(dir: &Path) -> BTreeSet<String> {
    fn walk(root: &Path, dir: &Path, out: &mut BTreeSet<String>) {
        let Ok(entries) = std::fs::read_dir(dir) else {
            return;
        };
        for e in entries.flatten() {
            let p = e.path();
            if p.is_dir() {
                walk(root, &p, out);
            } else if let Ok(rel) = p.strip_prefix(root) {
                out.insert(rel.to_string_lossy().replace('\\', "/"));
            }
        }
    }
    let mut out = BTreeSet::new();
    walk(dir, dir, &mut out);
    out
}

fn main() -> ExitCode {
    let args: Vec<String> = std::env::args().collect();
    let (Some(mode), Some(dir)) = (args.get(1), args.get(2)) else {
        eprintln!("usage: bitbook-testvec <generate|check> <output dir>");
        return ExitCode::from(2);
    };
    let dir = PathBuf::from(dir);
    let files = build();
    match mode.as_str() {
        "generate" => {
            for (rel, bytes) in &files {
                let path = dir.join(rel);
                std::fs::create_dir_all(path.parent().expect("has parent"))
                    .expect("create directory");
                std::fs::write(&path, bytes).expect("write file");
            }
            println!("wrote {} files to {}", files.len(), dir.display());
            ExitCode::SUCCESS
        }
        "check" => {
            let mut problems = Vec::new();
            for (rel, bytes) in &files {
                match std::fs::read(dir.join(rel)) {
                    Ok(on_disk) if on_disk == *bytes => {}
                    Ok(_) => problems.push(format!("differs: {rel}")),
                    Err(_) => problems.push(format!("missing: {rel}")),
                }
            }
            let expected: BTreeSet<String> = files.iter().map(|(r, _)| r.clone()).collect();
            problems.extend(
                existing(&dir)
                    .difference(&expected)
                    .map(|extra| format!("unexpected: {extra}")),
            );
            if problems.is_empty() {
                println!("test vectors are up to date ({} files)", files.len());
                ExitCode::SUCCESS
            } else {
                for p in &problems {
                    eprintln!("{p}");
                }
                eprintln!(
                    "test vectors are stale: run `cargo run --locked -- generate {}`",
                    dir.display()
                );
                ExitCode::FAILURE
            }
        }
        _ => {
            eprintln!("unknown mode {mode}");
            ExitCode::from(2)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use ed25519_dalek::{Signature, VerifyingKey};

    #[test]
    fn primitives_match_published_vectors() {
        let k = model::Key::from_seed(
            hex::decode("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60")
                .unwrap()
                .try_into()
                .unwrap(),
        );
        assert_eq!(
            hex::encode(k.public()),
            "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a"
        );
        let x = curve25519_dalek::montgomery::MontgomeryPoint::mul_base_clamped(
            hex::decode("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a")
                .unwrap()
                .try_into()
                .unwrap(),
        );
        assert_eq!(
            hex::encode(x.to_bytes()),
            "8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a"
        );
        assert_eq!(
            blake3::hash(b"").to_hex().as_str(),
            "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262"
        );
    }

    #[test]
    fn build_is_deterministic() {
        assert_eq!(build(), build());
    }

    /// A reference receiver check: format, canonical storage (JSON) and signature.
    fn verify_file(bytes: &[u8], tag: &str, key_str: &str) -> Result<(), &'static str> {
        let hrp = &key_str[..key_str.find('1').ok_or("bad key")?];
        let key =
            VerifyingKey::from_bytes(&bech32m::decode(key_str, hrp)?).map_err(|_| "bad key")?;
        let text = std::str::from_utf8(bytes).map_err(|_| "not UTF-8")?;
        let (payload, sig) = if let Some(rest) = text.strip_prefix("---\n") {
            let end = rest.find("\n---\n").ok_or("no closing ---")?;
            let front = &rest[..=end];
            let last = front.lines().last().ok_or("empty front-matter")?;
            let sig = last
                .strip_prefix("sig: ")
                .ok_or("the sig line is not the last front-matter line")?;
            if front.lines().filter(|l| l.starts_with("sig: ")).count() != 1 {
                return Err("more than one sig line");
            }
            let mut keys = std::collections::HashSet::new();
            for l in front.lines().filter(|l| !l.starts_with(' ')) {
                let k = l.split(':').next().unwrap_or_default();
                if !keys.insert(k) {
                    return Err("duplicate front-matter key");
                }
            }
            (text.replacen(&format!("{last}\n"), "", 1), sig.to_owned())
        } else {
            let v = jcs::parse(text).map_err(|_| "invalid JSON")?;
            if jcs::canonical(&v) != text {
                return Err("not stored in canonical form");
            }
            let jcs::Value::Obj(m) = &v else {
                return Err("not an object");
            };
            let Some((_, jcs::Value::Str(sig))) = m.iter().find(|(k, _)| k == "sig") else {
                return Err("no sig");
            };
            check_claims(&v)?;
            (jcs::canonical(&v.without("sig")), sig.clone())
        };
        let raw = base64::Engine::decode(
            &base64::engine::general_purpose::URL_SAFE_NO_PAD,
            sig.strip_prefix("ed25519:").ok_or("bad sig prefix")?,
        )
        .map_err(|_| "bad base64url")?;
        let sig = Signature::from_slice(&raw).map_err(|_| "bad signature length")?;
        key.verify_strict(&model::signing_input(tag, payload.as_bytes()), &sig)
            .map_err(|_| "signature does not verify")
    }

    /// Every `devices.json` entry must carry valid claims by its signing and endpoint keys (SPEC §3.2).
    fn check_claims(v: &jcs::Value) -> Result<(), &'static str> {
        let jcs::Value::Obj(m) = v else { return Ok(()) };
        let get = |m: &Vec<(String, jcs::Value)>, k: &str| match m.iter().find(|(key, _)| key == k)
        {
            Some((_, jcs::Value::Str(x))) => Some(x.clone()),
            _ => None,
        };
        if get(m, "type").as_deref() != Some("devices") {
            return Ok(());
        }
        let identity = bech32m::decode(&get(m, "identity").ok_or("no identity")?, "bb")?;
        let Some((_, jcs::Value::Arr(entries))) = m.iter().find(|(k, _)| k == "devices") else {
            return Err("no devices");
        };
        for e in entries {
            let jcs::Value::Obj(em) = e else {
                return Err("bad entry");
            };
            let key = |k: &str, hrp: &str| bech32m::decode(&get(em, k).ok_or("missing key")?, hrp);
            let (endpoint, signing, kem) = (
                key("endpoint", "bbe")?,
                key("signing", "bbs")?,
                key("kem", "bbk")?,
            );
            let payload = [identity, endpoint, signing, kem].concat();
            let Some((_, jcs::Value::Obj(claim))) = em.iter().find(|(k, _)| k == "claim") else {
                return Err("missing claim");
            };
            for (who, pk) in [("signing", signing), ("endpoint", endpoint)] {
                let sig = get(claim, who).ok_or("missing claim signature")?;
                let raw = base64::Engine::decode(
                    &base64::engine::general_purpose::URL_SAFE_NO_PAD,
                    sig.strip_prefix("ed25519:").ok_or("bad claim prefix")?,
                )
                .map_err(|_| "bad claim base64url")?;
                let sig = Signature::from_slice(&raw).map_err(|_| "bad claim length")?;
                VerifyingKey::from_bytes(&pk)
                    .map_err(|_| "bad device key")?
                    .verify_strict(
                        &model::signing_input("bitbook/v1/device-claim", &payload),
                        &sig,
                    )
                    .map_err(|_| "claim does not verify")?;
            }
        }
        Ok(())
    }

    fn field(meta: &jcs::Value, k: &str) -> String {
        let jcs::Value::Obj(m) = meta else {
            unreachable!()
        };
        match m.iter().find(|(key, _)| key == k) {
            Some((_, jcs::Value::Str(v))) => v.clone(),
            _ => panic!("missing {k}"),
        }
    }

    #[test]
    fn valid_documents_verify_and_invalid_ones_fail_for_the_stated_reason() {
        let (a, b) = model::users();
        let (docs, _) = documents::build(&a, &b);
        for d in &docs {
            if d.name.starts_with("invalid/") {
                let result = verify_file(
                    &d.bytes,
                    &field(&d.meta, "tag"),
                    &field(&d.meta, "verify_with"),
                );
                let reason = field(&d.meta, "must_reject_because");
                let jcs::Value::Obj(m) = &d.meta else {
                    unreachable!()
                };
                let signed_ok = m
                    .iter()
                    .any(|(k, v)| k == "signature_valid" && *v == jcs::Value::Bool(true));
                if signed_ok {
                    // Signed correctly: a later rule is what fails. Check that the rule really is broken.
                    assert!(result.is_ok(), "{}: {result:?}", d.name);
                    let text = String::from_utf8_lossy(&d.bytes);
                    let batch1 = docs
                        .iter()
                        .find(|x| x.name == "a-main-laptop-batch-1.json")
                        .unwrap();
                    let main_id = hex::encode(model::feed_id(&a, "main"));
                    let broken = if reason.starts_with("chain:") {
                        !text.contains(&model::hash_str(&batch1.bytes))
                    } else if reason.starts_with("binding:") {
                        text.contains(&a.device("laptop").bbe())
                            && text.contains(&a.device("pi").bbs())
                    } else if reason.starts_with("entries:") {
                        text.contains(&a.device("laptop").bbe())
                            && !text.contains(&a.device("laptop").bbs())
                    } else if reason.starts_with("primary:") {
                        text.contains(&a.device("pi").bbs())
                    } else if reason.starts_with("feed:") {
                        !text.contains(&main_id)
                    } else {
                        text.contains("audience: aud-close\n")
                    };
                    assert!(broken, "{}: the stated rule isn't actually broken", d.name);
                } else {
                    assert!(result.is_err(), "{} should be rejected ({reason})", d.name);
                }
            } else if !d.sig.is_empty() {
                assert_eq!(
                    verify_file(
                        &d.bytes,
                        &field(&d.meta, "tag"),
                        &field(&d.meta, "verify_with")
                    ),
                    Ok(()),
                    "{}",
                    d.name
                );
            }
        }
    }
}
