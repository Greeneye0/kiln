# SPDX-License-Identifier: MIT
# The clean Ubuntu 22.04 that a release's Linux files have to start on (start-test.sh --kept), with its packages in it, so that a release
# installs nothing. Two images: `bare` is the base alone, `desktop` has the minimal desktop and the probe tools that
# start-test-container.sh installs in a container without this image. start-image.sh builds and names them by this file's hash. A third one, `update`,
# is for the release gate's self-update (pipeline/run/gate-self-update.py): it can press a button, through the accessibility bus, and make certificates.
# The base and the day of the package archive are the build image's (Dockerfile here): change them together.

FROM ubuntu:22.04@sha256:076e7bf82319619f28dd0aa9c02ab34b055ad37100395b4f49a2ffba04fb5e11 AS bare

FROM bare AS desktop
ARG DEBIAN_FRONTEND=noninteractive
ARG APT_SNAPSHOT=20261106T000000Z
# (the snapshot service is https only and the base has no CA certificates; they come from the base's own archive first)
RUN apt-get update \
 && apt-get install -y --no-install-recommends ca-certificates \
 && rm -rf /var/lib/apt/lists/* \
 && sed -i "s/^deb /deb [snapshot=${APT_SNAPSHOT}] /" /etc/apt/sources.list \
 && apt-get update \
 && apt-get install -y --no-install-recommends \
      xvfb x11-utils dbus python3 libgl1 libegl1 libgles2 libgbm1 libgl1-mesa-dri libx11-xcb1 libdrm2 libwayland-client0 fontconfig \
      fonts-dejavu-core libfreetype6 libharfbuzz0b libfribidi0 libexpat1 \
 && rm -rf /var/lib/apt/lists/*

FROM desktop AS update
ARG DEBIAN_FRONTEND=noninteractive
RUN apt-get update \
 && apt-get install -y --no-install-recommends at-spi2-core python3-gi gir1.2-atspi-2.0 openssl libwebkit2gtk-4.1-0 libayatana-appindicator3-1 \
 && rm -rf /var/lib/apt/lists/*
