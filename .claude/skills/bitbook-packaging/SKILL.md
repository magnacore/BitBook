---
name: bitbook-packaging
description: How BitBook's Linux packages are built and checked (packaging/linux, ./build.sh package) — the .deb on a private .NET runtime, the smoke test that runs it without installing, the AppImage's runtime file — and the traps already hit (lock files and RIDs, socket path length, dpkg-shlibdeps and private libraries, sed delimiters, appimagetool downloading). Use before changing packaging/, the programs' runtime dependencies, or how the daemon, sidecar or plugins are found.
---

# BitBook packaging (Linux)

Contract: [packaging/AGENTS.md](../../../packaging/AGENTS.md). Build and check: `./build.sh package` (set `BITBOOK_VERSION`; each version gets a new `artifacts/linux/<version>/`, and the script stops if it exists: nothing is deleted). For testers: `./build.sh tester [--publish]` (`packaging/tester-release.sh`): next `0.0.0~testN`, guide, checksum, older builds cleared; `--publish` makes it the GitHub pre-release `testN` (from a clean, pushed `develop`) and deletes older test pre-releases.

## How it fits together

- All four programs (`BitBook.Desktop`, `bitbook`, `bitbookd`, `bitbook-net`) share `/usr/lib/bitbook` (the desktop one isn't called `BitBook`: macOS and Windows file systems ignore case, so it would collide with `bitbook`; CI's first Mac build found it), because each finds the next beside itself: the GUI's `DaemonLauncher` looks for `bitbookd` next to the app, the daemon for `bitbook-net` (`DaemonOptions.FromArgs`).
- A private runtime sits in `/usr/lib/bitbook/dotnet` (host, `fxr`, `Microsoft.NETCore.App`, `Microsoft.AspNetCore.App`, copied from the SDK's runtime). The programs are published with `-p:AppHostRelativeDotNet=dotnet`, so their apphost looks only there. Plugins need the same: `PluginManager.Dotnet()` derives the `dotnet` host from the daemon's runtime folder, which a self-contained publish would break.
- `/usr/bin` holds relative symlinks; the apphost resolves its real path, so `AppRelative` still works through them.

- libmpv and FFmpeg: `packaging/media/fetch.sh <target>` puts GitHub's build in `artifacts/media/<target>/`, and `add.sh` copies it beside the programs (AppImage, Windows, macOS; never the `.deb`). Editing `media/build.sh`, `sources.txt` or `requirements.txt` changes the set's ID, so the change must be on `develop` and built there before `fetch.sh` finds it; move the old set in `artifacts/media/` away first.

## Traps already hit

- **Publishing with `-r linux-x64` rewrites the lock files** (they have no RID sections). Publish portable and framework-dependent with `-p:RestoreLockedMode=true`, then copy only `runtimes/linux-x64`, `linux` and `unix` native files.
- **Unix socket paths are limited to 108 bytes.** The smoke test's `XDG_RUNTIME_DIR` deep under `artifacts/` crashed the daemon at start (`ListenUnixSocket`); it now uses a short `artifacts/.run/<id>/`, as the test suite uses `tests/.run/`.
- **`dpkg-shlibdeps` needs the package's `DEBIAN/` folder and `-l<dir>` for private libraries**, or it stops at the runtime's own `.so` files. Leave out `libcoreclrtraceptprovider.so`: it needs `liblttng-ust`, and .NET loads it only where LTTng exists. What's opened by name (ICU, OpenSSL by .NET; X11, ICE, SM by Avalonia) never shows up there: list it by hand.
- **`Depends` alternatives contain `|`**: substitute them with `sed "s#…#…#"`, not `s|…|…|`.
- **The newer `appimagetool` downloads its runtime from GitHub** unless `--runtime-file` is given. That's data leaving the machine: the script builds an AppImage only when `APPIMAGE_RUNTIME` names a local file whose hash is in `appimage-runtime.sha256` (release `20251108`; the file is in `artifacts/appimage-runtime/`).
- **Checking an AppImage without mounting it:** `--appimage-extract` (into the current folder, as `squashfs-root`), and `APPIMAGE_EXTRACT_AND_RUN=1 TMPDIR=<folder>` to run it through `AppRun` with no FUSE mount.
- **A program killed by a signal makes bash print "Aborted"**, even inside `( … ) 2>/dev/null`: run it in `bash -c '…' 2>/dev/null` instead.
- **An AppImage's mount lasts only while `AppRun` runs**, but the daemon must outlive the window: `AppRun` starts the daemon, runs the app, then waits for the daemon.
- **The desktop app can't be opened in a check** (it would show a window). Started with no `DISPLAY` or `WAYLAND_DISPLAY`, it must fail at Avalonia's `XOpenDisplay`: that proves the runtime and the assemblies load.
- **No apostrophe inside `python3 -c '…'`**, not even in a comment: it ends the command. This broke the Mac and Windows packages once, after the push (TODO 5.45a), because nothing but a package build runs `third-party-notices.sh`. `build.sh` now checks every script's syntax (`check_scripts`), but a change under `packaging/` is only proven by `./build.sh package`, **before** the merge.
- Bash heredocs inside Python heredocs: give the outer one a distinct marker (`<<'PYEOF'`), or an inner `EOF` ends it.
- **`… | head -n 1` can stop a script without a message** under `set -o pipefail`: `head` closes the pipe, the writer gets SIGPIPE, and the exit code is 141. Use `read -r first < <(…)`.
- **On macOS, check and sign the bundle's programs as copies outside it**: inside `Contents/MacOS`, `codesign` judges the main program (`CFBundleExecutable`) as the whole bundle and fails on the unsigned `.dll` files beside it.
- **`APPIMAGE_RUNTIME` names the file** (`artifacts/appimage-runtime/20251108/runtime-x86_64`), not its folder.
- **Bash can't pass a `readonly` variable on under its own name** (`readonly ZIP=…; ZIP="${ZIP}" pwsh …` stops with "readonly variable"), and `bash -n` doesn't notice. Give the program's variable another name.
- **`.cmd`, `.bat` and `.ps1` files already have CRLF in a checkout** (`.gitattributes`): strip `\r` before adding it, or the lines end in two.
- **`gh run download --dir .` refuses** ("would result in path traversal"): give an absolute folder.
- **`set -e` does nothing inside a condition**, not even in a subshell: `if ! ( cd x; make ); then` goes on after a failed `cd`. Run the subshell on its own line and look at `$?` with `set +e` around it.
