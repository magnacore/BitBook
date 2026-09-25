// SPDX-License-Identifier: GPL-3.0-or-later
//! Signed documents (SPEC §2.4–§2.5, §3.2, §6–§10.3) as exact bytes under `files/`, plus
//! `documents.json`, which indexes them with their payloads, signatures and hashes. Also broken
//! copies under `files/invalid/` that verifiers MUST reject.

use crate::jcs::{self, Value, int, s, strs};
use crate::model::{Device, Key, User, b64, feed_id, hash_str, seed_n};
use crate::ulid;

/// The attachment used by the post (and by the blob-key vector).
pub const NOTE: &str = "Hello, attachment! This file is part of BitBook's test vectors.\n";

/// One output file.
pub struct Doc {
    /// Path under `v1/files/`
    pub name: String,
    /// Exact bytes
    pub bytes: Vec<u8>,
    /// Index entry for `documents.json`
    pub meta: Value,
    /// The signature string (empty for unsigned files)
    pub sig: String,
}

fn ulid_at(ts: &str, label: &str) -> String {
    ulid::encode(ulid::unix_ms(ts), seed_n(label))
}

/// Signs a JSON document: the payload is JCS without `sig`; the stored bytes are JCS with `sig`.
fn signed_json(
    name: &str,
    feed_path: &str,
    obj: &Value,
    tag: &str,
    key: &Key,
    key_str: &str,
) -> Doc {
    let payload = jcs::canonical(&obj.without("sig"));
    let sig = key.sign(tag, payload.as_bytes());
    let bytes = jcs::canonical(&obj.with("sig", s(sig.clone()))).into_bytes();
    let meta = Value::obj(vec![
        ("file", s(format!("files/{name}"))),
        ("format", s("json")),
        ("feed_path", s(feed_path)),
        ("tag", s(tag)),
        ("verify_with", s(key_str)),
        ("payload", s(payload)),
        ("sig", s(sig.clone())),
        ("size", int(i64::try_from(bytes.len()).expect("fits"))),
        ("blake3", s(hash_str(&bytes))),
    ]);
    Doc {
        name: name.to_owned(),
        bytes,
        meta,
        sig,
    }
}

/// Signs a Markdown record: the payload is the file without its `sig:` line (SPEC §2.5).
fn record(name: &str, feed_path: &str, front: &str, body: &str, key: &Key, key_str: &str) -> Doc {
    let payload = format!("---\n{front}---\n{body}");
    let sig = key.sign("bitbook/v1/record", payload.as_bytes());
    let bytes = format!("---\n{front}sig: {sig}\n---\n{body}").into_bytes();
    let meta = Value::obj(vec![
        ("file", s(format!("files/{name}"))),
        ("format", s("markdown")),
        ("feed_path", s(feed_path)),
        ("tag", s("bitbook/v1/record")),
        ("verify_with", s(key_str)),
        ("payload", s(payload)),
        ("sig", s(sig.clone())),
        ("size", int(i64::try_from(bytes.len()).expect("fits"))),
        ("blake3", s(hash_str(&bytes))),
    ]);
    Doc {
        name: name.to_owned(),
        bytes,
        meta,
        sig,
    }
}

fn device_entry(d: &Device) -> Value {
    Value::obj(vec![
        ("name", s(d.name)),
        ("endpoint", s(d.bbe())),
        ("signing", s(d.bbs())),
        ("kem", s(d.bbk())),
        ("role", s(d.role)),
        ("added", s(d.added)),
    ])
}

fn devices_doc(u: &User, seq: i64, entries: Vec<Value>) -> Value {
    Value::obj(vec![
        ("format", int(1)),
        ("type", s("devices")),
        ("identity", s(u.bb())),
        ("seq", int(seq)),
        ("devices", Value::Arr(entries)),
    ])
}

fn op_add(path: &str, doc_bytes: &[u8], kind: &str) -> Value {
    Value::obj(vec![
        ("op", s("add")),
        ("path", s(path)),
        ("hash", s(hash_str(doc_bytes))),
        ("size", int(i64::try_from(doc_bytes.len()).expect("fits"))),
        ("kind", s(kind)),
    ])
}

fn op_remove(path: &str) -> Value {
    Value::obj(vec![("op", s("remove")), ("path", s(path))])
}

struct BatchArgs<'a> {
    owner: &'a User,
    feed: &'a str,
    device: &'a Device,
    seq: i64,
    prev: Option<&'a [u8]>,
    time: &'a str,
    snapshot: bool,
    ops: Vec<Value>,
}

