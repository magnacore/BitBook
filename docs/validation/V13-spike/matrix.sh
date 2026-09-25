#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
# V13 measurement matrix: each run = 3 s warm-up + 12 s window; results as JSON lines.
cd "$(dirname "$0")"
B=bin/Release/net10.0/V13Spike; M=${V13_MEDIA:-media}; OUT=${V13_OUT:-results.jsonl}; : > $OUT
run() { timeout 90 "$@" 2>&1 | grep '^V13RESULT' | sed 's/^V13RESULT //' >> $OUT || echo "{\"failed\":\"$*\"}" >> $OUT; sleep 2; }
for rep in 1 2; do
  run $B idle none 15
  run $B mpv $M/1080p30.mp4 15 auto-safe
  run $B vlc $M/1080p30.mp4 15 on
  run $B mpv $M/2160p30.mp4 15 auto-safe
  run $B vlc $M/2160p30.mp4 15 on
  run $B mpv $M/2160p60.mp4 15 auto-safe
  run $B vlc $M/2160p60.mp4 15 on
  run $B mpv $M/2160p60.mp4 15 no
  run $B vlc $M/2160p60.mp4 15 off
  run $B mpv $M/audio.opus 15 auto-safe
  run $B vlc $M/audio.opus 15 on
done
echo done
