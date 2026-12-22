#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln-suite: off (run by services/tools/tests/readers_test.sh)
# Run through the shared local build limiter; no game execution.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${1:?usage: test-ammo.sh OUTPUT_DIRECTORY}
mkdir -p "$out"
for test in ammo_abi ammo_list ammo_listing ammo_allocation ammo_scope ammo_sources ammo_hook ammo_layout ammo_reveal ammo_trace presentation presentation_api presentation_admission brush_frame brush_trace held_state held_observer material_stock material_runtime service_presentation_lifecycle; do
    extra=()
    [[ $test == service_presentation_lifecycle ]] && extra+=("$here/../hooks/presentation.cpp")
    "${CXX:-c++}" -std=c++20 -pthread -D__fastcall= -I"$here/../../../core/abi" -I"$here/../include" -I"$here/../../../third_party" \
        "$here/$test.cpp" "$here/../policy.cpp" "${extra[@]}" -o "$out/$test"
    "$out/$test"
done
# Verify the production installer takes both expanded-layout clients, not only the old exact-SHA path.
for sha in 9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c 20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d 12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33; do
    "$out/service_presentation_lifecycle" "$sha"
done
# kiln#265: another module's detour over ui/AmmoItemLookup and ui/AmmoItemMap, the two layout proofs ammo only reads, no longer
# keeps ammo off while the file's bytes still fit; bytes that no longer fit, or unreadable live code, still do.
# Use the reported 27234833 build identity with the fixture's expanded layout and qualification flags.
sha=598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6
for scenario in foreign foreign-late foreign-mismatch unknown foreign-wrong-target foreign-call-unreadable; do
    "$out/service_presentation_lifecycle" "$sha" "$scenario"
done
# Qualified expanded-layout client 27410447: all presentation and ammo hooks install, with distinct conflict/refusal/missing reasons.
sha_27410447=189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478
"$out/service_presentation_lifecycle" "$sha_27410447"
for scenario in brush-query-foreign brush-site-foreign entry-foreign selector-foreign refuse-hooks missing-bytes safe-idle offline carve-stopped; do
    "$out/service_presentation_lifecycle" "$sha_27410447" "$scenario"
done
# On legacy qualified build 26430625, the brush call site and its live callee both stay strict, as do all three entry hooks.
for scenario in brush-query-foreign brush-site-foreign entry-foreign selector-foreign refuse-hooks missing-bytes safe-idle offline carve-stopped; do
    "$out/service_presentation_lifecycle" - "$scenario"
done
