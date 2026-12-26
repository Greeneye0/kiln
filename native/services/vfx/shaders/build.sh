#!/bin/bash
# Compiles the starter modules with the local glslc (and glslangValidator, spirv-opt) into build/*.spv, the files Kiln ships. Only a change to a module
# needs this: building Kiln itself needs no shader compiler. Checks: test/test_starter.py. With names (build.sh kiln_model, build.sh
# kiln_surface_linkable) only those modules are compiled, so the others keep their committed bytes.
set -euo pipefail
cd "$(dirname "$0")"
names=("$@")
[ ${#names[@]} -gt 0 ] || names=(kiln_emitter kiln_sprite kiln_light kiln_model kiln_sprite_local kiln_model_local kiln_decal kiln_decal_grass kiln_sprite_hooked kiln_surface_linkable)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
# A module with link points for mods' hook modules (cook/spvlink.cpp). glslangValidator -Od keeps the link points apart (glslc's HLSL
# legalisation always inlines), noinline.py marks them DontInline, and spirv-opt -O optimises everything else around them.
linkable() {
    local name=$1 to=$2
    shift 2
    glslangValidator -V -D -Od -e cs_main -S comp --target-env vulkan1.2 -I. "$name.hlsl" -o "$tmp/od.spv" >/dev/null
    python3 noinline.py "$tmp/od.spv" "$tmp/ni.spv" "$@"
    spirv-opt -O --target-env=vulkan1.2 "$tmp/ni.spv" -o "$to"
}
compile() {
    local source=$1 to=$2
    shift 2
    glslc --target-env=vulkan1.2 --target-spv=spv1.5 -O -x hlsl -fshader-stage=compute -fentry-point=cs_main "$@" \
        -I . "$source.hlsl" -o "$to"
}
# The surface module is no particle module: its own folder, so what reads build/*.spv as those (tests/fixtures/gpc_fixtures.py) never sees it.
for name in "${names[@]}"; do
    to=build/$name.spv
    case $name in
        kiln_sprite_local|kiln_model_local) compile "${name%_local}" "$to" -DKILN_LOCAL_SPACE ;;
        kiln_sprite_hooked) linkable "$name" "$to" ;;
        kiln_surface_linkable) to=build/surface/$name.spv; linkable "$name" "$to" kiln_surface_hook kiln_surface_case kiln_surface_call kiln_surface_dispatch ;;
        kiln_decal_grass) compile kiln_decal "$to" -DKILN_DECAL_GRASS ;;   # kiln_decal.hlsl, with the grass list
        *) compile "$name" "$to" ;;
    esac
    spirv-val --target-env vulkan1.2 --scalar-block-layout "$to"
    echo "$name: $(stat -c %s "$to") bytes"
done
