# Kiln-Ready Enshrouded Dedicated Server Container Image
# Base OS + SteamCMD + pinned GE-Proton Wine + kilnctl + Kiln server runtime.
# Enshrouded game files (app 2278520) are NEVER baked in; SteamCMD manages them inside /data.

# An update of this image should bring what is new and nothing else. So the parts go from the one that changes least to the one that is new
# every time, nothing lies in two layers, and a layer made of the same files is the same bytes again: each RUN gives whatever it touched one
# fixed time in place of the build's (UNTOUCHED). BuildKit's own way, SOURCE_DATE_EPOCH, is another time in every release. A layer counts as known only when all layers below it are the same.

ARG GE_PROTON_TAG=GE-Proton11-11
ARG GE_PROTON_ARCHIVE=GE-Proton11-11-x86_64.tar.gz
ARG GE_PROTON_SHA512=45721a7b625b2404d8896bb5e2a8b87fc9623a394873a6dd6b900c839681d5c01ec694ca00d003fc9c733c5f6c5648af8171985656f9fa47e20999fbebdbe235

FROM ubuntu:24.04 AS download
ARG GE_PROTON_TAG GE_PROTON_ARCHIVE GE_PROTON_SHA512
RUN set -eux; \
    apt-get update; \
    DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends ca-certificates curl; \
    curl -fsSL --retry 3 --retry-delay 2 \
      "https://github.com/GloriousEggroll/proton-ge-custom/releases/download/${GE_PROTON_TAG}/${GE_PROTON_ARCHIVE}" \
      -o /tmp/ge-proton.tar.gz; \
    printf '%s  %s\n' "$GE_PROTON_SHA512" /tmp/ge-proton.tar.gz | sha512sum -c -; \
    sha256sum /tmp/ge-proton.tar.gz

FROM ubuntu:24.04

ARG GE_PROTON_TAG
ARG STEAMCMD_URL=https://steamcdn-a.akamaihd.net/client/installer/steamcmd_linux.tar.gz

ARG KILN_CHANNEL=dev
ARG KILN_VERSION=latest
ARG KILN_FEED_URL=https://frostdev.io/kiln/status/feed.json
ARG KILN_DOWNLOADS_BASE=https://frostdev.io/kiln/downloads

LABEL org.opencontainers.image.title="Kiln Enshrouded Dedicated Server" \
      org.opencontainers.image.description="Kiln-ready Enshrouded dedicated server with coordinated SteamCMD/Kiln updates, mod sync, backups, and opt-in Kilnwarden" \
      org.opencontainers.image.url="https://frostdev.io/kiln" \
      org.opencontainers.image.source="https://github.com/Kiln-Team/kiln" \
      org.opencontainers.image.licenses="MIT"

ENV DEBIAN_FRONTEND=noninteractive \
    DATA_DIR=/data \
    SERVER_DIR=/data/server \
    MODS_DIR=/data/mods \
    CONFIG_DIR=/data/config \
    BACKUP_DIR=/data/backups \
    PREFIX_DIR=/data/prefix \
    STATE_DIR=/data/state \
    HOME=/data/state/home \
    XDG_CONFIG_HOME=/data/state/xdg/config \
    XDG_DATA_HOME=/data/state/xdg/data \
    XDG_CACHE_HOME=/data/state/xdg/cache \
    XDG_STATE_HOME=/data/state/xdg/state \
    PYTHONPATH=/opt/kiln/docker \
    KILN_CHANNEL=${KILN_CHANNEL} \
    KILN_VERSION=${KILN_VERSION} \
    STEAMCMD_PATH=/opt/steamcmd/steamcmd.sh \
    PROTON_DISABLE_LSTEAMCLIENT=1 \
    PUID=1000 \
    PGID=1000 \
    TZ=UTC

# The last command of a RUN: all that is as new as the build (also the folders where BuildKit hung a mount in) is dated 1 January 2026
ARG UNTOUCHED='find / -xdev \( -path /dev -o -path /proc -o -path /sys \) -prune -o -newermt "1 hour ago" \( -type l -o -writable \) -exec touch -h -d @1767225600 {} +'

