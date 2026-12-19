// SPDX-License-Identifier: GPL-3.0-or-later
//! Serves the sidecar API on the daemon's local endpoint (SPEC §11.5): on Unix a domain socket, whose directory must be
//! private to the user (mode 0700) and which is made 0600; on Windows a named pipe (TODO 2.2b), local clients only,
//! that this process must be the first to create. Either way, every call needs the session token from stdin.

use std::future::Future;
#[cfg(unix)]
use std::path::Path;
use std::sync::Arc;

use tokio::sync::Notify;
use tonic::Request;
use tonic::transport::Server;

use crate::api::v1::sidecar_server::SidecarServer;
use crate::bootstrap::Launch;
use crate::service::{SidecarService, check_token};

/// The largest gRPC message accepted or sent: a 1 MiB `bitbook/1` message or 4 MiB of `FetchBytes`, plus
/// framing.
pub const MAX_GRPC_MESSAGE_BYTES: usize = 5 * 1024 * 1024;

/// How long in-flight calls may finish after a shutdown starts.
pub const SHUTDOWN_GRACE: std::time::Duration = std::time::Duration::from_secs(2);

/// Serves until `stop` completes or the daemon calls `Shutdown`, then stops the node.
///
/// # Errors
///
/// When the socket path is unsafe or can't be bound, or the server fails.
#[cfg(unix)]
pub async fn serve_unix(
    socket: &Path,
    launch: Launch,
    stop: impl Future<Output = ()> + Send,
) -> Result<(), Box<dyn std::error::Error + Send + Sync>> {
    use std::os::unix::fs::{FileTypeExt, MetadataExt, PermissionsExt};

    let directory = socket.parent().ok_or("the socket needs a directory")?;
    let metadata = std::fs::metadata(directory)?;
    // std has no geteuid, so compare with the owner of a probe file this process creates.
    let probe = tempfile_owner(directory)?;
    if metadata.mode() & 0o077 != 0 || metadata.uid() != probe {
        return Err("the socket directory must belong to this user with mode 0700 (SPEC §11.5)".into());
    }
    match std::fs::symlink_metadata(socket) {
        // Only a stale socket is removed: never any other file.
        Ok(existing) if existing.file_type().is_socket() => std::fs::remove_file(socket)?,
        Ok(_) => return Err("the socket path exists and isn't a socket".into()),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
        Err(e) => return Err(e.into()),
    }
    let listener = tokio::net::UnixListener::bind(socket)?;
    std::fs::set_permissions(socket, std::fs::Permissions::from_mode(0o600))?;

    let incoming = tokio_stream::wrappers::UnixListenerStream::new(listener);
    let result = run(incoming, launch, stop).await;
    let _ = std::fs::remove_file(socket);
    result
}

/// Serves on a Windows named pipe (TODO 2.2b): `name` is `\\.\pipe\…`. The first instance must be new (a pipe of
/// that name made by another program is refused, so nothing can sit in the middle), only local clients connect, and
/// each connection gets the next instance. The pipe's default access lets only its creator and administrators write;
/// the session token keeps out everything else of this user.
///
/// # Errors
///
/// When the name isn't a local pipe name or can't be created, or the server fails.
#[cfg(windows)]
pub async fn serve_pipe(
    name: &str,
    launch: Launch,
    stop: impl Future<Output = ()> + Send,
) -> Result<(), Box<dyn std::error::Error + Send + Sync>> {
    use tokio::net::windows::named_pipe::ServerOptions;

    if !name.starts_with(r"\\.\pipe\") || name.len() <= r"\\.\pipe\".len() {
        return Err("the pipe must be a local one: \\\\.\\pipe\\<name>".into());
    }
    let first = ServerOptions::new()
        .first_pipe_instance(true)
        .reject_remote_clients(true)
        .create(name)?;
    let (sender, receiver) = tokio::sync::mpsc::channel(16);
    let pipe = name.to_owned();
    let accepting = tokio::spawn(async move {
        let mut server = first;
        loop {
            if let Err(e) = server.connect().await {
                let _ = sender.send(Err(e)).await;
                return;
            }
            // The next instance is ready before this one is handed on, so a client never finds the pipe missing.
            let next = match ServerOptions::new().reject_remote_clients(true).create(&pipe) {
                Ok(next) => next,
                Err(e) => {
                    let _ = sender.send(Err(e)).await;
                    return;
                }
            };
            let connected = std::mem::replace(&mut server, next);
            if sender.send(Ok(PipeConnection(connected))).await.is_err() {
                return;
            }
        }
    });
    let result = run(
        tokio_stream::wrappers::ReceiverStream::new(receiver),
        launch,
        stop,
    )
    .await;
    accepting.abort();
    result
}

