// SPDX-License-Identifier: GPL-3.0-or-later
//! Generates the gRPC server and client from the API shared with the daemon
//! (`src/BitBook.Contracts/Protos/sidecar.proto`, TODO 2.2, owner approval D12).
//! It needs `protoc`: from the `PROTOC` environment variable, or on `PATH`.

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let proto_dir = "../../src/BitBook.Contracts/Protos";
    let proto = format!("{proto_dir}/sidecar.proto");
    println!("cargo:rerun-if-changed={proto}");
    tonic_prost_build::configure()
        .build_server(true)
        .build_client(true)
        .compile_protos(&[proto.as_str()], &[proto_dir])?;
    Ok(())
}
