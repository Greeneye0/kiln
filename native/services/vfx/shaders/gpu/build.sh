#!/bin/bash
# Builds the headless runner into $KILN_OUT (default: a folder in the system temp dir). A test tool, not part of Kiln.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../../../../.." && pwd)"
out="${KILN_OUT:-${TMPDIR:-/tmp}/kiln-vfx-gpu}"
mkdir -p "$out"
# macOS: the Vulkan loader and MoltenVK from Homebrew (/usr/local on an Intel Mac), or a Vulkan SDK named by VULKAN_SDK.
if [ "$(uname -s)" = Darwin ]; then
    brew=/opt/homebrew
    [ -d "$brew" ] || brew=/usr/local
    vulkan="${VULKAN_SDK:-$brew}"
    if [ ! -e "$vulkan/lib/libvulkan.dylib" ]; then
        echo "build.sh: no Vulkan loader in $vulkan/lib. Run: brew install molten-vk vulkan-loader, or set VULKAN_SDK to a Vulkan SDK's macOS folder." >&2
        exit 1
    fi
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
