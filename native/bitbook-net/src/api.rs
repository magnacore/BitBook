// SPDX-License-Identifier: GPL-3.0-or-later
//! The generated gRPC types, server and client of the sidecar API
//! (`src/BitBook.Contracts/Protos/sidecar.proto`, package `bitbook.sidecar.v1`).

#[allow(missing_docs, clippy::all, clippy::pedantic)]
pub mod v1 {
    tonic::include_proto!("bitbook.sidecar.v1");
}

/// The revision of the API this sidecar speaks (`GetVersionResponse.api_version`).
pub const API_VERSION: u32 = 2;
