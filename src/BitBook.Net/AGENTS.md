# src/BitBook.Net/AGENTS.md

## Purpose

The network boundary (AGENTS.md → Architecture, ADR-0002, ADR-0014): `INetworkTransport`, the supervised sidecar transport, and an in-memory transport for sync tests.

## Ownership

Everything under `src/BitBook.Net/`. The sidecar itself is `native/bitbook-net/`; its API is `src/BitBook.Contracts/Protos/sidecar.proto`.

## Local Contracts

- **Nothing generated leaks.** Only `Sidecar/` uses the generated `BitBook.Contracts.Sidecar.V1` types. `INetworkTransport` speaks Core types (`EndpointKey`, `HashValue`, `Key32`, `BlobKind`, `MdnsMode`), and failures are `NetworkException` with a `NetworkErrorKind` (mapped in `ProtoMapping`).
- **Configuration is wanted state.** Peers, feed grants and blobs, hints, relays, mDNS and topics are remembered (`WantedState`) and replayed into every new sidecar under the same lock that applies live changes, so nothing set during a restart is lost. A blob added with a feed is remembered as granted. Calls made before `StartAsync` are kept and applied at start.
- **Supervision never gives up on an error it doesn't know** (TODO 5.27): any exception while restarting is logged and tried again; only a version or key mismatch stops the network for good.
- **Supervision:** the version handshake (`Supervision.CheckVersion`) is checked at every start; `Supervision.ApiVersion` and the sidecar's `API_VERSION` (`api.rs`) are raised together with every `sidecar.proto` change (the history is at the top of the proto); a mismatch stops the network for good (`NetworkFailed`). A crash or a sidecar failing `FailedChecksBeforeRestart` health checks is restarted after `Supervision.Backoff` (doubling with jitter, capped); success publishes `NetworkRestarted`, after which callers should re-query heads (missed events).
- **Launch** (`ProcessSidecarLauncher`): a private 0700 runtime directory, a socket path of at most 103 bytes, the `Bootstrap` on stdin (key bytes zeroed after writing), stdin kept open, the session token on every call.
- **Views:** a transport that answers some calls itself and passes the rest on derives from `DelegatingTransport` (a friend's mirror in the daemon, counting transports in tests).
- **Events:** `EventHub` registers a subscriber when `SubscribeAsync` is called, not at first iteration; each subscriber has its own bounded buffer that drops the oldest events.
- **The in-memory transport** (`InMemory/`) follows the sidecar's rules (mutual peers for blobs and gossip, strangers' one rate-limited message, feed grants, new-files-only placement) and can inject gossip loss and offline devices. It models home routers (`PutBehindNat`, SPEC 1.3 §9.5): a device behind one is seen at a public address, and is reached only over an existing connection or, within `NatPinhole` of it sending to the asker, at that public address from the asker's hints; blob fetches and gossip need the connection. Keep every new way of reaching a device behind this rule, or introduction tests pass by accident. It must pass the same contract tests as the real sidecar.

## Work Guidance

- A new transport rule goes into `tests/BitBook.Net.Tests/TransportContractTests.cs` first, so both transports are held to it.
- Supervisor behaviour is tested with the scripted fake gRPC endpoint in `SupervisorTests` (no process), and end to end by killing the real binary (`RealRestartTests`).

## Verification

- `./build.sh dotnet` (it builds the sidecar binary before the tests; `BITBOOK_NET_BIN` overrides the path)

## Child DOX Index

None.
