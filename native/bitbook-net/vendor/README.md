# Changed copies of three libraries

BitBook builds these instead of the published ones, at the same versions (`[patch.crates-io]` in [../Cargo.toml](../Cargo.toml)). Owner's decision of 2027-01-01, TODO 5.43b.

| Copy | Version | License | What's changed |
|---|---|---|---|
| `iroh` | 1.7.0 | MIT or Apache-2.0 | `Builder::tell_addresses_to`: who may be told this endpoint's direct addresses. Nobody else is offered any for a direct connection. |
| `noq-proto` | 1.7.0 | MIT or Apache-2.0 | A request to be contacted directly (`REACH_OUT`) is answered only if this side offered an address itself. |
| `iroh-gossip` | 0.103.0 | MIT or Apache-2.0 | What's passed on about this endpoint to everybody on a topic says who it is, not where. |

**Why.** Direct addresses are for friends only (root contract, invariant 8; SPEC §10.3). Unchanged, iroh tells them to whoever connects, before BitBook can refuse anyone, and answers whoever asks to be contacted (iroh issue 4807, open); iroh-gossip passes them on to friends of friends. Three tests in [../tests/address_privacy.rs](../tests/address_privacy.rs) show it, each with a friend as the control.

**What else differs from the published packages.** Only what's needed to build is here: no tests, examples or benchmarks, and `Cargo.toml` doesn't name them. `noq-proto` also keeps quiet about two deprecated calls. Nothing is reformatted, and our lints don't apply.

**At every iroh upgrade:** copy the new versions' `src/`, `Cargo.toml`, `build.rs`, `README.md` and `LICENSE*` from `~/.cargo/registry/src/`, take `[[example]]`, `[[test]]`, `[[bench]]`, `[[bin]]` and the dev-dependencies out of each `Cargo.toml`, apply [changes.patch](changes.patch), and run the tests. Drop a copy as soon as the published library can do the same.
