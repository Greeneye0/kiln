# SPDX-License-Identifier: MIT
# Kiln's build image: every compiler a build step needs, for Linux and Windows targets (README.md here).
#
# Built by image.py, never by hand: it downloads every file of lock.toml, checks its SHA-256 and hands them in as the
# build context "dl" under the names of lock.toml. So no version and no address stands here; only the steps with apt go online,
# to a dated snapshot, and all others have no network. The image holds Microsoft's CRT and Windows SDK: it is private and is never pushed to a registry.
#
# Two builds have to give the same files (built.toml holds the digest of the contents): nothing here may write a time, a
# random name or a cache. The last step empties what apt and the installers leave behind.
#
# Ubuntu 22.04 (glibc 2.35): a Linux program needs the glibc it was linked against or newer, and 2.35 is the oldest one with
# WebKitGTK 4.1, which the launcher needs.
ARG BASE
FROM ${BASE} AS base
ARG APT_SNAPSHOT
# Python's compiled files hold sets in the order of its hashes, which is another one in every process unless it is told.
ENV DEBIAN_FRONTEND=noninteractive PYTHONHASHSEED=0
# Every package comes from the archive of that one day, also the first: one from today's archive would be another one next month,
# and nobody could build this image again. The snapshot service is https only and the base image has no certificates, so these
# two calls do not ask for one. What apt takes is decided by Ubuntu's signature, whose key is in the base image, not by the
# connection. A list that does not arrive ends the build (Error-Mode); apt would go on with the others.
RUN sed -i "s/^deb /deb [snapshot=${APT_SNAPSHOT:?}] /" /etc/apt/sources.list \
 && echo 'APT::Update::Error-Mode "any";' >/etc/apt/apt.conf.d/90kiln \
 && apt-get -o Acquire::https::Verify-Peer=false update \
 && apt-get -o Acquire::https::Verify-Peer=false install -y --no-install-recommends ca-certificates

# Each toolchain is unpacked in a stage of its own: they run side by side, and nothing they need for that gets into the image.
FROM base AS unpack
RUN apt-get install -y --no-install-recommends xz-utils unzip bzip2