fn batch(name: &str, b: BatchArgs) -> Doc {
    let obj = Value::obj(vec![
        ("format", int(1)),
        ("type", s("batch")),
        ("feed", s(hex::encode(feed_id(b.owner, b.feed)))),
        ("owner", s(b.owner.bb())),
        ("signer", s(b.device.bbs())),
        ("seq", int(b.seq)),
        ("prev", b.prev.map_or(Value::Null, |p| s(hash_str(p)))),
        ("time", s(b.time)),
        ("snapshot", Value::Bool(b.snapshot)),
        ("ops", Value::Arr(b.ops)),
    ]);
    let path = format!(".manifest/{}/batches/{}.json", b.device.bbs(), b.seq);
    signed_json(
        name,
        &path,
        &obj,
        "bitbook/v1/batch",
        &b.device.signing,
        &b.device.bbs(),
    )
}

#[allow(clippy::too_many_arguments)]
fn head(
    name: &str,
    owner: &User,
    feed: &str,
    device: &Device,
    seq: i64,
    batch_bytes: &[u8],
    last_snapshot: Option<i64>,
    audience: Option<&[u8]>,
    time: &str,
) -> Doc {
    let obj = Value::obj(vec![
        ("format", int(1)),
        ("type", s("head")),
        ("feed", s(hex::encode(feed_id(owner, feed)))),
        ("owner", s(owner.bb())),
        ("signer", s(device.bbs())),
        ("seq", int(seq)),
        ("batch", s(hash_str(batch_bytes))),
        ("last_snapshot", last_snapshot.map_or(Value::Null, int)),
        ("audience", audience.map_or(Value::Null, |a| s(hash_str(a)))),
        ("time", s(time)),
    ]);
    let path = format!(".manifest/{}/head.json", device.bbs());
    signed_json(
        name,
        &path,
        &obj,
        "bitbook/v1/head",
        &device.signing,
        &device.bbs(),
    )
}

fn invalid(name: &str, bytes: Vec<u8>, rule: &str, verify_with: &str, tag: &str) -> Doc {
    let meta = Value::obj(vec![
        ("file", s(format!("files/invalid/{name}"))),
        ("tag", s(tag)),
        ("verify_with", s(verify_with)),
        ("must_reject_because", s(rule)),
    ]);
    Doc {
        name: format!("invalid/{name}"),
        bytes,
        meta,
        sig: String::new(),
    }
}

