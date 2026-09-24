# ADR-0004: No central services: friend-run relays, DHT and mDNS only

- **Status:** Accepted
- **Date:** 2026-09-24

## Context

BitBook must work with no central server. By default Iroh uses n0's DNS lookup and n0's relays, and relays also coordinate hole punching.

## Decision

- The endpoint is built from **`Builder::empty()`** with **`RelayMode::Custom`**, using only **friend-run `iroh-relay`s**, plus the **Mainline DHT** (relay URL only, never IPs) and **mDNS**.
- Direct IP addresses go only to friends, in presence documents.
- **One relay per friend circle** is required at onboarding.
- No telemetry anywhere, including the .NET CLI.

## Alternatives considered

- **n0's public relays or DNS:** central infrastructure.
- **No relays at all:** friends behind home routers couldn't connect across the internet.

## Consequences

- Someone in each circle runs a relay (domain, TLS, ports 80/443). BitBook ships a one-command recipe.
- The DHT reveals relay URL and online status, which is documented.
- No traffic to n0 hosts is verified by network capture (V2).

## References

Analysis §5.4, §7.5. SPEC §10. TODO V2, V4, V6, 5.9.