# makensis is built from NSIS's source; its stubs, plugins and headers are the ones of NSIS's own release (the zip).
FROM unpack AS nsis
ARG JOBS=4
RUN apt-get install -y --no-install-recommends g++ scons zlib1g-dev
RUN --network=none --mount=type=bind,from=dl,target=/dl set -e; \
    mkdir /src /opt/nsis /unzip; \
    tar -xjf /dl/nsis-src.tar.bz2 -C /src --strip-components=1; \
    cd /src; \
    scons -j"$JOBS" VERSION=3.13 PREFIX=/opt/nsis NSIS_CONFIG_CONST_DATA_PATH=no \
      SKIPSTUBS=all SKIPPLUGINS=all SKIPUTILS=all SKIPMISC=all makensis; \
    unzip -q /dl/nsis.zip -d /unzip; \
    mv /unzip/*/* /opt/nsis/; \
    install -D -m 755 build/urelease/makensis/makensis /opt/nsis/bin/makensis; \
    mkdir -p /opt/nsis/share; ln -s .. /opt/nsis/share/nsis; \
    strip /opt/nsis/bin/makensis; /opt/nsis/bin/makensis -VERSION

# LLVM: only what cross-building for Windows needs, from LLVM's own release
FROM unpack AS llvm
RUN --network=none --mount=type=bind,from=dl,target=/dl set -e; mkdir /opt/llvm; \
    xz -dc -T0 /dl/llvm.tar.xz | tar -x --no-same-owner -C /opt/llvm --strip-components=1 --wildcards '*/bin/clang' '*/bin/clang-[0-9]*' \
      '*/bin/clang-cl' '*/bin/clang++' '*/bin/lld' '*/bin/lld-link' '*/bin/ld.lld' '*/bin/llvm-rc' '*/bin/llvm-lib' \
      '*/bin/llvm-ar' '*/bin/llvm-mt' '*/bin/llvm-ranlib' '*/bin/llvm-objcopy' '*/bin/llvm-strip' '*/bin/llvm-dlltool' \
      '*/bin/llvm-cvtres' '*/bin/llvm-nm' '*/bin/llvm-readobj' '*/bin/llvm-objdump' '*/bin/llvm-pdbutil' '*/lib/clang/*'

# CMake, Ninja, .NET, Node and bun, as their makers publish them. Python 3.14 (the cook tools read zstd with its standard
# library) with the modules the build scripts import; its compiled files carry the source's hash, not its time.
FROM unpack AS tools-of-others
RUN --network=none --mount=type=bind,from=dl,target=/dl set -e; mkdir /opt/cmake /opt/dotnet /opt/node /opt/python; \
    tar -xzf /dl/cmake.tar.gz --no-same-owner -C /opt/cmake --strip-components=1 --exclude='*/doc/*' --exclude='*/man/*'; \
    unzip -q /dl/ninja.zip -d /opt/cmake/bin; \
    tar -xzf /dl/dotnet-sdk.tar.gz --no-same-owner -C /opt/dotnet; \
    tar -xJf /dl/node.tar.xz --no-same-owner -C /opt/node --strip-components=1; \
    unzip -q -j /dl/bun.zip bun-linux-x64/bun -d /usr/local/bin; chmod 755 /usr/local/bin/bun; \
    tar -xzf /dl/python.tar.gz --no-same-owner -C /opt/python --strip-components=1; \
    /opt/python/bin/python3 -m pip install -q --no-index --no-deps --no-compile --no-cache-dir --root-user-action=ignore \
      --disable-pip-version-check /dl/wheels/*.whl; \
    find /opt/python -name __pycache__ -type d -prune -exec rm -r {} +; \
    /opt/python/bin/python3 -m compileall -q -j 0 --invalidation-mode unchecked-hash /opt/python/lib/python3.14 >/dev/null || true

# Rust: every version of lock.toml, installed by rustup from the files of lock.toml (the folder is laid out like Rust's
# own server, so rustup checks each file once more against the release's manifest). There is no default: rust-tool picks.
FROM unpack AS rust
RUN --network=none --mount=type=bind,from=dl,target=/dl set -e; \
    export RUSTUP_HOME=/opt/rustup CARGO_HOME=/opt/cargo RUSTUP_DIST_SERVER=file:///dl/rust; \
    install -m 755 /dl/rustup-init /tmp/rustup-init; \
    /tmp/rustup-init -y --no-modify-path --profile minimal --default-toolchain none; rm /tmp/rustup-init; \
    for v in $(cut -d' ' -f2 /dl/rust-parts.txt | sort -u); do \
      /opt/cargo/bin/rustup toolchain install "$v" --profile minimal --no-self-update \
        --target x86_64-unknown-linux-gnu --target x86_64-pc-windows-msvc; \
    done; \
    rm -rf /opt/rustup/tmp /opt/rustup/downloads /opt/rustup/update-hashes /opt/cargo/registry /opt/cargo/env*; \
    chmod -R a+rX /opt/rustup /opt/cargo

# Microsoft's CRT and Windows SDK, laid out by cargo-xwin as in every Kiln release. The files are here already; it would download
# what is missing, but has no network: what lock.toml does not name cannot get in.
FROM unpack AS sdk
RUN --network=none --mount=type=bind,from=dl,target=/dl set -e; mkdir -p /opt/xwin/dl /tmp/x; \
    tar -xzf /dl/cargo-xwin.tar.gz --no-same-owner -C /usr/local/bin cargo-xwin; \
    cp -r /dl/windows-sdk/. /opt/xwin/dl/; ln -s /opt/xwin /tmp/x/xwin; \
    XWIN_CACHE_DIR=/tmp/x XWIN_ARCH=x86_64 XWIN_SDK_VERSION=10.0.26100 cargo-xwin cache xwin; \
    rm -rf /tmp/x /opt/xwin/dl /opt/xwin/unpack; \
    { head -1 /opt/xwin/DONE; tail -n +2 /opt/xwin/DONE | sort; echo; } >/opt/xwin/DONE.sorted; mv /opt/xwin/DONE.sorted /opt/xwin/DONE; \
    test -f /opt/xwin/sdk/include/um/windows.h; test -f /opt/xwin/crt/lib/x86_64/libcmt.lib

FROM base
# Tauri 2's Linux needs (WebKitGTK 4.1 brings GTK 3, libsoup 3 and JavaScriptCore; the tray library, dbus, and what the
# AppImage tools bundle: gdk-pixbuf loaders, SVG support, schemas, MIME types), .NET's ICU, the small tools the build
# scripts call, and strace, with which the seal names a file that a step wanted and did not declare.
RUN apt-get install -y --no-install-recommends \
      build-essential pkg-config curl file patchelf \
      libwebkit2gtk-4.1-dev libgtk-3-dev libayatana-appindicator3-dev librsvg2-dev libdbus-1-dev \
      libgdk-pixbuf2.0-bin librsvg2-common gsettings-desktop-schemas shared-mime-info \
      libicu70 python3 git jq rsync zip unzip bzip2 xz-utils zstd p7zip-full locales strace \
 && locale-gen en_US.UTF-8
COPY --from=llvm /opt/llvm /opt/llvm
COPY --from=tools-of-others /opt/cmake /opt/cmake
COPY --from=tools-of-others /opt/dotnet /opt/dotnet
COPY --from=tools-of-others /opt/node /opt/node
COPY --from=tools-of-others /opt/python /opt/python
COPY --from=tools-of-others /usr/local/bin/bun /usr/local/bin/bun
COPY --from=rust /opt/rustup /opt/rustup
COPY --from=rust /opt/cargo /opt/cargo
COPY --from=sdk /opt/xwin /opt/xwin
COPY --from=sdk /usr/local/bin/cargo-xwin /usr/local/bin/cargo-xwin
COPY --from=nsis /opt/nsis /opt/nsis
COPY --from=tools --chmod=755 enter contents versions rust-tool /usr/local/lib/kiln/
RUN --network=none --mount=type=bind,from=dl,target=/dl set -e; install -D -m 644 /dl/rust-parts.txt /etc/kiln-image/rust-parts.txt; \
    for t in cargo rustc rustdoc; do ln -s /usr/local/lib/kiln/rust-tool "/usr/local/bin/$t"; done; \
    ln -s /opt/cargo/bin/rustup /usr/local/bin/rustup

ENV PATH=/usr/local/bin:/opt/python/bin:/opt/cmake/bin:/opt/dotnet:/opt/node/bin:/opt/nsis/bin:/usr/sbin:/usr/bin:/sbin:/bin:/opt/llvm/bin \
    RUSTUP_HOME=/opt/rustup DOTNET_ROOT=/opt/dotnet DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
    DOTNET_SKIP_WORKLOAD_INTEGRITY_CHECK=1 DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 MSBUILDDISABLENODEREUSE=1 UseSharedCompilation=false \
    XWIN_ROOT=/opt/xwin XWIN_ARCH=x86_64 XWIN_CACHE_DIR=/tmp/xwin-cache NSIS_PATH=/opt/nsis \
    APPIMAGE_EXTRACT_AND_RUN=1 NO_STRIP=true PYTHONDONTWRITEBYTECODE=1 LANG=C.UTF-8 TZ=UTC
RUN --network=none /usr/local/lib/kiln/versions >/etc/kiln-image/versions.txt; cat /etc/kiln-image/versions.txt; \
    rm -rf /var/lib/apt/lists/* /var/cache/* /var/log/* /var/tmp/* /tmp/* /run/* /root/.[a-z]* /etc/machine-id /var/lib/dbus \
      /var/lib/systemd /var/lib/dpkg/*-old /etc/*-; \
    find /usr -name .uuid -path '*/fonts/*' -delete  # random numbers of fontconfig
ENTRYPOINT ["/usr/local/lib/kiln/enter"]
