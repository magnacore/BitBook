# deploy/AGENTS.md

Child DOX contract for BitBook's server-side recipes (TODO 5.9, 5.10). Read the root [AGENTS.md](../AGENTS.md) first.

## Purpose

What friends run for their circle, outside the BitBook app: `relay/` (a friend circle's relay, TODO 5.9) now; `node/` (the one-click friend-group node, TODO 5.10) later.

## Ownership

- `relay/`: `relay.toml` (iroh-relay's configuration), `Dockerfile` and `docker-compose.yml`, `iroh-relay.service` (systemd, without Docker), and `README.md` for the person running it.

## Local Contracts

- **The relay is iroh-relay at BitBook's pinned iroh version** (1.2.0, invariant 9), built from its published source. Moving it is part of the deliberate iroh upgrade, never on its own.
- **Configuration follows the pinned version's source** (`iroh-relay-<version>/src/main.rs`, `Config`): no guessed fields. Check a changed `relay.toml` against it.
- **Nothing central:** the recipes contact only Let's Encrypt and the devices that use the relay (invariant 7). Metrics stay off (`enable_metrics = false`): they'd publish usage on port 9090.
- **Access:** `everyone` with per-device rate limits. iroh-relay's `shared_token` puts the token in the relay URL, which BitBook's `network.relays` refuses (no query), so it isn't offered.
- **Written for the person running it:** README steps a careful non-developer can follow; anything technical is explained where it's used.

## Work Guidance

- Until 5.9's test by a non-developer on a real server, the README says the recipe hasn't run end to end. Replace that line only after such a run.

## Verification

- Syntax only on the development machine (no Docker, no server): `relay.toml` parses as TOML (`python3 -c "import tomllib; tomllib.load(open('deploy/relay/relay.toml','rb'))"`), `docker-compose.yml` as YAML, and `systemd-analyze verify` passes on `iroh-relay.service` with its `ExecStart` pointed at an existing file.

## Child DOX Index

None.
