# ADR-0016: Changed copies of iroh, noq-proto and iroh-gossip

- **Status:** Accepted
- **Date:** 2027-01-01
- **TODO:** 5.43b (owner's decision), 5.45

## Context

Direct addresses are for friends only (root contract, invariant 8). BitBook's security pass found that iroh gives them to others: to whoever connects, before the `after_handshake` hook can refuse; to whoever asks to be contacted (`REACH_OUT`); and, through iroh-gossip, to everybody on a topic, which a friend's friends share. iroh 1.7.0 still does, and has no setting for it. The first two are known there (issue 4807).

## Decision

BitBook builds changed copies of `iroh`, `noq-proto` and `iroh-gossip`, at the pinned versions, from `native/bitbook-net/vendor/` through `[patch.crates-io]`. The changes are as small as they can be (about 60 lines, `vendor/changes.patch`), and each has a test that fails without it.

## Alternatives considered

- **Waiting for iroh:** the leak would stay for an unknown time, and it breaks a promise.
- **Refusing strangers altogether:** friend requests, pairing and device announcements need them (SPEC §9.3).
- **A second endpoint for strangers, without direct connections:** needs a relay for every new friendship, which BitBook mustn't depend on.
- **Git dependencies on forks:** another place to keep and to trust; a copy in the repository is reviewed with everything else.

## Consequences

- At every iroh upgrade the patch is applied again (`vendor/README.md` has the steps), and a copy goes as soon as the published library can do the same.
- Connections with strangers stay on the path they came by. A new friend's first direct connection comes after the approval.
- 4 MB more in the repository. Our lints don't apply to the copies, and the license list of the packages names them.

## References

SPEC §10.3, THREAT_MODEL A1 and A7, `native/bitbook-net/tests/address_privacy.rs`, https://github.com/n0-computer/iroh/issues/4807
