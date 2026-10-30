// SPDX-License-Identifier: GPL-3.0-or-later
//! Signed documents (SPEC §2.4–§2.5, §3.2, §6–§10.3) as exact bytes under `files/`, plus
//! `documents.json`, which indexes them with their payloads, signatures and hashes. Also broken
//! copies under `files/invalid/` that verifiers MUST reject.

use crate::jcs::{self, Value, int, s, strs};
use crate::model::{Device, Key, User, b64, feed_id, hash_str, seed_n, topic_key};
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
    let id = ulid::encode(ulid::unix_ms(ts), seed_n(label));
    assert!(ulid::is_canonical(&id));
    id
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

/// The payload a device signs to claim an identity (SPEC §3.2): identity || endpoint || signing || kem.
pub fn claim_payload(owner: &User, d: &Device) -> Vec<u8> {
    [
        owner.identity.public(),
        d.endpoint.public(),
        d.signing.public(),
        d.kem_public(),
    ]
    .concat()
}

fn device_entry(owner: &User, d: &Device) -> Value {
    let payload = claim_payload(owner, d);
    Value::obj(vec![
        ("name", s(d.name)),
        ("endpoint", s(d.bbe())),
        ("signing", s(d.bbs())),
        ("kem", s(d.bbk())),
        ("role", s(d.role)),
        ("added", s(d.added)),
        (
            "claim",
            Value::obj(vec![
                (
                    "signing",
                    s(d.signing.sign("bitbook/v1/device-claim", &payload)),
                ),
                (
                    "endpoint",
                    s(d.endpoint.sign("bitbook/v1/device-claim", &payload)),
                ),
            ]),
        ),
    ])
}

