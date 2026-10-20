// SPDX-License-Identifier: GPL-3.0-or-later
//! `bitbook/1` message framing (SPEC §9.1): a 4-byte big-endian length, then the JSON message, at most
//! 1 MiB. The sidecar frames and limits; the message bytes are opaque to it.

use std::io;

use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt};

/// The largest `bitbook/1` message (SPEC §9.1, §16).
pub const MAX_MESSAGE_BYTES: usize = 1024 * 1024;

/// Reads one framed message. A length over [`MAX_MESSAGE_BYTES`] fails before anything else is read.
///
/// # Errors
///
/// `InvalidData` for an oversized frame, and any I/O error (including a stream that ends early).
pub async fn read_frame<R: AsyncRead + Unpin>(reader: &mut R) -> io::Result<Vec<u8>> {
    let length = usize::try_from(reader.read_u32().await?).unwrap_or(usize::MAX);
    if length > MAX_MESSAGE_BYTES {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "bitbook/1 message larger than 1 MiB",
        ));
    }
    let mut message = vec![0u8; length];
    reader.read_exact(&mut message).await?;
    Ok(message)
}

/// Writes one framed message.
///
/// # Errors
///
/// `InvalidInput` for a message over [`MAX_MESSAGE_BYTES`], and any I/O error.
pub async fn write_frame<W: AsyncWrite + Unpin>(writer: &mut W, message: &[u8]) -> io::Result<()> {
    if message.len() > MAX_MESSAGE_BYTES {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "bitbook/1 message larger than 1 MiB",
        ));
    }
    let length = u32::try_from(message.len()).map_err(|_| io::ErrorKind::InvalidInput)?;
    writer.write_u32(length).await?;
    writer.write_all(message).await?;
    writer.flush().await
}

#[cfg(test)]
mod tests {
    use super::{MAX_MESSAGE_BYTES, read_frame, write_frame};

    #[tokio::test]
    async fn frames_round_trip_with_a_big_endian_length() {
        let mut buffer = Vec::new();
        write_frame(&mut buffer, br#"{"type":"OK"}"#)
            .await
            .expect("write");
        assert_eq!(&buffer[..4], &[0, 0, 0, 13]);
        let message = read_frame(&mut buffer.as_slice()).await.expect("read");
        assert_eq!(message, br#"{"type":"OK"}"#);
    }

    #[tokio::test]
    async fn oversized_frames_are_refused_both_ways() {
        let too_big = vec![b' '; MAX_MESSAGE_BYTES + 1];
        assert!(write_frame(&mut Vec::new(), &too_big).await.is_err());

        let header = u32::try_from(MAX_MESSAGE_BYTES + 1).expect("fits").to_be_bytes();
        let error = read_frame(&mut header.as_slice()).await.expect_err("too large");
        assert_eq!(error.kind(), std::io::ErrorKind::InvalidData);

        let exact = vec![b' '; MAX_MESSAGE_BYTES];
        let mut buffer = Vec::new();
        write_frame(&mut buffer, &exact).await.expect("1 MiB is allowed");
        assert_eq!(
            read_frame(&mut buffer.as_slice()).await.expect("read").len(),
            MAX_MESSAGE_BYTES
        );
    }

    #[tokio::test]
    async fn a_truncated_frame_is_an_error() {
        let mut buffer = Vec::new();
        write_frame(&mut buffer, b"0123456789").await.expect("write");
        buffer.truncate(8);
        assert!(read_frame(&mut buffer.as_slice()).await.is_err());
    }
}