/// A connected instance of the sidecar's named pipe, as tonic takes a connection.
#[cfg(windows)]
struct PipeConnection(tokio::net::windows::named_pipe::NamedPipeServer);

#[cfg(windows)]
impl tonic::transport::server::Connected for PipeConnection {
    type ConnectInfo = ();

    fn connect_info(&self) -> Self::ConnectInfo {}
}

#[cfg(windows)]
impl tokio::io::AsyncRead for PipeConnection {
    fn poll_read(
        mut self: std::pin::Pin<&mut Self>,
        cx: &mut std::task::Context<'_>,
        buf: &mut tokio::io::ReadBuf<'_>,
    ) -> std::task::Poll<std::io::Result<()>> {
        std::pin::Pin::new(&mut self.0).poll_read(cx, buf)
    }
}

#[cfg(windows)]
impl tokio::io::AsyncWrite for PipeConnection {
    fn poll_write(
        mut self: std::pin::Pin<&mut Self>,
        cx: &mut std::task::Context<'_>,
        buf: &[u8],
    ) -> std::task::Poll<std::io::Result<usize>> {
        std::pin::Pin::new(&mut self.0).poll_write(cx, buf)
    }

    fn poll_flush(
        mut self: std::pin::Pin<&mut Self>,
        cx: &mut std::task::Context<'_>,
    ) -> std::task::Poll<std::io::Result<()>> {
        std::pin::Pin::new(&mut self.0).poll_flush(cx)
    }

    fn poll_shutdown(
        mut self: std::pin::Pin<&mut Self>,
        cx: &mut std::task::Context<'_>,
    ) -> std::task::Poll<std::io::Result<()>> {
        std::pin::Pin::new(&mut self.0).poll_shutdown(cx)
    }
}

/// The API on accepted connections, until `stop` completes or the daemon calls `Shutdown`; then the node stops.
async fn run<I, IO, IE>(
    incoming: I,
    launch: Launch,
    stop: impl Future<Output = ()> + Send,
) -> Result<(), Box<dyn std::error::Error + Send + Sync>>
where
    I: tokio_stream::Stream<Item = Result<IO, IE>>,
    IO: tokio::io::AsyncRead
        + tokio::io::AsyncWrite
        + tonic::transport::server::Connected
        + Unpin
        + Send
        + 'static,
    IE: Into<Box<dyn std::error::Error + Send + Sync>>,
{
    let token = launch.token;
    let shutdown = Arc::new(Notify::new());
    let service = Arc::new(SidecarService::new(launch, Arc::clone(&shutdown)));
    let server = SidecarServer::from_arc(Arc::clone(&service))
        .max_decoding_message_size(MAX_GRPC_MESSAGE_BYTES)
        .max_encoding_message_size(MAX_GRPC_MESSAGE_BYTES);
    let authenticated =
        tonic::service::interceptor::InterceptedService::new(server, move |request: Request<()>| {
            check_token(&token, request.metadata())?;
            Ok(request)
        });
    let (graceful, graceful_signal) = tokio::sync::oneshot::channel::<()>();
    let server = Server::builder()
        .add_service(authenticated)
        .serve_with_incoming_shutdown(incoming, async {
            let _ = graceful_signal.await;
        });
    tokio::pin!(server);
    let result = tokio::select! {
        result = &mut server => result,
        () = async {
            tokio::select! {
                () = stop => {}
                () = shutdown.notified() => {}
            }
        } => {
            // In-flight calls get a short grace period; long-lived streams (Events, Serve) never end on their own.
            let _ = graceful.send(());
            tokio::time::timeout(SHUTDOWN_GRACE, &mut server).await.unwrap_or(Ok(()))
        }
    };
    service.stop().await;
    result.map_err(Into::into)
}

/// The UID that owns files this process creates (its effective UID), found without `unsafe`.
#[cfg(unix)]
fn tempfile_owner(directory: &Path) -> std::io::Result<u32> {
    use std::os::unix::fs::MetadataExt;

    let probe = directory.join(format!(".bitbook-net-probe-{}", std::process::id()));
    let file = std::fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&probe)?;
    let uid = file.metadata()?.uid();
    drop(file);
    std::fs::remove_file(&probe)?;
    Ok(uid)
}
