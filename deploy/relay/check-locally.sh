#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Checks relay.toml against a real iroh-relay binary on this machine (TODO 5.9), without a domain and without contacting
# anyone: a copy of the configuration with only the addresses (local, high ports) and the certificate (self-signed for
# localhost instead of Let's Encrypt) changed. It passes when the relay starts on it, serves its page over HTTPS, opens
# its QUIC address-discovery port, and runs no metrics server. Run it after changing relay.toml or the pinned version.
#
# Build the binary first (inside the repository):
#   cargo install iroh-relay --version =1.2.0 --features server --locked --root artifacts/iroh-relay \
#       --target-dir artifacts/iroh-relay/target
# Usage: deploy/relay/check-locally.sh [<iroh-relay binary>]   (default: artifacts/iroh-relay/bin/iroh-relay)
# Nothing is deleted: the check's folder stays in artifacts/ (remove it yourself).
set -euo pipefail

readonly REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
readonly RELAY="$(readlink -f "${1:-${REPO_ROOT}/artifacts/iroh-relay/bin/iroh-relay}")"
readonly CHECK="${REPO_ROOT}/artifacts/relay-check-$(date +%Y%m%d-%H%M%S)"
fail() { printf 'check-locally: FAIL: %s\n' "$*" >&2; exit 1; }
[[ -x "${RELAY}" ]] || fail "no iroh-relay binary at ${RELAY} (see the build line at the top)"
[[ ! -e "${CHECK}" ]] || fail "${CHECK} exists already"
mkdir -p "${CHECK}/certs"

python3 -I - "${REPO_ROOT}/deploy/relay/relay.toml" "${CHECK}" <<'PYEOF'
import sys, tomllib
source, check = sys.argv[1], sys.argv[2]
text = open(source).read()
tomllib.loads(text)
for old, new in [
    ('http_bind_addr = "[::]:80"', 'http_bind_addr = "127.0.0.1:18080"'),
    ('cert_mode = "LetsEncrypt"', 'cert_mode = "Manual"\nhttps_bind_addr = "127.0.0.1:18443"\nquic_bind_addr = "127.0.0.1:17842"'),
    ('hostname = "relay.example.org"', 'hostname = "localhost"'),
    ('cert_dir = "/var/lib/iroh-relay"', f'cert_dir = "{check}/certs"'),
]:
    if text.count(old) != 1:
        sys.exit(f"relay.toml changed shape: expected one line {old!r}")
    text = text.replace(old, new)
open(f"{check}/relay.toml", "w").write(text)
PYEOF
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 1 -subj "/CN=localhost" \
    -addext "subjectAltName=DNS:localhost" -keyout "${CHECK}/certs/default.key" -out "${CHECK}/certs/default.crt" 2>/dev/null

(cd "${CHECK}" && exec "${RELAY}" --config-path "${CHECK}/relay.toml" > "${CHECK}/relay.log" 2>&1) &
relay=$!
trap 'kill "${relay}" 2>/dev/null || true' EXIT
page=""
for _ in $(seq 1 20); do
    kill -0 "${relay}" 2>/dev/null || fail "the relay exited: $(head -c 600 "${CHECK}/relay.log")"
    page="$(curl -sk -m 2 https://127.0.0.1:18443/ || true)"
    [[ "${page}" == *"<h1>Iroh Relay</h1>"* ]] && break
    sleep 1
done
[[ "${page}" == *"<h1>Iroh Relay</h1>"* ]] || fail "no relay page over HTTPS"
sockets="$(ss -ltnup 2>/dev/null | grep "pid=${relay}," || true)"
grep -q "udp .*127.0.0.1:17842" <<< "${sockets}" || fail "no QUIC address-discovery port: ${sockets}"
! grep -q ":9090 " <<< "${sockets}" || fail "a metrics server runs"
kill -TERM "${relay}"
wait "${relay}" 2>/dev/null || true
trap - EXIT
echo "PASS: $("${RELAY}" --version) accepts relay.toml (${CHECK})"
