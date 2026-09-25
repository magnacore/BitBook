#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# TODO V2: prove that a BitBook endpoint never contacts n0-operated services (SPEC §10.1, §17.2 item 7).
#
# It runs examples/v2_idle_node.rs under strace, records every connect/sendto/sendmsg destination
# and every DNS query name, and compares them with the n0 domains taken from iroh's own defaults.
#
# Positive control: joining the Mainline DHT contacts the public bootstrap servers
# (router.bittorrent.com, dht.transmissionbt.com, dht.libtorrent.org, relay.pkarr.org), so the
# harness MUST detect at least one of them. If it doesn't, the capture is broken and the result is
# invalid. That traffic is part of the protocol (SPEC §10.1), so no n0 service is contacted on purpose.
#
# Usage:   native/bitbook-net/tests/v2_trace.sh [seconds]      (default 600; the TODO plan is 86400)
# Needs:   strace (TODO software table #1). Override its path with STRACE=/path/to/strace.
set -euo pipefail

readonly SECS="${1:-600}"
readonly HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
readonly STRACE="${STRACE:-/opt/anaconda3/envs/bitbook-tools/bin/strace}"
readonly RUST_BIN="${RUST_BIN:-/opt/anaconda3/envs/rustvenv/bin}"
readonly OUT="${HERE}/target/v2"
export PATH="${RUST_BIN}:${PATH}"

readonly N0_DOMAINS='iroh\.link|iroh\.network|iroh\.computer|n0\.computer'
readonly BOOTSTRAP_HOSTS="router.bittorrent.com dht.transmissionbt.com dht.libtorrent.org relay.pkarr.org"

if [[ ! -x "${STRACE}" ]]; then
    printf 'error: strace not found at %s (TODO software table #1).\n' "${STRACE}" >&2
    exit 1
fi

mkdir -p "${OUT}"
cargo build --manifest-path "${HERE}/Cargo.toml" --release --locked --example v2_idle_node
readonly NODE="${HERE}/target/release/examples/v2_idle_node"

printf '==> Tracing the idle node for %s s\n' "${SECS}"
BITBOOK_V2_SECS="${SECS}" "${STRACE}" -f -tt -s 512 \
    -e trace=connect,sendto,sendmsg,sendmmsg \
    -o "${OUT}/trace.log" "${NODE}" || true

# Every destination IP seen in socket calls.
grep -o -E 'inet_addr\("[0-9.]+"\)|inet_pton\(AF_INET6, "[0-9a-f:.]+"' "${OUT}/trace.log" \
    | sed -E 's/inet_addr\("([0-9.]+)"\)/\1/; s/inet_pton\(AF_INET6, "([^"]+)"/\1/' \
    | sort -u > "${OUT}/destinations.txt"

# Every DNS query name: labels appear in sendto payloads to port 53 as \NNlabel sequences.
grep -E 'htons\(53\)' "${OUT}/trace.log" \
    | grep -o -E '(\\[0-9]{1,3}[a-z0-9-]+)+' \
    | sed -E 's/\\[0-9]{1,3}/./g; s/^\.//' \
    | sort -u > "${OUT}/dns-queries.txt" || true

# Resolve the n0 hosts and the bootstrap hosts to IPs for comparison.
: > "${OUT}/n0-ips.txt"
for host in use1-1.relay.n0.iroh.link usw1-1.relay.n0.iroh.link euc1-1.relay.n0.iroh.link \
            aps1-1.relay.n0.iroh.link dns.iroh.link staging-dns.iroh.link iroh.computer; do
    getent ahosts "${host}" 2>/dev/null | awk '{print $1}' >> "${OUT}/n0-ips.txt" || true
done
sort -u -o "${OUT}/n0-ips.txt" "${OUT}/n0-ips.txt"
: > "${OUT}/bootstrap-ips.txt"
for host in ${BOOTSTRAP_HOSTS}; do
    getent ahosts "${host}" 2>/dev/null | awk '{print $1}' >> "${OUT}/bootstrap-ips.txt" || true
done
sort -u -o "${OUT}/bootstrap-ips.txt" "${OUT}/bootstrap-ips.txt"

n0_ip_hits="$(comm -12 "${OUT}/destinations.txt" "${OUT}/n0-ips.txt" | wc -l)"
n0_dns_hits="$(grep -c -E "${N0_DOMAINS}" "${OUT}/dns-queries.txt" || true)"
control_hits="$(comm -12 "${OUT}/destinations.txt" "${OUT}/bootstrap-ips.txt" | wc -l)"
control_dns="$(grep -c -E 'bittorrent|transmissionbt|libtorrent|pkarr' "${OUT}/dns-queries.txt" || true)"

printf '\n==> V2 results (%s s)\n' "${SECS}"
printf '   distinct destinations: %s   DNS names queried: %s\n' \
    "$(wc -l < "${OUT}/destinations.txt")" "$(wc -l < "${OUT}/dns-queries.txt")"
printf '   n0 IP destinations: %s   n0 DNS queries: %s\n' "${n0_ip_hits}" "${n0_dns_hits}"
printf '   positive control (public DHT bootstrap) IP hits: %s   DNS hits: %s\n' "${control_hits}" "${control_dns}"
printf '   raw files: %s\n' "${OUT}"

if [[ "${control_hits}" -eq 0 && "${control_dns}" -eq 0 ]]; then
    printf 'INVALID: the positive control was not detected, so the capture is not trustworthy.\n' >&2
    exit 2
fi
if [[ "${n0_ip_hits}" -ne 0 || "${n0_dns_hits}" -ne 0 ]]; then
    printf 'FAIL: n0-operated services were contacted.\n' >&2
    exit 1
fi
printf 'PASS: no n0 traffic, and the control proves the capture works.\n'
