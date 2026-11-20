# SPEC 1.0 review against the implementation (TODO 2.18)

**Date:** 2026-10-31. **Spec:** 1.0-rc12 in, 1.0 out (errata E12–E18, SPEC §17.4).

## Goal

Before the final freeze, check every normative statement of SPEC §2–§17 against the code at the end of Stage 2. Each statement should end up in one of four states:
- consistent
- a defect in the spec (an erratum now, because after 1.0 a fix costs a version bump, §17.1)
- a defect in the code (fixed now, or planned)
- not implemented yet (listed below, so nobody mistakes it for a conforming part)

## Setup

Four independent reviews, one per section group: §2–§5, §6–§8, §9–§11 and §12–§17 (plus errata E1–E11 and their vectors). They covered about 300 normative statements. Each reported deviation was then checked again in the code before anything was changed.

## Results

About 190 statements were implemented and consistent, about 35 deviated, and the rest describe parts that aren't built yet.

### Spec defects, fixed as errata

| Erratum | What was wrong |
|---|---|
| E12 | Only the primary could sign a chat outbox's `audience.json`, but any device starts a chat. A spec-following receiver ignored outboxes started on a laptop. |
| E13 | The `former_primaries` merge order wasn't deterministic, so two merges could reject each other. `seq ≥ 1`, the required `former_primaries` field and the 256-entry cap weren't stated. |
| E14 | Pairing had no "not decided yet" answer, and §9.3 put `PAIR_ACK` after a confirmation that §3.5 puts earlier. Other unstated behaviour: closing instead of answering `too_large`/`rate_limited`, recovery-invite peers, and serving a friend's feeds back to that friend. |
| E15 | Limits the code needed were missing from §16: device lists, feeds per owner, `HEADS` size, `audiences`, JSON depth, Argon2 maximums, `mdns_trusted`. Also missing: YAML scalar details, and what a receiver does with paths that clash by case. |
| E16 | In the self-feed fold, an invalid `setting.set` could erase a valid value, and `friend.unblocked` was unclear as a deciding event. The ULID rule didn't cover pending events or membership keys, `state.json` kept too little to reproduce the fold, and E11 forced a new epoch on an empty deleted audience. |
| E17 | The snapshot `origin` of a version that several chains carry wasn't defined, nor a state document that was removed and then replaced. |
| E18 | Local records in `.local/` that can't be rebuilt; the `os_machine_id` trim; who signs the endpoint claim; download order. |

§17.1 now defines versions after 1.0. A PATCH is wording only. A MINOR is a compatible addition under `format: 1` (like E10 and E11). A MAJOR is anything else (`format: 2`, `bitbook/2`).

### Code defects, fixed with tests

Each fix has a test that fails without it. That was checked by putting each bug back.

- **Access:**
  - A friend's `storage` device was answered `HEADS_QUERY` (§11.2).
  - A stranger's `FRIEND_ACCEPT` was taken for an already-accepted friend. That let a revoked device, or anyone holding the recovery phrase, put an endpoint on a friend's allowlist without approval (§9.3).
  - A contact's device list was replaced by any higher `seq`, whether or not it was a valid successor (§3.2).
- **Receiving:**
  - State documents now resolve by §7.1, §3.2.1 and §8.3. Shared state counts only from the primary or the latest former primary. Ties and forks are deterministic, removals apply, and a device list must be a valid successor.
  - Records and self events from a revoked device count only from its own chain (§3.2).
  - Self events need a `full` signer (§3.2 roles).
  - A copied comment is verified against its author's newest list before it's written (§6.4, §8.4). Before, it was written first and checked only when loaded.
  - Unknown state document paths are refused instead of written unverified.
- **Self feed:**
  - Invalid or device-local `setting.set` events take no part in the fold.
  - `friend.unblocked` doesn't decide a request.
  - Compaction keeps the deciding events.
  - ULIDs are raised only above the same merge key.
- **Sync:**
  - Anti-entropy asks two readers per friend (§9.4).
  - DHT bootstrap uses only presence bound to a current device (§10.3).
  - A `HEADS` answer stays within one message.
  - Device lists and feeds per owner are capped (§16).
- **Smaller fixes:**
  - The device-list merge order (E13).
  - Mirror feeds of epoch 0 are allowed (§4.1).
  - A new primary also draws a new `topic_key` (§7.3 SHOULD).
  - Settings warnings are logged (§15).

