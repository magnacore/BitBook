#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Compares the Rust libraries BitBook ships with published security notices (TODO 5.45).

Usage: known-holes.py <RustSec advisory-db folder> <repository notices folder> <Cargo.lock>...

The first folder is a copy of github.com/rustsec/advisory-db. The second holds, as <owner>--<repository>.json, what
GitHub's API answers for a repository's published notices: some projects, iroh among them, publish only there.
Exit 0: nothing but what ACCEPTED names. 1: a hole. 2: the data can't be used. Run by .github/workflows/holes.yml.
"""
import json
import pathlib
import re
import sys
import tomllib

# Looked at, and why it doesn't touch BitBook. Remove an entry when the library moves on.
HEAPLESS = "heapless 0.7 comes with postcard, which uses only its Vec; the notice is about another type"
ACCEPTED = {f"RUSTSEC-2026-{n:04}": HEAPLESS for n in range(574, 583)}


def version(text):
    core, _, pre = text.split("+")[0].partition("-")
    numbers = ([int(n) for n in core.split(".")] + [0, 0])[:3]
    return (*numbers, 0 if pre else 1, pre)


def fits(have, requirement):
    """Whether a version fits one requirement such as ">= 1.2, < 2" (Cargo's rules for ^ and ~)."""
    a = version(have)
    for part in requirement.split(","):
        match = re.fullmatch(r"\s*(>=|<=|>|<|=|\^|~)?\s*([0-9][\w.\-+]*)\s*", part)
        if not match:
            raise ValueError(f"can't read the requirement {requirement!r}")
        sign, text = match.group(1) or "^", match.group(2)
        b = version(text)
        if sign == ">=":
            good = a >= b
        elif sign == "<=":
            good = a <= b
        elif sign == ">":
            good = a > b
        elif sign == "<":
            good = a < b
        elif sign == "=":
            good = a == b
        else:
            named = text.count(".") + 1
            same = min(2, named) if sign == "~" else next((i + 1 for i in range(3) if b[i] > 0), named)
            good = a >= b and a[:same] == b[:same]
        if not good:
            return False
    return True


def reaches(have, fixed):
    """Whether a version is at or past the newest one a notice calls fixed: its range may have no end (">= 1.4.2")."""
    named = re.findall(r"\d+(?:\.\d+)*", fixed or "")
    return bool(named) and version(have) >= max(version(n) for n in named)


def rustsec(folder, name, have):
    for file in sorted((folder / "crates" / name).glob("*.md")):
        match = re.match(r"```toml\n(.*?)\n```\n(.*)", file.read_text(encoding="utf-8"), re.S)
        notice = tomllib.loads(match.group(1))
        about, versions = notice["advisory"], notice.get("versions", {})
        # "Nobody looks after it any more" is no hole.
        if about.get("withdrawn") or about.get("informational") in ("unmaintained", "notice"):
            continue
        if any(fits(have, r) for r in versions.get("patched", []) + versions.get("unaffected", [])):
            continue
        title = re.search(r"^# (.*)", match.group(2), re.M)
        yield about["id"], title.group(1) if title else "", versions.get("patched")


def repositories(folder):
    notices = []
    for file in sorted(folder.glob("*.json")):
        answer = json.loads(file.read_text(encoding="utf-8"))
        if not isinstance(answer, list):
            raise ValueError(f"{file.name}: not a list of notices")
        for notice in answer:
            for part in notice["vulnerabilities"] or []:
                if part["package"]["ecosystem"] == "rust" and not notice.get("withdrawn_at"):
                    notices.append((notice["ghsa_id"], notice["summary"], part["package"]["name"], part["vulnerable_version_range"], part["patched_versions"]))
    return notices


def main(database, folder, *locks):
    database, folder = pathlib.Path(database), pathlib.Path(folder)
    if not (database / "crates").is_dir() or not any(folder.glob("*.json")) or not locks:
        raise ValueError("the notices or the lock files are missing")
    published, holes = repositories(folder), 0
    for lock in locks:
        packages = sorted({(p["name"], p["version"]) for p in tomllib.loads(pathlib.Path(lock).read_text(encoding="utf-8"))["package"]})
        print(f"{lock}: {len(packages)} libraries")
        for name, have in packages:
            found = list(rustsec(database, name, have))
            found += [(i, title, fixed) for i, title, about, bad, fixed in published if about == name and fits(have, bad) and not reaches(have, fixed)]
            for notice, title, fixed in found:
                accepted = ACCEPTED.get(notice)
                holes += not accepted
                print(f"  {'accepted' if accepted else 'HOLE'}: {name} {have}: {notice} {title} (fixed in {fixed or '-'}){': ' + accepted if accepted else ''}")
    print(f"{holes} holes" if holes else "PASS: no known holes")
    return 1 if holes else 0


if __name__ == "__main__":
    try:
        sys.exit(main(*sys.argv[1:]))
    except (ValueError, KeyError, TypeError, OSError, AttributeError) as error:
        print(f"known-holes: {error!r}", file=sys.stderr)
        sys.exit(2)
