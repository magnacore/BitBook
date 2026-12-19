// SPDX-License-Identifier: GPL-3.0-or-later
//! `bitbook-net`: the BitBook networking sidecar, started by the daemon (`sidecar.proto`, LAUNCH).
//!
//! ```text
//! bitbook-net serve --socket <path>    # Unix: read the Bootstrap from stdin, then serve the API on the socket
//! bitbook-net serve --pipe <name>      # Windows: the same on the named pipe \\.\pipe\<name> (TODO 2.2b)
//! bitbook-net --version
//! ```

use std::process::ExitCode;

#[tokio::main]
async fn main() -> ExitCode {
    let args: Vec<String> = std::env::args().skip(1).collect();
    match args.iter().map(String::as_str).collect::<Vec<_>>().as_slice() {
        ["--version"] => {
            println!(
                "bitbook-net {} (sidecar API v{})",
                bitbook_net::version(),
                bitbook_net::api::API_VERSION
            );
            ExitCode::SUCCESS
        }
        ["serve", "--socket", socket] => serve_socket(socket).await,
        ["serve", "--pipe", pipe] => serve_pipe(pipe).await,
        _ => {
            eprintln!("usage: bitbook-net serve --socket <path> | serve --pipe <name> | --version");
            ExitCode::from(2)
        }
    }
}

/// Reads the launch data from stdin; the returned future completes when the daemon closes stdin (it's gone).
async fn launch() -> Result<
    (
        bitbook_net::bootstrap::Launch,
        impl std::future::Future<Output = ()> + Send,
    ),
    ExitCode,
> {
    use tokio::io::AsyncReadExt;

    let mut stdin = tokio::io::stdin();
    let launch = match bitbook_net::bootstrap::read(&mut stdin).await {
        Ok(launch) => launch,
        Err(e) => {
            eprintln!("bitbook-net: {e}");
            return Err(ExitCode::from(2));
        }
    };
    // The daemon keeps stdin open: end of file means it's gone, so stop.
    let parent_gone = async move {
        let mut buffer = [0u8; 64];
        while matches!(stdin.read(&mut buffer).await, Ok(n) if n > 0) {}
    };
    Ok((launch, parent_gone))
}

fn finish(result: Result<(), Box<dyn std::error::Error + Send + Sync>>) -> ExitCode {
    match result {
        Ok(()) => ExitCode::SUCCESS,
        Err(e) => {
            eprintln!("bitbook-net: {e}");
            ExitCode::FAILURE
        }
    }
}

#[cfg(unix)]
async fn serve_socket(socket: &str) -> ExitCode {
    match launch().await {
        Ok((launch, parent_gone)) => {
            finish(bitbook_net::server::serve_unix(std::path::Path::new(socket), launch, parent_gone).await)
        }
        Err(code) => code,
    }
}

#[cfg(not(unix))]
#[allow(clippy::unused_async)] // the same signature as on the platform that has it
async fn serve_socket(_socket: &str) -> ExitCode {
    eprintln!("bitbook-net: Unix sockets aren't available here: use serve --pipe");
    ExitCode::from(2)
}

#[cfg(windows)]
async fn serve_pipe(pipe: &str) -> ExitCode {
    match launch().await {
        Ok((launch, parent_gone)) => finish(bitbook_net::server::serve_pipe(pipe, launch, parent_gone).await),
        Err(code) => code,
    }
}

#[cfg(not(windows))]
#[allow(clippy::unused_async)] // the same signature as on the platform that has it
async fn serve_pipe(_pipe: &str) -> ExitCode {
    eprintln!("bitbook-net: named pipes are Windows only: use serve --socket");
    ExitCode::from(2)
}
