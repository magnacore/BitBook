#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Checks the box as its host uses it (TODO 5.10b): builds the image, starts it with docker-compose.yml, lets a guest (a
# second container, "Asha") join and post, and looks at what the box holds, also after a restart. Needs Docker with
# Compose. It uses a project and names of its own, so a real box on the same computer isn't touched, and removes only
# what it made. The devices talk to each other only: no DHT, no mDNS, no relay.
set -euo pipefail
cd "$(dirname "$0")"

PROJECT="bitbook-box-check"
GUEST="${PROJECT}-guest"
WORK="$(mktemp -d)"
SECRET="The key is under the blue pot"

step() { printf '\n== %s\n' "$*"; }
fail() { printf 'FAILED: %s\n' "$*" >&2; exit 1; }
compose() { docker compose -p "${PROJECT}" "$@"; }
box() { compose exec -T box "$@" < /dev/null; }
guest() { docker exec -i "${GUEST}" "$@"; }
asha() { guest bitbook -f /data/asha "$@"; }

cleanup() {
    status=$?
    if [ "${status}" -ne 0 ]; then
        step "The box's log"; compose logs --tail 60 box || true
        step "The guest's log"; docker logs --tail 40 "${GUEST}" || true
    fi
    docker rm -f "${GUEST}" > /dev/null 2>&1 || true
    compose down -v > /dev/null 2>&1 || true
    rm -rf "${WORK}"
}
trap cleanup EXIT

# wait_for <seconds> <what> <command...>: until the command succeeds.
wait_for() {
    local left="$1" what="$2"
    shift 2
    until "$@" > /dev/null 2>&1; do
        left=$((left - 1))
        [ "${left}" -gt 0 ] || fail "${what} never happened"
        sleep 1
    done
}
lists() { grep -Eq "$1" <<< "$(box bitbook box list)"; }
copies() { box sh -c 'find /box/places/Asha/feeds/mirror-* -type f | wc -l' | tr -d '\r'; }
has_more_copies_than() { [ "$(copies)" -gt "$1" ]; }

step "Build and start the box"
compose up -d --build
wait_for 60 "an answer from the box" lists "Nobody yet"
[ "$(box id -u | tr -d '\r')" != "0" ] || fail "the box runs as root"
for quiet in "network.dht false" "network.dht_publish false" "network.dht_public_bootstrap false" "network.mdns off"; do
    # shellcheck disable=SC2086 # a key and its value
    box bitbook box config set ${quiet}
done

step "A guest's own computer"
docker run -d --name "${GUEST}" --network host --init --tmpfs /data:uid=1654,gid=1654,mode=0700 \
    --tmpfs /run/bitbook:uid=1654,gid=1654,mode=0700 --entrypoint bitbookd bitbook-box --folder /data/asha > /dev/null
wait_for 60 "an answer from the guest's daemon" asha status
for quiet in "network.dht false" "network.dht_publish false" "network.dht_public_bootstrap false" "network.mdns off"; do
    # shellcheck disable=SC2086
    asha config set ${quiet} < /dev/null
done
printf 'one two three four\none two three four\n' | asha init --name Asha --device-name Laptop > /dev/null
asha post "${SECRET}" < /dev/null > /dev/null

step "The guest joins the box"
mkfifo "${WORK}/host"
exec 3<> "${WORK}/host"
compose exec -T box bitbook box add Asha < "${WORK}/host" > "${WORK}/add.log" 2>&1 &
adding=$!
wait_for 60 "a pairing code" grep -aq 'bitbook:pair?' "${WORK}/add.log"
link="$(grep -ao 'bitbook:pair?[^[:space:]]*' "${WORK}/add.log" | head -1)"
printf 'y\none two three four\n' | asha devices pair "${link}" --storage > "${WORK}/pair.log" 2>&1 &
pairing=$!
wait_for 60 "the six digits on the box" grep -aq '^Code: ' "${WORK}/add.log"
wait_for 60 "the six digits at the guest's" grep -aq '^Code: ' "${WORK}/pair.log"
digits() { grep -a '^Code: ' "$1" | tr -d '\r'; }
[ "$(digits "${WORK}/add.log")" = "$(digits "${WORK}/pair.log")" ] || fail "the two show different digits"
echo y >&3
wait "${pairing}" || { cat "${WORK}/pair.log"; fail "the guest couldn't add the device"; }
wait "${adding}" || { cat "${WORK}/add.log"; fail "bitbook box add failed"; }
tail -1 "${WORK}/add.log"

step "Copies arrive, and the box can't read them"
wait_for 90 "a copy on the box" has_more_copies_than 0
wait_for 30 "the guest in the list" lists 'Asha +running, encrypted copies'
box bitbook box list
if box grep -rqa "${SECRET}" /box; then fail "the box holds a readable post"; fi

step "It comes back by itself after a restart, and copies what's new"
compose restart box
wait_for 90 "the guest's device running again" lists 'Asha +running, encrypted copies'
before="$(copies)"
asha post "Written after the restart" < /dev/null > /dev/null
wait_for 120 "a copy of the new post" has_more_copies_than "${before}"

step "It stops cleanly, and an updated box (a new container) is still the same computer"
kept="$(copies)"
compose stop box
[ "$(docker inspect -f '{{.State.ExitCode}}' "$(compose ps -aq box)")" = "0" ] || fail "the box didn't stop cleanly"
compose down
compose up -d box
wait_for 90 "the guest's device after an update" lists 'Asha +running, encrypted copies'
[ "$(copies)" -ge "${kept}" ] || fail "copies are gone"
grep -q "Revoke" <<< "$(box bitbook box remove Asha)" || fail "bitbook box remove failed"
box sh -c 'ls -d /box/removed/Asha-*' > /dev/null || fail "the removed place's folder isn't kept"

printf '\nPASS (%s)\n' "$(uname -m)"
