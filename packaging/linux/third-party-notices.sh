#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Collects the licenses of everything a package bundles (TODO 5.7; the macOS and Windows builds use it too): every NuGet package the published programs
# carry (from their *.deps.json, with the license files each package ships, or its nuspec's license expression) and
# every Rust crate in the sidecar (cargo metadata, with each crate's LICENSE*/COPYING* files). MIT, Apache-2.0 and BSD
# licenses ask for their notices to travel with the binaries. The .NET runtime's own notices are in dotnet/.
#
# Usage: third-party-notices.sh <folder of publish outputs> <output folder>
# CARGO_PLATFORM: the sidecar's target (default x86_64-unknown-linux-gnu; the macOS and Windows builds pass their own).
set -euo pipefail

readonly REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
readonly PUBLISH="$1"
readonly TARGET="$2"
readonly NUGET="${NUGET_PACKAGES:-${HOME}/.nuget/packages}"
mkdir -p "${TARGET}/nuget" "${TARGET}/cargo"
index="${TARGET}/INDEX.txt"
printf 'Third-party components bundled with BitBook, with their licenses (files in nuget/ and cargo/).\n\n' > "${index}"

# NuGet: package id and version from the deps.json "libraries" of type "package".
printf '== .NET packages ==\n' >> "${index}"
packages="$(python3 -I - "${PUBLISH}" <<'EOF' | sort -u
import json, pathlib, sys
sys.stdout.reconfigure(encoding="utf-8", newline="\n")  # On Windows too.
for deps in pathlib.Path(sys.argv[1]).glob("*/*.deps.json"):
    for key, library in json.loads(deps.read_text(encoding="utf-8")).get("libraries", {}).items():
        if library.get("type") == "package":
            name, version = key.split("/", 1)
            print(name.lower(), version)
EOF
)"
while read -r name version; do
    package="${NUGET}/${name}/${version}"
    [[ -d "${package}" ]] || { printf '%s %s: not in the NuGet cache\n' "${name}" "${version}" >> "${index}"; continue; }
    license="$(sed -n 's:.*<license type="expression">\(.*\)</license>.*:\1:p' "${package}/${name}.nuspec" 2>/dev/null | head -n 1)"
    copyright="$(sed -n 's:.*<copyright>\(.*\)</copyright>.*:\1:p' "${package}/${name}.nuspec" 2>/dev/null | head -n 1)"
    files="$(find "${package}" -maxdepth 1 -type f \( -iname 'license*' -o -iname 'licence*' -o -iname 'copying*' -o -iname 'notice*' -o -iname 'thirdpartynotices*' \))"
    if [[ -n "${files}" ]]; then
        mkdir -p "${TARGET}/nuget/${name}-${version}"
        while read -r file; do cp "${file}" "${TARGET}/nuget/${name}-${version}/"; done <<< "${files}"
    fi
    printf '%s %s: %s%s%s\n' "${name}" "${version}" "${license:-see nuget/${name}-${version}}" "${copyright:+; ${copyright}}" "${files:+ (files included)}" >> "${index}"
done <<< "${packages}"

# Cargo: every crate the sidecar's release build uses.
printf '\n== Rust crates (bitbook-net) ==\n' >> "${index}"
cargo metadata --manifest-path "${REPO_ROOT}/native/bitbook-net/Cargo.toml" --format-version 1 --locked --offline --filter-platform "${CARGO_PLATFORM:-x86_64-unknown-linux-gnu}" \
    | python3 -I -c '
import json, sys
sys.stdout.reconfigure(encoding="utf-8", newline="\n")  # On Windows too, where paths have backslashes.
meta = json.load(sys.stdin.buffer)
for p in meta["packages"]:
    if p["source"] or "/vendor/" in p["manifest_path"].replace("\\", "/"):  # All but our own crate; vendor/ has changed copies. (No apostrophes in here: one ends the command.)
        print(p["name"], p["version"], p.get("license") or "see files", p["manifest_path"].replace("\\", "/").rsplit("/", 1)[0], ", ".join(p.get("authors") or []), sep="\t")
' | sort -u | while IFS=$'\t' read -r name version license dir authors; do
    files="$(find "${dir}" -maxdepth 1 -type f \( -iname 'license*' -o -iname 'licence*' -o -iname 'copying*' -o -iname 'notice*' -o -iname 'unlicense*' \))"
    if [[ -n "${files}" ]]; then
        mkdir -p "${TARGET}/cargo/${name}-${version}"
        while read -r file; do cp "${file}" "${TARGET}/cargo/${name}-${version}/"; done <<< "${files}"
    fi
    printf '%s %s: %s%s%s\n' "${name}" "${version}" "${license}" "${authors:+; ${authors}}" "${files:+ (files included)}" >> "${index}"
done

# The standard texts of the licenses named above, for the components that name one without shipping its file.
mkdir -p "${TARGET}/licenses"
for text in Apache-2.0 BSD; do
    [[ -f "/usr/share/common-licenses/${text}" ]] && cp "/usr/share/common-licenses/${text}" "${TARGET}/licenses/${text}.txt"
done
cat > "${TARGET}/licenses/MIT.txt" <<'EOF'
MIT License

Copyright (c) <the holders named for the component in INDEX.txt>

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
EOF
printf '\nComponents without license files of their own are under the license named for them; its text is in\nlicenses/ (BSD.txt is the 3-clause text; the copyright holders are those named in this index).\n' >> "${index}"

# Artwork copied into the app (src/BitBook.App/Theme/Icons.axaml): no package carries it, so it's listed by hand. The
# Apache-2.0 text is the one a bundled crate ships.
printf '\n== Artwork ==\nMaterial Design Icons (pictogrammers.com), icon shapes: Apache-2.0; Copyright the Pictogrammers contributors (files in icons/)\n' >> "${index}"
# (Read, not `| head`: head closing the pipe early would stop the script, silently, under pipefail.)
apache=""
read -r apache < <(find "${TARGET}/cargo" -type f -iname 'LICENSE-APACHE*' | sort) || true
[[ -n "${apache}" ]] || { echo "no Apache-2.0 license text found for the icon set" >&2; exit 1; }
mkdir -p "${TARGET}/icons"
cp "${apache}" "${TARGET}/icons/LICENSE-APACHE-2.0"
