#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host tests of kiln.ui.values (services/ui_values*.cpp) with ASan/UBSan, and a C compile of its public header:
#   native/core/tests/test-ui-values.sh
# Build output: $KILN_OUT/core-tests (KILN_OUT default native/build).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
cc=${CC:-$(command -v clang || command -v gcc)}
printf '#include "services/kiln_ui_item_detail.h"\n' |
  "$cc" -std=c11 -Wall -Wextra -Werror -pedantic -fsyntax-only -I"$here/../abi" -x c -
echo "kiln_ui_item_detail.h: compiles as C11"
printf '#include "services/kiln_ui_slots.h"\n' |
  "$cc" -std=c11 -Wall -Wextra -Werror -pedantic -fsyntax-only -I"$here/../abi" -x c -
echo "kiln_ui_slots.h: compiles as C11"
# the public header is C: it must compile as C11 on its own
printf '#include "services/kiln_ui_values.h"\nint kiln_ui_values_header_ok;\n' |
  "$cc" -std=c11 -Wall -Wextra -Werror -pedantic -fsyntax-only -I"$here/../abi" -x c -
echo "kiln_ui_values.h: compiles as C11"
printf '#include "services/kiln_ui_inventory.h"\nint kiln_ui_inventory_header_ok;\n' |
  "$cc" -std=c11 -Wall -Wextra -Werror -pedantic -fsyntax-only -I"$here/../abi" -x c -
echo "kiln_ui_inventory.h: compiles as C11"
printf '#include "services/kiln_ui_chest.h"\n#include "services/kiln_ui_tints.h"\n' |
  "$cc" -std=c11 -Wall -Wextra -Werror -pedantic -fsyntax-only -I"$here/../abi" -x c -
echo "kiln_ui_chest.h and kiln_ui_tints.h: compile as C11"
printf '#include "services/kiln_ui_hudline.h"\n' |
  "$cc" -std=c11 -Wall -Wextra -Werror -pedantic -fsyntax-only -I"$here/../abi" -x c -
echo "kiln_ui_hudline.h: compiles as C11"
printf '#include "services/kiln_ui_confirm.h"\n' |
  "$cc" -std=c11 -Wall -Wextra -Werror -pedantic -fsyntax-only -I"$here/../abi" -x c -
echo "kiln_ui_confirm.h: compiles as C11"
printf '#include "services/kiln_ui_entity_screens.h"\n' |
  "$cc" -std=c11 -Wall -Wextra -Werror -pedantic -fsyntax-only -I"$here/../abi" -x c -
echo "kiln_ui_entity_screens.h: compiles as C11"
printf '#include "services/kiln_ui_entity_check.h"\n' |
  "$cc" -std=c11 -Wall -Wextra -Werror -pedantic -fsyntax-only -I"$here/../abi" -x c -
echo "kiln_ui_entity_check.h: compiles as C11"
printf '#include "services/kiln_ui_screenrows.h"\n' |
  "$cc" -std=c11 -Wall -Wextra -Werror -pedantic -fsyntax-only -I"$here/../abi" -x c -
echo "kiln_ui_screenrows.h: compiles as C11"
printf '#include "services/kiln_ui_damagenumbers.h"\n' |
  "$cc" -std=c11 -Wall -Wextra -Werror -pedantic -fsyntax-only -I"$here/../abi" -x c -
echo "kiln_ui_damagenumbers.h: compiles as C11"
printf '#include "services/kiln_ui_enemybars.h"\n' |
  "$cc" -std=c11 -Wall -Wextra -Werror -pedantic -fsyntax-only -I"$here/../abi" -x c -
echo "kiln_ui_enemybars.h: compiles as C11"
printf '#include "services/kiln_ui_playerbars.h"\n' |
  "$cc" -std=c11 -Wall -Wextra -Werror -pedantic -fsyntax-only -I"$here/../abi" -x c -
echo "kiln_ui_playerbars.h: compiles as C11"
flags=(-std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined
       -I"$here/stubs" -I"$here/../abi" -I"$here/../src/services")
"$cxx" "${flags[@]}" -I"$here/../../third_party" -o "$out/ui_values_test" "$here/ui_values_test.cpp"
timeout 300 "$out/ui_values_test"
# kiln.ui.entitycheck (0.2.0-dev.32.3): the server's check before a chest, factory or altar screen opens
"$cxx" "${flags[@]}" -o "$out/ui_entity_check_test" "$here/ui_entity_check_test.cpp"
timeout 120 "$out/ui_entity_check_test"
