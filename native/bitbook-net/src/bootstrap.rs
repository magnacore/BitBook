// SPDX-License-Identifier: GPL-3.0-or-later
//! The launch handshake (`sidecar.proto`, LAUNCH AND AUTHENTICATION): the daemon writes one length-prefixed
//! `Bootstrap` message to the sidecar's stdin. It carries the session token every RPC must present, the
//! device's endpoint key (which therefore never crosses the socket), and the directories the sidecar uses.

use std::path::{Path, PathBuf};

use iroh::SecretKey;
use prost::Message;
use tokio::io::{AsyncRead, AsyncReadExt};

use crate::api::v1::Bootstrap;

/// The largest bootstrap message accepted.
pub const MAX_BOOTSTRAP_BYTES: usize = 64 * 1024;

/// What the sidecar learns at launch.
pub struct Launch {
    /// The session token (32 bytes).
    pub token: [u8; 32],
    /// The device's endpoint secret key.
    pub secret_key: SecretKey,
    /// The blob store directory.
    pub store_dir: PathBuf,
    /// Where hash sequences are reassembled.
    pub staging_dir: PathBuf,
    /// The BitBook folder: raw downloads may be placed inside it, nowhere else.
    pub folder_root: PathBuf,
}

impl std::fmt::Debug for Launch {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        // Never print the token or the key.
        f.debug_struct("Launch")
            .field("endpoint_id", &self.secret_key.public())
            .field("store_dir", &self.store_dir)
            .field("staging_dir", &self.staging_dir)
            .field("folder_root", &self.folder_root)
            .finish_non_exhaustive()
    }
}

/// Reads and checks the bootstrap message.
///
/// # Errors
///
/// A message that is missing, too large, malformed, or has wrong-sized keys or relative directories.
pub async fn read<R: AsyncRead + Unpin>(reader: &mut R) -> Result<Launch, String> {
    let length = usize::try_from(
        reader
            .read_u32()
            .await
            .map_err(|e| format!("no bootstrap on stdin: {e}"))?,
    )
    .unwrap_or(usize::MAX);
    if length > MAX_BOOTSTRAP_BYTES {
        return Err("the bootstrap message is larger than 64 KiB".to_owned());
    }
    let mut bytes = vec![0u8; length];
    reader
        .read_exact(&mut bytes)
        .await
        .map_err(|e| format!("truncated bootstrap: {e}"))?;
    let result = parse(&bytes);
    bytes.fill(0);
    result
}

/// Parses and checks bootstrap bytes.
///
/// # Errors
///
/// As [`read`].
pub fn parse(bytes: &[u8]) -> Result<Launch, String> {
    let mut message = Bootstrap::decode(bytes).map_err(|e| format!("malformed bootstrap: {e}"))?;
    let token: [u8; 32] = message
        .session_token
        .as_slice()
        .try_into()
        .map_err(|_| "the session token must be 32 bytes")?;
    let key: [u8; 32] = message
        .endpoint_secret_key
        .as_slice()
        .try_into()
        .map_err(|_| "the endpoint key must be 32 bytes")?;
    message.endpoint_secret_key.fill(0);
    let launch = Launch {
        token,
        secret_key: SecretKey::from_bytes(&key),
        store_dir: absolute(&message.store_dir, "store_dir")?,
        staging_dir: absolute(&message.staging_dir, "staging_dir")?,
        folder_root: absolute(&message.folder_root, "folder_root")?,
    };
    if token == [0; 32] {
        return Err("the session token must be random".to_owned());
    }
    Ok(launch)
}

fn absolute(path: &str, name: &str) -> Result<PathBuf, String> {
    let path = Path::new(path);
    if path.is_absolute() {
        Ok(path.to_path_buf())
    } else {
        Err(format!("{name} must be an absolute path"))
    }
}

#[cfg(test)]
mod tests {
    use prost::Message;

    use super::{parse, read};
    use crate::api::v1::Bootstrap;

    /// An absolute path on this platform: `/run/bitbook/…` on Unix, `C:\run\bitbook\…` on Windows.
    fn absolute(path: &str) -> String {
        if cfg!(windows) {
            format!("C:{}", path.replace('/', "\\"))
        } else {
            path.to_owned()
        }
    }

    fn valid() -> Bootstrap {
        Bootstrap {
            session_token: vec![7; 32],
            endpoint_secret_key: vec![9; 32],
            store_dir: absolute("/run/bitbook/blobs"),
            staging_dir: absolute("/run/bitbook/staging"),
            folder_root: absolute("/home/a/BitBook"),
        }
    }

    #[tokio::test]
    async fn a_length_prefixed_bootstrap_is_read() {
        let body = valid().encode_to_vec();
        let mut framed = u32::try_from(body.len()).expect("small").to_be_bytes().to_vec();
        framed.extend_from_slice(&body);
        let launch = read(&mut framed.as_slice()).await.expect("valid");
        assert_eq!(launch.token, [7; 32]);
        assert!(
            !format!("{launch:?}").contains("[7, 7"),
            "Debug never shows the token"
        );
    }

    #[test]
    fn bad_bootstraps_are_refused() {
        let cases: [fn(&mut Bootstrap); 4] = [
            |b| b.session_token = vec![1; 31],
            |b| b.session_token = vec![0; 32],
            |b| b.endpoint_secret_key = vec![],
            |b| b.staging_dir = "relative/staging".into(),
        ];
        for mutate in cases {
            let mut bootstrap = valid();
            mutate(&mut bootstrap);
            assert!(parse(&bootstrap.encode_to_vec()).is_err());
        }
        assert!(parse(&[0xff, 0xff]).is_err());
    }

    #[tokio::test]
    async fn an_oversized_or_missing_bootstrap_is_refused() {
        assert!(read(&mut [0u8, 1, 0, 1].as_slice()).await.is_err());
        assert!(read(&mut [].as_slice()).await.is_err());
    }
}
