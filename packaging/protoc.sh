#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
# Prints the path of the protoc that Rust's build needs (PROTOC), from the Grpc.Tools package the C# build uses: one
# version for both, and `dotnet restore --locked-mode` checked its hash against the lock files. GitHub's Windows and Mac
# machines use it, instead of whatever a package manager serves that day (TODO 5.43). Restore the solution first.
set -euo pipefail

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
version="$(sed -n 's/.*Include="Grpc.Tools" Version="\([^"]*\)".*/\1/p' "${repo}/Directory.Packages.props")"
packages="$(dotnet nuget locals global-packages --list | sed 's/^global-packages: //' | tr -d '\r')"
case "$(uname -s)" in
    Darwin) tool=macosx_universal/protoc ;;
    Linux) tool="linux_$([[ "$(uname -m)" == aarch64 ]] && echo arm64 || echo x64)/protoc" ;;
    *) tool=windows_x64/protoc.exe ;;
esac

if [[ "${tool}" == windows* ]]; then packages="$(cygpath -m "${packages}")"; fi
protoc="${packages%/}/grpc.tools/${version}/tools/${tool}"
[[ -n "${version}" && -f "${protoc}" ]] || { echo "No protoc at ${protoc}: run dotnet restore first." >&2; exit 1; }
"${protoc}" --version >&2
echo "${protoc}"
