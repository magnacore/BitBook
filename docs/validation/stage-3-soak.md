# Stage 3 soak: 4 GB through real daemons (TODO 3.8)

- **Date:** 2026-11-03
- **Versions:** iroh 1.2.0, iroh-blobs 0.103.0, .NET 10.0.14, Rust 1.97.1 (sidecar debug build for the daemons, release build for V5)
- **Machine:** 16 cores, 38 GB RAM, btrfs on LUKS, loopback only
- **Verdict: ✅ PASS.** With the [V5](V5.md) rerun, it meets the Stage 3 exit criterion: 4 GB files transfer reliably, with resume and parallel parts from several providers.

## Goal

V5 showed that iroh-blobs moves 4 GB reliably between bare endpoints. This soak checks the whole product path: real daemons with real sidecars, friends-only access, the mesh, the media policy, verification and reassembly in the daemon, progress events, while devices leave, come back and crash mid-transfer.

## Setup

- Code: `tests/BitBook.Integration.Tests/SoakTests.cs`. It runs with `BITBOOK_SOAK_MB` set (`./build.sh soak`, default 4096), which first reruns V5.
- Four people, all friends with each other, each a real daemon with its own sidecar on loopback (no relay, DHT or mDNS). Download limits are raised so the file downloads on its own.
- The file has 4096 distinct MiB, so it becomes a hash sequence of 128 different 32 MiB parts.
- Scenario:
  1. Alice posts the file. Bob and Carol fetch it from her. At 40%, Carol's daemon stops and starts again.
  2. Alice goes offline. Dave, offline until then, fetches the file from Bob and Carol (mesh, SPEC §11.3).
  3. At 40%, Dave's sidecar is killed (SIGKILL). The daemon restarts it, and the next sync round continues. Bob then leaves for 5 s and comes back.
  4. Alice comes back and posts a raw 200 MiB file. At 40%, Dave's daemon stops and starts again.
- Every copy is checked with BLAKE3 against the record's `file_hash`.
- Providers, connection kinds and progress come from the `transfer` events (TODO 3.7).

## Results

**V5 rerun (4096 MiB, release):**

| | Result |
|---|---|
| a | 2 of 3 providers killed mid-transfer. Each fallback continued at the missing offset (0, 1025, 2458 MiB). 18.8 s, 217 MiB/s, peak RSS 41 MiB. |
| b | 10 stops and starts. Every start offset equals the previous stop offset. 28.7 s in total. |
| c | 2 SIGKILLs. The store reopened, and the file completed byte-identical. |
| d | 128 parts from 3 providers (45 / 51 / 32). 20.0 s, 205 MiB/s, peak RSS 290 MiB. |

**Daemon soak (4096 MiB), 6 min 55 s in total:**

| Time | Event |
|---|---|
| 00:03 | Four friends; Dave offline |
| 00:42 | Alice posted 4096 MiB as 128 parts (staging copy, hashing, the sidecar's import) |
| 00:48 | Carol's daemon stopped at 1668 MiB and started again |
| 01:51 | Bob and Carol hold the file, byte for byte, both fetched at once (about 60 MiB/s each, debug sidecar). Bob's reports name Alice's device, directly. |
| 02:40 | Dave's sidecar killed at 1651 MiB. His transfer reported failed, and the next round continued. |
| 03:21 | Bob left and came back |
| 04:11 | Dave holds the file, byte for byte. Its parts came from **Bob and Carol**. |
| 06:36 | Raw 200 MiB file: Dave's daemon stopped at 85 MiB, and **resumed at 90 MiB** |

## Findings (fixed with tests)

1. **Photos never arrived between real daemons.** A raw blob is placed in the folder by the sidecar, which checks the directory's real path, so the directory must exist. The daemon never created `media/YYYY/MM/<ULID>/`. The in-memory fake created it itself, so the in-memory suite stayed green, and no real-sidecar test carried a raw attachment.
   - Fix: the daemon makes the directory.
   - The fake now refuses a missing directory like the sidecar does, and a `TransportContractTests` case holds both to it.
   - The basic real-sidecar test now posts a photo.
2. **All parts came from one provider.** The sidecar passed the providers as a list, so every part asked them in the same order and the first one that answered served it all. Split fetches now use `Shuffled` (as V5d does), and the parts spread over every provider. A raw blob keeps the daemon's order: the author's devices first, since only they are sure to hold a new file.
3. **A 10-minute cap on a whole hash-sequence download.** A 4 GB file over a slow home link can't meet it. Downloads are now stopped only when they stall: less than 1 MiB moved in 2 minutes. That also stops a provider that trickles (THREAT_MODEL A7). A stopped download resumes in the next round.
4. **A false "the blob store and the batch disagree" error at every start.** Two presence documents are published right after each other, and the second replaced the first before it was seeded. It's no longer reported for state documents, which are replaced by design; the newer one is seeded with its own batch.

## Observations

- **Resume is proved for raw blobs and for stops, not by progress for hash sequences.**
  - iroh-blobs runs up to 32 parts at once, and each part's progress includes what it already held. So a split download's total climbs back towards the size whether it resumed or not.
  - The store-level proof is V5b: start offsets equal stop offsets.
  - At the daemon level, a raw blob's first report after a stop starts where it stopped (85 → 90 MiB).
- **After a SIGKILL a partial blob may start again from 0.** In a 300 MiB dry run, a raw download whose sidecar was killed at 91 MiB restarted at 0; it completed byte for byte. V5c proved recovery, not offsets. A crash can therefore cost a re-download; a stop doesn't. The analysis (§7.12) now says so.
- **Without a DHT or relay, a restarted sidecar is found again only through presence documents.** Its port changes at every start, and mutual friends serve the presence documents that carry the new one. A friend whose feed was never fetched can't be found this way. That's expected: in real use the DHT and the required relay do the finding. The soak lets everyone hold everyone's feed before anyone leaves.
- **Disk:** the soak writes about nine times the file size: the author's original, staging and folder copies, and each reader's parts and reassembled file. It deletes everything when it ends.

## Follow-ups

- Rerun `./build.sh soak` on every iroh or iroh-blobs upgrade (ADR-0009), and nightly once CI exists (P7b).
- Parallel parts peaked at 290 MiB RSS in V5d. Limit the parallelism on small nodes (a Pi) together with the headless node mode (TODO 4.10).
