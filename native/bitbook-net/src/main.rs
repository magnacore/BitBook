// SPDX-License-Identifier: GPL-3.0-or-later
//! Entry point of the `bitbook-net` sidecar. Skeleton only: it prints its version and exits.

fn main() {
    println!(
        "bitbook-net {} (pre-release skeleton, protocol {})",
        bitbook_net::version(),
        String::from_utf8_lossy(bitbook_net::BITBOOK_ALPN)
    );
}
