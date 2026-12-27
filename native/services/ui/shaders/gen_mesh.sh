#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
cd "$(dirname "$0")"
t=$(mktemp -d)
trap 'rm -rf "$t"' EXIT
for stage in vert frag; do
    glslc --target-env=vulkan1.1 -O -o "$t/$stage.spv" "mesh.$stage"
    spirv-val --target-env vulkan1.1 "$t/$stage.spv"
done
for mode in TEST_DEPTH WRITE_DEPTH MOTION; do
    glslc --target-env=vulkan1.1 -O -D"$mode" -o "$t/$mode.spv" mesh.frag
    spirv-val --target-env vulkan1.1 "$t/$mode.spv"
done
for variant in ProgramVertex ProgramColour ProgramDepth Ground; do
    args=(-DMATERIAL)
    case $variant in
        ProgramVertex) args+=(mesh.vert) ;;
        ProgramColour) args+=(mesh.frag) ;;
        ProgramDepth)  args+=(-DTEST_DEPTH mesh.frag) ;;
        Ground)        args+=(-DTEST_DEPTH -DGROUND mesh.frag) ;;
    esac
    glslc --target-env=vulkan1.1 -O "${args[@]}" -o "$t/$variant.spv"
    spirv-val --target-env vulkan1.1 "$t/$variant.spv"
done
emit() {
    echo "inline constexpr uint32_t $1[] = {"
    od -An -v -t x4 -w16 "$t/$2.spv" | sed -E 's/ +/ 0x/g; s/^ //; s/ /, /g; s/$/,/; s/^/    /'
    echo "};"
}
{
    echo "// SPDX-License-Identifier: MIT"
    echo "// Generated from mesh.vert and mesh.frag by gen_mesh.sh."
    echo "#pragma once"
    echo "#include <cstdint>"
    echo "namespace kui::mesh {"
    emit kVertex vert
    emit kFragment frag
    emit kTestDepth TEST_DEPTH
    emit kWriteDepth WRITE_DEPTH
    emit kMotion MOTION
    for variant in ProgramVertex ProgramColour ProgramDepth Ground; do
        emit "k$variant" "$variant"
    done
    echo "}"
} > "$t/mesh_spv.h"
if [[ ${1:-} == --check ]]; then
    cmp mesh_spv.h "$t/mesh_spv.h"
else
    cp "$t/mesh_spv.h" mesh_spv.h
fi
