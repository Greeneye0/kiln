#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Resolve the real equipment reader against a counted SlotSelection and inventory pages.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/spell-equipment-test
mkdir -p "$out"
sed -n -e '/^struct Field {/,/^};/p' "$here/../playerstate.cpp" > "$out/field.inc"
sed -n -e '/^template <class T>$/N; /\nT rd_field(/,/^}/p' \
    -e '/^KilnResult slot_item_in(/,/^const SpellEquipmentApi kSpellEquipment/p' \
    "$here/../playerstate.cpp" > "$out/equipment.inc"
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    '-D__except(x)=catch(...)' -I"$here/../../../core/abi" -I"$out" "$here/spell_equipment_test.cpp" -o "$out/equipment"
"$out/equipment"
