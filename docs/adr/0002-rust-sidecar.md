# ADR-0002: Iroh runs in a thin Rust sidecar process

- **Status:** Accepted
- **Date:** 2026-09-24

## Context

Iroh is a Rust library. There's no C# binding. The C bindings (`iroh-c-ffi`) cover only connections and streams, not blobs, gossip or address lookup.

## Decision

A small Rust program, **`bitbook-net`**, hosts Iroh and its add-on crates and exposes a narrow gRPC API to the C# daemon. **All social and sync logic stays in C#.** The daemon talks to it only through `INetworkTransport`.

## Alternatives considered

- **C bindings:** blobs and gossip would have to be rewritten in C#, it's build-from-source, and platform coverage is limited.
- **Moving the core logic to Rust:** conflicts with the .NET requirement.

## Consequences

- A second language, kept thin.
- One more process to supervise (start, health check, restart, version handshake).
- A future Android head can link Iroh in-process behind the same `INetworkTransport`.

## References

Analysis §5.3, §8.1. TODO P6, S0.6, 2.1–2.3.
