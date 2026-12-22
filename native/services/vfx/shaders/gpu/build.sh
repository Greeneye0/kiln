#!/bin/bash
# Builds the headless runner into $KILN_OUT (default: a folder in the system temp dir). A test tool, not part of Kiln.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../../../../.." && pwd)"
out="${KILN_OUT:-${TMPDIR:-/tmp}/kiln-vfx-gpu}"
mkdir -p "$out"
# macOS: the Vulkan loader and MoltenVK from Homebrew, or a Vulkan SDK named by VULKAN_SDK.
if [ "$(uname -s)" = Darwin ]; then
    vulkan="${VULKAN_SDK:-/opt/homebrew}"
    lib="$out/libvfxgpu.dylib"
    cxx="${CXX:-clang++}"
    link=(-dynamiclib -L "$vulkan/lib" -Wl,-rpath,"$vulkan/lib")
else
    lib="$out/libvfxgpu.so"
    cxx="${CXX:-g++}"
    link=(-shared)
fi
"$cxx" -std=c++17 -O1 -g -Wall -Wno-missing-field-initializers -fPIC "${link[@]}" \
    -I "$root/native/third_party/imgui/vulkan-headers/include" \
    "$here/vfxgpu.cpp" -o "$lib" -lvulkan
echo "$lib"
