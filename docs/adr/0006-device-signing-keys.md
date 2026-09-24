# ADR-0006: Device keys sign content; the identity key signs only the device list

- **Status:** Accepted
- **Date:** 2026-09-24

## Context

Users need several devices at once, the ability to revoke a lost device, and always-on nodes that shouldn't hold posting rights. Reusing one key for transport and content signing mixes protocols.

## Decision

- Each user has an **identity key** (a 24-word BIP39 recovery phrase) that signs **only `devices.json`**.
- Each device has its own **endpoint key** (Iroh transport) and **signing key** (records, batches, heads, audience, presence).
- Devices have roles: `full`, `node` or `storage`.
- New devices are added by **QR pairing** with a confirmation code. Moving vs copying a folder is detected.

## Alternatives considered

- **One identity key for everything:** no revocation, and every device holds the master key.
- **The endpoint key doubling as the signing key:** cross-protocol key reuse.

## Consequences

- A lost laptop is revoked without changing identity.
- The identity key can stay offline.
- More verification logic, and an `authors/` copy so comments stay verifiable.

## References

SPEC §3, §6.4, §7.5. Analysis §7.1, §7.10. TODO 1.4–1.5, 2.16.
