#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln-sfi.dll, Kiln's interpreter for ShroudForge mods. It exports the build stamp of the core it ships with: version, date and commit.
#   sfi.sh code     compiles it, with a text of the longest length in the stamp's place. Only its own files make it compile again
#   sfi.sh stamp    writes the stamp of this build in there: the one that native/cmake/kiln_build_stamp.sh gives the native build
. pipeline/run/runtime-env.sh
# "0.0.0-…": build.rs takes it for a version. The core reads at most 128 bytes (native/core/src/api.cpp)
place=0.0.0-the.stamp.of.the.build.comes.here.$(printf '%088d' 0)
dll=cmake/bin/plugins/kiln-sfi.dll
case ${1:?code or stamp?} in
  code)
    windows_flags
    steady_links
    crates "$PIPE_DEP/fetch-sfi-crates/crates.tar"
    export KILN_RUST=windows CARGO_TARGET_DIR=$work/out/cargo-sfi KILN_VERSION=$place KILN_BUILD=
    "$src/crates/sfi/kiln-sfi/build.sh"
    keep "$dll"
    ;;
  stamp)
    bash "$src/native/cmake/kiln_build_stamp.sh" "$src" "$KILN_OUT/cmake/generated"
    build=$(sed -n 's/^#define KILN_BUILD "\(.*\)"$/\1/p' "$KILN_OUT/cmake/generated/kiln_build.h")
    version=$("$src/tools/release/version.sh" build)
    mkdir -p "$PIPE_OUT/$(dirname "$dll")"
    python3 "$src/pipeline/run/stamp-dll.py" "$PIPE_DEP/sfi-code/$dll" "$PIPE_OUT/$dll" "$place" "$version$build"
    ;;
  *) echo "sfi: $1?" >&2; exit 2 ;;
esac