# Pinned GE-Proton bundled Wine for headless Enshrouded + .NET 10 Kiln runtime.
# Enshrouded server runs headless with Graphics=null, so prune graphics-only DXVK/vkd3d-proton/NVAPI
# and Steam Proton launcher files while preserving core Wine, wineserver, share/wine, and mscoree.
RUN --mount=type=bind,from=download,source=/tmp/ge-proton.tar.gz,target=/tmp/ge-proton.tar.gz set -eux; \
    mkdir -p /usr/share/steam/compatibilitytools.d /opt/kiln; \
    tar -xzf /tmp/ge-proton.tar.gz -C /usr/share/steam/compatibilitytools.d; \
    wine_path=$(find /usr/share/steam/compatibilitytools.d -maxdepth 4 -type f -path '*/files/bin/wine' | head -n 1); \
    test -n "$wine_path"; \
    ge_dir=$(basename "$(dirname "$(dirname "$(dirname "$wine_path")")")"); \
    ge_root="/usr/share/steam/compatibilitytools.d/${ge_dir}"; \
    rm -rf \
      "$ge_root/proton" \
      "$ge_root/protonfixes" \
      "$ge_root/proton_3.7_tracked_files" \
      "$ge_root/__pycache__" \
      "$ge_root"/*.py \
      "$ge_root/files/lib/wine/dxvk" \
      "$ge_root/files/lib/wine/d7vk" \
      "$ge_root/files/lib/wine/vkd3d-proton" \
      "$ge_root/files/lib/wine/nvapi" \
      "$ge_root/files/lib/wine/nvidia-libs" \
      "$ge_root/files/lib/wine/igdext" \
      "$ge_root/files/lib/wine/discord-rpc-bridge" \
      "$ge_root/files/lib64/wine/dxvk" \
      "$ge_root/files/lib64/wine/d7vk" \
      "$ge_root/files/lib64/wine/vkd3d-proton" \
      "$ge_root/files/lib64/wine/nvapi" \
      "$ge_root/files/lib64/wine/nvidia-libs" \
      "$ge_root/files/lib64/wine/igdext" \
      "$ge_root/files/lib64/wine/discord-rpc-bridge" \
      "$ge_root/files/share/default_pfx" \
      "$ge_root/files/share/dxvk-nvapi-vkreflex-layer" \
      "$ge_root/files/share/fonts" \
      "$ge_root/files/share/low_latency_layer" \
      "$ge_root/files/share/openxr" \
      "$ge_root/files/share/pyroveil" \
      "$ge_root/files/share/steam-overlay-wayland" \
      "$ge_root/files/share/vkbasalt" \
      "$ge_root/files/share/xalia"; \
    test -x "$ge_root/files/bin/wine"; \
    test -x "$ge_root/files/bin/wineserver"; \
    test -f "$ge_root/files/lib/wine/x86_64-windows/mscoree.dll"; \
    printf 'ge:%s\n' "$ge_dir" > /opt/kiln/wine-spec; \
    test -f /usr/share/common-licenses/LGPL-2.1; \
    mkdir -p /usr/share/doc/ge-proton; \
    printf '%s\n' \
      "This image contains Wine from ${GE_PROTON_TAG}, unmodified; parts a server without graphics does not need are left out." \
      "Wine is under the GNU Lesser General Public License, version 2.1 or later (/usr/share/common-licenses/LGPL-2.1)." \
      "Its source, with the patches and how to build it: https://github.com/GloriousEggroll/proton-ge-custom/tree/${GE_PROTON_TAG}" \
      "GE-Proton's own licence files are in $ge_root." \
      > /usr/share/doc/ge-proton/README; \
    eval "$UNTOUCHED"

# The logs of the installation and ldconfig's cache (it holds inode numbers) go: they are other bytes at every build.
RUN set -eux; \
    dpkg --add-architecture i386; \
    apt-get update; \
    apt-get install -y --no-install-recommends \
      ca-certificates \
      curl \
      gosu \
      gzip \
      jq \
      openssl \
      procps \
      python3 \
      tar \
      tzdata \
      unzip \
      xz-utils \
      zstd \
      lib32gcc-s1 \
      lib32stdc++6 \
      libc6:i386 \
      libstdc++6:i386 \
      libgcc-s1:i386 \
      libdbus-1-3 \
      libfontconfig1 \
      libfreetype6 \
      libgl1 \
      libgnutls30t64 \
      libicu74 \
      libpulse0 \
      libvulkan1 \
      libx11-6 \
      libxcursor1 \
      libxext6 \
      libxfixes3 \
      libxi6 \
      libxrandr2 \
      libxrender1; \
    rm -rf /var/lib/apt/lists/* /var/log/apt/* /var/log/dpkg.log /var/log/alternatives.log /var/cache/ldconfig/aux-cache; \
    userdel -r ubuntu 2>/dev/null || true; \
    groupdel ubuntu 2>/dev/null || true; \
    eval "$UNTOUCHED"

# SteamCMD (app 2278520 is installed at container start into /data/server)
RUN set -eux; \
    mkdir -p /opt/steamcmd; \
    curl -fsSL --retry 3 --retry-delay 2 "$STEAMCMD_URL" -o /tmp/steamcmd.tar.gz; \
    sha256sum /tmp/steamcmd.tar.gz; \
    tar -xzf /tmp/steamcmd.tar.gz -C /opt/steamcmd; \
    rm -f /tmp/steamcmd.tar.gz; \
    chmod 0755 /opt/steamcmd/steamcmd.sh; \
    chown -R 1000:1000 /opt/steamcmd; \
    eval "$UNTOUCHED"

# Install kilnctl + Kiln server runtime bundle (from staged .artifacts or verified frostdev.io downloads)
RUN --mount=type=bind,source=.artifacts,target=/tmp/build-artifacts \
    --mount=type=bind,source=scripts/fetch-artifacts.sh,target=/tmp/fetch-artifacts.sh \
    set -eux; \
    KILN_CHANNEL="$KILN_CHANNEL" \
    KILN_VERSION="$KILN_VERSION" \
    KILN_FEED_URL="$KILN_FEED_URL" \
    KILN_DOWNLOADS_BASE="$KILN_DOWNLOADS_BASE" \
    KILNCTL_DEST=/opt/kiln/bin/kilnctl \
    ARTIFACTS_DIR=/tmp/build-artifacts \
    bash /tmp/fetch-artifacts.sh

# Install Kiln container manager package and CLI wrappers
COPY scripts/kiln_docker /opt/kiln/docker/kiln_docker
COPY scripts/_cli_env.sh /opt/kiln/docker/_cli_env.sh
COPY scripts/entrypoint.sh /usr/local/bin/entrypoint.sh
COPY scripts/kilnctl /usr/local/bin/kilnctl
COPY scripts/kiln-backup /usr/local/bin/kiln-backup
COPY scripts/kiln-update /usr/local/bin/kiln-update
COPY scripts/kiln-sync /usr/local/bin/kiln-sync
COPY scripts/kiln-cmd /usr/local/bin/kiln-cmd
COPY scripts/kiln-healthcheck /usr/local/bin/kiln-healthcheck
RUN chmod 0755 \
      /usr/local/bin/entrypoint.sh \
      /usr/local/bin/kilnctl \
      /usr/local/bin/kiln-backup \
      /usr/local/bin/kiln-update \
      /usr/local/bin/kiln-sync \
      /usr/local/bin/kiln-cmd \
      /usr/local/bin/kiln-healthcheck

# 15637/tcp: the Kiln control port (KILN_CONTROL=on; the query port's number by default)
EXPOSE 15637/udp 15637/tcp 8080/tcp
VOLUME ["/data"]
WORKDIR /data

STOPSIGNAL SIGTERM
HEALTHCHECK --interval=30s --timeout=10s --start-period=180s --retries=3 \
  CMD ["/usr/local/bin/kiln-healthcheck"]

ENTRYPOINT ["/usr/local/bin/entrypoint.sh"]
