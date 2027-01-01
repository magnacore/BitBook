# SPDX-License-Identifier: GPL-3.0-or-later
#
# A BitBook box (TODO 5.10b): the daemon, the command line and the networking sidecar, built from this repository. Works on
# 64-bit Intel/AMD and ARM (a Raspberry Pi 4 or 5 with a 64-bit system). Built from the repository's root, see
# docker-compose.yml. Building downloads the base images, .NET packages and Rust crates; the finished box contacts nobody
# but its friends' devices and what its settings name.

# Debian 12's C library is older than the last stage's, so the sidecar runs there.
FROM rust:1.97-slim-bookworm AS sidecar
RUN apt-get update && apt-get install --no-install-recommends -y protobuf-compiler
WORKDIR /src
COPY native/bitbook-net native/bitbook-net
COPY src/BitBook.Contracts/Protos src/BitBook.Contracts/Protos
RUN cargo build --manifest-path native/bitbook-net/Cargo.toml --release --locked

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS programs
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
WORKDIR /src
COPY . .
RUN for project in BitBook.Daemon BitBook.Cli; do \
        dotnet publish "src/${project}" -c Release --no-self-contained -p:RestoreLockedMode=true -p:DebugType=none -o "/out/${project}" || exit 1; \
    done \
    && mkdir /programs && cp -r /out/BitBook.Daemon/. /out/BitBook.Cli/. /programs/ \
    && find /programs/runtimes -mindepth 1 -maxdepth 1 ! -name 'linux*' ! -name unix -exec rm -rf {} +

FROM mcr.microsoft.com/dotnet/aspnet:10.0
COPY --from=programs /programs /opt/bitbook
COPY --from=sidecar /src/native/bitbook-net/target/release/bitbook-net /opt/bitbook/bitbook-net
RUN ln -s /opt/bitbook/bitbook /opt/bitbook/bitbookd /usr/local/bin/ \
    && install -d -m 0700 -o app -g app /box /home/app/.config /home/app/.config/bitbook
# `docker compose exec box bitbook box …` finds the running box through these.
ENV BITBOOK_BOX=/box XDG_RUNTIME_DIR=/run/bitbook DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_EnableDiagnostics=0
USER app
# The second holds only the mark that says which computer this is (SPEC §3.4): apart from the box, so a copy of the box
# started elsewhere is noticed (SPEC §3.7), and kept, so an updated container is still the same computer.
VOLUME ["/box", "/home/app/.config/bitbook"]
ENTRYPOINT ["bitbookd", "--box", "/box"]
