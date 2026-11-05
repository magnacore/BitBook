#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
# Mutation checks (bitbook-build skill, gotcha 27): for each mutation, replace one exact, unique string, build, run the
# tests that should catch it, and expect them to FAIL. The file is always restored. Prints KILLED, SURVIVED or BUILD FAILED.
#
# usage: python3 .claude/skills/bitbook-build/mutate.py mutations.json
# mutations.json: [{"name": "…", "file": "src/…", "old": "…", "new": "…", "project": "tests/…", "filter": ["--filter-class", "*Tests"]}]
import json, os, subprocess, sys

root = os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))
os.chdir(root)
env = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1")
for m in json.load(open(sys.argv[1])):
    original = open(m["file"]).read()
    assert original.count(m["old"]) == 1, ("not unique or missing", m["name"])
    open(m["file"], "w").write(original.replace(m["old"], m["new"]))
    try:
        b = subprocess.run(["dotnet", "build", "BitBook.slnx", "--no-restore"], capture_output=True, text=True, env=env)
        if b.returncode != 0:
            print(m["name"], "BUILD FAILED", flush=True)
            print(b.stdout[-1500:])
            continue
        t = subprocess.run(["timeout", "600", "dotnet", "test", "--project", m["project"], "--no-build", "--", *m["filter"]], capture_output=True, text=True, env=env)
        print(m["name"], "KILLED" if t.returncode != 0 else "SURVIVED", flush=True)
    finally:
        open(m["file"], "w").write(original)
subprocess.run(["dotnet", "build", "BitBook.slnx", "--no-restore"], capture_output=True, env=env)