fn devices_doc(u: &User, seq: i64, entries: Vec<Value>) -> Value {
    Value::obj(vec![
        ("format", int(1)),
        ("type", s("devices")),
        ("identity", s(u.bb())),
        ("seq", int(seq)),
        // The first device is the primary (SPEC §3.2.1); nobody was primary before it.
        ("primary", s(u.devices[0].bbe())),
        ("former_primaries", Value::Arr(vec![])),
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
    snapshot: Option<Value>,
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
        ("snapshot", b.snapshot.unwrap_or(Value::Null)),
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

/// An `audience.json` (SPEC §7.3) with the feed's first `topic_key`.
#[allow(clippy::too_many_arguments)] // one argument per audience.json field
fn audience_doc(
    owner: &User,
    feed: &str,
    members: &[&str],
    mesh: bool,
    epoch: i64,
    signer: &Device,
    time: &str,
) -> Value {
    let mut sorted = members.to_vec();
    sorted.sort_unstable();
    Value::obj(vec![
        ("format", int(1)),
        ("type", s("audience")),
        ("feed", s(feed)),
        ("owner", s(owner.bb())),
        ("seq", int(1)),
        ("time", s(time)),
        ("members", strs(&sorted)),
        ("mesh", Value::Bool(mesh)),
        ("epoch", int(epoch)),
        ("topic_key", s(b64(&topic_key(owner, feed)))),
        ("signer", s(signer.bbs())),
    ])
}

fn invalid(name: &str, bytes: Vec<u8>, rule: &str, verify_with: &str, tag: &str) -> Doc {
    // These rules are checked after a signature that verifies; the others fail at parsing or verification.
    let signed_ok = [
        "chain:",
        "binding:",
        "feed:",
        "semantic:",
        "entries:",
        "primary:",
    ]
    .iter()
    .any(|p| rule.starts_with(p));
    let meta = Value::obj(vec![
        ("file", s(format!("files/invalid/{name}"))),
        ("tag", s(tag)),
        ("verify_with", s(verify_with)),
        ("signature_valid", Value::Bool(signed_ok)),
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
    let event_id = ulid_at("2026-09-25T10:06:00Z", "A/self/event-1");
    let bob_id = b.bb();
    let bob = [bob_id.as_str()];

    // State documents.
    let a_dev1 = signed_json(
        "a-devices-1.json",
        "devices.json",
        &devices_doc(a, 1, vec![device_entry(a, laptop)]),
        "bitbook/v1/devices",
        &a.identity,
        &a.bb(),
    );
    let revoked = device_entry(a, phone).with(
        "revoked",
        Value::obj(vec![
            ("at", s("2026-09-20T00:00:00Z")),
            ("last_seq", Value::obj(vec![(main_id.as_str(), int(3))])),
        ]),
    );
    let a_dev2 = signed_json(
        "a-devices-2.json",
        "devices.json",
        &devices_doc(
            a,
            2,
            vec![device_entry(a, laptop), device_entry(a, pi), revoked],
        ),
        "bitbook/v1/devices",
        &a.identity,
        &a.bb(),
    );
    let b_dev1 = signed_json(
        "b-devices-1.json",
        "devices.json",
        &devices_doc(b, 1, vec![device_entry(b, b_laptop)]),
        "bitbook/v1/devices",
        &b.identity,
        &b.bb(),
    );
    let audience_obj = audience_doc(a, "main", &bob, true, 1, laptop, "2026-09-25T10:07:00Z");
    let audience = signed_json(
        "a-audience-main-1.json",
        "audience.json",
        &audience_obj,
        "bitbook/v1/audience",
        &laptop.signing,
        &laptop.bbs(),
    );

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

    // E11: the user's mesh choice for an audience (`main` here: no mesh serving).
    let mesh_event_id = ulid_at("2026-09-25T10:08:00Z", "A/self/event-2");
    let mesh_event = signed_json(
        "a-self-event-2.json",
        &format!("events/2026/09/{mesh_event_id}.json"),
        &Value::obj(vec![
            ("format", int(1)),
            ("type", s("self-event")),
            ("id", s(mesh_event_id.clone())),
            ("signer", s(laptop.bbs())),
            ("time", s("2026-09-25T10:08:00Z")),
            ("event", s("audience.mesh")),
            (
                "data",
                Value::obj(vec![("name", s("main")), ("mesh", Value::Bool(false))]),
            ),
        ]),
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

    // E10: the device's Mainline DHT node, shared with friends only like `addrs` (SPEC §10.1, §10.3).
    let presence_dht = signed_json(
        "a-presence-laptop-2.json",
        &presence_path,
        &presence_obj
            .with("seq", int(2))
            .with("time", s("2026-09-25T10:40:00Z"))
            .with("dht", strs(&["203.0.113.7:41700", "[2001:db8::7]:41700"])),
        "bitbook/v1/presence",
        &laptop.signing,
        &laptop.bbs(),
    );

    let self_audience = signed_json(
        "a-audience-self-1.json",
        "audience.json",
        &audience_doc(a, "self", &[], false, 0, laptop, "2026-09-25T10:00:00Z"),
        "bitbook/v1/audience",
        &laptop.signing,
        &laptop.bbs(),
    );
    let progress_path = format!("progress/{}.json", laptop.bbe());
    let progress = signed_json(
        "a-progress-laptop-1.json",
        &progress_path,
        &Value::obj(vec![
            ("format", int(1)),
            ("type", s("self-progress")),
            ("endpoint", s(laptop.bbe())),
            ("seq", int(1)),
            ("time", s("2026-09-25T10:07:00Z")),
            ("held", Value::obj(vec![(laptop.bbs().as_str(), int(1))])),
            ("signer", s(laptop.bbs())),
        ]),
        "bitbook/v1/self",
        &laptop.signing,
        &laptop.bbs(),
    );
    let signed_event =
        jcs::parse(std::str::from_utf8(&event.bytes).expect("UTF-8")).expect("valid");
    let state = signed_json(
        "a-self-state-1.json",
        "state.json",
        &Value::obj(vec![
            ("format", int(1)),
            ("type", s("self-state")),
            ("seq", int(1)),
            ("held", Value::obj(vec![(laptop.bbs().as_str(), int(1))])),
            (
                "events",
                Value::Arr(vec![Value::obj(vec![
                    (
                        "origin",
                        Value::obj(vec![("signer", s(laptop.bbs())), ("seq", int(1))]),
                    ),
                    ("event", signed_event),
                ])]),
            ),
            ("signer", s(laptop.bbs())),
        ]),
        "bitbook/v1/self",
        &laptop.signing,
        &laptop.bbs(),
    );
    let chat_feed = format!("chat-{}", b.bb());
    let chat_audience = signed_json(
        "a-audience-chat-b-1.json",
        "audience.json",
        &audience_doc(
            a,
            &chat_feed,
            &bob,
            false,
            0,
            laptop,
            "2026-09-25T10:07:00Z",
        ),
        "bitbook/v1/audience",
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
    // Bob wrote the comment in his outbox to Alice (chain seq 1); Alice's copy records that origin (SPEC §6.4).
    let comment_origin = Value::obj(vec![
        (
            "feed",
            s(hex::encode(feed_id(b, &format!("chat-{}", a.bb())))),
        ),
        ("signer", s(b_laptop.bbs())),
        ("seq", int(1)),
    ]);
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
            snapshot: None,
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
        op_add(&comment_path, &comment.bytes, "comment").with("origin", comment_origin.clone()),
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
            snapshot: None,
            ops: batch2_ops.clone(),
        },
    );
    // Snapshot: the complete file set after batch 2, sorted by path. The post and its media are tombstoned.
    // Each entry keeps `origin`, the chain and batch that first added it (SPEC §8.1, §3.2).
    let origin = |seq: i64| Value::obj(vec![("signer", s(laptop.bbs())), ("seq", int(seq))]);
    let (t1, t2) = (origin(1), origin(2));
    let mut current: Vec<Value> = [
        (
            op_add("audience.json", &audience.bytes, "state"),
            t1.clone(),
        ),
        (
            op_add(&format!("authors/{}.json", b.bb()), &b_dev1.bytes, "state"),
            t2.clone(),
        ),
        (
            op_add(&comment_path, &comment.bytes, "comment"),
            comment_origin.clone(),
        ),
        (op_add(&delete_path, &delete.bytes, "delete"), t2.clone()),
        (op_add("devices.json", &a_dev2.bytes, "state"), t2.clone()),
        (op_add(&presence_path, &presence.bytes, "state"), t1.clone()),
        (op_add("profile.md", &profile.bytes, "profile"), t1.clone()),
    ]
    .into_iter()
    .map(|(op, from)| op.with("origin", from))
    .collect();
    let path_of = |v: &Value| match v {
        Value::Obj(m) => match &m[1].1 {
            Value::Str(p) => p.clone(),
            _ => unreachable!(),
        },
        _ => unreachable!(),
    };
    current.sort_by_key(|v| path_of(v).into_bytes());
    let count = current.len();
    let mut removed = vec![post_path.clone(), media_path.clone()];
    removed.sort();
    let manifest_bytes = jcs::canonical(&Value::obj(vec![
        ("files", Value::Arr(current)),
        ("removed", Value::Arr(removed.into_iter().map(s).collect())),
    ]))
    .into_bytes();
    let manifest = Doc {
        name: "a-main-laptop-snapshot-3.json".into(),
        meta: Value::obj(vec![
            ("file", s("files/a-main-laptop-snapshot-3.json")),
            ("format", s("snapshot-manifest")),
            (
                "feed_path",
                s(format!(".manifest/{}/snapshots/3.json", laptop.bbs())),
            ),
            (
                "size",
                int(i64::try_from(manifest_bytes.len()).expect("fits")),
            ),
            ("blake3", s(hash_str(&manifest_bytes))),
        ]),
        bytes: manifest_bytes,
        sig: String::new(),
    };
    let batch3 = batch(
        "a-main-laptop-batch-3.json",
        BatchArgs {
            owner: a,
            feed: "main",
            device: laptop,
            seq: 3,
            prev: Some(&batch2.bytes),
            time: "2026-09-25T10:40:00Z",
            snapshot: Some(Value::obj(vec![
                ("manifest", s(hash_str(&manifest.bytes))),
                (
                    "size",
                    int(i64::try_from(manifest.bytes.len()).expect("fits")),
                ),
                ("count", int(i64::try_from(count).expect("fits"))),
            ])),
            ops: vec![],
        },
    );
    let main_head = head(
        "a-main-laptop-head.json",
        a,
        "main",
        laptop,
        3,
        &batch3.bytes,
        Some(3),
        Some(&audience.bytes),
        "2026-09-25T10:40:00Z",
    );
    let chat_batch = batch(
        "a-chat-b-laptop-batch-1.json",
        BatchArgs {
            owner: a,
            feed: &chat_feed,
            device: laptop,
            seq: 1,
            prev: None,
            time: "2026-09-25T10:16:00Z",
            snapshot: None,
            ops: vec![
                op_add("audience.json", &chat_audience.bytes, "state"),
                op_add(&chat_path, &chat.bytes, "chat"),
            ],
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
        Some(&chat_audience.bytes),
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
            snapshot: None,
            ops: vec![
                op_add("audience.json", &self_audience.bytes, "state"),
                op_add(&event_path, &event.bytes, "event"),
                op_add(&progress_path, &progress.bytes, "state"),
                op_add("state.json", &state.bytes, "state"),
            ],
        },
    );
    let self_head = head(
        "a-self-laptop-head.json",
        a,
        "self",
        laptop,
        1,
        &self_batch.bytes,
        None,
        Some(&self_audience.bytes),
        "2026-09-25T10:07:00Z",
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
            snapshot: None,
            ops: batch2_ops.clone(),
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
        &devices_doc(a, 3, vec![device_entry(a, laptop)]),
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
        "storage: not stored in JCS canonical form (SPEC §2.4). The signature over the canonical payload would verify, but receivers MUST reject the file before that",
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
    let by_pi = presence_obj.with("signer", s(pi.bbs()));
    bad.push(invalid(
        "presence-signed-by-other-device.json",
        signed_json("unused", &presence_path, &by_pi, "bitbook/v1/presence", &pi.signing, &pi.bbs()).bytes,
        "binding: signed by the Pi node's key for the laptop's endpoint; signer and endpoint MUST be the same devices.json entry (SPEC §10.3)",
        &pi.bbs(),
        "bitbook/v1/presence",
    ));
    let other_feed = batch(
        "unused",
        BatchArgs {
            owner: a,
            feed: "aud-close",
            device: laptop,
            seq: 1,
            prev: None,
            time: "2026-09-25T10:07:00Z",
            snapshot: None,
            ops: vec![op_add(&post_path, &post.bytes, "post")],
        },
    );
    bad.push(invalid(
        "batch-from-other-feed.json",
        other_feed.bytes,
        "feed: a valid aud-close batch relayed as part of main; its feed MUST equal the feed being synced (SPEC §8.4)",
        &laptop.bbs(),
        "bitbook/v1/batch",
    ));
    let dup_front = post_front.replacen(
        &format!("author: {}\n", a.bb()),
        &format!("author: {}\nauthor: {}\n", a.bb(), b.bb()),
        1,
    );
    let dup = record(
        "unused",
        &post_path,
        &dup_front,
        post_body,
        &laptop.signing,
        &laptop.bbs(),
    );
    bad.push(invalid(
        "post-duplicate-key.md",
        dup.bytes,
        "format: duplicate front-matter key author (SPEC §2.5)",
        &laptop.bbs(),
        "bitbook/v1/record",
    ));
    let mut bad_sig = audience.sig.clone().into_bytes();
    let last = bad_sig.len() - 1;
    let alphabet = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
    let idx = alphabet
        .iter()
        .position(|c| *c == bad_sig[last])
        .expect("base64url");
    bad_sig[last] = alphabet[idx ^ 1]; // flips a padding bit only: lenient decoders get the same 64 bytes
    let re_encoded = audience_obj.with("sig", s(String::from_utf8(bad_sig).expect("ASCII")));
    bad.push(invalid(
        "audience-noncanonical-base64url.json",
        jcs::canonical(&re_encoded).into_bytes(),
        "encoding: the signature's base64url has non-zero padding bits, so it isn't the one valid encoding (SPEC §2.2)",
        &laptop.bbs(),
        "bitbook/v1/audience",
    ));
    // S + L: the same signature with a non-canonical scalar. Lenient verifiers may accept it (SPEC §2.1).
    let sig_raw = base64::Engine::decode(
        &base64::engine::general_purpose::URL_SAFE_NO_PAD,
        &audience.sig["ed25519:".len()..],
    )
    .expect("valid base64url");
    let mut malleable = sig_raw.clone();
    let order_l = hex::decode("edd3f55c1a631258d69cf7a2def9de1400000000000000000000000000000010")
        .expect("hex");
    let mut carry = 0u16;
    for i in 0..32 {
        let sum = u16::from(malleable[32 + i]) + u16::from(order_l[i]) + carry;
        malleable[32 + i] = u8::try_from(sum & 0xff).expect("byte");
        carry = sum >> 8;
    }
    assert_eq!(carry, 0, "S + L fits in 32 bytes");
    let s_plus_l = audience_obj.with("sig", s(format!("ed25519:{}", b64(&malleable))));
    bad.push(invalid(
        "audience-sig-s-not-canonical.json",
        jcs::canonical(&s_plus_l).into_bytes(),
        "strict: the signature's S is replaced by S + L (non-canonical); strict verification MUST reject it (SPEC §2.1)",
        &laptop.bbs(),
        "bitbook/v1/audience",
    ));
    // A small-order "identity key" (the neutral point) with R = neutral and S = 0 "verifies" any message
    // under lenient, cofactored checks. Strict verification MUST reject the key.
    let mut neutral = [0u8; 32];
    neutral[0] = 1;
    let fake_id = crate::bech32m::encode("bb", &neutral);
    let fake_devices = Value::obj(vec![
        ("format", int(1)),
        ("type", s("devices")),
        ("identity", s(fake_id.clone())),
        ("seq", int(1)),
        ("devices", Value::Arr(vec![device_entry(a, laptop)])),
        (
            "sig",
            s(format!(
                "ed25519:{}",
                b64(&[neutral.as_slice(), &[0u8; 32]].concat())
            )),
        ),
    ]);
    bad.push(invalid(
        "devices-small-order-identity.json",
        jcs::canonical(&fake_devices).into_bytes(),
        "strict: the identity key is a small-order point, and the signature (R = neutral point, S = 0) is accepted by lenient verifiers for any message; strict verification MUST reject it (SPEC §2.1)",
        &fake_id,
        "bitbook/v1/devices",
    ));
    // The laptop's endpoint with the Pi's signing key, validly claimed by both keys, so only the
    // "entries keep their first keys" rule (SPEC §3.2) rejects it.
    let rekeyed = {
        let payload = [
            a.identity.public(),
            laptop.endpoint.public(),
            pi.signing.public(),
            laptop.kem_public(),
        ]
        .concat();
        device_entry(a, laptop).with("signing", s(pi.bbs())).with(
            "claim",
            Value::obj(vec![
                (
                    "signing",
                    s(pi.signing.sign("bitbook/v1/device-claim", &payload)),
                ),
                (
                    "endpoint",
                    s(laptop.endpoint.sign("bitbook/v1/device-claim", &payload)),
                ),
            ]),
        )
    };
    let conflicting = signed_json(
        "unused",
        "devices.json",
        &devices_doc(
            a,
            3,
            vec![rekeyed, device_entry(a, pi), device_entry(a, phone)],
        ),
        "bitbook/v1/devices",
        &a.identity,
        &a.bb(),
    );
    bad.push(invalid(
        "devices-endpoint-rekeyed.json",
        conflicting.bytes,
        "entries: validly signed, but gives the laptop's known endpoint a different signing key; entries keep their first keys (SPEC §3.2)",
        &a.bb(),
        "bitbook/v1/devices",
    ));
    let by_node = audience_obj.with("signer", s(pi.bbs()));
    bad.push(invalid(
        "audience-signed-by-non-primary.json",
        signed_json("unused", "audience.json", &by_node, "bitbook/v1/audience", &pi.signing, &pi.bbs()).bytes,
        "primary: validly signed by the Pi node, but only the primary (the laptop) may sign shared state (SPEC §3.2.1)",
        &pi.bbs(),
        "bitbook/v1/audience",
    ));
    let copied = signed_json(
        "unused",
        "devices.json",
        &devices_doc(b, 2, vec![device_entry(b, b_laptop), device_entry(a, pi)]),
        "bitbook/v1/devices",
        &b.identity,
        &b.bb(),
    );
    bad.push(invalid(
        "devices-copied-foreign-device.json",
        copied.bytes,
        "claim: Bob's device list copies Alice's Pi node (keys and claim); the claim is for Alice's identity, so it doesn't verify for Bob (SPEC §3.2)",
        &b.bb(),
        "bitbook/v1/devices",
    ));
    let wrong_aud = record(
        "unused",
        &post_path,
        &post_front.replacen("audience: main\n", "audience: aud-close\n", 1),
        post_body,
        &laptop.signing,
        &laptop.bbs(),
    );
    bad.push(invalid(
        "post-audience-mismatch.md",
        wrong_aud.bytes,
        "semantic: audience is aud-close, but the post is carried in main (SPEC §6.7)",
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
                    "files/a-main-laptop-batch-3.json",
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
            ("head", s("files/a-self-laptop-head.json")),
        ]),
    ]);

    let valid = vec![
        a_dev1,
        a_dev2,
        b_dev1,
        audience,
        self_audience,
        chat_audience,
        presence,
        presence_dht,
        event,
        mesh_event,
        progress,
        state,
        profile,
        post,
        note_doc,
        comment,
        delete,
        chat,
        batch1,
        batch2,
        manifest,
        batch3,
        main_head,
        chat_batch,
        chat_head,
        self_batch,
        self_head,
    ];
    let index = Value::obj(vec![
        (
            "description",
            s(
                "Signed documents as exact bytes. JSON: payload = JCS without sig, stored bytes = JCS with sig. Markdown: payload = file without the sig line. Signatures are over tag || 0x00 || payload.",
            ),
        ),
        ("warning", s("TEST ONLY. Every key here is public.")),
        ("spec", s("SPEC.md 1.0-rc1, format 1")),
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
