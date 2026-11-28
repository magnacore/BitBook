# SPDX-License-Identifier: GPL-3.0-or-later
#
# iroh-relay 1.2.0 (the version BitBook pins, AGENTS.md invariant 9), built from its published source.
FROM rust:1.97-slim-trixie AS build
RUN cargo install iroh-relay --version =1.2.0 --features server --locked --root /out

FROM debian:trixie-slim
RUN apt-get update \
    && apt-get install --no-install-recommends -y ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    && useradd --system --home-dir /var/lib/iroh-relay iroh-relay \
    && mkdir -p /var/lib/iroh-relay && chown iroh-relay /var/lib/iroh-relay
COPY --from=build /out/bin/iroh-relay /usr/local/bin/iroh-relay
USER iroh-relay
WORKDIR /var/lib/iroh-relay
ENTRYPOINT ["/usr/local/bin/iroh-relay", "--config-path", "/etc/iroh-relay/relay.toml"]