### Code defects, planned (TODO 3.0)

The spec is right and the code lags. None of these is reachable without a misbehaving peer or a rare race:
- ~~**Forks and conflicts:** they're refused and logged, but not quarantined, and the user isn't warned (§7.1, §8.3, §8.4).~~ Done in TODO 3.0 (2026-11-02): the evidence goes to `.local/quarantine/sync/`, and a `sync_warning` event is raised once.
- ~~**Hash-sequence attachments:** the record's `file_hash` isn't compared with the reassembled file (§6.8).~~ Done in TODO 3.0 (2026-11-02).
- ~~**Copied edits and deletes:** a foreign `edit` or `delete` isn't checked to target a copied comment of its author (§6.7), and a copied delete doesn't remove the copied comment (§6.6, a SHOULD).~~ Done in TODO 3.0 (2026-11-02), with the check that a copied comment's post is in the same feed.
- ~~**Device lists:** versions weren't checked in order, key uniqueness across identities wasn't checked, writers didn't fetch and merge before signing, there was no convergence, and `last_seq` came from file dates (§3.2).~~ Done in TODO 3.0 (2026-11-02). Convergence needs the identity key, so the user is warned and confirms `MergeDevices`.
- ~~**Duplicate detection:** it uses own-chain conflicts only, not the presence `instance` (§3.7).~~ Covered (TODO 3.0): a presence document for this device's endpoint can only travel in this device's own chain, which the own-chain check watches.
- **Gossip:** neighbours aren't filtered by audience (a SHOULD, limited by iroh-gossip). ~~Bootstrap uses the owner's devices only, not known mesh peers (§9.4).~~ Done in TODO 3.0 (2026-11-02).
- ~~**Large `HEADS` answers:** an own device doesn't yet ask for feeds left out of a full answer (§16).~~ Done in TODO 3.0 (2026-11-02).
- **Restore from a backup:** it doesn't offer to revoke the lost devices (§3.6 step 2, a SHOULD). Moved to the GUI (TODO 4.9): it should come once friends' copies are fetched.

### Not implemented yet

| Area | SPEC | TODO |
|---|---|---|
| ~~Per-audience encryption, `storage` devices, mirror feeds, `readers.json`~~ (done in 5.1, 2026-11-20, with SPEC 1.2); epoch keys on revocation | §12, §3.2, §11.2 | 5.1, 5.2 |
| ~~Writing snapshots, starting from `last_snapshot`~~ (done in 3.6, 2026-11-03); ~~`state.json`, progress documents, self-event pruning~~ (done in 4.10a, 2026-11-05) | §8.1, §8.4, §7.5 | 3.6, 4.10a |
| ~~Retention and disk cap~~ (done in 3.6, 2026-11-03) | §13 | 3.6 |
| ~~Thumbnails~~ (done in 3.1, 2026-11-02) | §6.8 | 3.1 |
| ~~Media on request, the seeding window~~ (done in 3.4 and 3.5, 2026-11-02) | §14 | 3.4, 3.5 |
| ~~Shared settings applied from the self feed and written back, `setting.set` from the API~~ (done in 4.1b, 2026-11-04) | §15 | 4.1b |
| ~~`keyring` and `plaintext` unlock~~ (done in 4.10, 2026-11-05) | §3.4 | 4.10 |
| ~~Per-friend quotas~~ (done in 3.5, 2026-11-02), showing future-dated records at receipt time | §16 | 4.6 |
| Windows named pipes, LAN fingerprint on macOS and Windows | §11.5, §10.1 | 2.2b, 2.4b |
| ~~Plugin API tokens~~ (done in 4.14, 2026-11-20: a per-plugin socket and a token on stdin; Windows pipes with 2.4b) | §11.5 | 4.14 |

## Verdict

The text is consistent with the implementation wherever both exist, so SPEC 1.0 is frozen. Every later change follows §17.1. The test vectors are unchanged, because no erratum changed bytes. Their `meta` still names 1.0-rc1, the version whose bytes they fix.

## Follow-ups

- TODO 3.0: the planned code fixes above.
- THREAT_MODEL: the access fixes close gaps in protections it already lists (A2, A5). It needs no new entry.
