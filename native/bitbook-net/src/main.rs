// SPDX-License-Identifier: GPL-3.0-or-later
//! `bitbook-net`: the BitBook networking sidecar, started by the daemon (`sidecar.proto`, LAUNCH).
//!
//! ```text
//! bitbook-net serve --socket <path>    # read the Bootstrap from stdin, then serve the API
//! bitbook-net --version
//! ```

use std::path::PathBuf;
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
        ["serve", "--socket", socket] => serve(PathBuf::from(socket)).await,
        ["serve", "--pipe", _] => {
            eprintln!("bitbook-net: named pipes come with TODO 2.2b");
            ExitCode::from(2)
        }
        _ => {
            eprintln!("usage: bitbook-net serve --socket <path> | --version");
            ExitCode::from(2)
        }
    }
}

#[cfg(unix)]
async fn serve(socket: PathBuf) -> ExitCode {
    use tokio::io::AsyncReadExt;

    let mut stdin = tokio::io::stdin();
    let launch = match bitbook_net::bootstrap::read(&mut stdin).await {
        Ok(launch) => launch,
        Err(e) => {
            eprintln!("bitbook-net: {e}");
            return ExitCode::from(2);
        }
    };
    // The daemon keeps stdin open: end of file means it's gone, so stop.
    let parent_gone = async move {
        let mut buffer = [0u8; 64];
        while matches!(stdin.read(&mut buffer).await, Ok(n) if n > 0) {}
    };
    match bitbook_net::server::serve_unix(&socket, launch, parent_gone).await {
        Ok(()) => ExitCode::SUCCESS,
        Err(e) => {
            eprintln!("bitbook-net: {e}");
            ExitCode::FAILURE
        }
    }
}

#[cfg(not(unix))]
async fn serve(_socket: PathBuf) -> ExitCode {
    eprintln!("bitbook-net: Unix sockets aren't available here; named pipes come with TODO 2.2b");
    ExitCode::from(2)
}
