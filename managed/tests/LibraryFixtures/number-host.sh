# SPDX-License-Identifier: MIT
# Shared declared-registry fixture host. Source this from the repository root.
# Registry headers are quoted includes. Its local limits.h must never
# shadow the C library header pulled in by <atomic> on GCC.
r=native/services/content/registry
"${CXX:-g++}" -std=c++20 -O0 -shared -fPIC -Wall -Wextra -Wno-unused-function -pthread \
    -Inative/core/abi -iquote "$r" -Inative/third_party \
    native/services/content/tests/library_number_fixture.cpp \
    "$r/declared.cpp" "$r/declared_table.cpp" "$r/ir.cpp" "$r/compose.cpp" "$r/report.cpp" \
    -o "$KILN_OUT/libkiln_number_fixture.so"
export LD_LIBRARY_PATH="$KILN_OUT:${LD_LIBRARY_PATH:-}"
