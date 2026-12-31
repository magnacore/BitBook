# packaging/AGENTS.md

Child DOX contract for BitBook's installers and packages (TODO 5.7). Read the root [AGENTS.md](../AGENTS.md) first.

## Purpose

Turn the built programs into what users install: per platform, the desktop app, the CLI, the daemon with its background service, the networking sidecar and the media libraries. `linux/` is built and checked here; `macos/`, `windows/` and the media libraries only on CI. Their installers (MSI, DMG) are still to come (5.7).

## Ownership

- `macos/build-app.sh`, `macos/smoke-test.sh`, `macos/Info.plist.in` (TODO 5.7d): an Apple Silicon `BitBook.app` for testers, laid out like the Linux package in `Contents/MacOS`, each program and library signed (as a copy outside the bundle: inside it `codesign` judges the main program as the whole bundle), ad-hoc where it had no signature, the bundle itself unsealed (a real signature needs TODO 5.8), zipped with `ditto`; checked on CI's Mac by `.github/workflows/packages.yml`, which keeps the zip as a workflow artifact. The bundle ID `io.github.magnacore.BitBook` is provisional (the owner's choice, with Flatpak's, 5.7c).
- `windows/build-zip.sh`, `windows/smoke-test.ps1`, `windows/BitBook.cmd`, `windows/READ ME FIRST.txt` (TODO 5.7d): a zip for testers on 64-bit Windows: one folder with `BitBook.cmd` to start it, the programs in `app/` laid out like the Linux package, and `doc/`. Unsigned until TODO 5.8. Built in Git Bash and checked on CI's Windows by `.github/workflows/packages.yml`, which keeps the zip as a workflow artifact.
- `linux/build-packages.sh`: builds the `.deb`, and the AppImage when given the pinned runtime file, into `artifacts/linux/<version>/`.
- `tester-release.sh` (`./build.sh tester [--publish]`, TODO 5.20): the next test build `0.0.0~testN` from a clean commit (packages, smoke tests, the testers' guide, the AppImage's `.sha256`), then only the newest build is kept in `artifacts/`; with `--publish`, from a clean, pushed `develop`, it's the GitHub pre-release `testN` (the AppImage, the macOS app and the Windows zip that `packages.yml` built and checked for this version, their checksums, the guide; `BITBOOK_SKIP_MACOS=1` and `BITBOOK_SKIP_WINDOWS=1` leave one out) and the older `testK` pre-releases and tags are deleted, then `./build.sh clean` gives back the build's space (TODO 5.21).
- `linux/smoke-test.sh`: checks a built `.deb` or AppImage by unpacking and running it, never installing it.
- `linux/appimage-runtime.sha256`: the AppImage runtime the build accepts (release `20251108` of `github.com/AppImage/type2-runtime`, downloaded once with the owner's approval into `artifacts/appimage-runtime/`).
- `linux/third-party-notices.sh`: gathers the licenses of every bundled .NET package and Rust crate.
- `media/` (TODO 4.6b, 5.7): libmpv and FFmpeg, built by us for Linux, Windows and macOS. `sources.txt` pins every source to a commit; `build.sh` builds a set into `artifacts/media/<target>/` (`--id` prints what identifies the build: a hash of the script, the sources and the tools' versions); `check.sh` checks a set (nothing missing or extra, no Microsoft runtime, no libraries the system may lack, it runs); `add.sh` puts it into a package beside the programs, with its licenses; `fetch.sh` gets GitHub's build of this checkout's set, since the development machine has no nasm, meson or cmake. `.github/workflows/media.yml` builds the sets (kept in GitHub's cache under their ID) for `packages.yml` and `ci.yml`, whose tests run with them.
- `icons/`: the app's icon (TODO 5.22). `source.png` is the owner's picture; `make-icons.py` (Pillow) writes every size, `bitbook.ico` (Windows), `bitbook.icns` (macOS) and the app's own `src/BitBook.App/Assets/` from it.
- `linux/bitbook.desktop`, `linux/bitbookd.service`, `linux/AppRun`, `linux/deb/`: the files the packages carry.

## Local Contracts

- **Nothing is installed or deleted on the build machine.** Packages are checked by unpacking them into a new folder, with HOME inside it and the runtime directory in a short `artifacts/.run/<id>/` (the daemon's socket path must stay under 108 bytes). Every build goes into a new `artifacts/linux/<version>/` and stops if it exists. Only `tester-release.sh` deletes, at the owner's request (2026-12-19), and only generated files under `artifacts/` after the new build passed: older builds and guides, and the new build's working folders. `artifacts/appimage-runtime/` always stays.
- **Test builds are published as GitHub pre-releases only**, never committed: tags `testN` (not `vX.Y.Z`, which GitFlow keeps for releases on `main`), on a commit that's on `origin/develop`, and only the newest is kept. Publishing needs the owner's go-ahead each time it's run (it's public).
- **One folder, one private runtime.** All four programs (`BitBook.Desktop`, `bitbook`, `bitbookd`, `bitbook-net`: not `BitBook` beside `bitbook`, which macOS and Windows can't tell apart) live in `/usr/lib/bitbook` with a .NET runtime in its `dotnet/` subfolder, which they find next to themselves (`AppHostRelativeDotNet`). Plugins run on the daemon's runtime (`PluginManager.Dotnet`), so a system .NET is never needed. Programs publish portable and framework-dependent (no RID: the lock files stay as they are); only `linux-x64` native files are packaged, and a file two programs share must be byte-identical.
- **Nothing leaves the machine while packaging or checking**, outside the toolchains' own caches (invariant 7). The smoke test's folder has no DHT, mDNS or relays. `appimagetool` downloads its runtime unless `APPIMAGE_RUNTIME` names a local one, so without it the AppImage is skipped; a runtime whose hash isn't in `appimage-runtime.sha256` is refused. Moving to another runtime release is a deliberate change of that file.
- **Microsoft's C++ runtime is never bundled** (`VCRUNTIME140.dll`, `MSVCP140.dll`): the GPL's exception for system libraries ends where they're shipped with the program. The sidecar is linked with `+crt-static`; only libsodium's official `libsodium.dll` needs it, so `BitBook.cmd` points to Microsoft's download when it's missing. `build-zip.sh` fails if another part comes to need it: CI's Windows has it installed, so the smoke test can't notice.
- **The media libraries are ours and small on purpose.** Formats, decoders and filters are an allowlist in `media/build.sh`: what phones, cameras and BitBook itself write, and what `BitBook.Media.Mpv` and the daemon ask FFmpeg for. FFmpeg has no network protocols, so a file from a friend can't make it contact anyone. A daemon feature that needs another filter or format adds it there and to `check.sh`'s list. FFmpeg and mpv read files from friends: take their security releases soon, as a deliberate change of `sources.txt`.
- **Who gets which:** the AppImage, the Windows zip and the macOS app carry the set beside the programs, where the app finds libmpv and the daemon finds FFmpeg (`DaemonOptions.BundledFfmpeg`). The `.deb` doesn't: it recommends the distribution's `libmpv2` and `ffmpeg`, which get their security updates with the system.
- **Licenses travel with the binaries:** the runtime's `LICENSE.txt` and `ThirdPartyNotices.txt`, `third-party/` with every package's and crate's license files and an `INDEX.txt`, and the DEP-5 `copyright` file.
- **One icon, one source:** every icon comes from `icons/source.png` through `icons/make-icons.py`; change the picture or the script, run it, and commit what it writes. At 16–32 px the book is brought closer, since the whole picture is unreadable there. The window's `WmClass` (`Program.cs`) must equal the desktop entry's `StartupWMClass`, or the taskbar shows a blank icon.
- The `.deb`'s Maintainer is a placeholder (`maintainers@bitbook.invalid`) until the project has an address: set `BITBOOK_MAINTAINER` for a real release.

## Work Guidance

- Check every change with `./build.sh package` (builds, then smoke-tests the `.deb`), `desktop-file-validate linux/bitbook.desktop`, and `systemd-analyze --user verify` on the unit (with its `ExecStart` pointed at an existing file).
- New runtime dependencies of the programs: native ones appear in the `.deb`'s `Depends` through `dpkg-shlibdeps`; libraries .NET opens by name (ICU, OpenSSL) are listed by hand in `build-packages.sh`; optional helpers (the distribution's libmpv and FFmpeg, bubblewrap, secret-tool) are `Recommends` in `deb/control.in`.

## Verification

- `./build.sh package` (`linux/build-packages.sh`, then `linux/smoke-test.sh` on the `.deb`, and on the AppImage when `APPIMAGE_RUNTIME` is set, which needs the Linux media set: `media/fetch.sh` runs first and needs `gh`). The smoke tests of all three packages that carry the set make a picture with the package's FFmpeg, set a profile photo through the daemon and load libmpv. `./build.sh tester` runs it too, then the guide. The AppImage's check runs it unpacked and through its runtime's extract-and-run mode, with no FUSE mount; a real mount was checked by hand once (2026-11-28).

## Child DOX Index

None.
