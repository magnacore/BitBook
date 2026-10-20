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
# mDNS (TODO 2.2, SPEC §10.1): in the default `trusted` mode on an untrusted network, the node may send
# mDNS queries (browsing) but never an mDNS response (announcing its endpoint ID). With
# BITBOOK_V2_MDNS=always the same check must find responses: that's this check's own control.
#
# Usage:   native/bitbook-net/tests/v2_trace.sh [seconds]      (default 600; the TODO plan is 86400)
#          BITBOOK_V2_MDNS=always native/bitbook-net/tests/v2_trace.sh 60   the mDNS control run
#          ANALYZE_ONLY=1 native/bitbook-net/tests/v2_trace.sh  re-analyses the last target/v2/trace.log
# Needs:   strace (TODO software table #1) and python3 (decodes DNS names). Override the strace path
#          with STRACE=/path/to/strace.
set -euo pipefail

readonly SECS="${1:-600}"
readonly HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
readonly STRACE="${STRACE:-/opt/anaconda3/envs/bitbook-tools/bin/strace}"
readonly RUST_BIN="${RUST_BIN:-/opt/anaconda3/envs/rustvenv/bin}"
readonly OUT="${HERE}/target/v2"
export PATH="${RUST_BIN}:${PATH}"

readonly N0_DOMAINS='iroh\.link|iroh\.network|iroh\.computer|n0\.computer'
readonly BOOTSTRAP_HOSTS="router.bittorrent.com dht.transmissionbt.com dht.libtorrent.org relay.pkarr.org"

if [[ "${ANALYZE_ONLY:-0}" != "1" ]]; then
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
elif [[ ! -s "${OUT}/trace.log" ]]; then
    printf 'error: ANALYZE_ONLY=1 but %s/trace.log is missing.\n' "${OUT}" >&2
    exit 1
fi

# Every destination IP seen in socket calls.
grep -o -E 'inet_addr\("[0-9.]+"\)|inet_pton\(AF_INET6, "[0-9a-f:.]+"' "${OUT}/trace.log" \
    | sed -E 's/inet_addr\("([0-9.]+)"\)/\1/; s/inet_pton\(AF_INET6, "([^"]+)"/\1/' \
    | sort -u > "${OUT}/destinations.txt"

# Every DNS query name (unicast DNS and mDNS), decoded from ALL send payloads. glibc sends queries
# with sendmmsg on a socket already connect()ed to port 53, so the port isn't on the send line, and
# strace escapes label-length bytes in several forms (\6, \n, \33, or a printable character).
python3 - "${OUT}/trace.log" > "${OUT}/dns-queries.txt" <<'PY'
import re, sys
ESC = {"n": 10, "t": 9, "v": 11, "f": 12, "r": 13, "\\": 92, '"': 34}
def unescape(s):
    out, i = bytearray(), 0
    while i < len(s):
        if s[i] == "\\" and i + 1 < len(s):
            m = re.match(r"[0-7]{1,3}", s[i + 1:])
            if m:
                out.append(int(m.group(), 8)); i += 1 + len(m.group()); continue
            if s[i + 1] == "x" and re.match(r"[0-9a-fA-F]{2}", s[i + 2:i + 4]):
                out.append(int(s[i + 2:i + 4], 16)); i += 4; continue
            out.append(ESC.get(s[i + 1], ord(s[i + 1]))); i += 2; continue
        out.append(ord(s[i]) & 0xFF); i += 1
    return bytes(out)
def qname(b):
    if len(b) < 17: return None
    qd = int.from_bytes(b[4:6], "big")
    if qd == 0 or qd > 8 or b[2] & 0x80: return None   # not a query
    labels, i = [], 12
    while i < len(b) and b[i] != 0:
        n = b[i]
        if n > 63 or i + 1 + n > len(b): return None
        label = b[i + 1:i + 1 + n]
        if not re.fullmatch(rb"[A-Za-z0-9_-]+", label): return None
        labels.append(label.decode()); i += 1 + n
    return ".".join(labels).lower() if labels else None
names = set()
mdns = {"queries": 0, "responses": 0}
for line in open(sys.argv[1], errors="replace"):
    if not re.search(r"\b(sendto|sendmsg|sendmmsg)\(", line): continue
    to_mdns = bool(re.search(r'htons\(5353\)|224\.0\.0\.251|ff02::fb', line))
    for payload in re.findall(r'iov_base="((?:[^"\\]|\\.)*)"', line) + re.findall(r'^\S+ \S+ sendto\(\d+, "((?:[^"\\]|\\.)*)"', line):
        raw = unescape(payload)
        name = qname(raw)
        if name: names.add(name)
        if to_mdns and len(raw) >= 12:
            mdns["responses" if raw[2] & 0x80 else "queries"] += 1
print("\n".join(sorted(names)))
with open(sys.argv[1] + ".mdns", "w") as f:
    f.write(f"{mdns['queries']} {mdns['responses']}\n")
PY
read -r mdns_queries mdns_responses < "${OUT}/trace.log.mdns"
# Belt and braces: any n0 domain spelled with any label escaping anywhere in the raw trace.
raw_n0_hits="$(grep -c -E 'iroh(\\[0-9]{1,3}|\\[ntvfr]|[^a-z0-9])(link|network|computer)|n0(\\[0-9]{1,3}|\\[ntvfr]|[^a-z0-9])computer' "${OUT}/trace.log" || true)"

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
n0_dns_hits="$(( $(grep -c -E "${N0_DOMAINS}" "${OUT}/dns-queries.txt" || true) + raw_n0_hits ))"
control_hits="$(comm -12 "${OUT}/destinations.txt" "${OUT}/bootstrap-ips.txt" | wc -l)"
control_dns="$(grep -c -E 'bittorrent|transmissionbt|libtorrent|pkarr' "${OUT}/dns-queries.txt" || true)"

printf '\n==> V2 results (%s s)\n' "${SECS}"
printf '   distinct destinations: %s   DNS names queried: %s\n' \
    "$(wc -l < "${OUT}/destinations.txt")" "$(wc -l < "${OUT}/dns-queries.txt")"
printf '   n0 IP destinations: %s   n0 DNS queries: %s\n' "${n0_ip_hits}" "${n0_dns_hits}"
printf '   positive control (public DHT bootstrap) IP hits: %s   DNS hits: %s\n' "${control_hits}" "${control_dns}"
printf '   mDNS (%s mode) queries sent: %s   responses (announcements) sent: %s\n' "${BITBOOK_V2_MDNS:-trusted}" "${mdns_queries}" "${mdns_responses}"
printf '   raw files: %s\n' "${OUT}"

if [[ "${control_hits}" -eq 0 && "${control_dns}" -eq 0 ]]; then
    printf 'INVALID: the positive control was not detected, so the capture is not trustworthy.\n' >&2
    exit 2
fi
if [[ "${n0_ip_hits}" -ne 0 || "${n0_dns_hits}" -ne 0 ]]; then
    printf 'FAIL: n0-operated services were contacted.\n' >&2
    exit 1
fi
case "${BITBOOK_V2_MDNS:-trusted}" in
    always)
        if [[ "${mdns_responses}" -eq 0 ]]; then
            printf 'INVALID: mDNS control run, but no announcement was captured.\n' >&2
            exit 2
        fi ;;
    *)
        if [[ "${mdns_responses}" -ne 0 ]]; then
            printf 'FAIL: the node announced itself on mDNS on an untrusted network (SPEC §10.1).\n' >&2
            exit 1
        fi ;;
esac
printf 'PASS: no n0 traffic, no mDNS announcement unless allowed, and the controls prove the capture works.\n'
