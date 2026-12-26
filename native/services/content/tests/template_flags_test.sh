#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Template replication-flag sync (farCulling, omitTransformReplication -> TemplateInfo):
# ASan/UBSan + TSan for unit/hosted-world tests, ASan/UBSan for real store.cpp + gamedata_clones.cpp integration.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"

if [[ -f "$here/../template_flags.cpp" ]]; then
  echo "== template-flags-test (unit, ASan/UBSan)"
  "${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined \
      -fno-sanitize-recover=all -I"$here/host" -I"$here/../../../core/abi" \
      "$here/template_flags_test.cpp" -o "$out/template-flags-test"
  ASAN_OPTIONS=detect_leaks=0 "$out/template-flags-test"

  echo "== template-flags-test (unit, TSan)"
  "${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=thread \
      -I"$here/host" -I"$here/../../../core/abi" \
      "$here/template_flags_test.cpp" -o "$out/template-flags-tsan"
  "$out/template-flags-tsan"
fi

echo "== template-flags-test (clones+store, ASan/UBSan)"
"${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-unused-parameter -Wno-missing-field-initializers -D__fastcall= \
    -DKILN_CONTENT_GAMEDATA=1 -DTEMPLATE_FLAGS_CLONES_MODE -ffunction-sections -fdata-sections -fsanitize=address,undefined \
    -fno-sanitize-recover=undefined \
    -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/template_flags_test.cpp" -Wl,--gc-sections -o "$out/template-flags-clones-test"
ASAN_OPTIONS=detect_leaks=0 "$out/template-flags-clones-test"
