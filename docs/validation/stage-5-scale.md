# Stage 5 scale: 150 friends and six months of posts (TODO 5.4)

- **Date:** 2026-11-21
- **Versions:** .NET SDK 10.0.404, SQLite through Microsoft.Data.Sqlite 10.0.12, debug build
- **Machine:** 16 cores, 38 GB RAM, btrfs on LUKS
- **Verdict: ✅ PASS, after one fix.** The first run found the timeline doing work for every post held (273 ms a page). After the fix, a page takes 7 ms, and everything else was in range from the start.

## Goal

Check that one account with a large circle of friends, after half a year, still starts quickly, shows the timeline at once, and keeps its index and memory reasonable. TODO 5.4 asks for 150 friends and six months of synthetic data, measuring timeline latency, index size, memory and startup time.

## Setup

- Code: `tests/BitBook.Integration.Tests/ScaleTests.cs`. It runs only with `BITBOOK_SCALE_FRIENDS` set (`./build.sh scale`, default 150). `BITBOOK_SCALE_REPORT` names a file for the report.
- The data is made with the daemon's own code, so it is exactly what sync would store:
  - Each friend gets an identity and device list from `Genesis`, and a `main` audience that lists "me".
  - Each post is a signed record in its own batch, published through `FeedWriter` at the time it was "written" (a clock moved through the six months).
  - Each friend's `main` is copied into my folder at `feeds/peers/<friend>/main`, where sync puts it. My self feed gets a `friend.accepted` event for each friend.
- 0 to 3 posts per friend a day, about one on average, text only, the same on every run.
- "Me" is a real daemon (made through the API), on the in-memory network: the test measures the daemon (indexing, the timeline, memory), not networking. The 150 friends are offline throughout, so every sync round also tries and fails to reach them.
- The measurements:
  1. **First start:** every friend feed is new to the index.
  2. **Timeline:** the newest 50, 50 times, then paging back up to 40 pages of 50.
  3. **Index size:** `index.db` with its WAL.
  4. **Memory:** of the test process, before the daemon starts and once it has indexed and served the timeline, each after a full GC.
  5. **Starting again** with the index kept.
  6. **Starting with the index deleted** (invariant 3: it's a cache, rebuilt from the folder).

## Results

25,279 posts (169 per friend, 0.9 a day), 31 MB of feeds. Making them took 34 to 42 s.

| | First run | After the fix |
|---|---|---|
| First start: running | 0.8 s | 1.0 s |
| First start: all 25,279 posts indexed | 41.9 s | 39.6 s |
| Timeline, newest 50 (p50 / p95 / max) | 273 / 300 / 315 ms | **6.7 / 16.6 / 71.5 ms** |
| Timeline, paging back 40 pages (p50 / p95 / max) | 265 / 293 / 311 ms | **7.3 / 14.9 / 22.9 ms** |
| Index (`index.db` + WAL) | 75.3 MB | 37.2 MB |
| Memory: managed heap / working set added by the running daemon | +66 MB / +365 MB | +64 MB / +291 MB |
| Start again with the index kept: newest post shown | 1.6 s | 0.9 s |
| Start with the index deleted: all posts indexed | 40.7 s | 36.1 s |

For comparison, with 5 friends (797 posts): timeline p50 13.7 ms, all posts indexed in 1.5 s.

### The fix: the timeline did work for every post held

The shared record query (`SqliteIndex.SelectRecords`, used by the timeline, chats, search and comments) chose one copy of each record (a window function) and counted its comments and reactions **for every matching record**, then applied the page's `LIMIT`. Each page therefore cost as much as all the posts held, and grew with them: 14 ms at 797 posts, 273 ms at 25,279.

Now the page's keys (author and id) are chosen first, ordered and limited on the index, and the copy and the counts are worked out for those 50 alone. Every caller sorts by `id` and `author` only, so it returns exactly the same rows (the index tests and the full suite pass unchanged). A page now takes about the same time at 25,000 posts as at 800.

## Reading the numbers

- **Indexing everything takes about 40 s** for six months of 150 friends (about 640 posts a second, each verified: signatures, hash chains, records). The daemon is running and usable within a second; the timeline fills in while it indexes. This happens once, on the first start after a restore, or when the index is deleted. Ordinary starts take under a second.
- **The index is about 1.2 times the feeds' size** (37 MB for 31 MB of feeds; the WAL varies between runs, which explains the first run's 75 MB).
- **Memory is an upper bound.** The daemon runs inside the test process, so the working set includes the test host and what the generator left behind. The managed heap added by the daemon (about 65 MB) is the closer figure.

## Not covered

- Photos and videos: posts are text only. Media size is the disk cap's business (SPEC §14), not the index's, but thumbnails in the timeline weren't measured.
- Comments, reactions and chats are absent, so their counts are always zero (the query still runs their subqueries for each of the 50 rows).
- A release build, other machines (5.3), and a GUI timeline drawing 25,000 posts (the GUI pages through the same RPC).

## Follow-ups

- Rerun with `./build.sh scale` after changes to the index or the timeline.
- 5.3: the same test on the CI matrix's machines, including a Raspberry Pi node.
