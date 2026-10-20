// SPDX-License-Identifier: GPL-3.0-or-later
//! The real binary, launched as the daemon launches it (`sidecar.proto`, LAUNCH): the bootstrap on stdin,
//! the API on the socket, and an exit as soon as stdin closes, because that means the daemon is gone.
#![cfg(unix)]

use std::io::Write;
use std::os::unix::fs::PermissionsExt;
use std::path::PathBuf;
use std::process::{Command, Stdio};
use std::time::{Duration, Instant};

use bitbook_net::api::v1::Bootstrap;
use prost::Message;

/// Kills the sidecar if a test fails before it exits, so no broken sidecar is ever left running.
struct Reaper(std::process::Child);

impl Drop for Reaper {
    fn drop(&mut self) {
        if matches!(self.0.try_wait(), Ok(None)) {
            let _ = self.0.kill();
            let _ = self.0.wait();
        }
    }
}

fn scratch(name: &str) -> PathBuf {
    let dir =
        PathBuf::from(env!("CARGO_TARGET_TMPDIR")).join(format!("process-{name}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(dir.join("run")).expect("scratch");
    std::fs::set_permissions(dir.join("run"), std::fs::Permissions::from_mode(0o700)).expect("0700");
    dir
}

fn bootstrap(dir: &std::path::Path) -> Vec<u8> {
    let body = Bootstrap {
        session_token: vec![3; 32],
        endpoint_secret_key: vec![4; 32],
        store_dir: dir.join("blobs").to_string_lossy().into_owned(),
        staging_dir: dir.join("staging").to_string_lossy().into_owned(),
        folder_root: dir.join("BitBook").to_string_lossy().into_owned(),
    }
    .encode_to_vec();
    let mut framed = u32::try_from(body.len()).expect("small").to_be_bytes().to_vec();
    framed.extend_from_slice(&body);
    framed
}

#[test]
fn the_sidecar_serves_until_its_stdin_closes() {
    let dir = scratch("eof");
    let socket = dir.join("run/net.sock");
    let mut child = Command::new(env!("CARGO_BIN_EXE_bitbook-net"))
        .args(["serve", "--socket"])
        .arg(&socket)
        .stdin(Stdio::piped())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn()
        .expect("spawn the sidecar");
    let mut stdin = child.stdin.take().expect("stdin");
    let mut child = Reaper(child);
    stdin.write_all(&bootstrap(&dir)).expect("write the bootstrap");
    stdin.flush().expect("flush");

    let started = Instant::now();
    while !socket.exists() && started.elapsed() < Duration::from_secs(10) {
        std::thread::sleep(Duration::from_millis(20));
    }
    assert!(socket.exists(), "the sidecar listens after reading its bootstrap");
    assert!(
        child.0.try_wait().expect("status").is_none(),
        "it keeps running while stdin is open"
    );

    drop(stdin);
    let closed = Instant::now();
    let status = loop {
        if let Some(status) = child.0.try_wait().expect("status") {
            break status;
        }
        assert!(
            closed.elapsed() < Duration::from_secs(10),
            "the sidecar must exit when the daemon is gone"
        );
        std::thread::sleep(Duration::from_millis(20));
    };
    assert!(status.success());
    assert!(!socket.exists(), "the socket is removed");
}

#[test]
fn a_bad_bootstrap_or_an_unsafe_socket_directory_is_refused() {
    let dir = scratch("bad");
    let run = |socket: PathBuf, input: &[u8]| {
        let mut child = Command::new(env!("CARGO_BIN_EXE_bitbook-net"))
            .args(["serve", "--socket"])
            .arg(socket)
            .stdin(Stdio::piped())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .spawn()
            .expect("spawn");
        let mut stdin = child.stdin.take().expect("stdin");
        stdin.write_all(input).expect("write");
        drop(stdin);
        let mut child = Reaper(child);
        let started = Instant::now();
        loop {
            if let Some(status) = child.0.try_wait().expect("status") {
                break status;
            }
            assert!(
                started.elapsed() < Duration::from_secs(10),
                "a refused start must exit"
            );
            std::thread::sleep(Duration::from_millis(20));
        }
    };
    assert!(
        !run(dir.join("run/net.sock"), &[0, 0, 0, 2, 0xff, 0xff]).success(),
        "malformed bootstrap"
    );

    std::fs::create_dir_all(dir.join("open")).expect("dir");
    std::fs::set_permissions(dir.join("open"), std::fs::Permissions::from_mode(0o755)).expect("0755");
    assert!(
        !run(dir.join("open/net.sock"), &bootstrap(&dir)).success(),
        "a socket directory others can read"
    );
    assert!(!dir.join("open/net.sock").exists());

    let plain = dir.join("run/not-a-socket");
    std::fs::write(&plain, b"keep me").expect("file");
    assert!(
        !run(plain.clone(), &bootstrap(&dir)).success(),
        "an existing file isn't replaced"
    );
    assert_eq!(std::fs::read(&plain).expect("still there"), b"keep me");
}
