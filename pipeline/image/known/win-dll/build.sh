#!/bin/bash
# SPDX-License-Identifier: MIT
# Known step: a Windows DLL with a resource, by CMake, Ninja, clang-cl, llvm-rc and lld-link with Microsoft's CRT and SDK
set -euo pipefail
cd "$(dirname "$0")"
inc="" x=$XWIN_ROOT
for d in crt/include sdk/include/ucrt sdk/include/um sdk/include/shared; do inc+=" /imsvc $x/$d"; done
rc=${inc//\/imsvc/-I}
lib="/libpath:$x/crt/lib/x86_64 /libpath:$x/sdk/lib/um/x86_64 /libpath:$x/sdk/lib/ucrt/x86_64 /Brepro"
cmake -G Ninja -S . -B "$TMPDIR/b" -DCMAKE_BUILD_TYPE=Release -DCMAKE_SYSTEM_NAME=Windows -DCMAKE_SYSTEM_PROCESSOR=AMD64 \
  -DCMAKE_CXX_COMPILER=clang-cl -DCMAKE_CXX_COMPILER_TARGET=x86_64-pc-windows-msvc -DCMAKE_LINKER=lld-link -DCMAKE_RC_COMPILER=llvm-rc \
  -DCMAKE_MT=llvm-mt -DCMAKE_AR="$(command -v llvm-lib)" -DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded \
  -DCMAKE_CXX_FLAGS="$inc" -DCMAKE_RC_FLAGS="$rc" -DCMAKE_SHARED_LINKER_FLAGS="$lib" -DCMAKE_EXE_LINKER_FLAGS="$lib"
cmake --build "$TMPDIR/b"
cp "$TMPDIR/b/known.dll" "$PIPE_OUT/"