/// Every document, in a fixed order.
#[allow(clippy::too_many_lines)]
pub fn build(a: &User, b: &User) -> (Vec<Doc>, Value) {
    let laptop = a.device("laptop");
    let (pi, phone) = (a.device("pi"), a.device("phone"));
    let b_laptop = b.device("laptop");
    let main_id = hex::encode(feed_id(a, "main"));

    // State documents.
    let a_dev1 = signed_json(
        "a-devices-1.json",
        "devices.json",
        &devices_doc(a, 1, vec![device_entry(laptop)]),
        "bitbook/v1/devices",
        &a.identity,
        &a.bb(),
    );
    let revoked = device_entry(phone).with(
        "revoked",
        Value::obj(vec![
            ("at", s("2026-09-20T00:00:00Z")),
            ("last_seq", Value::obj(vec![(main_id.as_str(), int(3))])),
        ]),
    );
    let a_dev2 = signed_json(
        "a-devices-2.json",
        "devices.json",
        &devices_doc(a, 2, vec![device_entry(laptop), device_entry(pi), revoked]),
        "bitbook/v1/devices",
        &a.identity,
        &a.bb(),
    );
    let b_dev1 = signed_json(
        "b-devices-1.json",
        "devices.json",
        &devices_doc(b, 1, vec![device_entry(b_laptop)]),
        "bitbook/v1/devices",
        &b.identity,
        &b.bb(),
    );
    let audience_obj = Value::obj(vec![
        ("format", int(1)),
        ("type", s("audience")),
        ("feed", s("main")),
        ("owner", s(a.bb())),
        ("seq", int(1)),
        ("members", strs(&[&b.bb()])),
        ("mesh", Value::Bool(true)),
        ("epoch", int(1)),
        ("signer", s(laptop.bbs())),
    ]);
    let audience = signed_json(
        "a-audience-main-1.json",
        "audience.json",
        &audience_obj,
        "bitbook/v1/audience",
        &laptop.signing,
        &laptop.bbs(),
    );

    let event_id = ulid_at("2026-09-25T10:06:00Z", "A/self/event-1");
    let event_obj = Value::obj(vec![
        ("format", int(1)),
        ("type", s("self-event")),
        ("id", s(event_id.clone())),
        ("signer", s(laptop.bbs())),
        ("time", s("2026-09-25T10:06:00Z")),
        ("event", s("friend.accepted")),
        (
            "data",
            Value::obj(vec![
                ("identity", s(b.bb())),
                ("name", s("Bob")),
                ("relay", s("https://relay.example.org")),
                ("audiences", strs(&["main"])),
            ]),
        ),
    ]);
    let event_path = format!("events/2026/09/{event_id}.json");
    let event = signed_json(
        "a-self-event-1.json",
        &event_path,
        &event_obj,
        "bitbook/v1/self",
        &laptop.signing,
        &laptop.bbs(),
    );

    let presence_obj = Value::obj(vec![
        ("format", int(1)),
        ("type", s("presence")),
        ("owner", s(a.bb())),
        ("endpoint", s(laptop.bbe())),
        ("seq", int(1)),
        ("time", s("2026-09-25T10:30:00Z")),
        ("addrs", strs(&["203.0.113.7:41641", "[2001:db8::7]:41641"])),
        ("relay", s("https://relay.example.org")),
        ("instance", s(b64(&seed_n::<16>("A/laptop/instance-1")))),
        ("self_upto", s(event_id.clone())),
        ("signer", s(laptop.bbs())),
    ]);
    let presence_path = format!("presence/{}.json", laptop.bbe());
    let presence = signed_json(
        "a-presence-laptop-1.json",
        &presence_path,
        &presence_obj,
        "bitbook/v1/presence",
        &laptop.signing,
        &laptop.bbs(),
    );

    // Records.
    let common = |kind: &str, id: &str, author: &User, dev: &Device, created: &str| {
        format!(
            "format: 1\nkind: {kind}\nid: {id}\nauthor: {}\nsigner: {}\ncreated: {created}\n",
            author.bb(),
            dev.bbs()
        )
    };
    let profile_id = ulid_at("2026-09-25T10:00:00Z", "A/profile-1");
    let profile = record(
        "a-profile-1.md",
        "profile.md",
        &format!(
            "{}seq: 1\nname: Alice\n",
            common("profile", &profile_id, a, laptop, "2026-09-25T10:00:00Z")
        ),
        "Test-vector profile for Alice.\n",
        &laptop.signing,
        &laptop.bbs(),
    );
    let post_id = ulid_at("2026-09-25T10:05:00Z", "A/post-1");
    let note = NOTE.as_bytes();
    let media_path = format!("media/2026/09/{post_id}/note.txt");
    let post_front = format!(
        "{}audience: main\nattachments:\n  - path: {media_path}\n    mime: text/plain\n    size: {}\n    file_hash: {h}\n    blob: raw\n    hash: {h}\n",
        common("post", &post_id, a, laptop, "2026-09-25T10:05:00Z"),
        note.len(),
        h = hash_str(note),
    );
    let post_path = format!("posts/2026/09/{post_id}.md");
    let post_body = "Hello from **BitBook**! Zoë says hi 😀\n\nThis post is a test vector.\n";
    let post = record(
        "a-post-1.md",
        &post_path,
        &post_front,
        post_body,
        &laptop.signing,
        &laptop.bbs(),
    );
    let note_doc = Doc {
        name: "a-note.txt".into(),
        bytes: note.to_vec(),
        meta: Value::obj(vec![
            ("file", s("files/a-note.txt")),
            ("format", s("media")),
            ("feed_path", s(media_path.clone())),
            ("size", int(i64::try_from(note.len()).expect("fits"))),
            ("blake3", s(hash_str(note))),
        ]),
        sig: String::new(),
    };
    let target = |id: &str| format!("target:\n  author: {}\n  id: {id}\n", a.bb());
    let comment_id = ulid_at("2026-09-25T10:10:00Z", "B/comment-1");
    let comment_path = format!("comments/2026/09/{comment_id}.md");
    let comment = record(
        "b-comment-1.md",
        &comment_path,
        &format!(
            "{}{}",
            common("comment", &comment_id, b, b_laptop, "2026-09-25T10:10:00Z"),
            target(&post_id)
        ),
        "Nice post, Alice!\n",
        &b_laptop.signing,
        &b_laptop.bbs(),
    );
    let delete_id = ulid_at("2026-09-25T10:20:00Z", "A/delete-1");
    let delete_path = format!("deletes/2026/09/{delete_id}.md");
    let delete = record(
        "a-delete-1.md",
        &delete_path,
        &format!(
            "{}{}",
            common("delete", &delete_id, a, laptop, "2026-09-25T10:20:00Z"),
            target(&post_id)
        ),
        "",
        &laptop.signing,
        &laptop.bbs(),
    );
    let chat_id = ulid_at("2026-09-25T10:15:00Z", "A/chat-1");
    let chat_path = format!("messages/2026/09/{chat_id}.md");
    let chat = record(
        "a-chat-1.md",
        &chat_path,
        &format!(
            "{}to: {}\n",
            common("chat", &chat_id, a, laptop, "2026-09-25T10:15:00Z"),
            b.bb()
        ),
        "Hi Bob 👋\n",
        &laptop.signing,
        &laptop.bbs(),
    );

    // Chains.
    let batch1 = batch(
        "a-main-laptop-batch-1.json",
        BatchArgs {
            owner: a,
            feed: "main",
            device: laptop,
            seq: 1,
            prev: None,
            time: "2026-09-25T10:07:00Z",
            snapshot: true,
            ops: vec![
                op_add("devices.json", &a_dev1.bytes, "state"),
                op_add("audience.json", &audience.bytes, "state"),
                op_add("profile.md", &profile.bytes, "profile"),
                op_add(&presence_path, &presence.bytes, "state"),
                op_add(&post_path, &post.bytes, "post"),
                op_add(&media_path, note, "media"),
            ],
        },
    );
    let batch2_ops = vec![
        op_add("devices.json", &a_dev2.bytes, "state"),
        op_add(&format!("authors/{}.json", b.bb()), &b_dev1.bytes, "state"),
        op_add(&comment_path, &comment.bytes, "comment"),
        op_add(&delete_path, &delete.bytes, "delete"),
        op_remove(&post_path),
        op_remove(&media_path),
    ];
    let batch2 = batch(
        "a-main-laptop-batch-2.json",
        BatchArgs {
            owner: a,
            feed: "main",
            device: laptop,
            seq: 2,
            prev: Some(&batch1.bytes),
            time: "2026-09-25T10:21:00Z",
            snapshot: false,
            ops: batch2_ops.clone(),
        },
    );
    let main_head = head(
        "a-main-laptop-head.json",
        a,
        "main",
        laptop,
        2,
        &batch2.bytes,
        Some(1),
        Some(&audience.bytes),
        "2026-09-25T10:21:00Z",
    );
    let chat_feed = format!("chat-{}", b.bb());
    let chat_batch = batch(
        "a-chat-b-laptop-batch-1.json",
        BatchArgs {
            owner: a,
            feed: &chat_feed,
            device: laptop,
            seq: 1,
            prev: None,
            time: "2026-09-25T10:16:00Z",
            snapshot: false,
            ops: vec![op_add(&chat_path, &chat.bytes, "chat")],
        },
    );
    let chat_head = head(
        "a-chat-b-laptop-head.json",
        a,
        &chat_feed,
        laptop,
        1,
        &chat_batch.bytes,
        None,
        None,
        "2026-09-25T10:16:00Z",
    );
    let self_batch = batch(
        "a-self-laptop-batch-1.json",
        BatchArgs {
            owner: a,
            feed: "self",
            device: laptop,
            seq: 1,
            prev: None,
            time: "2026-09-25T10:07:00Z",
            snapshot: false,
            ops: vec![op_add(&event_path, &event.bytes, "event")],
        },
    );

    // Broken copies.
    let mut bad = Vec::new();
    let tampered = String::from_utf8(post.bytes.clone())
        .expect("UTF-8")
        .replace("says hi", "says bye");
    bad.push(invalid(
        "post-tampered-body.md",
        tampered.into_bytes(),
        "signature: the body changed after signing",
        &laptop.bbs(),
        "bitbook/v1/record",
    ));
    let carol = crate::bech32m::encode("bb", &Key::new("C/identity").public());
    let widened = audience_obj
        .with("members", strs(&[&b.bb(), &carol]))
        .with("sig", s(audience.sig.clone()));
    bad.push(invalid(
        "audience-member-added.json",
        jcs::canonical(&widened).into_bytes(),
        "signature: a member was added after signing",
        &laptop.bbs(),
        "bitbook/v1/audience",
    ));
    let wrong_prev = batch(
        "unused",
        BatchArgs {
            owner: a,
            feed: "main",
            device: laptop,
            seq: 2,
            prev: Some(&a_dev1.bytes),
            time: "2026-09-25T10:21:00Z",
            snapshot: false,
            ops: batch2_ops,
        },
    );
    bad.push(invalid(
        "batch-2-wrong-prev.json",
        wrong_prev.bytes,
        "chain: validly signed, but prev is not the hash of a-main-laptop-batch-1.json (SPEC §8.1)",
        &laptop.bbs(),
        "bitbook/v1/batch",
    ));
    let by_device = signed_json(
        "unused",
        "devices.json",
        &devices_doc(a, 3, vec![device_entry(laptop)]),
        "bitbook/v1/devices",
        &laptop.signing,
        &laptop.bbs(),
    );
    bad.push(invalid(
        "devices-signed-by-device-key.json",
        by_device.bytes,
        "signer: devices.json MUST be signed by the identity key (SPEC §3.2); this one is signed by the laptop's signing key",
        &a.bb(),
        "bitbook/v1/devices",
    ));
    let wrong_tag = {
        let payload = format!("---\n{post_front}---\n{post_body}");
        let sig = laptop.signing.sign("bitbook/v1/batch", payload.as_bytes());
        format!("---\n{post_front}sig: {sig}\n---\n{post_body}").into_bytes()
    };
    bad.push(invalid(
        "post-wrong-domain-tag.md",
        wrong_tag,
        "domain separation: signed with tag bitbook/v1/batch instead of bitbook/v1/record (SPEC §2.3)",
        &laptop.bbs(),
        "bitbook/v1/record",
    ));
    let pretty = jcs::pretty(
        &jcs::parse(std::str::from_utf8(&a_dev1.bytes).expect("UTF-8")).expect("valid"),
    );
    bad.push(invalid(
        "devices-not-canonical.json",
        pretty.into_bytes(),
        "storage: the signature is valid, but the file isn't stored in JCS canonical form (SPEC §2.4)",
        &a.bb(),
        "bitbook/v1/devices",
    ));
    let sig_not_last = {
        let text = String::from_utf8(profile.bytes.clone()).expect("UTF-8");
        let sig_line = text
            .lines()
            .find(|l| l.starts_with("sig: "))
            .expect("sig line")
            .to_owned();
        text.replace(&format!("{sig_line}\n"), "")
            .replacen("format: 1\n", &format!("format: 1\n{sig_line}\n"), 1)
            .into_bytes()
    };
    bad.push(invalid(
        "profile-sig-not-last.md",
        sig_not_last,
        "format: the sig line MUST be the last front-matter line (SPEC §2.5)",
        &laptop.bbs(),
        "bitbook/v1/record",
    ));

    let chains = Value::Arr(vec![
        Value::obj(vec![
            ("owner", s(a.bb())),
            ("feed", s("main")),
            ("feed_id", s(main_id.clone())),
            ("signer", s(laptop.bbs())),
            (
                "batches",
                strs(&[
                    "files/a-main-laptop-batch-1.json",
                    "files/a-main-laptop-batch-2.json",
                ]),
            ),
            ("head", s("files/a-main-laptop-head.json")),
        ]),
        Value::obj(vec![
            ("owner", s(a.bb())),
            ("feed", s(chat_feed.clone())),
            ("feed_id", s(hex::encode(feed_id(a, &chat_feed)))),
            ("signer", s(laptop.bbs())),
            ("batches", strs(&["files/a-chat-b-laptop-batch-1.json"])),
            ("head", s("files/a-chat-b-laptop-head.json")),
        ]),
        Value::obj(vec![
            ("owner", s(a.bb())),
            ("feed", s("self")),
            ("feed_id", s(hex::encode(feed_id(a, "self")))),
            ("signer", s(laptop.bbs())),
            ("batches", strs(&["files/a-self-laptop-batch-1.json"])),
            ("head", Value::Null),
        ]),
    ]);

    let valid = vec![
        a_dev1, a_dev2, b_dev1, audience, presence, event, profile, post, note_doc, comment,
        delete, chat, batch1, batch2, main_head, chat_batch, chat_head, self_batch,
    ];
    let index = Value::obj(vec![
        (
            "description",
            s(
                "Signed documents as exact bytes. JSON: payload = JCS without sig, stored bytes = JCS with sig. Markdown: payload = file without the sig line. Signatures are over tag || 0x00 || payload.",
            ),
        ),
        ("warning", s("TEST ONLY. Every key here is public.")),
        ("spec", s("SPEC.md draft 0.4, format 1")),
        (
            "documents",
            Value::Arr(valid.iter().map(|d| d.meta.clone()).collect()),
        ),
        ("chains", chains),
        (
            "invalid",
            Value::Arr(bad.iter().map(|d| d.meta.clone()).collect()),
        ),
    ]);
    let mut all = valid;
    all.extend(bad);
    (all, index)
}
