# SPDX-License-Identifier: GPL-3.0-or-later
"""V13: summarise results.jsonl (from matrix.sh) as a Markdown table: mean of repeats, ± half the range."""
import json, sys, collections, statistics
rows = [json.loads(l) for l in open(sys.argv[1]) if l.strip()]
fails = [r for r in rows if "failed" in r]
groups = collections.OrderedDict()
for r in rows:
    if "failed" in r: continue
    groups.setdefault((r["engine"], r["file"], r.get("option")), []).append(r)
cols = ["fps", "interval_p50_ms", "interval_p95_ms", "interval_max_ms", "hitches_gt_1_5x", "cpu_pct_of_one_core",
        "gpu_busy_avg_pct", "peak_rss_mib", "first_frame_ms", "avsync_max_abs_ms", "frame_drop_count", "lost_pictures",
        "extra_latency_p95_ms", "hwdec_current", "pause_drift_s", "pos_1s_after_seek_to_5s"]
print("| engine | file | opt | n | " + " | ".join(cols) + " |")
print("|" + "---|" * (4 + len(cols)))
for (e, f, o), rs in groups.items():
    cells = []
    for c in cols:
        v = [r.get(c) for r in rs if isinstance(r.get(c), (int, float))]
        if v:
            m = statistics.mean(v)
            cells.append(f"{m:.1f}" + (f" ±{(max(v)-min(v))/2:.1f}" if len(v) > 1 and max(v) != min(v) else ""))
        else:
            s = {str(r.get(c)) for r in rs if r.get(c) is not None}
            cells.append("/".join(sorted(s)) or "–")
    print(f"| {e} | {f} | {o} | {len(rs)} | " + " | ".join(cells) + " |")
print("failed runs:", len(fails), [x["failed"] for x in fails])
